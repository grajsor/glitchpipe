using System.Globalization;
using System.IO;
using System.Text;

namespace Ssh.App;

/// <summary>
/// Imports Remote Desktop's <c>.rdp</c> files (PLAN.md 4.3): each file becomes one session with the file's name. The
/// files are only read: nothing in them is opened or started, no password is taken and no signature is checked.
/// </summary>
public static class RdpFileImport
{
    public static ImportResult Load(IReadOnlyList<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        // The dialog gives them in an order of its own.
        return new ImportResult([.. files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Select(Read)], []);
    }

    private static ImportCandidate Read(string file)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        try
        {
            return new FileInfo(file).Length > 1024 * 1024
                ? new ImportCandidate(new SavedSession { Name = name }, [], "could not read: over 1 MiB")
                : Parse(name, TextOf(File.ReadAllBytes(file)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ImportCandidate(new SavedSession { Name = name }, [], $"could not read: {ex.Message}");
        }
    }

    /// <summary>
    /// Remote Desktop writes UTF-16 with a byte-order mark; other programs write what they like. Without a mark, a zero
    /// byte means UTF-16: the setting names are ASCII, so its position gives the byte order.
    /// </summary>
    internal static string TextOf(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        int zero = Array.IndexOf(bytes, (byte)0);
        Encoding? wide = bytes is [0xFF, 0xFE, ..] ? Encoding.Unicode
            : bytes is [0xFE, 0xFF, ..] ? Encoding.BigEndianUnicode
            : zero < 0 ? null
            : zero % 2 == 1 ? Encoding.Unicode : Encoding.BigEndianUnicode;
        return (wide?.GetString(bytes) ?? PuttyImport.Utf8OrAnsi(bytes)).TrimStart('\uFEFF');
    }

    /// <summary>Settings the file does not have get the app's default.</summary>
    public static ImportCandidate Parse(string name, string text)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(text);
        Dictionary<string, string> values = ReadValues(text, out bool password);
        string Value(string key) => values.GetValueOrDefault(key, string.Empty);
        bool IsOn(string key, bool fallback = false) => Number(values, key) is { } number ? number == 1 : fallback;

        string alternate = Value("alternate full address");
        string address = Value("full address") is { Length: > 0 } full ? full : alternate;
        (string host, int port) = Split(address, Number(values, "server port") ?? SavedSession.DefaultRdpPort);

        // 1 means always use the gateway, 2 means only when the computer is not reached without it; with 0, 3 and 4 the
        // file's gateway is not used.
        int? usage = Number(values, "gatewayusagemethod");
        string gateway = usage is 1 or 2 ? Value("gatewayhostname") : string.Empty;
        bool through = RdpSettings.TryParseGateway(gateway, out _, out _);
        int? login = through ? Number(values, "gatewaycredentialssource") : null;
        string user = Value("username");
        string domain = Value("domain");
        if (user.Length > 0 && domain.Length > 0 && user.IndexOfAny(['\\', '@']) < 0)
        {
            user = $"{domain}\\{user}";
        }

        // "*" means every drive, like the app's switch. A list that names only some drives must not turn into all of
        // them.
        string[] drives = Value("drivestoredirect").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool allDrives = values.ContainsKey("drivestoredirect") ? drives.Contains("*") : IsOn("redirectdrives");
        var settings = new RdpSettings();
        var session = new SavedSession
        {
            Name = name,
            Host = host,
            Port = port,
            User = user,
            AskUser = user.Length == 0,
            Auth = SavedSessionAuth.Password,
            Protocol = SessionProtocol.Rdp,
            Rdp = settings with
            {
                Clipboard = IsOn("redirectclipboard", settings.Clipboard),
                Drives = allDrives,
                Printers = IsOn("redirectprinters", settings.Printers),
                SmartCards = IsOn("redirectsmartcards", settings.SmartCards),
                Audio = Number(values, "audiomode") switch
                {
                    0 => RdpAudio.Here,
                    1 => RdpAudio.Remote,
                    2 => RdpAudio.Off,
                    _ => settings.Audio,
                },
                Keys = Number(values, "keyboardhook") switch
                {
                    0 => RdpKeys.Here,
                    1 => RdpKeys.Remote,
                    2 => RdpKeys.FullScreen,
                    _ => settings.Keys,
                },
                Gateway = through ? gateway : string.Empty,
            },
        };

        if (host.Length == 0)
        {
            return new ImportCandidate(session, [], "no host name");
        }

        // A tsv:// value is the address of a collection: the computer in the file is the broker, not one to work on.
        string balance = Value("loadbalanceinfo");
        if (balance.Contains("://", StringComparison.Ordinal))
        {
            return new ImportCandidate(session, [], "needs a connection broker · not supported");
        }

        bool app = IsOn("remoteapplicationmode");
        var notes = new List<string>();
        PuttyImport.NoteNotImported(
            notes,
            ("stored password", password),
            ("domain", user.Length == 0 && domain.Length > 0),
            ("alternate address", alternate.Length > 0 && !alternate.Equals(address, StringComparison.OrdinalIgnoreCase)),
            ("gateway", gateway.Length > 0 && !through),
            ("smart card login at the gateway", login == 1),
            ("web login at the gateway", login == 5),
            ("load balance info", balance.Length > 0),
            ("administrative console", IsOn("administrative session") || IsOn("connect to console")),
            ("RemoteApp", app),
            ("program to start", !app && Value("alternate shell").Length > 0),
            ("several monitors", IsOn("use multimon") || IsOn("span monitors")),
            ("sharing of single drives", drives.Length > 0 && !allDrives));
        if (through && usage == 2)
        {
            notes.Add("the file uses the gateway only when it is needed · here it is always used");
        }

        return new ImportCandidate(session, notes);
    }

    /// <summary><c>host</c>, <c>host:port</c>, <c>[v6]:port</c> or a bare IPv6 address; a port of its own goes before <paramref name="port"/>.</summary>
    private static (string Host, int Port) Split(string address, int port)
    {
        string host = address;
        int colon = host.IndexOf(':', host.LastIndexOf(']') + 1);
        if (colon > 0 && colon == host.LastIndexOf(':') &&
            int.TryParse(host.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int own))
        {
            (host, port) = (host[..colon], own);
        }

        return (host is ['[', .., ']'] ? host[1..^1] : host, port);
    }

    /// <summary>
    /// Reads <c>name:type:value</c> lines and skips any other. Binary values are not kept: for the password,
    /// <paramref name="password"/> only says that there is one.
    /// </summary>
    private static Dictionary<string, string> ReadValues(string text, out bool password)
    {
        password = false;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split(':', 3, StringSplitOptions.TrimEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            if (parts[0].StartsWith("password", StringComparison.OrdinalIgnoreCase))
            {
                password |= parts[2].Length > 0;
            }
            else if (!parts[1].Equals("b", StringComparison.OrdinalIgnoreCase))
            {
                values.TryAdd(parts[0], parts[2]);
            }
        }

        return values;
    }

    private static int? Number(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)
            ? number
            : null;
}
