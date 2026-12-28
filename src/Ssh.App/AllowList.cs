using Renci.SshNet;
using Renci.SshNet.Messages.Transport;

namespace Ssh.App;

/// <summary>
/// The allow-list of PLAN.md 2.2. Everything else SSH.NET ships is removed from <see cref="ConnectionInfo"/>, so it is
/// never offered. A session may also allow the older ones below.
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
    /// AES-GCM goes first on CPUs with AES instructions, where it costs both ends less CPU
    /// (documentation/BENCHMARKS.md). Without them ChaCha20 is faster.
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
    /// Only for sessions that allow older algorithms (PLAN.md 2.2, 3.4). They come after the ones above, so a better
    /// server gets a better one. None is broken: there is no SHA-1, MD5 or CBC, and no older host or user key. The
    /// server chooses the group of the group exchange (at least 2048 bits, by SSH.NET), so that one stands behind the
    /// two larger fixed groups.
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
    /// Only for a session that asks for compression (PLAN.md 3.4), as <c>ssh -C</c>: zlib after authentication, or none
    /// if the server has no zlib.
    /// </summary>
    public static readonly string[] CompressionOptIn = ["zlib@openssh.com", "none"];

    /// <summary>
    /// What a user key may sign with, certificates included (PLAN.md 2.3). For an RSA key SSH.NET would also offer
    /// SHA-1: <c>ssh-rsa</c> (and that first) and <c>ssh-rsa-cert-v01@openssh.com</c>.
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

    /// <summary>The key with only its allowed signature algorithms, in SSH.NET's order (certificate first).</summary>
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

    /// <summary>Each is listed once, though the two directions can differ.</summary>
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
    /// What the server lacks even with the older algorithms allowed, and what it offers instead. Null when allowing
    /// them is enough.
    /// </summary>
    public static (string Kind, string[] Offers)? MissingWithOlder(KeyExchangeInitMessage offer, bool compression)
    {
        ArgumentNullException.ThrowIfNull(offer);

        // The client's order decides, as in the key exchange.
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

            // AEAD ciphers bring their own MAC.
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
