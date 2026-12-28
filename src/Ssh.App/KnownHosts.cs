using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ssh.App;

public enum KnownHostsState
{
    Known,

    /// <summary>There is no entry for this key type.</summary>
    Unknown,

    /// <summary>There is another key of this type.</summary>
    Changed,
    Revoked,
}

public sealed record KnownHostsResult(KnownHostsState State, string KeyType, string Fingerprint);

/// <summary>
/// Reads, matches, appends and removes <c>known_hosts</c> entries: plain and hashed (<c>|1|salt|hash</c>) names, host
/// lists, <c>[host]:port</c> and <c>@revoked</c>. <c>@cert-authority</c> is ignored, as host certificates are not
/// supported.
/// </summary>
public sealed class KnownHosts
{
    private static readonly Dictionary<string, KnownHosts> Shared = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    private Snapshot? _snapshot;

    private readonly record struct Stamp(string File, bool Exists, long Length, DateTime Write);
    private sealed record Snapshot(Stamp Stamp, string[] Lines);

    /// <summary>For tests: how often the file has been read.</summary>
    public int ParseCount { get; private set; }

    public KnownHosts(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Path = path;
    }

    public string Path { get; }

    /// <summary>For tests to clean up, as the cache never evicts.</summary>
    internal static void Forget(string path)
    {
        lock (Shared)
        {
            Shared.Remove(System.IO.Path.GetFullPath(path));
        }
    }

    /// <summary>
    /// The one instance for a file, whatever the path's case or <c>..</c> parts. All tabs share the parsed lines, and
    /// the file is read again only when it changes.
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
    /// The name OpenSSH looks up and writes: <c>[host]:port</c> when the port is not 22. Host names are lowercased, IP
    /// addresses are written the canonical way (<c>FE80:0::1</c> → <c>fe80::1</c>), and an IPv6 <c>%scope</c> is kept
    /// as typed, as interface names are case-sensitive.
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
    /// The key types that non-revoked entries hold for this host (any RSA is <c>ssh-rsa</c>), to prefer them and to
    /// warn about others. RSA keys under <paramref name="minRsaBits"/> bits do not count. The UI thread passes
    /// <paramref name="wait"/> false and gets an <see cref="IOException"/> instead of waiting for another program or
    /// for a tab that reads the file.
    /// </summary>
    public IReadOnlySet<string> KnownTypes(string host, int port, bool wait = true, int minRsaBits = 0)
    {
        string lookup = LookupName(host, port);
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawLine in Lines(wait))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or '@')
            {
                continue;
            }

            string[] fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 3 && HostsFieldMatches(fields[0], lookup))
            {
                string type = NormalizeKeyType(fields[1]);
                if (type != "ssh-rsa" || !IsShorterRsa(fields[2], minRsaBits))
                {
                    _ = types.Add(type);
                }
            }
        }

        return types;
    }

    private static bool IsShorterRsa(string key, int bits)
    {
        try
        {
            return bits > 0 && AgentKeyring.RsaBits(Convert.FromBase64String(key)) < bits;
        }
        catch (Exception ex) when (ex is FormatException or SshConnectException)
        {
            return false; // not to be read: nobody knows its length
        }
    }

    /// <summary>All RSA signature names are one key type in known_hosts.</summary>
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
                // A @revoked entry wins even after a normal one, so never return Known early.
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

    /// <summary>The new entry is not hashed.</summary>
    public void Append(string host, int port, string keyType, byte[] keyBlob)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(keyType);
        ArgumentNullException.ThrowIfNull(keyBlob);

        string fullPath = FilePath();
        using (SafeFile.Lock(fullPath))
        {
            _ = WhenFree(() => AppendLocked(fullPath, host, port, keyType, keyBlob));
        }

        DropSnapshot();
    }

    /// <summary>
    /// Removes this host's entries of <paramref name="keyType"/> (all types when null) and returns how many lines named
    /// it. The file is re-read under the same lock as <see cref="Append"/>. The host's own names go (plain or hashed),
    /// a pattern that names it gets it excluded (<c>*.lan,!db.lan</c>), other hosts on a line stay, and all other lines
    /// stay byte for byte, comments and blank lines too. <c>@revoked</c> and <c>@cert-authority</c> lines are never
    /// touched.
    /// </summary>
    public int Remove(string host, int port, string? keyType = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        if (keyType is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(keyType);
        }

        string fullPath = FilePath();
        int removed;
        using (SafeFile.Lock(fullPath))
        {
            removed = WhenFree(() => RemoveLocked(fullPath, host, port, keyType));
        }

        DropSnapshot();
        return removed;
    }

    /// <summary>
    /// Replaces the host's key of one type in a single write, so no reader ever sees the host without a key (PLAN.md
    /// 2.1, 4.2).
    /// </summary>
    public void Replace(string host, int port, string keyType, byte[] keyBlob)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentException.ThrowIfNullOrEmpty(keyType);
        ArgumentNullException.ThrowIfNull(keyBlob);

        string fullPath = FilePath();
        using (SafeFile.Lock(fullPath))
        {
            if (WhenFree(() => RemoveLocked(fullPath, host, port, keyType, EntryOf(host, port, keyType, keyBlob))) == 0)
            {
                _ = WhenFree(() => AppendLocked(fullPath, host, port, keyType, keyBlob));
            }
        }

        DropSnapshot();
    }

    /// <summary>
    /// Makes the next look read the file again. A write does not take the lock itself, or a window that only looks
    /// would freeze while another program has the file.
    /// </summary>
    private void DropSnapshot()
    {
        lock (_gate)
        {
            _snapshot = null;
        }
    }

    private static string EntryOf(string host, int port, string keyType, byte[] keyBlob) =>
        $"{LookupName(host, port)} {NormalizeKeyType(keyType)} {Convert.ToBase64String(keyBlob)}\n";

    /// <summary>
    /// Windows PowerShell's <c>&gt;</c> writes UTF-16. A line added to such a file could not be read back, and ssh(1)
    /// reads none of it.
    /// </summary>
    private static void RefuseUtf16(string fullPath)
    {
        if (IsUtf16(fullPath))
        {
            throw new IOException("it is UTF-16, which ssh cannot read · save it as UTF-8");
        }
    }

    /// <summary>A UTF-16 file is read but not written, so a key accepted now cannot be saved.</summary>
    public bool CannotBeWritten()
    {
        string fullPath = FilePath();
        return WhenFree(() => IsUtf16(fullPath));
    }

    private static bool IsUtf16(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return false;
        }

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return (stream.ReadByte(), stream.ReadByte()) is (0xFF, 0xFE) or (0xFE, 0xFF);
    }

    /// <summary>False when the line is already there. The caller holds the file lock.</summary>
    private static bool AppendLocked(string fullPath, string host, int port, string keyType, byte[] keyBlob)
    {
        string? directory = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        RefuseUtf16(fullPath);
        string entry = EntryOf(host, port, keyType, keyBlob);
        string line = entry.TrimEnd('\n');

        if (File.Exists(fullPath) &&
            File.ReadLines(fullPath).Any(existing => string.Equals(existing.Trim(), line, StringComparison.Ordinal)))
        {
            return false;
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
        return true;
    }

    /// <summary>Removes the lines, and appends <paramref name="added"/> if any went. The caller holds the file lock.</summary>
    private static int RemoveLocked(string fullPath, string host, int port, string? keyType, string added = "")
    {
        if (!File.Exists(fullPath))
        {
            return 0;
        }

        RefuseUtf16(fullPath);
        string lookup = LookupName(host, port);
        string? wantedType = keyType is null ? null : NormalizeKeyType(keyType);
        // Latin-1 maps every byte to one character and back, a BOM too. So only removed lines change, and all other
        // bytes are kept, also in lines that are not UTF-8 (PLAN.md 2.1).
        string text = Encoding.Latin1.GetString(File.ReadAllBytes(fullPath));
        var kept = new StringBuilder();
        int removed = 0;
        for (int start = 0; start < text.Length;)
        {
            // A lone CR ends a line too, as in File.ReadAllLines.
            int newline = text.IndexOfAny(['\n', '\r'], start);
            int end = newline < 0 ? text.Length
                : text[newline] == '\r' && newline + 1 < text.Length && text[newline + 1] == '\n' ? newline + 2 : newline + 1;
            string line = text[start..end];
            string ending = EndingOf(line);
            string content = line[..^ending.Length];
            // The first line's BOM is not part of its host list. Take it off to match, and write it back before what is
            // kept, also when the line goes. In Latin-1 it is three characters.
            bool bom = start == 0 && content.StartsWith(Utf8BomAsLatin1, StringComparison.Ordinal);
            if (bom)
            {
                content = content[Utf8BomAsLatin1.Length..];
            }

            if (!TryRemoveFromLine(content, lookup, wantedType, out string? rewritten))
            {
                kept.Append(line);
            }
            else
            {
                removed++;
                if (bom)
                {
                    kept.Append(Utf8BomAsLatin1);
                }

                if (rewritten is not null)
                {
                    kept.Append(rewritten).Append(ending);
                }
            }

            start = end;
        }

        if (removed > 0)
        {
            if (added.Length > 0 && kept.Length > 0 && kept[^1] != '\n')
            {
                kept.Append('\n');
            }

            kept.Append(ToRaw(added));
            SafeFile.WriteAllText(fullPath, kept.ToString(), Encoding.Latin1);
        }

        return removed;
    }

    private const string Utf8BomAsLatin1 = "\u00EF\u00BB\u00BF";

    /// <summary>"Raw" text is UTF-8 bytes held as Latin-1 characters.</summary>
    private static string FromRaw(string raw) => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(raw));

    private static string ToRaw(string text) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text));

    private static string EndingOf(string line) =>
        line.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n"
        : line.EndsWith('\n') ? "\n"
        : line.EndsWith('\r') ? "\r"
        : string.Empty;

    /// <summary>
    /// Removes the host from one raw line. A line with no name left is dropped (<paramref name="rewritten"/> is null).
    /// A pattern that still names the host stays for the others and gets this host excluded, as ssh(1) reads it.
    /// Comments and <c>@</c> lines stay.
    /// </summary>
    private static bool TryRemoveFromLine(string rawLine, string lookup, string? wantedType, out string? rewritten)
    {
        rewritten = null;

        // Match as UTF-8, as the checks do. A host name that is not ASCII would never match its Latin-1 bytes, and
        // Replace would leave the old key trusted.
        string text = FromRaw(rawLine);
        string line = text.Trim();
        if (line.Length == 0 || line[0] is '#' or '@')
        {
            return false;
        }

        string[] fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3)
        {
            return false;
        }

        if (wantedType is not null && !string.Equals(NormalizeKeyType(fields[1]), wantedType, StringComparison.Ordinal))
        {
            return false;
        }

        // Only the host list is written anew, at its place in the raw line.
        int start = ToRaw(text[..text.IndexOf(fields[0], StringComparison.Ordinal)]).Length;
        int end = rawLine.IndexOfAny([' ', '\t'], start);
        string names = rawLine[start..end];
        var remaining = new List<string>();
        bool matched = false;
        foreach (string name in names.Split(','))
        {
            string trimmed = FromRaw(name).Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (IsEntryOf(trimmed, lookup))
            {
                matched = true;
                continue;
            }

            remaining.Add(name);
        }

        if (matched)
        {
            names = string.Join(',', remaining);
        }

        if (HostsFieldMatches(FromRaw(names), lookup))
        {
            names += ",!" + ToRaw(lookup);
        }
        else if (!matched)
        {
            return false;
        }

        if (names.Length > 0)
        {
            rewritten = rawLine[..start] + names + rawLine[end..];
        }

        return true;
    }

    /// <summary>Whether the name is this host, written plainly or hashed by OpenSSH.</summary>
    private static bool IsEntryOf(string pattern, string lookup) =>
        string.Equals(pattern, lookup, StringComparison.OrdinalIgnoreCase) ||
        (pattern.StartsWith("|1|", StringComparison.Ordinal) && HashedMatches(pattern, lookup));

    private string[] Lines(bool wait = true)
    {
        // Tabs share this instance, so the snapshot is read and replaced under the lock. Nobody waits for another
        // program while holding it, or ten tabs would wait one after another.
        return WhenFree(
            () =>
            {
                if (wait)
                {
                    _gate.Enter();
                }
                else if (!_gate.TryEnter())
                {
                    throw new IOException("known_hosts is being read");
                }

                try
                {
                    Stamp stamp = StampOf(FilePath());
                    if (_snapshot is { } cached && cached.Stamp == stamp)
                    {
                        return cached.Lines;
                    }

                    string[] lines = stamp.Exists ? File.ReadAllLines(stamp.File) : [];
                    _snapshot = new Snapshot(stamp, lines);
                    ParseCount++;
                    return lines;
                }
                finally
                {
                    _gate.Exit();
                }
            },
            wait);
    }

    private static Stamp StampOf(string file) => File.Exists(file)
        ? new Stamp(file, true, new FileInfo(file).Length, File.GetLastWriteTimeUtc(file))
        : new Stamp(file, false, 0, default);

    /// <summary>
    /// The file that <see cref="Path"/> leads to when it is a link (PLAN.md 2.1). A link's own length and time never
    /// change, and a rewrite would replace the link.
    /// </summary>
    private string FilePath()
    {
        const string Long = @"\\?\", Unc = @"\\?\UNC\", Share = @"\\";
        string full = System.IO.Path.GetFullPath(Path);
        if (new FileInfo(full).LinkTarget is null)
        {
            return full;
        }

        // Resolve the long form of the path, or .NET shortens the answer wrongly for a file on a share.
        string link = full.StartsWith(Long, StringComparison.Ordinal) ? full
            : full.StartsWith(Share, StringComparison.Ordinal) ? Unc + full[Share.Length..] : Long + full;
        string file = File.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName ?? full;
        file = file.StartsWith(Unc, StringComparison.OrdinalIgnoreCase) ? Share + file[Unc.Length..]
            : file.StartsWith(Long, StringComparison.Ordinal) ? file[Long.Length..] : file;

        // A broken link must fail. If it counted as a missing file, even a changed or revoked key would go unnoticed.
        return File.Exists(file) ? file : throw new FileNotFoundException($"it is a link to {file}, which is not there");
    }

    /// <summary>
    /// Another program (ssh.exe, a sync or backup tool) may have the file open for a moment, so try again for up to a
    /// second.
    /// </summary>
    private static T WhenFree<T>(Func<T> open, bool wait = true)
    {
        const int SharingViolation = 32, LockViolation = 33;
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return open();
            }
            catch (IOException ex) when (wait && (ex.HResult & 0xFFFF) is SharingViolation or LockViolation &&
                Stopwatch.GetElapsedTime(started) < SafeFile.HeldFileWait)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// Matches an OpenSSH host list: comma-separated, with <c>*</c> and <c>?</c> wildcards. A matching <c>!pattern</c>
    /// vetoes the whole line.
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
