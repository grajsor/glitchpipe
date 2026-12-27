using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// What a SecureCRT session's key depends on outside its own file: the global
/// key (<c>SSH2.ini</c>), how <c>${VDS_…}</c> paths expand, and which files exist.
/// </summary>
public sealed record SecureCrtContext(
    string GlobalIdentity,
    Func<string, string?> ExpandVariable,
    Func<string, bool> FileExists,
    bool HasDefaultKeys);

/// <summary>
/// SecureCRT's sessions (PLAN.md 4.3): <c>Config\Sessions\**\*.ini</c>, the
/// folder the session's directory. Only read; its stored passwords are not
/// imported. <see cref="Parse(string, string, SecureCrtContext)"/> maps one
/// file (SSH2 or RDP), <see cref="SettleNames"/> what lies between them.
/// </summary>
public static class SecureCrtImport
{
    /// <summary>The Config folder: <c>SSH_SECURECRT_CONFIG</c> (tests), SecureCRT's <c>Config Path</c>, else the default.</summary>
    public static string ConfiguredPath
    {
        get
        {
            if (System.Environment.GetEnvironmentVariable("SSH_SECURECRT_CONFIG") is { Length: > 0 } overridden)
            {
                return overridden;
            }

            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\VanDyke\SecureCRT", writable: false);
            return key?.GetValue("Config Path") is string { Length: > 0 } configured
                ? configured
                : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "VanDyke", "Config");
        }
    }

    public static ImportResult Load(string? configPath = null)
    {
        string config = configPath ?? ConfiguredPath;
        string sessions = Path.Combine(config, "Sessions");
        if (!Directory.Exists(sessions))
        {
            return new ImportResult([], [$"no SecureCRT sessions in {config}"]);
        }

        var notes = new List<string> { $"from {config}" };
        var context = new SecureCrtContext(
            GlobalIdentity(config, notes),
            name => ExpandVariable(name, config),
            path => PathKinds.Of(path) is PathKind.Local or PathKind.Relative && File.Exists(path),
            Session.DefaultKeyFiles().Count > 0);
        var candidates = new List<ImportCandidate>();
        var paths = new List<(string Own, string Jump)>();
        bool skipped = ReadFiles(sessions, "*.ini", IsNotASession, file => File.ReadAllText(file, Encoding.UTF8), (relative, text, error) =>
        {
            string jump = string.Empty;
            candidates.Add(text is null
                ? new ImportCandidate(new SavedSession { Name = Path.GetFileNameWithoutExtension(relative) }, [], $"could not read: {error}")
                : Parse(relative, text, context, out jump));
            paths.Add((Path.ChangeExtension(relative, null), jump));
        });

        if (candidates.Count == 0)
        {
            notes[0] = $"no SecureCRT sessions in {config}";
        }

        if (skipped)
        {
            notes.Add("some SecureCRT files could not be read · skipped");
        }

        SettleNames(candidates, paths);
        return new ImportResult(candidates, notes);
    }

    /// <summary>
    /// Every file under a folder of sessions, in the order of the paths, to <paramref name="take"/>: its path in the
    /// folder and its text, or why it could not be read. True when a file or a folder was passed over or not read.
    /// </summary>
    internal static bool ReadFiles(
        string sessions,
        string pattern,
        Func<string, bool> isNotASession,
        Func<string, string> read,
        Action<string, string?, string?> take)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 16,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        // The enumeration passes over a folder it cannot list without a word.
        bool skipped = Directory.EnumerateDirectories(sessions, "*", options).Prepend(sessions).Any(CannotList);
        foreach (string file in Directory.EnumerateFiles(sessions, pattern, options)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string relative = Path.GetRelativePath(sessions, file);
            if (isNotASession(relative))
            {
                continue;
            }

            string text;
            try
            {
                if (new FileInfo(file).Length > 1024 * 1024)
                {
                    skipped = true;
                    continue;
                }

                text = read(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped = true;
                take(relative, null, ex.Message);
                continue;
            }

            take(relative, text, null);
        }

        return skipped;
    }

    /// <summary>
    /// SecureCRT's names are unique in their folder only, the app's
    /// everywhere: a repeated one gets its number here, where the paths still
    /// say which session a jump host is. The wrong one would reach another
    /// machine (review F034), so a jump host is never matched by its name
    /// alone. A refused row is not saved and takes no name.
    /// </summary>
    private static void SettleNames(List<ImportCandidate> candidates, List<(string Own, string Jump)> paths)
    {
        var names = candidates.Where(candidate => candidate.Refusal is null)
            .Select(candidate => candidate.Session.Name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < candidates.Count; i++)
        {
            ImportCandidate candidate = candidates[i];
            if (candidate.Refusal is not null)
            {
                continue;
            }

            string name = candidate.Session.Name.Trim();
            if (!taken.Add(name))
            {
                string own = name;
                name = SavedSession.UniqueName(own, other => names.Contains(other) || taken.Contains(other));
                taken.Add(name);
                candidates[i] = candidate with
                {
                    Session = candidate.Session with { Name = name },
                    Notes = [$"named '{own}' in SecureCRT", .. candidate.Notes],
                };
            }

            byPath[paths[i].Own] = name;
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            ImportCandidate candidate = candidates[i];
            string jump = candidate.Session.Jump;
            if (jump.Length == 0)
            {
                continue;
            }

            string note;
            if (byPath.TryGetValue(paths[i].Jump, out string? row))
            {
                note = JumpNote(row);
            }
            else if (names.Contains(jump))
            {
                row = string.Empty;
                note = $"jump host '{paths[i].Jump.Replace('\\', '/')}' not imported: not in this import";
            }
            else
            {
                continue; // no row has the name: the plan looks for a saved one and says so
            }

            candidates[i] = candidate with
            {
                Session = candidate.Session with { Jump = row },
                Notes = [.. candidate.Notes.Select(old => old == JumpNote(jump) ? note : old)],
            };
        }
    }

    private static bool CannotList(string folder)
    {
        try
        {
            _ = Directory.EnumerateFileSystemEntries(folder).Any();
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Folder data and SecureCRT's own default sessions (<c>Default.ini</c>, <c>Default_RDP.ini</c>…).</summary>
    public static bool IsNotASession(string relativePath)
    {
        string name = Path.GetFileNameWithoutExtension(relativePath);
        bool atRoot = Path.GetDirectoryName(relativePath) is null or "";
        return name.Equals("__FolderData__", StringComparison.OrdinalIgnoreCase) ||
            (atRoot && (name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("Default_", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>One session file, by its path under <c>Sessions</c> (<c>060\db.ini</c>).</summary>
    public static ImportCandidate Parse(string relativePath, string text, SecureCrtContext context) =>
        Parse(relativePath, text, context, out _);

    /// <summary>The same, and the whole path of its jump host's session; the candidate's <c>Jump</c> is only that one's name.</summary>
    private static ImportCandidate Parse(string relativePath, string text, SecureCrtContext context, out string jumpPath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(context);
        Dictionary<string, string> values = ReadValues(text);
        var notes = new List<string>();
        string name = Path.GetFileNameWithoutExtension(relativePath);
        string folder = Folder(relativePath, notes);
        string user = values.GetValueOrDefault("Username", string.Empty).Trim();
        string host = values.GetValueOrDefault("Hostname", string.Empty).Trim();
        string protocol = values.GetValueOrDefault("Protocol Name", "SSH2");
        jumpPath = JumpPath(values.GetValueOrDefault("Firewall Name", "None"), notes);
        string jump = jumpPath[(jumpPath.LastIndexOf('\\') + 1)..];
        if (protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase))
        {
            return ParseRdp(name, folder, user, host, jump, values, notes);
        }

        var session = new SavedSession
        {
            Name = name,
            Folder = folder,
            Host = host,
            Port = Hex(values, "[SSH2] Port", 22),
            User = user,
            // An empty user: SecureCRT asks for it, and so does the app.
            AskUser = user.Length == 0,
            ForwardAgent = Hex(values, "Enable Agent Forwarding", 0) == 1,
            X11 = Hex(values, "Forward X11", 0) == 1 ? "localhost:0" : string.Empty,
            KeepAlive = Hex(values, "Idle NO-OP Check", 0) == 1 && Hex(values, "Idle NO-OP Timeout", 0) is > 0 and var seconds
                ? Math.Min(seconds, AppSettings.MaxKeepAlive)
                : null,
            Jump = jump,
        };
        session = WithAuth(session, values, context, notes);

        if (Hex(values, "Port Forward Table V2", 0) > 0 || Hex(values, "Reverse Forward Table V2", 0) > 0)
        {
            notes.Add("forwarding not imported");
        }

        if (!protocol.Equals("SSH2", StringComparison.OrdinalIgnoreCase))
        {
            return new ImportCandidate(session, notes, $"{protocol} session, not ssh");
        }

        if (host.Length == 0)
        {
            return new ImportCandidate(session, notes, "no host name");
        }

        bool Has(string value) => values.GetValueOrDefault(value, string.Empty).Trim().Length > 0;
        PuttyImport.NoteNotImported(
            notes,
            ("remote command", Hex(values, "Use Shell Command", 0) == 1 && Has("Shell Command")),
            ("automated logon", Hex(values, "Use Login Script", 0) == 1),
            ("logon script", Hex(values, "Use Script File", 0) == 1 && Has("Script Filename V2")),
            ("saved credential", Has("Credential Title")),
            ("Kerberos delegation", session.Auth == SavedSessionAuth.Kerberos && Has("GSSAPI Delegation") &&
                !values["GSSAPI Delegation"].Trim().Equals("none", StringComparison.OrdinalIgnoreCase)));
        return new ImportCandidate(session, notes);
    }

    /// <summary>
    /// SecureCRT's RDP sessions (PLAN.md 3.13): its RDP settings, no key or
    /// terminal. It has no RDP port setting, so the port is the <c>:port</c> in
    /// <c>Hostname</c> or mstsc's 3389.
    /// </summary>
    private static ImportCandidate ParseRdp(
        string name,
        string folder,
        string user,
        string rawHost,
        string jump,
        Dictionary<string, string> values,
        List<string> notes)
    {
        string host = rawHost;
        int port = SavedSession.DefaultRdpPort;
        int colon = host.LastIndexOf(':');
        if (colon > 0 && !host.Contains('[', StringComparison.Ordinal) &&
            int.TryParse(host[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int typedPort) &&
            typedPort is >= 1 and <= 65535)
        {
            host = host[..colon];
            port = typedPort;
        }

        if (host.Length == 0)
        {
            return new ImportCandidate(
                new SavedSession { Name = name, Folder = folder },
                notes,
                "no host name");
        }

        var session = new SavedSession
        {
            Name = name,
            Folder = folder,
            Host = host,
            Port = port,
            User = user,
            AskUser = user.Length == 0,
            Auth = SavedSessionAuth.Password,
            Protocol = SessionProtocol.Rdp,
            Rdp = new RdpSettings
            {
                Clipboard = Hex(values, "RDP Redirect Clipboard", 1) == 1,
                Drives = Hex(values, "RDP Redirect Drives", 0) == 1,
                Printers = Hex(values, "RDP Redirect Printers", 1) == 1,
                SmartCards = Hex(values, "RDP Allow Smart Card Authentication", 0) == 1,
                Audio = Hex(values, "RDP Redirect Audio", 0) switch
                {
                    1 => RdpAudio.Remote,
                    2 => RdpAudio.Off,
                    _ => RdpAudio.Here,
                },
                Keys = Hex(values, "RDP Redirect Keyboard Shortcuts", 0) switch
                {
                    1 => RdpKeys.Remote,
                    2 => RdpKeys.FullScreen,
                    _ => RdpKeys.Here,
                },
            },
            Jump = jump,
        };

        if (values.GetValueOrDefault("Credential Title", string.Empty).Trim() is { Length: > 0 } credential)
        {
            notes.Add($"uses SecureCRT credential {credential}: enter user and password");
        }

        if (Hex(values, "RDP Connect To Administrative Console", 0) == 1)
        {
            notes.Add("administrative console not imported");
        }

        return new ImportCandidate(session, notes);
    }

    /// <summary>
    /// The first method of <c>SSH2 Authentications V2</c> decides; without
    /// the list, a key when the session has one. A key file that is not on
    /// this machine falls back to the default keys, else a password: a
    /// session that cannot find its key file cannot connect at all.
    /// </summary>
    private static SavedSession WithAuth(SavedSession session, Dictionary<string, string> values, SecureCrtContext context, List<string> notes)
    {
        string identity = Hex(values, "Use Global Public Key", 0) == 1
            ? context.GlobalIdentity
            : values.GetValueOrDefault("Identity Filename V2", string.Empty);
        string keyPath = ExpandPath(identity, context, notes);
        if (keyPath.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
        {
            // SecureCRT may name the public half; the private key is beside it.
            keyPath = keyPath[..^4];
        }

        string first = values.GetValueOrDefault("SSH2 Authentications V2", string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? (keyPath.Length > 0 ? "publickey" : "password");

        switch (first.ToLowerInvariant())
        {
            case "gssapi":
                return session with { Auth = SavedSessionAuth.Kerberos };
            case "publickey":
                string missing;
                if (keyPath.Length > 0)
                {
                    switch (PathKinds.Of(keyPath))
                    {
                        case PathKind.Network:
                            // The preview plan notes it; nothing here opens it.
                            return session with { Auth = SavedSessionAuth.Key, KeyPath = keyPath };

                        case PathKind.Device:
                            missing = $"SecureCRT key path not supported: {keyPath}";
                            break;

                        default:
                            if (context.FileExists(keyPath))
                            {
                                return session with { Auth = SavedSessionAuth.Key, KeyPath = keyPath };
                            }

                            missing = $"SecureCRT key {Path.GetFileName(keyPath)} not found here";
                            break;
                    }
                }
                else
                {
                    missing = "no SecureCRT key";
                }

                if (context.HasDefaultKeys)
                {
                    notes.Add($"{missing}: uses the default keys");
                    return session with { Auth = SavedSessionAuth.Key };
                }

                notes.Add($"{missing}: password auth");
                return session with { Auth = SavedSessionAuth.Password };
            default:
                return session with { Auth = SavedSessionAuth.Password };
        }
    }

    /// <summary><c>${NAME}</c> expanded; an unknown one is noted and leaves no path.</summary>
    private static string ExpandPath(string raw, SecureCrtContext context, List<string> notes)
    {
        string path = raw.Trim();
        int suffix = path.IndexOf("::", StringComparison.Ordinal);
        if (suffix > 0)
        {
            path = path[..suffix]; // e.g. "::rawkey": how SecureCRT reads the file
        }

        var result = new StringBuilder();
        int index = 0;
        while (index < path.Length)
        {
            int start = path.IndexOf("${", index, StringComparison.Ordinal);
            if (start < 0)
            {
                result.Append(path, index, path.Length - index);
                break;
            }

            int end = path.IndexOf('}', start);
            if (end < 0)
            {
                result.Append(path, index, path.Length - index);
                break;
            }

            result.Append(path, index, start - index);
            string variable = path[(start + 2)..end];
            if (context.ExpandVariable(variable) is not { } value)
            {
                notes.Add($"key path {raw} uses unknown ${{{variable}}}");
                return string.Empty;
            }

            result.Append(value);
            index = end + 1;
        }

        return result.ToString();
    }

    private static string Folder(string relativePath, List<string> notes) =>
        FolderOf(Path.GetDirectoryName(relativePath) ?? string.Empty, notes);

    /// <summary>A source's folder as the app has it: with <c>/</c>, and of one that is too long the last part, with a note.</summary>
    internal static string FolderOf(string directory, List<string> notes)
    {
        string folder = directory.Replace('\\', '/');
        if (folder.Length <= 40)
        {
            return folder;
        }

        string last = folder[(folder.LastIndexOf('/') + 1)..];
        last = last.Length > 40 ? last[..40] : last;
        notes.Add($"folder {folder} is too long: {last}");
        return last;
    }

    /// <summary><c>Session:060\bastion</c> goes through another session, the app's jump host: its path, <c>060\bastion</c>.</summary>
    private static string JumpPath(string firewall, List<string> notes)
    {
        string value = firewall.Trim();
        if (value.Length == 0 || value.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (value.StartsWith("Session:", StringComparison.OrdinalIgnoreCase))
        {
            string path = value["Session:".Length..].Replace('/', '\\').Trim('\\');
            notes.Add(JumpNote(path[(path.LastIndexOf('\\') + 1)..]));
            return path;
        }

        notes.Add($"firewall {value} not imported");
        return string.Empty;
    }

    internal static string JumpNote(string jump) => $"goes through jump host {jump}";

    private static string GlobalIdentity(string config, List<string> notes)
    {
        string path = Path.Combine(config, "SSH2.ini");
        try
        {
            return File.Exists(path)
                ? ReadValues(File.ReadAllText(path, Encoding.UTF8)).GetValueOrDefault("Identity Filename V2", string.Empty)
                : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add("could not read SSH2.ini");
            return string.Empty;
        }
    }

    /// <summary>
    /// SecureCRT's path variables. <c>VDS_SSH_DATA_PATH</c> is taken as the
    /// VanDyke folder above Config (where SecureCRT keeps generated keys by
    /// default); anything else is an environment variable or unknown.
    /// </summary>
    private static string? ExpandVariable(string name, string config) => name switch
    {
        "VDS_CONFIG_PATH" => config,
        "VDS_SSH_DATA_PATH" => Path.GetDirectoryName(Path.GetFullPath(config)) ?? config,
        _ => System.Environment.GetEnvironmentVariable(name),
    };

    /// <summary><c>S:"Key"=text</c> and <c>D:"Key"=0000hex</c> lines; continuation lines (of <c>Z:</c> tables) are skipped.</summary>
    private static Dictionary<string, string> ReadValues(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in text.TrimStart('﻿').Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length < 5 || line[1] != ':' || line[2] != '"')
            {
                continue;
            }

            int close = line.IndexOf("\"=", 3, StringComparison.Ordinal);
            if (close < 0)
            {
                continue;
            }

            values.TryAdd(line[3..close], line[(close + 2)..]);
        }

        return values;
    }

    private static int Hex(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out string? text) &&
        int.TryParse(text.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int number)
            ? number
            : fallback;
}
