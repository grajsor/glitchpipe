using System.IO;
using Ssh.App;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;

namespace Ssh.Tests;

[TestClass]
public sealed class AllowListTests
{
    private static ConnectionInfo NewConnectionInfo()
        => new("example.com", 22, "user", new PasswordAuthenticationMethod("user", "secret"));

    [TestMethod]
    public void Key_exchange_is_exactly_the_allow_list_in_order()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        CollectionAssert.AreEqual(AllowList.KeyExchange, info.KeyExchangeAlgorithms.Keys.ToArray());
    }

    [TestMethod]
    public void Host_key_algorithms_are_exactly_the_allow_list_in_order()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        CollectionAssert.AreEqual(AllowList.HostKey, info.HostKeyAlgorithms.Keys.ToArray());
    }

    [TestMethod]
    public void Ciphers_are_exactly_the_allow_list_in_order()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        CollectionAssert.AreEqual(AllowList.Cipher, info.Encryptions.Keys.ToArray());
    }

    [TestMethod]
    public void Macs_are_exactly_the_allow_list_in_order()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        CollectionAssert.AreEqual(AllowList.Mac, info.HmacAlgorithms.Keys.ToArray());
    }

    [TestMethod]
    public void User_keys_sign_with_sha2_only_and_certificates_come_first()
    {
        CollectionAssert.DoesNotContain(AllowList.UserKey, "ssh-rsa");
        CollectionAssert.DoesNotContain(AllowList.UserKey, "ssh-rsa-cert-v01@openssh.com");
        CollectionAssert.DoesNotContain(AllowList.UserKey, "ssh-dss");
        Assert.IsTrue(AllowList.UserKey.TakeWhile(name => name.EndsWith("-cert-v01@openssh.com", StringComparison.Ordinal)).Count() == 6,
            "the six certificate forms, before the plain keys");
    }

    [TestMethod]
    public void Compression_is_none_only()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        CollectionAssert.AreEqual(AllowList.Compression, info.CompressionAlgorithms.Keys.ToArray());
    }

    [TestMethod]
    public void Compression_when_asked_is_openssh_zlib_then_none()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info, compression: true);

        CollectionAssert.AreEqual(AllowList.CompressionOptIn, info.CompressionAlgorithms.Keys.ToArray());
        Assert.IsFalse(info.CompressionAlgorithms.ContainsKey("zlib"), "only the delayed (after auth) form");
    }

    [TestMethod]
    public void Legacy_algorithms_are_gone()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        Assert.IsFalse(info.KeyExchangeAlgorithms.ContainsKey("diffie-hellman-group14-sha1"));
        Assert.IsFalse(info.KeyExchangeAlgorithms.ContainsKey("diffie-hellman-group1-sha1"));
        Assert.IsFalse(info.HostKeyAlgorithms.ContainsKey("ssh-rsa"));
        Assert.IsFalse(info.HostKeyAlgorithms.ContainsKey("ssh-ed25519-cert-v01@openssh.com"));
        Assert.IsFalse(info.Encryptions.ContainsKey("aes128-cbc"));
        Assert.IsFalse(info.Encryptions.ContainsKey("aes128-ctr"));
        Assert.IsFalse(info.HmacAlgorithms.ContainsKey("hmac-sha1"));
        Assert.IsFalse(info.HmacAlgorithms.ContainsKey("hmac-sha2-256"));
        Assert.IsFalse(info.CompressionAlgorithms.ContainsKey("zlib@openssh.com"));
    }

    [TestMethod]
    public void Every_remaining_algorithm_is_on_the_list()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        Assert.IsTrue(info.KeyExchangeAlgorithms.Keys.All(AllowList.KeyExchange.Contains));
        Assert.IsTrue(info.HostKeyAlgorithms.Keys.All(AllowList.HostKey.Contains));
        Assert.IsTrue(info.Encryptions.Keys.All(AllowList.Cipher.Contains));
        Assert.IsTrue(info.HmacAlgorithms.Keys.All(AllowList.Mac.Contains));
        Assert.IsTrue(info.CompressionAlgorithms.Keys.All(AllowList.Compression.Contains));
    }

    [TestMethod]
    public void Applying_twice_is_idempotent()
    {
        ConnectionInfo info = NewConnectionInfo();
        AllowList.Apply(info);
        string[] first = info.KeyExchangeAlgorithms.Keys.ToArray();

        AllowList.Apply(info);

        CollectionAssert.AreEqual(first, info.KeyExchangeAlgorithms.Keys.ToArray());
    }

    [TestMethod]
    public void Modern_preferred_algorithms_are_first()
    {
        ConnectionInfo info = NewConnectionInfo();

        AllowList.Apply(info);

        Assert.AreEqual("mlkem768x25519-sha256", info.KeyExchangeAlgorithms.Keys.First());
        Assert.AreEqual("ssh-ed25519", info.HostKeyAlgorithms.Keys.First());
        Assert.AreEqual(AllowList.Cipher[0], info.Encryptions.Keys.First());
        Assert.AreEqual("hmac-sha2-512-etm@openssh.com", info.HmacAlgorithms.Keys.First());
    }
}
