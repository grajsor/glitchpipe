using System.IO;
using Ssh.App;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class KnownHostsTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-knownhosts-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private string Write(string content)
    {
        string path = Path.Combine(_directory, $"known_hosts-{Guid.NewGuid():N}");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static byte[] Blob(params byte[] bytes) => bytes;

    [TestMethod]
    public void Plain_entry_matches_exact_host_and_key()
    {
        byte[] blob = Blob(1, 2, 3, 4);
        var hosts = new KnownHosts(Write($"example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        KnownHostsResult result = hosts.Check("example.com", 22, "ssh-ed25519", blob);

        Assert.AreEqual(KnownHostsState.Known, result.State);
        Assert.AreEqual(KnownHosts.Fingerprint(blob), result.Fingerprint);
    }

    [TestMethod]
    public void Plain_entry_does_not_match_other_host()
    {
        byte[] blob = Blob(1, 2, 3, 4);
        var hosts = new KnownHosts(Write($"example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("other.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Hashed_entry_matches_hmac_sha1()
    {
        byte[] blob = Blob(9, 8, 7);
        byte[] salt = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
#pragma warning disable CA5350 // the OpenSSH |1| format is HMAC-SHA1 by definition
        byte[] hash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes("hashed.example.com"));
#pragma warning restore CA5350
        string line = $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)} ssh-ed25519 {Convert.ToBase64String(blob)}\n";
        var hosts = new KnownHosts(Write(line));

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("hashed.example.com", 22, "ssh-ed25519", blob).State);
        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("nope.example.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Bracketed_port_matches_only_that_port()
    {
        byte[] blob = Blob(5, 6, 7);
        var hosts = new KnownHosts(Write($"[example.com]:2222 ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 2222, "ssh-ed25519", blob).State);
        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Comma_host_list_matches_any_entry()
    {
        byte[] blob = Blob(3, 3, 3);
        var hosts = new KnownHosts(Write($"a.example.com,b.example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("b.example.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Multiple_key_types_for_one_host_each_match()
    {
        byte[] ed = Blob(1, 1, 1);
        byte[] rsa = Blob(2, 2, 2);
        string file = $"""
            example.com ssh-ed25519 {Convert.ToBase64String(ed)}
            example.com ssh-rsa {Convert.ToBase64String(rsa)}
            """;
        var hosts = new KnownHosts(Write(file + "\n"));

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 22, "ssh-ed25519", ed).State);
        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 22, "ssh-rsa", rsa).State);
        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 22, "rsa-sha2-512", rsa).State);
    }

    [TestMethod]
    public void Entry_of_another_key_type_is_unknown_not_changed()
    {
        byte[] ed = Blob(1, 1, 1);
        var hosts = new KnownHosts(Write($"example.com ssh-rsa {Convert.ToBase64String(Blob(2, 2, 2))}\n"));

        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("example.com", 22, "ssh-ed25519", ed).State);
    }

    [TestMethod]
    public void Match_after_a_mismatched_entry_of_the_same_type_is_known()
    {
        byte[] right = Blob(9, 1);
        string file =
            $"example.com ssh-ed25519 {Convert.ToBase64String(Blob(9, 2))}\n" +
            $"example.com ssh-ed25519 {Convert.ToBase64String(right)}\n";
        var hosts = new KnownHosts(Write(file));

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 22, "ssh-ed25519", right).State);
    }

    [TestMethod]
    public void Different_key_for_same_type_is_changed_with_stored_fingerprint()
    {
        byte[] stored = Blob(4, 4, 4);
        var hosts = new KnownHosts(Write($"example.com ssh-ed25519 {Convert.ToBase64String(stored)}\n"));

        KnownHostsResult result = hosts.Check("example.com", 22, "ssh-ed25519", Blob(5, 5, 5));

        Assert.AreEqual(KnownHostsState.Changed, result.State);
        Assert.AreEqual(KnownHosts.Fingerprint(stored), result.Fingerprint);
    }

    [TestMethod]
    public void Revoked_marker_rejects_the_matching_key()
    {
        byte[] blob = Blob(6, 6, 6);
        var hosts = new KnownHosts(Write($"@revoked example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Revoked, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Revoked_marker_beats_an_earlier_known_entry()
    {
        byte[] blob = Blob(6, 6, 6);
        string file =
            $"example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n" +
            $"@revoked example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n";
        var hosts = new KnownHosts(Write(file));

        Assert.AreEqual(KnownHostsState.Revoked, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Cert_authority_marker_is_ignored()
    {
        byte[] blob = Blob(7, 7, 7);
        var hosts = new KnownHosts(Write($"@cert-authority example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Append_uses_plain_name_for_port_22_and_brackets_otherwise()
    {
        string path = Path.Combine(_directory, "known_hosts");
        var hosts = new KnownHosts(path);
        byte[] blob = Blob(8, 8, 8);

        hosts.Append("example.com", 22, "ssh-ed25519", blob);
        hosts.Append("example.com", 2222, "rsa-sha2-512", blob);

        string[] lines = File.ReadAllLines(path);
        Assert.AreEqual(2, lines.Length);
        StringAssert.StartsWith(lines[0], "example.com ssh-ed25519 ");
        StringAssert.StartsWith(lines[1], "[example.com]:2222 ssh-rsa ");
        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 2222, "rsa-sha2-512", blob).State);
    }

    [TestMethod]
    public void Append_round_trip_keeps_existing_content_and_adds_newline()
    {
        string path = Write("# keep me\nexample.com ssh-rsa " + Convert.ToBase64String(Blob(1)) + "\n");
        var hosts = new KnownHosts(path);

        hosts.Append("new.example.com", 22, "ssh-ed25519", Blob(2));

        string text = File.ReadAllText(path);
        StringAssert.Contains(text, "# keep me");
        StringAssert.Contains(text, "\nexample.com ssh-rsa ");
        StringAssert.EndsWith(text, "\n");
        Assert.AreEqual(KnownHostsState.Known, hosts.Check("new.example.com", 22, "ssh-ed25519", Blob(2)).State);
    }

    [TestMethod]
    public void Append_to_file_without_trailing_newline_does_not_glue_entries()
    {
        string path = Write($"example.com ssh-rsa {Convert.ToBase64String(Blob(1))}");
        var hosts = new KnownHosts(path);

        hosts.Append("new.example.com", 22, "ssh-ed25519", Blob(2));

        string[] lines = File.ReadAllLines(path);
        Assert.AreEqual(2, lines.Length);
        Assert.AreEqual(KnownHostsState.Known, hosts.Check("new.example.com", 22, "ssh-ed25519", Blob(2)).State);
    }

    [TestMethod]
    public void Missing_directory_is_created_by_append()
    {
        string path = Path.Combine(_directory, "nested", "dir", "known_hosts");
        var hosts = new KnownHosts(path);

        hosts.Append("example.com", 22, "ssh-ed25519", Blob(3));

        Assert.IsTrue(File.Exists(path));
        Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 22, "ssh-ed25519", Blob(3)).State);
    }

    [TestMethod]
    public void Missing_file_reports_unknown()
    {
        var hosts = new KnownHosts(Path.Combine(_directory, "absent"));

        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("example.com", 22, "ssh-ed25519", Blob(1)).State);
    }

    [TestMethod]
    public void Fingerprint_is_openssh_style_sha256()
    {
        string fingerprint = KnownHosts.Fingerprint(Blob(1, 2, 3));

        StringAssert.StartsWith(fingerprint, "SHA256:");
        Assert.IsFalse(fingerprint.EndsWith('='), "OpenSSH fingerprints are not padded");
    }
}
