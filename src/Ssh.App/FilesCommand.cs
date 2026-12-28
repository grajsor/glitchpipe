using System.Text.RegularExpressions;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// A session's own file command (PLAN.md 3.4, 7.1), such as <c>sudo /usr/lib/openssh/sftp-server</c>, run instead of
/// the server's SFTP. Empty means the server's.
/// </summary>
internal static partial class FilesCommand
{
    public const int MaxLength = 200;

    public const string Rule = "files command: at most 200 characters, no control characters";

    /// <summary>Every refusal of a command begins with this, because the fix is in the session's form.</summary>
    private const string Words = "the files command";

    public static bool IsValid(string command) => command.Length <= MaxLength && !command.Any(char.IsControl);

    /// <summary>
    /// <c>root</c> for sudo and doas, or the <c>-u</c> account; null for other commands. Read from the text, not asked
    /// of the server.
    /// </summary>
    public static string? UserOf(string command)
    {
        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0 || words[0][(words[0].LastIndexOf('/') + 1)..] is not ("sudo" or "doas"))
        {
            return null;
        }

        // The options that take a word of their own, which is no user and not the command.
        string withWord = words[0].EndsWith("doas", StringComparison.Ordinal) ? "C" : "CDghpRrTt";
        string? user = null;
        bool group = false;
        for (int at = 1; at < words.Length && words[at].StartsWith('-') && words[at] != "--"; at++)
        {
            string option = words[at];
            string? named = null;
            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                string[] parts = option.Split('=', 2);
                if (parts[0] is not ("--user" or "--group" or "--chdir" or "--chroot" or "--close-from" or "--command-timeout"
                    or "--host" or "--prompt" or "--role" or "--type"))
                {
                    continue;
                }

                string word = parts.Length > 1 ? parts[1] : words.ElementAtOrDefault(++at) ?? string.Empty;
                named = parts[0] == "--user" ? word : null;
                group |= parts[0] == "--group";
            }
            else
            {
                // Letters can stand together, and the last one's word right after it: -nu www-data, -nuwww-data.
                int letter = option.AsSpan(1).IndexOfAny(withWord + "u") + 1;
                if (letter == 0)
                {
                    continue;
                }

                string word = letter + 1 < option.Length ? option[(letter + 1)..] : words.ElementAtOrDefault(++at) ?? string.Empty;
                named = option[letter] == 'u' ? word : null;
                group |= option[letter] == 'g';
            }

            if (named is not null)
            {
                user = named.Trim('"', '\'') is "0" or "#0" ? "root" : named.Trim('"', '\'');
            }
        }

        // With a group and no user sudo stays with the account that logged in.
        user ??= group ? string.Empty : "root";
        return UserPattern().IsMatch(user) ? user : null;
    }

    /// <summary>The result is empty without a command.</summary>
    public static string MarkOf(string command) =>
        command.Length == 0 ? string.Empty : UserOf(command) is { } user ? $"as {user}" : "own command";

    /// <summary>Whether a refusal is the command's, not the connection's.</summary>
    public static bool IsRefusal(string? refusal) => refusal?.StartsWith(Words, StringComparison.Ordinal) == true;

    /// <summary>Why the command gave no files, with what it said itself; null for what is not the command's doing.</summary>
    public static string? Refusal(Exception ex) => ex switch
    {
        SftpCommandException { Output.Length: > 0 } text => $"{Words} printed text first{Said(Lines(text.Output).FirstOrDefault(), "“", "”")} · it must print nothing",
        SftpCommandException { ErrorOutput: var errors } when Lines(errors).LastOrDefault() is { } last => $"{Words} ended{Said(last)}",
        SftpCommandException { ExitStatus: { } status } => $"{Words} ended with {status}",
        SftpCommandException => $"{Words} ended",
        SshOperationTimeoutException => $"{Words} did not answer · does it ask for a password?",
        NotSupportedException => $"{Words} speaks a version of SFTP this app does not",
        SftpException => $"{Words} did not give its folder · {Session.ServerWords(ex.Message)}",
        SshException when ex.Message.StartsWith("The command was refused", StringComparison.Ordinal) => $"{Words} was refused by the server",
        SshException when ex.Message == Session.UnreadableMessage => $"{Words} answered with something else than SFTP",
        _ => null,
    };

    private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Said(string? line, string open = "", string close = "") =>
        line is null ? string.Empty : $" · {open}{Session.ServerWords(line)}{close}";

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,31}$")]
    private static partial Regex UserPattern();
}
