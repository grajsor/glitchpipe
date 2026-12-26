using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Renci.SshNet.Common;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The agent's keys (PLAN.md 3.10): what Settings' agent keys card lists, adds and removes.</summary>
[TestClass]
[DoNotParallelize]
public sealed class AgentKeyringTests
{
    /// <summary>One of the test server's keys, which a fresh clone does not have until up.sh made them.</summary>
    private static string Out(string name)
    {
        string path = Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "out", name);
        if (!File.Exists(path))
        {
            Assert.Inconclusive($"no {name} in tests/sshd/out. Run: wsl.exe -e bash tests/sshd/up.sh");
        }

        return path;
    }

    /// <summary>
    /// ssh-add sends a key as OpenSSH serialises it in its own key file, so the
    /// add message must be byte for byte the private section ssh-keygen wrote
    /// for each fixture key, after its two check numbers and before its padding.
    /// The type and fingerprint a row shows are ssh-keygen -l's.
    /// </summary>
    [TestMethod]
    [DataRow("client_ed25519", "ed25519")]
    [DataRow("client_rsa3072", "rsa 3072")]
    [DataRow("client_ecdsa384", "ecdsa 384")]
    public void The_add_message_is_the_key_as_ssh_keygen_wrote_it(string name, string type)
    {
        string path = Out(name);
        using var file = new PrivateKeyFile(path);
        byte[] message = AgentKeyring.AddMessage(file.Key, AgentKeyring.CommentFor(path));
        Assert.AreEqual(17, message[0], "SSH_AGENTC_ADD_IDENTITY");

        byte[] section = PrivateSection(path);
        int length = message.Length - 1;
        CollectionAssert.AreEqual(section[8..(8 + length)], message[1..], "the key and comment as ssh-keygen wrote them");
        byte[] padding = section[(8 + length)..];
        CollectionAssert.AreEqual(Enumerable.Range(1, padding.Length).Select(i => (byte)i).ToArray(), padding, "only padding after the comment");

        string publicLine = File.ReadAllText(path + ".pub").Trim();
        var identity = new AgentIdentity(Convert.FromBase64String(publicLine.Split(' ')[1]), "x");
        Assert.AreEqual(type, identity.Type);
        string keygen = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
        if (File.Exists(keygen))
        {
            string listed = Run(keygen, $"-l -E sha256 -f \"{path}.pub\"");
            Assert.AreEqual(listed.Split(' ')[1], identity.Fingerprint, "the fingerprint ssh-keygen -l prints");
        }

        StringAssert.Matches(identity.ShortFingerprint, new System.Text.RegularExpressions.Regex("^SHA256:.{4}….{3}$"));
    }

    /// <summary>
    /// List, add and remove against a test agent: none at a missing pipe (at
    /// once), an encrypted key wants its passphrase and refuses a wrong one,
    /// an added key is listed with its .pub's comment, a key not held is
    /// refused, a removed one is gone.
    /// </summary>
    [TestMethod]
    public void The_agent_lists_adds_and_removes_keys()
    {
        string? before = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        try
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", $@"\\.\pipe\fkshh-no-agent-{Guid.NewGuid():N}");
            var watch = Stopwatch.StartNew();
            SshConnectException none = Assert.ThrowsExactly<SshConnectException>(() => AgentKeyring.List());
            Assert.AreEqual(AgentKeyring.NoAgentText, none.Message);
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(1), $"no agent is said at once, not after the connect timeout ({watch.Elapsed})");

            using var agent = new TestAgent();
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", agent.PipePath);
            Assert.AreEqual(0, AgentKeyring.List().Count);

            string locked = Out("client_ed25519_enc");
            Assert.ThrowsExactly<SshPassPhraseNullOrEmptyException>(() => AgentKeyring.Add(locked, null));
            Exception wrong = Assert.Throws<Exception>(() => AgentKeyring.Add(locked, "wrong"));
            Assert.IsTrue(Ssh.App.Session.IsWrongPassphrase(wrong), $"a wrong passphrase is told apart: {wrong.GetType().Name} {wrong.Message}");
            AgentKeyring.Add(locked, "fixture-passphrase");
            AgentKeyring.Add(Out("client_rsa3072"), null);

            IReadOnlyList<AgentIdentity> keys = AgentKeyring.List();
            Assert.AreEqual("ed25519|rsa 3072", string.Join('|', keys.Select(key => key.Type)));
            Assert.AreEqual(AgentKeyring.CommentFor(locked), keys[0].Comment, "the .pub's comment");
            CollectionAssert.AreEqual(
                Convert.FromBase64String(File.ReadAllText(locked + ".pub").Split(' ')[1]),
                keys[0].Blob,
                "the agent holds the key the .pub names");

            SshConnectException refused = Assert.ThrowsExactly<SshConnectException>(
                () => AgentKeyring.Remove(Encoding.ASCII.GetBytes("not a key the agent holds")));
            Assert.AreEqual("the agent refused to remove the key", refused.Message);
            AgentKeyring.Remove(keys[0].Blob);
            Assert.AreEqual("rsa 3072", AgentKeyring.List().Single().Type, "the removed key is gone");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", before);
        }
    }

    /// <summary>The private section of an unencrypted openssh-key-v1 file: check numbers, key, comment, padding.</summary>
    private static byte[] PrivateSection(string path)
    {
        string text = File.ReadAllText(path);
        string body = text.Split("-----", StringSplitOptions.RemoveEmptyEntries)[1];
        byte[] data = Convert.FromBase64String(string.Concat(body.Where(c => !char.IsWhiteSpace(c))));
        Assert.AreEqual("openssh-key-v1\0", Encoding.ASCII.GetString(data, 0, 15));
        int position = 15;
        Assert.AreEqual("none", Encoding.ASCII.GetString(Read(data, ref position)), "an unencrypted fixture key");
        _ = Read(data, ref position); // kdf
        _ = Read(data, ref position); // kdf options
        position += 4; // one key
        _ = Read(data, ref position); // its public blob
        return Read(data, ref position);
    }

    private static byte[] Read(byte[] data, ref int position)
    {
        int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
        byte[] value = data[(position + 4)..(position + 4 + length)];
        position += 4 + length;
        return value;
    }

    private static string Run(string program, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output.Trim();
    }
}
