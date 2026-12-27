using System.Globalization;
using System.IO;
using System.Net;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// PuTTY's saved sessions, from <c>HKCU\Software\SimonTatham\PuTTY\Sessions</c>
/// (PLAN.md 4.3). Only read; the one password PuTTY keeps there, a proxy's,
/// is not taken. <see cref="Parse"/> maps one session and is all the logic.
/// </summary>
public static class PuttyImport
{
    public const string SessionsKey = @"Software\SimonTatham\PuTTY\Sessions";

    /// <summary>The key under HKCU to read; <c>SSH_PUTTY_SESSIONS</c> replaces it for tests.</summary>
    public static string ConfiguredKey =>
        System.Environment.GetEnvironmentVariable("SSH_PUTTY_SESSIONS") is { Length: > 0 } key ? key : SessionsKey;

    /// <summary>
    /// The values that hold a password or a key, or text that can have one, here and in the programs that keep their
    /// sessions the same way (KiTTY, WinSCP).
    /// </summary>
    private static readonly HashSet<string> s_secrets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Password", "PasswordPlain", "ProxyPassword", "ProxyPasswordEnc", "TunnelPassword", "TunnelPasswordPlain",
        "TunnelPassphrase", "TunnelPassphrasePlain", "EncryptKey", "EncryptKeyPlain", "ScriptfileContent",
    };

    public static ImportResult Load()
    {
        List<ImportCandidate> candidates = [.. ReadRegistry(ConfiguredKey).Select(stored => stored.ToCandidate(Parse))];
        return new ImportResult(candidates, candidates.Count == 0 ? ["no PuTTY sessions found"] : []);
    }

    /// <summary>A session as its program keeps it. <c>Error</c> is why it could not be read, null when it could.</summary>
    internal sealed record Stored(string Name, IReadOnlyDictionary<string, object?> Values, string? Error = null)
    {
        internal ImportCandidate ToCandidate(Func<string, IReadOnlyDictionary<string, object?>, ImportCandidate> parse) =>
            Error is null ? parse(Name, Values) : new ImportCandidate(new SavedSession { Name = Name }, [], $"could not read: {Error}");
    }

    /// <summary>What is kept of a value: of a password only that there is one.</summary>
    internal static object? Kept(string name, object? value) =>
        !s_secrets.Contains(name) ? value : value is null or "" ? null : "set";

    /// <summary>The sessions under a key of HKCU, by name, without <c>Default Settings</c>. Only read.</summary>
    internal static List<Stored> ReadRegistry(string key)
    {
        var read = new List<Stored>();
        using RegistryKey? sessions = Registry.CurrentUser.OpenSubKey(key, writable: false);
        if (sessions is null)
        {
            return read;
        }

        foreach (string keyName in sessions.GetSubKeyNames().OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            string name = DecodeName(keyName);
            if (name == "Default Settings")
            {
                continue;
            }

            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using RegistryKey? session = sessions.OpenSubKey(keyName, writable: false);
                if (session is null)
                {
                    continue;
                }

                foreach (string value in session.GetValueNames())
                {
                    values[value] = Kept(value, session.GetValue(value));
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
                // One session's: the others still come.
                read.Add(new Stored(name, values, ex.Message));
                continue;
            }

            read.Add(new Stored(name, values));
        }

        return read;
    }

    /// <summary>
    /// PuTTY writes session names with <c>%XX</c> escapes (a space is <c>%20</c>)
    /// of the name's bytes in Windows' ANSI code page: UTF-8 when they are
    /// that, else the code page, never <c>%FC</c> left as text (review F090).
    /// </summary>
    public static string DecodeName(string keyName)
    {
        ArgumentNullException.ThrowIfNull(keyName);
        var bytes = new List<byte>(keyName.Length);
        for (int i = 0; i < keyName.Length; i++)
        {
            if (keyName[i] == '%' && i + 2 < keyName.Length &&
                byte.TryParse(keyName.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte escaped))
            {
                bytes.Add(escaped);
                i += 2;
            }
            else if (keyName[i] < 0x80)
            {
                bytes.Add((byte)keyName[i]);
            }
            else
            {
                return keyName; // not PuTTY's escaped ASCII: as it is
            }
        }

        return Utf8OrAnsi([.. bytes]);
    }

    /// <summary>The text of <paramref name="raw"/>: UTF-8 when it is that, else Windows' ANSI code page.</summary>
    internal static string Utf8OrAnsi(byte[] raw)
    {
        try
        {
            return new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(raw);
        }
        catch (System.Text.DecoderFallbackException)
        {
            System.Text.Encoding ansi = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(
                System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage) ?? System.Text.Encoding.Latin1;
            return ansi.GetString(raw);
        }
    }

    /// <summary>One PuTTY session: its registry values (strings and DWORDs) as a candidate.</summary>
    public static ImportCandidate Parse(string name, IReadOnlyDictionary<string, object?> values) => Parse(name, values, []);

    /// <summary>The same, with the settings of its own that KiTTY has in the note on what is left out.</summary>
    internal static ImportCandidate Parse(string name, IReadOnlyDictionary<string, object?> values, (string Name, bool IsSet)[] own)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(values);
        var notes = new List<string>();
        string protocol = Text(values, "Protocol", "ssh");
        string host = Text(values, "HostName").Trim();
        string user = Text(values, "UserName").Trim();
        int port = Number(values, "PortNumber", 22);
        int at = host.LastIndexOf('@');
        if (at >= 0)
        {
            // As PuTTY's prepare_session: the host box's user goes before the user box.
            user = host[..at].Trim();
            host = host[(at + 1)..];
        }

        host = HostOnly(host, port, notes);
        string keyFile = Text(values, "PublicKeyFile").Trim();
        var session = new SavedSession
        {
            Name = name,
            Host = host,
            Port = port,
            User = user,
            // An empty user: PuTTY asks "login as:", and so does the app, unless it is
            // the Windows user: empty and not asked, since a typed user may have no space.
            AskUser = user.Length == 0 && Number(values, "UserNameFromEnvironment", 0) == 0,
            // No key file: PuTTY users type a password (or use Pageant: switch to agent).
            Auth = keyFile.Length > 0 ? SavedSessionAuth.Key : SavedSessionAuth.Password,
            KeyPath = keyFile,
            Terminal = Terminal(Text(values, "TerminalType", "xterm"), notes),
            // PuTTY keeps whole minutes in PingInterval, the rest in PingIntervalSecs (review F088).
            KeepAlive = (Number(values, "PingInterval", 0) * 60) + Number(values, "PingIntervalSecs", 0) is > 0 and var seconds ? Math.Min(seconds, AppSettings.MaxKeepAlive) : null,
            Compression = Number(values, "Compression", 0) != 0 ? true : null,
            ForwardAgent = Number(values, "AgentFwd", 0) != 0,
            Environment = Environment(Text(values, "Environment"), notes),
            Forwards = Forwards(
                Text(values, "PortForwardings"),
                Number(values, "LocalPortAcceptAll", 0) != 0,
                Number(values, "RemotePortAcceptAll", 0) != 0,
                notes),
            Proxy = Proxy(values, notes),
            X11 = X11(values, notes),
        };

        if (!string.Equals(protocol, "ssh", StringComparison.OrdinalIgnoreCase))
        {
            return new ImportCandidate(session, notes, $"{protocol} session, not ssh");
        }

        if (host.Length == 0)
        {
            return new ImportCandidate(session, notes, "no host name");
        }

        bool Has(string value) => Text(values, value).Trim().Length > 0;
        bool proxied = session.Proxy.Length > 0;
        NoteNotImported(
            notes,
            [
                .. own,
                ("remote command", Has("RemoteCommand")),
                ("command before connecting", Has("PreConnectCommand")),
                ("stored proxy password", proxied && Has("ProxyPassword")),
                ("hosts the proxy is not used for", proxied && Has("ProxyExcludeList")),
                ("login without authentication", Number(values, "SshNoAuth", 0) != 0),
                ("authentication plugin", Has("AuthPlugin")),
                ("certificate file", Has("DetachedCertificate")),
                ("Kerberos delegation", Number(values, "GssapiFwd", 0) != 0),
                // 1 was "SSH-1 preferred"; PuTTY reads it as SSH-1 only today.
                ("SSH-1 only", Number(values, "SshProt", 3) is 0 or 1),
                ("host keys set by hand", Has("SSHManualHostKeys")),
                ("other name for the host key", Has("LogHost")),
            ]);
        return new ImportCandidate(session, notes);
    }

    /// <summary>One note for the settings a session has that change who logs in, where or how, and that the app does not take.</summary>
    internal static void NoteNotImported(List<string> notes, params (string Name, bool IsSet)[] settings)
    {
        string[] left = [.. settings.Where(setting => setting.IsSet).Select(setting => setting.Name)];
        if (left.Length > 0)
        {
            notes.Add($"not imported: {string.Join(", ", left)}");
        }
    }

    /// <summary>
    /// The host as PuTTY's <c>prepare_session</c> leaves it: what follows a
    /// single colon outside brackets is dropped and never a port, more than one
    /// colon is an IPv6 address, and spaces go. The app writes IPv6 without brackets.
    /// </summary>
    private static string HostOnly(string value, int port, List<string> notes)
    {
        string host = value;
        int colon = host.IndexOf(':', host.LastIndexOf(']') + 1);
        if (colon >= 0 && colon == host.LastIndexOf(':'))
        {
            string suffix = host[colon..].TrimEnd();
            if (suffix.Length > 1)
            {
                notes.Add($"'{suffix}' after the host is not used, as in PuTTY: port {port}");
            }

            host = host[..colon];
        }

        host = host.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("\t", string.Empty, StringComparison.Ordinal);
        return host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
    }

    private static string Terminal(string value, List<string> notes)
    {
        if (TerminalTypes.IsValid(value))
        {
            return value;
        }

        notes.Add($"terminal {value} is not offered: {TerminalTypes.Default}");
        return TerminalTypes.Default;
    }

    private static string Environment(string value, List<string> notes)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        string lines = string.Join('\n', SplitList(value)
            .Where(entry => entry.Length > 0)
            .Select(entry => entry.IndexOf('\t', StringComparison.Ordinal) is var tab and >= 0
                ? $"{entry[..tab]}={entry[(tab + 1)..]}"
                : entry));
        if (SavedSession.TryParseEnvironment(lines, out _, out string error))
        {
            return lines;
        }

        notes.Add($"environment not imported ({error})");
        return string.Empty;
    }

    /// <summary>
    /// <c>L8080=localhost:80,R2222=host:22,D1080</c>, each optionally after
    /// <c>4</c> or <c>6</c>, the source optionally <c>bind:port</c>. PuTTY's
    /// "accept connections from other hosts" is for the ones without a bind.
    /// </summary>
    private static string Forwards(string value, bool localAcceptAll, bool remoteAcceptAll, List<string> notes)
    {
        var lines = new List<string>();
        foreach (string raw in SplitList(value))
        {
            string entry = raw.Trim();
            if (entry.Length == 0)
            {
                continue;
            }

            string body = entry[0] is '4' or '6' ? entry[1..] : entry;
            if (body.Length < 2 || body[0] is not ('L' or 'R' or 'D'))
            {
                notes.Add($"forward {entry} not imported");
                continue;
            }

            char kind = body[0];
            int equals = body.IndexOf('=', StringComparison.Ordinal);
            string source = equals >= 0 ? body[1..equals] : body[1..];
            string destination = equals >= 0 ? body[(equals + 1)..] : string.Empty;
            int bind = source.LastIndexOf(':');
            if (bind >= 0 && !IPAddress.TryParse(source[..bind], out _))
            {
                if (kind != 'R')
                {
                    // PuTTY listens here on a numeric address only; any other text is as none.
                    source = source[(bind + 1)..];
                }
                else if (source[..bind].Equals("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    // The server's own; SSH.NET would look the name up on this PC.
                    source = $"127.0.0.1{source[bind..]}";
                }
            }

            if ((kind == 'R' ? remoteAcceptAll : localAcceptAll) && !source.Contains(':', StringComparison.Ordinal))
            {
                // The 6 of a remote forward is PuTTY's own way to the target, not where the server listens.
                source = $"{(entry[0] == '6' && kind != 'R' ? "[::]" : "*")}:{source}";
            }

            string line = kind == 'D' ? $"D {source}" : $"{kind} {source}:{destination}";
            if ((kind == 'D' || destination.Length > 0) && PortForward.TryParse(line, out _))
            {
                lines.Add(line);
            }
            else
            {
                notes.Add($"forward {entry} not imported");
            }
        }

        string forwards = string.Join('\n', lines);
        if (lines.Count > 0 && !PortForward.TryParseAll(forwards, out _, out string error))
        {
            notes.Add($"forwards not imported ({error})");
            return string.Empty;
        }

        return forwards;
    }

    internal static string Proxy(IReadOnlyDictionary<string, object?> values, List<string> notes)
    {
        int method = Number(values, "ProxyMethod", 0);
        string host = Text(values, "ProxyHost").Trim();
        if (method == 0)
        {
            return string.Empty;
        }

        string? scheme = method switch
        {
            1 => "socks4",
            2 => "socks5",
            3 => "http",
            _ => null,
        };
        if (scheme is null)
        {
            notes.Add(method switch
            {
                4 => "telnet proxy not imported",
                5 => "local proxy command not imported",
                6 => "ssh proxy not imported: use a jump host",
                _ => "proxy not imported",
            });
            return string.Empty;
        }

        string user = Text(values, "ProxyUsername").Trim();
        int port = Number(values, "ProxyPort", method == 3 ? 80 : 1080);
        string renderedHost = host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;
        string proxy = user.Length > 0 ? $"{scheme}://{user}@{renderedHost}:{port}" : $"{scheme}://{renderedHost}:{port}";
        if (ProxySetting.TryParse(proxy, out _, out string error))
        {
            return proxy;
        }

        notes.Add($"proxy not imported ({error})");
        return string.Empty;
    }

    private static string X11(IReadOnlyDictionary<string, object?> values, List<string> notes)
    {
        if (Number(values, "X11Forward", 0) == 0)
        {
            return string.Empty;
        }

        string display = Text(values, "X11Display").Trim();
        display = display.Length == 0 ? "localhost:0" : display.StartsWith(':') ? $"localhost{display}" : display;
        if (X11Display.TryParse(display, out _, out _))
        {
            return display;
        }

        notes.Add($"X11 display {display} not imported");
        return string.Empty;
    }

    /// <summary>PuTTY's list values: entries split on <c>,</c>, with <c>\</c> escaping the next character.</summary>
    private static List<string> SplitList(string value)
    {
        var entries = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                current.Append(value[++i]);
            }
            else if (c == ',')
            {
                entries.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        entries.Add(current.ToString());
        return entries;
    }

    internal static string Text(IReadOnlyDictionary<string, object?> values, string name, string fallback = "") =>
        values.TryGetValue(name, out object? value) && value is not null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? fallback
            : fallback;

    internal static int Number(IReadOnlyDictionary<string, object?> values, string name, int fallback) =>
        values.TryGetValue(name, out object? value) ? value switch
        {
            int number => number,
            long number => (int)Math.Clamp(number, int.MinValue, int.MaxValue),
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => fallback,
        } : fallback;
}
