using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// WinSCP's sites (PLAN.md 4.3), from its registry key or <c>WinSCP.ini</c>. Read only: no password (hardly more than
/// scrambled) is taken or decoded, and only the SFTP server command is taken. SFTP and SCP sites become sessions,
/// tunnels jump hosts.
/// </summary>
public static class WinScpImport
{
    public const string SessionsKey = @"Software\Martin Prikryl\WinSCP 2\Sessions";

    /// <summary>The ini file has all sites, plus other settings and histories. The limit is that of an export file.</summary>
    private const long MaxFileBytes = 4 * 1024 * 1024;

    public static ImportResult Load(string? iniFile = null)
    {
        string? file = iniFile;
        string key = SessionsKey;
        if (file is null)
        {
            // For tests: an ini file's path, or another key under HKCU.
            if (Environment.GetEnvironmentVariable("SSH_WINSCP_SESSIONS") is { Length: > 0 } place)
            {
                (file, key) = Path.IsPathFullyQualified(place) ? (place, key) : (null, place);
            }
            else
            {
                file = ConfiguredFile();
            }
        }

        if (file is not null && (iniFile is not null || File.Exists(file)))
        {
            return FromSites(ReadIni(file), $"no WinSCP sessions in {file}", [$"from {file}"]);
        }

        return FromSites(
            file is null ? PuttyImport.ReadRegistry(key) : [],
            "no WinSCP sessions found · choose a WinSCP.ini with Browse…",
            []);
    }

    /// <summary>
    /// The ini file WinSCP would use before the registry: the one the registry names, else the profile's. Null when
    /// there is none.
    /// </summary>
    private static string? ConfiguredFile()
    {
        using RegistryKey? own = Registry.CurrentUser.OpenSubKey(@"Software\Martin Prikryl\WinSCP 2 Override", writable: false);
        string file = own?.GetValue("IniFile") is string { Length: > 0 } configured
            ? Environment.ExpandEnvironmentVariables(Decode(configured))
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinSCP.ini");
        return File.Exists(file) ? file : null;
    }

    private static List<PuttyImport.Stored> ReadIni(string file)
    {
        if (new FileInfo(file).Length > MaxFileBytes)
        {
            throw new InvalidDataException($"could not read {Path.GetFileName(file)}: over 4 MiB");
        }

        var sites = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object?>? site = null;
        const string prefix = @"Sessions\";
        foreach (string raw in RdpFileImport.TextOf(File.ReadAllBytes(file)).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line is ['[', .., ']'])
            {
                site = null;
                string section = line[1..^1];
                if (section.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && section.Length > prefix.Length)
                {
                    string name = Decode(section[prefix.Length..]);
                    if (name != "Default Settings" && !sites.TryGetValue(name, out site))
                    {
                        sites.Add(name, site = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));
                        if (sites.Count > SavedSessionStore.MaxSessions)
                        {
                            throw new InvalidDataException(
                                $"{Path.GetFileName(file)} has more than {SavedSessionStore.MaxSessions.ToString("N0", CultureInfo.InvariantCulture)} sessions");
                        }
                    }
                }
            }
            else if (site is not null && line.IndexOf('=', StringComparison.Ordinal) is > 0 and var equals)
            {
                string key = line[..equals].TrimEnd();
                site.TryAdd(key, PuttyImport.Kept(key, line[(equals + 1)..].TrimStart()));
            }
        }

        return [.. sites.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => new PuttyImport.Stored(pair.Key, pair.Value))];
    }

    /// <summary>WinSCP encodes names and texts as PuTTY encodes names, with a byte-order mark before non-ASCII ones.</summary>
    private static string Decode(string text) => PuttyImport.DecodeName(text).TrimStart('\uFEFF');

    private static ImportResult FromSites(List<PuttyImport.Stored> sites, string nothing, List<string> notes)
    {
        var candidates = new List<ImportCandidate>();
        var tunnels = new List<SavedSession?>();
        bool workspaces = false;
        foreach (PuttyImport.Stored stored in sites)
        {
            // Registry names still carry the byte-order mark.
            PuttyImport.Stored site = stored with { Name = stored.Name.TrimStart('\uFEFF') };
            if (PuttyImport.Number(site.Values, "IsWorkspace", 0) != 0)
            {
                workspaces = true; // the tabs of an earlier window: copies of sites, not sites
                continue;
            }

            SavedSession? tunnel = null;
            candidates.Add(site.ToCandidate((name, values) => Parse(name, values, out tunnel)));
            tunnels.Add(tunnel);
        }

        AddJumpHosts(candidates, tunnels);
        if (candidates.Count == 0)
        {
            notes = [nothing];
        }

        if (workspaces)
        {
            notes.Add("workspaces are not imported");
        }

        return new ImportResult(candidates, notes);
    }

    /// <summary>
    /// One site by its whole name (<c>work/db</c> is db in folder work). <paramref name="tunnel"/> is what it goes
    /// through, as a nameless session; null when direct.
    /// </summary>
    internal static ImportCandidate Parse(string path, IReadOnlyDictionary<string, object?> values, out SavedSession? tunnel)
    {
        tunnel = null;
        string Value(string name) => Decode(PuttyImport.Text(values, name)).Trim();
        bool Has(string name) => Value(name).Length > 0;
        bool IsOn(string name) => PuttyImport.Number(values, name, 0) != 0;

        var notes = new List<string>();
        int slash = path.LastIndexOf('/');
        SavedSession session = Login(Value("HostName"), PuttyImport.Number(values, "PortNumber", 22), Value("UserName"), Value("PublicKeyFile")) with
        {
            Name = path[(slash + 1)..],
            Folder = slash > 0 ? SecureCrtImport.FolderOf(path[..slash], notes) : string.Empty,
        };

        // WinSCP writes only values that differ from its default, which here is SFTP.
        int protocol = PuttyImport.Number(values, "FSProtocol", 1);
        if (protocol is not (0 or 1 or 2))
        {
            string name = protocol switch { 5 => "FTP", 6 => "WebDAV", 7 => "S3", _ => $"protocol {protocol}" };
            return new ImportCandidate(session, notes, $"{name} session, not ssh");
        }

        if (session.Host.Length == 0)
        {
            return new ImportCandidate(session, notes, "no host name");
        }

        // WinSCP does not write its proxy defaults either, so they are filled in here.
        var proxy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProxyMethod"] = PuttyImport.Number(values, "ProxyMethod", 0),
            ["ProxyHost"] = Value("ProxyHost") is { Length: > 0 } proxyHost ? proxyHost : "proxy",
            ["ProxyPort"] = PuttyImport.Number(values, "ProxyPort", 80),
            ["ProxyUsername"] = Value("ProxyUsername"),
        };
        session = session with
        {
            KeepAlive = IsOn("PingType") ? KeepAlive(values) : null,
            Compression = IsOn("Compression") ? true : null,
            ForwardAgent = IsOn("AgentFwd"),
            Proxy = PuttyImport.Proxy(proxy, notes),
        };

        // WinSCP runs no SFTP server in an SCP site, so a value there is only a leftover.
        string server = Value("SftpServer").Equals("Default", StringComparison.OrdinalIgnoreCase) ? string.Empty : Value("SftpServer");
        bool servesFiles = protocol != 0 && FilesCommand.IsValid(server);
        if (servesFiles)
        {
            session = session with { FilesCommand = server };
        }

        bool tunnelled = IsOn("Tunnel");
        if (tunnelled)
        {
            tunnel = Login(
                Value("TunnelHostName"), PuttyImport.Number(values, "TunnelPortNumber", 22), Value("TunnelUserName"), Value("TunnelPublicKeyFile"));
            if (tunnel.Host.Length == 0)
            {
                tunnel = null;
                notes.Add("jump host not imported: no host name");
            }
        }

        bool proxied = session.Proxy.Length > 0;
        PuttyImport.NoteNotImported(
            notes,
            ("stored password", Has("Password") || Has("PasswordPlain")),
            ("stored jump host password", tunnelled &&
                (Has("TunnelPassword") || Has("TunnelPasswordPlain") || Has("TunnelPassphrase") || Has("TunnelPassphrasePlain"))),
            ("stored proxy password", proxied && (Has("ProxyPassword") || Has("ProxyPasswordEnc"))),
            ("file encryption key", Has("EncryptKey") || Has("EncryptKeyPlain")),
            ("sftp server command", server.Length > 0 && !servesFiles),
            ("shell", Has("Shell")),
            ("listing command", Has("ListingCommand")),
            ("commands after login", Has("PostLoginCommands")),
            ("login without authentication", IsOn("SshNoUserAuth")),
            ("certificate file", Has("DetachedCertificate")),
            ("Kerberos delegation", IsOn("GSSAPIFwdTGT")),
            ("other name for the host key", Has("LogicalHostName")));
        return new ImportCandidate(session, notes);
    }

    /// <summary>The login of a site or its tunnel. As in WinSCP, a <c>user@</c> before the host wins over the user box.</summary>
    private static SavedSession Login(string host, int port, string user, string keyFile)
    {
        int at = host.LastIndexOf('@');
        if (at > 0)
        {
            (user, host) = (host[..at].Trim(), host[(at + 1)..]);
        }

        return new SavedSession
        {
            Host = host is ['[', .., ']'] ? host[1..^1] : host,
            Port = port,
            User = user,
            // An empty user: WinSCP asks for it, and so does the app.
            AskUser = user.Length == 0,
            Auth = keyFile.Length > 0 ? SavedSessionAuth.Key : SavedSessionAuth.Password,
            KeyPath = keyFile,
        };
    }

    /// <summary>PingInterval holds whole minutes, PingIntervalSecs the rest. 30 seconds when neither says anything.</summary>
    private static int KeepAlive(IReadOnlyDictionary<string, object?> values)
    {
        long seconds = (PuttyImport.Number(values, "PingInterval", 0) * 60L) + PuttyImport.Number(values, "PingIntervalSecs", 30);
        return seconds <= 0 ? 30 : (int)Math.Min(seconds, AppSettings.MaxKeepAlive);
    }

    /// <summary>
    /// WinSCP writes a tunnel into the site itself; the app needs a session for it. An existing site with the same
    /// login is used, else a new one, shared by all.
    /// </summary>
    private static void AddJumpHosts(List<ImportCandidate> candidates, List<SavedSession?> tunnels)
    {
        var names = candidates.Select(candidate => candidate.Session.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var met = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hosts = new List<SavedSession>();
        for (int i = 0; i < candidates.Count; i++)
        {
            string own = candidates[i].Session.Name.Trim();
            bool first = met.Add(own);
            if (candidates[i].Refusal is not null)
            {
                continue;
            }

            // A jump host name means the first site with it, even a refused one, so later sites with that name (in
            // other folders) are renamed.
            if (!first)
            {
                string name = SavedSession.UniqueName(own, names.Contains);
                names.Add(name);
                candidates[i] = candidates[i] with
                {
                    Session = candidates[i].Session with { Name = name },
                    Notes = [$"named '{own}' in WinSCP", .. candidates[i].Notes],
                };
            }

            // A site with its own tunnel takes another route, so it cannot serve as the jump host.
            if (tunnels[i] is null)
            {
                hosts.Add(candidates[i].Session);
            }
        }

        for (int i = 0; i < tunnels.Count; i++)
        {
            if (tunnels[i] is not { } tunnel)
            {
                continue;
            }

            SavedSession? host = hosts.FirstOrDefault(other =>
                SessionImport.SameConnection(other, tunnel) && string.Equals(other.KeyPath, tunnel.KeyPath, StringComparison.OrdinalIgnoreCase));
            if (host is null)
            {
                string name = tunnel.Host.Length > 60 ? tunnel.Host[..60] : tunnel.Host;
                host = tunnel with { Name = names.Contains(name) ? SavedSession.UniqueName(name, names.Contains) : name };
                names.Add(host.Name);
                hosts.Add(host);
                candidates.Add(new ImportCandidate(host, ["named only as a jump host"]));
            }

            string jump = host.Name.Trim();
            candidates[i] = candidates[i] with
            {
                Session = candidates[i].Session with { Jump = jump },
                Notes = [SecureCrtImport.JumpNote(jump), .. candidates[i].Notes],
            };
        }
    }
}
