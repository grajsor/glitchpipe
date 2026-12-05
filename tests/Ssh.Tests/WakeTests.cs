using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The wake MAC, the magic packet and the wake program's arguments (PLAN.md 3.14).</summary>
[TestClass]
public sealed class WakeTests
{
    [TestMethod]
    public void The_magic_packet_and_the_wake_arguments()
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
            Wake.ProgramArguments("9C-6B-00-86-08-9E", "192.168.0.9", 3389),
            "the wake program's arguments");

        // A MAC typed wrong in an unsaved form ends the attempt with a message, not an exception.
        Assert.AreEqual(
            "wake MAC is not a MAC address (aa:bb:cc:dd:ee:ff)",
            Wake.SendAsync("9c:6b:00", "192.168.0.9", 3389, CancellationToken.None).GetAwaiter().GetResult(),
            "a bad MAC is a message");
    }
}
