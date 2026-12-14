using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class TerminalBridgeTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void The_alternate_screen_is_tracked()
    {
        var modes = new VtModes();
        Assert.IsFalse(modes.AlternateScreen);
        modes.Feed("\u001b[?1049h");
        Assert.IsTrue(modes.AlternateScreen, "vim, less, top");
        modes.Feed("\u001b[?1049l");
        Assert.IsFalse(modes.AlternateScreen);
        modes.Feed("\u001b[?47h");
        Assert.IsTrue(modes.AlternateScreen, "the old form");
        modes.Feed("\u001b[?1047l");
        Assert.IsFalse(modes.AlternateScreen);
    }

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

        modes.Feed("\u001b[?1049h");
        Assert.IsTrue(modes.AlternateScreen);

        modes.Feed("\u001bc"); // RIS
        Assert.AreEqual(MouseTracking.None, modes.Mouse);
        Assert.IsFalse(modes.BracketedPaste);
        Assert.IsFalse(modes.AlternateScreen, "RIS leaves the alternate screen");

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
        bridge.Output(word.AsSpan(..2));
        bridge.Output(word.AsSpan(2..));

        Assert.AreEqual("漢\u001b[?2004h", string.Concat(shown));
        Assert.IsTrue(bridge.Modes.BracketedPaste);

        // A connection that ended in the middle of a character: the next one
        // starts with a fresh decoder, not a replacement character (vetting
        // I-8).
        bridge.Output(new byte[] { 0xE6 }.AsSpan());
        bridge.Shell = new Session();
        var after = new List<string>();
        ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).TerminalOutput += (_, e) => after.Add(e.Data);
        bridge.Output("ok"u8);
        Assert.AreEqual("ok", string.Concat(after), "a new connection starts with a fresh decoder");

        // A closed tab's bridge delivers nothing more (vetting I-1/A-6): a
        // delivery already inside the gate finishes, then Detach returns.
        int raised = shown.Count;
        bridge.Detach();
        bridge.Output("after"u8);
        bridge.Show("after");
        Assert.AreEqual(raised, shown.Count, "a detached bridge still reached the terminal");
    }

    [TestMethod]
    public void Modes_are_parsed_like_the_native_control()
    {
        var modes = new VtModes();

        // Numeric parameters are integers: leading zeros are still 2004.
        modes.Feed("\u001b[?02004h");
        Assert.IsTrue(modes.BracketedPaste, "leading zeros");
        modes.Feed("\u001b[?2004l");

        // C0 controls are executed without leaving the current parser state.
        modes.Feed("\u001b\u0007[?2004h");
        Assert.IsTrue(modes.BracketedPaste, "BEL between ESC and [");
        modes.Feed("\u001b[?2004l");
        modes.Feed("\u001b[?20\u0007" + "04h");
        Assert.IsTrue(modes.BracketedPaste, "BEL inside CSI");
        modes.Feed("\u001b[?2004l");
        modes.Feed("\u001b[?20\u007f" + "04h");
        Assert.IsTrue(modes.BracketedPaste, "DEL inside CSI");
        modes.Feed("\u001b[?2004l");
        modes.Feed("\u001b[?20\u009b" + "04h");
        Assert.IsTrue(modes.BracketedPaste, "C1 inside CSI");
        modes.Feed("\u001b[?2004l");

        // C1 controls are output data, not CSI, in Windows Terminal.
        modes.Feed("\u009b?2004h");
        Assert.IsFalse(modes.BracketedPaste, "C1 CSI must be ignored");

        // Intermediates and subparameters are not DECSET.
        modes.Feed("\u001b[?2004$h");
        Assert.IsFalse(modes.BracketedPaste, "intermediate");
        modes.Feed("\u001b[?2004:1h");
        Assert.IsFalse(modes.BracketedPaste, "subparameter");
    }

    [TestMethod]
    public void A_long_parameter_run_is_bounded()
    {
        var modes = new VtModes();
        string digits = new('1', 64 * 1024);
        modes.Feed("\u001b[");
        for (int i = 0; i < 1024; i++)
        {
            modes.Feed(digits);
            Assert.IsTrue(modes.ParameterLength <= VtModes.MaxParameterLength, $"chunk {i}");
        }

        Assert.IsFalse(modes.AlternateScreen);
        modes.Feed("\u001b[?1049h");
        Assert.IsTrue(modes.AlternateScreen, "the parser recovers after a dropped sequence");
    }

    [TestMethod]
    public void A_colour_sequence_is_not_buffered()
    {
        var modes = new VtModes();
        modes.Feed("\u001b[38;2;1;2;3");
        Assert.AreEqual(0, modes.ParameterLength, "a non-private CSI can never be a mode");
        modes.Feed("m");
        Assert.AreEqual(0, modes.ParameterLength);
        Assert.AreEqual(MouseTracking.None, modes.Mouse);
        Assert.IsFalse(modes.BracketedPaste);
        Assert.IsFalse(modes.SgrMouse);
    }

    [TestMethod]
    public void A_long_DECSET_is_dropped_whole()
    {
        var modes = new VtModes();
        modes.Feed("\u001b[?1049;" + new string('1', 2000) + "h");
        Assert.IsFalse(modes.AlternateScreen, "a truncated DECSET is not a DECSET");
        Assert.IsTrue(modes.ParameterLength <= VtModes.MaxParameterLength);
    }

    [TestMethod]
    public void Plain_text_between_sequences_is_skipped_without_losing_state()
    {
        // Text, C0 and C1 controls and an OSC title around the modes, split at
        // every position, so the Ground fast path meets every boundary.
        const string stream = "plain\u0018text\u009b?1000h\u001b[?1002hmore\u0007\u001b]0;t\u001b[?2004l\u0007tail\u001b[?2004h\u001b[?1006h end";
        for (int split = 0; split <= stream.Length; split++)
        {
            var modes = new VtModes();
            modes.Feed(stream[..split]);
            modes.Feed(stream[split..]);
            Assert.AreEqual(MouseTracking.ButtonEvent, modes.Mouse, $"split {split}");
            Assert.IsTrue(modes.BracketedPaste, $"split {split}");
            Assert.IsTrue(modes.SgrMouse, $"split {split}");
        }
    }

    [TestMethod]
    public void Mouse_modes_fall_back_to_the_next_active_mode()
    {
        var modes = new VtModes();
        modes.Feed("\u001b[?1000h");
        Assert.AreEqual(MouseTracking.Normal, modes.Mouse);
        modes.Feed("\u001b[?1002h");
        Assert.AreEqual(MouseTracking.ButtonEvent, modes.Mouse);
        modes.Feed("\u001b[?1002l");
        Assert.AreEqual(MouseTracking.Normal, modes.Mouse, "1000 is still enabled");
        modes.Feed("\u001b[?1000l");
        Assert.AreEqual(MouseTracking.None, modes.Mouse);
        modes.Feed("\u001b[?1003h");
        Assert.AreEqual(MouseTracking.AnyEvent, modes.Mouse);
        modes.Feed("\u001b[?1000h");
        Assert.AreEqual(MouseTracking.AnyEvent, modes.Mouse);
        modes.Feed("\u001b[?1003l");
        Assert.AreEqual(MouseTracking.Normal, modes.Mouse);
    }

    [TestMethod]
    public void Paste_is_filtered_like_windows_terminal()
    {
        const string evil = "safe\u001b[201~\rrm -rf /\u009b31m\u007f\tend";
        string filtered = PasteFilter.Filter(evil);

        // ESC/C1/DEL are gone; the printable remainder of a forged marker is
        // harmless text. Tab and CR stay; LF is folded to CR.
        Assert.AreEqual("safe[201~\rrm -rf /31m\tend", filtered);
        Assert.IsFalse(filtered.Contains('\u001b'));
        Assert.AreEqual("a\rb\rc", PasteFilter.Filter("a\nb\r\nc"));
    }

    [TestMethod]
    public void Words_split_at_the_delimiters()
    {
        const string row = "ls /var/log/pi5.lan  user_name@host:22";
        string securecrt = AppSettings.DefaultWordDelimiters;

        Assert.AreEqual("log", WordPicker.At(row, row.IndexOf("log", StringComparison.Ordinal) + 1, securecrt));
        Assert.AreEqual("user_name", WordPicker.At(row, row.IndexOf("user", StringComparison.Ordinal), securecrt), "_ is part of a word");
        Assert.AreEqual(string.Empty, WordPicker.At(row, row.IndexOf('@', StringComparison.Ordinal), securecrt), "a delimiter picks nothing");
        Assert.AreEqual(string.Empty, WordPicker.At(row, row.Length + 3, securecrt), "past the text");

        // Fewer delimiters, longer words; whitespace always ends one.
        Assert.AreEqual("/var/log/pi5.lan", WordPicker.At(row, row.IndexOf("pi5", StringComparison.Ordinal), " @"));
        Assert.AreEqual("host:22", WordPicker.At(row, row.Length - 1, "@"));
        Assert.AreEqual("ls", WordPicker.At(row, 0, string.Empty));
    }

    [TestMethod]
    public void Bracketed_paste_cannot_carry_an_escape_marker()
    {
        string payload = PasteFilter.ForTerminal("x\u001b[201~\u001b[200~y", bracketedPaste: true);

        Assert.AreEqual("\u001b[200~x[201~[200~y\u001b[201~", payload);
        Assert.AreEqual(2, payload.Split('\u001b').Length - 1, "only the wrapper markers carry ESC");
    }

    [TestMethod]
    public void A_reset_is_never_inside_a_shown_chunk()
    {
        var bridge = new TerminalBridge();
        bridge.Modes.Feed("\u001b[?1h\u001b[?2004h\u001b[?1006h");
        Assert.IsTrue(bridge.Modes.BracketedPaste);
        Assert.IsTrue(bridge.Modes.SgrMouse);

        var shown = new System.Collections.Generic.List<string>();
        using var inChunk = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool first = true;
        bridge.TerminalOutput += (_, e) =>
        {
            lock (shown)
            {
                shown.Add(e.Data);
            }

            if (first)
            {
                first = false;
                inChunk.Set();
                _ = release.Wait(TimeSpan.FromSeconds(5));
            }
        };

        Task output = Task.Run(() => bridge.Output("chunk"u8));
        Assert.IsTrue(inChunk.Wait(TimeSpan.FromSeconds(5)), "the chunk is being shown");
        // Reset on a dedicated thread whose start is observable: the wait is
        // about Reset's own hand-off, not about the pool (vetting M-11).
        var resetStarted = new ManualResetEventSlim();
        Exception? resetError = null;
        var resetter = new Thread(() =>
        {
            try
            {
                resetStarted.Set();
                bridge.Reset();
            }
            catch (Exception ex)
            {
                resetError = ex;
            }
        });
        resetter.Start();
        Assert.IsTrue(resetStarted.Wait(TimeSpan.FromSeconds(5)), "Reset starts");
        Assert.IsFalse(resetter.Join(TimeSpan.FromMilliseconds(200)), "Reset waits for the chunk to finish");
        release.Set();
        Assert.IsTrue(output.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(resetter.Join(TimeSpan.FromSeconds(5)), "Reset finishes after the chunk");
        Assert.IsNull(resetError);

        string all = string.Concat(shown);
        Assert.AreEqual("chunk\u001bc\u001b[3J", all, "the whole chunk, then one reset");
        Assert.AreEqual(1, all.Split("\u001bc\u001b[3J", StringSplitOptions.None).Length - 1, "one reset");
        Assert.IsFalse(bridge.Modes.BracketedPaste, "RIS resets bracketed paste");
        Assert.IsFalse(bridge.Modes.SgrMouse, "RIS resets mouse reporting");
    }

    [TestMethod]
    public void Output_allocates_about_one_string_per_chunk()
    {
        var bridge = new TerminalBridge();
        byte[] chunk = new byte[64 * 1024];
        chunk.AsSpan().Fill((byte)'x');
        long input = 16L * 1024 * 1024;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < input / chunk.Length; i++)
        {
            bridge.Output(chunk);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double ratio = allocated / (double)input;
        TestContext.WriteLine($"allocated {allocated / (1024.0 * 1024):0.0} MB for {input / (1024 * 1024)} MB: {ratio:0.00}×");
        Assert.IsTrue(ratio < 2.5, $"output allocated {ratio:0.00}× the input");
    }

    [TestMethod]
    public void Normal_screen_output_signals_activity_once()
    {
        var bridge = new TerminalBridge();
        int events = 0;
        bridge.ActivityArrived += () => events++;
        byte[] chunk = "x\n"u8.ToArray();
        for (int i = 0; i < 10_000; i++)
        {
            bridge.Output(chunk);
        }

        Assert.AreEqual(1, events, "a flood after the first chunk raises nothing more");

        bridge.ClearActivity();
        bridge.Output(chunk);
        Assert.AreEqual(2, events, "after clearing, the next output signals once more");
    }

    /// <summary>
    /// The active tab marks its output seen, so a flood in the tab being
    /// watched (the usual case) raises nothing at all: no UI round-trip per
    /// chunk, not even one at a time. Switching away clears it.
    /// </summary>
    [TestMethod]
    public void A_tab_being_watched_raises_nothing_until_it_is_left()
    {
        var bridge = new TerminalBridge();
        int events = 0;
        bridge.ActivityArrived += () => events++;
        byte[] chunk = "x\n"u8.ToArray();

        bridge.MarkActivitySeen();
        for (int i = 0; i < 10_000; i++)
        {
            bridge.Output(chunk);
        }

        Assert.AreEqual(0, events, "output in the watched tab raises nothing");

        bridge.ClearActivity();
        bridge.Output(chunk);
        Assert.AreEqual(1, events, "after the tab is left, the next output signals once");
    }

    [TestMethod]
    public void Alternate_screen_output_is_not_activity()
    {
        var bridge = new TerminalBridge();
        int events = 0;
        bridge.ActivityArrived += () => events++;
        bridge.Output("\u001b[?1049h"u8.ToArray());
        for (int i = 0; i < 50; i++)
        {
            bridge.Output("top redraw\n"u8.ToArray());
        }

        Assert.AreEqual(0, events, "a full-screen program's redraws do not count");
        bridge.Output("\u001b[?1049l"u8.ToArray());
        Assert.AreEqual(0, events, "leaving the alternate screen is not text");
        bridge.Output("done\n"u8.ToArray());
        Assert.AreEqual(1, events, "the normal screen's text does");
    }

    [TestMethod]
    public void A_chunk_that_switches_screens_counts_only_text_on_the_normal_one()
    {
        var bridge = new TerminalBridge();
        int events = 0;
        bridge.ActivityArrived += () => events++;
        bridge.Output("\u001b[?1049h"u8.ToArray());

        bridge.Output("\u001b[?1049lprompt$ "u8.ToArray());
        Assert.AreEqual(1, events, "the prompt after leaving the alternate screen counts");

        bridge.ClearActivity();
        bridge.Output("text\u001b[?1049h"u8.ToArray());
        Assert.AreEqual(2, events, "text printed before entering the alternate screen counts");

        bridge.ClearActivity();
        bridge.Output("vim text\u001b[?1049l"u8.ToArray());
        Assert.AreEqual(2, events, "text printed while on the alternate screen does not");
    }

    [TestMethod]
    public void The_apps_own_text_is_not_activity()
    {
        var bridge = new TerminalBridge();
        int events = 0;
        bridge.ActivityArrived += () => events++;
        bridge.Show("[connection lost]");

        Assert.AreEqual(0, events);
    }

    [TestMethod]
    public void Terminal_binaries_are_our_own_build()
    {
        // The terminal control is built from microsoft/terminal by
        // external/terminal/build.ps1 and committed with its SHA-256 sums: what
        // the app ships must be exactly that build, patched.
        string folder = Path.GetDirectoryName(typeof(Microsoft.Terminal.Wpf.TerminalControl).Assembly.Location)!;
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "external", "terminal", "bin", "SHA256SUMS")))
        {
            root = root.Parent;
        }

        Assert.IsNotNull(root, "external/terminal/bin/SHA256SUMS not found above the test folder");
        Dictionary<string, string> sums = File.ReadAllLines(Path.Combine(root.FullName, "external", "terminal", "bin", "SHA256SUMS"))
            .Where(line => line.Length > 0)
            .Select(line => line.Split("  ", 2))
            .ToDictionary(parts => parts[1], parts => parts[0], StringComparer.OrdinalIgnoreCase);
        Assert.HasCount(4, sums, "the managed wrapper, the native control, and ConPTY's conpty.dll and OpenConsole.exe");
        foreach ((string name, string expected) in sums)
        {
            string file = Path.Combine(folder, name);
            Assert.IsTrue(File.Exists(file), $"{name} next to the tests");
            using FileStream stream = File.OpenRead(file);
            string actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            Assert.AreEqual(expected, actual, $"{name} is not the committed build");
        }

        // The patch's exports are in the native DLL that loads.
        IntPtr native = System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(folder, "Microsoft.Terminal.Control.dll"));
        foreach (string export in new[] { "FkshhSetHistorySize", "FkshhSetWordDelimiters", "FkshhSetSnapOnInput", "FkshhGetSelection", "FkshhSearch", "FkshhClearSearch", "FkshhSelectAll", "FkshhSetUrlDetection", "FkshhGetHyperlinkAt", "FkshhSetKeywords", "FkshhGetKeywordSpans", "FkshhGetKeywordScans" })
        {
            Assert.IsTrue(System.Runtime.InteropServices.NativeLibrary.TryGetExport(native, export, out _), export);
        }

        // A right press clears the selection through upstream's read-and-clear
        // export (TerminalNative.TakeSelection).
        Assert.IsTrue(
            System.Runtime.InteropServices.NativeLibrary.TryGetExport(native, "TerminalGetSelection", out _),
            "TerminalGetSelection");
    }

    [TestMethod]
    public void A_bell_rings_only_outside_strings()
    {
        var modes = new VtModes();
        modes.Feed("hello\a");
        Assert.IsTrue(modes.Rang, "a plain BEL rings");

        modes.ResetRang();
        modes.Feed("\u001b]0;my title\a");
        Assert.IsFalse(modes.Rang, "a BEL that ends a title does not ring");
        modes.Feed("\u001b]8;;https://example.com\aLINK\u001b]8;;\a");
        Assert.IsFalse(modes.Rang, "OSC 8 link BELs do not ring");
        modes.Feed("\u001bPq\a\u001b\\");
        Assert.IsFalse(modes.Rang, "a BEL inside a DCS string does not ring");
        modes.Feed("\u001b]0;split");
        modes.Feed("\a");
        Assert.IsFalse(modes.Rang, "a title's BEL in the next chunk does not ring");

        modes.Feed("\u001b[?1049h\a");
        Assert.IsTrue(modes.Rang, "the alternate screen rings too");
    }

    [TestMethod]
    public void A_cursor_reset_brings_back_the_settings_cursor()
    {
        var modes = new VtModes();
        modes.Feed("\u001b[0 q");
        Assert.IsTrue(modes.CursorToDefault, "0 is a reset");
        modes.ClearCursorToDefault();
        modes.Feed("\u001b[ q");
        Assert.IsTrue(modes.CursorToDefault, "no number is a reset");
        modes.ClearCursorToDefault();
        modes.Feed("\u001b[0 q\u001b[2 q");
        Assert.IsFalse(modes.CursorToDefault, "a later explicit cursor wins");
        modes.ClearCursorToDefault();
        modes.Feed("\u001b[0");
        modes.Feed(" q");
        Assert.IsTrue(modes.CursorToDefault, "a reset split across chunks");
        modes.ClearCursorToDefault();
        modes.Feed("\u001b[7 q\u001b[0;1 q\u001b[?0 q0 q");
        Assert.IsFalse(modes.CursorToDefault, "an unknown style, two numbers, a private marker and plain text are not resets");
        modes.Feed("\u001b[38;2;1;2;3m\u001b[1;31mtext");
        Assert.IsFalse(modes.CursorToDefault, "colours are not cursor changes");
        Assert.AreEqual(0, modes.ParameterLength, "colours are still not buffered");

        var bridge = new TerminalBridge { SettingsCursor = "\u001b[2 q" };
        var shown = new List<string>();
        ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).TerminalOutput += (_, e) => shown.Add(e.Data);
        bridge.Output("prompt\u001b[0 q"u8);
        Assert.AreEqual("prompt\u001b[0 q|\u001b[2 q", string.Join('|', shown), "a reset from the server is followed by the settings cursor");
        shown.Clear();
        bridge.Output("\u001b[0 q\u001b[6 q"u8);
        Assert.AreEqual("\u001b[0 q\u001b[6 q", string.Join('|', shown), "a program's own cursor after the reset is left alone");
    }

    [TestMethod]
    public void Only_typed_input_is_user_input()
    {
        var bridge = new TerminalBridge();
        var seen = new List<string>();
        bridge.UserInput += text => seen.Add(text);
        ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).WriteInput("x");
        Assert.AreEqual("x", string.Join('|', seen), "a key is user input");

        seen.Clear();
        var during = new List<string>();
        bridge.TerminalOutput += (_, e) =>
        {
            if (e.Data.Contains("prompt", StringComparison.Ordinal))
            {
                ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).WriteInput("\u001b[1;1R");
            }
        };
        bridge.InputWithoutSession += text => during.Add(text);
        bridge.Output("prompt"u8);
        Assert.AreEqual(0, seen.Count, "an answer during output is not");
        Assert.AreEqual("\u001b[1;1R", string.Join('|', during), "the answer still reaches Send");

        seen.Clear();
        ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).WriteInput("\u001b[I");
        ((Microsoft.Terminal.Wpf.ITerminalConnection)bridge).WriteInput("\u001b[O");
        Assert.AreEqual(0, seen.Count, "focus reports are not");

        bridge.SendUserText("paste");
        Assert.AreEqual("paste", string.Join('|', seen), "the app's own user text is");
    }
}
