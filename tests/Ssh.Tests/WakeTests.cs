using System.Diagnostics;
using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The wake MAC, the magic packet and the wake program's arguments (PLAN.md 3.14).</summary>
[TestClass]
public sealed class WakeTests
{
    [TestMethod]
    public async Task The_magic_packet_and_the_wake_arguments()
    {
        Assert.IsTrue(Wake.TryParseMac("9C-6B-00-86-08-9E", out string dashed), dashed);
        Assert.AreEqual("9c:6b:00:86:08:9e", dashed, "dashes are canonicalised");
        Assert.IsTrue(Wake.TryParseMac("9c6b0086089e", out string bare), bare);
        Assert.AreEqual("9c:6b:00:86:08:9e", bare, "no separators is canonicalised");
        Assert.IsTrue(Wake.TryParseMac("9c:6b:00:86:08:9e", out string colons), colons);
        Assert.AreEqual("9c:6b:00:86:08:9e", colons, "colons are canonicalised");

        Assert.IsFalse(Wake.TryParseMac("9c:6b:00:86:08", out _), "five pairs are not a MAC");
        Assert.IsFalse(Wake.TryParseMac("zz:6b:00:86:08:9e", out _), "non-hex digits are not a MAC");
        Assert.IsFalse(Wake.TryParseMac(string.Empty, out _), "empty is not a MAC");

        byte[] packet = Wake.MagicPacket("9c:6b:00:86:08:9e");
        Assert.AreEqual(102, packet.Length, "six 0xFF bytes and sixteen MAC repeats");
        for (int i = 0; i < 6; i++)
        {
            Assert.AreEqual(0xFF, packet[i], $"byte {i} is 0xFF");
        }

        byte[] mac = [0x9c, 0x6b, 0x00, 0x86, 0x08, 0x9e];
        CollectionAssert.AreEqual(mac, packet[6..12], "the first repeat is the MAC");
        CollectionAssert.AreEqual(mac, packet[96..102], "the last repeat is the MAC");

        Assert.AreEqual(
            "-mac 9c:6b:00:86:08:9e -check-host 192.168.0.9 -check-port 3389 -skip-check",
            Wake.ProgramArguments(@"C:\wake.exe", "9C-6B-00-86-08-9E", "192.168.0.9", 3389),
            "the wake program's arguments");

        // A MAC typed wrong in an unsaved form ends the attempt with a message, not an exception.
        Assert.AreEqual(
            "wake MAC is not a MAC address (aa:bb:cc:dd:ee:ff)",
            Wake.SendAsync("9c:6b:00", "192.168.0.9", 3389, CancellationToken.None).GetAwaiter().GetResult(),
            "a bad MAC is a message");

        // A cancel during the port wait is a cancel, not "the host answered"
        // (vetting A-3). The port is one nothing listens on, so the only way
        // the wait can end without an exception is the bug: the cancelled
        // probe's null is read as an answer.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var started = Stopwatch.StartNew();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => Wake.WaitForPortAsync("127.0.0.1", 1, 30, cancelled.Token),
            "a cancelled wake wait is a cancel, not an answer");
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(2), "a cancelled wake wait ends at once");
    }

    [TestMethod]
    [DataRow("nas_1.lan", "wake.cmd", true)]
    [DataRow("fe80::1%12", "wake.cmd", true)]
    [DataRow("sørver.例え", "wake.cmd", true)]
    [DataRow("نامه\u200cای.lan", "wake.cmd", true)]
    [DataRow("ශ්\u200dරී.lan", "wake.cmd", true)]
    [DataRow("paral\u00b7lel.cat", "wake.cmd", true)]
    [DataRow("nas+1", "wake.exe", false)]
    [DataRow("%OS%", "wake.cmd", false)]
    [DataRow("%OS%", "wake.BAT", false)]
    [DataRow("nas&ver", "wake.cmd", false)]
    [DataRow("nas^ver", "wake.exe", false)]
    [DataRow("nas ver", "wake.exe", false)]
    [DataRow("-skip-check", "wake.exe", false)]
    public void The_wake_program_is_given_only_a_host_name(string host, string program, bool given) =>
        Assert.AreEqual(given, Wake.ProgramArguments(program, "9c:6b:00:86:08:9e", host, 22) is not null, $"{program} {host}");

    [TestMethod]
    public async Task The_packet_goes_to_every_networks_broadcast_address()
    {
        static (IPAddress, IPAddress) A(string address, string mask) => (IPAddress.Parse(address), IPAddress.Parse(mask));
        var targets = Wake.BroadcastTargets(
        [
            A("192.168.1.20", "255.255.255.0"),
            A("10.8.0.6", "255.255.0.0"),
            A("192.0.2.9", "255.255.255.252"),
            A("127.0.0.1", "255.0.0.0"),          // loopback: skipped
            A("192.0.2.1", "255.255.255.255"),    // one address: skipped
            A("192.0.2.4", "255.255.255.254"),    // a /31 has no broadcast: skipped
            A("192.168.1.20", "255.255.255.0"),   // the same network twice: once
        ]);
        string[] expected = [
            "192.168.1.20>192.168.1.255",
            "10.8.0.6>10.8.255.255",
            "192.0.2.9>192.0.2.11",
        ];
        CollectionAssert.AreEqual(
            expected,
            targets.Select(t => $"{t.Local}>{t.Broadcast}").ToArray());
        Assert.AreEqual(0, Wake.BroadcastTargets([]).Count, "no adapter, no target");

        // An address this PC does not have (TEST-NET-1) is a refusal, not a crash (vetting A-5/D-7).
        string? failure = await Wake.SendToAsync(
            [1, 2, 3],
            IPAddress.Parse("192.0.2.1"),
            IPAddress.Parse("192.0.2.255"),
            CancellationToken.None);
        StringAssert.StartsWith(failure, "wake packet not sent: ", "an address this PC does not have is a refusal, not a crash");
    }
}
