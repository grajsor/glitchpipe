using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace Ssh.App;

/// <summary>A find in the viewer's file, in bytes: where it starts and how many it covers.</summary>
public readonly record struct ViewerMatch(long Offset, int Bytes);

/// <summary>The viewer's search through a file of any size, read in pieces (PLAN.md 7.1).</summary>
public static class ViewerFind
{
    public const int Piece = 1024 * 1024;

    /// <summary>A bigger file's finds are not counted: that would read all of it.</summary>
    public const long CountLimit = 64L * 1024 * 1024;

    public const int CountMost = 100_000;

    /// <summary>
    /// Read before a piece, so that a character its start would cut is decoded
    /// whole: cut, its rest would be U+FFFD, which can be searched for.
    /// </summary>
    private const int Before = 4;

    /// <summary>
    /// Adds every find in <paramref name="bytes"/>, which start at
    /// <paramref name="offset"/> of the file (even for UTF-16). Finds may
    /// overlap each other (<c>aa</c> twice in <c>aaa</c>), so the answer is the
    /// same from wherever a search starts.
    /// </summary>
    public static void In(ReadOnlySpan<byte> bytes, long offset, ViewerEncoding encoding, string text, bool matchCase, List<ViewerMatch> into)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(into);
        if (text.Length == 0)
        {
            return;
        }

        int skip = offset == 0 ? ViewerText.MarkLength(bytes, encoding) : 0;
        string decoded;
        int[]? byteAt = null;
        int unit = 1;
        if (encoding == ViewerEncoding.Utf8)
        {
            if (Ascii.IsValid(bytes))
            {
                decoded = Encoding.ASCII.GetString(bytes);
            }
            else
            {
                // Broken bytes are counted as the viewer shows them.
                (decoded, byteAt) = ViewerText.Utf8WithOffsets(bytes, skip);
            }
        }
        else
        {
            decoded = ViewerText.DecodeUnits(bytes[skip..], encoding);
            unit = encoding is ViewerEncoding.Utf16Le or ViewerEncoding.Utf16Be ? 2 : 1;
        }

        StringComparison comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (int at = 0; (at = decoded.IndexOf(text, at, comparison)) >= 0; at++)
        {
            // A stray last byte of a UTF-16 file is a character of one byte.
            int start = byteAt is null ? skip + (at * unit) : byteAt[at];
            int end = byteAt is null ? Math.Min(bytes.Length, start + (text.Length * unit)) : byteAt[at + text.Length];
            into.Add(new ViewerMatch(offset + start, end - start));
        }
    }

    /// <summary>
    /// The next find down the file, a find at <paramref name="from"/> included,
    /// or up the file, that one excluded; at the end it goes round, up to where
    /// it began. Null: there is none. <paramref name="read"/> gets the bytes
    /// read so far, on the thread that reads.
    /// </summary>
    public static async Task<ViewerMatch?> NextAsync(
        Stream stream,
        long length,
        ViewerEncoding encoding,
        string text,
        bool matchCase,
        long from,
        bool forward,
        Action<long>? read,
        CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return null;
        }

        var reader = new Reader(stream, length, encoding, text, matchCase, read, stop);
        List<ViewerMatch> finds = [];
        from = Math.Clamp(from, 0, length);
        if (forward)
        {
            foreach ((long first, long last) in new[] { (from, length), (0L, from) })
            {
                for (long at = first; at < last; at += reader.Step)
                {
                    bool more = await reader.FindsAsync(at, Math.Min(last, at + reader.Step), finds).ConfigureAwait(false);
                    if (finds.Count > 0)
                    {
                        return finds[0];
                    }

                    if (!more)
                    {
                        break;
                    }
                }
            }

            return null;
        }

        foreach ((long first, long last) in new[] { (0L, from), (from, length) })
        {
            for (long end = last; end > first; end -= reader.Step)
            {
                _ = await reader.FindsAsync(Math.Max(first, end - reader.Step), end, finds).ConfigureAwait(false);
                if (finds.Count > 0)
                {
                    return finds[^1];
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Every find of the file, from its start; false when there are more than
    /// <see cref="CountMost"/>, and then one more than that is in the list. The
    /// list is locked while it grows: a step may use what is counted so far.
    /// </summary>
    public static async Task<bool> CountAsync(
        Stream stream,
        long length,
        ViewerEncoding encoding,
        string text,
        bool matchCase,
        List<ViewerMatch> into,
        CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(into);
        if (text.Length == 0)
        {
            return true;
        }

        var reader = new Reader(stream, length, encoding, text, matchCase, null, stop);
        List<ViewerMatch> finds = [];
        bool more = true;
        for (long at = 0; more && at < length; at += reader.Step)
        {
            more = await reader.FindsAsync(at, Math.Min(length, at + reader.Step), finds).ConfigureAwait(false);
            lock (into)
            {
                into.AddRange(CollectionsMarshal.AsSpan(finds)[..Math.Min(finds.Count, CountMost + 1 - into.Count)]);
                if (into.Count > CountMost)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the text is in the file, ignoring case: as UTF-16 when the file
    /// starts with its mark, else as UTF-8 (PLAN.md 7.1, Search). The stream
    /// stands at its start and is read up to the first find; <paramref name="beforeRead"/> is called before each read.
    /// </summary>
    public static async Task<bool> ContainsAsync(Stream stream, long length, string text, CancellationToken stop, Action? beforeRead = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return true;
        }

        if (length <= 0)
        {
            return false;
        }

        // Both are kept for the next file: a search goes through thousands of them.
        byte[] bytes = ArrayPool<byte>.Shared.Rent((int)Math.Min(length, Piece));
        char[] characters = ArrayPool<char>.Shared.Rent(Math.Max(16 * 1024, 4 * text.Length));
        try
        {
            ViewerEncoding? encoding = null;
            int held = 0; // bytes that wait for the next ones: a character that is cut
            int kept = 0; // characters looked through already, but a find may begin in them
            bool isEnd = false;
            for (long left = length; !isEnd;)
            {
                // Looked through as it comes: on a server that is less than was asked for, and a find ends the reading.
                beforeRead?.Invoke();
                int read = await stream.ReadAsync(bytes.AsMemory(held, (int)Math.Min(left, bytes.Length - held)), stop).ConfigureAwait(false);
                left -= read;
                held += read;
                isEnd = read == 0 || left == 0; // cut short since it was opened, or all of it
                int at = 0;
                if (encoding is null)
                {
                    if (held < 3 && !isEnd)
                    {
                        continue; // its mark may not be whole
                    }

                    encoding = EncodingOf(bytes.AsSpan(0, held));
                    at = ViewerText.MarkLength(bytes.AsSpan(0, held), encoding.Value);
                }

                while (Decode(bytes.AsSpan(at, held - at), characters.AsSpan(kept), encoding.Value, isEnd) is (var used, > 0 and var made))
                {
                    at += used;
                    Span<char> now = characters.AsSpan(0, kept + made);
                    if (now.Contains(text, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    kept = Math.Min(now.Length, text.Length);
                    now[^kept..].CopyTo(characters);
                }

                bytes.AsSpan(at, held - at).CopyTo(bytes);
                held -= at;
            }

            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            ArrayPool<char>.Shared.Return(characters);
        }
    }

    private static ViewerEncoding EncodingOf(ReadOnlySpan<byte> head) =>
        ViewerText.MarkLength(head, ViewerEncoding.Utf16Le) > 0 ? ViewerEncoding.Utf16Le
        : ViewerText.MarkLength(head, ViewerEncoding.Utf16Be) > 0 ? ViewerEncoding.Utf16Be
        : ViewerEncoding.Utf8;

    /// <summary>
    /// Decodes as much as there is room for, as <see cref="ViewerText"/> does it, a broken byte of UTF-8 as one
    /// U+FFFD, but without saying where each character stands. One that is cut at the end is left, unless that is the file's.
    /// </summary>
    private static (int Used, int Made) Decode(ReadOnlySpan<byte> bytes, Span<char> into, ViewerEncoding encoding, bool isEnd)
    {
        if (encoding != ViewerEncoding.Utf8)
        {
            int units = Math.Min(bytes.Length / 2, into.Length);
            if (units > 0 && char.IsHighSurrogate((char)(encoding == ViewerEncoding.Utf16Le
                ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[(2 * (units - 1))..])
                : BinaryPrimitives.ReadUInt16BigEndian(bytes[(2 * (units - 1))..]))))
            {
                units--;
            }

            // At the file's end half a pair, a stray byte or both are left: two characters at most.
            bool all = isEnd && bytes.Length - (2 * units) < 4 && units + 2 <= into.Length;
            ReadOnlySpan<byte> whole = all ? bytes : bytes[..(2 * units)];
            return (whole.Length, (encoding == ViewerEncoding.Utf16Le ? Encoding.Unicode : Encoding.BigEndianUnicode).GetChars(whole, into));
        }

        int used = 0;
        int made = 0;
        while (true)
        {
            OperationStatus status = Utf8.ToUtf16(bytes[used..], into[made..], out int read, out int written, replaceInvalidSequences: false, isEnd);
            used += read;
            made += written;
            if (status != OperationStatus.InvalidData || made == into.Length)
            {
                return (used, made);
            }

            into[made++] = '\uFFFD';
            used++;
        }
    }

    /// <summary>
    /// The file in pieces that overlap by the longest find. What two pieces
    /// share is kept and not read again: on a server a step back in the stream
    /// throws away everything SSH.NET has read ahead.
    /// </summary>
    private sealed class Reader
    {
        private readonly Stream _stream;
        private readonly long _length;
        private readonly ViewerEncoding _encoding;
        private readonly string _text;
        private readonly bool _matchCase;
        private readonly Action<long>? _read;
        private readonly CancellationToken _stop;
        private readonly int _overlap;
        private readonly byte[] _buffer;

        /// <summary>The part of the file in the buffer; the stream stands at its end.</summary>
        private long _start;
        private int _count;
        private long _total;

        public Reader(Stream stream, long length, ViewerEncoding encoding, string text, bool matchCase, Action<long>? read, CancellationToken stop)
        {
            _stream = stream;
            _length = length;
            _encoding = encoding;
            _text = text;
            _matchCase = matchCase;
            _read = read;
            _stop = stop;

            // A character is at most four bytes, in either case.
            _overlap = checked((text.Length * 4) + 3) & ~3;
            _buffer = new byte[(int)Math.Max(1, Math.Min(length + 1, Math.Max(Piece, 2L * (_overlap + Before))))];
            Step = Math.Max(Piece, 2 * (_overlap + Before)) - _overlap - Before - 2;
        }

        /// <summary>How much of the file one piece answers for; even, as UTF-16 needs.</summary>
        public int Step { get; }

        /// <summary>
        /// The finds that start in <paramref name="from"/> up to
        /// <paramref name="to"/>, at most <see cref="Step"/> apart. False: the
        /// file ended before its length, and nothing after this is there.
        /// </summary>
        public async Task<bool> FindsAsync(long from, long to, List<ViewerMatch> into)
        {
            _stop.ThrowIfCancellationRequested();
            into.Clear();
            long start = Math.Max(0, from - Before) & ~1L;
            int wanted = (int)(Math.Min(_length, to + _overlap) - start);
            if (start >= _start && start < _start + _count)
            {
                int kept = (int)(_start + _count - start);
                _buffer.AsSpan(_count - kept, kept).CopyTo(_buffer);
                _count = kept;
            }
            else
            {
                _count = 0;
                if (_stream.Position != start)
                {
                    _stream.Position = start;
                }
            }

            _start = start;
            bool more = true;
            while (_count < wanted)
            {
                int read = await _stream.ReadAsync(_buffer.AsMemory(_count, wanted - _count), _stop).ConfigureAwait(false);
                if (read <= 0)
                {
                    more = false; // cut short since it was opened: this is its end
                    break;
                }

                _count += read;
                _total += read;
                _read?.Invoke(_total);
            }

            Span<byte> bytes = _buffer.AsSpan(0, Math.Min(_count, wanted));
            In(bytes, start, _encoding, _text, _matchCase, into);
            _ = into.RemoveAll(find => find.Offset < from || find.Offset >= to);
            return more;
        }
    }
}
