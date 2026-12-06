using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ssh.App;

public enum KnownHostsState
{
    /// <summary>The host and key are present and match.</summary>
    Known,

    /// <summary>No entry for this host key type.</summary>
    Unknown,

    /// <summary>An entry for this key type exists with a different key.</summary>
    Changed,

    /// <summary>The matching key is marked <c>@revoked</c>.</summary>
    Revoked,
}

public sealed record KnownHostsResult(KnownHostsState State, string KeyType, string Fingerprint);

/// <summary>
/// Reads, matches and appends OpenSSH <c>known_hosts</c> entries: plain and
/// hashed (<c>|1|salt|hash</c>) host names, comma-separated host lists,
/// <c>[host]:port</c> forms, and the <c>@revoked</c> / <c>@cert-authority</c>
/// markers (the latter is ignored: certificates are not supported).
/// </summary>
public sealed class KnownHosts
{
    private static readonly Dictionary<string, KnownHosts> Shared = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    private Snapshot? _snapshot;

    private readonly record struct Stamp(bool Exists, long Length, DateTime Write);
    private sealed record Snapshot(Stamp Stamp, string[] Lines);

    /// <summary>Test seam: how many times the file has been read and parsed.</summary>
    public int ParseCount { get; private set; }

    public KnownHosts(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Path = path;
    }

    public string Path { get; }

    /// <summary>
    /// The process's one instance for a known_hosts file (V9): every tab and every
    /// connect shares the parsed snapshot, and the file is read once until it
    /// changes. One path, whatever its case or its <c>..</c> segments.
    /// </summary>
    public static KnownHosts For(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string full = System.IO.Path.GetFullPath(path);
        lock (Shared)
        {
            if (!Shared.TryGetValue(full, out KnownHosts? hosts))
            {
                hosts = new KnownHosts(full);
                Shared[full] = hosts;
            }

            return hosts;
        }
    }

    /// <summary>
    /// The name OpenSSH looks up and writes, bracketed with the port when it is
    /// not 22. Like ssh(1): host names are lowercased; IP literals are not
    /// lowercased but canonicalised (<c>FE80:0::1</c> → <c>fe80::1</c>), and an
    /// IPv6 <c>%scope</c> is kept as typed, since interface names are
    /// case-sensitive.
    /// </summary>
    public static string LookupName(string host, int port)
    {
        string name = CanonicalHost(host);
        return port == 22 ? name : $"[{name}]:{port}";
    }

    private static string CanonicalHost(string host)
    {
        int percent = host.IndexOf('%', StringComparison.Ordinal);
        string address = percent < 0 ? host : host[..percent];
        return System.Net.IPAddress.TryParse(address, out System.Net.IPAddress? ip)
            ? ip.ToString() + (percent < 0 ? string.Empty : host[percent..])
            : host.ToLowerInvariant();
    }

    /// <summary>
    /// Key types (normalized, e.g. <c>ssh-rsa</c> for any RSA signature) that
    /// non-revoked entries already hold for this host. Used to prefer those
    /// types in negotiation, and to warn when a server presents another one.
    /// </summary>
    public IReadOnlySet<string> KnownTypes(string host, int port)
    {
        string lookup = LookupName(host, port);
        var types = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (string rawLine in Lines())
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] is '#' or '@')
                {
                    continue;
                }

                string[] fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length >= 3 && HostsFieldMatches(fields[0], lookup))
                {
                    _ = types.Add(NormalizeKeyType(fields[1]));
                }
            }
        }

        return types;
    }

    /// <summary>RSA signature names share one known_hosts key type.</summary>
    public static string NormalizeKeyType(string keyType)
        => keyType is "rsa-sha2-256" or "rsa-sha2-512" ? "ssh-rsa" : keyType;

    public static string Fingerprint(byte[] keyBlob)
        => "SHA256:" + Convert.ToBase64String(SHA256.HashData(keyBlob)).TrimEnd('=');

    public KnownHostsResult Check(string host, int port, string keyType, byte[] keyBlob)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(keyType);
        ArgumentNullException.ThrowIfNull(keyBlob);

        string lookup = LookupName(host, port);
        string wantedType = NormalizeKeyType(keyType);
        string? storedType = null;
        string? storedFingerprint = null;
        string? matchedType = null;
        string? matchedFingerprint = null;

        lock (_gate)
        {
            foreach (string rawLine in Lines())
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                bool revoked = false;
                if (line[0] == '@')
                {
                    int space = line.IndexOfAny([' ', '\t']);
                    if (space < 0)
                    {
                        continue;
                    }

                    string marker = line[..space];
                    if (marker == "@cert-authority")
                    {
                        // Not used: certificate keys are not offered.
                        continue;
                    }

                    if (marker != "@revoked")
                    {
                        continue;
                    }

                    revoked = true;
                    line = line[(space + 1)..].TrimStart();
                }

                string[] fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 3 || !HostsFieldMatches(fields[0], lookup))
                {
                    continue;
                }

                string entryType = NormalizeKeyType(fields[1]);
                if (!string.Equals(entryType, wantedType, StringComparison.Ordinal))
                {
                    continue;
                }

                byte[] entryBlob;
                try
                {
                    entryBlob = Convert.FromBase64String(fields[2]);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (CryptographicOperations.FixedTimeEquals(entryBlob, keyBlob))
                {
                    // A @revoked entry wins even if a normal entry comes first:
                    // keep scanning, never return Known early.
                    if (revoked)
                    {
                        return new KnownHostsResult(
                            KnownHostsState.Revoked,
                            fields[1],
                            Fingerprint(entryBlob));
                    }

                    matchedType ??= fields[1];
                    matchedFingerprint ??= Fingerprint(entryBlob);
                    continue;
                }

                if (!revoked)
                {
                    storedType ??= fields[1];
                    storedFingerprint ??= Fingerprint(entryBlob);
                }
            }
        }

        if (matchedType is not null)
        {
            return new KnownHostsResult(KnownHostsState.Known, matchedType, matchedFingerprint!);
        }

        if (storedType is not null)
        {
            return new KnownHostsResult(KnownHostsState.Changed, storedType, storedFingerprint!);
        }

        return new KnownHostsResult(KnownHostsState.Unknown, keyType, Fingerprint(keyBlob));
    }

    /// <summary>
    /// Appends a new plain entry. Port 22 is written as <c>host</c>, every other
    /// port as <c>[host]:port</c>.
    /// </summary>
    public void Append(string host, int port, string keyType, byte[] keyBlob)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(keyType);
        ArgumentNullException.ThrowIfNull(keyBlob);

        string fullPath = System.IO.Path.GetFullPath(Path);
        string? directory = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string entry = $"{LookupName(host, port)} {NormalizeKeyType(keyType)} {Convert.ToBase64String(keyBlob)}\n";
        string line = entry.TrimEnd('\n');

        lock (_gate)
        {
            using (SafeFile.Lock(fullPath))
            {
                if (File.Exists(fullPath) &&
                    File.ReadLines(fullPath).Any(existing => string.Equals(existing.Trim(), line, StringComparison.Ordinal)))
                {
                    return;
                }

                bool needsNewline = false;
                if (File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
                {
                    using var reader = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    reader.Seek(-1, SeekOrigin.End);
                    needsNewline = reader.ReadByte() != '\n';
                }

                using var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
                using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (needsNewline)
                {
                    writer.Write('\n');
                }

                writer.Write(entry);
                writer.Flush();
                stream.Flush(flushToDisk: true);
                _snapshot = null;
            }
        }
    }

    private string[] Lines()
    {
        // The instance is shared between tabs now, so the snapshot is read and
        // replaced under the lock whatever call chain got here (V9).
        lock (_gate)
        {
            Stamp stamp = CurrentStamp();
            if (_snapshot is { } cached && cached.Stamp == stamp)
            {
                return cached.Lines;
            }

            string[] lines = stamp.Exists ? File.ReadAllLines(Path) : [];
            _snapshot = new Snapshot(stamp, lines);
            ParseCount++;
            return lines;
        }
    }

    private Stamp CurrentStamp() => File.Exists(Path)
        ? new Stamp(true, new FileInfo(Path).Length, File.GetLastWriteTimeUtc(Path))
        : new Stamp(false, 0, default);

    /// <summary>
    /// OpenSSH host-list semantics: comma-separated patterns with <c>*</c> and
    /// <c>?</c> wildcards; a matching <c>!pattern</c> vetoes the whole line.
    /// </summary>
    private static bool HostsFieldMatches(string field, string lookup)
    {
        bool matched = false;
        foreach (string raw in field.Split(','))
        {
            string pattern = raw.Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            if (pattern.StartsWith("|1|", StringComparison.Ordinal))
            {
                matched |= HashedMatches(pattern, lookup);
                continue;
            }

            bool negated = pattern[0] == '!';
            if (negated)
            {
                pattern = pattern[1..];
            }

            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, lookup, ignoreCase: true))
            {
                if (negated)
                {
                    return false;
                }

                matched = true;
            }
        }

        return matched;
    }

    private static bool HashedMatches(string pattern, string lookup)
    {
        string[] parts = pattern.Split('|');
        if (parts.Length != 4 || parts[1] != "1")
        {
            return false;
        }

        try
        {
            byte[] salt = Convert.FromBase64String(parts[2]);
            byte[] expected = Convert.FromBase64String(parts[3]);
            // The OpenSSH hashed known_hosts format (|1|salt|hash) is HMAC-SHA1
            // by definition; this is not a security choice of ours.
#pragma warning disable CA5350 // Do Not Use Weak Cryptographic Algorithms
            byte[] actual = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(lookup));
#pragma warning restore CA5350 // Do Not Use Weak Cryptographic Algorithms
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
