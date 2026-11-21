using Renci.SshNet;

namespace Ssh.App;

/// <summary>
/// The modern-only allow-list from PLAN.md section 1.2. Everything else SSH.NET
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
    /// 0.48 s against 0.80 s for 96 MB, documentation/BENCHMARKS.md), so it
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
    /// Only for a session that asks for compression (PLAN.md 13.2), as
    /// <c>ssh -C</c>: zlib after authentication, none if the server has no zlib.
    /// </summary>
    public static readonly string[] CompressionOptIn = ["zlib@openssh.com", "none"];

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
