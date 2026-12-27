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

    /// <summary>With a method other than key there is no <see cref="IdentityFile"/>.</summary>
    public SavedSessionAuth Auth { get; init; } = SavedSessionAuth.Key;
    public IReadOnlyList<string> Forwards { get; init; } = [];
    public int? KeepAlive { get; init; }
    public bool? Compression { get; init; }
    public bool ForwardAgent { get; init; }
    public bool ForwardX11 { get; init; }
    public IReadOnlyList<KeyValuePair<string, string>> Environment { get; init; } = [];

    /// <summary>The settings that have no place in a session, as written; <see cref="Notes"/> names those not every host has.</summary>
    public IReadOnlyList<string> NotImported { get; init; } = [];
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

    /// <summary>
    /// The settings that change a connection and have no place in a session, each
    /// with the value that changes nothing: another one is named in a note.
    /// </summary>
    private static readonly Dictionary<string, string> NotImported = new(StringComparer.Ordinal)
    {
        ["addressfamily"] = "any",
        ["bindaddress"] = string.Empty,
        ["bindinterface"] = string.Empty,
        ["canonicalizehostname"] = "no",
        ["ciphers"] = string.Empty,
        ["clearallforwardings"] = "no",
        ["gatewayports"] = "no",
        ["gssapiauthentication"] = "no", // unless it became the login
        ["gssapidelegatecredentials"] = "no",
        ["hostbasedauthentication"] = "no",
        ["hostkeyalgorithms"] = string.Empty,
        ["hostkeyalias"] = string.Empty,
        ["identityagent"] = "SSH_AUTH_SOCK",
        ["kexalgorithms"] = string.Empty,
        ["knownhostscommand"] = "none",
        ["macs"] = string.Empty,
        ["permitlocalcommand"] = "no",
        ["pkcs11provider"] = "none",
        ["pubkeyacceptedalgorithms"] = string.Empty,
        ["pubkeyacceptedkeytypes"] = string.Empty,
        ["remotecommand"] = "none",
        ["sendenv"] = string.Empty,
        ["sessiontype"] = "default",
        ["tunnel"] = "no",
    };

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
        var budget = new IncludeBudget();
        List<string> lines = ExpandIncludes(configPath, baseDirectory, home, 0, includeNotes, budget);
        SshConfigResult parsed = ParseLines(lines, home);

        // Not when the reading was cut short: there may be hosts in the rest.
        string[] empty = parsed.Hosts.Count == 0 && !budget.Spent ? ["no hosts in ~/.ssh/config"] : [];
        return parsed with { Notes = [.. includeNotes, .. parsed.Notes, .. empty] };
    }

    /// <summary>ProxyJump a,b becomes jump b when every hop's own ProxyJump names the one before it.</summary>
    private static void ChainImports(List<SshConfigHost> hosts)
    {
        for (int i = 0; i < hosts.Count; i++)
        {
            SshConfigHost host = hosts[i];
            string raw = host.ProxyJumpRaw.Trim();
            if (raw.Length == 0)
            {
                continue;
            }

            string[] aliases = [.. raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            if (aliases.Length < 2)
            {
                continue;
            }

            bool valid = aliases.All(IsPlainAlias) &&
                Named(aliases[0]) is { } first &&
                first.ProxyJumpRaw.Trim().Length == 0;
            for (int at = 1; valid && at < aliases.Length; at++)
            {
                // The same host, however it is spelled: two names may differ only in case.
                valid = Named(aliases[at]) is { } hop &&
                    Named(hop.ProxyJumpRaw.Trim()) is { } before && before.Name == Named(aliases[at - 1])!.Name;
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

        SshConfigHost? Named(string alias) =>
            hosts.FirstOrDefault(candidate => candidate.Name.Equals(alias, StringComparison.Ordinal)) ??
            hosts.FirstOrDefault(candidate => candidate.Name.Equals(alias, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The app's names have no case, ssh's have: of two that differ in nothing
    /// else the later gets a free name, or is left out when it is the same
    /// session. A jump host is the one of its exact spelling.
    /// </summary>
    private static List<SshConfigHost> WithoutCaseTwins(List<SshConfigHost> hosts)
    {
        var names = new HashSet<string>(hosts.Select(host => host.Name), StringComparer.OrdinalIgnoreCase);
        if (names.Count == hosts.Count)
        {
            return hosts;
        }

        var earlier = new Dictionary<string, List<SshConfigHost>>(StringComparer.OrdinalIgnoreCase);
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<SshConfigHost>(hosts.Count);
        foreach (SshConfigHost host in hosts)
        {
            if (!earlier.TryGetValue(host.Name, out List<SshConfigHost>? twins))
            {
                earlier[host.Name] = [host];
                result.Add(host);
                continue;
            }

            if (twins.FirstOrDefault(twin => SessionOf(twin) == SessionOf(host)) is { } same)
            {
                renamed[host.Name] = renamed.GetValueOrDefault(same.Name, same.Name);
                continue;
            }

            string name = SavedSession.UniqueName(host.Name, names.Contains);
            _ = names.Add(name);
            renamed[host.Name] = name;
            twins.Add(host);
            result.Add(host with { Name = name, Notes = [$"imported as '{name}'", .. host.Notes] });
        }

        return [.. result.Select(host => host with { Jump = renamed.GetValueOrDefault(host.Jump, host.Jump) })];

        // Without its name, which is the host too when there is no HostName.
        static SavedSession SessionOf(SshConfigHost host)
        {
            SavedSession session = SessionImport.FromSshConfig(new SshConfigResult([host], [])).Candidates[0].Session;
            return session with { Name = string.Empty, Host = session.Host.ToUpperInvariant() };
        }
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
                    current = outer.Current is null ? null : new Block(outer.Current.Patterns, outer.Current.Outer);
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
                // In an included file only as far as the block around the Include goes, as in ssh.
                (Block? around, inMatch) = including.TryPeek(out (Block? Current, bool InMatch) outer) ? outer : default;
                if (inMatch)
                {
                    continue;
                }

                current = new Block(Words(value), around);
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

            // The way to write ProxyJump before there was one.
            if (key == "proxycommand" && JumpCommand.Match(value) is { Success: true } jump && IsPlainAlias(jump.Groups[1].Value))
            {
                (keyword, value) = ("ProxyJump", jump.Groups[1].Value);
            }

            current ??= AddGlobalBlock(blocks);
            current.Directives.Add((keyword, value));
        }

        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Block block in blocks)
        {
            foreach (string pattern in block.Patterns)
            {
                if (pattern.Length == 0 || pattern[0] == '!' ||
                    pattern.IndexOfAny(['*', '?']) >= 0)
                {
                    continue;
                }

                // Not a name that an included file's block is not for.
                if (Applies(block, pattern) && seen.Add(pattern))
                {
                    aliases.Add(pattern);
                }
            }
        }

        bool kerberos = UserIsInDomain();
        List<SshConfigHost> hosts = [.. aliases.Select(alias => Resolve(alias, blocks, home, kerberos))];

        // ssh needs no Host line for a jump host, a session's jump host has to be a session.
        var named = new HashSet<string>(aliases, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hosts.Count; i++)
        {
            if (hosts[i].Jump is { Length: > 0 } hop && named.Add(hop))
            {
                SshConfigHost added = Resolve(hop, blocks, home, kerberos);
                hosts.Add(added with { Notes = ["named only as a jump host", .. added.Notes] });
            }
        }

        var notes = new List<string>();
        if (matchBlocks)
        {
            notes.Add("Match blocks are not imported");
        }

        ChainImports(hosts);
        hosts = WithoutCaseTwins(hosts);

        // ssh would try the agent's keys for these; the app asks for the password, and nobody should wonder why.
        int keyless = hosts.Count(host => host.Refusal is null && host.Auth == SavedSessionAuth.Key && host.IdentityFile.Length == 0);
        if (keyless > 0 && Session.DefaultKeyFiles().Count == 0)
        {
            notes.Add($"no default key in ~/.ssh: {(keyless == 1 ? "1 host that names no key asks" : $"{keyless} hosts that name no key ask")}" +
                " for the password · to use your SSH agent's keys, pick agent in the session");
        }

        // What stands for all of them (`Host *`) is said once, not on every row.
        string[] everywhere = hosts.Count < 2 ? [] : [.. hosts[0].NotImported.Where(name =>
            hosts.All(host => host.NotImported.Contains(name, StringComparer.OrdinalIgnoreCase)))];
        if (everywhere.Length > 0)
        {
            notes.Add($"not imported, for every host: {string.Join(", ", everywhere)}");
        }

        for (int i = 0; i < hosts.Count; i++)
        {
            string[] left = [.. hosts[i].NotImported.Except(everywhere, StringComparer.OrdinalIgnoreCase)];
            string[] last =
            [
                .. hosts[i].Jump.Length > 0 ? [$"goes through jump host {hosts[i].Jump}"] : Array.Empty<string>(),
                .. left.Length > 0 ? [$"not imported: {string.Join(", ", left)}"] : Array.Empty<string>(),
            ];
            if (last.Length > 0)
            {
                hosts[i] = hosts[i] with { Notes = [.. hosts[i].Notes, .. last] };
            }
        }

        return new SshConfigResult(hosts, notes);
    }

    private static Block AddGlobalBlock(List<Block> blocks)
    {
        var global = new Block([]);
        blocks.Add(global);
        return global;
    }

    private static readonly Regex JumpCommand = new(
        @"^(?:\S*[\\/])?ssh(?:\.exe)?\s+(?:-q\s+)?-W\s+%h:%p\s+([^\s-]\S*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether the Windows user is one of a domain, which Kerberos needs. A local
    /// account's domain is the PC itself, and a cloud account's no Kerberos realm.
    /// Windows knows it from the logon; no server is asked.
    /// </summary>
    private static bool UserIsInDomain() =>
        !Environment.UserDomainName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) &&
        !Environment.UserDomainName.Equals("AzureAD", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How ssh would log in, of what the app has, and why when that is not with
    /// a key (PLAN.md 4.3).
    /// </summary>
    private static (SavedSessionAuth Auth, string Why) Login(Dictionary<string, string> values, bool noKey, bool kerberos)
    {
        // ssh tries one method after the other, a session has one. A key goes on
        // to the password by itself, also when there is none, so it covers both
        // wherever it stands in the list; Kerberos goes on to nothing, so it is
        // for a host that takes nothing else.
        string[] order = values.GetValueOrDefault("preferredauthentications", "publickey").Split(',', StringSplitOptions.TrimEntries);
        bool publicKey = order.Contains("publickey");
        bool password = order.Contains("password") || order.Contains("keyboard-interactive");
        if (!publicKey && !password && order.Contains("gssapi-with-mic") && kerberos && IsYes(values.GetValueOrDefault("gssapiauthentication")))
        {
            return (SavedSessionAuth.Kerberos, "PreferredAuthentications");
        }

        return values.GetValueOrDefault("pubkeyauthentication")?.ToUpperInvariant() is "NO" or "FALSE" ? (SavedSessionAuth.Password, "PubkeyAuthentication no")
            : password && !publicKey ? (SavedSessionAuth.Password, "PreferredAuthentications")
            : noKey ? (SavedSessionAuth.Password, "IdentityFile none")
            : (SavedSessionAuth.Key, string.Empty);
    }

    private static SshConfigHost Resolve(string alias, IReadOnlyList<Block> blocks, string home, bool kerberos)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        var forwards = new List<string>();
        var environment = new List<KeyValuePair<string, string>>();
        var notImported = new List<string>();
        int identityCount = 0;
        bool noKey = false;
        foreach (Block block in blocks)
        {
            if (!Applies(block, alias))
            {
                continue;
            }

            foreach ((string keyword, string value) in block.Directives)
            {
                string key = keyword.ToLowerInvariant();
                if (key == "identityfile")
                {
                    if (value.Equals("none", StringComparison.OrdinalIgnoreCase))
                    {
                        noKey = true;
                        continue;
                    }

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

                // As in ssh, the first line counts: of ProxyJump and ProxyCommand together too.
                if ((key is "proxyjump" or "proxycommand" && (values.ContainsKey("proxyjump") || values.ContainsKey("proxycommand"))) ||
                    !values.TryAdd(key, value))
                {
                    continue;
                }

                if (NotImported.TryGetValue(key, out string? same) && !value.Equals(same, StringComparison.OrdinalIgnoreCase))
                {
                    notImported.Add(keyword);
                }

                switch (key)
                {
                    case "setenv":
                        ImportEnvironment(value, environment, notes);
                        break;
                    case "proxyjump":
                        // Only what one saved session can be: a plain alias.
                        // user@host:port forms and chains stay a note.
                        if (!IsPlainAlias(value))
                        {
                            AddNote(notes, $"ProxyJump {value} is not imported (one saved session only)");
                        }

                        break;
                    case "proxycommand" when !value.Equals("none", StringComparison.OrdinalIgnoreCase):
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

        // `\\` is one backslash to ssh; Words keeps both for the paths.
        string user = values.GetValueOrDefault("user", LocalUser).Replace(@"\\", @"\", StringComparison.Ordinal);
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
        }

        (SavedSessionAuth auth, string why) = Login(values, noKey && identity.Length == 0, kerberos);
        if (auth != SavedSessionAuth.Key)
        {
            notes.Add($"{why}: {SavedSession.AuthName(auth)} auth");
            if (identity.Length > 0)
            {
                notImported.Add("IdentityFile");
                identity = string.Empty;
            }
        }
        else if (identityCount > 0)
        {
            notes.Add($"{identityCount} more IdentityFile line(s) not imported");
        }

        if (auth == SavedSessionAuth.Kerberos)
        {
            _ = notImported.RemoveAll(name => name.Equals("GSSAPIAuthentication", StringComparison.OrdinalIgnoreCase));
        }

        // An empty user is the Windows user too, and a session's may have no space.
        if (!values.ContainsKey("user") && user.Any(char.IsWhiteSpace))
        {
            user = string.Empty;
        }

        if (refusal is null)
        {
            var candidate = new SavedSession
            {
                Name = alias,
                Host = hostName,
                Port = port,
                User = user,
                Auth = auth,
                KeyPath = identity,
                Terminal = TerminalTypes.Default,
            };
            if (!SavedSession.TryValidate(candidate, out string error))
            {
                refusal = error;
            }
        }

        string proxyJumpRaw = values.GetValueOrDefault("proxyjump", string.Empty);
        if (proxyJumpRaw.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            proxyJumpRaw = string.Empty;
        }

        string jump = IsPlainAlias(proxyJumpRaw) ? proxyJumpRaw : string.Empty;
        int? keepAlive = KeepAliveOf(values.GetValueOrDefault("serveraliveinterval", string.Empty));
        bool? compression = values.TryGetValue("compression", out string? compressionText) ? IsYes(compressionText) : null;
        bool forwardAgent = IsYes(values.GetValueOrDefault("forwardagent"));
        bool forwardX11 = IsYes(values.GetValueOrDefault("forwardx11"));
        if (forwardX11)
        {
            AddNote(notes, "X11 forwarding to localhost:0");
        }

        return new SshConfigHost(alias, hostName, port, user, identity, notes, refusal, jump)
        {
            Auth = auth,
            NotImported = notImported,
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

    /// <summary>ssh's time in seconds (<c>90</c>, <c>1m30s</c>), at most the setting's maximum; null when it is none.</summary>
    private static int? KeepAliveOf(string text)
    {
        Match time = Regex.Match(text, "^(?:([0-9]{1,9})([smhdw]?)){1,5}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        long seconds = time.Groups[1].Captures.Zip(time.Groups[2].Captures, (number, unit) =>
            long.Parse(number.Value, CultureInfo.InvariantCulture) * unit.Value.ToUpperInvariant() switch
            {
                "M" => 60,
                "H" => 3600,
                "D" => 86400,
                "W" => 604800,
                _ => 1,
            }).Sum();
        return time.Success ? (int)Math.Min(seconds, AppSettings.MaxKeepAlive) : null;
    }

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
            // An exact repeat could never listen; ssh leaves it out too.
            if (!forwards.Contains(forward.ToString()))
            {
                forwards.Add(forward.ToString());
            }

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

            if (!environment.Any(set => set.Key == name))
            {
                environment.Add(new(name, item));
            }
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

        bind = text[..colon] is "*" ? "0.0.0.0" : text[..colon];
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

    private static readonly Regex EnvironmentName = new(@"\$\{([^}%]+)\}", RegexOptions.CultureInvariant);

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

        // The session keeps `~/…` as typed and fills in `%NAME%` when it opens the key.
        return EnvironmentName.Replace(expanded, "%$1%");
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
        if (block.Outer is not null && !Applies(block.Outer, alias))
        {
            return false;
        }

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

    /// <summary>
    /// An Include's pattern against a file's or folder's name. As in ssh the case
    /// counts for a pattern; a plain name is the disk's to find, where it does not.
    /// </summary>
    private static bool Wildcard(string pattern, string value)
    {
        if (pattern.IndexOfAny(['*', '?']) < 0)
        {
            return pattern.Equals(value, StringComparison.OrdinalIgnoreCase);
        }

        string regex = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(value, regex, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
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

        // One word is its unquoted text; several stay as written. The
        // directives that take several split the text as written themselves:
        // a space in quotes must still be in them.
        if (keyword.ToUpperInvariant() is not ("HOST" or "INCLUDE" or "SETENV") && Words(value) is [string only])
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
        catch (Exception ex) when (depth > 0 && ex is IOException or UnauthorizedAccessException)
        {
            // The config's own error is the caller's: there is nothing without it.
            AddNote(notes, $"could not read {FileWords.Visible(path)}");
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

        if (path.IndexOfAny(['*', '?']) < 0)
        {
            if (File.Exists(path))
            {
                yield return path;
            }

            yield break;
        }

        string pattern = Path.GetFileName(path);
        var files = new List<string>();
        foreach (string folder in Folders(Path.GetDirectoryName(path)))
        {
            try
            {
                files.AddRange(Directory.EnumerateFiles(folder).Where(file => Matches(pattern, file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddNote(notes, $"could not read {FileWords.Visible(Path.Combine(folder, pattern))}");
            }
        }

        // ssh's order: the first value counts, so it decides which file wins.
        foreach (string file in files.OrderBy(file => file.Replace('\\', '/'), StringComparer.Ordinal))
        {
            yield return file;
        }
    }

    /// <summary>As in ssh, <c>*</c> and <c>?</c> do not find a name that starts with a dot.</summary>
    private static bool Matches(string pattern, string path) =>
        Path.GetFileName(path) is var name && (pattern.StartsWith('.') || !name.StartsWith('.')) && Wildcard(pattern, name);

    /// <summary>
    /// The folders a path with <c>*</c> or <c>?</c> in it names. One found by a
    /// pattern is not a link, which could lead to another computer.
    /// </summary>
    private static IEnumerable<string> Folders(string? path)
    {
        if (path is null || path.IndexOfAny(['*', '?']) < 0)
        {
            return Directory.Exists(path) ? [path] : [];
        }

        string pattern = Path.GetFileName(path);
        return Folders(Path.GetDirectoryName(path)).SelectMany(parent => Directory
            .EnumerateDirectories(parent, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(folder => Matches(pattern, folder)));
    }

    /// <param name="outer">The block around the Include that brought this one: what it is not for, this one is not for either.</param>
    private sealed class Block(List<string> patterns, Block? outer = null)
    {
        private readonly Dictionary<string, (bool Plain, Regex? Pattern)> _matchers = new(StringComparer.Ordinal);

        public List<string> Patterns { get; } = patterns;

        public Block? Outer { get; } = outer;

        /// <summary>The keywords as written.</summary>
        public List<(string Keyword, string Value)> Directives { get; } = [];

        /// <summary>
        /// One pattern against one alias: a pattern without <c>*</c> or <c>?</c>
        /// is a plain compare, the case counting as in ssh, the others are compiled once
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
                        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
                _matchers[pattern] = matcher;
            }

            return matcher.Plain
                ? string.Equals(pattern, value, StringComparison.Ordinal)
                : matcher.Pattern!.IsMatch(value);
        }
    }
}
