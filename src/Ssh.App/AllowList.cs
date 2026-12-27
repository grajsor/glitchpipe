using Renci.SshNet;
using Renci.SshNet.Messages.Transport;

namespace Ssh.App;

/// <summary>
/// The modern-only allow-list from PLAN.md section 2.2. Everything else SSH.NET
/// ships is removed from <see cref="ConnectionInfo"/> before connecting, so it
/// is never offered. A session can be allowed the older ones below as well.
/// </summary>
public static class AllowList
{
    public static readonly string[] KeyExchange =
    [
        "mlkem768x25519-sha256",
        "sntrup761x25519-sha512",
        "sntrup761x25519-sha512@openssh.com",
        "curve25519-sha256",
        "curve25519-sha256@libssh.org",
        "ecdh-sha2-nistp256",
        "ecdh-sha2-nistp384",
        "ecdh-sha2-nistp521",
    ];

    public static readonly string[] HostKey =
    [
        "ssh-ed25519",
        "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521",
        "rsa-sha2-512",
        "rsa-sha2-256",
    ];

    /// <summary>
    /// Same three AEAD ciphers everywhere; the order follows the CPU. With AES
    /// instructions AES-GCM costs both ends less CPU than ChaCha20 (SSH.NET:
    /// 0.69 s against 1.06 s for 96 MB, documentation/BENCHMARKS.md), so it
    /// goes first; without them ChaCha20 is the faster one.
    /// </summary>
    public static readonly string[] Cipher =
        System.Runtime.Intrinsics.X86.Aes.IsSupported || System.Runtime.Intrinsics.Arm.Aes.IsSupported
            ? ["aes256-gcm@openssh.com", "aes128-gcm@openssh.com", "chacha20-poly1305@openssh.com"]
            : ["chacha20-poly1305@openssh.com", "aes256-gcm@openssh.com", "aes128-gcm@openssh.com"];

    public static readonly string[] Mac =
    [
        "hmac-sha2-512-etm@openssh.com",
        "hmac-sha2-256-etm@openssh.com",
    ];

    /// <summary>
    /// Only for a session that allows older algorithms (PLAN.md 2.2, 3.4), after the ones above, so that a server that knows
    /// better gets the better one. Unbroken all of them: nothing with SHA-1, MD5 or CBC, and no older host or user key.
    /// The group exchange stands behind the fixed groups, as its group is the server's choice (2048 bits at least: SSH.NET).
    /// </summary>
    public static readonly string[] OlderKeyExchange =
    [
        "diffie-hellman-group16-sha512",
        "diffie-hellman-group18-sha512",
        "diffie-hellman-group-exchange-sha256",
        "diffie-hellman-group14-sha256",
    ];

    /// <inheritdoc cref="OlderKeyExchange"/>
    public static readonly string[] OlderCipher = ["aes256-ctr", "aes192-ctr", "aes128-ctr"];

    /// <inheritdoc cref="OlderKeyExchange"/>
    public static readonly string[] OlderMac = ["hmac-sha2-512", "hmac-sha2-256"];

    public static readonly string[] Compression = ["none"];

    /// <summary>
    /// Only for a session that asks for compression (PLAN.md 3.4), as
    /// <c>ssh -C</c>: zlib after authentication, none if the server has no zlib.
    /// </summary>
    public static readonly string[] CompressionOptIn = ["zlib@openssh.com", "none"];

    /// <summary>
    /// What a user key may sign with, and certificates for those keys (PLAN.md
    /// 2.3). For an RSA key SSH.NET would also offer <c>ssh-rsa</c>, and that first,
    /// and for a certified one <c>ssh-rsa-cert-v01@openssh.com</c> (both SHA-1).
    /// </summary>
    public static readonly string[] UserKey =
    [
        "ssh-ed25519-cert-v01@openssh.com",
        "ecdsa-sha2-nistp256-cert-v01@openssh.com",
        "ecdsa-sha2-nistp384-cert-v01@openssh.com",
        "ecdsa-sha2-nistp521-cert-v01@openssh.com",
        "rsa-sha2-512-cert-v01@openssh.com",
        "rsa-sha2-256-cert-v01@openssh.com",
        "ssh-ed25519",
        "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521",
        "rsa-sha2-512",
        "rsa-sha2-256",
    ];

    /// <summary>The key with only its allow-listed signature algorithms, in SSH.NET's order (certificate first).</summary>
    public static IPrivateKeySource OnlyAllowed(IPrivateKeySource key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new AllowedKey([.. key.HostKeyAlgorithms.Where(algorithm => UserKey.Contains(algorithm.Name, StringComparer.Ordinal))]);
    }

    private sealed class AllowedKey(IReadOnlyCollection<Renci.SshNet.Security.HostAlgorithm> algorithms) : IPrivateKeySource
    {
        public IReadOnlyCollection<Renci.SshNet.Security.HostAlgorithm> HostKeyAlgorithms { get; } = algorithms;
    }

    public static void Apply(ConnectionInfo info, bool compression = false, bool older = false)
    {
        ArgumentNullException.ThrowIfNull(info);
        Restrict(info.KeyExchangeAlgorithms, older ? [.. KeyExchange, .. OlderKeyExchange] : KeyExchange);
        Restrict(info.HostKeyAlgorithms, HostKey);
        Restrict(info.Encryptions, older ? [.. Cipher, .. OlderCipher] : Cipher);
        Restrict(info.HmacAlgorithms, older ? [.. Mac, .. OlderMac] : Mac);
        Restrict(info.CompressionAlgorithms, compression ? CompressionOptIn : Compression);
    }

    /// <summary>The older algorithms a connection really uses, each once: the two directions can differ.</summary>
    public static IReadOnlyList<string> OlderIn(ConnectionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        string?[] used =
        [
            info.CurrentKeyExchangeAlgorithm,
            info.CurrentClientEncryption,
            info.CurrentServerEncryption,
            info.CurrentClientHmacAlgorithm,
            info.CurrentServerHmacAlgorithm,
        ];
        string[] older = [.. OlderKeyExchange, .. OlderCipher, .. OlderMac];
        return [.. used.OfType<string>().Where(name => older.Contains(name, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// What a server has nothing of even for a session that allows the older algorithms, with what it offers in its place;
    /// null when allowing them is all it needs.
    /// </summary>
    public static (string Kind, string[] Offers)? MissingWithOlder(KeyExchangeInitMessage offer, bool compression)
    {
        ArgumentNullException.ThrowIfNull(offer);

        // The client's order decides, as in the key exchange itself.
        static string? Common(string[] ours, string[] theirs) =>
            ours.FirstOrDefault(name => theirs.Contains(name, StringComparer.Ordinal));

        if (Common([.. KeyExchange, .. OlderKeyExchange], offer.KeyExchangeAlgorithms) is null)
        {
            return ("key exchange", offer.KeyExchangeAlgorithms);
        }

        if (Common(HostKey, offer.ServerHostKeyAlgorithms) is null)
        {
            return ("host key", offer.ServerHostKeyAlgorithms);
        }

        foreach ((string[] ciphers, string[] macs, string[] compressions) in new[]
        {
            (offer.EncryptionAlgorithmsClientToServer, offer.MacAlgorithmsClientToServer, offer.CompressionAlgorithmsClientToServer),
            (offer.EncryptionAlgorithmsServerToClient, offer.MacAlgorithmsServerToClient, offer.CompressionAlgorithmsServerToClient),
        })
        {
            if (Common([.. Cipher, .. OlderCipher], ciphers) is not { } cipher)
            {
                return ("cipher", ciphers);
            }

            // The others bring their own.
            if (OlderCipher.Contains(cipher, StringComparer.Ordinal) && Common([.. Mac, .. OlderMac], macs) is null)
            {
                return ("MAC", macs);
            }

            if (Common(compression ? CompressionOptIn : Compression, compressions) is null)
            {
                return ("compression", compressions);
            }
        }

        return null;
    }

    private static void Restrict<T>(IOrderedDictionary<string, T> algorithms, string[] allowed)
    {
        foreach (string name in algorithms.Keys.Where(name => !allowed.Contains(name, StringComparer.Ordinal)).ToArray())
        {
            _ = algorithms.Remove(name);
        }

        int position = 0;
        foreach (string name in allowed)
        {
            if (algorithms.ContainsKey(name))
            {
                algorithms.SetPosition(name, position++);
            }
        }
    }
}
