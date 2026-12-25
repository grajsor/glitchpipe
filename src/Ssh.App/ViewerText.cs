using System.Buffers;
using System.Globalization;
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

/// <param name="Text">What the row shows, one place a cell: the second cell of a wide character is <see cref="ViewerText.SecondCell"/>.</param>
/// <param name="Lead">The spaces the row starts with that are the rest of a tab the row before it holds.</param>
/// <param name="Marks">The accents that stand on a character, by the cell it starts in; null: none in this row.</param>
public readonly record struct ViewerLine(
    long Offset, int Bytes, string Text, int Lead = 0, IReadOnlyList<(int Cell, string Text)>? Marks = null);

/// <summary>How a file is read as text in the viewer (PLAN.md 7.1).</summary>
public static class ViewerText
{
    public const int MaxLine = 4096;
    public const int TabWidth = 8;
    public const int LookBack = 64 * 1024;

    /// <summary>No decoded text has a pair's second half without its first.</summary>
    internal const char SecondCell = '\uDC00';

    /// <summary>More on one character are made up to draw over the rows around it: they get cells of their own.</summary>
    private const int MostMarks = 8;

    /// <summary>
    /// The characters of 16 bits that take two cells: wide and fullwidth in Unicode's EastAsianWidth.txt. A gap between two of
    /// these with nothing assigned in it is left out. A surrogate pair is taken for wide always, as emoji and rare ideographs are.
    /// </summary>
    private static readonly (char First, char Last)[] Wide =
    [
        ('\u1100', '\u115F'), ('\u231A', '\u231B'), ('\u2329', '\u232A'), ('\u23E9', '\u23EC'), ('\u23F0', '\u23F0'),
        ('\u23F3', '\u23F3'), ('\u25FD', '\u25FE'), ('\u2614', '\u2615'), ('\u2630', '\u2637'), ('\u2648', '\u2653'), ('\u267F', '\u267F'),
        ('\u268A', '\u268F'), ('\u2693', '\u2693'), ('\u26A1', '\u26A1'), ('\u26AA', '\u26AB'), ('\u26BD', '\u26BE'), ('\u26C4', '\u26C5'),
        ('\u26CE', '\u26CE'), ('\u26D4', '\u26D4'), ('\u26EA', '\u26EA'), ('\u26F2', '\u26F3'), ('\u26F5', '\u26F5'),
        ('\u26FA', '\u26FA'), ('\u26FD', '\u26FD'), ('\u2705', '\u2705'), ('\u270A', '\u270B'), ('\u2728', '\u2728'),
        ('\u274C', '\u274C'), ('\u274E', '\u274E'), ('\u2753', '\u2755'), ('\u2757', '\u2757'), ('\u2795', '\u2797'),
        ('\u27B0', '\u27B0'), ('\u27BF', '\u27BF'), ('\u2B1B', '\u2B1C'), ('\u2B50', '\u2B50'), ('\u2B55', '\u2B55'),
        ('\u2E80', '\u303E'), ('\u3041', '\u3247'), ('\u3250', '\uA4C6'), ('\uA960', '\uA97C'),
        ('\uAC00', '\uD7A3'), ('\uF900', '\uFAD9'), ('\uFE10', '\uFE19'), ('\uFE30', '\uFE6B'), ('\uFF01', '\uFF60'),
        ('\uFFE0', '\uFFE6'),
    ];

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
        List<(int Cell, string Text)>? marks = null;
        int lineStart = 0;
        int lead = 0;

        bool Fits(int cells) =>
            lineText.Length + cells <= MaxLine && (wrapColumns <= 0 || lineText.Length + cells <= wrapColumns);

        void Emit(int endChar, int terminator, int nextLead = 0)
        {
            if (endChar > lineStart || terminator > 0)
            {
                lines.Add(new ViewerLine(
                    offset + byteAt[lineStart],
                    byteAt[endChar] - byteAt[lineStart],
                    lineText.ToString(),
                    lead,
                    marks));
            }

            lineStart = endChar;
            lineText.Clear();
            marks = null;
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

            if (character == '\t')
            {
                if (!Fits(1))
                {
                    Emit(i, 0);
                }

                i++;
                for (int left = TabWidth - (lineText.Length % TabWidth); left > 0; left--)
                {
                    if (!Fits(1))
                    {
                        Emit(i, 0, left);
                    }

                    lineText.Append(' ');
                }

                continue;
            }

            // A row never ends inside a character.
            (int own, int all, int cells) = CharacterAt(text, i);
            if (!Fits(cells) && lineText.Length > 0)
            {
                Emit(i, 0);
            }

            if (all > own)
            {
                (marks ??= []).Add((lineText.Length, text.Substring(i + own, all - own)));
            }

            lineText.Append(text, i, own);
            if (cells > own)
            {
                lineText.Append(SecondCell);
            }

            i += all;
        }

        if (atEnd && lineStart < text.Length)
        {
            Emit(text.Length, 0);
        }

        return lines;
    }

    /// <summary>What one character on the screen is made of: its own units, those with the accents that stand on it, and its cells.</summary>
    private static (int Own, int All, int Cells) CharacterAt(string text, int at)
    {
        int own = char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]) ? 2 : 1;
        int all = own;
        while (text[at] != ' ' && all < own + MostMarks && at + all < text.Length && StandsOnTheOneBefore(text[at + all]))
        {
            all++;
        }

        return (own, all, own == 2 || IsWide(text[at]) ? 2 : 1);
    }

    /// <summary>
    /// The cells of a character on the command line, from <paramref name="start"/> up to <paramref name="end"/>, by the
    /// same rule. More than two it never takes: the terminal draws an emoji that is joined of several as one.
    /// </summary>
    internal static int Cells(string text, int start, int end)
    {
        int cells = 0;
        while (start < end && cells < 2)
        {
            (_, int all, int own) = CharacterAt(text, start);
            cells += own;
            start += all;
        }

        return Math.Min(cells, 2);
    }

    /// <summary>The cells of a whole text there.</summary>
    internal static int Cells(string text)
    {
        int cells = 0;
        for (int at = 0, length; at < text.Length; at += length)
        {
            length = StringInfo.GetNextTextElementLength(text, at);
            cells += Cells(text, at, at + length);
        }

        return cells;
    }

    /// <summary>An accent, or a Hangul vowel or end that is written after its first letter. Not U+FE0F: the emoji it makes needs the cell.</summary>
    private static bool StandsOnTheOneBefore(char character) =>
        character >= '\u0300' && character != '\uFE0F' &&
        (CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ||
            character is (>= '\u1160' and <= '\u11FF') or (>= '\uD7B0' and <= '\uD7FB'));

    private static bool IsWide(char character)
    {
        (int low, int high) = (0, character < Wide[0].First ? 0 : Wide.Length);
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (character > Wide[middle].Last)
            {
                low = middle + 1;
            }
            else if (character < Wide[middle].First)
            {
                high = middle;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A part of a row as text, from one cell on and so many wide.</summary>
    internal static string Shown(ViewerLine row, int from, int cells)
    {
        int end = (int)Math.Min(row.Text.Length, (long)from + cells);

        // A character that an edge cuts is left out at the left and whole at the right.
        int first = from < end && char.IsLowSurrogate(row.Text[from]) ? from + 1 : from;
        end += end > first && end < row.Text.Length && char.IsLowSurrogate(row.Text[end]) ? 1 : 0;
        var text = new StringBuilder();
        for (int at = first; at < end; at++)
        {
            char character = row.Text[at];
            if (character != SecondCell || (at > 0 && char.IsHighSurrogate(row.Text[at - 1])))
            {
                text.Append(character);
            }

            // Behind both halves of a pair.
            int start = char.IsLowSurrogate(character) && at > 0 && char.IsHighSurrogate(row.Text[at - 1]) ? at - 1 : at;
            if (row.Marks is { } marks && !char.IsHighSurrogate(character))
            {
                foreach ((int cell, string mark) in marks)
                {
                    if (cell == start)
                    {
                        text.Append(mark);
                    }
                }
            }
        }

        return text.ToString();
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
    /// Where the characters of a row are: for each in <paramref name="bytes"/> (the row's own) the byte and the cell it
    /// starts at, the end last. An accent belongs to its letter, and a line end is one character; counted as
    /// <see cref="Lines"/> counts.
    /// </summary>
    internal static (List<int> ByteAt, List<int> CellAt) Columns(ReadOnlySpan<byte> bytes, ViewerLine row, ViewerEncoding encoding)
    {
        (string text, int[] byteAt) = WithOffsets(bytes, 0, encoding);
        List<int> starts = [];
        List<int> cellAt = [];
        int cell = row.Lead;
        for (int i = 0; i < text.Length;)
        {
            starts.Add(byteAt[i]);
            cellAt.Add(Math.Min(cell, row.Text.Length));
            if (text[i] is '\r' or '\n')
            {
                break;
            }

            if (text[i] == '\t')
            {
                cell += TabWidth - (cell % TabWidth);
                i++;
                continue;
            }

            (_, int all, int cells) = CharacterAt(text, i);
            cell += cells;
            i += all;
        }

        starts.Add(bytes.Length);
        cellAt.Add(Math.Min(cell, row.Text.Length));
        return (starts, cellAt);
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

    /// <summary>A part of the file as text to copy: as the file has it, but every line end is CR LF, and a NUL, where the clipboard's text would end, is a space.</summary>
    public static string Selected(ReadOnlySpan<byte> bytes, ViewerEncoding encoding) =>
        DecodeUnits(bytes, encoding)
            .Replace('\0', ' ')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\n", "\r\n", StringComparison.Ordinal);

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

    /// <param name="part">The file has more than this, and only so much of it is here.</param>
    public static string Status(string name, long size, long shownEnd, ViewerEncoding encoding, bool wrap, bool part = false)
    {
        long percent = size <= 0 ? 100 : Math.Min(100, (shownEnd * 100) / size);
        return $"{name} · {(part ? "first " : string.Empty)}{FileText.Size(size)} · {percent} % · {Label(encoding)} · {(wrap ? "wrap on" : "wrap off")}";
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
