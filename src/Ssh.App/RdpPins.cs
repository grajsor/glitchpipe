using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Ssh.App;

/// <summary>
/// An RDP server's certificate as the pin file keeps it: the certificate's own
/// SHA-256 and the SHA-256 of its public key, both with their prefixes.
/// </summary>
public sealed record RdpServerCertificate(string Fingerprint, string KeyFingerprint);

/// <summary>
/// The RDP certificates the app trusts, one line per target and jump host in
/// <c>rdp_known_hosts</c> (PLAN.md 3.13). A line that does not parse is kept and
/// never matches. Writes hold the same per-file lock as <see cref="KnownHosts"/>
/// and re-read the file under it, so two windows cannot lose each other's pins.
/// </summary>
public sealed class RdpPins(string path)
{
    private static readonly Regex Entry = new(
        @"^\[(?<host>[^\]]+)\]:(?<port>\d+) via \[(?<jump>[^\]]+)\]:(?<jumpPort>\d+) (?<fingerprint>SHA256:\S+) (?<key>key-SHA256:\S+)\s*$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The file beside <c>sessions.json</c>; <c>SSH_RDP_KNOWN_HOSTS</c> replaces
    /// it, as <c>SSH_KNOWN_HOSTS</c> does for the SSH file.
    /// </summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("SSH_RDP_KNOWN_HOSTS") is { Length: > 0 } overridePath
            ? overridePath
            : System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ssh",
                "rdp_known_hosts");

    /// <summary>The pin for this target seen through this jump host, or null.</summary>
    public RdpServerCertificate? Find(string host, int port, string jumpHost, int jumpPort)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(jumpHost);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            foreach (string line in File.ReadLines(path))
            {
                if (TryParse(line, out Line entry) && entry.Is(host, port, jumpHost, jumpPort))
                {
                    return new RdpServerCertificate(entry.Fingerprint, entry.KeyFingerprint);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another window replacing the file, a scanner's lock, an ACL: no
            // pin is a first connection, never an exception out of a connect
            // (vetting A-8).
            return null;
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

        string line = $"[{host}]:{port} via [{jumpHost}]:{jumpPort} {certificate.Fingerprint} {certificate.KeyFingerprint}";
        string fullPath = System.IO.Path.GetFullPath(path);
        string? directory = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using (SafeFile.Lock(fullPath))
        {
            string text = File.Exists(fullPath) ? File.ReadAllText(fullPath) : string.Empty;
            string[] lines = text.Length == 0 ? [] : text.Split('\n');
            bool replaced = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string candidate = lines[i].TrimEnd('\r');
                if (TryParse(candidate, out Line entry) && entry.Is(host, port, jumpHost, jumpPort))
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

            // The caller holds the per-file lock; SafeFile writes a temp file and
            // replaces this one, so a crash mid-write cannot leave it short.
            SafeFile.WriteAllText(fullPath, result);
        }
    }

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
            match.Groups["key"].Value);
        return true;
    }

    private readonly record struct Line(
        string Host,
        int Port,
        string JumpHost,
        int JumpPort,
        string Fingerprint,
        string KeyFingerprint)
    {
        public bool Is(string host, int port, string jumpHost, int jumpPort) =>
            Port == port &&
            JumpPort == jumpPort &&
            string.Equals(Host, host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(JumpHost, jumpHost, StringComparison.OrdinalIgnoreCase);
    }
}
