using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// PuTTY's saved sessions, from <c>HKCU\Software\SimonTatham\PuTTY\Sessions</c>
/// (PLAN.md 4.3). Only read; PuTTY keeps no passwords there, so none come
/// across. <see cref="Parse"/> maps one session and is all the logic.
/// </summary>
public static class PuttyImport
{
    public const string SessionsKey = @"Software\SimonTatham\PuTTY\Sessions";

    /// <summary>The key under HKCU to read; <c>SSH_PUTTY_SESSIONS</c> replaces it for tests.</summary>
    public static string ConfiguredKey =>
        System.Environment.GetEnvironmentVariable("SSH_PUTTY_SESSIONS") is { Length: > 0 } key ? key : SessionsKey;

    public static ImportResult Load()
    {
        using RegistryKey? sessions = Registry.CurrentUser.OpenSubKey(ConfiguredKey, writable: false);
        if (sessions is null)
        {
            return new ImportResult([], ["no PuTTY sessions found"]);
        }

        var candidates = new List<ImportCandidate>();
        foreach (string keyName in sessions.GetSubKeyNames().OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            string name = DecodeName(keyName);
            if (name == "Default Settings")
            {
                continue;
            }

            using RegistryKey? session = sessions.OpenSubKey(keyName, writable: false);
            if (session is null)
            {
                continue;
            }

            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (string value in session.GetValueNames())
            {
                values[value] = session.GetValue(value);
            }

            candidates.Add(Parse(name, values));
        }

        return new ImportResult(candidates, candidates.Count == 0 ? ["no PuTTY sessions found"] : []);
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

        byte[] raw = [.. bytes];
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
    public static ImportCandidate Parse(string name, IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(values);
        var notes = new List<string>();
        string protocol = Text(values, "Protocol", "ssh");
        string host = Text(values, "HostName").Trim();
        string user = Text(values, "UserName").Trim();
        int at = host.LastIndexOf('@');
        if (at >= 0)
        {
            // PuTTY takes "user@host" in the host box too.
            user = user.Length == 0 ? host[..at] : user;
            host = host[(at + 1)..];
        }

        string keyFile = Text(values, "PublicKeyFile").Trim();
        var session = new SavedSession
        {
            Name = name,
            Host = host,
            Port = Number(values, "PortNumber", 22),
            User = user,
            // An empty user: PuTTY asks "login as:", and so does the app.
            AskUser = user.Length == 0,
            // No key file: PuTTY users type a password (or use Pageant: switch to agent).
            Auth = keyFile.Length > 0 ? SavedSessionAuth.Key : SavedSessionAuth.Password,
            KeyPath = keyFile,
            Terminal = Terminal(Text(values, "TerminalType", "xterm"), notes),
            // PuTTY keeps whole minutes in PingInterval, the rest in PingIntervalSecs (review F088).
            KeepAlive = (Number(values, "PingInterval", 0) * 60) + Number(values, "PingIntervalSecs", 0) is > 0 and var seconds ? Math.Min(seconds, AppSettings.MaxKeepAlive) : null,
            Compression = Number(values, "Compression", 0) != 0 ? true : null,
            ForwardAgent = Number(values, "AgentFwd", 0) != 0,
            Environment = Environment(Text(values, "Environment"), notes),
            Forwards = Forwards(Text(values, "PortForwardings"), notes),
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

        return new ImportCandidate(session, notes);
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
    /// <c>4</c> or <c>6</c>, the source optionally <c>bind:port</c>.
    /// </summary>
    private static string Forwards(string value, List<string> notes)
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

    private static string Proxy(IReadOnlyDictionary<string, object?> values, List<string> notes)
    {
        int method = Number(values, "ProxyMethod", 0);
        string host = Text(values, "ProxyHost").Trim();
        if (method == 0 || host.Length == 0)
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
        display = display.Length == 0 ? "localhost:0" : display;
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

    private static string Text(IReadOnlyDictionary<string, object?> values, string name, string fallback = "") =>
        values.TryGetValue(name, out object? value) && value is not null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? fallback
            : fallback;

    private static int Number(IReadOnlyDictionary<string, object?> values, string name, int fallback) =>
        values.TryGetValue(name, out object? value) ? value switch
        {
            int number => number,
            long number => (int)Math.Clamp(number, int.MinValue, int.MaxValue),
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => fallback,
        } : fallback;
}
