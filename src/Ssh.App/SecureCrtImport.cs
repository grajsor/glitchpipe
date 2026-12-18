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
/// imported. <see cref="Parse"/> maps one file (SSH2 or RDP) and is all the
/// logic.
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

        var context = new SecureCrtContext(
            GlobalIdentity(config),
            name => ExpandVariable(name, config),
            path => PathKinds.Of(path) is PathKind.Local or PathKind.Relative && File.Exists(path),
            Session.DefaultKeyFiles().Count > 0);
        var candidates = new List<ImportCandidate>();
        var notes = new List<string> { $"from {config}" };
        bool skipped = false;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 16,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (string file in Directory.EnumerateFiles(sessions, "*.ini", options)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string relative = Path.GetRelativePath(sessions, file);
            if (IsNotASession(relative))
            {
                continue;
            }

            if (new FileInfo(file).Length > 1024 * 1024)
            {
                skipped = true;
                continue;
            }

            string text;
            try
            {
                text = File.ReadAllText(file, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped = true;
                candidates.Add(new ImportCandidate(new SavedSession { Name = Path.GetFileNameWithoutExtension(file) }, [], $"could not read: {ex.Message}"));
                continue;
            }

            candidates.Add(Parse(relative, text, context));
        }

        if (skipped)
        {
            notes.Add("some SecureCRT files could not be read · skipped");
        }

        // A jump host is named by its last path part only: when two folders
        // hold that name it could be either, and the wrong one reaches another
        // machine. It is not imported, and the preview says so (review F034).
        var twice = candidates.GroupBy(candidate => candidate.Session.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < candidates.Count; i++)
        {
            ImportCandidate candidate = candidates[i];
            string jump = candidate.Session.Jump;
            if (jump.Length > 0 && twice.Contains(jump))
            {
                List<string> jumpNotes = [.. candidate.Notes.Where(note => note != $"goes through jump host {jump}")];
                jumpNotes.Add($"jump host {jump} not imported: more than one SecureCRT session is named so");
                candidates[i] = candidate with { Session = candidate.Session with { Jump = string.Empty }, Notes = jumpNotes };
            }
        }

        return new ImportResult(candidates, notes);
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
    public static ImportCandidate Parse(string relativePath, string text, SecureCrtContext context)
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
        if (protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase))
        {
            return ParseRdp(name, folder, user, host, values, notes);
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
            Jump = Jump(values.GetValueOrDefault("Firewall Name", "None"), notes),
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

        return host.Length == 0
            ? new ImportCandidate(session, notes, "no host name")
            : new ImportCandidate(session, notes);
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
            Jump = Jump(values.GetValueOrDefault("Firewall Name", "None"), notes),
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

    private static string Folder(string relativePath, List<string> notes)
    {
        string? directory = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrEmpty(directory))
        {
            return string.Empty;
        }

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

    /// <summary><c>Session:060\bastion</c> goes through another session: the app's jump host.</summary>
    private static string Jump(string firewall, List<string> notes)
    {
        string value = firewall.Trim();
        if (value.Length == 0 || value.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (value.StartsWith("Session:", StringComparison.OrdinalIgnoreCase))
        {
            string target = value["Session:".Length..].Replace('/', '\\');
            string jump = target[(target.LastIndexOf('\\') + 1)..];
            notes.Add($"goes through jump host {jump}");
            return jump;
        }

        notes.Add($"firewall {value} not imported");
        return string.Empty;
    }

    private static string GlobalIdentity(string config)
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
