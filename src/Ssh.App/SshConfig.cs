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
    string Jump = "",
    string ProxyJumpRaw = "")
{
    public bool IsValid => Refusal is null;

    public IReadOnlyList<string> Forwards { get; init; } = [];
    public int? KeepAlive { get; init; }
    public bool Compression { get; init; }
    public bool ForwardAgent { get; init; }
    public bool ForwardX11 { get; init; }
    public IReadOnlyList<KeyValuePair<string, string>> Environment { get; init; } = [];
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
        List<string> lines = ExpandIncludes(configPath, baseDirectory, home, 0, includeNotes, new IncludeBudget());
        SshConfigResult parsed = ChainImports(ParseLines(lines, home));
        return parsed with { Notes = [.. includeNotes, .. parsed.Notes] };
    }

    /// <summary>ProxyJump a,b becomes jump b when every hop's own ProxyJump names the one before it.</summary>
    private static SshConfigResult ChainImports(SshConfigResult parsed)
    {
        List<SshConfigHost> hosts = [.. parsed.Hosts];
        for (int i = 0; i < hosts.Count; i++)
        {
            SshConfigHost host = hosts[i];
            string raw = host.ProxyJumpRaw.Trim();
            if (raw.Length == 0 || raw.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] aliases = [.. raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            if (aliases.Length < 2)
            {
                continue;
            }

            bool valid = aliases.All(IsPlainAlias) &&
                hosts.FirstOrDefault(candidate => candidate.Name.Equals(aliases[0], StringComparison.OrdinalIgnoreCase)) is { } first &&
                first.ProxyJumpRaw.Trim().Length == 0;
            for (int at = 1; valid && at < aliases.Length; at++)
            {
                valid = hosts.FirstOrDefault(candidate => candidate.Name.Equals(aliases[at], StringComparison.OrdinalIgnoreCase)) is { } hop &&
                    hop.ProxyJumpRaw.Trim().Equals(aliases[at - 1], StringComparison.OrdinalIgnoreCase);
            }

            string oldNote = $"ProxyJump {raw} is not imported (one saved session only)";
            List<string> notes = [.. host.Notes.Where(note => !note.Equals(oldNote, StringComparison.Ordinal))];
            if (valid)
            {
                hosts[i] = host with { Jump = aliases[^1], Notes = notes };
            }
            else
            {
                string note = $"ProxyJump {raw} is not imported (each hop's own ProxyJump must name the one before it)";
                if (!notes.Contains(note))
                {
                    notes.Add(note);
                }

                hosts[i] = host with { Jump = string.Empty, Notes = notes };
            }
        }

        return parsed with { Hosts = hosts };
    }

    /// <summary>Marks around an included file's lines; no config line holds a NUL.</summary>
    private const string IncludeStart = "\0include-start";
    private const string IncludeEnd = "\0include-end";

    private static SshConfigResult ParseLines(IReadOnlyList<string> lines, string home)
    {
        var blocks = new List<Block>();
        Block? current = null;
        bool matchBlocks = false;
        bool inMatch = false;
        var including = new Stack<(Block? Current, bool InMatch)>();
        foreach (string raw in lines)
        {
            if (raw == IncludeStart)
            {
                including.Push((current, inMatch));
                continue;
            }

            if (raw == IncludeEnd)
            {
                if (including.TryPop(out (Block? Current, bool InMatch) outer))
                {
                    // The including block goes on, after the included ones:
                    // ssh takes a value from the first line that sets it.
                    inMatch = outer.InMatch;
                    current = outer.Current is null ? null : new Block(outer.Current.Patterns);
                    if (current is not null)
                    {
                        blocks.Add(current);
                    }
                }

                continue;
            }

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
                var patterns = Words(value);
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
        var forwards = new List<string>();
        var environment = new List<KeyValuePair<string, string>>();
        int identityCount = 0;
        foreach (Block block in blocks)
        {
            if (!Applies(block, alias))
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

                if (key is "localforward" or "remoteforward" or "dynamicforward")
                {
                    ImportForward(key, value, forwards, notes);
                    continue;
                }

                if (key == "setenv")
                {
                    ImportEnvironment(value, environment, notes);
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
                        AddNote(notes, "ProxyCommand is not run");
                        break;
                    case "certificatefile":
                        AddNote(notes, "certificate file not imported · a <key>-cert.pub beside the key is used");
                        break;
                    case "stricthostkeychecking":
                        if (value.Equals("no", StringComparison.OrdinalIgnoreCase) ||
                            value.Equals("accept-new", StringComparison.OrdinalIgnoreCase))
                        {
                            AddNote(notes, "host key checking is always on");
                        }

                        break;
                    case "userknownhostsfile":
                        AddNote(notes, "known_hosts location not imported");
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

        string proxyJumpRaw = values.TryGetValue("proxyjump", out string? rawJump) ? rawJump : string.Empty;

        int? keepAlive = null;
        if (values.TryGetValue("serveraliveinterval", out string? keepAliveText) &&
            int.TryParse(keepAliveText, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds))
        {
            keepAlive = Math.Min(seconds, AppSettings.MaxKeepAlive);
        }

        bool compression = IsYes(values.GetValueOrDefault("compression"));
        bool forwardAgent = IsYes(values.GetValueOrDefault("forwardagent"));
        bool forwardX11 = IsYes(values.GetValueOrDefault("forwardx11"));
        if (forwardX11)
        {
            AddNote(notes, "X11 forwarding to localhost:0");
        }

        return new SshConfigHost(alias, hostName, port, user, identity, notes, refusal, jump)
        {
            ProxyJumpRaw = proxyJumpRaw,
            Forwards = forwards,
            KeepAlive = keepAlive,
            Compression = compression,
            ForwardAgent = forwardAgent,
            ForwardX11 = forwardX11,
            Environment = environment,
        };
    }

    private static bool IsYes(string? value) =>
        value?.Trim().ToUpperInvariant() is "YES" or "TRUE" or "ON" or "1";

    private static void ImportForward(string keyword, string value, List<string> forwards, List<string> notes)
    {
        string[] parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        char kind = keyword[0] switch
        {
            'l' => 'L',
            'r' => 'R',
            _ => 'D',
        };
        string? line = null;
        if (kind == 'D')
        {
            if (parts.Length == 1 && TryBind(parts[0], out string bind, out int port))
            {
                line = $"D {Bracket(bind)}:{port}";
            }
        }
        else if (parts.Length == 2 &&
                 TryBind(parts[0], out string bind, out int port) &&
                 TryHostPort(parts[1], out string host, out int hostPort))
        {
            line = $"{kind} {Bracket(bind)}:{port}:{Bracket(host)}:{hostPort}";
        }

        if (line is not null && PortForward.TryParse(line, out PortForward? forward))
        {
            forwards.Add(forward.ToString());
            return;
        }

        AddNote(notes, $"forward not imported: {keyword} {value}");
    }

    private static void ImportEnvironment(string value, List<KeyValuePair<string, string>> environment, List<string> notes)
    {
        foreach (string token in Words(value))
        {
            int equals = token.IndexOf('=', StringComparison.Ordinal);
            string name = equals > 0 ? token[..equals] : string.Empty;
            string item = equals > 0 ? token[(equals + 1)..] : string.Empty;
            if (name.Length is 0 or > 64 ||
                !(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
                !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                item.Any(char.IsControl))
            {
                AddNote(notes, $"SetEnv {token} is not NAME=value");
                continue;
            }

            environment.Add(new(name, item));
        }
    }

    private static bool TryBind(string text, out string bind, out int port)
    {
        bind = "127.0.0.1";
        port = 0;
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']', StringComparison.Ordinal);
            if (close < 2 || close + 1 >= text.Length || text[close + 1] != ':')
            {
                return false;
            }

            bind = text[1..close];
            return int.TryParse(text[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port is >= 1 and <= 65535;
        }

        int colon = text.LastIndexOf(':');
        if (colon < 0)
        {
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port is >= 1 and <= 65535;
        }

        bind = text[..colon];
        return bind.Length > 0 && !bind.Contains(':', StringComparison.Ordinal) &&
            int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
            port is >= 1 and <= 65535;
    }

    private static bool TryHostPort(string text, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']', StringComparison.Ordinal);
            if (close < 2 || close + 1 >= text.Length || text[close + 1] != ':')
            {
                return false;
            }

            host = text[1..close];
            return int.TryParse(text[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port is >= 1 and <= 65535;
        }

        int colon = text.LastIndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        host = text[..colon];
        return !host.Contains(':', StringComparison.Ordinal) &&
            int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
            port is >= 1 and <= 65535;
    }

    private static string Bracket(string host) => host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;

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

    private static bool Applies(Block block, string alias)
    {
        if (block.Patterns.Count == 0)
        {
            return true;
        }

        // As in ssh: a negated match excludes, and only a positive one includes.
        bool matched = false;
        foreach (string pattern in block.Patterns)
        {
            if (pattern.StartsWith('!'))
            {
                if (block.Matches(pattern[1..], alias))
                {
                    return false;
                }
            }
            else if (block.Matches(pattern, alias))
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
        // As ssh: `#` starts a comment only where a word would start, so
        // `IdentityFile ~/.ssh/key#2` keeps its `#2` (review F087).
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote == '\0' && c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == quote)
            {
                quote = '\0';
            }
            else if (c == '#' && quote == '\0' && (i == 0 || char.IsWhiteSpace(line[i - 1]) || line[i - 1] == '='))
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

        // One word is its unquoted text; several stay as written for the
        // directives that take several (Host, Include, SetEnv) to split.
        if (Words(value) is [string only])
        {
            value = only;
        }

        return true;
    }

    /// <summary>
    /// A value's words as ssh splits them (argv_split): blanks separate,
    /// "…" and '…' group, and a backslash escapes a quote, a backslash, or
    /// (outside quotes) a blank (review F087).
    /// </summary>
    internal static List<string> Words(string value)
    {
        var words = new List<string>();
        int i = 0;
        while (i < value.Length)
        {
            while (i < value.Length && char.IsWhiteSpace(value[i]))
            {
                i++;
            }

            if (i >= value.Length)
            {
                break;
            }

            var word = new StringBuilder();
            char quote = '\0';
            for (; i < value.Length; i++)
            {
                char c = value[i];
                if (quote == '\0' && char.IsWhiteSpace(c))
                {
                    break;
                }

                // Not before another backslash: `\\server\share` and `C:\\x` are
                // Windows paths here, kept as written.
                if (c == '\\' && i + 1 < value.Length &&
                    (value[i + 1] is '"' or '\'' || (quote == '\0' && char.IsWhiteSpace(value[i + 1]))))
                {
                    _ = word.Append(value[++i]);
                }
                else if (quote == '\0' && c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    _ = word.Append(c);
                }
            }

            words.Add(word.ToString());
        }

        return words;
    }

    /// <summary>The whole include tree's read budget (vetting E-1/T67-11).</summary>
    private sealed class IncludeBudget
    {
        private const long MaxBytes = 1024 * 1024;
        private const int MaxFiles = 1000;
        private long _bytes;
        private int _files;

        /// <summary>True once a read was refused: the tree is stopped, and noted once (F345-5).</summary>
        public bool Spent { get; private set; }

        public bool Charge(long bytes)
        {
            _files++;
            _bytes += bytes;
            if (_files > MaxFiles || _bytes > MaxBytes)
            {
                Spent = true;
                return false;
            }

            return true;
        }
    }

    private static List<string> ExpandIncludes(
        string path,
        string baseDirectory,
        string home,
        int depth,
        List<string> notes,
        IncludeBudget budget,
        HashSet<string>? stack = null)
    {
        stack ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = path;
        }

        if (!stack.Add(full))
        {
            // The file is already being read: a loop, not another copy of it
            // (vetting E-1: Include a → b → a is one file per level and an
            // exponential read without this).
            AddNote(notes, $"include loop: {full}");
            return [];
        }

        try
        {
            return ExpandIncludesCore(path, baseDirectory, home, depth, notes, budget, stack);
        }
        finally
        {
            _ = stack.Remove(full);
        }
    }

    private static List<string> ExpandIncludesCore(
        string path,
        string baseDirectory,
        string home,
        int depth,
        List<string> notes,
        IncludeBudget budget,
        HashSet<string> stack)
    {
        if (depth >= MaxIncludeDepth)
        {
            AddNote(notes, "Include nesting stopped at 16 levels");
            return [];
        }

        string[] lines;
        try
        {
            bool spent = budget.Spent;
            if (!budget.Charge(new FileInfo(path).Length))
            {
                // One note for the tree: every later file is refused at once,
                // and each would name another path (F345-5).
                if (!spent)
                {
                    AddNote(notes, $"include: too much read, stopped at {path}");
                }

                return [];
            }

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
                foreach (string include in Words(value).SelectMany(word => IncludedFiles(word, baseDirectory, home, notes)))
                {
                    // The included file starts in this file's block and, as in
                    // ssh, leaves it as it was: its last Host or Match does not
                    // take the lines after the Include (review F035).
                    result.Add(IncludeStart);
                    result.AddRange(ExpandIncludes(include, baseDirectory, home, depth + 1, notes, budget, stack));
                    result.Add(IncludeEnd);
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

        // A profile Windows keeps on a share is the user's own, as for a key (Session.KindOfKey).
        PathKind kind = PathKinds.Of(path);
        if (kind == PathKind.Device || (kind == PathKind.Network && !Session.IsInOwnProfile(path, home)))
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
        private readonly Dictionary<string, (bool Plain, Regex? Pattern)> _matchers = new(StringComparer.Ordinal);

        public List<string> Patterns { get; } = patterns;

        public List<(string Key, string Value)> Directives { get; } = [];

        /// <summary>
        /// One pattern against one alias: a pattern without <c>*</c> or <c>?</c>
        /// is a plain case-insensitive compare, the others are compiled once
        /// per block (vetting E-2). A big config otherwise builds a regex for
        /// every pattern of every block for every alias.
        /// </summary>
        public bool Matches(string pattern, string value)
        {
            if (!_matchers.TryGetValue(pattern, out (bool Plain, Regex? Pattern) matcher))
            {
                matcher = pattern.IndexOfAny(['*', '?']) < 0
                    ? (true, null)
                    : (false, new Regex(
                        "^" + Regex.Escape(pattern)
                            .Replace("\\*", ".*", StringComparison.Ordinal)
                            .Replace("\\?", ".", StringComparison.Ordinal) + "$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
                _matchers[pattern] = matcher;
            }

            return matcher.Plain
                ? string.Equals(pattern, value, StringComparison.OrdinalIgnoreCase)
                : matcher.Pattern!.IsMatch(value);
        }
    }
}
