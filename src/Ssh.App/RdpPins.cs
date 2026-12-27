using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Ssh.App;

/// <summary>
/// An RDP server's certificate as the pin file keeps it: the certificate's own
/// SHA-256 and the SHA-256 of its public key, both with their prefixes, and
/// whether the server that presented it chose CredSSP.
/// </summary>
public sealed record RdpServerCertificate(string Fingerprint, string KeyFingerprint, bool CredSsp = false);

/// <summary>
/// The RDP certificates the app trusts, one line per target and jump host in
/// <c>rdp_known_hosts</c> (PLAN.md 3.13). A line that does not parse is kept and
/// never matches. Writes hold the same per-file lock as <see cref="KnownHosts"/>
/// and re-read the file under it, so two windows cannot lose each other's pins.
/// </summary>
public sealed class RdpPins(string path)
{
    /// <summary>The app's own one follows the settings when they move: a question about a certificate may be open then.</summary>
    private readonly AppFile _file = path == DefaultPath ? AppFile.RdpPins : AppFile.RdpPins.At(path);

    /// <summary>Ends the key of a server that chose CredSSP: a version that does not know it takes it for a part of the key.</summary>
    private const string CredSspMark = ",CredSSP";

    private static readonly Regex Entry = new(
        @"^\[(?<host>[^\]]+)\]:(?<port>\d+) via \[(?<jump>[^\]]+)\]:(?<jumpPort>\d+) (?<fingerprint>SHA256:\S+) (?<key>key-SHA256:\S+?)(?<credSsp>" + CredSspMark + @")?\s*$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The file beside <c>sessions.json</c>; <c>SSH_RDP_KNOWN_HOSTS</c> replaces
    /// it, as <c>SSH_KNOWN_HOSTS</c> does for the SSH file.
    /// </summary>
    public static string DefaultPath => AppFile.RdpPins.FilePath;

    /// <summary>
    /// The pin for this target seen through this jump host, or null; throws when
    /// the file exists but cannot be read (D4: an unreadable file is never a first connection).
    /// </summary>
    /// <param name="wait">How long one that another program has open is waited for; null is a second.</param>
    public RdpServerCertificate? Find(string host, int port, string jumpHost, int jumpPort, TimeSpan? wait = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(jumpHost);
        using var lines = new StringReader(Text(wait) ?? string.Empty);
        while (lines.ReadLine() is { } line)
        {
            if (TryParse(line, out Line entry) && entry.Is(host, port, jumpHost, jumpPort))
            {
                return new RdpServerCertificate(entry.Fingerprint, entry.KeyFingerprint, entry.CredSsp);
            }
        }

        return null;
    }

    /// <summary>
    /// This target's pin through this jump host becomes <paramref name="certificate"/>:
    /// its line is replaced in place, a new one is appended, and every other
    /// line stays byte for byte.
    /// </summary>
    public void Save(string host, int port, string jumpHost, int jumpPort, RdpServerCertificate certificate)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(jumpHost);
        ArgumentNullException.ThrowIfNull(certificate);

        string line = $"[{host}]:{port} via [{jumpHost}]:{jumpPort} {certificate.Fingerprint} {certificate.KeyFingerprint}{(certificate.CredSsp ? CredSspMark : string.Empty)}";
        line = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(line)); // as the file's other lines are read below
        using (_file.Lock())
        {
            string text = Text(exact: Encoding.Latin1) ?? string.Empty;
            string[] lines = text.Length == 0 ? [] : text.Split('\n');
            bool replaced = false;
            for (int i = 0; i < lines.Length; i++)
            {
                if (TryParse(Decoded(lines[i]), out Line entry) && entry.Is(host, port, jumpHost, jumpPort))
                {
                    lines[i] = lines[i].EndsWith('\r') ? line + "\r" : line;
                    replaced = true;
                    break;
                }
            }

            string result;
            if (replaced)
            {
                result = string.Join('\n', lines);
            }
            else
            {
                result = text.Length == 0
                    ? line + "\n"
                    : text + (text.EndsWith('\n') ? string.Empty : "\n") + line + "\n";
            }

            _file.Write(result, Encoding.Latin1);
        }
    }

    /// <summary>This target's pin through this jump host goes, every line of it; all others stay byte for byte.</summary>
    public void Remove(string host, int port, string jumpHost, int jumpPort)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(jumpHost);

        using (_file.Lock())
        {
            if (Text(exact: Encoding.Latin1) is { } text)
            {
                _file.Write(string.Join('\n', text.Split('\n')
                    .Where(line => !(TryParse(Decoded(line), out Line entry) && entry.Is(host, port, jumpHost, jumpPort)))), Encoding.Latin1);
            }
        }
    }

    /// <summary>The file's text, null when there is none; one that is there but cannot be read throws.</summary>
    private string? Text(TimeSpan? wait = null, Encoding? exact = null)
    {
        if (_file.Read(wait, exact).Text is { } text)
        {
            return text;
        }

        try
        {
            // Before it counts as a first connection: AppFile takes a folder in the file's place for no file, opening it tells.
            File.OpenRead(_file.FilePath).Dispose();
            return _file.Read(wait, exact).Text;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// A line of the file read as Latin-1, which keeps every byte, as the
    /// UTF-8 it is, without its line end and the mark a file may start with.
    /// </summary>
    private static string Decoded(string raw) =>
        Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(raw)).TrimStart('\uFEFF').TrimEnd('\r');

    private static bool TryParse(string line, out Line entry)
    {
        Match match = Entry.Match(line);
        if (!match.Success ||
            !int.TryParse(match.Groups["port"].Value, CultureInfo.InvariantCulture, out int port) ||
            !int.TryParse(match.Groups["jumpPort"].Value, CultureInfo.InvariantCulture, out int jumpPort))
        {
            entry = default;
            return false;
        }

        entry = new Line(
            match.Groups["host"].Value,
            port,
            match.Groups["jump"].Value,
            jumpPort,
            match.Groups["fingerprint"].Value,
            match.Groups["key"].Value,
            match.Groups["credSsp"].Success);
        return true;
    }

    private readonly record struct Line(
        string Host,
        int Port,
        string JumpHost,
        int JumpPort,
        string Fingerprint,
        string KeyFingerprint,
        bool CredSsp)
    {
        public bool Is(string host, int port, string jumpHost, int jumpPort) =>
            Port == port &&
            JumpPort == jumpPort &&
            string.Equals(Host, host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(JumpHost, jumpHost, StringComparison.OrdinalIgnoreCase);
    }
}
