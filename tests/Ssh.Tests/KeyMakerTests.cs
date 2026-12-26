using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Renci.SshNet.Common;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class KeyMakerTests
{
    /// <summary>
    /// New key… (PLAN.md 2.3): a key with and without a passphrase reads back
    /// with SSH.NET as the key its .pub names, a wrong passphrase is refused,
    /// nothing is written over, the key file is the Windows user's alone, and
    /// the next free name and the name checks are as the plan says.
    /// </summary>
    [TestMethod]
    public void A_new_key_reads_back_with_its_pub_and_is_kept_to_its_owner()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ssh-keymaker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.AreEqual("id_ed25519", KeyMaker.FreeName(folder));
            string plain = Path.Combine(folder, KeyMaker.FreeName(folder));
            string plainLine = KeyMaker.Write(plain, null, "me@pc");
            StringAssert.StartsWith(plainLine, "ssh-ed25519 ");
            StringAssert.EndsWith(plainLine, " me@pc");
            Assert.AreEqual(plainLine + "\n", File.ReadAllText(plain + ".pub"), "the .pub holds the public line");
            StringAssert.StartsWith(File.ReadAllText(plain), "-----BEGIN OPENSSH PRIVATE KEY-----\n");
            Assert.AreEqual(PublicBase64(plainLine), Convert.ToBase64String(new PrivateKeyFile(plain).HostKeyAlgorithms.First().Data), "the key is the one its .pub names");

            Assert.AreEqual("id_ed25519_2", KeyMaker.FreeName(folder), "a taken name moves on");
            string locked = Path.Combine(folder, "id_ed25519_2");
            string lockedLine = KeyMaker.Write(locked, "right horse", "me@pc");
            Assert.AreEqual(PublicBase64(lockedLine), Convert.ToBase64String(new PrivateKeyFile(locked, "right horse").HostKeyAlgorithms.First().Data), "the passphrase opens it");
            Assert.ThrowsExactly<SshPassPhraseNullOrEmptyException>(() => new PrivateKeyFile(locked), "it is encrypted");
            Assert.Throws<Exception>(() => new PrivateKeyFile(locked, "wrong"), "a wrong passphrase does not open it");
            Assert.AreNotEqual(PublicBase64(plainLine), PublicBase64(lockedLine), "two keys differ");

            // OpenSSH itself reads both (Windows ships ssh-keygen).
            string keygen = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
            Assert.IsTrue(File.Exists(keygen), $"no {keygen}");
            Assert.AreEqual(PublicBase64(plainLine), PublicBase64(KeygenPublic(keygen, plain, string.Empty)), "ssh-keygen reads the plain key");
            Assert.AreEqual(PublicBase64(lockedLine), PublicBase64(KeygenPublic(keygen, locked, "right horse")), "ssh-keygen opens the encrypted key");

            // Other ciphers fail in other ways: each must still ask again, and a damaged file must say so.
            _ = KeygenRun(keygen, "-p", "-q", "-Z", "aes256-gcm@openssh.com", "-P", "right horse", "-N", "right horse", "-f", locked);
            Assert.IsTrue(Ssh.App.Session.IsWrongPassphrase(Assert.Throws<Exception>(() => Ssh.App.Session.ReadKey(locked, "wrong"))), "a wrong passphrase on an AES-GCM key asks again");
            string damaged = Path.Combine(folder, "damaged");
            File.WriteAllText(damaged, File.ReadAllText(plain).Remove(60, 40));
            Assert.ThrowsExactly<SshConnectException>(() => Ssh.App.Session.ReadKey(damaged, null), "a damaged key is named, not a crash");

            string before = File.ReadAllText(plain);
            IOException exists = Assert.ThrowsExactly<IOException>(() => KeyMaker.Write(plain, null, "me@pc"));
            Assert.AreEqual("id_ed25519 exists", exists.Message);
            Assert.AreEqual(before, File.ReadAllText(plain), "nothing is written over");
            File.Delete(Path.Combine(folder, "id_ed25519_2"));
            Assert.ThrowsExactly<IOException>(() => KeyMaker.Write(locked, null, "me@pc"), "a .pub alone takes the name too");

            FileSecurity security = new FileInfo(plain).GetAccessControl();
            Assert.IsTrue(security.AreAccessRulesProtected, "nothing is inherited");
            AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            using WindowsIdentity me = WindowsIdentity.GetCurrent();
            Assert.AreEqual(1, rules.Count, "one rule");
            Assert.AreEqual(me.User, ((FileSystemAccessRule)rules[0]!).IdentityReference, "the Windows user's");

            Assert.AreEqual("enter a name", KeyMaker.Refusal("  "));
            Assert.AreEqual("a name, not a path", KeyMaker.Refusal(@"..\id"));
            Assert.AreEqual("a name, not a path", KeyMaker.Refusal("keys/id"));
            Assert.AreEqual("the name ends in .pub", KeyMaker.Refusal("id.pub"));
            Assert.IsNull(KeyMaker.Refusal("work_ed25519"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void The_private_key_is_armored_in_lines_of_70_without_a_string()
    {
        byte[] blob = [.. Enumerable.Range(0, 100).Select(i => (byte)i)];
        string b64 = Convert.ToBase64String(blob); // 136 characters: 70 + 66
        Assert.AreEqual(
            "-----BEGIN OPENSSH PRIVATE KEY-----\n" + b64[..70] + "\n" + b64[70..] + "\n-----END OPENSSH PRIVATE KEY-----\n",
            Encoding.ASCII.GetString(KeyMaker.Armor(blob)),
            "a short last line");
        byte[] even = new byte[105]; // 140 characters: two full lines, no empty one
        string evenB64 = Convert.ToBase64String(even);
        Assert.AreEqual(
            "-----BEGIN OPENSSH PRIVATE KEY-----\n" + evenB64[..70] + "\n" + evenB64[70..] + "\n-----END OPENSSH PRIVATE KEY-----\n",
            Encoding.ASCII.GetString(KeyMaker.Armor(even)),
            "a blob that fills its lines");
    }

    [TestMethod]
    public async Task An_abandoned_new_key_is_not_left_behind()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ssh-keymaker-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "sub", "id_ed25519");
        try
        {
            Assert.IsFalse(await KeyMaker.WriteAsync(path, "right horse", "me@pc", () => false), "a make nobody wants any more says so");
            Assert.IsFalse(File.Exists(path), "no key file after an abandoned make");
            Assert.IsFalse(File.Exists(path + ".pub"), "no .pub after an abandoned make");
            Assert.IsTrue(await KeyMaker.WriteAsync(path, null, "me@pc", () => true), "a wanted make says so");
            Assert.IsTrue(File.Exists(path) && File.Exists(path + ".pub"), "a wanted key and its .pub stay");

            string failed = Path.Combine(folder, "sub", "id_failed");
            Assert.ThrowsExactly<IOException>(
                () => KeyMaker.Write(failed, null, "me@pc", (stream, bytes) =>
                {
                    stream.Write(bytes.AsSpan(0, 10));
                    throw new IOException("disk full");
                }),
                "a failed write says so");
            Assert.IsFalse(File.Exists(failed), "no partial key file after a failed write");
            Assert.IsFalse(File.Exists(failed + ".pub"), "no .pub after a failed write");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string PublicBase64(string line) => line.Split(' ')[1];

    /// <summary><c>ssh-keygen -y</c>: the public line OpenSSH reads from a key file.</summary>
    private static string KeygenPublic(string keygen, string key, string passphrase) =>
        KeygenRun(keygen, "-y", "-P", passphrase, "-f", key);

    private static string KeygenRun(string keygen, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(keygen) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, $"ssh-keygen -y: {error}");
        return output.Trim();
    }
}
