using System.IO;
using System.Text.RegularExpressions;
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
    /// Reads the tables of PLAN.md 2.2: a name that is only in AllowList.cs, or only in the plan, fails here.
    /// Never compare with AllowList's own lists alone, which agree with whatever they hold.
    /// </summary>
    [TestMethod]
    public void A_connection_offers_exactly_the_lists_in_the_plan()
    {
        string[] keyExchange = Plan("Key exchange");
        string[] hostKey = Plan("Host key");
        string[] mac = Plan("MAC");
        string[] cipher = Plan("Cipher"); // the order on a CPU with AES instructions; ChaCha20 first otherwise
        if (!System.Runtime.Intrinsics.X86.Aes.IsSupported && !System.Runtime.Intrinsics.Arm.Aes.IsSupported)
        {
            cipher = [.. cipher.OrderByDescending(name => name.StartsWith("chacha20", StringComparison.Ordinal))];
        }

        string[] compression = PlanCell("Compression", older: false).Split(';');
        Assert.HasCount(2, compression, "PLAN.md 2.2: what is always offered; what a connection with compression offers");

        ConnectionInfo info = NewConnectionInfo();
        foreach (string applied in new[] { "applied once", "applied twice" })
        {
            AllowList.Apply(info);

            AreListed(keyExchange, info.KeyExchangeAlgorithms.Keys, $"key exchange, {applied}");
            AreListed(hostKey, info.HostKeyAlgorithms.Keys, $"host key, {applied}");
            AreListed(cipher, info.Encryptions.Keys, $"cipher, {applied}");
            AreListed(mac, info.HmacAlgorithms.Keys, $"MAC, {applied}");
            AreListed(Names(compression[0]), info.CompressionAlgorithms.Keys, $"compression, {applied}");
        }

        ConnectionInfo compressed = NewConnectionInfo();
        AllowList.Apply(compressed, compression: true);
        AreListed(Names(compression[1]), compressed.CompressionAlgorithms.Keys, "compression when asked for");

        // A session that allows older algorithms: behind the ones above, and no other host key.
        ConnectionInfo older = NewConnectionInfo();
        AllowList.Apply(older, older: true);
        AreListed([.. keyExchange, .. Plan("Key exchange", older: true)], older.KeyExchangeAlgorithms.Keys, "key exchange with older");
        AreListed(hostKey, older.HostKeyAlgorithms.Keys, "host key with older");
        AreListed([.. cipher, .. Plan("Cipher", older: true)], older.Encryptions.Keys, "cipher with older");
        AreListed([.. mac, .. Plan("MAC", older: true)], older.HmacAlgorithms.Keys, "MAC with older");

        // The certificates first, then the plain keys, which are the host keys' types.
        string[] certificates = [.. Plan("User key").Where(name => name.Contains("-cert-", StringComparison.Ordinal) && !name.StartsWith("ssh-rsa", StringComparison.Ordinal))];
        AreListed([.. certificates, .. hostKey], AllowList.UserKey, "user key");

        // Whatever the plan says: nothing with SHA-1, MD5 or CBC, and no DSA.
        string[] offered =
        [
            .. older.KeyExchangeAlgorithms.Keys, .. older.HostKeyAlgorithms.Keys, .. older.Encryptions.Keys,
            .. older.HmacAlgorithms.Keys, .. AllowList.UserKey,
        ];
        Assert.IsFalse(
            offered.Any(name => name.StartsWith("ssh-rsa", StringComparison.Ordinal) || name.EndsWith("sha1", StringComparison.Ordinal) ||
                name.Contains("md5", StringComparison.Ordinal) || name.Contains("cbc", StringComparison.Ordinal) || name.Contains("dss", StringComparison.Ordinal)),
            string.Join(", ", offered));
    }

    private static string[] Plan(string kind, bool older = false) => Names(PlanCell(kind, older));

    /// <summary>The second cell of a kind's row in PLAN.md 2.2: of its first table, or of the one for older algorithms.</summary>
    private static string PlanCell(string kind, bool older)
    {
        string plan = File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "PLAN.md"));
        int start = plan.IndexOf("### 2.2 The allow-list", StringComparison.Ordinal);
        Assert.IsGreaterThan(0, start, "PLAN.md has its section 2.2");
        string section = plan[start..plan.IndexOf("\n### ", start, StringComparison.Ordinal)];
        string[] rows = [.. section.Split('\n').Where(line => line.StartsWith($"| {kind} |", StringComparison.Ordinal))];
        Assert.IsGreaterThan(older ? 1 : 0, rows.Length, $"PLAN.md 2.2 has a row for {kind}");
        return rows[older ? 1 : 0].Split('|')[2];
    }

    /// <summary>The names in backticks; <c>nistp256/384/521</c> stands for three.</summary>
    private static string[] Names(string cell) =>
    [
        .. Regex.Matches(cell, "`([^`]+)`").Select(match => match.Groups[1].Value).SelectMany(name =>
            Regex.Match(name, @"^(.*?)(\d+(?:/\d+)+)(.*)$") is { Success: true } several
                ? several.Groups[2].Value.Split('/').Select(number => several.Groups[1].Value + number + several.Groups[3].Value)
                : [name]),
    ];

    private static void AreListed(IEnumerable<string> plan, IEnumerable<string> offered, string kind)
        => Assert.AreEqual(string.Join(", ", plan), string.Join(", ", offered), $"{kind}: not PLAN.md 2.2's list");
}
