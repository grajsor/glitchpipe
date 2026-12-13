using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Ssh.App;
using AppSession = Ssh.App.Session;

namespace Ssh.Tests;

/// <summary>
/// An encrypted key the agent already holds unlocked is used through the agent,
/// as ssh(1) does, instead of asking for its passphrase. These need no server.
/// </summary>
[TestClass]
public sealed class AgentKeyMatchTests
{
    // A throwaway test key, generated for these tests only (passphrase below).
    // Secret scanners: allowlisted in .gitleaks.toml at the repository root.
    private const string EncryptedKey = """
        -----BEGIN OPENSSH PRIVATE KEY-----
        b3BlbnNzaC1rZXktdjEAAAAACmFlczI1Ni1jdHIAAAAGYmNyeXB0AAAAGAAAABA2KRHo+J
        AifrPBGe2hVM6sAAAAIAAAAAEAAAAzAAAAC3NzaC1lZDI1NTE5AAAAIIGL/qeXymHjjGWp
        6RVGXmqxOsXiJh9Owvt1zoXDuWeAAAAAoPPIkjTnxLxFDf4Fn2jYSbuHYoFd1hERbEH55O
        Rq8Dsg9aNzwelkoiNMyb+UQQ0/Pm6XL26VRxQmPa2Uaf3s1E2kDTMJiO/+mno6w1GqRE9c
        hGxlOcn8R6jNajUDuAzIYvLj98WpODnZNuZIBG59/tNHYRSW3Ob3C7rwqOPhj0u0DsShhx
        5kCDn0Y7fvui136pYpno+H3pkfqN7IIAS17co=
        -----END OPENSSH PRIVATE KEY-----
        """;

    private const string Passphrase = "test-passphrase";
    private const string PublicBase64 = "AAAAC3NzaC1lZDI1NTE5AAAAIIGL/qeXymHjjGWp6RVGXmqxOsXiJh9Owvt1zoXDuWeA";

    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "fkshh-agentkey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, text.Replace("\r\n", "\n", StringComparison.Ordinal));
        return path;
    }

    private static PrivateKeyFile Unlocked() =>
        new(new MemoryStream(Encoding.ASCII.GetBytes(EncryptedKey.Replace("\r\n", "\n", StringComparison.Ordinal))), Passphrase);

    [TestMethod]
    public void The_public_key_of_an_encrypted_key_is_read_without_its_passphrase()
    {
        string key = Write("id_ed25519", EncryptedKey);
        CollectionAssert.AreEqual(Convert.FromBase64String(PublicBase64), AppSession.PublicKeyOf(key), "from the key file's clear header");

        Write("id_ed25519.pub", $"ssh-ed25519 {PublicBase64} comment\n");
        CollectionAssert.AreEqual(Convert.FromBase64String(PublicBase64), AppSession.PublicKeyOf(key), "or the .pub beside it");
    }

    [TestMethod]
    public void A_file_that_is_not_a_key_has_no_public_key()
    {
        Assert.IsNull(AppSession.PublicKeyOf(Write("junk", "not a key")));
        Assert.IsNull(AppSession.PublicKeyOf(Path.Combine(_directory, "missing")));
    }

    [TestMethod]
    public void The_agent_offers_only_the_key_that_matches()
    {
        using var agent = new TestAgent(Unlocked());
        // TestAgent opens its pipe on a background task; the real agent's is always there.
        string pipeName = agent.PipePath[@"\\.\pipe\".Length..];
        for (int i = 0; i < 100 && !Directory.EnumerateFiles(@"\\.\pipe\").Any(path => Path.GetFileName(path) == pipeName); i++)
        {
            Thread.Sleep(20);
        }

        string? before = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", agent.PipePath);
        try
        {
            Renci.SshNet.IPrivateKeySource? match = SshAgent.KeysFor([Convert.FromBase64String(PublicBase64)]);
            Assert.IsNotNull(match, "the agent holds this key");
            Assert.IsTrue(match.HostKeyAlgorithms.All(algorithm => algorithm.Data.AsSpan().SequenceEqual(Convert.FromBase64String(PublicBase64))));

            byte[] other = Convert.FromBase64String(PublicBase64);
            other[^1] ^= 1;
            Assert.IsNull(SshAgent.KeysFor([other]), "another key: nothing to offer");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", before);
        }
    }

    [TestMethod]
    public void No_agent_is_no_match_not_an_error()
    {
        string? before = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", $@"\\.\pipe\fkshh-no-agent-{Guid.NewGuid():N}");
        try
        {
            Assert.IsNull(SshAgent.KeysFor([Convert.FromBase64String(PublicBase64)]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", before);
        }
    }
}
