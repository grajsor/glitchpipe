using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

public enum SavedSessionAuth
{
    Key,
    Password,
    Kerberos,
    Agent,
}

/// <summary>What a saved session connects with: SSH (the default) or RDP.</summary>
public enum SessionProtocol
{
    Ssh,
    Rdp,
}

public enum RdpAudio
{
    Here,
    Remote,
    Off,
}

public enum RdpKeys
{
    Here,
    Remote,
    FullScreen,
}

/// <summary>An RDP session's settings (PLAN.md 3.13); the defaults follow mstsc, except keys.</summary>
public sealed record RdpSettings
{
    public bool Clipboard { get; init; } = true;

    public bool Drives { get; init; }

    public bool Printers { get; init; } = true;

    public bool SmartCards { get; init; }

    public RdpAudio Audio { get; init; } = RdpAudio.Here;

    public RdpKeys Keys { get; init; } = RdpKeys.Remote;

    /// <summary>Ctrl+Alt with an arrow leaves the remote desktop instead of reaching it.</summary>
    public bool LeaveKeys { get; init; }

    /// <summary>The RD Gateway it always goes through, <c>host[:port]</c>; empty connects without one.</summary>
    public string Gateway { get; init; } = string.Empty;

    /// <summary>The user at <see cref="Gateway"/>; empty means the computer's own login.</summary>
    public string GatewayUser { get; init; } = string.Empty;

    private const int DefaultGatewayPort = 443;

    /// <summary><see cref="Gateway"/> with its port, as names of saved passwords have it; one that is no address stays as it is.</summary>
    [JsonIgnore]
    public string GatewayAddress => !TryParseGateway(Gateway, out string host, out int port) ? Gateway
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host)}:{port}");

    public static bool TryParseGateway(string text, out string host, out int port)
    {
        ArgumentNullException.ThrowIfNull(text);
        (host, port) = (string.Empty, DefaultGatewayPort);
        if (text.Length is 0 or > 260 || text.Any(char.IsWhiteSpace) || text.IndexOfAny(['@', ',', '#', '/', '\\', '?', '*', ';']) >= 0)
        {
            return false;
        }

        try
        {
            (_, host, int typed) = Session.ParseTarget("user@" + text);

            // ParseTarget's own port for a host without one is ssh's.
            if (text.Contains("]:", StringComparison.Ordinal) || text.Count(c => c == ':') == 1)
            {
                port = typed;
            }

            return true;
        }
        catch (SshConnectException)
        {
            return false;
        }
    }

    /// <summary>The fields of <c>rdp</c> this build does not know, written back as they were (PLAN.md 4.1).</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }
}

public static class TerminalTypes
{
    public const string Default = "xterm-256color";
    public const string Direct = "xterm-direct";
    public const string Xterm = "xterm";

    public static readonly string[] All = [Default, Direct, Xterm];

    public static bool IsValid(string? value) => value is Default or Direct or Xterm;
}

/// <summary>
/// A named connection profile. It holds only what the user typed: name, folder,
/// host/user/port, auth choice, the key <em>path</em> and terminal type. Passwords,
/// passphrases and key bytes have no field here and are never persisted.
/// </summary>
public sealed record SavedSession
{
    public string Name { get; init; } = string.Empty;

    public string Folder { get; init; } = string.Empty;

    public string Host { get; init; } = string.Empty;

    public int Port { get; init; } = 22;

    /// <summary>Empty means <see cref="AskUser"/> decides, as PuTTY's "when username is not specified".</summary>
    public string User { get; init; } = string.Empty;

    /// <summary>
    /// With an empty <see cref="User"/>: true asks for it when connecting
    /// (PuTTY's <c>login as:</c>), false uses the Windows user name.
    /// </summary>
    public bool AskUser { get; init; }

    public SavedSessionAuth Auth { get; init; } = SavedSessionAuth.Key;

    /// <summary>Empty means the OpenSSH default key (no <c>-i</c>).</summary>
    public string KeyPath { get; init; } = string.Empty;

    public string Terminal { get; init; } = TerminalTypes.Default;

    /// <summary>Opened in its own tab and connected when the app starts (PLAN.md 3.6).</summary>
    public bool Startup { get; init; }

    /// <summary>
    /// This session's place in the startup tabs, 1, 2, 3 …; 0 means none. The
    /// startup tabs open in this order; sessions with no place follow in the
    /// folder-and-name order (PLAN.md 3.6).
    /// </summary>
    public int StartupOrder { get; init; }

    /// <summary>The active tab after startup, at most one session (PLAN.md 3.6).</summary>
    public bool StartupActive { get; init; }

    /// <summary>In the taskbar menu's Favourites (PLAN.md 7).</summary>
    public bool Favorite { get; init; }

    /// <summary>Opens in its own window (PLAN.md 7.2).</summary>
    public bool OwnWindow { get; init; }

    /// <summary>The fields this build does not know (a newer build's), written back as they were (PLAN.md 4.1).</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>SSH or RDP (PLAN.md 3.13).</summary>
    public SessionProtocol Protocol { get; init; } = SessionProtocol.Ssh;

    /// <summary>The RDP settings; only used when <see cref="Protocol"/> is <see cref="SessionProtocol.Rdp"/>.</summary>
    public RdpSettings Rdp { get; init; } = new();

    /// <summary>mstsc's default port; the record's <see cref="Port"/> default stays SSH's 22.</summary>
    public const int DefaultRdpPort = 3389;

    /// <summary>Terminal font family; empty means the settings' default.</summary>
    public string Font { get; init; } = string.Empty;

    /// <summary>Terminal font size in points; 0 means the settings' default.</summary>
    public int FontSize { get; init; }

    /// <summary>
    /// The terminal's colour scheme (<see cref="ColorSchemes.Word"/>); empty means the
    /// settings', and so does a word this build does not know, which stays in the file.
    /// </summary>
    public string TerminalColours { get; init; } = string.Empty;

    /// <summary>Seconds between keepalives, 0 off; null means the settings'.</summary>
    public int? KeepAlive { get; init; }

    /// <summary>zlib on or off; null means the settings'.</summary>
    public bool? Compression { get; init; }

    /// <summary>Offer the server the older algorithms too (PLAN.md 2.2, 3.4); as a jump host, for this one's own connection.</summary>
    public bool OlderAlgorithms { get; init; }

    /// <summary><c>NAME=value</c> lines, sent as <c>env</c> requests (PLAN.md 3.4).</summary>
    public string Environment { get; init; } = string.Empty;

    /// <summary>The <c>AFTER LOGIN</c> lines, typed into the shell in order (PLAN.md 3.4).</summary>
    public string LoginCommands { get; init; } = string.Empty;

    /// <summary>The command that serves this session's files, as typed (PLAN.md 3.4); empty is the server's own SFTP.</summary>
    public string FilesCommand { get; init; } = string.Empty;

    /// <summary><see cref="PortForward"/> lines: <c>L 8080:host:80</c>, <c>R …</c>, <c>D 1080</c>.</summary>
    public string Forwards { get; init; } = string.Empty;

    /// <summary>A <see cref="ProxySetting"/> as typed (<c>socks5://host:1080</c>); empty connects directly.</summary>
    public string Proxy { get; init; } = string.Empty;

    /// <summary>Lend the server the local SSH agent (PLAN.md 3.10).</summary>
    public bool ForwardAgent { get; init; }

    /// <summary>Offer every agent key; otherwise only the session's authenticated key.</summary>
    public bool ForwardAllAgentKeys { get; init; }

    /// <summary>Delegate the Kerberos ticket to the server, for kerberos auth (PLAN.md 3.12).</summary>
    public bool DelegateKerberos { get; init; }

    /// <summary>This session's own saved commands, one <c>name = text</c> a line (PLAN.md 4.1).</summary>
    public string Commands { get; init; } = string.Empty;

    /// <summary>Log this session's output (PLAN.md 5); SSH only, off by default.</summary>
    public bool Log { get; init; }

    /// <summary>One of red, amber, green, blue, violet; empty is none (PLAN.md 4.1).</summary>
    public string Colour { get; init; } = string.Empty;

    /// <summary>Whether the pill and the drawer row show a stripe.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasColour => Colour.Length > 0;

    /// <summary>The X server to forward X11 to (<c>localhost:0</c>); empty is off (PLAN.md 3.11).</summary>
    public string X11 { get; init; } = string.Empty;

    /// <summary>The name of the saved session to go through (PLAN.md 3.9); empty connects directly.</summary>
    public string Jump { get; init; } = string.Empty;

    /// <summary>The host's wake MAC, canonical lower-case; empty means no wake (PLAN.md 3.14).</summary>
    public string WakeMac { get; init; } = string.Empty;

    /// <summary>Seconds to wait for the port after waking; null means <see cref="Wake.DefaultWaitSeconds"/>.</summary>
    public int? WakeWait { get; init; }

    /// <summary>The parsed <see cref="Proxy"/>; null when there is none (or it is invalid).</summary>
    [JsonIgnore]
    public ProxySetting? ParsedProxy => ProxySetting.TryParse(Proxy, out ProxySetting? proxy, out _) ? proxy : null;

    /// <summary>Nothing between this PC and the host: only then is the host itself looked for, pinged or woken.</summary>
    [JsonIgnore]
    public bool IsDirect => Jump.Length == 0 && Proxy.Length == 0 && Rdp.Gateway.Length == 0;

    /// <summary>
    /// The Credential Manager target of the RD Gateway's own password, <c>gateway:user@host:port</c>; empty without a
    /// gateway, or when that gets the computer's login.
    /// </summary>
    [JsonIgnore]
    public string GatewayCredentialTarget =>
        Rdp.Gateway.Length > 0 && Rdp.GatewayUser.Length > 0 ? $"gateway:{Rdp.GatewayUser}@{Rdp.GatewayAddress}" : string.Empty;

    /// <summary>The options this session connects with, defaults filled in from <paramref name="settings"/>.</summary>
    public ConnectOptions OptionsWith(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new ConnectOptions
        {
            KeepAlive = TimeSpan.FromSeconds(KeepAlive ?? settings.KeepAliveSeconds),
            Compression = Compression ?? settings.Compression,
            OlderAlgorithms = OlderAlgorithms,
            Environment = TryParseEnvironment(Environment, out IReadOnlyList<KeyValuePair<string, string>> pairs, out _) ? pairs : [],
            Forwards = PortForward.TryParseAll(Forwards, out IReadOnlyList<PortForward> forwards, out _) ? forwards : [],
            Proxy = ParsedProxy,
            FilesCommand = FilesCommand.Trim(),
            ForwardAgent = ForwardAgent,
            ForwardAllAgentKeys = ForwardAllAgentKeys && ForwardAgent,
            X11 = X11Display.TryParse(X11, out X11Display? display, out _) ? display : null,
        };
    }

    /// <summary>
    /// This session as a jump host: its target and the auth it uses without
    /// asking. A password session's saved password is read when the server asks;
    /// a user to ask for cannot be asked on the way.
    /// </summary>
    public bool TryAsJump(out JumpHost? jump, out string error)
    {
        jump = null;
        if (EffectiveUser.Length == 0)
        {
            error = $"jump host {Name} has no user: set one, or Windows user";
            return false;
        }

        // This session alone, as one hop: its own jump hosts need the saved
        // sessions, which the other overload takes.
        jump = new JumpHost(Name, Target, AuthAsJump()) { OlderAlgorithms = OlderAlgorithms };
        error = string.Empty;
        return true;
    }

    /// <summary>The chain above this session, as the jump host the target dials.</summary>
    public bool TryAsJump(IReadOnlyList<SavedSession> all, out JumpHost? jump, out string error)
    {
        ArgumentNullException.ThrowIfNull(all);
        return TryBuildVia(all, Name, Jump, out jump, out error);
    }

    private AuthRequest AuthAsJump() => Auth == SavedSessionAuth.Password
        ? new AuthRequest { Kind = AuthKind.Password, SavedPassword = () => SavedPasswords.ReadForLogin(EffectiveUser, Host, Port) }
        : new AuthRequest
        {
            Kind = Auth switch
            {
                SavedSessionAuth.Kerberos => AuthKind.Kerberos,
                SavedSessionAuth.Agent => AuthKind.Agent,
                _ => AuthKind.Key,
            },
            KeyPath = KeyPath,
        };

    private static bool TryBuildVia(
        IReadOnlyList<SavedSession> all,
        string name,
        string firstJump,
        out JumpHost? jump,
        out string error)
    {
        jump = null;
        var names = new List<string> { name };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        var hops = new List<SavedSession>();
        string next = firstJump;
        while (next.Length > 0)
        {
            if (!seen.Add(next))
            {
                error = $"jump hosts loop: {string.Join(" → ", names)} → {next}";
                return false;
            }

            if (hops.Count == 4)
            {
                error = $"jump hosts: at most 4 in a chain ({string.Join(" → ", names)} → …)";
                return false;
            }

            if (all.FirstOrDefault(candidate => string.Equals(candidate.Name, next, StringComparison.OrdinalIgnoreCase)) is not { } hop)
            {
                error = $"jump host {next} is not a saved session";
                return false;
            }

            if (hop.EffectiveUser.Length == 0)
            {
                error = $"jump host {hop.Name} has no user: set one, or Windows user";
                return false;
            }

            names.Add(hop.Name);
            hops.Add(hop);
            next = hop.Jump;
        }

        JumpHost? via = null;
        for (int i = hops.Count - 1; i >= 0; i--)
        {
            SavedSession hop = hops[i];
            via = new JumpHost(hop.Name, hop.Target, hop.AuthAsJump(), via) { OlderAlgorithms = hop.OlderAlgorithms };
        }

        jump = via;
        error = string.Empty;
        return true;
    }

    public const int MaxEnvironment = 32;

    /// <summary>
    /// <c>NAME=value</c> per line, blank lines ignored. Names as POSIX shells take
    /// them; values without control characters, so nothing can smuggle a line.
    /// </summary>
    public static bool TryParseEnvironment(string text, out IReadOnlyList<KeyValuePair<string, string>> pairs, out string error)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parsed = new List<KeyValuePair<string, string>>();
        pairs = parsed;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0)
            {
                continue;
            }

            int equals = line.IndexOf('=', StringComparison.Ordinal);
            string name = equals > 0 ? line[..equals].Trim() : string.Empty;
            string value = equals > 0 ? line[(equals + 1)..] : string.Empty;
            if (name.Length is 0 or > 64 || !(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
                !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                error = $"environment: {OneLine(line)} is not NAME=value";
                return false;
            }

            if (value.Length > 1024 || value.Any(char.IsControl))
            {
                error = $"environment: the value of {name} must be 0–1024 characters without control characters";
                return false;
            }

            parsed.Add(new(name, value));
        }

        if (parsed.Count > MaxEnvironment)
        {
            error = $"environment: at most {MaxEnvironment} variables";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static string OneLine(string text) => text.Length > 40 ? text[..40] + "…" : text;

    public const int MaxLoginCommandLines = 10;

    public const int MaxLoginCommandLength = 200;

    /// <summary>The one refusal an <c>AFTER LOGIN</c> field gets (PLAN.md 3.4).</summary>
    private const string LoginCommandsRule = "after login: at most 10 lines of 200 characters, no control characters";

    /// <summary>
    /// The <c>AFTER LOGIN</c> lines: blank lines ignored, at most
    /// <see cref="MaxLoginCommandLines"/>, each at most
    /// <see cref="MaxLoginCommandLength"/> characters and without control
    /// characters, so one line can never carry a second one.
    /// </summary>
    public static bool TryParseLoginCommands(string text, out IReadOnlyList<string> lines, out string error)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parsed = new List<string>();
        lines = parsed;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0)
            {
                continue;
            }

            if (line.Length > MaxLoginCommandLength || line.Any(char.IsControl))
            {
                error = LoginCommandsRule;
                return false;
            }

            parsed.Add(line);
        }

        if (parsed.Count > MaxLoginCommandLines)
        {
            error = LoginCommandsRule;
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// <c>name (2)</c>, <c>name (3)</c>…: the first that <paramref name="isTaken"/>
    /// refuses. A <c> (n)</c> suffix already on the name is replaced, not
    /// stacked, and the result fits the 60-character name limit.
    /// </summary>
    public static string UniqueName(string name, Func<string, bool> isTaken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(isTaken);
        string baseName = BaseName(name);
        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{baseName} ({suffix})";
            if (!isTaken(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>What <see cref="UniqueName"/> numbers: the name without a <c> (n)</c>, with room for one.</summary>
    internal static string BaseName(string name)
    {
        string baseName = name.Trim();
        int suffixStart = baseName.LastIndexOf(" (", StringComparison.Ordinal);
        if (suffixStart > 0 && baseName.EndsWith(')') &&
            int.TryParse(baseName[(suffixStart + 2)..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            baseName = baseName[..suffixStart];
        }

        return baseName.Length > 55 ? baseName[..55] : baseName;
    }

    /// <summary>The user to log in as; empty when it must be asked for.</summary>
    [JsonIgnore]
    public string EffectiveUser => EffectiveUserOf(User, AskUser);

    [JsonIgnore]
    public string Target => TargetOf(EffectiveUser, Host, Port);

    /// <summary>The Credential Manager target of an RDP password: <c>rdp:user@host[:port]</c>.</summary>
    [JsonIgnore]
    public string RdpCredentialTarget => RdpCredentialTargetOf(User, Host, Port);

    /// <summary>
    /// The Credential Manager target of an RDP password, with the user as typed
    /// and its domain kept: <c>rdp:CORP\bmr@dc.lan:3389</c>.
    /// </summary>
    public static string RdpCredentialTargetOf(string user, string host, int port) =>
        "rdp:" + TargetOf(user.Trim(), host, port);

    [JsonIgnore]
    public string AuthDisplay => AuthName(Auth);

    /// <summary>The table's user column: an empty user shows what it means.</summary>
    [JsonIgnore]
    public string UserDisplay => User.Length > 0 ? User : AskUser ? "ask" : $"{System.Environment.UserName} (windows)";

    public static string AuthName(SavedSessionAuth auth) => auth switch
    {
        SavedSessionAuth.Password => "password",
        SavedSessionAuth.Kerberos => "kerberos",
        SavedSessionAuth.Agent => "agent",
        _ => "key",
    };

    /// <summary>A typed user, else the Windows user name, else (asking) empty.</summary>
    public static string EffectiveUserOf(string user, bool askUser) =>
        user.Trim() is { Length: > 0 } typed ? typed : askUser ? string.Empty : System.Environment.UserName;

    [JsonIgnore]
    public string KeyDisplay => KeyPath.Length == 0 ? "default" : KeyPath;

    [JsonIgnore]
    public string CardName => Folder.Length == 0 ? Name : $"{Folder} / {Name}";

    [JsonIgnore]
    public string StartupMark => Startup ? "⚡" : string.Empty;

    public static string TargetOf(string user, string host, int port)
    {
        string renderedHost = host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;
        return port == 22 ? $"{user}@{renderedHost}" : $"{user}@{renderedHost}:{port}";
    }

    /// <summary>Case-insensitive, all words must match name, folder, host or user.</summary>
    public static bool MatchesFilter(SavedSession session, string filter)
    {
        ArgumentNullException.ThrowIfNull(session);
        string[] words = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string word in words)
        {
            if (!session.Name.Contains(word, StringComparison.OrdinalIgnoreCase) &&
                !session.Folder.Contains(word, StringComparison.OrdinalIgnoreCase) &&
                !session.Host.Contains(word, StringComparison.OrdinalIgnoreCase) &&
                !session.User.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryValidate(SavedSession session, out string error) =>
        TryValidate(session, [], out error);

    /// <summary>
    /// The same checks, plus that a jump host names an <c>ssh</c> session (an
    /// RDP session cannot be jumped through either way).
    /// </summary>
    public static bool TryValidate(SavedSession session, IReadOnlyList<SavedSession> all, out string error)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(all);

        string name = session.Name.Trim();
        if (name.Length is 0 or > 60 || name.Any(char.IsControl))
        {
            error = "name must be 1–60 characters and contain no control characters";
            return false;
        }

        // A JSON number reaches an enum unchecked, so a value that names nothing is refused here.
        if (!Enum.IsDefined(session.Auth))
        {
            error = "auth must be key, password, kerberos or agent";
            return false;
        }

        if (!Enum.IsDefined(session.Protocol))
        {
            error = "protocol must be ssh or rdp";
            return false;
        }

        if (!Enum.IsDefined(session.Rdp.Audio))
        {
            error = "rdp audio must be here, remote or off";
            return false;
        }

        if (!Enum.IsDefined(session.Rdp.Keys))
        {
            error = "rdp keys must be here, remote or fullScreen";
            return false;
        }

        string folder = session.Folder.Trim();
        if (folder.Length > 40 || folder.Any(char.IsControl))
        {
            error = "folder must be 0–40 characters and contain no control characters";
            return false;
        }

        string host = session.Host.Trim();
        if (host.Length is 0 or > 253 || host.Any(char.IsControl) || host.Any(char.IsWhiteSpace) ||
            host.IndexOfAny(['@', ',', '#', '[', ']', '/', '\\', '?', '*']) >= 0)
        {
            error = "host must be 1–253 characters and a valid host name or IP address";
            return false;
        }

        try
        {
            _ = Session.ParseTarget(TargetOf("user", host, 22));
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            error = "host must be 1–253 characters and a valid host name or IP address";
            return false;
        }

        if (session.Port is < 1 or > 65535)
        {
            error = "port must be 1–65535";
            return false;
        }

        // A Windows account may have a full name, with spaces, and up to 256 characters with its domain (PLAN.md 4.1).
        string user = session.User.Trim();
        bool rdpUser = session.Protocol == SessionProtocol.Rdp;
        if (user.Length > (rdpUser ? 256 : 64) || user.Any(c => char.IsWhiteSpace(c) && !(rdpUser && c == ' ')) || user.Contains(':') ||
            user.Any(char.IsControl) || (!rdpUser && user.Contains('@')))
        {
            error = rdpUser
                ? "user must be 0–256 characters without : or whitespace other than a space"
                : "user must be 0–64 characters without whitespace, @ or :";
            return false;
        }

        if (session.Protocol == SessionProtocol.Rdp)
        {
            if (session.Auth != SavedSessionAuth.Password)
            {
                error = "rdp sessions log in with a password";
                return false;
            }

            if (!string.Equals(session.Terminal, TerminalTypes.Default, StringComparison.Ordinal))
            {
                error = "terminal does not apply to an rdp session";
                return false;
            }

            if (session.Forwards.Trim().Length > 0)
            {
                error = "forwards do not apply to an rdp session";
                return false;
            }

            if (session.Proxy.Trim().Length > 0)
            {
                error = "proxy does not apply to an rdp session";
                return false;
            }

            string gateway = session.Rdp.Gateway.Trim();
            if (gateway.Length > 0 && !RdpSettings.TryParseGateway(gateway, out _, out _))
            {
                error = "gateway must be a host name or address, with :port when it is not 443";
                return false;
            }

            if (gateway.Length > 0 && session.Jump.Trim().Length > 0)
            {
                error = "a remote desktop goes through a jump host or a gateway, not both";
                return false;
            }

            string gatewayUser = session.Rdp.GatewayUser.Trim();
            if (gatewayUser.Length > 256 || gatewayUser.Contains(':') || gatewayUser.Any(c => char.IsControl(c) || (char.IsWhiteSpace(c) && c != ' ')))
            {
                error = "gateway user must be 0–256 characters without : or whitespace other than a space";
                return false;
            }

            if (session.X11.Trim().Length > 0)
            {
                error = "x11 does not apply to an rdp session";
                return false;
            }

            if (session.ForwardAgent)
            {
                error = "agent forwarding does not apply to an rdp session";
                return false;
            }

            if (session.Environment.Trim().Length > 0)
            {
                error = "environment does not apply to an rdp session";
                return false;
            }

            if (session.LoginCommands.Trim().Length > 0)
            {
                error = "after login does not apply to an rdp session";
                return false;
            }

            if (session.FilesCommand.Trim().Length > 0)
            {
                error = "files command does not apply to an rdp session";
                return false;
            }

            if (session.KeyPath.Length > 0)
            {
                error = "key path does not apply to an rdp session";
                return false;
            }

            if (session.DelegateKerberos)
            {
                error = "kerberos delegation does not apply to an rdp session";
                return false;
            }

            if (session.KeepAlive is not null)
            {
                error = "keepalive does not apply to an rdp session";
                return false;
            }

            if (session.Compression is not null)
            {
                error = "compression does not apply to an rdp session";
                return false;
            }

            if (session.OlderAlgorithms)
            {
                error = "older algorithms do not apply to an rdp session";
                return false;
            }

            if (session.Font.Trim().Length > 0)
            {
                error = "font does not apply to an rdp session";
                return false;
            }

            if (session.FontSize != 0)
            {
                error = "font size does not apply to an rdp session";
                return false;
            }

            if (session.TerminalColours.Trim().Length > 0)
            {
                error = "terminal colours do not apply to an rdp session";
                return false;
            }
        }

        if (session.Auth == SavedSessionAuth.Key)
        {
            if (session.KeyPath.Length > 1024 || session.KeyPath.Any(char.IsControl))
            {
                error = "key path must be 0–1024 characters and contain no control characters";
                return false;
            }
        }
        else if (session.KeyPath.Length != 0)
        {
            error = $"{AuthName(session.Auth)} auth cannot store a key path";
            return false;
        }

        if (!SavedCommands.TryParse(session.Commands, out _, out string commandsError))
        {
            error = commandsError;
            return false;
        }

        if (!SessionColours.IsValid(session.Colour))
        {
            error = SessionColours.Rule;
            return false;
        }

        if (!TerminalTypes.IsValid(session.Terminal))
        {
            error = "terminal type must be xterm-256color, xterm-direct or xterm";
            return false;
        }

        if (session.KeepAlive is < 0 or > AppSettings.MaxKeepAlive)
        {
            error = $"keepalive must be 0–{AppSettings.MaxKeepAlive} seconds";
            return false;
        }

        if (!TryParseEnvironment(session.Environment, out _, out error) ||
            !TryParseLoginCommands(session.LoginCommands, out _, out error) ||
            !PortForward.TryParseAll(session.Forwards, out _, out error) ||
            !ProxySetting.TryParse(session.Proxy, out _, out error) ||
            !X11Display.TryParse(session.X11, out _, out error))
        {
            return false;
        }

        if (!Ssh.App.FilesCommand.IsValid(session.FilesCommand))
        {
            error = Ssh.App.FilesCommand.Rule;
            return false;
        }

        if (session.Jump.Length > 60 || session.Jump.Any(char.IsControl) ||
            (session.Jump.Length > 0 && string.Equals(session.Jump.Trim(), session.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            error = "jump host must be another saved session";
            return false;
        }

        if (session.Jump.Length > 0 &&
            all.FirstOrDefault(other => string.Equals(other.Name.Trim(), session.Jump.Trim(), StringComparison.OrdinalIgnoreCase)) is { } jumpTarget &&
            jumpTarget.Protocol != SessionProtocol.Ssh)
        {
            error = "jump host must be an ssh session";
            return false;
        }

        if (session.WakeMac.Length > 0 && !Wake.TryParseMac(session.WakeMac, out _))
        {
            error = "wake MAC is not a MAC address (aa:bb:cc:dd:ee:ff)";
            return false;
        }

        if (session.WakeWait is < Wake.MinWaitSeconds or > Wake.MaxWaitSeconds)
        {
            error = $"wake wait is {Wake.MinWaitSeconds} to {Wake.MaxWaitSeconds} seconds";
            return false;
        }

        if (session.Font.Length > 0 && !AppSettings.IsFontName(session.Font))
        {
            error = "font must be a font family name";
            return false;
        }

        if (session.FontSize != 0 && session.FontSize is < AppSettings.MinFontSize or > AppSettings.MaxFontSize)
        {
            error = $"font size must be {AppSettings.MinFontSize}–{AppSettings.MaxFontSize}";
            return false;
        }

        if (session.TerminalColours.Length > 40 || session.TerminalColours.Any(char.IsControl))
        {
            error = "terminal colours must be the name of a colour scheme";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// This session with the unknown fields of <paramref name="other"/>, or with
    /// none: the form does not show them, and an import does not take them.
    /// </summary>
    public SavedSession WithUnknownOf(SavedSession? other) => this with
    {
        Unknown = other?.Unknown,
        Rdp = Rdp with { Unknown = Protocol == SessionProtocol.Rdp ? other?.Rdp.Unknown : null },
    };

    public SavedSession Normalized() => this with
    {
        Name = Name.Trim(),
        Folder = Folder.Trim(),
        Host = Host.Trim(),
        User = User.Trim(),
        KeyPath = Auth == SavedSessionAuth.Key || Protocol == SessionProtocol.Rdp ? KeyPath.Trim() : string.Empty,
        Terminal = string.IsNullOrWhiteSpace(Terminal) ? TerminalTypes.Default : Terminal.Trim(),
        Log = Protocol == SessionProtocol.Ssh && Log,
        Colour = Colour.Trim(),
        Font = Font.Trim(),
        TerminalColours = TerminalColours.Trim(),
        Environment = Environment.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'),
        LoginCommands = LoginCommands.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'),
        Commands = Protocol == SessionProtocol.Ssh ? Commands.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n') : string.Empty,
        Forwards = Forwards.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'),
        FilesCommand = FilesCommand.Trim(),
        Proxy = Proxy.Trim(),
        Jump = Jump.Trim(),
        Rdp = Rdp with { Gateway = Rdp.Gateway.Trim(), GatewayUser = Rdp.Gateway.Trim().Length > 0 ? Rdp.GatewayUser.Trim() : string.Empty },
        WakeMac = Wake.TryParseMac(WakeMac, out string wakeMac) ? wakeMac : WakeMac.Trim(),
        X11 = X11.Trim(),
    };
}

public sealed record SavedSessionLoadResult(
    IReadOnlyList<SavedSession> Sessions,
    string? Error,
    bool FileExists,
    int Version = 0)
{
    /// <summary>Every folder in the file, empty ones included, in the file's order.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    /// <summary>A folder's colour by its spelling (PLAN.md 4.1); empty when none has one.</summary>
    public IReadOnlyDictionary<string, string> FolderColours { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The file's own fields this build does not know (PLAN.md 4.1).</summary>
    public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>Reads a missing, bad or negative startup order as no place, keeping the rest of the file.</summary>
internal sealed class StartupOrderConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int value) && value > 0)
        {
            return value;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return null;
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (value is > 0)
        {
            writer.WriteNumberValue(value.Value);
            return;
        }

        writer.WriteNullValue();
    }
}

/// <summary>
/// Reads and writes <c>sessions.json</c> in the settings folder (PLAN.md 4.7). The file is metadata
/// only; <see cref="Ssh.App.SavedSession"/> has no secret fields. It keeps a
/// <c>folders</c> list of its own, so empty folders persist. Version 4, the first
/// release's, is read and upgraded on the first save, keeping one
/// <c>sessions.v4.json</c> backup.
/// </summary>
public sealed class SavedSessionStore
{
    public const int CurrentVersion = 5;
    public const int MaxSessions = 2000;

    /// <summary>Why a save is refused while the file it could not read is still there.</summary>
    public const string LoadFailedRefusal = "sessions.json could not be read · fix it or use the backup";

    /// <summary>Why a save is refused when another program or window has saved since this one read the file.</summary>
    public const string ChangedOutside = "sessions.json changed outside this window · try again";

    /// <summary>Larger than 2,000 sessions can need; a corrupt or synced file is refused before it is read.</summary>
    public const long MaxFileBytes = 8 * 1024 * 1024;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// The startup tabs in the order they open: those with a place first, by it;
    /// then those with none in today's folder-and-name order (PLAN.md 3.6). A tie
    /// on the same place keeps that fallback order.
    /// </summary>
    public static IReadOnlyList<SavedSession> InStartupOrder(IReadOnlyList<SavedSession> all)
    {
        ArgumentNullException.ThrowIfNull(all);
        return
        [
            .. all
                .Where(session => session.Startup)
                .OrderBy(session => session.StartupOrder > 0 ? 0 : 1)
                .ThenBy(session => session.StartupOrder)
                .ThenBy(session => session.Folder.Length == 0 ? 0 : 1)
                .ThenBy(session => session.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(session => session.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>
    /// The sessions with the named ones at 1 … n in the given order and every
    /// other session not at startup with no place; a name with no session is
    /// skipped. The session named <paramref name="active"/> (case ignored) is
    /// marked active if it is in <paramref name="names"/>, else nobody is. The
    /// list's own order is kept (PLAN.md 3.6).
    /// </summary>
    public static IReadOnlyList<SavedSession> WithStartupOrder(
        IReadOnlyList<SavedSession> all,
        IReadOnlyList<string> names,
        string? active)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(names);
        var places = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int next = 1;
        foreach (string name in names)
        {
            if (all.Any(session => string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase)) &&
                !places.ContainsKey(name))
            {
                places[name] = next++;
            }
        }

        bool activeAtStartup = active is not null && places.ContainsKey(active);
        return
        [
            .. all.Select(session =>
            {
                bool atStartup = places.TryGetValue(session.Name, out int place);
                return session with
                {
                    Startup = atStartup,
                    StartupOrder = atStartup ? place : 0,
                    StartupActive = activeAtStartup && string.Equals(session.Name, active, StringComparison.OrdinalIgnoreCase),
                };
            }),
        ];
    }

    /// <summary>The first session in startup order marked active, or null (PLAN.md 3.6).</summary>
    public static SavedSession? ActiveStartup(IReadOnlyList<SavedSession> startup)
    {
        ArgumentNullException.ThrowIfNull(startup);
        return startup.FirstOrDefault(session => session.StartupActive);
    }

    /// <summary>
    /// The sessions and the place a form save gives its session (PLAN.md 3.6):
    /// the checkbox off leaves the list as it is with no place; a session
    /// already at startup keeps its place as it is (0 included); otherwise every
    /// startup session without a place is numbered first, in the order it opens,
    /// so a newly ticked session joins the end.
    /// </summary>
    public static (IReadOnlyList<SavedSession> Sessions, int Order) StartupForForm(
        IReadOnlyList<SavedSession> all,
        string? originalName,
        bool startup)
    {
        ArgumentNullException.ThrowIfNull(all);
        if (!startup)
        {
            if (originalName is { Length: > 0 } off)
            {
                return
                (
                    [
                        .. all.Select(session => string.Equals(session.Name, off, StringComparison.OrdinalIgnoreCase)
                            ? session with { StartupActive = false }
                            : session),
                    ],
                    0
                );
            }

            return (all, 0);
        }

        if (originalName is { Length: > 0 } name &&
            all.FirstOrDefault(session => string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase)) is { Startup: true } before)
        {
            return (all, before.StartupOrder);
        }

        IReadOnlyList<SavedSession> numbered =
            all.Any(session => session.Startup && session.StartupOrder == 0)
                ? WithStartupOrder(
                    all,
                    [.. InStartupOrder(all).Select(session => session.Name)],
                    ActiveStartup(InStartupOrder(all))?.Name)
                : all;
        int highest = numbered.Count == 0 ? 0 : numbered.Max(session => session.StartupOrder);
        return (numbered, highest + 1);
    }

    private SavedSessionLoadResult? _cachedResult;
    private FileStamp? _cachedStamp;
    private FileStamp? _loaded;
    private int _loadedVersion;
    private string? _loadError;
    private IReadOnlyList<string> _folders = [];
    private IReadOnlyList<SavedSession> _sessions = [];

    private static readonly object SharedLock = new();
    private static readonly Dictionary<string, SavedSessionStore> SharedStores = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _readLock = new();
    private readonly AppFile _file;

    public SavedSessionStore(string? filePath = null)
    {
        // Without a path it follows the settings when they move: the drawer and each tab keep their store.
        _file = filePath is null ? AppFile.Sessions : AppFile.Sessions.At(Path.GetFullPath(filePath));
    }

    /// <summary>The one store every reader of the default file shares (PLAN.md 4.1).</summary>
    public static SavedSessionStore Shared => SharedFor();

    /// <summary>Drops the shared store for a path (a test's cleanup; the cache never evicts).</summary>
    internal static void Forget(string filePath)
    {
        lock (SharedLock)
        {
            SharedStores.Remove(Path.GetFullPath(filePath));
        }
    }

    /// <summary>
    /// The one store every reader of <paramref name="filePath"/> shares; the path
    /// is looked up each time, so a test's own <c>SSH_SESSIONS</c> file is honoured.
    /// </summary>
    public static SavedSessionStore SharedFor(string? filePath = null)
    {
        string path = Path.GetFullPath(filePath ?? DefaultPath);
        lock (SharedLock)
        {
            if (!SharedStores.TryGetValue(path, out SavedSessionStore? store))
            {
                store = new SavedSessionStore(path);
                SharedStores[path] = store;
            }

            return store;
        }
    }

    /// <summary>
    /// The shared read: the cached result while the file's stamp is unchanged,
    /// parsed once and safe from any thread (PLAN.md 4.1).
    /// </summary>
    public SavedSessionLoadResult Read()
    {
        lock (_readLock)
        {
            return LoadIfChanged();
        }
    }

    public string FilePath => _file.FilePath;

    /// <summary>Every folder as of the last <see cref="Load"/> or write, empty ones included.</summary>
    public IReadOnlyList<string> Folders => _folders;

    private Dictionary<string, string> _folderColours = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, JsonElement>? _unknown;

    /// <summary>A folder's colour by its spelling, as of the last load or write (PLAN.md 4.1).</summary>
    public IReadOnlyDictionary<string, string> FolderColours => _folderColours;

    /// <summary>The colour a session shows: its own, else its folder's (PLAN.md 4.1).</summary>
    public string ColourOf(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Colour.Length > 0
            ? session.Colour
            : _folderColours.TryGetValue(session.Folder.Trim(), out string? folderColour) ? folderColour : string.Empty;
    }

    public static string DefaultPath => AppFile.Sessions.FilePath;

    /// <summary>Where the one backup of a file loaded at <paramref name="version"/> goes.</summary>
    public string BackupPathFor(int version) => Path.Combine(Path.GetDirectoryName(FilePath)!, $"sessions.v{version}.json");

    /// <summary>The previous file, kept before every save (PLAN.md 4.1).</summary>
    public string BackupFilePath => FilePath + ".bak";

    /// <summary>Where a file that did not load is kept when the backup replaces it.</summary>
    public string BadFilePath => _file.BadPath;

    /// <summary>Why a file a newer version has written does not load. Nothing is wrong with it, so its backup is not offered.</summary>
    private string NewerVersion => $"{FileName} was written by a newer GlitchPipe · update this one";

    /// <summary>Why a file from before the first release does not load: versions 1 to 3, which no release has written.</summary>
    private string OlderVersion => $"{FileName} is from a version before the first release · it is left as it is";

    /// <summary>What to say of a file whose version is not one this build reads, though nothing is wrong with it.</summary>
    private string? OtherVersion(int version) => version > CurrentVersion ? NewerVersion : version is >= 1 and < 4 ? OlderVersion : null;

    /// <summary>The file is another version's: it is never written over, renamed or replaced by the backup.</summary>
    private bool IsOtherVersions => _loadError is { } error && (error == NewerVersion || error == OlderVersion);

    /// <summary>True when the backup loads with no error and the file needs it.</summary>
    public bool HasUsableBackup() => !IsOtherVersions && File.Exists(BackupFilePath) && new SavedSessionStore(BackupFilePath).Load().Error is null;

    /// <summary>
    /// The file is not there, and the sessions that were in it are in the backup: something took it away. Taken for an
    /// empty list, its next two saves would replace the backup too (PLAN.md 4.1), also one of a version that is not read.
    /// </summary>
    private bool IsGone()
    {
        if (_file.Stamp().Exists || !File.Exists(BackupFilePath)) // a link to a file that is away is gone too
        {
            return false;
        }

        try
        {
            // Open to nobody's writes while it is read below.
            using var backup = new FileStream(BackupFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var kept = new SavedSessionStore(BackupFilePath);
            return kept.Load() is { Error: null, Sessions.Count: > 0 } || kept.IsOtherVersions;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // whoever took the file has the backup too: what is in it nobody knows yet
        }
    }

    /// <summary>
    /// Makes the backup the file (PLAN.md 4.1), keeping an unreadable one as .bad. Not when the file can be read by now:
    /// another window or copy of the app may have used the backup and saved since. Returns what to say.
    /// </summary>
    public string UseBackup()
    {
        string done;
        using (_file.Lock())
        {
            bool there = _file.Stamp().Exists;
            var now = new SavedSessionStore(FilePath);
            if (there && now.Load().Error is null)
            {
                done = "sessions.json can be read again";
            }
            else if (now.IsOtherVersions)
            {
                done = now._loadError!;
            }
            else
            {
                string backup = _file.At(BackupFilePath).Read().Text ?? throw new IOException($"could not read {Path.GetFileName(BackupFilePath)}");
                if (there)
                {
                    KeepBad();
                }

                _file.Write(backup);
                done = there ? "backup in use · the unreadable file is kept as sessions.json.bad" : "backup in use";
            }
        }

        Load();
        JumpListBuilder.RequestRefresh();
        return done;
    }

    private void KeepBad()
    {
        try
        {
            if (_file.KeepBad())
            {
                MakeWritable(FilePath);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Its mark cannot be taken off: moved instead.
        }

        File.Move(FilePath, BadFilePath, overwrite: true); // it may be moved, though not read
    }

    /// <summary>Puts sessions, folders and (when given) their colours back, with the same changed-file check as a save.</summary>
    public void Restore(IReadOnlyList<SavedSession> sessions, IReadOnlyList<string> folders, IReadOnlyDictionary<string, string>? colours = null) =>
        Commit(sessions, folders, colours);

    /// <summary>One saved session as JSON, for window.json's pending password removal.</summary>
    public static string ToJson(SavedSession session) => JsonSerializer.Serialize(ToSessionJson(session), JsonOptions);

    /// <summary>The session from <see cref="ToJson"/>, or null when it does not parse.</summary>
    public static SavedSession? FromJson(string json)
    {
        try
        {
            SessionJson? parsed = JsonSerializer.Deserialize<SessionJson>(json, JsonOptions);
            return parsed is null ? null : SessionOf(parsed);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The cached result while the file's stamp is unchanged; a load otherwise.
    /// A result with an error is never cached: a file held by a sync client or
    /// a scanner for a moment reads again at the next call (vetting R126-1).
    /// </summary>
    public SavedSessionLoadResult LoadIfChanged()
    {
        lock (_readLock)
        {
            FileStamp stamp = _file.Stamp();
            if (_cachedResult is not null && stamp == _cachedStamp)
            {
                return _cachedResult;
            }

            if (SharedParse(stamp) is { } shared)
            {
                Adopt(shared, stamp);
                return shared;
            }

            return LoadAndCache(stamp);
        }
    }

    /// <summary>
    /// The shared store's parse of the file as it is now (<paramref name="stamp"/>),
    /// read once for every store of that file: the drawer, each tab and the sheets
    /// keep their own store, so each save still refuses a file that changed since
    /// that store read it, but they do not parse it each (PLAN.md 4.1). Null for
    /// the shared store itself, or when the file moved on while it was read.
    /// </summary>
    private SavedSessionLoadResult? SharedParse(FileStamp stamp)
    {
        SavedSessionStore shared = SharedFor(FilePath);
        if (ReferenceEquals(shared, this))
        {
            return null;
        }

        SavedSessionLoadResult result = shared.Read();
        lock (shared._readLock)
        {
            return result.Error is null && ReferenceEquals(result, shared._cachedResult) && shared._cachedStamp == stamp ? result : null;
        }
    }

    /// <summary>Takes a parse of the file at <paramref name="stamp"/> as this store's own load.</summary>
    private void Adopt(SavedSessionLoadResult result, FileStamp stamp)
    {
        _loaded = stamp;
        _loadedVersion = result.Version;
        _loadError = null;
        _folders = result.Folders;
        _folderColours = new Dictionary<string, string>(result.FolderColours, StringComparer.OrdinalIgnoreCase);
        _unknown = result.Unknown;
        _sessions = result.Sessions;
        _cachedResult = result;
        _cachedStamp = stamp;
    }

    /// <summary>
    /// Reads the file now, whatever its stamp, and keeps the result as the cache
    /// (the drawer, every tab and the sheets share this store: PLAN.md 4.1).
    /// </summary>
    public SavedSessionLoadResult Load()
    {
        lock (_readLock)
        {
            return LoadAndCache(_file.Stamp());
        }
    }

    /// <summary>
    /// A load kept as the cache under <paramref name="stamp"/>, the stamp the read
    /// was taken under: a save that landed while it read then shows as a change
    /// next time instead of being hidden (V19). A result with an error is never kept.
    /// </summary>
    private SavedSessionLoadResult LoadAndCache(FileStamp stamp)
    {
        SavedSessionLoadResult result = LoadFile();
        bool keep = result.Error is null;
        _cachedResult = keep ? result : null;
        _cachedStamp = keep ? stamp : null;
        return result;
    }

    /// <summary>The version a file states, whatever else it holds; 0 when it is no JSON or states none.</summary>
    private static int VersionOf(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<VersionOnly>(text, JsonOptions)?.Version ?? 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>As <see cref="AppSettings.Warm"/>, for sessions.json.</summary>
    internal static void Warm() => _ = JsonSerializer.Deserialize<SessionFile>(
        """{ "version": 5, "folders": ["a"], "sessions": [{ "name": "a", "auth": "key", "port": 22, "log": true }] }""", JsonOptions);

    private SavedSessionLoadResult LoadFile()
    {
        // The stamp is taken before the read and is what this load records: a
        // save by another window between the two is then a change this window
        // sees, instead of an old file under a new stamp (V19).
        (FileStamp before, string? text, string? unread) = ReadText();
        if (text is null)
        {
            ResetState(before, unread);
            return new SavedSessionLoadResult([], unread, FileExists: before.Exists);
        }

        _loaded = before;
        SessionFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SessionFile>(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            string? other = OtherVersion(VersionOf(text)); // what it holds need not have the form known here
            string message = other ?? $"{FileName} is not valid saved-session JSON";
            if (other is null && ex.LineNumber is { } line)
            {
                message += $" · line {line + 1}";
            }

            ResetState(_loaded, message);
            return new SavedSessionLoadResult([], message, FileExists: true, _loadedVersion);
        }

        if (file is null || file.Version is not (4 or 5) || file.Sessions is null)
        {
            string message = OtherVersion(file?.Version ?? 0) ?? $"{FileName} has an unsupported version";
            ResetState(_loaded, message);
            return new SavedSessionLoadResult([], message, FileExists: true, _loadedVersion);
        }

        _loadedVersion = file.Version;

        if (!TryReadFolders(file.Folders, out IReadOnlyList<string> declared, out string? folderError))
        {
            string message = $"{FileName}: {folderError}";
            ResetState(_loaded, message);
            return new SavedSessionLoadResult([], message, FileExists: true, file.Version);
        }

        // Each session with its place in the file, counted from 1: version 4
        // is sorted below, but a message still names the file's place.
        var read = new List<(SavedSession Session, int Place)>(file.Sessions.Count);
        for (int index = 0; index < file.Sessions.Count; index++)
        {
            SessionJson? session = file.Sessions[index];
            if (session is null)
            {
                string message = $"{FileName}: session {index + 1} is not a session";
                ResetState(_loaded, message);
                return new SavedSessionLoadResult([], message, FileExists: true, file.Version);
            }

            read.Add((SessionOf(session), index + 1));
        }

        if (file.Version < 5)
        {
            // Version 4 showed its rows sorted; keep that order as its v5 order.
            read = [.. read.OrderBy(item => item.Session.Name, StringComparer.OrdinalIgnoreCase)];
            declared = [.. declared.OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)];
        }

        List<SavedSession> sessions = [.. read.Select(item => item.Session)];
        int[] filePlaces = [.. read.Select(item => item.Place)];
        if (!TryPrepare(sessions, declared, strictFolders: true, filePlaces, out IReadOnlyList<SavedSession> prepared, out IReadOnlyList<string> known, out string? error))
        {
            string message = $"{FileName}: {error}";
            ResetState(_loaded, message);
            return new SavedSessionLoadResult([], message, FileExists: true, file.Version);
        }

        if (!TryReadFolderColours(file.FolderColours, known, out Dictionary<string, string> folderColours, out string? colourError))
        {
            string message = $"{FileName}: {colourError}";
            ResetState(_loaded, message);
            return new SavedSessionLoadResult([], message, FileExists: true, file.Version);
        }

        _loadError = null;
        _folders = known;
        _folderColours = folderColours;
        _unknown = file.Unknown;
        _sessions = prepared;
        return new SavedSessionLoadResult(prepared, null, FileExists: true, file.Version) { Folders = known, FolderColours = folderColours, Unknown = file.Unknown };
    }

    /// <summary>The files whose last read failed: who waited for one in vain does not wait again before it was read once.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_unread = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The file's text with the stamp from before the read; neither text nor error: there is none, or a link to one that
    /// is not there yet. Another program (a
    /// backup, a sync client) may hold it for a moment, or put a new one in its place by taking the old one away first:
    /// that is waited for, up to a second.
    /// </summary>
    private (FileStamp Stamp, string? Text, string? Error) ReadText()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            FileStamp before = _file.Stamp();
            string error;
            try
            {
                FileRead read = default;
                try
                {
                    read = _file.Read(TimeSpan.Zero); // the wait is this loop's: a file that is gone is waited for as well
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // A link to nothing.
                }

                if (read.TooLarge)
                {
                    return (before, null, $"{FileName} is too large (over 8 MiB)");
                }

                if (read.Text is { } text)
                {
                    _ = s_unread.TryRemove(FilePath, out _);
                    return (before, text, null);
                }

                bool gone = IsGone();
                if (!gone && !before.Exists && !_file.Stamp().Exists)
                {
                    return (before, null, null);
                }

                // Not gone, but there before or after the read: it is being replaced, and the next look finds it.
                error = gone ? $"{FileName} is gone · its backup is still there" : $"could not read {FileName}: another program is replacing it";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"could not read {FileName}: {ex.Message}";
            }

            if (watch.Elapsed >= SafeFile.HeldFileWait || s_unread.ContainsKey(FilePath))
            {
                s_unread[FilePath] = true;
                return (before, null, error);
            }

            Thread.Sleep(50);
        }
    }

    private void ResetState(FileStamp? stamp, string? error)
    {
        _loaded = stamp;
        _loadedVersion = 0;
        _loadError = error;
        _folders = [];
        _folderColours = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _unknown = null;
        _sessions = [];
    }

    public void Save(IReadOnlyList<SavedSession> sessions) => Save(sessions, null);

    /// <summary>
    /// Saves the sessions and, in the same one write, gives each folder in
    /// <paramref name="addColours"/> that has none here its colour (an import):
    /// the backup is the file from before, not a step in between (review F070).
    /// </summary>
    public void Save(IReadOnlyList<SavedSession> sessions, IReadOnlyDictionary<string, string>? addColours)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count > MaxSessions)
        {
            throw new InvalidOperationException($"at most {MaxSessions.ToString("N0", CultureInfo.InvariantCulture)} saved sessions are supported");
        }

        if (_loaded is null)
        {
            _ = Load(); // a store that has not read the file yet cannot know that it does not load
        }

        if (_loadError is not null && (File.Exists(FilePath) || IsGone()))
        {
            // The file did not load: writing here would replace every session
            // it still holds with the ones in hand (vetting H-8). Restore and
            // Use Backup write on purpose and do not come through Save.
            throw new InvalidOperationException(IsOtherVersions ? _loadError : LoadFailedRefusal);
        }

        if (!TryPrepare(sessions, _folders, strictFolders: false, out IReadOnlyList<SavedSession> prepared, out IReadOnlyList<string> folders, out string? error))
        {
            throw new InvalidOperationException(error);
        }

        Dictionary<string, string>? colours = null;
        if (addColours is { Count: > 0 })
        {
            colours = new Dictionary<string, string>(_folderColours, StringComparer.OrdinalIgnoreCase);
            foreach ((string folder, string colour) in addColours)
            {
                if (colour.Length > 0 && SessionColours.IsValid(colour) && !colours.ContainsKey(folder))
                {
                    colours[folder] = colour;
                }
            }
        }

        Commit(prepared, folders, colours);
    }

    /// <summary>Sets or clears a folder's colour; one write, as every folder change (PLAN.md 4.1).</summary>
    public void SetFolderColour(string folder, string colour)
    {
        EnsureLoaded();
        if (FindFolder(folder) is not { } known)
        {
            throw new InvalidOperationException($"folder '{folder}' does not exist");
        }

        if (colour.Length > 0 && !SessionColours.IsValid(colour))
        {
            throw new InvalidOperationException(SessionColours.Rule);
        }

        var colours = new Dictionary<string, string>(_folderColours, StringComparer.OrdinalIgnoreCase);
        if (colour.Length == 0)
        {
            _ = colours.Remove(known);
        }
        else
        {
            colours[known] = colour;
        }

        Commit(_sessions, _folders, colours);
    }

    /// <summary>Writes the folder list's order, keeping the sessions as they are.</summary>
    public IReadOnlyList<string> SaveFolders(IReadOnlyList<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        EnsureLoaded();
        if (!TryPrepare(_sessions, folders, strictFolders: true, out IReadOnlyList<SavedSession> prepared, out IReadOnlyList<string> known, out string? error))
        {
            throw new InvalidOperationException(error);
        }

        Commit(prepared, known);
        return known;
    }

    /// <summary>
    /// Adds an empty folder, which persists with no session in it. A folder that
    /// already exists (ignoring case) returns its spelling without writing.
    /// </summary>
    public string CreateFolder(string name)
    {
        if (!TryValidateFolder(name, out string error))
        {
            throw new InvalidOperationException(error);
        }

        EnsureLoaded();
        string wanted = name.Trim();
        if (FindFolder(wanted) is { } existing)
        {
            return existing;
        }

        var folders = new List<string>(_folders) { wanted };
        Commit(_sessions, folders);
        return wanted;
    }

    /// <summary>
    /// Removes a folder, moving its sessions to the top level, in one write. No
    /// session and no saved password is touched.
    /// </summary>
    public IReadOnlyList<SavedSession> DeleteFolder(IReadOnlyList<SavedSession> sessions, string folder)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        EnsureLoaded();
        string? existing = FindFolder(folder) ?? FindSessionFolder(sessions, folder);
        if (existing is null)
        {
            throw new InvalidOperationException($"folder '{folder.Trim()}' does not exist");
        }

        var updated = sessions
            .Select(session => string.Equals(session.Folder, existing, StringComparison.OrdinalIgnoreCase)
                ? session with { Folder = string.Empty }
                : session)
            .ToList();
        var folders = _folders.Where(known => !string.Equals(known, existing, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!TryPrepare(updated, folders, strictFolders: false, out IReadOnlyList<SavedSession> prepared, out IReadOnlyList<string> known, out string? error))
        {
            throw new InvalidOperationException(error);
        }

        Commit(prepared, known);
        return prepared;
    }

    /// <summary>
    /// Moves a session to <paramref name="folder"/> in one write: empty is the
    /// top level, else an existing folder (its spelling is kept). A session
    /// already there is returned unchanged and nothing is written.
    /// </summary>
    public IReadOnlyList<SavedSession> MoveToFolder(IReadOnlyList<SavedSession> sessions, string name, string folder)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        EnsureLoaded();
        int index = IndexOfSession(sessions, name);
        if (index < 0)
        {
            throw new InvalidOperationException($"session '{name.Trim()}' does not exist");
        }

        string target = string.Empty;
        if (folder.Trim().Length > 0)
        {
            target = FindFolder(folder) ?? FindSessionFolder(sessions, folder)
                ?? throw new InvalidOperationException($"folder '{folder.Trim()}' does not exist");
        }

        if (string.Equals(sessions[index].Folder, target, StringComparison.OrdinalIgnoreCase))
        {
            return sessions;
        }

        IReadOnlyList<SavedSession> updated = MoveTo(sessions, name, target, int.MaxValue);
        if (!TryPrepare(updated, _folders, strictFolders: false, out IReadOnlyList<SavedSession> prepared, out IReadOnlyList<string> folders, out string? error))
        {
            throw new InvalidOperationException(error);
        }

        Commit(prepared, folders);
        return prepared;
    }

    /// <summary>
    /// Rewrites every session in <paramref name="oldFolder"/> to one folder name,
    /// or renames an empty folder, in a single write. Merging into an existing
    /// folder keeps that folder's first spelling.
    /// </summary>
    public IReadOnlyList<SavedSession> RenameFolder(
        IReadOnlyList<SavedSession> sessions,
        string oldFolder,
        string newFolder)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (!TryValidateFolder(newFolder, out string error))
        {
            throw new InvalidOperationException(error);
        }

        string wanted = newFolder.Trim();
        if (wanted.Length == 0)
        {
            throw new InvalidOperationException("folder must be 1–40 characters");
        }

        EnsureLoaded();
        string old = oldFolder.Trim();
        List<SavedSession> matches = sessions
            .Where(session => string.Equals(session.Folder, old, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (FindFolder(old) is null && matches.Count == 0)
        {
            throw new InvalidOperationException($"folder '{oldFolder}' does not exist");
        }

        string? merged = FindFolder(wanted);
        if (merged is not null && string.Equals(merged, old, StringComparison.OrdinalIgnoreCase))
        {
            merged = null;
        }

        merged ??= sessions.FirstOrDefault(session =>
            !matches.Contains(session) &&
            string.Equals(session.Folder, wanted, StringComparison.OrdinalIgnoreCase))?.Folder;
        string target = merged ?? wanted;
        var updated = sessions
            .Select(session => string.Equals(session.Folder, old, StringComparison.OrdinalIgnoreCase)
                ? session with { Folder = target }
                : session)
            .ToList();
        // The new name takes the old one's place in the list; a folder merged into keeps its own.
        List<string> folders = FindFolder(target) is { } there && !string.Equals(there, old, StringComparison.OrdinalIgnoreCase)
            ? [.. _folders.Where(known => !string.Equals(known, old, StringComparison.OrdinalIgnoreCase))]
            : [.. _folders.Select(known => string.Equals(known, old, StringComparison.OrdinalIgnoreCase) ? target : known)];
        if (!folders.Contains(target, StringComparer.OrdinalIgnoreCase))
        {
            folders.Add(target);
        }
        if (!TryPrepare(updated, folders, strictFolders: false, out IReadOnlyList<SavedSession> prepared, out IReadOnlyList<string> known, out string? renamedError))
        {
            throw new InvalidOperationException(renamedError);
        }

        var renamedColours = new Dictionary<string, string>(_folderColours, StringComparer.OrdinalIgnoreCase);
        if (renamedColours.Remove(old, out string? movedColour) && !renamedColours.ContainsKey(target))
        {
            renamedColours[target] = movedColour;
        }

        Commit(prepared, known, renamedColours);
        return prepared;
    }

    private void Commit(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<string> folders,
        IReadOnlyDictionary<string, string>? colours = null)
    {
        lock (_readLock)
        {
            CommitLocked(sessions, folders, colours);
        }

        JumpListBuilder.RequestRefresh();
    }

    private void CommitLocked(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<string> folders,
        IReadOnlyDictionary<string, string>? colours)
    {
        var keptColours = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string folder, string colour) in colours ?? _folderColours)
        {
            if (folders.FirstOrDefault(known => string.Equals(known, folder, StringComparison.OrdinalIgnoreCase)) is { } kept)
            {
                keptColours[kept] = colour;
            }
        }

        // What a load would refuse is never written, and never takes the backup's place.
        string text;
        try
        {
            text = TextOf(sessions, folders, keptColours);
        }
        catch (JsonException ex)
        {
            // Half a character in a value this build only keeps: .NET reads it past and does not write it.
            throw new InvalidOperationException($"{Path.GetFileName(FilePath)} holds a value that cannot be written again", ex);
        }

        if (!_file.Fits(text))
        {
            throw new InvalidOperationException("the sessions would be larger than sessions.json can be");
        }

        using (_file.Lock())
        {
            EnsureUnchanged();
            if (IsOtherVersions)
            {
                throw new InvalidOperationException(_loadError); // an undo comes here without Save's look at it
            }

            if (_file.Stamp().Exists && // a link to a file that is not there yet has nothing to keep
                _loadError is null &&
                (_loaded is not null || new SavedSessionStore(FilePath).Load().Error is null))
            {
                // Written as the file itself is: a program that holds the backup for a moment is waited for, and no
                // mark of the file (read-only, hidden) comes along, with which no later save could replace it.
                MakeWritable(BackupFilePath);
                string was = _file.Read().Text ?? throw new InvalidOperationException(ChangedOutside);
                EnsureUnchanged(); // the read may have waited for a program that was writing it
                _file.At(BackupFilePath).Write(was);
            }

            BackupOnce();
            _file.Write(text);
            _folders = folders;
            _folderColours = keptColours;
            _sessions = sessions;
            _loadError = null;
            _loadedVersion = CurrentVersion;
            _loaded = _file.Stamp();

            // What was just written is the cache: the reload after a save reads
            // nothing (every caller passes the prepared lists a load would give).
            _cachedResult = new SavedSessionLoadResult(sessions, null, FileExists: true, CurrentVersion) { Folders = folders, FolderColours = keptColours, Unknown = _unknown };
            _cachedStamp = _loaded;
            Publish(_cachedResult, _loaded.Value);
        }
    }

    private static void MakeWritable(string path)
    {
        if (File.Exists(path) && File.GetAttributes(path) is var attributes && attributes.HasFlag(FileAttributes.ReadOnly))
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    /// <summary>
    /// Hands a save's result to the shared store, so every other store of the
    /// file adopts it instead of parsing what this one just wrote (PLAN.md 4.1).
    /// </summary>
    private void Publish(SavedSessionLoadResult written, FileStamp stamp)
    {
        SavedSessionStore shared = SharedFor(FilePath);
        if (ReferenceEquals(shared, this))
        {
            return;
        }

        lock (shared._readLock)
        {
            shared.Adopt(written, stamp);
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded is null)
        {
            SavedSessionLoadResult loaded = Load();
            if (loaded.Error is { } error)
            {
                throw new InvalidOperationException(error);
            }

            return;
        }

        if (_loadError is { } loadError)
        {
            throw new InvalidOperationException(loadError);
        }
    }

    private void BackupOnce()
    {
        if (_loadedVersion is 4 &&
            File.Exists(FilePath) &&
            !File.Exists(BackupPathFor(_loadedVersion)))
        {
            File.Copy(FilePath, BackupPathFor(_loadedVersion));
        }
    }

    private string? FindFolder(string name)
    {
        string trimmed = name.Trim();
        return _folders.FirstOrDefault(folder => string.Equals(folder, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindSessionFolder(IReadOnlyList<SavedSession> sessions, string name)
    {
        string trimmed = name.Trim();
        return sessions
            .FirstOrDefault(session => session.Folder.Length > 0 &&
                string.Equals(session.Folder, trimmed, StringComparison.OrdinalIgnoreCase))?.Folder;
    }

    private static int IndexOfSession(IReadOnlyList<SavedSession> sessions, string name)
    {
        string trimmed = name.Trim();
        for (int index = 0; index < sessions.Count; index++)
        {
            if (string.Equals(sessions[index].Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool TryReadFolderColours(
        Dictionary<string, string>? raw,
        IReadOnlyList<string> folders,
        out Dictionary<string, string> colours,
        out string? error)
    {
        colours = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw is null)
        {
            error = null;
            return true;
        }

        foreach ((string name, string colour) in raw)
        {
            string? folder = folders.FirstOrDefault(known => string.Equals(known, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (folder is null || string.IsNullOrEmpty(colour) || !SessionColours.IsValid(colour))
            {
                // A null value is "could not be read", never a NullReference
                // out of every reader of the file (vetting H-6).
                error = $"folder colour: {name} must be a folder with one of red, amber, green, blue, violet";
                return false;
            }

            colours[folder] = colour;
        }

        error = null;
        return true;
    }

    private static bool TryReadFolders(List<string>? raw, out IReadOnlyList<string> folders, out string? error)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string? value in raw ?? [])
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length is 0 or > 40 || trimmed.Any(char.IsControl))
            {
                folders = [];
                error = $"folder '{FolderDisplay(trimmed)}' must be 1–40 characters and contain no control characters";
                return false;
            }

            if (!seen.TryAdd(trimmed, trimmed))
            {
                folders = [];
                error = $"folder '{trimmed}' is listed twice";
                return false;
            }

            list.Add(trimmed);
        }

        folders = list;
        error = null;
        return true;
    }

    /// <summary>Moves a session one place up (-1) or down (+1) within its folder; edges and other folders stay.</summary>
    public static IReadOnlyList<SavedSession> Move(IReadOnlyList<SavedSession> all, string name, int delta)
    {
        ArgumentNullException.ThrowIfNull(all);
        int index = IndexOfName(all, name);
        if (index < 0 || delta == 0)
        {
            return all;
        }

        SavedSession moving = all[index];
        int step = Math.Sign(delta);
        int target = index + step;
        while (target >= 0 && target < all.Count && !SameFolder(all[target], moving))
        {
            target += step;
        }

        if (target < 0 || target >= all.Count)
        {
            return all;
        }

        var list = all.ToList();
        list.RemoveAt(index);
        list.Insert(target, moving);
        return list;
    }

    /// <summary>Places a session in <paramref name="folder"/> before its <paramref name="index"/>-th session.</summary>
    public static IReadOnlyList<SavedSession> MoveTo(IReadOnlyList<SavedSession> all, string name, string folder, int index)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(folder);
        int at = IndexOfName(all, name);
        if (at < 0)
        {
            return all;
        }

        SavedSession moving = all[at] with { Folder = folder };
        var rest = all.Where((_, position) => position != at).ToList();
        List<int> positions = [.. rest.Select((session, position) => (session, position))
            .Where(item => SameFolder(item.session, moving))
            .Select(item => item.position)];
        int insert = index < 0
            ? 0
            : index >= positions.Count
                ? (positions.Count > 0 ? positions[^1] + 1 : rest.Count)
                : positions[index];
        rest.Insert(insert, moving);
        return rest;
    }

    /// <summary>Moves a folder to <paramref name="index"/> in the folder list.</summary>
    public static IReadOnlyList<string> MoveFolder(IReadOnlyList<string> folders, string folder, int index)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var list = folders.ToList();
        int at = list.FindIndex(name => string.Equals(name, folder, StringComparison.OrdinalIgnoreCase));
        if (at < 0)
        {
            return folders;
        }

        string moving = list[at];
        list.RemoveAt(at);
        list.Insert(Math.Clamp(index, 0, list.Count), moving);
        return list;
    }

    /// <summary>Names as people sort them: web-2 before web-10, and Ä beside A.</summary>
    private static readonly StringComparer ByName =
        StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    /// <summary>Sorts one folder's sessions by name, ignoring case; the other rows keep their places.</summary>
    public static IReadOnlyList<SavedSession> SortFolder(IReadOnlyList<SavedSession> all, string folder, bool descending)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(folder);
        var folderRows = all.Select((session, position) => (session, position))
            .Where(item => string.Equals(item.session.Folder, folder, StringComparison.OrdinalIgnoreCase))
            .ToList();
        List<SavedSession> sorted = [.. folderRows.Select(item => item.session).OrderBy(session => session.Name, ByName)];
        if (descending)
        {
            sorted.Reverse();
        }

        var list = all.ToList();
        for (int index = 0; index < folderRows.Count; index++)
        {
            list[folderRows[index].position] = sorted[index];
        }

        return list;
    }

    /// <summary>The folder names sorted A–Z, ignoring case (the on-demand sort).</summary>
    public static IReadOnlyList<string> SortFolders(IReadOnlyList<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        return [.. folders.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(folder => folder, ByName)];
    }

    private static int IndexOfName(IReadOnlyList<SavedSession> all, string name)
    {
        for (int index = 0; index < all.Count; index++)
        {
            if (string.Equals(all[index].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool SameFolder(SavedSession left, SavedSession right) =>
        string.Equals(left.Folder, right.Folder, StringComparison.OrdinalIgnoreCase);

    private static string FolderDisplay(string folder) => folder.Length > 40 ? folder[..40] + "…" : folder;

    /// <summary>A session's place in the file and its name for a load's message: <c>session 3 (web-1): </c>.</summary>
    internal static string SessionPlace(int place, string name)
    {
        string shown = FileWords.Visible(name.Length > 40 ? name[..40] + "…" : name);
        return shown.Length == 0 ? $"session {place}: " : $"session {place} ({shown}): ";
    }

    private string TextOf(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<string> folders,
        Dictionary<string, string> colours) =>
        JsonSerializer.Serialize(
            new SessionFile
            {
                Version = CurrentVersion,
                Folders = [.. folders],
                FolderColours = colours.Count == 0 ? null : new Dictionary<string, string>(colours, StringComparer.OrdinalIgnoreCase),
                Sessions = [.. sessions.Select(session => ToSessionJson(session))],
                Unknown = _unknown,
            },
            JsonOptions);

    private void EnsureUnchanged()
    {
        if (_loaded is { } expected && _file.Stamp() != expected)
        {
            throw new InvalidOperationException(ChangedOutside);
        }
    }

    internal static SavedSession SessionOf(SessionJson json)
    {
        string name = json.Name ?? string.Empty;
        SavedSessionAuth auth = json.Auth ?? SavedSessionAuth.Key;
        string keyPath = json.KeyPath ?? string.Empty;
        string terminal = string.IsNullOrWhiteSpace(json.Terminal) ? TerminalTypes.Default : json.Terminal;
        SessionProtocol protocol = json.Protocol ?? SessionProtocol.Ssh;
        return new SavedSession
        {
            Name = name,
            Folder = json.Folder ?? string.Empty,
            Host = json.Host ?? string.Empty,
            Port = json.Port ?? (protocol == SessionProtocol.Rdp ? SavedSession.DefaultRdpPort : 22),
            User = json.User ?? string.Empty,
            Auth = auth,
            KeyPath = keyPath,
            Terminal = terminal,
            Protocol = protocol,
            Rdp = protocol == SessionProtocol.Rdp ? RdpOf(json.Rdp) : new RdpSettings(),
            Startup = json.Startup ?? false,
            StartupOrder = json.StartupOrder ?? 0,
            StartupActive = json.StartupActive ?? false,
            Favorite = json.Favorite ?? false,
            OwnWindow = json.OwnWindow ?? false,
            AskUser = json.AskUser ?? false,
            Font = json.Font ?? string.Empty,
            FontSize = json.FontSize ?? 0,
            TerminalColours = json.TerminalColours ?? string.Empty,
            KeepAlive = json.KeepAlive,
            Compression = json.Compression,
            OlderAlgorithms = json.OlderAlgorithms ?? false,
            Environment = json.Environment ?? string.Empty,
            LoginCommands = json.LoginCommands ?? string.Empty,
            FilesCommand = json.FilesCommand ?? string.Empty,
            Commands = json.Commands ?? string.Empty,
            Forwards = json.Forwards ?? string.Empty,
            Proxy = json.Proxy ?? string.Empty,
            Jump = json.Jump ?? string.Empty,
            WakeMac = json.WakeMac ?? string.Empty,
            WakeWait = json.WakeWait,
            ForwardAgent = json.ForwardAgent ?? false,
            ForwardAllAgentKeys = json.ForwardAllAgentKeys ?? false,
            X11 = json.X11 ?? string.Empty,
            DelegateKerberos = json.DelegateKerberos ?? false,
            Log = json.Log ?? false,
            Colour = json.Colour ?? string.Empty,
            Unknown = json.Unknown,
        };
    }

    private static bool TryPrepare(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<string>? knownFolders,
        bool strictFolders,
        out IReadOnlyList<SavedSession> prepared,
        out IReadOnlyList<string> folders,
        out string? error) =>
        TryPrepare(sessions, knownFolders, strictFolders, null, out prepared, out folders, out error);

    /// <summary>
    /// The same checks; <paramref name="filePlaces"/> gives each session's place
    /// in the file. A load and a save both name the session that breaks a rule: a
    /// save may do so by a change of another one, its jump host (PLAN.md 3.13, 4.1).
    /// </summary>
    private static bool TryPrepare(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<string>? knownFolders,
        bool strictFolders,
        int[]? filePlaces,
        out IReadOnlyList<SavedSession> prepared,
        out IReadOnlyList<string> folders,
        out string? error)
    {
        var result = new List<SavedSession>(sessions.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folderNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var folderOrder = new List<string>();
        if (knownFolders is not null)
        {
            foreach (string known in knownFolders)
            {
                if (folderNames.TryAdd(known, known))
                {
                    folderOrder.Add(known);
                }
            }
        }

        for (int index = 0; index < sessions.Count; index++)
        {
            SavedSession normalized = sessions[index].Normalized();
            if (!TryValidate(normalized, sessions, out string reason))
            {
                prepared = [];
                folders = [];
                error = (filePlaces is null ? $"{normalized.Name}: " : SessionPlace(filePlaces[index], normalized.Name)) + reason;
                return false;
            }

            if (!names.Add(normalized.Name))
            {
                prepared = [];
                folders = [];
                error = $"duplicate session name '{normalized.Name}'";
                return false;
            }

            if (normalized.Folder.Length > 0)
            {
                if (folderNames.TryGetValue(normalized.Folder, out string? spelling))
                {
                    normalized = normalized with { Folder = spelling };
                }
                else if (strictFolders)
                {
                    prepared = [];
                    folders = [];
                    error = $"session '{normalized.Name}' names folder '{normalized.Folder}', which is not in folders";
                    return false;
                }
                else
                {
                    folderNames.Add(normalized.Folder, normalized.Folder);
                    folderOrder.Add(normalized.Folder);
                }
            }

            result.Add(normalized);
        }

        // One active tab after startup: the first marked session in startup order keeps the mark.
        SavedSession? keep = ActiveStartup(InStartupOrder(result));
        for (int i = 0; i < result.Count; i++)
        {
            if (result[i].StartupActive && !ReferenceEquals(result[i], keep))
            {
                result[i] = result[i] with { StartupActive = false };
            }
        }

        if (result.Count > MaxSessions)
        {
            prepared = [];
            folders = [];
            error = $"more than {MaxSessions.ToString("N0", CultureInfo.InvariantCulture)} sessions";
            return false;
        }

        prepared = result;
        folders = folderOrder;
        error = null;
        return true;
    }

    private static bool TryValidate(SavedSession session, IReadOnlyList<SavedSession> all, out string error) =>
        SavedSession.TryValidate(session, all, out error);

    private static bool TryValidateFolder(string folder, out string error)
    {
        string trimmed = folder.Trim();
        if (trimmed.Length is 0 or > 40 || trimmed.Any(char.IsControl))
        {
            error = "folder must be 1–40 characters and contain no control characters";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal static SessionJson ToSessionJson(SavedSession session) => new()
    {
        Name = session.Name,
        Folder = session.Folder,
        Host = session.Host,
        Port = session.Port,
        User = session.User,
        Auth = session.Auth,
        KeyPath = session.KeyPath,
        Terminal = session.Terminal,
        Protocol = session.Protocol,
        Rdp = session.Protocol == SessionProtocol.Rdp ? RdpJsonOf(session.Rdp) : null,
        Startup = session.Startup,
        StartupOrder = session.Startup && session.StartupOrder > 0 ? session.StartupOrder : null,
        StartupActive = session.StartupActive ? true : null,
        Favorite = session.Favorite ? true : null,
        OwnWindow = session.OwnWindow ? true : null,
        AskUser = session.AskUser,
        Font = session.Font,
        FontSize = session.FontSize,
        TerminalColours = session.TerminalColours.Length > 0 ? session.TerminalColours : null,
        KeepAlive = session.KeepAlive,
        Compression = session.Compression,
        OlderAlgorithms = session.OlderAlgorithms ? true : null,
        Environment = session.Environment,
        LoginCommands = session.LoginCommands,
        FilesCommand = session.FilesCommand.Length > 0 ? session.FilesCommand : null,
        Commands = session.Commands.Length > 0 ? session.Commands : null,
        Forwards = session.Forwards,
        Proxy = session.Proxy,
        Jump = session.Jump,
        WakeMac = session.WakeMac,
        WakeWait = session.WakeWait,
        ForwardAgent = session.ForwardAgent,
        ForwardAllAgentKeys = session.ForwardAllAgentKeys ? true : null,
        X11 = session.X11,
        DelegateKerberos = session.DelegateKerberos,
        Log = session.Log ? true : null,
        Colour = session.Colour.Length > 0 ? session.Colour : null,
        Unknown = AsJson(session.Unknown),
    };

    private static Dictionary<string, JsonElement>? AsJson(IReadOnlyDictionary<string, JsonElement>? unknown) =>
        unknown is null ? null : new Dictionary<string, JsonElement>(unknown);

    private string FileName => Path.GetFileName(FilePath);

    private sealed class VersionOnly
    {
        public int Version { get; init; }
    }

    private sealed class SessionFile
    {
        public int Version { get; init; }

        public List<string>? Folders { get; init; }

        public Dictionary<string, string>? FolderColours { get; init; }

        public List<SessionJson?>? Sessions { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unknown { get; init; }
    }

    internal sealed class SessionJson
    {
        public string? Name { get; init; }

        public string? Folder { get; init; }

        public string? Host { get; init; }

        public int? Port { get; init; }

        public string? User { get; init; }

        public SavedSessionAuth? Auth { get; init; }

        public string? KeyPath { get; init; }

        public string? Terminal { get; init; }

        public SessionProtocol? Protocol { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RdpJson? Rdp { get; init; }

        public bool? AskUser { get; init; }

        public string? Font { get; init; }

        public int? FontSize { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TerminalColours { get; init; }

        public int? KeepAlive { get; init; }

        public bool? Compression { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? OlderAlgorithms { get; init; }

        public string? Environment { get; init; }

        public string? LoginCommands { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FilesCommand { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Commands { get; init; }

        public string? Forwards { get; init; }

        public string? Proxy { get; init; }

        public string? Jump { get; init; }

        public string? WakeMac { get; init; }

        public int? WakeWait { get; init; }

        public bool? ForwardAgent { get; init; }

        public bool? Log { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Colour { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ForwardAllAgentKeys { get; init; }

        public string? X11 { get; init; }

        public bool? DelegateKerberos { get; init; }

        public bool? Startup { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonConverter(typeof(StartupOrderConverter))]
        public int? StartupOrder { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? StartupActive { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Favorite { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? OwnWindow { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unknown { get; init; }
    }

    /// <summary>The settings an <c>rdp</c> object holds (tabs.json and layouts.json write one too).</summary>
    internal static RdpSettings RdpOf(RdpJson? json) => new()
    {
        Clipboard = json?.Clipboard ?? true,
        Drives = json?.Drives ?? false,
        Printers = json?.Printers ?? true,
        SmartCards = json?.SmartCards ?? false,
        Audio = json?.Audio ?? RdpAudio.Here,
        Keys = json?.Keys ?? RdpKeys.Remote,
        LeaveKeys = json?.LeaveKeys ?? false,
        Gateway = json?.Gateway ?? string.Empty,
        GatewayUser = json?.GatewayUser ?? string.Empty,
        Unknown = json?.Unknown,
    };

    internal static RdpJson RdpJsonOf(RdpSettings settings) => new()
    {
        Clipboard = settings.Clipboard,
        Drives = settings.Drives,
        Printers = settings.Printers,
        SmartCards = settings.SmartCards,
        Audio = settings.Audio,
        Keys = settings.Keys,
        LeaveKeys = settings.LeaveKeys ? true : null,
        Gateway = settings.Gateway.Length > 0 ? settings.Gateway : null,
        GatewayUser = settings.GatewayUser.Length > 0 ? settings.GatewayUser : null,
        Unknown = AsJson(settings.Unknown),
    };

    internal sealed class RdpJson
    {
        public bool? Clipboard { get; init; }

        public bool? Drives { get; init; }

        public bool? Printers { get; init; }

        public bool? SmartCards { get; init; }

        public RdpAudio? Audio { get; init; }

        public RdpKeys? Keys { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? LeaveKeys { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Gateway { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? GatewayUser { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unknown { get; init; }
    }
}
