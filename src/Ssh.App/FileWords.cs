using System.Globalization;
using System.Runtime.InteropServices;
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

        return Match(pattern, name, ignoreCase);
    }

    /// <summary>
    /// <c>*</c> and <c>?</c> over the whole name; a leading dot is an ordinary
    /// character, as a copy filter takes names (PLAN.md 7.1).
    /// </summary>
    public static bool MatchesWhole(string pattern, string name, bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(name);
        return Match(pattern, name, ignoreCase);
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
    /// The line that takes a shell to a server's folder, or null for a folder that no quotes make safe. Nobody knows
    /// which shell reads it, so it is one that sh, bash, zsh, fish, csh, PowerShell and cmd all read alike: double
    /// quotes, and in them nothing that any of these acts on (PLAN.md 7.1).
    /// </summary>
    public static string? ShellLine(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);

        // PowerShell ends a string at the curly double quotes too; a name with U+FFFD is not UTF-8 there, and has another name.
        const string Refused = "\"$`\\!%\u201C\u201D\u201E\uFFFD";
        if (!folder.StartsWith('/') || folder.Any(c => char.IsControl(c) || Refused.Contains(c)))
        {
            return null;
        }

        if (folder.Length < 3 || !char.IsAsciiLetter(folder[1]) || folder[2] != ':' || (folder.Length > 3 && folder[3] != '/'))
        {
            return $"cd \"{folder}\"";
        }

        // A Windows server's /C:/…: cd stays on the drive it is on in cmd, pushd does not. PowerShell takes [ ] for a pattern.
        return folder.AsSpan().IndexOfAny('[', ']') >= 0 ? null
            : $"pushd \"{folder[1..]}{(folder.Length == 3 ? "/" : string.Empty)}\"";
    }

    /// <summary>
    /// A character that takes no room or looks like none: two names that differ only in one look alike. Not U+200C and
    /// U+200D, which Persian names and joined emoji need.
    /// </summary>
    private static bool IsUnseen(char c) => c is '\u200B' or '\u2060' or '\uFEFF' or '\u00AD' or '\u3164';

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
    /// Control characters, direction marks and characters nobody sees are shown, never obeyed: <c>\x1B</c>,
    /// <c>\u202E</c>, <c>\u200B</c>.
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
            else if (IsDirectionMark(character) || IsUnseen(character))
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

    /// <summary>What Windows' refusal of a name is called; a copy that knows more says that instead.</summary>
    internal const string NoSuchName = "Windows takes no such name";

    internal const string PathTooLong = "the path is too long";

    /// <summary>What .NET says, without the path it puts between quotes, and what Windows says, each with the words for it here.</summary>
    private static readonly Dictionary<string, string> ShortReasons = MakeShortReasons();

    private static Dictionary<string, string> MakeShortReasons()
    {
        const string NotThere = "it is not there";
        const string NotAllowed = "Windows does not allow it";
        const string OpenElsewhere = "it is open in another program";
        const string AlreadyThere = "already there";
        const string NetworkNotThere = "the network name is not there";
        const string NetworkGone = "the network name is gone";
        const string NoAnswer = "the network does not answer";
        const string Full = "the disk is full";
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Could not find file"] = NotThere,
            ["Could not find a part of the path"] = NotThere,
            ["Unable to find the specified file"] = NotThere,
            ["Access to the path is denied"] = NotAllowed,
            ["Attempted to perform an unauthorized operation"] = NotAllowed,
            ["The process cannot access the file because it is being used by another process"] = OpenElsewhere,
            ["The file already exists"] = AlreadyThere,
            ["Cannot create because a file or directory with the same name already exists"] = AlreadyThere,
            ["The path is too long, or a component of the specified path is too long"] = PathTooLong,
            ["Client not connected"] = "connection lost",
        };

        // Windows' own sentences are in its language, so they are asked of it by their numbers (winerror.h).
        foreach ((int error, string words) in new[]
        {
            (2, NotThere), (3, NotThere), (15, NotThere), (5, NotAllowed), (32, OpenElsewhere), (33, OpenElsewhere),
            (80, AlreadyThere), (183, AlreadyThere), (206, PathTooLong), (19, "the disk is write-protected"), (21, "the drive is not ready"),
            (39, Full), (112, Full), (53, NetworkNotThere), (67, NetworkNotThere), (55, NetworkGone), (64, NetworkGone),
            (59, NoAnswer), (121, NoAnswer), (1231, NoAnswer), (123, NoSuchName), (267, "it is not a folder"),
        })
        {
            reasons[Marshal.GetPInvokeErrorMessage(error).Trim().TrimEnd('.')] = words;
        }

        return reasons;
    }

    /// <summary>
    /// Why something did not work, on one line and for a line that has named the file or folder already: the sentences of
    /// .NET and SSH.NET say the path once more, and the reason after it is what a narrow line cuts off. The common ones are
    /// said shortly; one that is not known stays as it came, but for a path hung on its end. By its text and not by its
    /// kind, as many a reason has been through another exception on its way here.
    /// </summary>
    public static string Reason(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string line = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        string bare = line;
        int open = line.IndexOf('\'', StringComparison.Ordinal);
        int close = line.LastIndexOf('\'');
        if (open >= 0 && close > open)
        {
            string before = line[..open].TrimEnd();
            string after = line[(close + 1)..];
            if (after is "" or "." && Array.Find([" :", " Path:"], end => before.EndsWith(end, StringComparison.Ordinal)) is { } hung)
            {
                // The sentence stands whole before it: "The device is not ready. : 'E:\'", "No such file. Path: '/x'."
                line = before[..^hung.Length].TrimEnd('.', ' ');
                bare = line;
            }
            else
            {
                bare = before + after;
            }
        }

        return ShortReasons.GetValueOrDefault(bare.TrimEnd('.'), line);
    }

    private static bool Match(string pattern, string name, bool ignoreCase)
    {
        int p = 0;
        int n = 0;

        // Only the last * is gone back to, each time one letter further on: what the ones before it took can stay
        // as short as it is. Trying every place of each of them took seconds for one long name.
        int afterStar = -1;
        int from = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                afterStar = ++p;
                from = n;
                if (p == pattern.Length)
                {
                    return true;
                }
            }
            else if (p < pattern.Length && (pattern[p] == '?' || Same(pattern[p], name[n], ignoreCase)))
            {
                p++;
                n++;
            }
            else if (afterStar >= 0)
            {
                p = afterStar;
                n = ++from;
            }
            else
            {
                return false;
            }
        }

        return pattern.AsSpan(p).IndexOfAnyExcept('*') < 0;
    }

    private static bool Same(char left, char right, bool ignoreCase) =>
        ignoreCase
            ? char.ToUpperInvariant(left) == char.ToUpperInvariant(right)
            : left == right;
}
