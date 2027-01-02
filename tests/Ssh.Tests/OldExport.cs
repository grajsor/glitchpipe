using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>Writes a version 2 export file, as earlier releases did, for the tests that read old files.</summary>
public static class OldExport
{
    public const int Version = 2;

    /// <summary>The iteration count <see cref="Write"/> uses when a test names none.</summary>
    public const int Iterations = 600_000;

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const string Pbkdf2 = "pbkdf2-sha256";

    /// <summary>The AAD of a version 2 file, for the tests.</summary>
    public static byte[] AssociatedData { get; } = Encoding.UTF8.GetBytes($"{SessionExchange.Format}/{Version}");

    /// <summary>
    /// <paramref name="passwords"/> (by credential target) go encrypted in <c>secrets</c> under
    /// <paramref name="passphrase"/>.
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
            if (passphrase is null || passphrase.Length < SessionExchange.MinPassphrase)
            {
                throw new ArgumentException(
                    $"the passphrase must be at least {SessionExchange.MinPassphrase} characters",
                    nameof(passphrase));
            }

            secrets = Encrypt(passwords, passphrase, iterations);
        }

        var file = new ExchangeJson
        {
            Format = SessionExchange.Format,
            Version = Version,
            Exported = exported,
            Sessions = new JsonArray([.. sessions.Select(session =>
                JsonSerializer.SerializeToNode(session.Normalized(), SavedSessionStore.JsonOptions))]),
            Secrets = secrets,
        };
        return JsonSerializer.Serialize(file, SavedSessionStore.JsonOptions);
    }

    private static SecretsJson Encrypt(IReadOnlyDictionary<string, string> passwords, string passphrase, int iterations)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
            new PasswordsJson { Passwords = new Dictionary<string, string>(passwords) },
            SavedSessionStore.JsonOptions);
        byte[] key = SessionExchange.DeriveKey(passphrase, salt, iterations);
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
            Kdf = Pbkdf2,
            Iterations = iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Data = Convert.ToBase64String(data),
        };
    }

    private sealed class PasswordsJson
    {
        public Dictionary<string, string>? Passwords { get; init; }
    }

    private sealed class ExchangeJson
    {
        public string? Format { get; init; }

        public int Version { get; init; }

        public DateTimeOffset? Exported { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonArray? Sessions { get; init; }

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
