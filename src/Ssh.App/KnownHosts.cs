using System.Diagnostics;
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
/// markers (the latter is ignored: host certificates are not supported).
/// </summary>
public sealed class KnownHosts
{
    private static readonly Dictionary<string, KnownHosts> Shared = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    private Snapshot? _snapshot;

    private readonly record struct Stamp(string File, bool Exists, long Length, DateTime Write);
    private sealed record Snapshot(Stamp Stamp, string[] Lines);

    /// <summary>Test seam: how many times the file has been read and parsed.</summary>
    public int ParseCount { get; private set; }

    public KnownHosts(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Path = path;
    }

    public string Path { get; }

    /// <summary>Drops the shared instance for a path (a test's cleanup; the cache never evicts).</summary>
    internal static void Forget(string path)
    {
        lock (Shared)
        {
            Shared.Remove(System.IO.Path.GetFullPath(path));
        }
    }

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
    /// The window's thread does not <paramref name="wait"/>: not for a file another program has open, nor for a
    /// tab that reads it just now (an <see cref="IOException"/>). An RSA key of fewer than
    /// <paramref name="minRsaBits"/> bits does not count.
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

        string fullPath = FilePath();
        using (SafeFile.Lock(fullPath))
        {
            _ = WhenFree(() => AppendLocked(fullPath, host, port, keyType, keyBlob));
        }

        DropSnapshot();
    }

    /// <summary>
    /// Removes this host's entries of <paramref name="keyType"/> (every type
    /// when it is null) and returns how many lines named it. The same per-file
    /// lock as <see cref="Append"/>, and the file is re-read under it: the
    /// host's own names go (plain or hashed), a line whose pattern names it gets
    /// it excluded (<c>*.lan,!db.lan</c>), a line naming several hosts keeps the
    /// others, and every other line — comments and blank lines included — stays
    /// byte for byte. <c>@revoked</c> and <c>@cert-authority</c> lines are never touched.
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
    /// This host's entry for one key type becomes <paramref name="keyBlob"/>:
    /// the old line goes and the new one comes in one write, so no reader
    /// sees the host without a key (PLAN.md 2.1, 4.2).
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
    /// The file was written: the next look reads it again. A write itself does not take the lock, or a
    /// window that only looks would stand still while another program has the file.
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
    /// A file that Windows PowerShell's <c>&gt;</c> made is UTF-16: a line added to it could not be read back,
    /// and ssh(1) reads none of it.
    /// </summary>
    private static void RefuseUtf16(string fullPath)
    {
        if (IsUtf16(fullPath))
        {
            throw new IOException("it is UTF-16, which ssh cannot read · save it as UTF-8");
        }
    }

    /// <summary>Whether the file is one that is read but not written (UTF-16): a key accepted now cannot be saved.</summary>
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

    /// <summary>The append itself, false for a line that is there; the caller holds the file lock.</summary>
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

    /// <summary>The removal itself, with <paramref name="added"/> at the end when something went; the caller holds the file lock.</summary>
    private static int RemoveLocked(string fullPath, string host, int port, string? keyType, string added = "")
    {
        if (!File.Exists(fullPath))
        {
            return 0;
        }

        RefuseUtf16(fullPath);
        string lookup = LookupName(host, port);
        string? wantedType = keyType is null ? null : NormalizeKeyType(keyType);
        // The file as text with a BOM kept as its character: only the lines this
        // removes change, every other byte goes back as it came (PLAN.md 2.1).
        // Latin-1 maps each byte to one character and back: a line that is not
        // UTF-8 goes back byte for byte too (review F099).
        string text = Encoding.Latin1.GetString(File.ReadAllBytes(fullPath));
        var kept = new StringBuilder();
        int removed = 0;
        for (int start = 0; start < text.Length;)
        {
            // A line ends where the check ends it (File.ReadAllLines): a lone CR does too.
            int newline = text.IndexOfAny(['\n', '\r'], start);
            int end = newline < 0 ? text.Length
                : text[newline] == '\r' && newline + 1 < text.Length && text[newline + 1] == '\n' ? newline + 2 : newline + 1;
            string line = text[start..end];
            string ending = EndingOf(line);
            string content = line[..^ending.Length];
            // The first line's BOM is not part of its host list: take it off to
            // match, and write it back in front of what is kept — in front of
            // the rewritten line, or alone when the line goes whole.
            // Read as Latin-1, a UTF-8 BOM is its three bytes as three characters.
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

    /// <summary>The UTF-8 BOM's bytes, as Latin-1 reads and writes them.</summary>
    private const string Utf8BomAsLatin1 = "\u00EF\u00BB\u00BF";

    /// <summary>The text whose UTF-8 bytes are these Latin-1 characters.</summary>
    private static string FromRaw(string raw) => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(raw));

    private static string ToRaw(string text) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text));

    /// <summary>A line's own ending: <c>\r\n</c>, <c>\n</c>, <c>\r</c>, or nothing for a last line.</summary>
    private static string EndingOf(string line) =>
        line.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n"
        : line.EndsWith('\n') ? "\n"
        : line.EndsWith('\r') ? "\r"
        : string.Empty;

    /// <summary>
    /// One line, its bytes as Latin-1, against the host: its own names are taken
    /// out of the host list, and a line left with no name is dropped
    /// (<paramref name="rewritten"/> null). A pattern that still names the host
    /// stays for the others and gets this one excluded, as ssh(1) reads it.
    /// Comments and <c>@revoked</c>/<c>@cert-authority</c> stay.
    /// </summary>
    private static bool TryRemoveFromLine(string rawLine, string lookup, string? wantedType, out string? rewritten)
    {
        rewritten = null;

        // Matched as UTF-8 text, as the checks read it: a host name that is
        // not ASCII would never match its Latin-1 bytes, and Replace would
        // leave the old key trusted.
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

        // The host list's place in the line's own bytes: only the list is written anew.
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

    /// <summary>A name that is this host: written plainly, or hashed by OpenSSH.</summary>
    private static bool IsEntryOf(string pattern, string lookup) =>
        string.Equals(pattern, lookup, StringComparison.OrdinalIgnoreCase) ||
        (pattern.StartsWith("|1|", StringComparison.Ordinal) && HashedMatches(pattern, lookup));

    private string[] Lines(bool wait = true)
    {
        // The instance is shared between tabs now, so the snapshot is read and
        // replaced under the lock whatever call chain got here (V9). Nobody waits
        // for another program inside it: ten tabs would wait one after another.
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
    /// The file itself: where <see cref="Path"/> leads when it is a link (PLAN.md 2.1).
    /// A link's own length and time never change, and a rewrite would take its place.
    /// </summary>
    private string FilePath()
    {
        const string Long = @"\\?\", Unc = @"\\?\UNC\", Share = @"\\";
        string full = System.IO.Path.GetFullPath(Path);
        if (new FileInfo(full).LinkTarget is null)
        {
            return full;
        }

        // Asked for in the long form: .NET shortens the other one's answer wrongly for a file on a share.
        string link = full.StartsWith(Long, StringComparison.Ordinal) ? full
            : full.StartsWith(Share, StringComparison.Ordinal) ? Unc + full[Share.Length..] : Long + full;
        string file = File.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName ?? full;
        file = file.StartsWith(Unc, StringComparison.OrdinalIgnoreCase) ? Share + file[Unc.Length..]
            : file.StartsWith(Long, StringComparison.Ordinal) ? file[Long.Length..] : file;

        // Nothing would be known, a changed or a revoked key neither: not the same as no file at all.
        return File.Exists(file) ? file : throw new FileNotFoundException($"it is a link to {file}, which is not there");
    }

    /// <summary>
    /// Another program has the file open (ssh.exe adds a line, a sync tool or a backup
    /// reads it): that passes in moments, so it is tried again for up to a second.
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
