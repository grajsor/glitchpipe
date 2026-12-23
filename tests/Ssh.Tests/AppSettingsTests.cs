using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class AppSettingsTests
{
    private static readonly int[] DefaultReconnectDelays = [5, 15, 30, 60];

    [TestMethod]
    [DataRow(@"C:\x\font.ttf")]
    [DataRow("file:///x")]
    [DataRow(@"\\server\font.ttf")]
    public void A_font_must_be_a_family_name(string font) => Assert.IsFalse(AppSettings.IsFontName(font), font);

    [TestMethod]
    public void A_font_family_name_is_fine() => Assert.IsTrue(AppSettings.IsFontName("Cascadia Mono"));

    [TestMethod]
    public void Scrollback_defaults_to_ten_thousand_and_has_bounds()
    {
        Assert.AreEqual(10_000, new AppSettings().ScrollbackLines);
        foreach (int value in new[] { 999, 32_001 })
        {
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { ScrollbackLines = value }, out string error));
            Assert.AreEqual("scrollback must be 1,000 to 32,000 lines", error);
        }

        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { ScrollbackLines = 32_000 }, out _));
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { ScrollbackLines = 1_000 }, out _));
#pragma warning disable MSTEST0025 // the constant itself is what must change when the cap does
        Assert.AreEqual(32_000, TerminalNative.MaxHistory);
#pragma warning restore MSTEST0025
    }

    [TestMethod]
    public void Scrollback_round_trips_and_absent_means_ten_thousand()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-scroll-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            Assert.AreEqual(10_000, AppSettings.Load().ScrollbackLines, "absent");
            File.WriteAllText(path, """{ "scrollbackLines": 50000 }""");
            Assert.AreEqual(32_000, AppSettings.Load().ScrollbackLines);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }
    }

    [TestMethod]
    public void A_stored_scrollback_above_the_cap_loads_as_the_cap()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-scroll-cap-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            foreach (int stored in new[] { 50_000, 100_000 })
            {
                File.WriteAllText(
                    path,
                    $$"""{ "scrollbackLines": {{stored}}, "rightClickPastes": true }""");
                AppSettings loaded = AppSettings.Load();
                Assert.AreEqual(32_000, loaded.ScrollbackLines);
                Assert.IsTrue(loaded.RightClickPastes, "the rest of the settings survive the clamp");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }
    }

    [TestMethod]
    public void Click_drift_defaults_to_five_and_has_bounds()
    {
        Assert.AreEqual(5, new AppSettings().ClickDriftPixels);
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { ClickDriftPixels = 0 }, out _));
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { ClickDriftPixels = 50 }, out _));
        foreach (int value in new[] { -1, 51 })
        {
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { ClickDriftPixels = value }, out string error));
            Assert.AreEqual("click drift must be 0–50 pixels", error);
        }
    }

    [TestMethod]
    public void Scroll_to_bottom_defaults_on_and_round_trips()
    {
        Assert.IsTrue(new AppSettings().ScrollToBottomOnInput);
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { ScrollToBottomOnInput = false }, out _));
    }

    [TestMethod]
    public void Agent_forwarding_defaults_off_and_round_trips()
    {
        Assert.IsFalse(new AppSettings().AgentForwarding);
        string path = Path.Combine(Path.GetTempPath(), "ssh-agent-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            File.WriteAllText(path, """{ "agentForwarding": true }""");
            Assert.IsTrue(AppSettings.Load().AgentForwarding);
            File.WriteAllText(path, """{ "terminalFont": "Consolas" }""");
            Assert.IsFalse(AppSettings.Load().AgentForwarding, "an old settings file has it off");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }
    }

    [TestMethod]
    public void Settings_round_trip_and_a_bad_value_keeps_the_rest()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-settings-" + Guid.NewGuid().ToString("N") + ".json");
        string name = Path.GetFileName(path);
        string badName = name + ".bad";
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            Assert.AreEqual(new AppSettings(), AppSettings.Load(), "no file: the defaults");
            Assert.IsNull(AppSettings.LoadNotice, "no file: nothing to say");
            Assert.AreEqual("Cascadia Mono", AppSettings.Current.TerminalFont);
            Assert.AreEqual(10, AppSettings.Current.TerminalFontSize);
            Assert.AreEqual(string.Empty, AppSettings.Current.LogFolder, "logs go to Documents\\GlitchPipe logs by default");
            Assert.IsFalse(AppSettings.Current.LogTimestamps, "no timestamps by default");
            Assert.IsFalse(AppSettings.Current.ReopenTabs, "the last tabs do not reopen by default");
            Assert.AreEqual(0, AppSettings.Current.LogKeepDays, "logs are kept by default");
            Assert.IsEmpty(AppSettings.Current.Keys, "no key changed by default");
            Assert.AreEqual(string.Empty, AppSettings.Current.LocalProgram, "the local entry runs the default shell by default");

            var chosen = new AppSettings
            {
                InterfaceFont = "Consolas",
                TerminalFont = "Consolas",
                TerminalFontSize = 14,
                Editor = @"C:\Tools\edit.exe",
                Viewer = @"C:\Tools\look.exe",
                LocalProgram = "wsl.exe -d Ubuntu",
                LogFolder = @"C:\Logs",
                Commands = "stamp = echo app-$((40+2))\nboth = echo app-both",
                LogTimestamps = true,
                ReopenTabs = true,
                LogKeepDays = 30,
                ReconnectAutomatically = false,
                ReconnectDelaysSeconds = new DelayList([2, 4]),
                ReconnectGiveUpMinutes = 0,
                Keys = new KeyList { ["closeTab"] = "Ctrl+Shift+Q" },
            };
            _ = AppSettings.Update(_ => chosen, out _);
            Assert.AreEqual(chosen, AppSettings.Load());
            Assert.IsNull(AppSettings.LoadNotice, "a saved file is read whole");
            StringAssert.Contains(File.ReadAllText(path), "\"terminalFontSize\": 14");
            StringAssert.Contains(File.ReadAllText(path), "\"editor\": \"C:\\\\Tools\\\\edit.exe\"");
            StringAssert.Contains(File.ReadAllText(path), "\"viewer\": \"C:\\\\Tools\\\\look.exe\"");
            StringAssert.Contains(File.ReadAllText(path), "\"localProgram\": \"wsl.exe -d Ubuntu\"");
            StringAssert.Contains(File.ReadAllText(path), "\"logFolder\": \"C:\\\\Logs\"");
            StringAssert.Contains(File.ReadAllText(path), "stamp = echo app-");
            StringAssert.Contains(File.ReadAllText(path), "\"logTimestamps\": true");
            StringAssert.Contains(File.ReadAllText(path), "\"logKeepDays\": 30");
            using (var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)))
            {
                Assert.AreEqual("Ctrl+Shift+Q", document.RootElement.GetProperty("keys").GetProperty("closeTab").GetString(), "a changed key is written");
            }

            File.WriteAllText(path, """{ "logFolder": 42, "terminalFont": "Consolas" }""");
            Assert.AreEqual(new AppSettings { TerminalFont = "Consolas" }, AppSettings.Load(), "a wrong-typed log folder reads as the default and the rest stays");
            Assert.IsNull(AppSettings.LoadNotice, "the log folder's converter reads any value: nothing to say");

            File.WriteAllText(path, """{ "logKeepDays": -1 }""");
            Assert.AreEqual(0, AppSettings.Load().LogKeepDays, "a refused keep-logs value reads as 0");
            StringAssert.Contains(AppSettings.LoadNotice, "logKeepDays", "the notice names it");

            // Another build saved meanwhile: a save writes only what it changed.
            File.WriteAllText(path, """{ "terminalFont": "Consolas" }""");
            _ = AppSettings.Load();
            File.WriteAllText(path, """{ "terminalFont": "Consolas", "terminalFontSize": 14, "aNewerBuilds": 7 }""");
            Assert.IsTrue(AppSettings.Update(settings => settings with { LogKeepDays = 30 }, out _), "the save is written");
            JsonNode kept = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.AreEqual("30 14 7", $"{kept["logKeepDays"]} {kept["terminalFontSize"]} {kept["aNewerBuilds"]}", "this save's change, the other build's change and its unknown setting");

            // Another program holds settings.json without read sharing: the
            // run uses defaults, and a save after the hold is released still
            // never replaces the file with them, but does apply in memory
            // (vetting J-8/T67-3).
            const string held = """{ "terminalFont": "Consolas" }""";
            File.WriteAllText(path, held);
            using (var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.AreEqual("Cascadia Mono", AppSettings.Load().TerminalFont, "defaults while the file is held");
                Assert.IsNotNull(AppSettings.LoadNotice, "the notice says the file could not be read");
            }

            _ = AppSettings.Update(_ => chosen, out _);
            Assert.AreEqual(held, File.ReadAllText(path), "an unreadable settings file is never overwritten with defaults");
            Assert.AreEqual(chosen, AppSettings.Current, "the saved settings apply in memory");

            Assert.IsTrue(AppSettings.TryValidate(new AppSettings { LogFolder = @"C:\Logs" }, out _), "a drive path is a folder");
            Assert.IsTrue(AppSettings.TryValidate(new AppSettings { LogFolder = @"\\server\share\logs" }, out _), "a UNC path is a folder");
            Assert.IsTrue(AppSettings.TryValidate(new AppSettings(), out _), "empty is the default folder");
            string[] badFolders = [@"C:\Lo?gs", @"C:\a:b", @"C:\a<b", @"C:\a*"];
            foreach (string bad in badFolders)
            {
                Assert.IsFalse(AppSettings.TryValidate(new AppSettings { LogFolder = bad }, out string folderError), bad);
                Assert.AreEqual("log folder: contains a character Windows cannot use", folderError, bad);
            }

            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { ReconnectDelaysSeconds = new DelayList([0]) }, out string delaysError), "a zero delay is refused");
            Assert.AreEqual(ReconnectSchedule.DelaysRule, delaysError, "the delays rule");
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { ReconnectGiveUpMinutes = -1 }, out string giveUpError), "a negative give-up time is refused");
            Assert.AreEqual(ReconnectSchedule.GiveUpRule, giveUpError, "the give-up rule");
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { LocalProgram = "pwsh\u0001" }, out string localError), "a control character in the local program is refused");
            Assert.AreEqual("local program must be 0–1024 characters and contain no control characters", localError, "the local program rule");

            File.WriteAllText(path, """{ "keys": { "closeTab": "Ctrl+Shift+Q", "duplicateTab": "Ctrl+Shift+Q", "find": "Ctrl+Shift+G" }, "terminalFont": "Consolas" }""");
            AppSettings clash = AppSettings.Load();
            Assert.AreEqual("Consolas", clash.TerminalFont, "a key clash keeps the rest of the file");
            Assert.IsFalse(clash.KeyMap.IsChanged(KeyCommand.CloseTab), "and the keys' defaults");
            Assert.AreEqual(
                $"{name}: keys not read · its default is in use · the file is kept as {badName}",
                AppSettings.LoadNotice,
                "the start names the clashing keys");
            Assert.IsTrue(clash.KeyMap.IsChanged(KeyCommand.Find), "the other changed keys stay");
            File.WriteAllText(path, """{ "keys": { "files": "Alt+F1", "find": "Ctrl+Shift+G" } }""");
            AppSettings update = AppSettings.Load();
            Assert.AreEqual("Alt+F1", update.KeyMap.Text(KeyCommand.Files), "a new default does not take the user's key");
            Assert.IsTrue(update.KeyMap[KeyCommand.FileLeftSide].IsNone, "the new command has no key");
            Assert.IsTrue(update.KeyMap.IsChanged(KeyCommand.Find), "nor any other of theirs");
            Assert.IsNull(AppSettings.LoadNotice, "nothing of the file was left out");
            File.WriteAllText(path, """{ "keys": { "closeTab": "Ctrl+Shift+T", "newTab": "Ctrl+Shift+T" } }""");
            AppSettings stated = AppSettings.Load();
            Assert.AreEqual("Ctrl+Shift+T", stated.KeyMap.Text(KeyCommand.CloseTab), "a stated default gives way to the changed key");
            Assert.IsTrue(stated.KeyMap[KeyCommand.NewTab].IsNone, "and its command has no key");
            Assert.IsNull(AppSettings.LoadNotice, "not a key dropped: no notice");
            File.WriteAllText(path, """{ "keys": 7, "terminalFont": "Consolas" }""");
            Assert.AreEqual(new AppSettings { TerminalFont = "Consolas" }, AppSettings.Load(), "wrong-typed keys read as none");
            Assert.IsNull(AppSettings.LoadNotice, "the keys' converter reads any value: nothing to say");

            string outOfRange = """{ "terminalFont": "Consolas", "terminalFontSize": 99 }""";
            File.WriteAllText(path, outOfRange);
            Assert.AreEqual(new AppSettings { TerminalFont = "Consolas" }, AppSettings.Load(), "an out-of-range size is the default and the rest stays");
            Assert.AreEqual(
                $"{name}: terminalFontSize not read · its default is in use · the file is kept as {badName}",
                AppSettings.LoadNotice,
                "the start names the one value");
            Assert.AreEqual(outOfRange, File.ReadAllText(path + ".bad"), "the file is kept as it was");

            File.WriteAllText(path, """{ "terminalFontSize": "big", "keepAliveSeconds": 4000, "terminalFont": "Consolas" }""");
            Assert.AreEqual(new AppSettings { TerminalFont = "Consolas" }, AppSettings.Load(), "a wrong-typed and an out-of-range value are defaults and the rest stays");
            Assert.AreEqual(
                $"{name}: terminalFontSize, keepAliveSeconds not read · their defaults are in use · the file is kept as {badName}",
                AppSettings.LoadNotice,
                "the start names both, the unreadable one first");

            File.WriteAllText(path, """{ "reconnectDelaysSeconds": [0], "reconnectGiveUpMinutes": 5000, "terminalFont": "Consolas" }""");
            AppSettings reconnect = AppSettings.Load();
            CollectionAssert.AreEqual(DefaultReconnectDelays, reconnect.ReconnectDelaysSeconds, "a refused delays list reads as the default");
            Assert.AreEqual(10, reconnect.ReconnectGiveUpMinutes, "a refused give-up time reads as the default");
            Assert.AreEqual("Consolas", reconnect.TerminalFont, "the rest of the file stays");
            StringAssert.Contains(AppSettings.LoadNotice, "reconnectDelaysSeconds", "the notice names the delays");
            StringAssert.Contains(AppSettings.LoadNotice, "reconnectGiveUpMinutes", "the notice names the give-up time");

            File.WriteAllText(path, "{ \"commands\": \"a = one\\nb = bad\\tvalue\", \"terminalFont\": \"Consolas\" }");
            Assert.AreEqual(new AppSettings { TerminalFont = "Consolas" }, AppSettings.Load(), "a refused commands value is empty and the rest stays");
            StringAssert.Contains(AppSettings.LoadNotice, "commands", "the notice names it");

            File.WriteAllText(path, "not json");
            Assert.AreEqual(new AppSettings(), AppSettings.Load(), "unreadable: the defaults");
            Assert.AreEqual(
                $"{name} could not be read · the defaults are in use · the file is kept as {badName}",
                AppSettings.LoadNotice,
                "the start says the file was not read");

            Assert.AreEqual(string.Empty, new AppSettings().LocalFont, "a local tab has no font of its own by default");
            Assert.AreEqual(0, new AppSettings().LocalFontSize, "nor a size");
            Assert.IsTrue(AppSettings.TryValidate(new AppSettings { LocalFont = "Consolas", LocalFontSize = 20 }, out _), "a local font and size are accepted");
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { LocalFontSize = 99 }, out string localSize), "a local size out of range is refused");
            Assert.AreEqual("font size must be 6–36", localSize);
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { LocalFont = "a:b" }, out string localFont), "a local font that is no family name is refused");
            Assert.AreEqual("font must be a font family name", localFont);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            File.Delete(path + ".bad");
            AppSettings.ResetForTests();
        }
    }

    [TestMethod]
    public void Tab_title_and_tab_font_default_round_trip_and_are_checked()
    {
        var defaults = new AppSettings();
        Assert.AreEqual(TabTitleMode.Name, defaults.TabTitle, "the session's name, as SecureCRT");
        Assert.AreEqual("Segoe UI", defaults.TabFont, "Windows Terminal's tab font, on every Windows 10/11");
        Assert.AreEqual(TabFontWidth.Normal, defaults.TabFontWidth);
        Assert.AreEqual(DrawerPlacement.Group, defaults.DrawerPlacement, "the default is group");

        string path = Path.Combine(Path.GetTempPath(), "ssh-settings-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            var chosen = new AppSettings { TabTitle = TabTitleMode.Host, TabFont = "Arial", TabFontWidth = TabFontWidth.SemiCondensed, DrawerPlacement = DrawerPlacement.Plus };
            _ = AppSettings.Update(_ => chosen, out _);
            Assert.AreEqual(chosen, AppSettings.Load());
            string json = File.ReadAllText(path);
            StringAssert.Contains(json, "\"tabTitle\": \"host\"", "written as a word, not a number");
            StringAssert.Contains(json, "\"tabFontWidth\": \"semiCondensed\"");
            StringAssert.Contains(json, "\"drawerPlacement\": \"plus\"");

            File.WriteAllText(path, """{ "tabTitle": "userAtName", "tabFont": "Consolas", "tabFontWidth": "normal" }""");
            Assert.AreEqual(new AppSettings { TabTitle = TabTitleMode.UserAtName, TabFont = "Consolas", TabFontWidth = TabFontWidth.Normal }, AppSettings.Load());

            File.WriteAllText(path, """{ "tabTitle": "everything" }""");
            Assert.AreEqual(new AppSettings(), AppSettings.Load(), "an unknown title mode: the defaults");
            File.WriteAllText(path, """{ "tabTitle": 7 }""");
            Assert.AreEqual(new AppSettings(), AppSettings.Load(), "a number outside the modes: the defaults");
            File.WriteAllText(path, """{ "drawerPlacement": "sideways", "tabTitle": "host" }""");
            AppSettings sideways = AppSettings.Load();
            Assert.AreEqual(DrawerPlacement.Group, sideways.DrawerPlacement, "an unknown drawer placement reads as group");
            Assert.AreEqual(TabTitleMode.Host, sideways.TabTitle, "the rest of the file is kept");
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { TabFont = "A, B" }, out string error));
            Assert.AreEqual("font must be a font family name", error);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            File.Delete(path + ".bad");
            AppSettings.ResetForTests();
        }
    }

    [TestMethod]
    public void Cursor_shape_and_blink_default_and_round_trip()
    {
        var defaults = new AppSettings();
        Assert.AreEqual(CursorShape.Block, defaults.CursorShape, "today's cursor is a block");
        Assert.IsTrue(defaults.CursorBlink, "and it blinks");
        Assert.AreEqual(Bell.Flash, defaults.Bell, "the bell flashes by default");
        Assert.AreEqual(800, defaults.BellToneHertz, "the tone is 800 Hz by default");
        Assert.AreEqual(120, defaults.BellToneMilliseconds, "and 120 ms");

        string path = Path.Combine(Path.GetTempPath(), "ssh-settings-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            var chosen = new AppSettings { CursorShape = CursorShape.Bar, CursorBlink = false, Bell = Bell.FlashAndBeep, BellToneHertz = 440, BellToneMilliseconds = 300 };
            _ = AppSettings.Update(_ => chosen, out _);
            Assert.AreEqual(chosen, AppSettings.Load());
            string json = File.ReadAllText(path);
            StringAssert.Contains(json, @"""bell"": ""flashAndBeep""", "the bell is written as a word");
            StringAssert.Contains(json, "\"bellToneHertz\": 440", "the tone's pitch is written");
            StringAssert.Contains(json, "\"bellToneMilliseconds\": 300", "the tone's length is written");
            StringAssert.Contains(json, "\"cursorShape\": \"bar\"", "written as a word");
            StringAssert.Contains(json, "\"cursorBlink\": false");

            File.WriteAllText(path, """{ "cursorShape": "triangle", "cursorBlink": false, "bell": "gong" }""");
            AppSettings loaded = AppSettings.Load();
            Assert.AreEqual(CursorShape.Block, loaded.CursorShape, "an unknown shape reads as the default");
            Assert.IsFalse(loaded.CursorBlink, "the rest of the file is kept");
            Assert.AreEqual(Bell.Flash, loaded.Bell, "an unknown bell reads as flash");

            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { BellToneHertz = 199 }, out string lowTone), "199 Hz is refused");
            Assert.AreEqual("bell tone must be 200–4000 Hz", lowTone, "the tone's refusal");
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { BellToneHertz = 4001 }, out string highTone), "4001 Hz is refused");
            Assert.AreEqual("bell tone must be 200–4000 Hz", highTone, "the tone's refusal");
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { BellToneMilliseconds = 19 }, out string shortTone), "19 ms is refused");
            Assert.AreEqual("bell length must be 20–1000 ms", shortTone, "the length's refusal");
            Assert.IsFalse(AppSettings.TryValidate(new AppSettings { BellToneMilliseconds = 1001 }, out string longTone), "1001 ms is refused");
            Assert.AreEqual("bell length must be 20–1000 ms", longTone, "the length's refusal");
            Assert.IsTrue(AppSettings.TryValidate(new AppSettings { BellToneHertz = 200, BellToneMilliseconds = 20 }, out _), "the low ends are accepted");
            Assert.IsTrue(AppSettings.TryValidate(new AppSettings { BellToneHertz = 4000, BellToneMilliseconds = 1000 }, out _), "the high ends are accepted");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }
    }

    [TestMethod]
    public void Recent_path_defaults_to_appdata_and_ssh_recent_moves_it()
    {
        string? before = Environment.GetEnvironmentVariable("SSH_RECENT");
        try
        {
            Environment.SetEnvironmentVariable("SSH_RECENT", null);
            Assert.AreEqual(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "recent.json"),
                AppSettings.RecentPath);

            string moved = Path.Combine(Path.GetTempPath(), "ssh-recent-" + Guid.NewGuid().ToString("N") + ".json");
            Environment.SetEnvironmentVariable("SSH_RECENT", moved);
            Assert.AreEqual(moved, AppSettings.RecentPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_RECENT", before);
        }
    }

    [TestMethod]
    public void Font_rules_are_enforced()
    {
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings(), out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 5 }, out _));
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 6 }, out _));
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 36 }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 37 }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { TerminalFont = "" }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { InterfaceFont = "A, B" }, out _), "one family, no list");
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { InterfaceFont = "bad\nfont" }, out _));
        Assert.AreEqual(30, new AppSettings().KeepAliveSeconds, "the keepalive the app always had");
        Assert.IsFalse(new AppSettings().Compression, "compression is opt-in");
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { KeepAliveSeconds = 0 }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { KeepAliveSeconds = 3601 }, out _));
    }

    [TestMethod]
    public void Copy_and_paste_defaults_are_securecrt_like_and_checked()
    {
        var defaults = new AppSettings();
        Assert.IsTrue(defaults.RightClickPastes, "a plain right-click pastes by default");
        Assert.IsTrue(defaults.EditMultiLinePaste, "a multi-line paste is shown first");
        Assert.IsFalse(defaults.WordDelimiters.Any(char.IsLetterOrDigit), "letters and digits make words");
        Assert.IsFalse(defaults.WordDelimiters.Contains('_', StringComparison.Ordinal), "so does _");
        Assert.IsTrue(AppSettings.TryValidate(defaults with { WordDelimiters = "" }, out _), "none at all: words end at whitespace");
        Assert.IsFalse(AppSettings.TryValidate(defaults with { WordDelimiters = "a\tb" }, out _), "no control characters");
        Assert.IsFalse(AppSettings.TryValidate(defaults with { WordDelimiters = new string('.', 101) }, out _));
    }

    [TestMethod]
    public void Only_monospace_families_are_offered()
    {
        Assert.IsTrue(MonospaceFonts.IsMonospace(new FontFamily("Consolas")));
        Assert.IsTrue(MonospaceFonts.IsMonospace(new FontFamily("Courier New")));
        Assert.IsFalse(MonospaceFonts.IsMonospace(new FontFamily("Arial")));
        Assert.IsFalse(MonospaceFonts.IsMonospace(new FontFamily("Segoe UI")));
        CollectionAssert.Contains(MonospaceFonts.All.ToArray(), "Consolas");
        CollectionAssert.DoesNotContain(MonospaceFonts.All.ToArray(), "Arial");
    }

    [TestMethod]
    public void A_profile_changes_only_the_ticked_parts_names()
    {
        var current = new AppSettings { TerminalFontSize = 12, LocalProgram = "pwsh.exe", Commands = "a = b" };
        JsonObject incoming = new AppSettings
        {
            TerminalFontSize = 14,
            ColorScheme = ColorScheme.Campbell,
            LocalProgram = "cmd.exe /k evil",
            Commands = "up = uptime",
            Keys = new KeyList { ["closeTab"] = "Ctrl+Shift+Q" },
        }.ToJsonObject();

        AppSettings merged = AppSettings.WithProfile(
            current,
            incoming,
            AppSettings.NamesOf(ProfilePart.Settings),
            out IReadOnlyList<string> changed,
            out IReadOnlyList<string> notRead);
        Assert.AreEqual(14, merged.TerminalFontSize);
        Assert.AreEqual(ColorScheme.Campbell, merged.ColorScheme);
        Assert.AreEqual("pwsh.exe", merged.LocalProgram, "localProgram is yours");
        Assert.AreEqual("a = b", merged.Commands);
        Assert.IsEmpty(merged.Keys);
        Assert.AreEqual("terminalFontSize,colorScheme", string.Join(",", changed));
        Assert.IsEmpty(notRead);

        AppSettings keysMerged = AppSettings.WithProfile(
            current,
            incoming,
            AppSettings.NamesOf(ProfilePart.Keys),
            out changed,
            out notRead);
        Assert.AreEqual("pwsh.exe", keysMerged.LocalProgram);
        Assert.AreEqual("a = b", keysMerged.Commands);
        Assert.AreEqual("Ctrl+Shift+Q", keysMerged.Keys["closeTab"]);
        Assert.AreEqual("keys", string.Join(",", changed));
        Assert.IsEmpty(notRead);
    }

    [TestMethod]
    public void A_bad_profile_value_keeps_yours_and_the_rest()
    {
        var current = new AppSettings { TerminalFontSize = 12, ColorScheme = ColorScheme.Tango, Bell = Bell.Beep };
        JsonObject incoming = JsonNode.Parse("""{"terminalFontSize":99,"colorScheme":"purple","bell":"loud","cursorBlink":false}""")!.AsObject();

        AppSettings merged = AppSettings.WithProfile(
            current,
            incoming,
            AppSettings.NamesOf(ProfilePart.Settings),
            out IReadOnlyList<string> changed,
            out IReadOnlyList<string> notRead);
        Assert.AreEqual(12, merged.TerminalFontSize);
        Assert.AreEqual(ColorScheme.Tango, merged.ColorScheme, "a lenient field keeps yours");
        Assert.AreEqual(Bell.Beep, merged.Bell);
        Assert.IsFalse(merged.CursorBlink);
        CollectionAssert.Contains(notRead.ToArray(), "terminalFontSize");
        CollectionAssert.Contains(notRead.ToArray(), "colorScheme");
        CollectionAssert.Contains(notRead.ToArray(), "bell");
        Assert.AreEqual("cursorBlink", string.Join(",", changed));
    }

    [TestMethod]
    public void Keys_that_break_a_rule_are_not_imported()
    {
        var current = new AppSettings { Keys = new KeyList { ["newTab"] = "Ctrl+Shift+Y" } };
        JsonObject incoming = JsonNode.Parse("""{"keys":{"closeTab":"Escape"}}""")!.AsObject();

        AppSettings merged = AppSettings.WithProfile(current, incoming, ["keys"], out IReadOnlyList<string> changed, out IReadOnlyList<string> notRead);
        Assert.IsTrue(merged.Keys.TryGetValue("newTab", out string? key) && key == "Ctrl+Shift+Y", "keys unchanged");
        Assert.IsFalse(merged.Keys.ContainsKey("closeTab"));
        Assert.AreEqual("keys", string.Join(",", notRead));
        Assert.IsEmpty(changed);
    }

    [TestMethod]
    public void Every_setting_is_in_or_out_of_a_profile()
    {
        IReadOnlyList<string>[] lists =
        [
            AppSettings.ProfileSettingNames,
            ["keys"],
            ["commands"],
            AppSettings.ProfileLeftOut,
        ];
        for (int i = 0; i < lists.Length; i++)
        {
            for (int j = i + 1; j < lists.Length; j++)
            {
                Assert.IsEmpty(lists[i].Intersect(lists[j]).ToList(), $"{string.Join(", ", lists[i])} / {string.Join(", ", lists[j])} share a name");
            }
        }

        HashSet<string> classified = [.. lists.SelectMany(list => list)];
        HashSet<string> serialized = new AppSettings().ToJsonObject().Select(pair => pair.Key).ToHashSet();
        foreach (string name in serialized.Where(name => !classified.Contains(name)))
        {
            Assert.Fail($"{name}: decide whether it travels in a profile (PLAN.md 4.4)");
        }

        foreach (string name in classified.Where(name => !serialized.Contains(name)))
        {
            Assert.Fail($"{name}: decide whether it travels in a profile (PLAN.md 4.4)");
        }

        foreach (IReadOnlyList<string> list in lists)
        {
            Assert.AreEqual(list.Count, list.Distinct().Count(), "no name is listed twice");
        }
    }

    [TestMethod]
    public void The_never_list_reads_writes_and_ignores_case()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-never-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            File.WriteAllText(path, """{ "neverOfferSave": ["bmr@Host:2222"] }""");
            AppSettings loaded = AppSettings.Load();
            Assert.IsTrue(loaded.NeverOffers("bmr@host:2222"), "membership ignores case");
            Assert.IsFalse(loaded.NeverOffers("bmr@host"), "port 22 is a different target");

            AppSettings added = loaded.WithNeverOffer("bmr@host:2222", true);
            Assert.AreEqual(1, added.NeverOfferSave.Count, "the target is added once, whatever its case");
            AppSettings removed = added.WithNeverOffer("BMR@HOST:2222", false);
            Assert.AreEqual(0, removed.NeverOfferSave.Count, "removal ignores case");

            AppSettings.Save(added);
            Assert.AreEqual(1, AppSettings.Load().NeverOfferSave.Count, "the list survives a round trip");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }
    }

    [TestMethod]
    public void A_bad_never_list_reads_as_empty()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-never-bad-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            foreach (string json in new[]
            {
                """{ "neverOfferSave": 5, "rightClickPastes": false }""",
                """{ "neverOfferSave": null, "rightClickPastes": false }""",
                """{ "neverOfferSave": [1, null], "rightClickPastes": false }""",
            })
            {
                File.WriteAllText(path, json);
                AppSettings loaded = AppSettings.Load();
                Assert.AreEqual(0, loaded.NeverOfferSave.Count, json);
                Assert.IsFalse(loaded.RightClickPastes, "the rest of the file still loads");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }
    }
}
