using System.Globalization;
using System.Text;

namespace Ssh.App;

/// <summary>
/// One word of the command line: its text, whether any of it was quoted, where it
/// starts and ends, what of it stood outside quotes (each quoted part is only its
/// opening quote there), and whether its last quote was never closed.
/// </summary>
public sealed record FileWord(string Text, bool Quoted, int Start, int End = 0, string Bare = "", bool Open = false);

/// <summary>
/// The command line's words, wildcards, quoting and the safe text it prints
/// (PLAN.md 7.1). A backslash is an ordinary character, as it is in a Windows
/// path; only spaces and tabs separate words.
/// </summary>
public static class FileWords
{
    /// <summary>Why a server file that is there did not open, when the server only said "Failure".</summary>
    public const string CouldNotOpen = "the server could not open it, it may be in use";

    /// <summary>Why an upload ended when the server only said "Failure" to a write or to the close: SFTP has no code for a full disk.</summary>
    public const string CouldNotWrite = "the server could not write it, its disk may be full or your quota used up";

    /// <summary>
    /// The sign in the word that a shell reads as its own, or null: what follows it is
    /// another command or a file there, and would be a name here. <c>a&amp;b</c> is a name;
    /// <c>a&gt; b</c> is a shell's too.
    /// </summary>
    public static string? ShellSign(FileWord word)
    {
        ArgumentNullException.ThrowIfNull(word);
        string bare = word.Bare;
        return Array.Find(["&&", "||", ";"], sign => bare.Contains(sign, StringComparison.Ordinal))
            ?? Array.Find(
                [">>", ">", "<", "&", "|"],
                sign => bare.StartsWith(sign, StringComparison.Ordinal) || bare.EndsWith(sign, StringComparison.Ordinal))
            ?? (bare == "#" ? bare : null);
    }

    public static IReadOnlyList<FileWord> Split(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var words = new List<FileWord>();
        int i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
            {
                i++;
            }

            if (i >= line.Length)
            {
                break;
            }

            // A word runs to the next blank, as in a shell: `"my dir"/*` is one word,
            // never `my dir` and `/*`. Any quoted part makes the whole word literal.
            int start = i;
            var text = new StringBuilder();
            var bare = new StringBuilder();
            bool quoted = false;
            bool open = false;

            // A quoted ~ alone is a name, not home: "~" is ./~ (review F021).
            // "~/my dir" (and "~\my dir" of this PC), as Tab writes a home path with a blank, stays home; "~"/x does not.
            bool tildeQuoted = line[i] is '"' or '\'' && i + 1 < line.Length && line[i + 1] == '~';
            while (i < line.Length && line[i] != ' ' && line[i] != '\t')
            {
                if (line[i] is '"' or '\'')
                {
                    char quote = line[i++];
                    quoted = true;
                    bare.Append(quote);
                    while (i < line.Length && line[i] != quote)
                    {
                        text.Append(line[i++]);
                    }

                    open = i >= line.Length;
                    if (!open)
                    {
                        i++;
                    }
                    else
                    {
                        // Blanks after a name whose quote is still open are nobody's: a name that ends in one is closed.
                        while (text.Length > 0 && text[^1] is ' ' or '\t')
                        {
                            text.Length--;
                        }
                    }

                    continue;
                }

                bare.Append(line[i]);
                text.Append(line[i++]);
            }

            bool literalTilde = tildeQuoted && (text.Length == 1 || text[1] is not ('/' or '\\') || line[start + 2] == line[start]);
            words.Add(new FileWord(literalTilde ? "./" + text : text.ToString(), quoted, start, i, bare.ToString(), open));
        }

        return words;
    }

    /// <summary><c>*</c> or <c>?</c> in the last part of the path; never in a quoted word.</summary>
    public static bool HasWildcard(FileWord word)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (word.Quoted)
        {
            return false;
        }

        int slash = word.Text.LastIndexOfAny('/', '\\');
        ReadOnlySpan<char> last = slash < 0 ? word.Text.AsSpan() : word.Text.AsSpan(slash + 1);
        return last.IndexOfAny('*', '?') >= 0;
    }

    /// <summary><c>*</c> and <c>?</c> only; a leading dot is matched only by a dot.</summary>
    public static bool Matches(string pattern, string name, bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length > 0 && name[0] == '.' && (pattern.Length == 0 || pattern[0] != '.'))
        {
            return false;
        }

        return Match(pattern, 0, name, 0, ignoreCase);
    }

    /// <summary>
    /// <c>*</c> and <c>?</c> over the whole name; a leading dot is an ordinary
    /// character, as a copy filter takes names (PLAN.md 7.1).
    /// </summary>
    public static bool MatchesWhole(string pattern, string name, bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(name);
        return Match(pattern, 0, name, 0, ignoreCase);
    }

    /// <summary>The name as it may be typed: no quotes when it needs none, else <c>"</c> or <c>'</c>.</summary>
    public static string? Quote(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        foreach (char character in name)
        {
            if (char.IsControl(character))
            {
                return null;
            }
        }

        // Not "~": with a / after it, as Tab leaves a folder, that is home (review FT-1).
        if (name == "~")
        {
            return "./~";
        }

        bool doubleQuote = name.Contains('"');
        bool singleQuote = name.Contains('\'');
        if (doubleQuote && singleQuote)
        {
            return null;
        }

        if (doubleQuote)
        {
            return "'" + name + "'";
        }

        if (singleQuote)
        {
            return "\"" + name + "\"";
        }

        if (name.Length == 0)
        {
            return "\"\"";
        }

        // Quoted, too, when bare it would be a wildcard or an option (review F022),
        // or a line with it would be refused.
        bool needs = name.Contains(' ') || name.AsSpan().IndexOfAny('*', '?') >= 0 || name[0] == '-' ||
            FileCommands.Refusal($"rm {name} ", Split($"rm {name} ")) is not null;
        return needs ? "\"" + name + "\"" : name;
    }

    /// <summary>
    /// Whether <paramref name="c"/> is a direction mark: the bidi overrides and
    /// the line and paragraph separators that reorder what is read next (V10).
    /// </summary>
    public static bool IsDirectionMark(char c) =>
        c is '\u2028' or '\u2029' or '\u200E' or '\u200F' or '\u061C' ||
        (c >= '\u202A' && c <= '\u202E') ||
        (c >= '\u2066' && c <= '\u2069');

    /// <summary><c>5 marked files</c>, <c>3 marked files and 2 folders</c>; a link counts as a file.</summary>
    internal static string Marked(IReadOnlyList<FileEntry> entries)
    {
        string items = CopyDialogPage.ItemsText(entries, size: false);
        return items.Insert(items.IndexOf(' ', StringComparison.Ordinal), " marked");
    }

    /// <summary>
    /// Control characters and direction marks are shown, never obeyed: <c>\x1B</c>,
    /// <c>\u202E</c>.
    /// </summary>
    public static string Visible(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            if (character < ' ' || character == '\u007F' || (character >= '\u0080' && character <= '\u009F'))
            {
                builder.Append("\\x").Append(((int)character).ToString("X2", CultureInfo.InvariantCulture));
            }
            else if (IsDirectionMark(character))
            {
                builder.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static bool Match(string pattern, int p, string name, int n, bool ignoreCase)
    {
        while (p < pattern.Length)
        {
            char character = pattern[p];
            if (character == '*')
            {
                p++;
                while (p < pattern.Length && pattern[p] == '*')
                {
                    p++;
                }

                if (p == pattern.Length)
                {
                    return true;
                }

                for (int i = n; i <= name.Length; i++)
                {
                    if (Match(pattern, p, name, i, ignoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (n >= name.Length)
            {
                return false;
            }

            if (character == '?')
            {
                p++;
                n++;
                continue;
            }

            if (!Same(character, name[n], ignoreCase))
            {
                return false;
            }

            p++;
            n++;
        }

        return n == name.Length;
    }

    private static bool Same(char left, char right, bool ignoreCase) =>
        ignoreCase
            ? char.ToUpperInvariant(left) == char.ToUpperInvariant(right)
            : left == right;
}
