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
    }

    [TestMethod]
    public void The_prompted_password_method_asks_during_the_logon()
    {
        string patch = File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "external", "sshnet", "fkshh.patch"));
        int start = patch.IndexOf("class PromptedPasswordAuthenticationMethod", StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, "the patch has no PromptedPasswordAuthenticationMethod");
        int end = patch.IndexOf("\ndiff --git ", start + 1, StringComparison.Ordinal);
        string section = end < 0 ? patch[start..] : patch[start..end];
        StringAssert.Contains(section, "public bool Cancelled");
        StringAssert.Contains(section, "public int Attempts");
        StringAssert.Contains(section, "public bool Accepted\n");
        StringAssert.Contains(patch, "\"version\": \"2026.0.1-fkshh.29\"");
        StringAssert.Contains(patch, "keepalive@openssh.com"); // the round-trip request
        StringAssert.Contains(patch, "LowestRoundTrip"); // its fastest answer
        StringAssert.Contains(patch, "UnreadableMessage = \"the server sent a message that cannot be read\""); // ends the connection, not the app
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
