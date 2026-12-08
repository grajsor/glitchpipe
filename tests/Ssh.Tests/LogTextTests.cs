using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class LogTextTests
{
    [TestMethod]
    public void Logs_are_plain_text_with_optional_timestamps()
    {
        var log = new LogText(() => new DateTime(2026, 12, 8, 10, 0, 0));
        Assert.AreEqual("ared b\n", log.Write("a\u001b[31mred\u001b[0m b\r\n"), "colours and CR go");
        Assert.AreEqual("x\n", log.Write("\u001b]0;title\u0007x\n"), "a title is not logged");
        Assert.AreEqual(
            "link\n",
            log.Write("\u001b]8;;http://x\u001b\\link\u001b]8;;\u001b\\\n"),
            "a link's target is not logged");
        Assert.AreEqual("vim\n", log.Write("\u001b[?1049hvim\u001bPqdata\u001b\\\n"), "modes and DCS go");
        Assert.AreEqual("tab\there\n", log.Write("tab\there\u0007\u0008\n"), "tab stays; bell and backspace go");
        Assert.AreEqual(string.Empty, log.Write("\u001b["), "a split sequence keeps its state");
        Assert.AreEqual("green\n", log.Write("32mgreen\n"), "a split sequence");
        Assert.AreEqual("漢字\n", log.Write("漢字\n"), "text stays as it is");
        Assert.AreEqual("abcd\n", log.Write("a\u001b(Bb\u001b)0c\u001b#8d\n"), "charset and line escapes go whole");
        Assert.AreEqual(string.Empty, log.Write("\u001b("), "a split three-byte escape keeps its state");
        Assert.AreEqual("e\n", log.Write("Be\n"), "its final byte is not text");

        var clock = new DateTime(2026, 12, 8, 10, 0, 0);
        var timestamped = new LogText(() => clock, timestamps: true);
        string first = timestamped.Write("one\ntwo");
        clock = clock.AddSeconds(1);
        string second = timestamped.Write("\nthree\n");
        Assert.AreEqual(
            "[2026-12-08 10:00:00] one\n[2026-12-08 10:00:00] two\n" +
            "[2026-12-08 10:00:01] three\n",
            first + second,
            "timestamps at line starts");
    }
}
