using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>
/// The passwords of an export file, still encrypted: AES-256-GCM under a key
/// derived from the export passphrase (PBKDF2-SHA256). <see cref="Decrypt"/>
/// throws <see cref="CryptographicException"/> for a wrong passphrase or a
/// damaged file; the two cannot be told apart, by design of GCM.
/// </summary>
public sealed class SessionSecrets
{
    internal SessionSecrets(int version, int iterations, byte[] salt, byte[] nonce, byte[] tag, byte[] data)
    {
        Version = version;
        Iterations = iterations;
        Salt = salt;
        Nonce = nonce;
        Tag = tag;
        Data = data;
    }

    internal int Version { get; }

    internal int Iterations { get; }

    internal byte[] Salt { get; }

    internal byte[] Nonce { get; }

    internal byte[] Tag { get; }

    internal byte[] Data { get; }

    /// <summary>Credential targets (<c>user@host[:port]</c>, <c>proxy:user@host:port</c>) to passwords.</summary>
    public IReadOnlyDictionary<string, string> Decrypt(string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        if (Iterations > SessionExchange.MaxIterations)
        {
            throw new InvalidDataException("the export's passphrase settings are not supported");
        }

        byte[] key = SessionExchange.DeriveKey(passphrase, Salt, Iterations);
        byte[] plain = new byte[Data.Length];
        try
        {
            using var aes = new AesGcm(key, SessionExchange.TagSize);
            aes.Decrypt(Nonce, Data, Tag, plain, SessionExchange.AssociatedDataFor(Version));
            PasswordsJson? passwords;
            try
            {
                passwords = JsonSerializer.Deserialize<PasswordsJson>(plain, SavedSessionStore.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new CryptographicException("the passwords in the file are damaged", ex);
            }

            return passwords?.Passwords is { } map
                ? Clean(map)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// The map as the app keeps it: one entry per target whatever the case,
    /// the last one winning, and no null value. A crafted file must not turn
    /// into an exception the import does not catch (vetting H-3).
    /// </summary>
    private static Dictionary<string, string> Clean(Dictionary<string, string> map)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string target, string? password) in map)
        {
            if (password is { Length: > 0 })
            {
                result[target] = password;
            }
        }

        return result;
    }

    internal sealed class PasswordsJson
    {
        public Dictionary<string, string>? Passwords { get; init; }
    }
}

/// <summary>An export file as read: its sessions and, when it has any, its encrypted passwords.</summary>
public sealed record SessionExchangeFile(IReadOnlyList<ImportCandidate> Candidates, SessionSecrets? Secrets, DateTimeOffset? Exported);

/// <summary>
/// The file Export writes and Import reads (PLAN.md 4.3):
/// <c>{"format":"shh-sessions","version":2,"exported":…,"sessions":[…],"secrets":{…}}</c>.
/// Sessions are the objects of <c>sessions.json</c> version 4. Passwords
/// leave Credential Manager only inside <c>secrets</c>, and only when asked.
/// Version 1 files are still read.
/// </summary>
public static class SessionExchange
{
    public const string Format = "shh-sessions";
    public const int Version = 2;
    public const int Iterations = 600_000;
    public const int MinPassphrase = 8;

    /// <summary>Bounds for a file's iteration count: below is too weak to trust, above is a stall.</summary>
    public const int MinIterations = 100_000;
    public const int MaxIterations = 1_000_000;

    /// <summary>An export file larger than this is not read.</summary>
    public const long MaxFileBytes = 4 * 1024 * 1024;

    internal const int TagSize = 16;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int KeySize = 32;
    private const string Kdf = "pbkdf2-sha256";

    internal static byte[] AssociatedData { get; } = AssociatedDataFor(Version);

    /// <summary>Each file version has its own AAD; an older file's secrets keep decrypting.</summary>
    internal static byte[] AssociatedDataFor(int version) => Encoding.UTF8.GetBytes($"{Format}/{version}");

    /// <summary>
    /// The file's text. With <paramref name="passwords"/> (credential target to
    /// password) and a <paramref name="passphrase"/>, the passwords go in
    /// <c>secrets</c>, encrypted.
    /// </summary>
    public static string Write(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyDictionary<string, string>? passwords,
        string? passphrase,
        DateTimeOffset exported,
        int iterations = Iterations)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        SecretsJson? secrets = null;
        if (passwords is not null)
        {
            if (passphrase is null || passphrase.Length < MinPassphrase)
            {
                throw new ArgumentException($"the passphrase must be at least {MinPassphrase} characters", nameof(passphrase));
            }

            secrets = Encrypt(passwords, passphrase, iterations);
        }

        var file = new ExchangeJson
        {
            Format = Format,
            Version = Version,
            Exported = exported,
            Sessions = sessions.Select(session => SavedSessionStore.ToSessionJson(session.Normalized())).ToList(),
            Secrets = secrets,
        };
        return JsonSerializer.Serialize(file, SavedSessionStore.JsonOptions);
    }

    /// <summary>Writes through a unique temporary file, so a failed write leaves no half file.</summary>
    public static void WriteFile(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(path);
        SafeFile.WriteAllText(path, text);
    }

    public static SessionExchangeFile ReadFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
        {
            throw new InvalidDataException($"{info.Name} is larger than an export file can be");
        }

        return Read(File.ReadAllText(path, Encoding.UTF8));
    }

    /// <summary>Throws <see cref="InvalidDataException"/> when the text is not an export file this version reads.</summary>
    public static SessionExchangeFile Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ExchangeJson? file;
        try
        {
            file = JsonSerializer.Deserialize<ExchangeJson>(text, SavedSessionStore.JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("not an shh export file (it is not valid JSON)", ex);
        }

        if (file is null || !string.Equals(file.Format, Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException("not an shh export file");
        }

        if (file.Version is not (1 or 2))
        {
            throw new InvalidDataException($"the export file is version {file.Version}; this app reads versions 1 and 2");
        }

        if (file.Sessions is null)
        {
            throw new InvalidDataException("the export file has no sessions");
        }

        if (file.Sessions.Count > SavedSessionStore.MaxSessions)
        {
            throw new InvalidDataException($"the export file has more than {SavedSessionStore.MaxSessions.ToString("N0", CultureInfo.InvariantCulture)} sessions");
        }

        var candidates = new List<ImportCandidate>(file.Sessions.Count);
        foreach (SavedSessionStore.SessionJson? json in file.Sessions)
        {
            if (json is null)
            {
                throw new InvalidDataException("the export file has an invalid session");
            }

            candidates.Add(SavedSessionStore.TryFromJson(json, SavedSessionStore.CurrentVersion, out SavedSession? session, out string? error)
                ? new ImportCandidate(session!, [])
                : new ImportCandidate(new SavedSession { Name = json.Name ?? string.Empty }, [], error ?? "not a valid session"));
        }

        return new SessionExchangeFile(candidates, file.Secrets is null ? null : ParseSecrets(file.Secrets, file.Version), file.Exported);
    }

    internal static byte[] DeriveKey(string passphrase, byte[] salt, int iterations)
    {
        byte[] secret = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static SecretsJson Encrypt(IReadOnlyDictionary<string, string> passwords, string passphrase, int iterations)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
            new SessionSecrets.PasswordsJson { Passwords = new Dictionary<string, string>(passwords) },
            SavedSessionStore.JsonOptions);
        byte[] key = DeriveKey(passphrase, salt, iterations);
        byte[] data = new byte[plain.Length];
        byte[] tag = new byte[TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plain, data, tag, AssociatedData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }

        return new SecretsJson
        {
            Kdf = Kdf,
            Iterations = iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Data = Convert.ToBase64String(data),
        };
    }

    private static SessionSecrets ParseSecrets(SecretsJson json, int version)
    {
        const string damaged = "the passwords in the export file are damaged";
        if (!string.Equals(json.Kdf, Kdf, StringComparison.Ordinal) ||
            json.Iterations is < MinIterations or > MaxIterations)
        {
            throw new InvalidDataException(damaged);
        }

        try
        {
            byte[] salt = Convert.FromBase64String(json.Salt ?? string.Empty);
            byte[] nonce = Convert.FromBase64String(json.Nonce ?? string.Empty);
            byte[] tag = Convert.FromBase64String(json.Tag ?? string.Empty);
            byte[] data = Convert.FromBase64String(json.Data ?? string.Empty);
            if (salt.Length != SaltSize || nonce.Length != NonceSize || tag.Length != TagSize)
            {
                throw new InvalidDataException(damaged);
            }

            return new SessionSecrets(version, json.Iterations, salt, nonce, tag, data);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException(damaged, ex);
        }
    }

    private sealed class ExchangeJson
    {
        public string? Format { get; init; }

        public int Version { get; init; }

        public DateTimeOffset? Exported { get; init; }

        public List<SavedSessionStore.SessionJson>? Sessions { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SecretsJson? Secrets { get; init; }
    }

    private sealed class SecretsJson
    {
        public string? Kdf { get; init; }

        public int Iterations { get; init; }

        public string? Salt { get; init; }

        public string? Nonce { get; init; }

        public string? Tag { get; init; }

        public string? Data { get; init; }
    }
}
