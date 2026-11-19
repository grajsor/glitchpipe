using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class TerminalBridgeTests
{
    [TestMethod]
    public void Mouse_and_paste_modes_follow_decset_and_decrst()
    {
        var modes = new VtModes();
        modes.Feed("\u001b[?1000;1006h");
        Assert.AreEqual(MouseTracking.Normal, modes.Mouse);
        Assert.IsTrue(modes.SgrMouse);

        modes.Feed("\u001b[?1002h\u001b[?2004h");
        Assert.AreEqual(MouseTracking.ButtonEvent, modes.Mouse);
        Assert.IsTrue(modes.BracketedPaste);

        // Turning off a mode that is not the active one changes nothing.
        modes.Feed("\u001b[?1000l");
        Assert.AreEqual(MouseTracking.ButtonEvent, modes.Mouse);

        modes.Feed("\u001b[?1002l\u001b[?1006l\u001b[?2004l");
        Assert.AreEqual(MouseTracking.None, modes.Mouse);
        Assert.IsFalse(modes.SgrMouse);
        Assert.IsFalse(modes.BracketedPaste);
    }

    [TestMethod]
    public void Switching_from_one_mouse_mode_to_another()
    {
        var modes = new VtModes();
        modes.Feed("\u001b[?1000h");
        modes.Feed("\u001b[H\u001b[2J\u001b[3J\u001b[?1000l\u001b[?1002h");
        Assert.AreEqual(MouseTracking.ButtonEvent, modes.Mouse);
        modes.Feed("\u001b[?1002l\u001b[?1003h");
        Assert.AreEqual(MouseTracking.AnyEvent, modes.Mouse);
    }

    [TestMethod]
    public void A_sequence_split_across_output_chunks_still_counts()
    {
        var modes = new VtModes();
        foreach (string piece in new[] { "text\u001b", "[?10", "03;20", "04h more" })
        {
            modes.Feed(piece);
        }

        Assert.AreEqual(MouseTracking.AnyEvent, modes.Mouse);
        Assert.IsTrue(modes.BracketedPaste);
    }

    [TestMethod]
    public void Full_reset_and_unrelated_sequences()
    {
        var modes = new VtModes();
        modes.Feed("\u001b[?1000h\u001b[?2004h");
        modes.Feed("\u001b[38;2;1;2;3m\u001b[1000h"); // not private: not a mode
        Assert.AreEqual(MouseTracking.Normal, modes.Mouse);

        modes.Feed("\u001bc"); // RIS
        Assert.AreEqual(MouseTracking.None, modes.Mouse);
        Assert.IsFalse(modes.BracketedPaste);

        modes.Feed("[?1000h"); // no ESC: plain text
        Assert.AreEqual(MouseTracking.None, modes.Mouse);
    }

    [TestMethod]
    [DataRow(MouseReport.Left, false, false, false, false, "\u001b[<0;11;6M")]
    [DataRow(MouseReport.Left, true, false, false, false, "\u001b[<0;11;6m")]
    [DataRow(MouseReport.Right, false, false, true, true, "\u001b[<26;11;6M")]
    [DataRow(-1, false, true, false, false, "\u001b[<35;11;6M")]
    [DataRow(MouseReport.Left, false, true, false, false, "\u001b[<32;11;6M")]
    [DataRow(MouseReport.WheelDown, false, false, false, false, "\u001b[<65;11;6M")]
    public void Sgr_reports(int button, bool release, bool motion, bool alt, bool control, string expected)
    {
        Assert.AreEqual(expected, MouseReport.Encode(button, release, motion, 10, 5, alt, control, sgr: true));
    }

    [TestMethod]
    public void Legacy_reports_and_their_limits()
    {
        Assert.AreEqual("\u001b[M +&", MouseReport.Encode(MouseReport.Left, false, false, 10, 5, false, false, sgr: false));
        // Release cannot name the button in the legacy encoding: always 3.
        Assert.AreEqual("\u001b[M#+&", MouseReport.Encode(MouseReport.Right, true, false, 10, 5, false, false, sgr: false));
        Assert.IsNull(MouseReport.Encode(MouseReport.Left, false, false, 230, 5, false, false, sgr: false));
        Assert.IsNotNull(MouseReport.Encode(MouseReport.Left, false, false, 230, 5, false, false, sgr: true));
    }

    [TestMethod]
    public void Output_is_decoded_across_split_utf8_and_reaches_the_control()
    {
        var bridge = new TerminalBridge();
        var shown = new List<string>();
        ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).TerminalOutput += (_, e) => shown.Add(e.Data);
        byte[] word = System.Text.Encoding.UTF8.GetBytes("漢\u001b[?2004h");
        bridge.Output(word[..2]);
        bridge.Output(word[2..]);

        Assert.AreEqual("漢\u001b[?2004h", string.Concat(shown));
        Assert.IsTrue(bridge.Modes.BracketedPaste);
    }

    [TestMethod]
    public void Terminal_binaries_are_signed_by_microsoft()
    {
        // The NuGet package is a third-party repackage: what we ship must still
        // be Microsoft's own build.
        // The app is win-x64; this test project keeps the package's runtimes/ layout.
        string folder = Path.GetDirectoryName(typeof(Microsoft.Terminal.Wpf.TerminalControl).Assembly.Location)!;
        string native = new[]
        {
            Path.Combine(folder, "Microsoft.Terminal.Control.dll"),
            Path.Combine(folder, "runtimes", "win-x64", "native", "Microsoft.Terminal.Control.dll"),
        }.First(File.Exists);
        foreach (string file in new[] { native, typeof(Microsoft.Terminal.Wpf.TerminalControl).Assembly.Location })
        {
            var info = new ProcessStartInfo("powershell")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // A PowerShell 7 module path inherited from the test host breaks
            // Windows PowerShell's own Security module.
            _ = info.Environment.Remove("PSModulePath");
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add($"$s = Get-AuthenticodeSignature -LiteralPath '{file}'; [string]$s.Status; $s.SignerCertificate.Subject");
            using Process process = Process.Start(info)!;
            string[] lines = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            process.WaitForExit();
            Assert.AreEqual("Valid", lines.ElementAtOrDefault(0), file);
            StringAssert.StartsWith(lines.ElementAtOrDefault(1) ?? string.Empty, "CN=Microsoft Corporation,", file);
        }
    }
}
