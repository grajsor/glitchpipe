using Ssh.App;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;

namespace Ssh.Tests;

[TestClass]
public sealed class AllowListTests
{
    private static ConnectionInfo NewConnectionInfo()
        => new("example.com", 22, "user", new PasswordAuthenticationMethod("user", "secret"));

    /// <summary>
    /// The lists of PLAN.md 2.2 written out: a name that is only in AllowList.cs, or gone from it, fails here.
    /// Never compare with AllowList's own lists alone, which agree with whatever they hold.
    /// </summary>
    [TestMethod]
    public void A_connection_offers_exactly_the_lists_in_the_plan()
    {
        ConnectionInfo info = NewConnectionInfo();
        foreach (string applied in new[] { "applied once", "applied twice" })
        {
            AllowList.Apply(info);

            AreListed(
                "mlkem768x25519-sha256, sntrup761x25519-sha512, sntrup761x25519-sha512@openssh.com, " +
                "curve25519-sha256, curve25519-sha256@libssh.org, " +
                "ecdh-sha2-nistp256, ecdh-sha2-nistp384, ecdh-sha2-nistp521",
                info.KeyExchangeAlgorithms.Keys,
                $"key exchange, {applied}");
            AreListed(
                "ssh-ed25519, ecdsa-sha2-nistp256, ecdsa-sha2-nistp384, ecdsa-sha2-nistp521, rsa-sha2-512, rsa-sha2-256",
                info.HostKeyAlgorithms.Keys,
                $"host key, {applied}");

            // Which cipher comes first follows the CPU (AllowList.Cipher); which there are does not.
            AreListed(
                "aes128-gcm@openssh.com, aes256-gcm@openssh.com, chacha20-poly1305@openssh.com",
                info.Encryptions.Keys.Order(StringComparer.Ordinal),
                $"cipher, {applied}");
            AreListed(string.Join(", ", AllowList.Cipher), info.Encryptions.Keys, $"the ciphers' order, {applied}");
            AreListed("hmac-sha2-512-etm@openssh.com, hmac-sha2-256-etm@openssh.com", info.HmacAlgorithms.Keys, $"MAC, {applied}");
            AreListed("none", info.CompressionAlgorithms.Keys, $"compression, {applied}");
        }

        ConnectionInfo compressed = NewConnectionInfo();
        AllowList.Apply(compressed, compression: true);
        AreListed("zlib@openssh.com, none", compressed.CompressionAlgorithms.Keys, "compression when asked for");

        // A session that allows older algorithms: behind the ones above, and no other host key.
        ConnectionInfo older = NewConnectionInfo();
        AllowList.Apply(older, older: true);
        AreListed(
            string.Join(", ", info.KeyExchangeAlgorithms.Keys) +
            ", diffie-hellman-group16-sha512, diffie-hellman-group18-sha512, " +
            "diffie-hellman-group-exchange-sha256, diffie-hellman-group14-sha256",
            older.KeyExchangeAlgorithms.Keys,
            "key exchange with older");
        AreListed(string.Join(", ", info.HostKeyAlgorithms.Keys), older.HostKeyAlgorithms.Keys, "host key with older");
        AreListed(
            string.Join(", ", info.Encryptions.Keys) + ", aes256-ctr, aes192-ctr, aes128-ctr",
            older.Encryptions.Keys,
            "cipher with older");
        AreListed(
            string.Join(", ", info.HmacAlgorithms.Keys) + ", hmac-sha2-512, hmac-sha2-256",
            older.HmacAlgorithms.Keys,
            "MAC with older");

        AreListed(
            "ssh-ed25519-cert-v01@openssh.com, " +
            "ecdsa-sha2-nistp256-cert-v01@openssh.com, ecdsa-sha2-nistp384-cert-v01@openssh.com, ecdsa-sha2-nistp521-cert-v01@openssh.com, " +
            "rsa-sha2-512-cert-v01@openssh.com, rsa-sha2-256-cert-v01@openssh.com, " +
            "ssh-ed25519, ecdsa-sha2-nistp256, ecdsa-sha2-nistp384, ecdsa-sha2-nistp521, rsa-sha2-512, rsa-sha2-256",
            AllowList.UserKey,
            "user key");
    }

    private static void AreListed(string plan, IEnumerable<string> offered, string kind)
        => Assert.AreEqual(plan, string.Join(", ", offered), $"{kind}: not PLAN.md 2.2's list");
}
