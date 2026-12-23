using System.Buffers;
using System.IO;
using System.Text;

namespace Ssh.App;

public enum ViewerEncoding
{
    Utf8,
    Cp437,
    Windows1252,
    Utf16Le,
    Utf16Be,
}

/// <param name="EndsLine">The row ends with the file's line end; false for a row that only wrapped or was cut.</param>
/// <param name="Lead">The spaces the row starts with that are the rest of a tab the row before it holds.</param>
public readonly record struct ViewerLine(long Offset, int Bytes, string Text, bool EndsLine = false, int Lead = 0);

/// <summary>How a file is read as text in the viewer (PLAN.md 7.1).</summary>
public static class ViewerText
{
    public const int MaxLine = 4096;
    public const int TabWidth = 8;
    public const int LookBack = 64 * 1024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding Cp437;
    private static readonly Encoding Windows1252;
    private static readonly char[] Cp437Table = new char[256];
    private static readonly string Controls = " ☺☻♥♦♣♠•◘○◙♂♀♪♫☼►◄↕‼¶§▬↨↑↓→←∟↔▲▼";

    static ViewerText()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp437 = Encoding.GetEncoding(437);
        Windows1252 = Encoding.GetEncoding(1252);
        for (int value = 0; value < 256; value++)
        {
            Cp437Table[value] = value switch
            {
                0x7F => '⌂',
                0x09 or 0x0A or 0x0D => (char)value,
                >= 0x01 and <= 0x1F => Controls[value],
                _ => Cp437.GetString([(byte)value])[0],
            };
        }
    }

    public static ViewerEncoding Detect(ReadOnlySpan<byte> head, string name)
    {
        if (HasPrefix(head, 0xEF, 0xBB, 0xBF))
        {
            return ViewerEncoding.Utf8;
        }

        if (HasPrefix(head, 0xFF, 0xFE))
        {
            return ViewerEncoding.Utf16Le;
        }

        if (HasPrefix(head, 0xFE, 0xFF))
        {
            return ViewerEncoding.Utf16Be;
        }

        if (IsUtf8(head))
        {
            return ViewerEncoding.Utf8;
        }

        string extension = Path.GetExtension(name);
        return extension.Equals(".nfo", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".diz", StringComparison.OrdinalIgnoreCase)
            ? ViewerEncoding.Cp437
            : ViewerEncoding.Windows1252;
    }

    public static bool WrapByDefault(string name)
    {
        string extension = Path.GetExtension(name);
        return !extension.Equals(".nfo", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".diz", StringComparison.OrdinalIgnoreCase);
    }

    public static ViewerEncoding Next(ViewerEncoding current) => current switch
    {
        ViewerEncoding.Utf8 => ViewerEncoding.Cp437,
        ViewerEncoding.Cp437 => ViewerEncoding.Windows1252,
        ViewerEncoding.Windows1252 => ViewerEncoding.Utf8,
        _ => ViewerEncoding.Utf8,
    };

    public static string Label(ViewerEncoding encoding) => encoding switch
    {
        ViewerEncoding.Utf8 => "utf-8",
        ViewerEncoding.Cp437 => "cp437",
        ViewerEncoding.Windows1252 => "windows-1252",
        ViewerEncoding.Utf16Le => "utf-16le",
        _ => "utf-16be",
    };

    public static string Decode(ReadOnlySpan<byte> bytes, ViewerEncoding encoding)
    {
        return DecodeUnits(bytes[MarkLength(bytes, encoding)..], encoding);
    }

    /// <summary>The bytes of the byte-order mark a file starts with; it is not text.</summary>
    internal static int MarkLength(ReadOnlySpan<byte> head, ViewerEncoding encoding) => encoding switch
    {
        ViewerEncoding.Utf16Le when HasPrefix(head, 0xFF, 0xFE) => 2,
        ViewerEncoding.Utf16Be when HasPrefix(head, 0xFE, 0xFF) => 2,
        ViewerEncoding.Utf8 when HasPrefix(head, 0xEF, 0xBB, 0xBF) => 3,
        _ => 0,
    };

    /// <summary>The text as it is, a BOM included: U+FEFF past the file's start is a character.</summary>
    internal static string DecodeUnits(ReadOnlySpan<byte> bytes, ViewerEncoding encoding)
    {
        switch (encoding)
        {
            case ViewerEncoding.Cp437:
                {
                    char[] characters = new char[bytes.Length];
                    for (int at = 0; at < bytes.Length; at++)
                    {
                        characters[at] = Cp437Table[bytes[at]];
                    }

                    return new string(characters);
                }
            case ViewerEncoding.Windows1252:
                return Windows1252.GetString(bytes);
            case ViewerEncoding.Utf16Le:
                return Encoding.Unicode.GetString(bytes);
            case ViewerEncoding.Utf16Be:
                return Encoding.BigEndianUnicode.GetString(bytes);
            default:
                return Utf8.GetString(bytes);
        }
    }

    /// <summary>
    /// How many bytes at the head of a window that starts at file offset
    /// <paramref name="start"/> belong to a line that began before it, read in
    /// whole units (UTF-16 from an even file offset). No line end: only the
    /// alignment, and the whole window is the line.
    /// </summary>
    public static int PartialLineLength(ReadOnlySpan<byte> window, long start, ViewerEncoding encoding)
    {
        if (start == 0)
        {
            return 0;
        }

        bool wide = encoding is ViewerEncoding.Utf16Le or ViewerEncoding.Utf16Be;
        int unit = wide ? 2 : 1;
        int align = wide ? (int)(start & 1) : 0;
        for (int at = align; at + unit <= window.Length; at += unit)
        {
            int code = UnitAt(window, at, encoding);
            if (code is '\r' or '\n')
            {
                int end = at + unit;
                if (code == '\r' && end + unit <= window.Length && UnitAt(window, end, encoding) == '\n')
                {
                    end += unit;
                }

                return end;
            }
        }

        return align;
    }

    private static int UnitAt(ReadOnlySpan<byte> bytes, int at, ViewerEncoding encoding) => encoding switch
    {
        ViewerEncoding.Utf16Le => bytes[at] | (bytes[at + 1] << 8),
        ViewerEncoding.Utf16Be => (bytes[at] << 8) | bytes[at + 1],
        _ => bytes[at],
    };

    public static IReadOnlyList<ViewerLine> Lines(
        ReadOnlySpan<byte> bytes,
        long offset,
        ViewerEncoding encoding,
        int wrapColumns,
        bool atEnd)
    {
        if (!atEnd && encoding is ViewerEncoding.Utf16Le or ViewerEncoding.Utf16Be)
        {
            // A window that stops inside a unit: the half unit is the next window's.
            bytes = bytes[..(bytes.Length & ~1)];
        }

        // The BOM is the file's only at its start.
        int skip = offset == 0 ? MarkLength(bytes, encoding) : 0;
        (string text, int[] byteAt) = WithOffsets(bytes, skip, encoding);

        List<ViewerLine> lines = [];
        var lineText = new StringBuilder();
        int lineStart = 0;
        int columns = 0;
        int lead = 0;

        void Emit(int endChar, int terminator, int nextLead = 0)
        {
            if (endChar > lineStart || terminator > 0)
            {
                lines.Add(new ViewerLine(
                    offset + byteAt[lineStart],
                    byteAt[endChar] - byteAt[lineStart],
                    lineText.ToString(),
                    terminator > 0,
                    lead));
            }

            lineStart = endChar;
            lineText.Clear();
            columns = 0;
            lead = nextLead;
        }

        for (int i = 0; i < text.Length;)
        {
            char character = text[i];
            if (character is '\r' or '\n')
            {
                int chars = character == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
                int terminator = byteAt[i + chars] - byteAt[i];
                i += chars;
                Emit(i, terminator);
                continue;
            }

            int added;
            bool tab = character == '\t';
            if (tab)
            {
                added = TabWidth - (columns % TabWidth);
            }
            else
            {
                added = 1;
            }

            // A surrogate pair is one character: a row never ends between its units.
            int units = char.IsHighSurrogate(character) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            i += units;
            for (int at = 0; at < added; at++)
            {
                if (tab)
                {
                    lineText.Append(' ');
                }
                else
                {
                    lineText.Append(text, i - units, units);
                }

                columns++;
                if ((wrapColumns > 0 && columns >= wrapColumns) || lineText.Length >= MaxLine)
                {
                    Emit(i, 0, added - at - 1);
                }
            }
        }

        if (atEnd && lineStart < text.Length)
        {
            Emit(text.Length, 0);
        }

        return lines;
    }

    /// <summary>
    /// The offset of the piece to read around <paramref name="top"/>: a piece
    /// of 64 KiB behind and 64 KiB ahead (PLAN.md 7.1).
    /// </summary>
    public static (long Start, int Count) Window(long top, long length)
    {
        long start = Math.Max(0, top - LookBack);
        long count = Math.Min(2L * LookBack, Math.Max(0, length - start));
        return (start, (int)Math.Min(int.MaxValue, count));
    }

    /// <summary>The text of <paramref name="bytes"/> past the first <paramref name="skip"/>, and the byte each of its characters starts at, the end last.</summary>
    private static (string Text, int[] ByteAt) WithOffsets(ReadOnlySpan<byte> bytes, int skip, ViewerEncoding encoding)
    {
        if (encoding == ViewerEncoding.Utf8)
        {
            return Utf8WithOffsets(bytes, skip);
        }

        string text = DecodeUnits(bytes[skip..], encoding);
        int[] byteAt = new int[text.Length + 1];
        byteAt[0] = skip;
        int unit = encoding is ViewerEncoding.Utf16Le or ViewerEncoding.Utf16Be ? 2 : 1;
        for (int i = 0; i < text.Length; i++)
        {
            byteAt[i + 1] = Math.Min(byteAt[i] + unit, bytes.Length);
        }

        return (text, byteAt);
    }

    /// <summary>
    /// Where the bytes of a row are in its text: for each character of
    /// <paramref name="bytes"/> (the row's own) the byte it starts at and its
    /// place in <paramref name="row"/>'s text, the end last. A tab takes up to
    /// eight places, counted as <see cref="Lines"/> counts them.
    /// </summary>
    internal static (int[] ByteAt, int[] ColumnAt) Columns(ReadOnlySpan<byte> bytes, ViewerLine row, ViewerEncoding encoding)
    {
        (string text, int[] byteAt) = WithOffsets(bytes, 0, encoding);
        int[] columnAt = new int[text.Length + 1];
        int at = row.Lead;
        int columns = row.Lead;
        for (int i = 0; i < text.Length; i++)
        {
            columnAt[i] = Math.Min(at, row.Text.Length);
            int added = text[i] == '\t' ? TabWidth - (columns % TabWidth) : 1;
            at += added;

            // A surrogate pair is two places in the text and one column for the tabs.
            if (!(char.IsLowSurrogate(text[i]) && i > 0 && char.IsHighSurrogate(text[i - 1])))
            {
                columns += added;
            }
        }

        columnAt[^1] = Math.Min(at, row.Text.Length);
        return (byteAt[..columnAt.Length], columnAt);
    }

    /// <summary>UTF-8 as the viewer shows it, a broken byte as one U+FFFD, and the byte each character starts at; the array may be longer than the text.</summary>
    internal static (string Text, int[] ByteAt) Utf8WithOffsets(ReadOnlySpan<byte> bytes, int skip)
    {
        // The characters and their byte offsets are written into buffers: one
        // string per character was most of the viewer's work a step (G-5). A
        // decoded character never takes more bytes than the input has, so the
        // input length bounds both arrays.
        char[] characters = new char[bytes.Length - skip];
        int[] starts = new int[bytes.Length - skip + 1];
        starts[0] = skip;
        int at = skip;
        int count = 0;
        while (at < bytes.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf8(bytes[at..], out Rune rune, out int consumed);
            if (status != OperationStatus.Done || consumed <= 0)
            {
                rune = Rune.ReplacementChar;
                consumed = 1;
            }

            at += consumed;
            if (rune.Value <= 0xFFFF)
            {
                characters[count++] = (char)rune.Value;
            }
            else
            {
                // Two UTF-16 units, each with the byte offset it starts at.
                _ = rune.EncodeToUtf16(characters.AsSpan(count, 2));
                starts[count + 1] = at - 2;
                count += 2;
            }

            starts[count] = at;
        }

        return (new string(characters, 0, count), starts);
    }

    /// <summary>
    /// The text between two places in <paramref name="rows"/>, each a row (by
    /// its offset) and a column in it: lines are joined with CR LF, and rows
    /// that only wrapped are joined with nothing.
    /// </summary>
    public static string Selected(IReadOnlyList<ViewerLine> rows, (long Row, int Column) from, (long Row, int Column) to)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (from.Row > to.Row || (from.Row == to.Row && from.Column > to.Column))
        {
            (from, to) = (to, from);
        }

        var text = new StringBuilder();
        foreach (ViewerLine row in rows)
        {
            if (row.Offset < from.Row || row.Offset > to.Row)
            {
                continue;
            }

            int start = row.Offset == from.Row ? Math.Clamp(from.Column, 0, row.Text.Length) : 0;
            int end = row.Offset == to.Row ? Math.Clamp(to.Column, 0, row.Text.Length) : row.Text.Length;
            if (end > start)
            {
                text.Append(row.Text, start, end - start);
            }

            if (row.Offset != to.Row && row.EndsLine)
            {
                text.Append("\r\n");
            }
        }

        return text.ToString();
    }

    public static long LineStart(ReadOnlySpan<byte> before, long offset, ViewerEncoding encoding)
    {
        int perChar = encoding is ViewerEncoding.Utf16Le or ViewerEncoding.Utf16Be ? 2 : 1;
        ReadOnlySpan<byte> tail = before.Length > LookBack ? before[^LookBack..] : before;
        long baseOffset = offset - tail.Length;
        for (int i = tail.Length - perChar; i >= 0; i -= perChar)
        {
            char character = perChar == 2
                ? (char)(encoding == ViewerEncoding.Utf16Le ? tail[i] | (tail[i + 1] << 8) : (tail[i] << 8) | tail[i + 1])
                : (char)tail[i];
            if (character is '\n' or '\r')
            {
                return baseOffset + i + perChar;
            }
        }

        return baseOffset == 0 ? 0 : baseOffset;
    }

    public static string Status(string name, long size, long shownEnd, ViewerEncoding encoding, bool wrap)
    {
        long percent = size <= 0 ? 100 : Math.Min(100, (shownEnd * 100) / size);
        return $"{name} · {FileText.Size(size)} · {percent} % · {Label(encoding)} · {(wrap ? "wrap on" : "wrap off")}";
    }


    private static bool HasPrefix(ReadOnlySpan<byte> bytes, byte first, byte second, byte third = 0)
    {
        int count = third == 0 ? 2 : 3;
        if (bytes.Length < count || bytes[0] != first || bytes[1] != second)
        {
            return false;
        }

        return count == 2 || bytes[2] == third;
    }

    private static bool IsUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            for (int trim = 1; trim <= 3 && trim < bytes.Length; trim++)
            {
                try
                {
                    _ = StrictUtf8.GetString(bytes[..^trim]);
                    return true;
                }
                catch (DecoderFallbackException)
                {
                }
            }

            return false;
        }
    }
}
