using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The server's OSC 52 is cancelled and everything else reaches the terminal as it came (PLAN.md 6).</summary>
[TestClass]
public sealed class ClipboardGuardTests
{
    private const string E = "\u001b";
    private const string C = "\u0018";
    private const string B = "\a";

    [TestMethod]
    public void An_osc_52_is_cancelled_and_the_rest_passes()
    {
        // Text and every other sequence pass as the same string.
        string[] passing =
        [
            "plain text",
            $"{E}[31mred {E}[0m",
            $"{E}]0;title{B}",
            $"{E}]8;;http://x{E}\\link{E}]8;;{E}\\",
            $"{E}]520;x{B}",
            $"{E}]5;x{B}",
            $"{E}]52{B}",
        ];
        foreach (string text in passing)
        {
            var guard = new ClipboardGuard();
            Assert.AreSame(text, guard.Filter(text, out bool blocked), $"{Shown(text)} passes as it is");
            Assert.IsFalse(blocked, $"{Shown(text)} is not blocked");
        }

        // An OSC 52: CAN in place of its ';', the rest of it dropped up to its end.
        (string Input, string Output, string What)[] cut =
        [
            ($"a{E}]52;c;QUJD{B}b", $"a{E}]52{C}b", "ended by BEL"),
            ($"a{E}]52;c;QUJD{E}\\b", $"a{E}]52{C}b", "ended by ST"),
            ($"{E}]052;c;x{B}", $"{E}]052{C}", "a leading zero is still 52"),
            ($"{E}]5x2;c;x{B}", $"{E}]5x2{C}", "a stray character in the number is ignored, as the control does"),
            ($"{E}\u0000]52;c;x{B}", $"{E}\u0000]52{C}", "a C0 after ESC leaves the escape as it is"),
            ($"{E}]52;c;AAA{E}[31mred", $"{E}]52{C}{E}[31mred", "another escape ends it and passes"),
            ($"{E}]52;c;AA{C}b", $"{E}]52{C}b", "a CAN inside ends it"),
            ($"{E}[1{E}]52;c;x{B}", $"{E}[1{E}]52{C}", "after a colour that was cut off"),
            ($"{E}P1{E}]52;c;x{B}", $"{E}P1{E}]52{C}", "after a device control string that was cut off"),
        ];
        foreach ((string input, string output, string what) in cut)
        {
            var guard = new ClipboardGuard();
            Assert.AreEqual(output, guard.Filter(input, out bool blocked), $"{Shown(input)}: {what}");
            Assert.IsTrue(blocked, $"{Shown(input)} is blocked");
        }

        // Split anywhere: the halves give what the whole gives, and one of them says blocked.
        string whole = $"a{E}]52;c;QUJD{E}\\b{E}]0;t{B}";
        string expected = new ClipboardGuard().Filter(whole, out bool wholeBlocked);
        Assert.AreEqual($"a{E}]52{C}b{E}]0;t{B}", expected, "the whole");
        Assert.IsTrue(wholeBlocked, "the whole is blocked");
        for (int at = 0; at <= whole.Length; at++)
        {
            var guard = new ClipboardGuard();
            string first = guard.Filter(whole[..at], out bool firstBlocked);
            string second = guard.Filter(whole[at..], out bool secondBlocked);
            Assert.AreEqual(expected, first + second, $"split at {at}");
            Assert.IsTrue(firstBlocked ^ secondBlocked, $"split at {at}: blocked in exactly one half");
        }

        // After a blocked sequence the next plain chunk is the same instance.
        var after = new ClipboardGuard();
        _ = after.Filter($"{E}]52;c;x{B}", out _);
        string next = "next chunk";
        Assert.AreSame(next, after.Filter(next, out bool nextBlocked), "a plain chunk after it passes as it is");
        Assert.IsFalse(nextBlocked, "and is not blocked");

        // Reset in the middle of a blocked sequence: the next chunk passes.
        var reset = new ClipboardGuard();
        Assert.AreEqual($"{E}]52{C}", reset.Filter($"{E}]52;c;QUJ", out _), "the sequence is cut");
        reset.Reset();
        string fresh = "D== a new connection";
        Assert.AreSame(fresh, reset.Filter(fresh, out bool freshBlocked), "after Reset the next chunk passes");
        Assert.IsFalse(freshBlocked, "and is not blocked");

        // The bridge: the server may set the clipboard by default; with the
        // setting off the sequence is cancelled and said so, and a new
        // connection starts the guard over.
        var bridge = new TerminalBridge();
        var shown = new List<string>();
        int blockedEvents = 0;
        ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).TerminalOutput += (_, e) => shown.Add(e.Data);
        bridge.ClipboardBlocked += () => blockedEvents++;
        Assert.IsTrue(bridge.ServerSetsClipboard, "the server may set the clipboard by default");
        Assert.IsTrue(new AppSettings().ServerSetsClipboard, "and so says the setting's default");
        string allowed = $"{E}]52;c;QUJD{B}";
        bridge.Output(System.Text.Encoding.UTF8.GetBytes(allowed));
        Assert.AreEqual(allowed, string.Concat(shown), "by default the sequence reaches the control whole");
        Assert.AreEqual(0, blockedEvents, "and nothing is blocked");

        shown.Clear();
        bridge.ServerSetsClipboard = false;
        bridge.Output(System.Text.Encoding.UTF8.GetBytes($"a{E}]52;c;QUJ"));
        Assert.AreEqual($"a{E}]52{C}", string.Concat(shown), "with the setting off the bridge shows the cancelled sequence");
        Assert.AreEqual(1, blockedEvents, "and says it was blocked");
        bridge.Output(System.Text.Encoding.UTF8.GetBytes("D=="));
        Assert.AreEqual($"a{E}]52{C}", string.Concat(shown), "the rest of it is dropped, and nothing is shown for an empty chunk");

        shown.Clear();
        bridge.Shell = new Session();
        bridge.Output(System.Text.Encoding.UTF8.GetBytes("login banner"));
        Assert.AreEqual("login banner", string.Concat(shown), "a new connection's first lines are not swallowed");
    }

    /// <summary>
    /// A macro would replay an OSC 52 inside the control, behind the guard, so its
    /// definition and its call are cancelled; a C1 control never splits a sequence
    /// the control reads whole (PLAN.md 6).
    /// </summary>
    [TestMethod]
    public void A_macro_cannot_hide_an_osc_52()
    {
        (string Input, string Output, bool Blocked, string What)[] cut =
        [
            ($"a{E}P1;0;1!z1B5D35323B{E}\\b", $"a{E}P1;0;1!{C}b", false, "a macro's definition"),
            ($"{E}P!zx{E}\\", $"{E}P!{C}", false, "a definition without parameters"),
            ($"a{E}[1*zb", $"a{E}[1*{C}b", false, "a macro's call"),
            ($"{E}[*z", $"{E}[*{C}", false, "a call without a parameter"),
            ($"{E}]5\u009c2;c;QUJD{B}b", $"{E}]52{C}b", true, "a C1 control inside the number"),
            ($"{E}P1\u0084!zx{E}\\b", $"{E}P1!{C}b", false, "a C1 control inside a definition"),
            ($"a\u009d52;c;QUJD\u009cb", "a52;c;QUJDb", false, "a C1 OSC is text"),
        ];
        foreach ((string input, string output, bool blocks, string what) in cut)
        {
            Assert.AreEqual(output, new ClipboardGuard().Filter(input, out bool blocked), $"{Shown(input)}: {what}");
            Assert.AreEqual(blocks, blocked, $"{Shown(input)}: {what}, blocked");
            for (int at = 0; at <= input.Length; at++)
            {
                var guard = new ClipboardGuard();
                string halves = guard.Filter(input[..at], out _) + guard.Filter(input[at..], out _);
                Assert.AreEqual(output, halves, $"{Shown(input)} split at {at}");
            }
        }

        // Sequences that share a letter or an intermediate with them pass.
        foreach (string text in new[] { $"{E}P$qm{E}\\", $"{E}Pq#0;2;0;0;0{E}\\", $"{E}[2*x", $"{E}[1;1;2;2$z", $"{E}[!p", $"{E}[?2026h", "a*z !z höger 漢" })
        {
            Assert.AreSame(text, new ClipboardGuard().Filter(text, out _), $"{Shown(text)} passes as it is");
        }
    }

    private static string Shown(string text) =>
        text.Replace(E, "ESC", StringComparison.Ordinal).Replace(C, "CAN", StringComparison.Ordinal).Replace(B, "BEL", StringComparison.Ordinal);
}
