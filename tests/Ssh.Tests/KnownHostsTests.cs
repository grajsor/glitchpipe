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

    /// <summary>
    /// The entries PuTTY writes for these keys, both from its own <c>test/cryptsuite.py</c> (<c>testKeyMethods</c>). In the
    /// second row the last digit of x is another, so that x is even where the key says odd.
    /// </summary>
    [TestMethod]
    [DataRow("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAIM7jupzef6CD0ps2JYxJp9IlwY49oorOseV5z5JFDFKn",
        "0xf4d6e7f6f4479c23f0764ef43cea1711dbfe02aa2b5a32ff925c7c1fbf0f0db,0x27520c4592cf79e5b1ce8aa23d8ec125d2a7498c25369bd283a07fde9cbae3ce", true)]
    [DataRow("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAIM7jupzef6CD0ps2JYxJp9IlwY49oorOseV5z5JFDFKn",
        "0xf4d6e7f6f4479c23f0764ef43cea1711dbfe02aa2b5a32ff925c7c1fbf0f0da,0x27520c4592cf79e5b1ce8aa23d8ec125d2a7498c25369bd283a07fde9cbae3ce", false)]
    [DataRow("ecdsa-sha2-nistp256", "AAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlzdHAyNTYAAABBBHkYQ0sQoq5LbJI1VMWhw3bV43TSYi3WVpqIgKcBKK91TcFFlAMZgceOHQ0xAFYcSczIttLvFu+xkcLXrRd4N7Q=",
        "nistp256,0x7918434b10a2ae4b6c923554c5a1c376d5e374d2622dd6569a8880a70128af75,0x4dc14594031981c78e1d0d3100561c49ccc8b6d2ef16efb191c2d7ad177837b4", true)]
    [DataRow("ssh-rsa", "AAAAB3NzaC1yc2EAAAABJQAAAGEA2ChX9+mQD/NULFkBrxLDI8d1PHgrInC2u11U4Grqu4oVzKvnFROo6DZeCu6sKhFJE5CnIL7evAthQ9hkXVHDhQ7xGVauzqyHGdIU4/pHRScAYWBv/PZOlNMrSoP/PP91",
        "0x25,0xd82857f7e9900ff3542c5901af12c323c7753c782b2270b6bb5d54e06aeabb8a15ccabe71513a8e8365e0aeeac2a11491390a720bedebc0b6143d8645d51c3850ef11956aeceac8719d214e3fa4745270061606ffcf64e94d32b4a83ff3cff75", true)]
    public void Only_the_key_putty_wrote_down_is_the_same(string type, string key, string entry, bool same) =>
        Assert.AreEqual(same, PuttyHostKeys.IsSame(type, entry, Convert.FromBase64String(key)));

    [TestMethod]
    public void Replace_on_a_non_ascii_host_drops_the_old_key_and_keeps_other_bytes()
    {
        byte[] old = [.. Enumerable.Range(0, 51).Select(i => (byte)i)];
        byte[] fresh = [.. Enumerable.Range(1, 51).Select(i => (byte)i)];
        byte[] comment = [(byte)'#', (byte)' ', (byte)'c', (byte)'a', (byte)'f', 0xE9, (byte)'\n'];
        string path = Write(string.Empty);
        File.WriteAllBytes(path, [.. comment, .. Encoding.UTF8.GetBytes($"bjärn.lan ssh-ed25519 {Convert.ToBase64String(old)}\n")]);

        var hosts = new KnownHosts(path);
        hosts.Replace("bjärn.lan", 22, "ssh-ed25519", fresh);

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("bjärn.lan", 22, "ssh-ed25519", fresh).State, "the new key");
        Assert.AreNotEqual(KnownHostsState.Known, hosts.Check("bjärn.lan", 22, "ssh-ed25519", old).State, "the old key is no longer trusted");
        CollectionAssert.AreEqual(comment, File.ReadAllBytes(path)[..comment.Length], "a line that is not UTF-8 stays byte for byte");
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
    public void Repeated_checks_parse_the_file_once()
    {
        byte[] blob = Blob(1, 2, 3, 4);
        string path = Write($"example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n");
        var hosts = new KnownHosts(path);
        try
        {
            for (int i = 0; i < 100; i++)
            {
                Assert.AreEqual(KnownHostsState.Known, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
            }

            Assert.AreEqual(1, hosts.ParseCount, "the unchanged file is parsed once");

            KnownHosts shared = KnownHosts.For(path);
            Assert.AreSame(shared, KnownHosts.For(path.ToUpperInvariant()), "one instance per file, whatever the case");
            Assert.AreEqual(KnownHostsState.Known, shared.Check("example.com", 22, "ssh-ed25519", blob).State);
            Assert.AreEqual(KnownHostsState.Known, KnownHosts.For(path).Check("example.com", 22, "ssh-ed25519", blob).State);
            Assert.AreEqual(1, shared.ParseCount, "two checks through the shared instance parse the file once");
        }
        finally
        {
            KnownHosts.Forget(path); // the cache never evicts (vetting M-24)
        }
    }

    [TestMethod]
    public void A_line_appended_elsewhere_is_seen_by_the_next_check()
    {
        byte[] blob = Blob(9, 8, 7);
        string path = Write(string.Empty);
        var writer = new KnownHosts(path);
        var reader = new KnownHosts(path);
        Assert.AreEqual(KnownHostsState.Unknown, reader.Check("new.example", 22, "ssh-ed25519", blob).State);

        writer.Append("new.example", 22, "ssh-ed25519", blob);
        Assert.AreEqual(KnownHostsState.Known, reader.Check("new.example", 22, "ssh-ed25519", blob).State);

        byte[] other = Blob(7, 7, 7);
        File.AppendAllText(path, $"# a comment\nnew.example,keep.example ssh-rsa {Convert.ToBase64String(other)}\n@revoked new.example ssh-dss {Convert.ToBase64String(other)}\n");
        Assert.AreEqual(1, writer.Remove("new.example", 22, "ssh-ed25519"), "one ed25519 entry removed");
        Assert.AreEqual(KnownHostsState.Unknown, reader.Check("new.example", 22, "ssh-ed25519", blob).State, "the removed key is unknown again");
        Assert.AreEqual(KnownHostsState.Known, reader.Check("keep.example", 22, "ssh-rsa", other).State, "a shared line keeps its other host");
        StringAssert.Contains(File.ReadAllText(path), "# a comment", "comments stay");
        StringAssert.Contains(File.ReadAllText(path), "@revoked new.example", "revoked lines stay");

        writer.Replace("new.example", 22, "ssh-rsa", blob);
        Assert.AreEqual(KnownHostsState.Known, reader.Check("new.example", 22, "ssh-rsa", blob).State, "the replaced key is known");
        Assert.AreEqual(KnownHostsState.Known, reader.Check("keep.example", 22, "ssh-rsa", other).State, "and the other host's still is");

        // A key trusted through a pattern goes for the replaced host alone.
        File.AppendAllText(path, $"*.lan ssh-rsa {Convert.ToBase64String(other)}\n");
        writer.Replace("db.lan", 22, "ssh-rsa", blob);
        Assert.AreEqual(KnownHostsState.Changed, reader.Check("db.lan", 22, "ssh-rsa", other).State, "the pattern's key is no longer the replaced host's");
        Assert.AreEqual(KnownHostsState.Known, reader.Check("db.lan", 22, "ssh-rsa", blob).State, "the new one is");
        Assert.AreEqual(KnownHostsState.Known, reader.Check("web.lan", 22, "ssh-rsa", other).State, "and the pattern's other hosts keep theirs");

        // The other host may stand there hashed, and a damaged line is no entry of anybody's.
        string others = "damaged line\r\n" + HashedName("stay.example") + " ssh-ed25519 " + Convert.ToBase64String(blob) + "\r\nstay.example ssh-rsa " + Convert.ToBase64String(other);
        File.WriteAllText(path, "\uFEFF# crlf\r\nold.example ssh-ed25519 " + Convert.ToBase64String(blob) + "\r\n" + others);
        Assert.AreEqual(1, writer.Remove("old.example", 22), "the CRLF line goes");
        using (var keeping = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false))
        {
            Assert.AreEqual("\uFEFF# crlf\r\n" + others, keeping.ReadToEnd(), "the other lines keep their bytes: the BOM, CRLF, no final newline");
        }

        File.WriteAllText(path, "\uFEFFold.example ssh-ed25519 " + Convert.ToBase64String(blob) + "\nstay.example ssh-rsa " + Convert.ToBase64String(other) + "\n");
        Assert.AreEqual(1, writer.Remove("old.example", 22), "a first line after a BOM is an entry too");
        using (var afterBom = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false))
        {
            Assert.AreEqual("\uFEFFstay.example ssh-rsa " + Convert.ToBase64String(other) + "\n", afterBom.ReadToEnd(), "the BOM stays when its line goes");
        }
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
        var hosts = new KnownHosts(Write($"{HashedName("hashed.example.com")} ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("hashed.example.com", 22, "ssh-ed25519", blob).State);
        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("nope.example.com", 22, "ssh-ed25519", blob).State);
    }

    /// <summary>A host's name as OpenSSH's HashKnownHosts writes it.</summary>
    private static string HashedName(string host)
    {
        byte[] salt = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
#pragma warning disable CA5350 // the OpenSSH |1| format is HMAC-SHA1 by definition
        byte[] hash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(host));
#pragma warning restore CA5350
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)}";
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
        var hosts = new KnownHosts(Write($"@revoked Example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n")); // whatever the case it is written in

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
    public void Revoked_marker_accepts_a_run_of_whitespace()
    {
        byte[] blob = Blob(6, 6, 9);
        var hosts = new KnownHosts(Write($"@revoked\t \texample.com ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Revoked, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void A_line_that_only_starts_with_revoked_is_not_a_marker()
    {
        byte[] blob = Blob(7, 7, 1);
        var hosts = new KnownHosts(Write($"@revokedx example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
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
    public async Task Parallel_appends_write_one_line()
    {
        string path = Path.Combine(_directory, "known_hosts");
        byte[] blob = Blob(8, 8, 9);

        await Task.WhenAll(
            Task.Run(() => new KnownHosts(path).Append("example.com", 22, "ssh-ed25519", blob)),
            Task.Run(() => new KnownHosts(path).Append("example.com", 22, "ssh-ed25519", blob)));

        Assert.AreEqual(1, File.ReadAllLines(path).Length);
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
    public void Revoked_wildcard_entry_revokes_the_key_for_every_host()
    {
        byte[] blob = Blob(6, 6, 6);
        string file =
            $"example.com ssh-ed25519 {Convert.ToBase64String(blob)}\n" +
            $"@revoked * ssh-ed25519 {Convert.ToBase64String(blob)}\n";
        var hosts = new KnownHosts(Write(file));

        Assert.AreEqual(KnownHostsState.Revoked, hosts.Check("example.com", 22, "ssh-ed25519", blob).State);
        Assert.AreEqual(KnownHostsState.Revoked, hosts.Check("other.net", 2222, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Wildcard_and_negated_patterns_follow_openssh()
    {
        byte[] blob = Blob(4, 4, 4);
        var hosts = new KnownHosts(Write($"*.corp.example,!bad.corp.example ssh-ed25519 {Convert.ToBase64String(blob)}\n"));

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("db.corp.example", 22, "ssh-ed25519", blob).State);
        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("bad.corp.example", 22, "ssh-ed25519", blob).State);
        Assert.AreEqual(KnownHostsState.Unknown, hosts.Check("corp.example", 22, "ssh-ed25519", blob).State);
    }

    [TestMethod]
    public void Host_names_are_matched_and_appended_lowercase()
    {
        byte[] blob = Blob(3, 1, 4);
        string path = Write($"nas.example ssh-ed25519 {Convert.ToBase64String(blob)}\n");
        var hosts = new KnownHosts(path);

        Assert.AreEqual(KnownHostsState.Known, hosts.Check("NAS.Example", 22, "ssh-ed25519", blob).State);

        hosts.Append("Other.Example", 2222, "ssh-ed25519", blob);
        StringAssert.Contains(File.ReadAllText(path), "[other.example]:2222 ssh-ed25519 ");
    }

    [TestMethod]
    [DataRow("NAS.Example", 22, "nas.example")]
    [DataRow("NAS.Example", 2222, "[nas.example]:2222")]
    [DataRow("FE80:0:0::1", 22, "fe80::1")]
    [DataRow("FE80::1%Eth0", 22, "fe80::1%Eth0")]
    [DataRow("fe80:0::1%eth0", 2222, "[fe80::1%eth0]:2222")]
    [DataRow("10.0.0.5", 22, "10.0.0.5")]
    public void Lookup_names_follow_ssh_names_lowercased_addresses_canonical(string host, int port, string expected)
    {
        Assert.AreEqual(expected, KnownHosts.LookupName(host, port));
    }

    [TestMethod]
    public void Known_types_lists_normalized_types_for_the_host_only()
    {
        string file =
            $"nas ssh-rsa {Convert.ToBase64String(Blob(1))}\n" +
            $"nas ecdsa-sha2-nistp256 {Convert.ToBase64String(Blob(2))}\n" +
            $"other ssh-ed25519 {Convert.ToBase64String(Blob(3))}\n" +
            $"@revoked nas ssh-ed25519 {Convert.ToBase64String(Blob(4))}\n";
        var hosts = new KnownHosts(Write(file));

        Assert.AreEqual(
            "ecdsa-sha2-nistp256,ssh-rsa",
            string.Join(',', hosts.KnownTypes("nas", 22).Order(StringComparer.Ordinal)));
        Assert.AreEqual(0, hosts.KnownTypes("nas", 2222).Count);
    }

    [TestMethod]
    [DataRow("user@a,b")]
    [DataRow("user@host name")]
    [DataRow("user@*.example")]
    [DataRow("user@host#x")]
    [DataRow("user@[a b]:22")]
    [DataRow("user@host:")]
    [DataRow("user@[nas]:")]
    [DataRow("user@host:22:33")]
    public void Targets_whose_host_would_corrupt_known_hosts_are_rejected(string target)
    {
        Assert.ThrowsExactly<SshConnectException>(() => Session.ParseTarget(target));
    }

    [TestMethod]
    [DataRow("me@nas", "me", "nas", 22)]
    [DataRow("me@nas:2222", "me", "nas", 2222)]
    [DataRow("me@[fe80::1%eth0]:22", "me", "fe80::1%eth0", 22)]
    [DataRow("me@fe80::1", "me", "fe80::1", 22)]
    [DataRow("me@[::1]:2222", "me", "::1", 2222)]
    [DataRow("first.last@host-1.example.com", "first.last", "host-1.example.com", 22)]
    public void Ordinary_targets_still_parse(string target, string user, string host, int port)
    {
        Assert.AreEqual((user, host, port), Session.ParseTarget(target));
    }

    [TestMethod]
    public void Fingerprint_is_openssh_style_sha256()
    {
        string fingerprint = KnownHosts.Fingerprint(Blob(1, 2, 3));

        StringAssert.StartsWith(fingerprint, "SHA256:");
        Assert.IsFalse(fingerprint.EndsWith('='), "OpenSSH fingerprints are not padded");
    }
}
