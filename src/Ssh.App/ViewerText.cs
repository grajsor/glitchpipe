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

public readonly record struct ViewerLine(long Offset, int Bytes, string Text);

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
    private static readonly string Controls = " ☺☻♥♦♣♠•◘○◙♂♀♪♫☼►◄↕‼¶§▬↨↑↓→←∟↔▲▼";

    static ViewerText()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp437 = Encoding.GetEncoding(437);
        Windows1252 = Encoding.GetEncoding(1252);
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
        switch (encoding)
        {
            case ViewerEncoding.Cp437:
                var text = new StringBuilder(bytes.Length);
                foreach (byte value in bytes)
                {
                    if (value == 0x7F)
                    {
                        text.Append('⌂');
                    }
                    else if (value is >= 0x01 and <= 0x1F)
                    {
                        text.Append(Controls[value]);
                    }
                    else
                    {
                        text.Append(Cp437.GetString([value]));
                    }
                }

                return text.ToString();
            case ViewerEncoding.Windows1252:
                return Windows1252.GetString(bytes);
            case ViewerEncoding.Utf16Le:
                ReadOnlySpan<byte> le = HasPrefix(bytes, 0xFF, 0xFE) ? bytes[2..] : bytes;
                return Encoding.Unicode.GetString(le);
            case ViewerEncoding.Utf16Be:
                ReadOnlySpan<byte> be = HasPrefix(bytes, 0xFE, 0xFF) ? bytes[2..] : bytes;
                return Encoding.BigEndianUnicode.GetString(be);
            default:
                ReadOnlySpan<byte> utf8 = HasPrefix(bytes, 0xEF, 0xBB, 0xBF) ? bytes[3..] : bytes;
                return Utf8.GetString(utf8);
        }
    }

    public static IReadOnlyList<ViewerLine> Lines(
        ReadOnlySpan<byte> bytes,
        long offset,
        ViewerEncoding encoding,
        int wrapColumns,
        bool atEnd)
    {
        int skip = encoding switch
        {
            ViewerEncoding.Utf8 when HasPrefix(bytes, 0xEF, 0xBB, 0xBF) => 3,
            ViewerEncoding.Utf16Le when HasPrefix(bytes, 0xFF, 0xFE) => 2,
            ViewerEncoding.Utf16Be when HasPrefix(bytes, 0xFE, 0xFF) => 2,
            _ => 0,
        };
        int perChar = encoding is ViewerEncoding.Utf16Le or ViewerEncoding.Utf16Be ? 2 : 1;
        List<ViewerLine> lines = [];
        var text = new StringBuilder();
        long lineOffset = offset + skip;
        int lineBytes = 0;
        int columns = 0;
        int index = skip;

        void Emit(bool endOfLine, int terminator)
        {
            if (text.Length == 0 && !endOfLine)
            {
                return;
            }

            lines.Add(new ViewerLine(lineOffset, lineBytes + terminator, text.ToString()));
            lineOffset += lineBytes + terminator;
            lineBytes = 0;
            columns = 0;
            text.Clear();
        }

        while (index < bytes.Length)
        {
            char character;
            if (perChar == 2)
            {
                if (index + 1 >= bytes.Length)
                {
                    break;
                }

                character = encoding == ViewerEncoding.Utf16Le
                    ? (char)(bytes[index] | (bytes[index + 1] << 8))
                    : (char)((bytes[index] << 8) | bytes[index + 1]);
            }
            else if (bytes[index] is 0x09 or 0x0A or 0x0D)
            {
                character = (char)bytes[index];
            }
            else
            {
                character = Decode(bytes[index..(index + 1)], encoding)[0];
            }

            if (character is '\r' or '\n')
            {
                int terminator = perChar;
                if (character == '\r' && index + perChar < bytes.Length)
                {
                    char next = perChar == 2
                        ? encoding == ViewerEncoding.Utf16Le
                            ? (char)(bytes[index + 2] | (bytes[index + 3] << 8))
                            : (char)((bytes[index + 2] << 8) | bytes[index + 3])
                        : (char)bytes[index + perChar];
                    if (next == '\n')
                    {
                        terminator += perChar;
                    }
                }

                index += terminator;
                Emit(endOfLine: true, terminator);
                continue;
            }

            int consumed = perChar;
            if (perChar == 1 && encoding == ViewerEncoding.Utf8)
            {
                int length = character < 0x80 ? 1 : character < 0x800 ? 2 : 3;
                consumed = Math.Min(length, bytes.Length - index);
            }

            string piece;
            int added;
            if (character == '\t')
            {
                added = TabWidth - (columns % TabWidth);
                piece = new string(' ', added);
            }
            else
            {
                added = 1;
                piece = character.ToString();
            }

            index += consumed;
            lineBytes += consumed;

            if (!atEnd && index >= bytes.Length && character != '\n')
            {
                // The line is unfinished: it is not shown until its end is read.
                continue;
            }

            for (int i = 0; i < piece.Length; i++)
            {
                text.Append(piece[i]);
                columns++;
                if ((wrapColumns > 0 && columns >= wrapColumns) || text.Length >= MaxLine)
                {
                    long chunkStart = lineOffset;
                    int chunkBytes = lineBytes;
                    lines.Add(new ViewerLine(chunkStart, chunkBytes, text.ToString()));
                    lineOffset += chunkBytes;
                    lineBytes = 0;
                    columns = 0;
                    text.Clear();
                }
            }
        }

        if (atEnd && text.Length > 0)
        {
            Emit(endOfLine: false, terminator: 0);
        }

        return lines;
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
