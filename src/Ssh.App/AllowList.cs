using Renci.SshNet;

namespace Ssh.App;

/// <summary>
/// The modern-only allow-list from PLAN.md section 2.2. Everything else SSH.NET
/// ships is removed from <see cref="ConnectionInfo"/> before connecting, so it
/// is never offered.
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

    public static void Apply(ConnectionInfo info, bool compression = false)
    {
        ArgumentNullException.ThrowIfNull(info);
        Restrict(info.KeyExchangeAlgorithms, KeyExchange);
        Restrict(info.HostKeyAlgorithms, HostKey);
        Restrict(info.Encryptions, Cipher);
        Restrict(info.HmacAlgorithms, Mac);
        Restrict(info.CompressionAlgorithms, compression ? CompressionOptIn : Compression);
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
