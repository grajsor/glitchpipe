using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class SshNetPatchTests
{
    [TestMethod]
    public void Forwarded_reads_are_bounded()
    {
        Assert.AreEqual(32 * 1024, MaxReadSize());
        Assert.AreEqual(32 * 1024, Renci.SshNet.ChannelLimits.ReadSize(uint.MaxValue));
        Assert.AreEqual(16 * 1024, Renci.SshNet.ChannelLimits.ReadSize(16 * 1024));
    }

    private static int MaxReadSize() => Renci.SshNet.ChannelLimits.MaxReadSize;

    [TestMethod]
    public void Refused_channels_send_the_open_failure()
    {
        string patch = File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "external", "sshnet", "fkshh.patch"));
        int start = patch.IndexOf("class ChannelStreamForwarding", StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, "the patch has no ChannelStreamForwarding");
        int end = patch.IndexOf("\ndiff --git ", start + 1, StringComparison.Ordinal);
        string section = end < 0 ? patch[start..] : patch[start..end];
        StringAssert.Contains(section, "Session.SendMessage(new ChannelOpenFailureMessage");
        Assert.IsFalse(
            section.Contains("            SendMessage(new ChannelOpenFailureMessage", StringComparison.Ordinal),
            "the channel is not open yet, so the inherited SendMessage would drop the refusal");

        // The server is not trusted to wait: a channel it opens before it accepted the forwarding is refused.
        // OpenSSH never does it, so only the condition itself can be looked at.
        string[] added = [.. patch.Split('\n').Where(line => line.StartsWith('+')).Select(line => line[1..].Trim()).Where(line => line.Length > 0)];
        int bind = Array.IndexOf(added, "channel.Bind(open);");
        Assert.IsTrue(bind >= 2, "the patch binds no channel to its stream");
        Assert.AreEqual(bind, Array.LastIndexOf(added, "channel.Bind(open);"), "a channel is bound in one place");
        Assert.AreEqual("if (gate.IsOpen) {", string.Join(' ', added[(bind - 2)..bind]), "only behind the open gate");
        Assert.AreEqual("} else { channel.Refuse(ChannelOpenFailureMessage.AdministrativelyProhibited);", string.Join(' ', added[(bind + 1)..(bind + 5)]), "and refused otherwise");
    }

    [TestMethod]
    public void No_channel_reads_into_a_server_sized_buffer()
    {
        string patch = File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "external", "sshnet", "fkshh.patch"));
        string[] files =
        [
            "Channels/ChannelStreamForwarding.cs",
            "Channels/ChannelDirectTcpip.cs",
            "Channels/ChannelForwardedTcpip.cs",
        ];
        foreach (string file in files)
        {
            int start = patch.IndexOf($"diff --git a/src/Renci.SshNet/{file} ", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, $"the patch has no section for {file}");
            int end = patch.IndexOf("\ndiff --git ", start + 1, StringComparison.Ordinal);
            string section = end < 0 ? patch[start..] : patch[start..end];
            string[] lines = section.Split('\n');
            Assert.IsFalse(
                lines.Any(line => line.StartsWith('+') &&
                    !line.StartsWith("+++", StringComparison.Ordinal) &&
                    line.Contains("new byte[RemotePacketSize]", StringComparison.Ordinal)),
                $"{file} still reads into a buffer the server sized");
            if (!file.EndsWith("ChannelStreamForwarding.cs", StringComparison.Ordinal))
            {
                Assert.IsTrue(
                    lines.Any(line => line.StartsWith('-') &&
                        !line.StartsWith("---", StringComparison.Ordinal) &&
                        line.Contains("new byte[RemotePacketSize]", StringComparison.Ordinal)),
                    $"{file}: the server-sized upstream buffer is not removed");
            }
        }
    }
}
