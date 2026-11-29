using System.Globalization;
using System.IO;

using System.Text;
using System.Text.RegularExpressions;

namespace Ssh.App;

public sealed record SshConfigHost(
    string Name,
    string HostName,
    int Port,
    string User,
    string IdentityFile,
    IReadOnlyList<string> Notes,
    string? Refusal,
    string Jump = "")
{
    public bool IsValid => Refusal is null;
}

public sealed record SshConfigResult(
    IReadOnlyList<SshConfigHost> Hosts,
    IReadOnlyList<string> Notes);

/// <summary>
/// Reads the subset of <c>~/.ssh/config</c> the app can represent. It never
/// writes the file or starts a process: Match blocks are skipped and reported.
/// </summary>
public static class SshConfig
{
    private const int MaxIncludeDepth = 16;
    private static readonly string LocalUser = Environment.UserName;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".ssh",
        "config");

    public static string ConfiguredPath =>
        Environment.GetEnvironmentVariable("SSH_CONFIG") is { Length: > 0 } path
            ? path
            : DefaultPath;

    public static SshConfigResult Load(string? path = null)
    {
        string configPath = path ?? ConfiguredPath;
        if (!File.Exists(configPath))
        {
            return new SshConfigResult([], []);
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string baseDirectory = Path.Combine(home, ".ssh");
        var includeNotes = new List<string>();
        List<string> lines = ExpandIncludes(configPath, baseDirectory, home, 0, includeNotes);
        SshConfigResult parsed = ParseLines(lines, home);
        return parsed with { Notes = [.. includeNotes, .. parsed.Notes] };
    }

    private static SshConfigResult ParseLines(IReadOnlyList<string> lines, string home)
    {
        var blocks = new List<Block>();
        Block? current = null;
        bool matchBlocks = false;
        bool inMatch = false;
        foreach (string raw in lines)
        {
            string? withoutComment = StripComment(raw);
            if (withoutComment is null)
            {
                continue;
            }

            if (!TryDirective(withoutComment, out string? keyword, out string? value))
            {
                continue;
            }

            string key = keyword.ToLowerInvariant();
            if (key == "host")
            {
                inMatch = false;
                var patterns = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
                current = new Block(patterns);
                blocks.Add(current);
                continue;
            }

            if (key == "match")
            {
                matchBlocks = true;
                inMatch = true;
                current = null;
                continue;
            }

            if (inMatch)
            {
                continue;
            }

            current ??= AddGlobalBlock(blocks);
            current.Directives.Add((key, value));
        }

        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Block block in blocks)
        {
            foreach (string pattern in block.Patterns)
            {
                if (pattern.Length == 0 || pattern[0] == '!' ||
                    pattern.IndexOfAny(['*', '?']) >= 0)
                {
                    continue;
                }

                if (seen.Add(pattern))
                {
                    aliases.Add(pattern);
                }
            }
        }

        var hosts = aliases.Select(alias => Resolve(alias, blocks, home)).ToArray();
        var notes = new List<string>();
        if (matchBlocks)
        {
            notes.Add("Match blocks are not imported");
        }

        return new SshConfigResult(hosts, notes);
    }

    private static Block AddGlobalBlock(List<Block> blocks)
    {
        var global = new Block([]);
        blocks.Add(global);
        return global;
    }

    private static SshConfigHost Resolve(string alias, IReadOnlyList<Block> blocks, string home)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        int identityCount = 0;
        foreach (Block block in blocks)
        {
            if (!Applies(block.Patterns, alias))
            {
                continue;
            }

            foreach ((string key, string value) in block.Directives)
            {
                if (key == "identityfile")
                {
                    if (values.ContainsKey(key))
                    {
                        identityCount++;
                        continue;
                    }

                    values[key] = value;
                    continue;
                }

                if (!values.ContainsKey(key))
                {
                    values[key] = value;
                }

                switch (key)
                {
                    case "proxyjump":
                        // Only what one saved session can be: a plain alias.
                        // user@host:port forms and chains stay a note.
                        if (!IsPlainAlias(values["proxyjump"]) && !values["proxyjump"].Equals("none", StringComparison.OrdinalIgnoreCase))
                        {
                            AddNote(notes, $"ProxyJump {values["proxyjump"]} is not imported (one saved session only)");
                        }

                        break;
                    case "proxycommand":
                        AddNote(notes, "ProxyCommand is not supported");
                        break;
                    case "localforward":
                    case "remoteforward":
                    case "dynamicforward":
                        AddNote(notes, "forwarding not imported");
                        break;
                    case "certificatefile":
                        AddNote(notes, "certificates are not supported");
                        break;
                }
            }
        }

        string user = values.GetValueOrDefault("user", LocalUser);
        string hostName = ExpandHostName(values.GetValueOrDefault("hostname", alias), alias, notes);
        int port = 22;
        string? refusal = null;
        if (values.TryGetValue("port", out string? portText) &&
            (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
             port is < 1 or > 65535))
        {
            refusal = "port must be 1–65535";
        }

        string identity = string.Empty;
        if (values.TryGetValue("identityfile", out string? identityText))
        {
            identity = ExpandIdentity(identityText, hostName, alias, user, home, notes);
            if (identityCount > 0)
            {
                notes.Add($"{identityCount} more IdentityFile line(s) not imported");
            }
        }

        if (refusal is null)
        {
            var candidate = new SavedSession
            {
                Name = alias,
                Host = hostName,
                Port = port,
                User = user,
                Auth = SavedSessionAuth.Key,
                KeyPath = identity,
                Terminal = TerminalTypes.Default,
            };
            if (!SavedSession.TryValidate(candidate, out string error))
            {
                refusal = error;
            }
        }

        string jump = values.TryGetValue("proxyjump", out string? jumpText) && IsPlainAlias(jumpText) &&
            !jumpText.Equals("none", StringComparison.OrdinalIgnoreCase) ? jumpText : string.Empty;
        if (jump.Length > 0)
        {
            notes.Add($"goes through jump host {jump}");
        }

        return new SshConfigHost(alias, hostName, port, user, identity, notes, refusal, jump);
    }

    private static bool IsPlainAlias(string value) =>
        value.Length is > 0 and <= 60 && value.IndexOfAny(['@', ':', ',', ' ', '*', '?', '!', '%']) < 0;

    private static string ExpandHostName(string value, string alias, List<string> notes)
    {
        if (!TryExpand(value, alias, alias, LocalUser, null, out string expanded))
        {
            notes.Add("HostName contains a token that was not imported");
            return alias;
        }

        return expanded.Length == 0 ? alias : expanded;
    }

    private static string ExpandIdentity(
        string value,
        string hostName,
        string alias,
        string remoteUser,
        string home,
        List<string> notes)
    {
        // As in ssh: %h is the HostName, %n the alias as typed.
        if (!TryExpand(value, hostName, alias, remoteUser, home, out string expanded))
        {
            notes.Add("IdentityFile contains a token that was not imported");
            return string.Empty;
        }

        if (expanded.StartsWith("~/", StringComparison.Ordinal) ||
            expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            expanded = Path.Combine(home, expanded[2..]);
        }
        else if (expanded == "~")
        {
            expanded = home;
        }

        return expanded;
    }

    private static bool TryExpand(
        string value,
        string host,
        string alias,
        string remoteUser,
        string? home,
        out string expanded)
    {
        var result = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '%')
            {
                result.Append(value[i]);
                continue;
            }

            if (++i >= value.Length)
            {
                expanded = string.Empty;
                return false;
            }

            char token = value[i];
            switch (token)
            {
                case 'h':
                    result.Append(host);
                    break;
                case 'n':
                    result.Append(alias);
                    break;
                case 'r':
                    result.Append(remoteUser);
                    break;
                case 'u':
                    result.Append(LocalUser);
                    break;
                case 'd' when home is not null:
                    result.Append(home);
                    break;
                case '%':
                    result.Append('%');
                    break;
                default:
                    expanded = string.Empty;
                    return false;
            }
        }

        expanded = result.ToString();
        return true;
    }

    private static bool Applies(List<string> patterns, string alias)
    {
        if (patterns.Count == 0)
        {
            return true;
        }

        // As in ssh: a negated match excludes, and only a positive one includes.
        bool matched = false;
        foreach (string pattern in patterns)
        {
            if (pattern.StartsWith('!'))
            {
                if (Wildcard(pattern[1..], alias))
                {
                    return false;
                }
            }
            else if (Wildcard(pattern, alias))
            {
                matched = true;
            }
        }

        return matched;
    }

    private static bool Wildcard(string pattern, string value)
    {
        string regex = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static void AddNote(List<string> notes, string note)
    {
        if (!notes.Contains(note, StringComparer.Ordinal))
        {
            notes.Add(note);
        }
    }

    private static string? StripComment(string line)
    {
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                quoted = !quoted;
            }
            else if (line[i] == '#' && !quoted)
            {
                line = line[..i];
                break;
            }
        }

        line = line.TrimStart('\uFEFF').Trim();
        return line.Length == 0 ? null : line;
    }

    private static bool TryDirective(string line, out string keyword, out string value)
    {
        int split = 0;
        while (split < line.Length && !char.IsWhiteSpace(line[split]) && line[split] != '=')
        {
            split++;
        }

        keyword = line[..split];
        if (keyword.Length == 0)
        {
            value = string.Empty;
            return false;
        }

        value = line[split..].TrimStart('=', ' ', '\t').Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1];
        }

        return true;
    }

    private static List<string> ExpandIncludes(
        string path,
        string baseDirectory,
        string home,
        int depth,
        List<string> notes)
    {
        if (depth >= MaxIncludeDepth)
        {
            notes.Add("Include nesting stopped at 16 levels");
            return [];
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var result = new List<string>();
        foreach (string line in lines)
        {
            string? withoutComment = StripComment(line);
            if (withoutComment is not null &&
                TryDirective(withoutComment, out string keyword, out string value) &&
                keyword.Equals("include", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string include in IncludedFiles(value, baseDirectory, home, notes))
                {
                    result.AddRange(ExpandIncludes(include, baseDirectory, home, depth + 1, notes));
                }

                continue;
            }

            result.Add(line);
        }

        return result;
    }

    private static IEnumerable<string> IncludedFiles(string value, string baseDirectory, string home, List<string> notes)
    {
        string path = value.Trim();
        if (path.Length == 0)
        {
            yield break;
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(home, path[2..]);
        }

        if (!Path.IsPathRooted(path))
        {
            path = Path.Combine(baseDirectory, path);
        }

        if (PathKinds.Of(path) is PathKind.Network or PathKind.Device)
        {
            notes.Add($"include not followed: {path}");
            yield break;
        }

        string? directory = Path.GetDirectoryName(path);
        string pattern = Path.GetFileName(path);
        if (directory is null || !Directory.Exists(directory))
        {
            yield break;
        }

        if (pattern.IndexOfAny(['*', '?']) < 0)
        {
            if (File.Exists(path))
            {
                yield return path;
            }

            yield break;
        }

        foreach (string file in Directory.EnumerateFiles(directory)
                     .Where(file => Wildcard(pattern, Path.GetFileName(file)))
                     .OrderBy(file => file, StringComparer.OrdinalIgnoreCase))
        {
            yield return file;
        }
    }

    private sealed class Block(List<string> patterns)
    {
        public List<string> Patterns { get; } = patterns;

        public List<(string Key, string Value)> Directives { get; } = [];
    }
}
