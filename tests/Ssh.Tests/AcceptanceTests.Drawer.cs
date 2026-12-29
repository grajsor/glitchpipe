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

// The window tests: the saved sessions drawer.
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task A_deleted_session_can_be_brought_back()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = new List<string> { "lab" },
            folderColours = new Dictionary<string, string> { ["lab"] = "blue" },
            sessions = new object[]
            {
                new { name = "box", folder = "lab", host = "127.0.0.1", port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "nas", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = string.Empty, terminal = "xterm-256color" },
            },
        }));
        string target = $"sshtest@{FixtureHost.Address}:2222";
        AppDriver.SavePasswordFor(_directory, target, Password);
        await using AppDriver app = await StartAsync();
        await app.ShowDrawerAsync();

        await app.DrawerFolderMenuAsync("lab", "Delete Folder");
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "lab removed · 1 session moved to the top level",
            Short,
            "the folder's ungroup message");
        Assert.IsTrue(app.IsShown("DrawerUndo"), "the folder delete offers Undo");
        app.Invoke("DrawerUndo");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "lab is back", Short, "the folder is back");
        CollectionAssert.Contains(FileFolders(app), "lab");
        Assert.AreEqual("lab", SessionFolder(app, "box"), "the session is back in its folder");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement root = document.RootElement;
            string? colour = root.TryGetProperty("folderColours", out JsonElement colours) &&
                             colours.ValueKind == JsonValueKind.Object &&
                             colours.TryGetProperty("lab", out JsonElement lab)
                ? lab.GetString()
                : null;
            Assert.AreEqual("blue", colour, "undo brings the folder's colour back");
        }

        Assert.IsFalse(app.IsShown("DrawerUndo"), "the offer is over");

        await app.DrawerMenuAsync("nas", "Delete");
        app.Invoke("DrawerQuestionYes");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "deleted nas", Short, "the session is deleted");
        Assert.IsTrue(app.IsShown("DrawerUndo"), "the session delete offers Undo");
        Rect message = app.Get("DrawerMessage").Current.BoundingRectangle;
        Rect undo = app.Get("DrawerUndo").Current.BoundingRectangle;
        Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(
            Math.Abs(((undo.Top + undo.Bottom) / 2) - ((message.Top + message.Bottom) / 2)) <= 1,
            $"Undo is centred on the message row: {undo} vs {message}");
        Assert.IsTrue(undo.Left >= message.Right - 1, $"Undo is right of the message: {undo} after {message}");
        Assert.IsTrue(undo.Right <= drawer.Right, $"Undo is inside the drawer: {undo} in {drawer}");
        Assert.IsTrue(AppDriver.HasPasswordFor(_directory, target), "the password is not forgotten while Undo is offered");
        app.Invoke("DrawerUndo");
        await app.WaitSavedAsync("nas");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "nas is back", Short, "the session is back");
        Assert.IsTrue(AppDriver.HasPasswordFor(_directory, target), "the password came back with it");

        // A new folder is another write: it ends the offer, and a deleted
        // session without a password is not brought back by a later Undo.
        await app.DrawerMenuAsync("box", "Delete");
        app.Invoke("DrawerQuestionYes");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "deleted box", Short, "box is deleted");
        Assert.IsTrue(app.IsShown("DrawerUndo"), "box's delete offers Undo");
        await app.DrawerMoreAsync("DrawerNewFolder");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerNewFolderField"), Short, "the new-folder field");
        app.SetValue("DrawerNewFolderField", "tmp");
        await app.TypeIntoFocusAsync(string.Empty, enter: true);
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("tmp") is not null, Short, "the tmp folder");
        Assert.IsFalse(app.IsShown("DrawerUndo"), "a new folder ends the offer");
        Assert.IsNull(app.DrawerSessionRow("box"), "and box is not brought back");

        await app.DrawerMenuAsync("nas", "Delete");
        app.Invoke("DrawerQuestionYes");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "deleted nas", Short, "deleted again");
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closes by its button");
        Assert.IsFalse(app.HasExited, "the app is alive after hiding the drawer");
        await AppDriver.WaitAsync(() => app.Find("DrawerButton") is not null, Short, "the window is reachable after the drawer closes");
        await AppDriver.WaitAsync(() => !AppDriver.HasPasswordFor(_directory, target), Short, "the offer's end forgets the password");
        await app.ShowDrawerAsync();
        Assert.IsFalse(app.IsShown("DrawerUndo"), "no Undo after the offer ended");
        Assert.IsNull(app.DrawerSessionRow("nas"), "and no nas row");
    }

    [TestMethod]
    public async Task A_bad_sessions_file_offers_its_backup()
    {
        string sessionsPath = Path.Combine(_directory, "sessions.json");
        var seed = new SavedSessionStore(sessionsPath);
        SavedSession nas = new() { Name = "nas", Host = FixtureHost.Address, Port = 2222, User = "sshtest", KeyPath = Out("client_ed25519"), Terminal = "xterm-256color" };
        SavedSession kbd = nas with { Name = "kbd" };
        seed.Save([nas]);
        seed.Save([nas, kbd]);
        File.WriteAllText(sessionsPath, "not json");
        await using AppDriver app = await StartAsync();
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage").StartsWith("saved sessions could not be read", StringComparison.Ordinal), Short, "the read error");
        Assert.IsTrue(app.IsShown("DrawerUseBackup"), "the backup is offered");
        app.Invoke("DrawerUseBackup");
        await app.WaitSavedAsync("nas");
        Assert.AreEqual("backup in use · the unreadable file is kept as sessions.json.bad", app.Text("DrawerMessage"), "the backup's message");
        Assert.AreEqual("not json", File.ReadAllText(Path.Combine(_directory, "sessions.json.bad")), "the bad file is kept");
        Assert.IsFalse(app.IsShown("DrawerUseBackup"), "the offer is over");
    }

    private static void ToggleFolder(AppDriver app, string name)
    {
        AutomationElement row = app.DrawerFolderRow(name)
            ?? throw new InvalidOperationException($"folder {name} is not in the drawer");
        AutomationElement toggle = row.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderToggle"))
            ?? throw new InvalidOperationException($"folder {name} has no toggle");
        ((TogglePattern)toggle.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
    }

    [TestMethod]
    public async Task Clicks_in_the_drawers_menus_and_the_cards_drop_downs_keep_them_open()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneFolderedSession);
        await using AppDriver app = await StartAsync();
        await ClicksInOwnPopupsKeepThemOpenAsync(app);
    }

    [TestMethod]
    public async Task Drawer_row_menu_keyboard_names_and_filter()
    {
        // Part 1: Drawer_row_menu_acts
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the launcher's drawer");

        // Open connects in the active new tab.
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the session to connect");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "Open closes the drawer");

        // Open in New Tab always adds a tab.
        await app.OpenSavedInNewTabAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "a new tab");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second tab connects");

        // Edit opens the dialog filled in; it adds no tab and does not connect.
        AppDriver.Click(app.Pills()[0]);
        await app.EditSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the edit dialog");
        Assert.AreEqual(2, app.Pills().Length, "Edit adds no tab");
        Assert.AreEqual("a", app.Value("FormName"));
        Assert.AreEqual(FixtureHost.Address, app.Value("TargetField"));
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the edit dialog closed");

        // Duplicate writes NAME (2) and selects it.
        await app.ShowDrawerAsync();
        await app.DrawerMenuAsync("a", "Duplicate");
        await app.WaitSavedAsync("a (2)");
        AutomationElement copy = app.DrawerSessionRow("a (2)")
            ?? throw new InvalidOperationException("the duplicate is not in the drawer");
        Assert.IsTrue(
            ((SelectionItemPattern)copy.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
            "the duplicate is selected");
        Assert.AreEqual("duplicated as a (2)", app.Text("DrawerMessage"));

        // Delete asks in the drawer's message line with Cancel the default; Escape keeps it.
        await app.DrawerMenuAsync("a (2)", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
        await AppDriver.WaitAsync(() => app.Get("DrawerQuestionCancel").Current.HasKeyboardFocus, Short, "Cancel as the default");
        Assert.AreEqual("delete a (2)?", app.Text("DrawerMessage"));
        Assert.AreEqual("Delete", app.Text("DrawerQuestionYes"));
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerQuestionCancel"), Short, "Escape cancels the question");
        await AppDriver.PauseAsync(300); // negative window: Escape must not delete the session in this time
        Assert.IsNotNull(app.DrawerSessionRow("a (2)"), "Escape keeps the session");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "and keeps the drawer");

        await app.DrawerMenuAsync("a (2)", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionYes"), Short, "the question again");
        app.Invoke("DrawerQuestionYes");
        await app.WaitSavedAsync("a (2)", present: false);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("a (2)") is null, Short, "the row to go");
        Assert.AreEqual("deleted a (2)", app.Text("DrawerMessage"));

        // Duplicate at the limit says so in the drawer's message line.
        string many = JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = Enumerable.Range(0, 2000).Select(i => new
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
        File.WriteAllText(app.SessionsPath, many);
        app.Invoke("DrawerButton"); // close and reopen: a fresh read of the file
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer to close");
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s0") is not null, Short, "the two thousand rows");
        await app.DrawerMenuAsync("s0", "Duplicate");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "2,000 saved sessions is the limit", Short, "the limit");

        // Part 2: Drawer_keyboard_and_names
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed");
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        const string sessions = """
            { "version": 4, "folders": ["home"], "sessions": [
              { "name": "n1", "folder": "home", "host": "n1", "port": 22, "user": "bmr",
                "auth": "password", "keyPath": "", "terminal": "xterm-256color" },
              { "name": "n2", "folder": "home", "host": "n2", "port": 22, "user": "bmr",
                "auth": "password", "keyPath": "", "terminal": "xterm-256color" } ] }
            """;
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), sessions);

        // The drawer fits at 900 × 520, its actions on screen. A resize closes
        // the drawer, so it is opened after it.
        app.Resize(900, 520);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is not null, Short, "the drawer's rows");
        Assert.IsFalse(app.Get("DrawerNewSession").Current.IsOffscreen, "the actions at 900 × 520");
        Assert.IsFalse(app.Get("DrawerMore").Current.IsOffscreen);
        AssertAllControlsNamed(app.Get("SessionDrawer"));

        // The card and both sheets name every control too.
        await app.OpenImportAsync();
        AssertAllControlsNamed(app.Get("ImportSheet"));
        app.Invoke("ImportCancelButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ImportSheet"), Short, "the import sheet to close");
        await app.OpenExportAsync();
        AssertAllControlsNamed(app.Get("ExportSheet"));
        app.Invoke("ExportCancelButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ExportSheet"), Short, "the export sheet to close");
        await app.OpenSettingsAsync();
        AssertAllControlsNamed(app.Get("SettingsCard"));
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close");

        // Down from the filter moves the keyboard into the tree.
        await app.ShowDrawerAsync();
        await app.WaitFocusAsync("DrawerFilter", "the filter");
        app.BringToFront();
        await app.KeyAsync(0x28); // VK_DOWN
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1")?.Current.HasKeyboardFocus == true, Short, "Down into the tree");

        // F2 renames the folder in place; Escape cancels.
        AutomationElement folder = app.DrawerFolderRow("home")!;
        ((SelectionItemPattern)folder.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        folder.SetFocus();
        await app.KeyAsync(0x71); // VK_F2
        await AppDriver.WaitAsync(
            () => app.DrawerFolderRenameField("home") is { } field && !field.Current.IsOffscreen,
            Short,
            "F2 to rename");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(
            () => app.DrawerFolderRenameField("home") is not { } field || field.Current.IsOffscreen,
            Short,
            "Escape to cancel the rename");

        // Left/Right collapse and expand the selected folder; Enter toggles it.
        folder.SetFocus();
        await app.KeyAsync(0x25); // VK_LEFT
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is null, Short, "Left collapse");
        await app.KeyAsync(0x27); // VK_RIGHT
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is not null, Short, "Right expand");
        await app.KeyAsync(0x0D); // VK_RETURN
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is null, Short, "Enter collapse");
        await app.KeyAsync(0x27); // VK_RIGHT
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is not null, Short, "expanded again");

        // Delete asks in the message line with Cancel the default; Escape keeps it.
        AutomationElement row = app.DrawerSessionRow("n2")
            ?? throw new InvalidOperationException("n2 is not in the drawer");
        ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        row.SetFocus();
        await app.KeyAsync(0x2E); // VK_DELETE
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
        Assert.AreEqual("delete n2?", app.Text("DrawerMessage"));
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerQuestionCancel"), Short, "Escape keeps it");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "and keeps the drawer");
        Assert.IsNotNull(app.DrawerSessionRow("n2"), "and the session");

        // Part 3: Drawer_filter_narrows_the_tree
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        string[] folders = ["home", "work", "misc"];
        string many3 = JsonSerializer.Serialize(new
        {
            version = 4,
            folders,
            sessions = new object[]
            {
                new { name = "pi", folder = "home", host = "pi.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "p2", folder = "home", host = "p2.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "nas", folder = "home", host = "nas.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "work1", folder = "work", host = "w1.lan", port = 22, user = "ann", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "work2", folder = "work", host = "w2.lan", port = 22, user = "ann", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "none1", folder = "", host = "n1.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "misc1", folder = "misc", host = "m1.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
            },
        });
        File.WriteAllText(app.SessionsPath, many3);
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is not null, Short, "the rows");

        // Words over name, folder, host and user.
        app.SetValue("DrawerFilter", "pi");
        await AppDriver.WaitAsync(
            () => app.DrawerSessionRow("work1") is null && app.DrawerSessionRow("pi") is not null,
            Short,
            "the filter to narrow to pi");
        Assert.IsNull(app.DrawerFolderRow("work"), "a folder without matches hides");
        Assert.IsNull(app.DrawerFolderRow("misc"), "a folder without matches hides");

        app.SetValue("DrawerFilter", "bmr home");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("nas") is not null, Short, "both words");
        Assert.IsNull(app.DrawerSessionRow("none1"), "the folder must match too");

        // A collapsed folder with a match opens while filtering; clearing the
        // filter brings the collapse state back.
        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is not null, Short, "all rows again");
        ToggleFolder(app, "home");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is null, Short, "home collapsed");
        app.SetValue("DrawerFilter", "nas");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("nas") is not null, Short, "the match opens the folder");
        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is null, Short, "collapsed again when cleared");

        app.SetValue("DrawerFilter", "zzz");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerEmpty"), Short, "the no-match state");
        StringAssert.Contains(app.Text("DrawerEmpty"), "no session matches");
        Assert.AreEqual(0, app.DrawerRows().Length);

        // A refused target says why in the drawer's own words, and Enter opens nothing.
        int pills = app.PillCount();
        app.SetValue("DrawerFilter", "u:pw@h.example");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "a password cannot be typed here · type it in the tab", Short, "the drawer's own words");
        app.Get("DrawerFilter").SetFocus();
        await app.KeyAsync(0x0D);
        Assert.IsTrue(await app.PostedMessagesTakenAsync(Short), "the app took the Enter");
        await AppDriver.PauseAsync(1000); // a negative window, anchored on the Enter having been taken: nothing may open
        Assert.AreEqual(pills, app.PillCount(), "a refused target opens no tab");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "the drawer stays");
        app.SetValue("DrawerFilter", "u@[::1]:2222");
        await AppDriver.WaitAsync(() => app.Text("DrawerEmpty") == "no session matches · Enter connects to u@[::1]:2222", Short, "an IPv6 host in brackets");
        app.SetValue("DrawerFilter", string.Empty);
    }

    [TestMethod]
    public async Task Two_thousand_saved_sessions_open_and_filter()
    {
        string[] folders = [.. Enumerable.Range(1, 40).Select(f => $"f{f:00}")];
        string many = JsonSerializer.Serialize(new
        {
            version = 5,
            folders,
            sessions = Enumerable.Range(1, 2000).Select(i => new
            {
                name = $"s{i:0000}",
                folder = $"f{((i - 1) / 50) + 1:00}",
                host = $"h{i:0000}.example",
                port = 22,
                user = "bmr",
                auth = "key",
                keyPath = "",
                terminal = "xterm-256color",
            }),
        });
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), many);
        // Under the + a long list fills to the bottom, on every opening (the
        // user, 2026-12-16: the second opening squeezed it to two rows).
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "drawerPlacement": "plus" }""");
        await using AppDriver app = await StartAsync();

        async Task ListFillsTheDrawerAsync(string what)
        {
            await AppDriver.WaitAsync(() => app.IsShown("DrawerTree") && app.DrawerFolderRow("f01") is not null, TimeSpan.FromSeconds(5), what + ": the list");
            Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
            await AppDriver.WaitAsync(
                () => app.DrawerRows().Count(row => !row.Current.IsOffscreen && row.Current.BoundingRectangle.Height > 0 && drawer.Contains(row.Current.BoundingRectangle)) >= 10,
                Short,
                what + ": under the + the long list shows at least 10 rows");
            Assert.IsTrue(drawer.Contains(app.Get("DrawerNewSession").Current.BoundingRectangle), what + ": New Session stays in view");
        }

        await app.ShowDrawerAsync();
        await ListFillsTheDrawerAsync("the first opening");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed");
        await app.ShowDrawerAsync();
        await ListFillsTheDrawerAsync("the second opening");

        int SavedCount()
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
            return document.RootElement.GetProperty("sessions").GetArrayLength();
        }

        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.IsShown("DrawerTree"), TimeSpan.FromSeconds(5), "the drawer tree");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("f01") is not null, TimeSpan.FromSeconds(5), "the first folder");
        AutomationElement[] rows = app.DrawerRows();
        Assert.IsTrue(rows.Length <= 300, $"the list keeps only what is on screen ({rows.Length} rows)");
        Assert.AreEqual(2000, SavedCount(), "the file loads whole");

        app.SetValue("DrawerFilter", "s1999");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s1999") is not null, TimeSpan.FromSeconds(5), "the filtered session");
        Assert.AreEqual(
            1,
            app.DrawerRows().Count(row => row.Current.AutomationId == "DrawerSession"),
            "exactly one session row is shown");

        // Clear the filter; at 2,000 a duplicate says so and writes nothing.
        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s0001") is not null, TimeSpan.FromSeconds(5), "the rows again");
        await app.DrawerMenuAsync("s0001", "Duplicate");
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "2,000 saved sessions is the limit",
            TimeSpan.FromSeconds(5),
            "the limit");
        Assert.AreEqual(2000, SavedCount(), "a refused duplicate writes nothing");

        // Delete one; a duplicate then works and the file is back at 2,000.
        app.SetValue("DrawerFilter", "s2000");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s2000") is not null, TimeSpan.FromSeconds(5), "the last row");
        await app.DrawerMenuAsync("s2000", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionYes"), TimeSpan.FromSeconds(5), "the delete question");
        app.Invoke("DrawerQuestionYes");
        await app.WaitSavedAsync("s2000", present: false);
        Assert.AreEqual(1999, SavedCount(), "the delete wrote");

        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s0001") is not null, TimeSpan.FromSeconds(5), "the rows after the delete");
        await app.DrawerMenuAsync("s0001", "Duplicate");
        await app.WaitSavedAsync("s0001 (2)");
        Assert.AreEqual(2000, SavedCount(), "the duplicate now writes");
    }

    /// <summary>
    /// The drawer opens over the running session and closes again; neither
    /// opening nor closing it resizes the session, so the server sees no WINCH
    /// (PLAN.md 4.2, SCREENS.md 7.6).
    /// </summary>
    [TestMethod]
    public async Task Drawer_opens_over_a_session_without_resizing_it()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            // This desktop is shorter than the window's default height; a window
            // taller than the screen would make WPF move the drawer up to keep
            // it on screen, hiding the placement under test. The resize happens
            // before the WINCH trap is set, so it is not what the test watches.
            app.Resize(1200, 700);
            await AppDriver.PauseAsync(ResizeDebounceMs + 500);

            await page.RunAsync("trap 'echo winch-$((40+2))' WINCH; echo size-before; stty size");
            string before = await SizeAfterAsync(page, "size-before");

            await app.ShowDrawerAsync();
            await app.WaitFocusAsync("DrawerFilter", "the drawer's filter");

            Assert.AreEqual("on", app.Get("DrawerButton").Current.ItemStatus);
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Rect window = app.Window.Current.BoundingRectangle;
            Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;

            Assert.IsTrue(
                drawer.Left - window.Left <= 16,
                $"the drawer starts at the content area's left edge, {drawer.Left - window.Left:0} px in");
            Assert.IsTrue(
                drawer.Top >= window.Top + (38 * scale),
                $"the drawer starts below the header, {drawer.Top - window.Top:0} px down");
            Assert.AreEqual(300, drawer.Width / scale, 2, "the drawer is 300 DIP wide");
            Assert.IsTrue(
                Math.Abs((window.Bottom - drawer.Bottom) / scale - 2) <= 3,
                $"the drawer reaches the content area's bottom, {(window.Bottom - drawer.Bottom) / scale:0} DIP above it");

            await AppDriver.PauseAsync(ResizeDebounceMs + 500); // past the 300 ms resize debounce
            await app.HideDrawerAsync();
            Assert.AreEqual("off", app.Get("DrawerButton").Current.ItemStatus);
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the terminal's keyboard focus");

            // A real click on the terminal closes it (the user, 2026-12-10: it
            // stayed open). Real input runs only on the build VM.
            if (RealInput.Available)
            {
                RealInput.BringToForeground(app.MainWindowHandle);
                await app.ShowDrawerAsync();
                await RealInput.ClickAsync(AutomationElement.FromHandle(page.Hwnd), IntPtr.Zero);
                await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, $"a real click on the terminal to close the drawer; last close: {app.LastOverlayCloseReason()}");
                StringAssert.Contains(app.LastOverlayCloseReason(), "press in the terminal");
            }

            // The header button toggles it; + closes it and the new tab's ×
            // closes that tab (no saved sessions, so nothing reopens it).
            app.Invoke("DrawerButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer");
            app.Invoke("DrawerButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed again");
            await app.ShowDrawerAsync();
            app.Invoke("NewTabButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed by the new tab");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the connection dialog");
            app.Invoke("CancelDialogButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
            Assert.AreEqual(1, app.Pills().Length, "no tab was added before Connect");

            // The settings card and the import sheet sit over the live session too.

            await app.OpenSettingsAsync();
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close");

            await app.OpenImportAsync();
            app.Invoke("ImportCancelButton");
            await AppDriver.WaitAsync(() => !app.IsShown("ImportSheet"), Short, "the sheet to close");

            await app.HideDrawerAsync();
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the keyboard back in the terminal");

            await page.RunAsync("echo size-after; stty size");
            Assert.AreEqual(before, await SizeAfterAsync(page, "size-after"), "opening and closing the drawer did not resize the session");
            Assert.IsFalse(page.Text().Contains("winch-42", StringComparison.Ordinal), "the server never saw a WINCH");
        }
    }

    /// <summary>The <c>rows cols</c> line that follows the marker's own output line.</summary>
    private static async Task<string> SizeAfterAsync(Term page, string marker)
    {
        string[] lines = [];
        await AppDriver.WaitAsync(
            () =>
            {
                lines = [.. page.Text().Split('\n').Select(line => line.TrimEnd())];
                int at = Array.FindIndex(lines, line => line.Trim() == marker);
                return at >= 0 && lines.Skip(at + 1).Any(IsSizeLine);
            },
            Short,
            $"the terminal size after {marker}");
        int markerAt = Array.FindIndex(lines, line => line.Trim() == marker);
        return lines.Skip(markerAt + 1).First(IsSizeLine);
    }

    private static bool IsSizeLine(string line) => Regex.IsMatch(line.Trim(), @"^\d+ \d+$");

    /// <summary>
    /// Dragging in the drawer (PLAN.md 4.2): onto a folder header moves a
    /// session there; released where it started or below the rows, nothing
    /// moves; onto the no-folder bar, it leaves its folder. Posted drags:
    /// skipped on a locked desktop.
    /// </summary>
    private static readonly string[] HomeAndWork = ["home", "work"];

    private static readonly string[] HomeOnly = ["home"];

    [TestMethod]
    public async Task Alt_up_and_down_move_a_session_and_keep_it()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));

        await using (AppDriver app = await StartAsync())
        {
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("c") is not null, Short, "the c row");
            SelectDrawerRow(app, "c");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "a,c,b", Short, "c one place up");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "c,a,b", Short, "c at the top");
            await app.ChordAsync(0x28, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "a,c,b", Short, "c one place down");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "c,a,b", Short, "c back at the top");
            // The order is written to the file after the drawer shows it: wait
            // for the file, not a single read (vetting L-21).
            await AppDriver.WaitAsync(() => SavedNames(app) == "c,a,b", Short, "the file keeps the drawer's order");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.PauseAsync(200); // negative window: the top row cannot move
            Assert.AreEqual("c,a,b", DrawerNames(app), "Alt+Up on the top row does nothing");
        }
    }

    [TestMethod]
    public async Task A_folder_sorts_its_sessions_on_demand()
    {
        // `home`, `work` and `lab` (with `lab1` in it): the folder moves need
        // a third folder, `lab`, to move among `home` and `work`.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = HomeWorkAndLab,
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "zeta", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "alpha", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "Mid", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "lab1", folder = "lab", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("home") is not null, Short, "the home folder");
        await app.OpenContextMenuAsync(app.DrawerFolderRow("home")!);
        AppDriver.Click(await app.WaitMenuItemAsync("Sort A–Z", Short));
        await AppDriver.WaitAsync(() => HomeNames(app) == "alpha,Mid,zeta", Short, "the A–Z sort");
        await app.OpenContextMenuAsync(app.DrawerFolderRow("home")!);
        AppDriver.Click(await app.WaitMenuItemAsync("Sort Z–A", Short));
        await AppDriver.WaitAsync(() => HomeNames(app) == "zeta,Mid,alpha", Short, "the Z–A sort");
        await AppDriver.WaitAsync(() => SavedNames(app) == "scratch,zeta,Mid,alpha,dc,lab1", Short, "the top level and the other folders are unchanged");

        // A filtered row does not move, and nothing is written.
        app.SetValue("DrawerFilter", "alpha");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is null, Short, "the filtered rows");
        SelectDrawerRow(app, "alpha");
        await app.ChordAsync(0x26, alt: true, until: () => true);
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "clear the filter to move sessions", Short, "the filter refusal");
        Assert.AreEqual("scratch,zeta,Mid,alpha,dc,lab1", SavedNames(app), "nothing moved");
        app.SetValue("DrawerFilter", "");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab") is not null, Short, "the rows again");

        // Alt+Up/Down moves a folder among the folders too (the user found the
        // drawer's keyboard moves dead with a real keyboard, 2026-12-03), and the
        // folder order is kept in the file.
        // A folder moves among the folders with the same keys.
        AutomationElement lab = app.DrawerFolderRow("lab")!;
        ((SelectionItemPattern)lab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        lab.SetFocus();
        await app.ChordAsync(0x26, alt: true, until: () => true);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "home,lab,work", Short, "lab one place up");
        await app.ChordAsync(0x26, alt: true, until: () => true);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "lab,home,work", Short, "lab at the top");
        await app.ChordAsync(0x28, alt: true, until: () => true);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "home,lab,work", Short, "lab one place down");
    }

    [TestMethod]
    public async Task A_new_session_goes_to_the_bottom()
    {
        // A saved session `before`, typed into the form, check that Save does
        // not connect; then the two sessions the order is asserted on.
        await using (AppDriver first = await StartAsync())
        {
            first.SetValue("TargetField", Modern);
            first.SelectAuth("password");
            await SetNameTypedAsync(first, "before");
            string firstForm = FormState(first);
            first.Invoke("SaveSessionButton");
            try
            {
                await AppDriver.WaitAsync(
                    () => File.Exists(first.SessionsPath) && File.ReadAllText(first.SessionsPath).Contains("\"before\"", StringComparison.Ordinal),
                    Short,
                    "the name typed into the form is saved");
            }
            catch (TimeoutException exception)
            {
                throw new AssertFailedException(SaveState(first, exception, firstForm));
            }
            // A tab is what a Save that started a connect would add.
            Assert.AreEqual(0, first.PillCount(), "Save does not connect: no tab");
        }

        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = HomeOnly,
            sessions = new object[]
            {
                new { name = "b", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "a", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenNewConnectionAsync();
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "2222");
        app.SetValue("UserField", "sshtest");
        await SetNameTypedAsync(app, "new");
        app.SetValue("FormFolder", "home");
        Assert.AreEqual("home", app.Value("FormFolder"), "the form has the folder");
        string newForm = FormState(app);
        app.Invoke("SaveSessionButton");
        try
        {
            await app.WaitSavedAsync("new");
        }
        catch (TimeoutException exception)
        {
            throw new AssertFailedException(SaveState(app, exception, newForm));
        }
        Assert.AreEqual("b,a,new", SavedNames(app), "the saved order");
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(
            () => HomeNames(app) == "b,a,new", Short, "the new session at the folder's bottom");
    }

    /// <summary>The name field filled the way a keyboard fills it: typed into whatever has the focus.</summary>
    private static async Task SetNameTypedAsync(AppDriver app, string name)
    {
        app.Get("FormName").SetFocus();
        await app.WaitFocusAsync("FormName", "the name field");
        await app.TypeIntoFocusAsync(name, enter: false);
        await AppDriver.WaitAsync(() => app.Value("FormName") == name, Short, "the typed name");
    }

    /// <summary>A save wait's timeout, plus the form before Save and as it is when the wait runs out.</summary>
    private static string SaveState(AppDriver app, TimeoutException exception, string beforeSave)
    {
        string saved = File.Exists(app.SessionsPath) ? SavedNames(app) : "none";
        return $"{exception.Message}{Environment.NewLine}" +
            $"before Save:{Environment.NewLine}{beforeSave}{Environment.NewLine}" +
            $"at the timeout:{Environment.NewLine}{FormState(app)}{Environment.NewLine}" +
            $"saved sessions: {saved}";
    }

    /// <summary>The save dialog's shown state, as a save wait's failure message reports it.</summary>
    private static string FormState(AppDriver app) =>
        $"FormName: '{FieldValue(app, "FormName")}'{Environment.NewLine}" +
        $"MessageLine: '{app.Text("MessageLine")}'{Environment.NewLine}" +
        $"StatusLine: '{app.Text("StatusLine")}'";

    /// <summary>An element's value when it is in the tree, without the dialog guard <see cref="AppDriver.Get"/> applies.</summary>
    private static string FieldValue(AppDriver app, string automationId)
    {
        try
        {
            AutomationElement? element = app.Find(automationId);
            if (element is null)
            {
                return "(not shown)";
            }

            return element.TryGetCurrentPattern(ValuePattern.Pattern, out object? pattern)
                ? ((ValuePattern)pattern).Current.Value
                : element.Current.Name;
        }
        catch (ElementNotAvailableException)
        {
            return "(not available)";
        }
    }

    private static readonly string[] ThreeFolders = ["one", "two", "three"];
    private static readonly string[] HomeWorkAndLab = ["home", "work", "lab"];

    /// <summary>The folders in the saved file's order.</summary>
    private static string SavedFolders(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return string.Join(',', document.RootElement.GetProperty("folders").EnumerateArray().Select(folder => folder.GetString()));
    }

    /// <summary>Selects a drawer row the way a click does, and gives the tree the keyboard.</summary>
    private static void SelectDrawerRow(AppDriver app, string name)
    {
        AutomationElement row = app.DrawerSessionRow(name)
            ?? throw new InvalidOperationException($"the {name} row");
        ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        row.SetFocus();
    }

    /// <summary>The drawer's rows in order: session names and folder headers.</summary>
    private static string DrawerNames(AppDriver app) =>
        string.Join(',', app.DrawerRows().Select(row => row.Current.Name));

    /// <summary>The home folder's session rows in order.</summary>
    private static string HomeNames(AppDriver app) =>
        string.Join(',', app.DrawerRows().Select(row => row.Current.Name).Where(name => name is "alpha" or "Mid" or "zeta" or "a" or "b" or "new"));

    /// <summary>The sessions' names in the saved file's order.</summary>
    private static string SavedNames(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return string.Join(',', document.RootElement.GetProperty("sessions").EnumerateArray()
            .Select(session => session.GetProperty("name").GetString()));
    }

    private async Task<AppDriver> RealDrawerAsync(string[] folders, params (string Name, string Folder)[] sessions) =>
        await RealDrawerAsync(520, folders, sessions);

    private static async Task RealDrawerAgainAsync(AppDriver app, double height, string[] folders, params (string Name, string Folder)[] sessions)
    {
        File.WriteAllText(app.SessionsPath, JsonSerializer.Serialize(new { version = 5, folders, sessions = sessions.Select(item => new { name = item.Name, folder = item.Folder, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" }) }));
        if (app.IsShown("SessionDrawer")) { app.Invoke("DrawerButton"); await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed"); }
        double scale = LayoutTests.Scale(app);
        app.Resize(900 * scale, height * scale);
        RealInput.BringToForeground(app.MainWindowHandle);
        await app.ShowDrawerAsync();
        await DrawerStillAsync(app);
    }

    /// <summary>The drawer open and standing still, with the app in front, for the real mouse.</summary>
    private async Task<AppDriver> RealDrawerAsync(double height, string[] folders, params (string Name, string Folder)[] sessions)
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders,
            sessions = sessions.Select(item => new
            {
                name = item.Name,
                folder = item.Folder,
                host = FixtureHost.Address,
                port = 2222,
                user = "sshtest",
                auth = "password",
            }),
        }));
        AppDriver app = await StartAsync();
        try
        {
            // UI Automation's Resize takes physical pixels; the sizes here are DIPs
            // (at 150% an unscaled 600 fell under the window's 520 DIP minimum, gate 678).
            double scale = LayoutTests.Scale(app);
            app.Resize(900 * scale, height * scale);
            RealInput.BringToForeground(app.MainWindowHandle); // before the drawer opens: losing the front closes it
            await app.ShowDrawerAsync();
            await DrawerStillAsync(app);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    /// <summary>The drawer's rows in the same place on two reads: the real mouse can aim at them.</summary>
    private static async Task DrawerStillAsync(AppDriver app)
    {
        Rect before = Rect.Empty;
        await AppDriver.WaitAsync(
            () =>
            {
                Rect now = app.DrawerRows().FirstOrDefault()?.Current.BoundingRectangle ?? Rect.Empty;
                bool still = !now.IsEmpty && now == before;
                before = now;
                return still;
            },
            Short,
            "the drawer to stand still");
    }

    /// <summary>A screen point in a drawer row, <paramref name="fraction"/> of the way down it.</summary>
    private static Point InRow(AutomationElement? row, double fraction)
    {
        Rect bounds = row!.Current.BoundingRectangle;
        return new Point(bounds.Left + (bounds.Width / 2), bounds.Top + (bounds.Height * fraction));
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task Drawer_drags_land_where_they_are_dropped()
    {
        // Part 1: A_session_drags_to_its_place
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync(HomeAndWork, ("a", ""), ("b", ""), ("c", ""), ("nas", "home"), ("pi", "home"));
        double scale = LayoutTests.Scale(app);
        Rect a = app.DrawerSessionRow("a")!.Current.BoundingRectangle;
        await RealInput.DragAsync(app.DrawerSessionRow("c")!, InRow(app.DrawerSessionRow("a"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDropLine") is not null, Short, "the line");
            Rect line = app.Find("DrawerDropLine")!.Current.BoundingRectangle;
            Assert.AreEqual(2 * scale, line.Height, 1 * scale, "the line is 2 px high");
            Assert.AreEqual(a.Top, line.Top + (line.Height / 2), 2 * scale, "the line is on the edge it means");
            Assert.AreEqual(a.Left + (10 * scale), line.Left, 2 * scale, "the line starts where the names do");
            Assert.AreEqual(a.Right - (8 * scale), line.Right, 2 * scale, "the line ends inside the row");
        });
        await AppDriver.WaitAsync(() => SavedNames(app) == "c,a,b,nas,pi", Short, "c is first");
        await DrawerStillAsync(app);
        Assert.IsNull(app.Find("DrawerDropLine"), "the line goes with the drag");

        await RealInput.DragAsync(app.DrawerSessionRow("a")!, InRow(app.DrawerSessionRow("nas"), 0.75), IntPtr.Zero);
        await AppDriver.WaitAsync(() => SavedNames(app) == "c,b,nas,a,pi", Short, "a is between nas and pi");
        await DrawerStillAsync(app);
        Assert.AreEqual("home", SessionFolder(app, "a"), "and in their folder");

        await RealInput.DragAsync(app.DrawerSessionRow("b")!, InRow(app.DrawerFolderRow("home"), 0.5), IntPtr.Zero);
        await AppDriver.WaitAsync(() => SavedNames(app) == "c,nas,a,pi,b", Short, "a header means the folder's bottom");
        Assert.AreEqual("home", SessionFolder(app, "b"), "b is in home");

        // Part 2: A_folder_drags_to_its_place
        RealInput.SkipUnlessAvailable();
        await RealDrawerAgainAsync(app, 520, ThreeFolders, ("s1", "one"), ("s2", "two"), ("s3", "three"));

        // Escape ends a drag and letting go clicks nothing.
        await RealInput.DragAsync(app.DrawerFolderRow("three")!, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, Short, "the drag");
            await RealInput.KeyAsync(0x1B, app.ProcessId); // Escape
            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is null, Short, "Escape ends the drag");
        });
        await AppDriver.PauseAsync(300); // a negative window: letting go does nothing
        Assert.AreEqual("one,s1,two,s2,three,s3", DrawerNames(app), "the drawer is open and no folder closed");
        Assert.AreEqual("one,two,three", SavedFolders(app), "nothing moved");

        // A press on a folder's arrow drags nothing.
        AutomationElement arrow = app.DrawerFolderRow("three")!.FindFirst(
            TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderToggle"));
        bool ghost = true;
        await RealInput.DragAsync(arrow, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.PauseAsync(300); // a negative window: no drag starts
            ghost = app.Find("DrawerDragGhost") is not null;
        });
        Assert.IsFalse(ghost, "the arrow starts no drag");
        Assert.AreEqual("one,two,three", SavedFolders(app), "nothing moved");
        Assert.AreEqual("one,s1,two,s2,three,s3", DrawerNames(app), "a press on the arrow closes no other folder");
        await DrawerStillAsync(app);

        await RealInput.DragAsync(app.DrawerFolderRow("three")!, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDropLine") is not null, Short, "the line");
            Assert.IsFalse(app.IsShown("DrawerNoFolderBar"), "a folder has no use for the no-folder bar");
        });
        await AppDriver.WaitAsync(() => SavedFolders(app) == "three,one,two", Short, "three is first");
        Assert.AreEqual("three,s3,one,s1,two,s2", DrawerNames(app), "a drag opens and closes nothing");

        await DrawerStillAsync(app);
        await RealInput.DragAsync(app.DrawerFolderRow("three")!, InRow(app.DrawerSessionRow("s2"), 0.75), IntPtr.Zero);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "one,two,three", Short, "three is last again");
        await DrawerStillAsync(app);

        await RealInput.ClickAsync(app.DrawerFolderRow("one")!, IntPtr.Zero);
        await AppDriver.WaitAsync(() => DrawerNames(app) == "one,two,s2,three,s3", Short, "a click still closes a folder");

        // Part 3: A_held_drag_opens_a_closed_folder
        RealInput.SkipUnlessAvailable();
        await RealDrawerAgainAsync(app, 520, HomeAndWork, ("a", ""), ("dc", "work"));
        await RealInput.ClickAsync(app.DrawerFolderRow("work")!, IntPtr.Zero);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is null, Short, "work closed");
        await RealInput.DragAsync(
            app.DrawerSessionRow("a")!,
            InRow(app.DrawerFolderRow("work"), 0.5),
            IntPtr.Zero,
            () => AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is not null, Short, "the closed folder opens"));
        await AppDriver.WaitAsync(() => SavedNames(app) == "dc,a", Short, "the drag went on into work");
        Assert.AreEqual("work", SessionFolder(app, "a"), "a is in work");

        // Part 4: A_drag_lands_where_the_list_has_scrolled_to
        RealInput.SkipUnlessAvailable();
        (string, string)[] many = [.. Enumerable.Range(1, 30).Select(i => ($"s{i:00}", ""))];
        await RealDrawerAgainAsync(app, 520, [], many);
        Rect tree = app.Get("DrawerTree").Current.BoundingRectangle;
        // In the scroll zone (40), but above the gap the list can leave below its last row.
        var held = new Point(tree.Left + (tree.Width / 2), tree.Bottom - (35 * LayoutTests.Scale(app)));
        await RealInput.DragAsync(app.DrawerSessionRow("s01")!, held, IntPtr.Zero, () => AppDriver.WaitAsync(
            () => app.DrawerSessionRow("s30") is { } last && last.Current.BoundingRectangle.Bottom <= tree.Bottom + 1,
            TimeSpan.FromSeconds(15),
            "the list to scroll to its end"));
        await AppDriver.WaitAsync(() => !SavedNames(app).StartsWith("s01", StringComparison.Ordinal), Short, "s01 moved");
        int place = Array.IndexOf(SavedNames(app).Split(','), "s01");
        Assert.IsTrue(place >= 27, $"s01 lands among the last rows, where the pointer is: place {place}");

        // Part 5: The_drop_line_stays_in_the_list_when_its_edge_is_out_of_view
        RealInput.SkipUnlessAvailable();
        (string, string)[] many5 = [.. Enumerable.Range(1, 16).Select(i => ($"l{i:00}", "long"))];
        await RealDrawerAgainAsync(app, 600, SmallAndLong, many5);
        ((ScrollPattern)app.Get("DrawerTree").GetCurrentPattern(ScrollPattern.Pattern)).SetScrollPercent(ScrollPattern.NoScroll, 0);
        await DrawerStillAsync(app);
        double scale5 = LayoutTests.Scale(app);
        Rect tree5 = app.Get("DrawerTree").Current.BoundingRectangle;
        AutomationElement? last5 = app.DrawerSessionRow("l16");
        Assert.IsTrue(
            last5 is null || last5.Current.IsOffscreen || last5.Current.BoundingRectangle.Bottom > tree5.Bottom,
            $"the test needs the long folder's end out of view: the list is {tree5.Height} high");
        // In the long folder's lower half, above the 40 DIP zone that scrolls.
        var held5 = new Point(tree5.Left + (tree5.Width / 2), tree5.Bottom - (50 * scale5));
        await RealInput.DragAsync(app.DrawerFolderRow("small")!, held5, IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDropLine") is not null, Short, "the line");
            Rect line = app.Find("DrawerDropLine")!.Current.BoundingRectangle;
            Assert.AreEqual(tree5.Bottom, line.Bottom, 2 * scale5, "the line is at the list's bottom edge");
        });
        await AppDriver.WaitAsync(() => SavedFolders(app) == "long,small", Short, "small is after long");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task Drawer_drags_follow_the_filter_and_outside_changes()
    {
        // Part 1: A_filtered_drag_only_changes_the_folder
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync(HomeAndWork, ("web-a", ""), ("other", ""), ("web-nas", "home"), ("pi", "home"));
        app.SetValue("DrawerFilter", "web");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("other") is null, Short, "the filtered rows");
        bool line = true;
        await RealInput.DragAsync(app.DrawerSessionRow("web-a")!, InRow(app.DrawerSessionRow("web-nas"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, Short, "the drag");
            await AppDriver.PauseAsync(300); // a negative window: no line shows
            line = app.Find("DrawerDropLine") is not null;
        });
        await AppDriver.WaitAsync(() => SessionFolder(app, "web-a") == "home", Short, "web-a is in home");
        Assert.IsFalse(line, "a filtered drag shows no line");
        Assert.AreEqual("other,web-nas,pi,web-a", SavedNames(app), "at the folder's bottom");

        // Part 2: A_folder_drag_waits_for_the_filter_to_clear
        RealInput.SkipUnlessAvailable();
        app.SetValue("DrawerFilter", string.Empty);
        await RealDrawerAgainAsync(app, 520, ThreeFolders, ("web-1", "one"), ("web-2", "two"), ("x3", "three"));
        app.SetValue("DrawerFilter", "web");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("x3") is null, Short, "the filtered rows");
        await RealInput.DragAsync(app.DrawerFolderRow("two")!, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, () =>
            AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "clear the filter to move folders", Short, "the refusal"));
        await AppDriver.PauseAsync(300); // a negative window: letting go must not clear the message
        Assert.AreEqual("clear the filter to move folders", app.Text("DrawerMessage"), "the refusal stays after letting go");
        Assert.AreEqual("one,two,three", SavedFolders(app), "nothing moved");
        app.SetValue("DrawerFilter", "");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("x3") is not null, Short, "all rows again");
        Assert.AreEqual("one,web-1,two,web-2,three,x3", DrawerNames(app), "letting go closed no folder");

        // Part 3: A_drop_after_an_outside_change_says_so
        RealInput.SkipUnlessAvailable();
        await RealDrawerAgainAsync(app, 520, [], ("a", ""), ("b", ""));
        await RealInput.DragAsync(app.DrawerSessionRow("b")!, InRow(app.DrawerSessionRow("a"), 0.25), IntPtr.Zero, () =>
        {
            File.AppendAllText(app.SessionsPath, "\n");
            return Task.CompletedTask;
        });
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "saved sessions could not be written · sessions.json changed outside this window · try again",
            Short,
            "the drawer says why");
        Assert.AreEqual("a,b", SavedNames(app), "nothing is written");
    }

    private static readonly string[] SmallAndLong = ["small", "long"];

    [TestMethod]
    public async Task Drawer_drags_sessions_between_folders()
    {
        if (AppDriver.DesktopIsLocked())
        {
            Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)");
        }

        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = HomeAndWork,
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "nas", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "pi", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is not null, Short, "the dc row");

            // Dragging dc's row onto home's header moves it; a drag released
            // where it started moves nothing. The posted gesture retries, and
            // each attempt waits for the ghost, as the tab strip's drag test does.
            bool dragged = false;
            for (int attempt = 1; attempt <= 3 && !dragged; attempt++)
            {
                app.BringToFront();
                await AppDriver.PauseAsync(150);
                AutomationElement? dc = app.DrawerSessionRow("dc");
                Assert.IsNotNull(
                    dc,
                    $"the dc row is gone before the drag; drawer shown={app.IsShown("SessionDrawer")}, " +
                    $"last overlay close={app.LastOverlayCloseReason()}");
                AutomationElement? home = app.DrawerFolderRow("home");
                Assert.IsNotNull(
                    home,
                    $"the home folder row is gone before the drag; drawer shown={app.IsShown("SessionDrawer")}, " +
                    $"last overlay close={app.LastOverlayCloseReason()}");
                Rect from = dc.Current.BoundingRectangle;
                Rect to = home.Current.BoundingRectangle;
                await app.DragAsync(
                    app.DrawerSessionRow("dc")!,
                    (to.X + (to.Width / 2)) - (from.X + (from.Width / 2)),
                    (to.Y + (to.Height / 2)) - (from.Y + (from.Height / 2)),
                    whileHeld: async () =>
                    {
                        try
                        {
                            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, TimeSpan.FromSeconds(2), "the drag ghost");
                            dragged = true;
                        }
                        catch (TimeoutException)
                        {
                            Note($"the drawer drag: the posted press did not reach the app (attempt {attempt} of 3)");
                        }
                    });
            }

            AssertPostedMouseLanded(dragged, "the drawer drag of dc");
            await AppDriver.WaitAsync(() => SessionFolder(app, "dc") == "home", Short, "dc moved onto the folder's header");
            await app.DragAsync(app.DrawerSessionRow("pi")!, 0, 0);
            Assert.IsTrue(await app.PostedMessagesTakenAsync(Short), "the app took the press and the release");
            Assert.AreEqual("home", SessionFolder(app, "pi"), "a drag released where it started moves nothing");

            // Out of a folder: the "no folder" bar shows over the filter during
            // a drag, and letting go on it takes the session out. Letting go on
            // the empty space below the rows moves nothing (it used to mean no
            // folder, a thin strip that was hard to hit and showed nothing).
            async Task DragPiToAsync(Func<Rect> target, Func<Task>? whileDragging = null)
            {
                bool started = false;
                for (int attempt = 1; attempt <= 3 && !started; attempt++)
                {
                    app.BringToFront();
                    await AppDriver.PauseAsync(150);
                    Rect from = app.DrawerSessionRow("pi")!.Current.BoundingRectangle;
                    Rect to = target();
                    await app.DragAsync(
                        app.DrawerSessionRow("pi")!,
                        (to.X + (to.Width / 2)) - (from.X + (from.Width / 2)),
                        (to.Y + (to.Height / 2)) - (from.Y + (from.Height / 2)),
                        whileHeld: async () =>
                        {
                            try
                            {
                                await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, TimeSpan.FromSeconds(2), "the drag ghost");
                                started = true;
                            }
                            catch (TimeoutException)
                            {
                                Note($"the drawer drag of pi: the posted press did not reach the app (attempt {attempt} of 3)");
                                return;
                            }

                            if (whileDragging is not null)
                            {
                                await whileDragging();
                            }
                        });
                }

                AssertPostedMouseLanded(started, "the drawer drag of pi");
            }

            Rect tree = app.Get("DrawerTree").Current.BoundingRectangle;
            await DragPiToAsync(() => new Rect(tree.X + (tree.Width / 2) - 1, tree.Bottom - 12, 2, 2));
            await AppDriver.PauseAsync(300);
            Assert.AreEqual("home", SessionFolder(app, "pi"), "letting go below the rows moves nothing");
            Assert.IsFalse(app.IsShown("DrawerNoFolderBar"), "the bar is gone after the drag");

            await DragPiToAsync(
                () => app.Get("DrawerFilter").Current.BoundingRectangle,
                whileDragging: () => AppDriver.WaitAsync(
                    () => app.IsShown("DrawerNoFolderBar"),
                    TimeSpan.FromSeconds(2),
                    $"the no-folder bar during a drag (found={app.Find("DrawerNoFolderBar") is not null}, " +
                    $"drawer={app.IsShown("SessionDrawer")}, close={app.LastOverlayCloseReason()})"));
            await AppDriver.WaitAsync(() => SessionFolder(app, "pi") == string.Empty, Short, "pi out of home through the bar");
                }

    /// <summary>
    /// Folder management in the drawer (PLAN.md 4.2): create an empty folder
    /// (it persists), move a session into one, rename, merge, ungroup, and no
    /// folder action loses a session or its password. The drags are
    /// <see cref="Drawer_drags_sessions_between_folders"/>.
    /// </summary>
    [TestMethod]
    public async Task Drawer_folders_create_move_rename_and_ungroup()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = new List<string> { "home", "work" },
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "nas", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "pi", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        AppDriver app = await StartAsync();
        try
        {
            // One session's password is saved through the form, so Credential
            // Manager has an entry for its target.
            await app.EditSavedAsync("nas");
            app.SetValue("PasswordField", Password);
            Toggle(app, "SavePasswordCheck");
            app.Invoke("SaveSessionButton");
            await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2222") == Password, Short, "the saved password");

            // An empty folder is created from the footer and persists.
            await app.ShowDrawerAsync();
            await app.DrawerMoreAsync("DrawerNewFolder");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerNewFolderField"), Short, "the new-folder field");
            app.SetValue("DrawerNewFolderField", "lab");
            await app.TypeIntoFocusAsync(string.Empty, enter: true);
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab") is not null, Short, "the lab folder");
            StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("lab")!), "lab 0", "an empty folder shows a count of 0");
            await AppDriver.WaitAsync(() => FileFolders(app).Contains("lab"), Short, "the empty folder in the file");

            // A name that exists (ignoring case) creates nothing and selects it.
            int folders = FolderRows(app).Length;
            await app.DrawerMoreAsync("DrawerNewFolder");
            app.SetValue("DrawerNewFolderField", "HOME");
            await app.TypeIntoFocusAsync(string.Empty, enter: true);
            await AppDriver.WaitAsync(() => !app.IsShown("DrawerNewFolderField"), Short, "the field to close");
            Assert.AreEqual(folders, FolderRows(app).Length, "no second folder for another spelling");
            Assert.IsTrue(Selected(app.DrawerFolderRow("home")!), "the existing folder is selected");

            // A name that breaks the folder rule keeps the field and says why.
            await app.DrawerMoreAsync("DrawerNewFolder");
            app.SetValue("DrawerNewFolderField", new string('f', 41));
            await app.TypeIntoFocusAsync(string.Empty, enter: true);
            // The posted Enter may still be queued: wait for the refusal
            // (vetting L-17).
            await AppDriver.WaitAsync(
                () => app.Text("DrawerMessage").Contains("folder must be 1–40 characters", StringComparison.Ordinal),
                Short,
                "the folder rule is said");
            Assert.IsTrue(app.IsShown("DrawerNewFolderField"), "the field keeps the bad name");
            await app.EscapeAsync();
            Assert.IsTrue(app.IsShown("SessionDrawer"), "Escape in the field keeps the drawer");

            // Move to puts scratch in lab.
            await app.MoveSavedToAsync("scratch", "lab");
            await AppDriver.WaitAsync(() => SessionFolder(app, "scratch") == "lab", Short, "scratch in lab");
            StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("lab")!), "lab 1", "the folder's count");

            // dc into home (its drag is Drawer_drags_sessions_between_folders,
            // which a locked desktop skips; this test must not).
            await app.MoveSavedToAsync("dc", "home");
            await AppDriver.WaitAsync(() => SessionFolder(app, "dc") == "home", Short, "dc in home");

            // Rename lab to spare with F2, then spare onto home from the menu: merged.
            AutomationElement lab = app.DrawerFolderRow("lab")
                ?? throw new InvalidOperationException("lab is not in the drawer");
            ((SelectionItemPattern)lab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            lab.SetFocus();
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab")?.Current.HasKeyboardFocus == true, Short, "the folder row's focus");
            await app.KeyAsync(0x71); // VK_F2
            AutomationElement field = app.DrawerFolderRenameField("lab")
                ?? throw new InvalidOperationException("lab has no rename field");
            Assert.IsFalse(field.Current.IsOffscreen, "F2 opens the rename field in the row");
            await TypeFolderNameAsync(app, "spare");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("spare") is not null, Short, "the renamed folder");
            CollectionAssert.Contains(FileFolders(app), "spare");

            await RenameFolderFromItsMenuAsync(app, "spare", "home");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("spare") is null, Short, "the merged folder");
            StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("home")!), "home 4", "the merged folder's count");
            string[] merged = ["home", "work"];
            CollectionAssert.AreEqual(merged, FileFolders(app));

            // Delete Folder ungroups without a question, and no session is lost.
            await app.DrawerFolderMenuAsync("home", "Delete Folder");
            Assert.IsFalse(app.IsShown("DrawerQuestionCancel"), "Delete Folder asks nothing");
            await AppDriver.WaitAsync(
                () => app.Text("DrawerMessage") == "home removed · 4 sessions moved to the top level",
                Short,
                "the ungroup message");
            foreach (string name in new[] { "nas", "pi", "dc", "scratch" })
            {
                Assert.AreEqual(string.Empty, SessionFolder(app, name), $"{name} is at the top level");
            }

            Assert.AreEqual(4, SessionCount(app), "no session was lost");
            string[] ungrouped = ["work"];
            CollectionAssert.AreEqual(ungrouped, FileFolders(app));

            // The password saved before every folder action still connects.
            await app.OpenSavedAsync("nas");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "nas connects with its saved password, never asked");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "Open closes the drawer");

            // Collapse and expand with the chevron; the state survives closing and reopening.
            await app.MoveSavedToAsync("pi", "work");
            await AppDriver.WaitAsync(() => SessionFolder(app, "pi") == "work", Short, "pi in work");
            ToggleFolder(app, "work");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is null, Short, "work collapsed");
            await app.HideDrawerAsync();
            await app.ShowDrawerAsync();
            Assert.AreEqual(ToggleState.Off, FolderToggleState(app, "work"), "the collapse state is kept");
            Assert.IsNull(app.DrawerSessionRow("pi"), "and so are its hidden sessions");
            ToggleFolder(app, "work");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is not null, Short, "work expanded");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static AutomationElement[] FolderRows(AppDriver app) =>
        [.. app.DrawerRows().Where(row => row.Current.AutomationId == "DrawerFolder")];

    private static ToggleState FolderToggleState(AppDriver app, string name)
    {
        AutomationElement row = app.DrawerFolderRow(name)
            ?? throw new InvalidOperationException($"folder {name} is not in the drawer");
        AutomationElement toggle = row.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderToggle"))
            ?? throw new InvalidOperationException($"folder {name} has no toggle");
        return ((TogglePattern)toggle.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
    }

    private static string SessionFolder(AppDriver app, string name)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return document.RootElement.GetProperty("sessions").EnumerateArray()
            .Single(row => row.GetProperty("name").GetString() == name)
            .GetProperty("folder").GetString() ?? string.Empty;
    }

    private static int SessionCount(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return document.RootElement.GetProperty("sessions").GetArrayLength();
    }

    /// <summary>
    /// Types a folder name into the open rename field and presses Enter, as a
    /// keyboard does (posted characters, no UI Automation value): the field
    /// opens with its text selected, so typing replaces it. Setting the value
    /// through UI Automation once hid that the tree took Enter from the field.
    /// </summary>
    private static Task TypeFolderNameAsync(AppDriver app, string name) => app.TypeIntoFocusAsync(name, enter: true);

    /// <summary>Rename from the folder's menu, typed; waits until the file has the new name.</summary>
    internal static async Task RenameFolderFromItsMenuAsync(AppDriver app, string from, string to)
    {
        await app.DrawerFolderMenuAsync(from, "Rename…");
        await AppDriver.WaitAsync(
            () => app.DrawerFolderRenameField(from) is { } field && !field.Current.IsOffscreen && field.Current.HasKeyboardFocus,
            TimeSpan.FromSeconds(10),
            $"{from}'s rename field with the focus");
        await TypeFolderNameAsync(app, to);
        await AppDriver.WaitAsync(
            () => FileFolders(app).Contains(to, StringComparer.OrdinalIgnoreCase) && !FileFolders(app).Contains(from, StringComparer.Ordinal),
            TimeSpan.FromSeconds(10),
            $"{from} renamed to {to} in the file");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "the drawer stays open after a rename");
    }

    internal static string[] FileFolders(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return [.. document.RootElement.GetProperty("folders").EnumerateArray().Select(folder => folder.GetString() ?? string.Empty)];
    }

    private static async Task<Term> VisibleTerminalAsync(AppDriver app, string what)
    {
        try
        {
            return await app.ActiveTerminalAsync();
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{what}: no visible terminal; pills [{string.Join(" | ", app.PillNames())}], " +
                $"status '{app.Text("StatusLine")}', question card {app.IsShown("ConfirmCancelButton")}",
                ex);
        }
    }

    [TestMethod]
    public async Task Drawer_lists_the_sessions_or_says_why_it_cannot()
    {
        const string version4 = """
            { "version": 4, "folders": ["home", "work"], "sessions": [
              { "name": "nas", "folder": "home", "host": "nas.lan", "port": 22, "user": "bmr",
                "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
              { "name": "pi", "folder": "", "host": "192.0.2.4", "port": 2200, "user": "root",
                "auth": "password", "keyPath": "", "terminal": "xterm" },
              { "name": "build", "folder": "work", "host": "build.corp", "port": 22, "user": "ci",
                "auth": "key", "keyPath": "~/.ssh/ci_key", "terminal": "xterm-direct" } ] }
            """;
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), version4);
        // Each time it opens, the drawer reads the file as it is then.
        await using (AppDriver app = await StartAsync())
        {
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("nas") is not null, Short, "the rows");
            string[] rows = ["pi", "home", "nas", "work", "build"];
            CollectionAssert.AreEqual(rows, app.DrawerRows().Select(row => row.Current.Name).ToArray());
            await app.HideDrawerAsync();

            // A file from before the first release is named as one and left as it is.
            const string version1 = """
                { "version": 1, "sessions": [
                  { "name": "old", "target": "bmr@old.lan:22", "auth": "key", "keyPath": "~/.ssh/id_ed25519" } ] }
                """;
            File.WriteAllText(app.SessionsPath, version1);
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(
                () => app.Text("DrawerMessage").Contains("from a version before the first release", StringComparison.Ordinal),
                Short,
                "the version 1 file's sentence");
            Assert.AreEqual(version1, File.ReadAllText(app.SessionsPath));
            await app.HideDrawerAsync();

            // An unreadable file shows its sentence and turns every write off.
            File.WriteAllText(app.SessionsPath, "{ not json");
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(
                () => app.Text("DrawerMessage").StartsWith("saved sessions could not be read", StringComparison.Ordinal),
                Short,
                "the read error");
            Assert.IsTrue(app.IsShown("DrawerNewSession"), "a connection needs no saved sessions");

            // Both sheets open and say why they cannot do anything.
            await app.OpenDrawerMoreAsync();
            Assert.IsFalse(app.IsShown("DrawerNewFolder"), "nothing writes: no New Folder");
            app.Invoke("DrawerImport");
            await AppDriver.WaitAsync(() => app.IsShown("ImportSheet"), Short, "the import sheet");
            Assert.AreEqual("saved sessions could not be read · fix sessions.json first", app.Text("ImportMessage"));
            Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled, "nothing can be imported");
            app.Invoke("ImportCancelButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer back");

            await app.DrawerMoreAsync("DrawerExport");
            await AppDriver.WaitAsync(() => app.IsShown("ExportSheet"), Short, "the export sheet");
            Assert.AreEqual("saved sessions could not be read · fix sessions.json first", app.Text("ExportMessage"));
            Assert.IsFalse(app.Get("ExportSessionsButton").Current.IsEnabled, "nothing can be exported");
            app.Invoke("ExportCancelButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer back again");

            // No file: the empty state says what to do.
            app.Invoke("DrawerButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed again");
            DeleteSessions();
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.IsShown("DrawerEmpty"), Short, "the empty state");
            StringAssert.Contains(app.Text("DrawerEmpty"), "no saved sessions yet");
        }
    }

    [TestMethod]
    public async Task A_new_tab_opens_the_drawer_as_a_launcher()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        // Two with one address: typed below, it opens neither of them.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new[]
            {
                new { name = "pw", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "twin", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the app to open the drawer");
        await app.WaitFocusAsync("DrawerFilter", "the launcher's filter");
        Assert.AreEqual(0, app.PillCount(), "the launcher adds no tab");

        // Typing narrows the tree and Enter opens the first match in this tab.
        await app.TypeIntoFocusAsync("p", enter: true);
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer to close on open");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the launcher's session to connect");

        // + opens the launcher again; it makes no tab before Connect.
        ((InvokePattern)app.Get("NewTabButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer as launcher again");
        await app.WaitFocusAsync("DrawerFilter", "the filter again");
        Assert.AreEqual(1, app.Pills().Length, "+ adds no tab before Connect");
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");

        // Enter on a filter with no match does nothing.
        ((InvokePattern)app.Get("NewTabButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer a third time");
        await app.WaitFocusAsync("DrawerFilter", "the filter a third time");
        await app.TypeIntoFocusAsync("zzz", enter: true);
        await AppDriver.PauseAsync(400); // negative window: Enter on no match must open nothing in this time
        Assert.IsTrue(app.IsShown("SessionDrawer"), "Enter on no match keeps the drawer");
        Assert.AreEqual(1, app.Pills().Length, "and opens nothing");
        StringAssert.Contains(app.Text("DrawerEmpty"), "no session matches");

        // A target with no match: the empty line says what Enter does, and Enter connects (UX 5).
        app.SetValue("DrawerFilter", $"sshtest@{FixtureHost.Address}:2222");
        await AppDriver.WaitAsync(
            () => app.Text("DrawerEmpty") == $"no session matches · Enter connects to sshtest@{FixtureHost.Address}:2222",
            Short,
            "the empty line names the target");
        await app.WaitFocusAsync("DrawerFilter", "the filter keeps the keyboard");
        await app.TypeIntoFocusAsync(string.Empty, enter: true);
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the quick connect's tab");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the typed target connects");
        Assert.AreEqual(FixtureHost.Address, app.PillTitle(1), "a typed tab is titled by its host");

        // The quick connect closed the drawer; New Session's launcher opens it again.
        ((InvokePattern)app.Get("NewTabButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer for New Session");
        await app.WaitFocusAsync("DrawerFilter", "the filter for New Session");

        // New Session opens the dialog with the host field focused.
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "New Session opens the dialog");
        await WaitHostFieldFocusAsync(app);
        Assert.AreEqual(2, app.Pills().Length, "New Session adds no tab (the launcher's tab and the quick connect's)");

        // With no saved sessions a new tab has no drawer and the host field focused.
        string other = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(other);
        await using AppDriver fresh = await AppDriver.StartAsync(Exe, other);
        await AppDriver.WaitAsync(() => fresh.IsShown("TargetField"), Short, "the fresh form");
        Assert.IsFalse(fresh.IsShown("SessionDrawer"), "no saved sessions: no drawer");
        await WaitHostFieldFocusAsync(fresh);

        // Cancel adds nothing; with no saved sessions a new tab opens the
        // dialog and still adds no tab.
        fresh.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => fresh.Find("ConnectDialog") is null, Short, "the dialog closed");
        Assert.AreEqual(0, fresh.PillCount(), "Cancel adds no tab");
        Assert.IsTrue(fresh.IsShown("EmptyState"), "the empty state after Cancel");
        File.WriteAllText(Path.Combine(other, "sessions.json"), """{"version":4,"folders":[],"sessions":[]}""");
        fresh.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => fresh.Find("ConnectDialog") is not null, Short, "the dialog from + with no saved sessions");
        Assert.AreEqual(0, fresh.PillCount(), "+ adds no tab before Connect");
        fresh.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => fresh.Find("ConnectDialog") is null, Short, "the + dialog closed");
        Assert.AreEqual(0, fresh.PillCount(), "still no tab pill");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Drawer_lists_folders_and_opens_with_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        string keys = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keys);
        File.Copy(Out("client_ed25519"), Path.Combine(keys, "id_ed25519"), overwrite: true);
        var env = new Dictionary<string, string> { ["SSH_KEY_DIR"] = keys };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = new List<string> { "home", "work" },
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm" },
                new { name = "nas", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "pi", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm-direct" },
            },
        }));
        await using AppDriver app = await StartAsync(env);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the startup session");

        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("scratch") is not null, Short, "the drawer's rows");
        string[] expectedRows = ["scratch", "home", "nas", "pi", "work", "dc"];
        CollectionAssert.AreEqual(
            expectedRows,
            app.DrawerRows().Select(row => row.Current.Name).ToArray(),
            "sessions without a folder first, then folders by name");
        StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("home")!), "home 2", "the folder's count");
        StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("work")!), "work 1", "the folder's count");
        StringAssert.Contains(AppDriver.RowText(app.DrawerSessionRow("nas")!), "⚡", "a startup session is marked");

        // Open from the drawer connects with the session's own terminal type.
        await app.OpenSavedAsync("dc");
        Term page = await VisibleTerminalAsync(app, "the opened session");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the opened session's connection");
        await page.RunAsync("echo term-$TERM");
        await page.WaitForAsync("term-xterm-direct");
    }
}
