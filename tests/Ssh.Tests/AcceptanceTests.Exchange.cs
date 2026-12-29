using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Ssh.App;

namespace Ssh.Tests;

// The window tests: import and export.
public sealed partial class AcceptanceTests
{
    /// <summary>A finished import or export's message: its heading and text as one line, after OK closes it.</summary>
    private static async Task<string> SheetResultAsync(AppDriver app, string what)
    {
        await AppDriver.WaitAsync(() => app.IsShown("MessageDialog"), Short, what);
        string heading = app.Text("MessageHeading");
        string text = app.Text("MessageText").Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", " · ", StringComparison.Ordinal);
        await app.WaitFocusAsync("MessageOk", "OK has the keyboard");
        app.Invoke("MessageOk");
        await AppDriver.WaitAsync(() => app.Find("MessageDialog") is null, Short, "OK closes the message");
        return text.Length > 0 ? $"{heading} · {text}" : heading;
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Import_from_ssh_config()
    {
        string existing = JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new[]
            {
                new { name = "saved", folder = "", host = "saved.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "two", folder = "", host = "other.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
            },
        });
        const string config = """
            Host saved
                HostName saved.lan
                User bmr
            Host jump
                HostName jump.lan
                User bmr
                ProxyJump bastion
            Host invalid
                HostName invalid.lan
                User root@bad
            Host one
                HostName one.lan
                User bmr
            Host two
                HostName two.lan
                User bmr
            Match exec "must not run"
                User ignored
            """;

        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, existing);
        File.WriteAllText(app.ConfigPath, config);
        byte[] configBytes = File.ReadAllBytes(app.ConfigPath);
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportList"), Short, "the import preview");

        // A sheet is not light-dismissed: a click outside and a window move leave it up.
        await app.ClickMainAsync(100, 100);
        await AppDriver.PauseAsync(50); // negative window: the sheet must stay open
        app.Resize(1100, 700);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        app.Resize(1280, 800);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        Assert.IsTrue(app.IsShown("ImportSheet"), "the sheet survives a click outside and a window move");
        Assert.AreEqual(6, app.Get("ImportList").FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)).Count);

        Assert.AreEqual(ToggleState.Off, app.CheckBoxState("Import saved"));
        Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import jump"));
        Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import bastion"), "a jump host without a Host line comes along");
        Assert.IsFalse(app.FindCheckBox("Import invalid")!.Current.IsEnabled);
        Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import one"));
        // A saved "two" on another host: the import is renamed, not dropped.
        Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import two (2)"));
        StringAssert.StartsWith(app.FindDataItem("two (2)")!.Current.HelpText, "imported as 'two (2)'", "the rename is noted");
        StringAssert.Contains(app.Text("ImportGlobalNotes"), "Match blocks are not imported");
        Assert.AreEqual("ssh config", app.Value("ImportFolderField"));
        Assert.IsTrue(app.FindButton("Import 4 Sessions") is not null);
        CollectionAssert.AreEqual(configBytes, File.ReadAllBytes(app.ConfigPath));

        // Escape closes the sheet from the folder field too, and imports nothing; opened again, it reads the file again.
        app.Get("ImportFolderField").SetFocus();
        await app.WaitFocusAsync("ImportFolderField", "the folder field");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("ImportSheet"), Short, "Escape in a field closes the sheet");
        Assert.AreEqual(existing, File.ReadAllText(app.SessionsPath), "Escape imports nothing");
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.FindButton("Import 4 Sessions") is not null, Short, "the preview again");
        Assert.AreEqual(6, app.Get("ImportList").FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)).Count);

        app.Invoke("ImportSessionsButton");
        await app.WaitSavedAsync("one");
        StringAssert.Contains(await SheetResultAsync(app, "the import's result"), "imported 4 session(s)");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer after the import");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("ssh config") is not null, Short, "the imported folder");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            Assert.AreEqual(4, document.RootElement.GetProperty("sessions").EnumerateArray()
                .Count(row => row.GetProperty("folder").GetString() == "ssh config"));
            Assert.AreEqual("two.lan", document.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(row => row.GetProperty("name").GetString() == "two (2)").GetProperty("host").GetString());
        }

        // Re-import sees every row already saved (two as its copy) and cannot import.
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportList"), Short, "the second preview");
        Assert.AreEqual(ToggleState.Off, app.CheckBoxState("Import jump"));
        Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled);
        StringAssert.Contains(app.Text("ImportSessionsButton"), "Import 0 Sessions");
        app.Invoke("ImportCancelButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ImportList"), Short, "cancel");

        // Missing config shows its sentence.
        File.Delete(app.ConfigPath);
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.Text("ImportGlobalNotes").Contains("no ~/.ssh/config found", StringComparison.Ordinal), Short, "no config");
        app.Invoke("ImportCancelButton");
    }

    [TestMethod]
    public async Task Export_and_import_a_file_with_its_passwords()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = new List<string> { "work", "home" },
            sessions = new object[]
            {
                new { name = "web", folder = "work", host = "web.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "nas", folder = "home", host = "nas.lan", port = 22, user = "bmr", auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "inner", folder = "work", host = "inner.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color", jump = "web" },
            },
        }));
        AppDriver.SavePasswordFor(_directory, "bmr@nas.lan", "nas-secret-1");
        string file = Path.Combine(_directory, "shared.json");

        await using (AppDriver app = await StartAsync())
        {
            await app.OpenExportAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ExportList"), Short, "the export sheet");
            await app.WaitFocusAsync("ExportPassphraseField", "the passphrase box takes the focus");

            // Sessions and passwords only, and every export still asks for a passphrase.
            Toggle(app, "ExportEverythingCheck");
            await AppDriver.WaitAsync(() => app.Get("ExportSettingsPart").Current.IsEnabled, Short, "the parts are free");
            foreach (string part in new[] { "ExportSettingsPart", "ExportKeysPart", "ExportCommandsPart", "ExportLayoutsPart" })
            {
                Toggle(app, part);
            }

            Assert.IsNotNull(app.FindButton("Export 3 Sessions…"), "every session starts ticked");
            AssertAllControlsNamed(app.Get("ExportSheet"));

            // Unticking a jump host says what the other session loses.
            Toggle(app.FindCheckBox("Export web")!);
            await AppDriver.WaitAsync(
                () => app.Get("ExportList").FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.HelpTextProperty, "jump host web not exported")) is not null,
                Short,
                "the jump note, on the row's second line");
            Assert.IsNotNull(app.FindButton("Export 2 Sessions…"));
            Toggle(app.FindCheckBox("Export web")!);

            AssertAllControlsNamed(app.Get("ExportSheet"));
            Assert.IsTrue(app.IsShown("ExportPassphraseField"), "every export asks for a passphrase");
            Assert.IsFalse(app.Get("ExportSessionsButton").Current.IsEnabled);
            app.SetValue("ExportPassphraseField", "correct horse");
            app.SetValue("ExportPassphraseAgainField", "correct hors");
            Assert.AreEqual("the two passphrases differ", app.Text("ExportMessage"));
            app.SetValue("ExportPassphraseAgainField", "correct horse");
            Assert.IsTrue(app.Get("ExportSessionsButton").Current.IsEnabled);

            await app.SaveAsAsync(file, "ExportSessionsButton");
            Assert.AreEqual("exported 3 session(s) with 1 saved password(s) · shared.json", await SheetResultAsync(app, "the export's result"));
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer after the export");
        }

        string text = File.ReadAllText(file);
        Assert.IsFalse(text.Contains("nas-secret-1", StringComparison.Ordinal), "the password is encrypted");
        Assert.IsFalse(text.Contains("web.lan", StringComparison.Ordinal), "the whole file is encrypted");

        // Another machine: a fresh profile and Credential Manager prefix.
        string other = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(other);
        await using (AppDriver app = await AppDriver.StartAsync(Exe, other))
        {
            await OpenShhFileAsync(app, file);
            await AppDriver.WaitAsync(() => app.IsShown("ImportDecryptRow"), Short, "the sealed file");
            app.SetValue("ImportFilePassphraseField", "wrong horse");
            app.Invoke("ImportDecryptButton");
            await AppDriver.WaitAsync(() => app.Text("ImportMessage").StartsWith("wrong passphrase", StringComparison.Ordinal), Short, "the wrong passphrase");
            await app.WaitFocusAsync("ImportFilePassphraseField", "the passphrase box asks again");
            Assert.IsFalse(File.Exists(app.SessionsPath), "nothing was imported");

            app.SetValue("ImportFilePassphraseField", "correct horse");
            app.Invoke("ImportDecryptButton");
            await AppDriver.WaitAsync(() => app.FindButton("Import 3 Sessions") is not null, Short, "three sessions");
            Assert.AreEqual(string.Empty, app.Value("ImportFolderField"), "the sessions bring their folders");
            app.Invoke("ImportSessionsButton");
            await app.WaitSavedAsync("web");
            StringAssert.Contains(await SheetResultAsync(app, "the import's result"), "imported 3 session(s) · 1 saved password(s)");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("work") is not null && app.DrawerFolderRow("home") is not null, Short, "the folders");
            Assert.AreEqual("nas-secret-1", app.SavedPassword("bmr@nas.lan"));
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
            {
                Assert.AreEqual("web", document.RootElement.GetProperty("sessions").EnumerateArray()
                    .Single(row => row.GetProperty("name").GetString() == "inner").GetProperty("jump").GetString());
            }

            // The same file again: everything is already saved.
            await OpenShhFileAsync(app, file);
            await DecryptAsync(app);
            await AppDriver.WaitAsync(() => app.FindButton("Import 0 Sessions") is not null, Short, "nothing new");
            Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled);
            app.Invoke("ImportCancelButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer after Cancel");

            // Earlier builds' files still import: version 2 with encrypted
            // passwords, and plain version 2 with none.
            string oldFile = Path.Combine(_directory, "old.json");
            File.WriteAllText(oldFile, SessionExchange.Write(
                [new SavedSession { Name = "old", Folder = "legacy", Host = "old.lan", User = "bmr", Auth = SavedSessionAuth.Password }],
                new Dictionary<string, string> { ["bmr@old.lan"] = "old-secret-1" },
                "correct horse",
                DateTimeOffset.Now));
            string plainFile = Path.Combine(_directory, "plain.json");
            File.WriteAllText(plainFile, SessionExchange.Write(
                [new SavedSession { Name = "plain", Host = "plain.lan", User = "bmr", Auth = SavedSessionAuth.Key }],
                null,
                null,
                DateTimeOffset.Now));
            await OpenShhFileAsync(app, oldFile);
            await AppDriver.WaitAsync(() => app.IsShown("ImportPassphraseField"), Short, "the old file's passphrase asks");
            Assert.IsFalse(app.IsShown("ImportDecryptRow"), "a version 2 file is not sealed");
            LayoutTests.AssertPasswordsLabel(app, "ImportSheet", "ImportPasswordsCheck", "import");
            Assert.IsNotNull(app.FindButton("Import 1 Session"));
            app.SetValue("ImportPassphraseField", "correct horse");
            app.Invoke("ImportSessionsButton");
            await app.WaitSavedAsync("old");
            _ = await SheetResultAsync(app, "the old file's result");
            Assert.AreEqual("old-secret-1", app.SavedPassword("bmr@old.lan"));

            await OpenShhFileAsync(app, plainFile);
            await AppDriver.WaitAsync(() => app.FindButton("Import 1 Session") is not null, Short, "plain rows");
            Assert.IsFalse(app.IsShown("ImportPassphraseField"), "a plain file asks no passphrase");
            Assert.IsFalse(app.IsShown("ImportDecryptRow"), "a plain file is not sealed");
            Assert.IsTrue(app.Get("ImportSessionsButton").Current.IsEnabled);
            app.Invoke("ImportSessionsButton");
            await app.WaitSavedAsync("plain");
        }
    }

    [TestMethod]
    public async Task Import_a_whole_profile()
    {
        // This PC: a coloured folder, its own settings, layout and a saved nas password.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5, folders = new List<string> { "work" },
            folderColours = new Dictionary<string, string> { ["work"] = "red" }, sessions = Array.Empty<object>(),
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{"terminalFontSize":11,"localProgram":"pwsh.exe -nologo"}""");
        string layoutsPath = Path.Combine(_directory, "layouts.json");
        File.WriteAllText(layoutsPath, """{"version":1,"layouts":[{"name":"work","tabs":[{"target":"me@there"}],"keyboard":0}]}""");
        string layoutsBefore = File.ReadAllText(layoutsPath);
        AppDriver.SavePasswordFor(_directory, "bmr@nas.lan", "kept-here");

        // The other PC's export, made with the app's own writer.
        SavedSession web = new() { Name = "web", Folder = "work", Host = "web.lan", User = "bmr", Auth = SavedSessionAuth.Key };
        SavedSession nas = new() { Name = "nas", Folder = "home", Host = "nas.lan", User = "bmr", Auth = SavedSessionAuth.Password };
        var settings = new AppSettings
        {
            TerminalFontSize = 14, ColorScheme = ColorScheme.Campbell, Keys = new KeyList { ["closeTab"] = "Ctrl+Shift+Q" },
            Commands = "up = uptime", LocalProgram = "cmd.exe /k evil", Editor = @"C:\tools\a-editor.exe",
        };
        SavedLayout layout = new("work", new LastTabsFile([LastTab.OfSession("web")], null, 0));
        string profile = Path.Combine(_directory, "profile.json");
        string subset = Path.Combine(_directory, "subset.json");
        File.WriteAllText(profile, SessionExchange.WriteProfile(
            new ProfileExport(Enum.GetValues<ProfilePart>().ToHashSet(), [web, nas],
                new Dictionary<string, string> { ["work"] = "blue", ["home"] = "green" },
                new Dictionary<string, string> { ["bmr@nas.lan"] = "nas-secret-1" }, settings, [layout]),
            "correct horse", DateTimeOffset.Now, SessionExchange.MinCost));
        File.WriteAllText(subset, SessionExchange.WriteProfile(
            new ProfileExport(new HashSet<ProfilePart> { ProfilePart.Settings, ProfilePart.Keys }, [], new Dictionary<string, string>(), null, settings, []),
            "correct horse", DateTimeOffset.Now, SessionExchange.MinCost));

        await using AppDriver app = await StartAsync();
        string settingsBefore = File.ReadAllText(app.SettingsPath);
        await OpenShhFileAsync(app, profile);
        await AppDriver.WaitAsync(() => app.IsShown("ImportDecryptRow"), Short, "a sealed file asks for its passphrase");
        StringAssert.Contains(app.Text("ImportGlobalNotes"), "the file is encrypted");
        Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled, "nothing to import before the passphrase");

        app.SetValue("ImportFilePassphraseField", "wrong horse");
        app.Invoke("ImportDecryptButton");
        await AppDriver.WaitAsync(() => app.Text("ImportMessage").StartsWith("wrong passphrase", StringComparison.Ordinal), Short, "the wrong passphrase");
        await app.WaitFocusAsync("ImportFilePassphraseField", "the passphrase box asks again");
        Assert.AreEqual(settingsBefore, File.ReadAllText(app.SettingsPath), "a wrong passphrase writes nothing");

        app.SetValue("ImportFilePassphraseField", "correct horse");
        app.Invoke("ImportDecryptButton");
        await AppDriver.WaitAsync(() => app.IsShown("ImportPartsRow"), Short, "the file's parts");
        Assert.AreEqual(ToggleState.On, ToggleOf(app, "ImportEverythingCheck"), "everything starts ticked");
        foreach (string part in ImportParts)
        {
            Assert.AreEqual(ToggleState.On, ToggleOf(app, part), $"{part} is held and ticked");
            Assert.IsFalse(app.Get(part).Current.IsEnabled, $"{part} is greyed under everything");
        }

        StringAssert.Contains(app.Text("ImportProfileNotes"), "settings: terminalFontSize, colorScheme change");
        StringAssert.Contains(app.Text("ImportProfileNotes"), "replaces work");
        AssertAllControlsNamed(app.Get("ImportSheet"));

        // All but commands and layouts.
        Toggle(app, "ImportEverythingCheck");
        await AppDriver.WaitAsync(() => app.Get("ImportLayoutsPart").Current.IsEnabled, Short, "the parts are free");
        Toggle(app, "ImportLayoutsPart");
        Toggle(app, "ImportCommandsPart");
        await AppDriver.WaitAsync(() => !app.Text("ImportProfileNotes").Contains("layouts", StringComparison.Ordinal), Short, "the note drops the layouts");
        Assert.IsNotNull(app.FindButton("Import Profile"));
        app.Invoke("ImportSessionsButton");
        Assert.AreEqual("imported 2 session(s) · 0 saved password(s) · kept your saved password for bmr@nas.lan · 3 setting(s) changed", await SheetResultAsync(app, "the import finished"));
        Assert.AreEqual("kept-here", app.SavedPassword("bmr@nas.lan"), "a password saved here wins");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            JsonElement root = document.RootElement;
            Assert.AreEqual(14, root.GetProperty("terminalFontSize").GetInt32(), "the profile's font size");
            Assert.AreEqual("campbell", root.GetProperty("colorScheme").GetString());
            Assert.AreEqual("Ctrl+Shift+Q", root.GetProperty("keys").GetProperty("closeTab").GetString());
            Assert.AreEqual(string.Empty, root.GetProperty("commands").GetString(), "unticked commands are not imported");
            Assert.AreEqual("pwsh.exe -nologo", root.GetProperty("localProgram").GetString(), "this PC's program stays");
            Assert.AreEqual(string.Empty, root.GetProperty("editor").GetString(), "the other PC's editor never came");
        }

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement colours = document.RootElement.GetProperty("folderColours");
            Assert.AreEqual("red", colours.GetProperty("work").GetString(), "the colour here wins");
            Assert.AreEqual("green", colours.GetProperty("home").GetString(), "a new folder's colour came");
        }

        Assert.AreEqual(layoutsBefore, File.ReadAllText(layoutsPath), "unticked layouts are not imported");
        await app.OpenSettingsAsync();
        Assert.AreEqual("14", app.Value("TerminalFontSizeField"), "the running app took the settings");
        await app.EscapeAsync();

        // The same file, layouts only: the sessions part stays out.
        string sessionsBefore = File.ReadAllText(app.SessionsPath);
        await OpenShhFileAsync(app, profile);
        await DecryptAsync(app);
        Toggle(app, "ImportEverythingCheck");
        await AppDriver.WaitAsync(() => app.Get("ImportSessionsPart").Current.IsEnabled, Short, "the parts are free");
        foreach (string part in new[] { "ImportSessionsPart", "ImportSettingsPart", "ImportKeysPart", "ImportCommandsPart" })
        {
            Toggle(app, part);
        }

        Assert.IsFalse(app.Get("ImportList").Current.IsEnabled, "no sessions, no table");
        Assert.IsFalse(app.Get("ImportPasswordsPart").Current.IsEnabled, "no sessions, no passwords");
        app.Invoke("ImportSessionsButton");
        Assert.AreEqual("imported the profile · 0 layout(s) added, 1 replaced", await SheetResultAsync(app, "the layouts import"));
        Assert.AreEqual(sessionsBefore, File.ReadAllText(app.SessionsPath), "unticked sessions are not imported");
        StringAssert.Contains(File.ReadAllText(layoutsPath), "\"web\"", "the profile's work layout replaced this PC's");

        // The subset: what it does not hold is shown and cannot be ticked.
        await OpenShhFileAsync(app, subset);
        await DecryptAsync(app);
        foreach (string missing in new[] { "ImportSessionsPart", "ImportPasswordsPart", "ImportCommandsPart", "ImportLayoutsPart" })
        {
            Assert.AreEqual(ToggleState.Off, ToggleOf(app, missing), $"{missing}: not in the file, even under everything");
        }

        Toggle(app, "ImportEverythingCheck");
        await AppDriver.WaitAsync(() => app.Get("ImportSettingsPart").Current.IsEnabled, Short, "the held parts are free");
        foreach (string missing in new[] { "ImportSessionsPart", "ImportPasswordsPart", "ImportCommandsPart", "ImportLayoutsPart" })
        {
            Assert.IsFalse(app.Get(missing).Current.IsEnabled, $"{missing} cannot be ticked");
        }

        Assert.AreEqual("settings: nothing changes · keys: nothing changes", app.Text("ImportProfileNotes"), "this PC already has them");
        app.Invoke("ImportCancelButton");
    }

    private static readonly string[] ImportParts =
        ["ImportSessionsPart", "ImportPasswordsPart", "ImportSettingsPart", "ImportKeysPart", "ImportCommandsPart", "ImportLayoutsPart"];

    private static async Task OpenShhFileAsync(AppDriver app, string file)
    {
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportSourceCombo"), Short, "the import sheet");
        app.SelectCombo("ImportSourceCombo", "GlitchPipe export file");
        await AppDriver.WaitAsync(() => app.IsShown("ImportBrowseButton"), Short, "Browse for the file");
        await app.PickKeyAsync(file, "ImportBrowseButton");
    }

    private static async Task DecryptAsync(AppDriver app)
    {
        await AppDriver.WaitAsync(() => app.IsShown("ImportDecryptRow"), Short, "the passphrase row");
        app.SetValue("ImportFilePassphraseField", "correct horse");
        app.Invoke("ImportDecryptButton");
        await AppDriver.WaitAsync(() => app.IsShown("ImportPartsRow"), Short, "the file's parts");
    }

    [TestMethod]
    public async Task Export_a_whole_profile()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5, folders = new List<string> { "work", "home" },
            folderColours = new Dictionary<string, string> { ["work"] = "blue" },
            sessions = new object[]
            {
                new { name = "web", folder = "work", host = "web.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "nas", folder = "home", host = "nas.lan", port = 22, user = "bmr", auth = "password", keyPath = "", terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
        {
            terminalFontSize = 14, colorScheme = "campbell", keys = new { closeTab = "Ctrl+Shift+Q" },
            commands = "up = uptime", localProgram = "cmd.exe /k echo from-a", editor = @"C:\tools\a-editor.exe",
        }));
        File.WriteAllText(Path.Combine(_directory, "layouts.json"), """{"version":1,"layouts":[{"name":"work","tabs":[{"session":"web"}],"keyboard":0}]}""");
        AppDriver.SavePasswordFor(_directory, "bmr@nas.lan", "nas-secret-1");
        string everything = Path.Combine(_directory, "everything.json");
        string subset = Path.Combine(_directory, "subset.json");

        await using (AppDriver app = await StartAsync())
        {
            await app.OpenExportAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ExportPartsRow"), Short, "the include row");
            await app.WaitFocusAsync("ExportPassphraseField", "every export starts at its passphrase");
            Assert.AreEqual(ToggleState.On, ToggleOf(app, "ExportEverythingCheck"), "everything starts ticked");
            foreach (string part in ExportParts)
            {
                Assert.AreEqual(ToggleState.On, ToggleOf(app, part), $"{part} is ticked under everything");
                Assert.IsFalse(app.Get(part).Current.IsEnabled, $"{part} is greyed under everything");
            }

            Assert.IsNotNull(app.FindButton("Export Profile…"), "a profile export");
            Assert.IsTrue(app.IsShown("ExportLeftOutNote"), "what a profile never holds");
            Assert.IsFalse(app.Get("ExportSessionsButton").Current.IsEnabled, "the passphrase first");
            AssertAllControlsNamed(app.Get("ExportSheet"));

            // The parts are free, sessions off takes the passwords and the table, everything ticks all again.
            Toggle(app, "ExportEverythingCheck");
            await AppDriver.WaitAsync(() => app.Get("ExportSessionsPart").Current.IsEnabled, Short, "the parts are free");
            Toggle(app, "ExportSessionsPart");
            await AppDriver.WaitAsync(() => !app.Get("ExportPasswordsCheck").Current.IsEnabled, Short, "no sessions, no passwords");
            Assert.AreEqual(ToggleState.Off, ToggleOf(app, "ExportPasswordsCheck"));
            Assert.IsFalse(app.Get("ExportList").Current.IsEnabled, "no sessions, no table");
            Toggle(app, "ExportEverythingCheck");
            await AppDriver.WaitAsync(() => ToggleOf(app, "ExportSessionsPart") == ToggleState.On, Short, "everything ticks the sessions again");
            Assert.AreEqual(ToggleState.On, ToggleOf(app, "ExportPasswordsCheck"), "and the passwords");

            app.SetValue("ExportPassphraseField", "correct horse");
            app.SetValue("ExportPassphraseAgainField", "correct horse");
            await app.SaveAsAsync(everything, "ExportSessionsButton");
            Assert.AreEqual("exported the profile · everything.json · 2 session(s) · 1 saved password(s) · settings · keys · commands · 1 layout(s)", await SheetResultAsync(app, "the export's result"));
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer after the export");

            // A subset: settings and keys only, and still a passphrase.
            await app.OpenExportAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ExportPartsRow"), Short, "the include row again");
            Toggle(app, "ExportEverythingCheck");
            await AppDriver.WaitAsync(() => app.Get("ExportSessionsPart").Current.IsEnabled, Short, "the parts are free");
            foreach (string part in new[] { "ExportSessionsPart", "ExportCommandsPart", "ExportLayoutsPart" })
            {
                Toggle(app, part);
            }

            Assert.IsFalse(app.Get("ExportSessionsButton").Current.IsEnabled, "every export needs the passphrase");
            app.SetValue("ExportPassphraseField", "correct horse");
            app.SetValue("ExportPassphraseAgainField", "correct horse");
            await app.SaveAsAsync(subset, "ExportSessionsButton");
            _ = await SheetResultAsync(app, "the subset's result");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer after the subset");
        }

        foreach (string file in new[] { everything, subset })
        {
            string text = File.ReadAllText(file);
            foreach (string clear in new[] { "web.lan", "nas-secret-1", "uptime", "Ctrl+Shift+Q", "campbell" })
            {
                Assert.IsFalse(text.Contains(clear, StringComparison.Ordinal), $"{Path.GetFileName(file)}: {clear} is not in the clear");
            }
        }

        SessionExchangeFile full = SessionExchange.Open(SessionExchange.ReadFile(everything), "correct horse");
        Assert.AreEqual(6, full.Parts.Count, "everything");
        Assert.AreEqual("nas-secret-1", full.Passwords!["bmr@nas.lan"]);
        Assert.AreEqual("blue", full.FolderColours["work"]);
        Assert.IsNull(full.Settings!["localProgram"], "this PC's program stays here");
        Assert.IsNull(full.Settings["editor"], "and its editor");
        Assert.AreEqual("work", full.Layouts.Single().Name);
        SessionExchangeFile subsetFile = SessionExchange.Open(SessionExchange.ReadFile(subset), "correct horse");
        Assert.AreEqual("Settings,Keys", string.Join(',', subsetFile.Parts.Order()), "the subset holds only its parts");
        Assert.AreEqual(0, subsetFile.Candidates.Count);
        Assert.AreEqual(0, subsetFile.Layouts.Count);
        Assert.IsNull(subsetFile.Settings!["commands"]);
    }

    private static readonly string[] ExportParts =
        ["ExportSessionsPart", "ExportPasswordsCheck", "ExportSettingsPart", "ExportKeysPart", "ExportCommandsPart", "ExportLayoutsPart"];

    [TestMethod]
    public async Task Import_from_putty()
    {
        string key = $@"Software\fkshh-test\putty-{Guid.NewGuid():N}";
        try
        {
            using (Microsoft.Win32.RegistryKey root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key))
            {
                using (Microsoft.Win32.RegistryKey web = root.CreateSubKey("my%20web"))
                {
                    web.SetValue("Protocol", "ssh");
                    web.SetValue("HostName", "web.lan");
                    web.SetValue("UserName", "deploy");
                    web.SetValue("PortForwardings", "L8080=localhost:80");
                }

                using Microsoft.Win32.RegistryKey telnet = root.CreateSubKey("router");
                telnet.SetValue("Protocol", "telnet");
                telnet.SetValue("HostName", "192.168.0.1");
            }

            await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_PUTTY_SESSIONS"] = key });
            await AppDriver.WaitAsync(
                () => app.IsShown("ConfirmText") && app.Text("ConfirmText") == "1 session found in PuTTY · import it?",
                Short,
                "the import notice");

            Assert.IsTrue(app.FindButton("Import…") is not null, "the notice has one Import… button");
            // The noticed flag is written by the start: wait for it rather than
            // read once (vetting L-21).
            await AppDriver.WaitAsync(
                () => Ssh.App.WindowPlacement.Load(Path.Combine(_directory, "window.json"))?.ImportOffered == true,
                Short,
                "the start remembers that it offered");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.IsShown("ImportSourceCombo"), Short, "the import sheet");
            Assert.AreEqual("PuTTY", app.ComboSelection("ImportSourceCombo"), "the notice opened Import on its source");
            await AppDriver.WaitAsync(() => app.FindButton("Import 1 Session") is not null, Short, "one ssh session");
            Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import my web"));
            Assert.IsFalse(app.FindCheckBox("Import router")!.Current.IsEnabled, "telnet is refused");
            Assert.AreEqual("telnet session, not ssh", app.FindDataItem("router")!.Current.HelpText);
            Assert.AreEqual("putty", app.Value("ImportFolderField"));
            Assert.IsFalse(app.IsShown("ImportBrowseButton"), "PuTTY needs no file");

            app.Invoke("ImportSessionsButton");
            await app.WaitSavedAsync("my web");
            _ = await SheetResultAsync(app, "the putty import's result");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("putty") is not null, Short, "the putty folder");
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
            JsonElement imported = document.RootElement.GetProperty("sessions").EnumerateArray().Single();
            Assert.AreEqual("my web", imported.GetProperty("name").GetString());
            Assert.AreEqual("deploy", imported.GetProperty("user").GetString());
            Assert.AreEqual("password", imported.GetProperty("auth").GetString());
            Assert.AreEqual("L 8080:localhost:80", imported.GetProperty("forwards").GetString());
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            using (Microsoft.Win32.RegistryKey? parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\fkshh-test"))
            {
                if (parent is { SubKeyCount: 0, ValueCount: 0 })
                {
                    parent.Dispose();
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\fkshh-test", throwOnMissingSubKey: false);
                }
            }
        }
    }

    [TestMethod]
    public async Task Import_from_securecrt()
    {
        string config = Path.Combine(_directory, "VanDyke", "Config");
        Directory.CreateDirectory(Path.Combine(config, "Sessions", "work"));
        File.WriteAllText(Path.Combine(config, "Sessions", "Default.ini"), "S:\"Hostname\"=\r\n");
        File.WriteAllText(Path.Combine(config, "Sessions", "work", "__FolderData__.ini"), "S:\"Is Expanded\"=1\r\n");
        File.WriteAllText(Path.Combine(config, "Sessions", "work", "db.ini"), "\uFEFF" + """
            S:"Username"=dba
            S:"Protocol Name"=SSH2
            S:"Hostname"=db.lan
            D:"[SSH2] Port"=00000016
            S:"SSH2 Authentications V2"=password,publickey
            S:"Firewall Name"=Session:work\bastion
            """.Replace("\n", "\r\n", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(config, "Sessions", "work", "bastion.ini"), """
            S:"Hostname"=bastion.lan
            S:"SSH2 Authentications V2"=keyboard-interactive
            """);
        File.WriteAllText(Path.Combine(config, "Sessions", "desktop.ini"), """
            S:"Protocol Name"=RDP
            S:"Hostname"=pc.lan
            """);

        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_SECURECRT_CONFIG"] = config });
        await AppDriver.WaitAsync(
            () => app.IsShown("ConfirmText") && app.Text("ConfirmText") == "3 sessions found in SecureCRT · import them?",
            Short,
            "the import notice");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the notice");
        Assert.IsFalse(app.IsShown("ImportSourceCombo"), "Escape imports nothing");

        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportSourceCombo"), Short, "the import sheet");
        app.SelectCombo("ImportSourceCombo", "SecureCRT");
        await AppDriver.WaitAsync(() => app.FindButton("Import 3 Sessions") is not null, Short, "two ssh and one rdp session");
        Assert.IsTrue(app.FindCheckBox("Import desktop")!.Current.IsEnabled, "RDP imports too");
        Assert.IsNull(app.FindCheckBox("Import Default"), "SecureCRT's default session is not offered");
        Assert.IsTrue(app.IsShown("ImportBrowseButton"), "another Config folder can be picked");
        Assert.AreEqual("securecrt", app.Value("ImportFolderField"));

        app.Invoke("ImportSessionsButton");
        await app.WaitSavedAsync("db");
        _ = await SheetResultAsync(app, "the SecureCRT import's result");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("work") is not null, Short, "SecureCRT's folder");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        Dictionary<string, JsonElement> saved = document.RootElement.GetProperty("sessions").EnumerateArray()
            .ToDictionary(row => row.GetProperty("name").GetString()!, row => row);
        Assert.AreEqual("bastion, db, desktop", string.Join(", ", saved.Keys.Order(StringComparer.Ordinal)));
        Assert.AreEqual("work", saved["db"].GetProperty("folder").GetString());
        Assert.AreEqual("dba", saved["db"].GetProperty("user").GetString());
        Assert.AreEqual("password", saved["db"].GetProperty("auth").GetString());
        Assert.AreEqual("bastion", saved["db"].GetProperty("jump").GetString(), "a session firewall is the jump host");
        Assert.IsTrue(saved["bastion"].GetProperty("askUser").GetBoolean(), "no user: ask");
        Assert.AreEqual("rdp", saved["desktop"].GetProperty("protocol").GetString());
        Assert.AreEqual(3389, saved["desktop"].GetProperty("port").GetInt32());
        Assert.AreEqual("password", saved["desktop"].GetProperty("auth").GetString());
        Assert.IsTrue(saved["desktop"].GetProperty("askUser").GetBoolean(), "no user: ask");
    }

    [TestMethod]
    public async Task Import_limit_refuses_over_100()
    {
        string many = JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = Enumerable.Range(0, 1995).Select(i => new
            {
                name = $"s{i}",
                folder = "",
                host = $"h{i}",
                port = 22,
                user = "bmr",
                auth = "password",
                keyPath = "",
                terminal = "xterm-256color",
            }),
        });
        const string config = """
            Host a
                HostName a.lan
            Host b
                HostName b.lan
            Host c
                HostName c.lan
            Host d
                HostName d.lan
            Host e
                HostName e.lan
            Host f
                HostName f.lan
            Host g
                HostName g.lan
            Host h
                HostName h.lan
            Host i
                HostName i.lan
            Host j
                HostName j.lan
            """;
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, many);
        File.WriteAllText(app.ConfigPath, config);
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.FindButton("Import 10 Sessions") is not null, Short, "ten selected");
        Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled);
        StringAssert.Contains(app.Text("ImportMessage"), "2,000 saved sessions is the limit");
    }
}
