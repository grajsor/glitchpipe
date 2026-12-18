using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Ssh.App;

/// <summary>
/// Install Public Key… (PLAN.md 2.3): the <c>.pub</c> line a key file has, kept
/// to what is safe to send, and the command that adds it to the server's
/// <c>~/.ssh/authorized_keys</c> as <c>ssh-copy-id</c> does.
/// </summary>
public static partial class PublicKeyInstall
{
    /// <summary>What the command prints when it added the line.</summary>
    public const string Added = "fkshh-key-added";

    /// <summary>What the command prints when the key was there already.</summary>
    public const string Already = "fkshh-key-already";

    /// <summary>
    /// The public line beside <paramref name="keyPath"/> (its <c>.pub</c>), or
    /// null with <paramref name="refusal"/>.
    /// </summary>
    public static string? Read(string keyPath, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(keyPath);
        string pub = keyPath + ".pub";
        if (!File.Exists(pub))
        {
            refusal = $"no {Path.GetFileName(keyPath)}.pub beside the key";
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(pub);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            refusal = $"cannot read {Path.GetFileName(pub)}: {ex.Message}";
            return null;
        }

        string? line = Clean(text);
        refusal = line is null ? $"{Path.GetFileName(pub)} is not a public key line" : null;
        return line;
    }

    /// <summary>
    /// <c>type base64 comment</c> from a <c>.pub</c>'s first line, the comment
    /// kept to letters, digits and <c>@._-</c> (nothing a shell reads); null when
    /// it is not a public key line.
    /// </summary>
    public static string? Clean(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string first = text.Split('\n')[0].Trim();
        Match match = PublicLine().Match(first);
        if (!match.Success)
        {
            return null;
        }

        string comment = new([.. match.Groups["comment"].Value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '_' or '-')]);
        return comment.Length > 0
            ? $"{match.Groups["type"].Value} {match.Groups["key"].Value} {comment}"
            : $"{match.Groups["type"].Value} {match.Groups["key"].Value}";
    }

    /// <summary>
    /// The command, for the login shell to start a POSIX <c>sh</c>: under
    /// <c>umask 077</c> it makes <c>~/.ssh</c> and the file when missing, adds a
    /// line break when the file does not end with one, and adds the line unless
    /// its key is there already, printing <see cref="Added"/> or
    /// <see cref="Already"/>. <paramref name="line"/> comes from
    /// <see cref="Clean"/>, so it holds no quote and no character a shell reads.
    /// </summary>
    public static string Command(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (Clean(line) != line)
        {
            throw new ArgumentException("not a cleaned public key line", nameof(line));
        }

        string[] parts = line.Split(' ');
        string key = parts[0] + " " + parts[1];
        var script = new StringBuilder();
        script.Append("umask 077; d=\"$HOME/.ssh\"; f=\"$d/authorized_keys\"; ");
        script.Append("mkdir -p \"$d\" && touch \"$f\" || exit 1; ");
        script.Append(CultureInfo.InvariantCulture, $"if grep -v \"^[[:space:]]*#\" \"$f\" | grep -qF \"{key}\"; then echo {Already}; exit 0; fi; ");
        script.Append("if [ -s \"$f\" ] && [ -n \"$(tail -c1 \"$f\")\" ]; then echo >> \"$f\"; fi; ");
        script.Append(CultureInfo.InvariantCulture, $"echo \"{line}\" >> \"$f\" && echo {Added}");
        return $"sh -c '{script}'";
    }

    [GeneratedRegex(@"^(?<type>ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(256|384|521)|sk-ssh-ed25519@openssh\.com|sk-ecdsa-sha2-nistp256@openssh\.com) (?<key>[A-Za-z0-9+/]+={0,3})(\s+(?<comment>.*))?$")]
    private static partial Regex PublicLine();
}
