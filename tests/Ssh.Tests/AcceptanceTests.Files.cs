using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using Forms = System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;

namespace Ssh.Tests;

/// <summary>The file tab's acceptance tests (PLAN.md 7.1).</summary>
public sealed partial class AcceptanceTests
{
    [TestCategory("Release")]
    [TestMethod]
    public async Task Files_opens_beside_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string folder = $"/tmp/acc-files-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{folder}/sub' && printf a > '{folder}/one.txt' && printf b > '{folder}/two.txt' && printf c > '{folder}/sub/back.txt'");
        try
        {
            int before = app.SshConnects(2222);
            await OpenFilesTabAsync(app);
            Assert.AreEqual(before, app.SshConnects(2222), "the file tab made no second connection");

            await NavigateAsync(app, "RemotePath", folder, "one.txt");
            await AppDriver.WaitAsync(
                () => app.AllText().Contains("one.txt", StringComparison.Ordinal) && app.AllText().Contains("two.txt", StringComparison.Ordinal),
                Short,
                "the folder's names");

            AutomationElement sub = Row(app, "RemoteFiles", "sub/");
            ((SelectionItemPattern)sub.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            sub.SetFocus();
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == folder + "/sub", Short, "Enter opens the folder");
            await app.KeyAsync(0x08);
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == folder, Short, "Backspace goes up");
            Assert.IsTrue(
                ((SelectionItemPattern)Row(app, "RemoteFiles", "sub/").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
                "the folder it came from is selected");

            IntPtr[] windowsBefore = app.TopLevelWindows();
            await app.OpenContextMenuAsync(app.Pills()[0]);
            await NewWindowAsync(app, windowsBefore, "the first pill's menu");
            AppDriver.Click(await app.WaitMenuItemAsync("Files (SFTP)", Short));
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "Files again keeps the one file tab");
            Assert.AreEqual("on", app.Pills()[1].Current.ItemStatus, "the file tab is active");

            string title = app.PillTitle(0);
            await app.ClosePillAsync(0);
            Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync(), "the terminal tab asks");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the terminal tab closes");

            // The server's pane still opens a folder.
            await NavigateAsync(app, "RemotePath", folder + "/sub", "back.txt");

            await app.ClosePillAsync(0);
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the file tab closes");
            Assert.IsFalse(app.IsShown("ConfirmText"), "the file tab closes without a question");
        }
        finally
        {
            // On the fixture's host: the terminal tab is closed by now, and a
            // command typed into it removed nothing (the 2026-12-14 slow-test
            // findings, B). A cleanup that fails must not hide the test's failure.
            try
            {
                _ = await FixtureHost.RunBashAsync($"sudo -n rm -rf '{folder}' 2>/dev/null || rm -rf '{folder}'");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                Trace.WriteLine($"cleanup of {folder} failed: {ex.Message}");
            }
        }
    }

    [TestMethod]
    public async Task A_file_tab_in_another_window_follows_its_terminal()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "modern", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("modern");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "modern connects");
        Term page = await app.ActiveTerminalAsync();
        string folder = $"/tmp/acc-files-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{folder}' && printf a > '{folder}/one.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "RemotePath", folder, "one.txt");
            string filePill = app.Pills()[1].Current.Name;
            app.BringToFront();
            await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front");
            await app.OpenSavedInNewTabAsync("b");  // wait 3 pills, connected
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short, "b connects in the first window");
            IntPtr[] before = app.AppWindowHandles();
            await app.ChordAsync(0x4E, ctrl: true, shift: true);
            AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
            double scale = app.Scale();
            (_, Rect secondRect) = StackWindows(app, second);
            await DragPillToAsync(app, filePill, TitleBarPoint(secondRect, scale), () => second.PillCount() == 1, "the file tab onto the second window", dragTrace);
            await AppDriver.WaitAsync(() => TraceLineCount(TraceText(dragTrace), "files loaded") == 2, Short, "the moved file tab is loaded in its new window");
            Assert.AreEqual(folder, second.Value("RemotePath"), "the moved file tab keeps its folder");
            app.BringToFront();
            await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front");
            await app.OpenContextMenuAsync(app.Pills()[0]);  // the terminal's menu, as Files_opens_beside_the_terminal opens it
            AppDriver.Click(await app.WaitMenuItemAsync("Files (SFTP)", Short));
            await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == second.MainWindowHandle, Short, "Files again brings the file tab's window forward");
            await AppDriver.PauseAsync(1000); // negative window: a wrongly opened second file tab would appear within it
            Assert.AreEqual(2, app.PillCount(), "no second file tab");
            string title = app.PillTitle(0);
            await app.ClosePillAsync(0);
            Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => TraceLineCount(TraceText(dragTrace), "files terminal closed") == 1, Short, "the file tab hears its terminal closed, across windows");
            await AppDriver.PauseAsync(1000); // the 500 ms check runs at least once
            Assert.IsFalse(second.Text("StatusLine").StartsWith("connection lost", StringComparison.Ordinal), "the file tab keeps working after its terminal closed");
            app.BringToFront();
            await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front again");
            await OpenFilesTabAsync(app);  // b's file tab, beside b
            await DragPillToAsync(app, app.Pills()[1].Current.Name, TitleBarPoint(secondRect, scale), () => second.PillCount() == 2, "b's file tab onto the second window", dragTrace);
            app.PostClose();
            _ = await app.WaitConfirmAsync(step: "closing the first window");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => TraceLineCount(TraceText(dragTrace), "files terminal closed") == 2, Short, "a window's × tells its terminals' file tabs in other windows");
        }
        finally
        {
            try
            {
                _ = await FixtureHost.RunBashAsync($"sudo -n rm -rf '{folder}' 2>/dev/null || rm -rf '{folder}'");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                Trace.WriteLine($"cleanup of {folder} failed: {ex.Message}");
            }
        }
    }


    [TestMethod]
    public async Task Closing_during_a_typed_copy_asks()
    {
        await using var relay = new TcpRelay(2222) { BytesPerSecond = 1024 * 1024 };
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = "127.0.0.1",
                    port = relay.Port,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-typed-close-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}' && head -c 50000000 /dev/zero > '{remote}/big.bin'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local); // empty: its rows are the old folder's, changed
            await NavigateAsync(app, "RemotePath", remote, "big.bin");

            Term console = await app.FilesTerminalAsync();
            console.Element.SetFocus();
            await console.TypeAsync("get big.bin\r");
            await AppDriver.WaitAsync(
                () => AppDriver.PillText(app.Pills()[1]).Contains("copying", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30),
                "the typed copy's badge");

            await app.ChordAsync(0x57, ctrl: true, shift: true);
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the typed copy's close question");
            StringAssert.StartsWith(app.Text("ConfirmText"), "stop the copy and close", app.Text("ConfirmText"));
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the typed copy");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task The_file_tab_keys_arrows_and_sftp_refusal()
    {
        // Part 1: The_keyboard_stays_where_it_was
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenFilesTabAsync(app);
        await AppDriver.WaitAsync(() => app.Get("RemoteFiles").Current.HasKeyboardFocus, Short, "the server's pane has the keyboard");

        Term console = await app.FilesTerminalAsync();
        console.Element.SetFocus();
        await AppDriver.WaitAsync(() => console.Element.Current.HasKeyboardFocus, Short, "the command line has the keyboard");

        await app.ChordAsync(0x09, ctrl: true);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the terminal tab");
        await app.ChordAsync(0x09, ctrl: true);
        await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus == "on", Short, "the file tab");

        await app.KeyAsync(0x51);
        await console.WaitForAsync("> q", Short);

        await app.KeyAsync(0x03);
        await app.ChordAsync(0x26, ctrl: true);
        await AppDriver.WaitAsync(() => PaneHasKeyboard(app, "RemoteFiles"), Short, "the pane has the keyboard");

        await app.ChordAsync(0x09, ctrl: true);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the terminal tab");
        await app.ChordAsync(0x09, ctrl: true);
        await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus == "on", Short, "the file tab");
        await app.KeyAsync(0x51);
        await AppDriver.PauseAsync(300); // A negative window: the command line must not get a new q.
        Assert.AreEqual(0, Occurrences(console.Text(), "> q"), "the command line did not get the key");
        Assert.IsTrue(PaneHasKeyboard(app, "RemoteFiles"), "the pane has the keyboard");

        // Part 2: The_command_lines_keys
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); }
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        if (Directory.Exists(Path.Combine(_directory, "files"))) Directory.Delete(Path.Combine(_directory, "files"), recursive: true);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "sessions.json"));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        string local2 = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local2);
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page2 = await app.ActiveTerminalAsync();
        string remote2 = $"/tmp/acc-keys-{Guid.NewGuid():N}";
        await page2.RunAsync($"mkdir -p '{remote2}/sub' && printf up > '{remote2}/up.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "RemotePath", remote2, "up.txt");

            Term console2 = await app.FilesTerminalAsync();
            console2.Element.SetFocus();
            await console2.TypeAsync("cd su");
            await console2.TabAsync();
            await console2.WaitForAsync("cd sub/", TimeSpan.FromSeconds(10));
            await console2.TypeAsync("\r");
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == $"{remote2}/sub", Short, "Tab completed the folder");
            await console2.TypeAsync("cd ..\r");
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == remote2, Short, "back in the server folder");

            SelectRow(app, "RemoteFiles", "up.txt");
            console2.Element.SetFocus();
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 copied", TimeSpan.FromSeconds(30), "F5 from the command line");

            console2.Element.SetFocus();
            await app.ChordAsync(0x26, ctrl: true, until: () => app.Get("RemoteFiles").Current.HasKeyboardFocus);
            await AppDriver.WaitAsync(() => app.Get("RemoteFiles").Current.HasKeyboardFocus, Short, "Ctrl+Up goes to the pane");
            await app.ChordAsync(0x28, ctrl: true, until: () => console2.Element.Current.HasKeyboardFocus);
            await AppDriver.WaitAsync(() => console2.Element.Current.HasKeyboardFocus, Short, "Ctrl+Down comes back");

            // The prompt is on screen since cd ..: the wait is for the one drawn
            // after pwd's answer. Enter draws a prompt for a moment before the
            // command runs, so the line above the last prompt must be an answer,
            // not the entered line (vetting L-14 b, V34-4).
            string prompt = $"{remote2}>";
            int promptsBefore = Occurrences(console2.Text(), prompt);
            int refusedBefore = Occurrences(console2.Text(), "no such command");
            bool Answered()
            {
                string text = console2.Text();
                string[] lines = [.. text.Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0)];
                int last = Array.FindLastIndex(lines, line => line.Contains(prompt, StringComparison.Ordinal));
                return Occurrences(text, prompt) > promptsBefore && last > 0 && !lines[last - 1].Contains(prompt, StringComparison.Ordinal);
            }

            await console2.TypeAsync("zzz");
            await app.ChordAsync(0x43, ctrl: true);
            await console2.TypeAsync("pwd\r");
            await AppDriver.WaitAsync(Answered, TimeSpan.FromSeconds(10), "the prompt after the line typed after Ctrl+C");
            Assert.AreEqual(refusedBefore, Occurrences(console2.Text(), "no such command"), "Ctrl+C dropped the typed line");
        }
        finally
        {
            await page2.RunAsync($"rm -rf '{remote2}'");
        }

        // Part 3: The_arrows_go_on_from_the_row
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); }
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        if (Directory.Exists(Path.Combine(_directory, "files"))) Directory.Delete(Path.Combine(_directory, "files"), recursive: true);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "sessions.json"));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        // Every part of this test types its own local folder, so no list holds
        // another part's files: target (the arrows), pane (the pane in use),
        // insert (Insert), fresh (another folder).
        string local = Path.Combine(_directory, "files", "target");
        string paneFolder = Path.Combine(_directory, "files", "pane");
        string insertFolder = Path.Combine(_directory, "files", "insert");
        string freshFolder = Path.Combine(_directory, "files", "fresh");
        Directory.CreateDirectory(Path.Combine(local, "sub"));
        File.WriteAllText(Path.Combine(local, "a.txt"), "a");
        File.WriteAllText(Path.Combine(local, "b.txt"), "b");
        File.WriteAllText(Path.Combine(local, "c.txt"), "c");
        File.WriteAllText(Path.Combine(local, "d.txt"), "d");
        Directory.CreateDirectory(paneFolder);
        Write(paneFolder, "pane.txt", "p"); // a row x\ (empty, where the pane comes from) lacks
        Directory.CreateDirectory(insertFolder);
        Write(insertFolder, "a", "a");
        Write(insertFolder, "b", "b");
        Write(insertFolder, "c", "c");
        Write(insertFolder, "d", "d");
        Write(insertFolder, "e", "e");
        Directory.CreateDirectory(Path.Combine(insertFolder, "x"));
        Directory.CreateDirectory(Path.Combine(freshFolder, "sub"));
        Write(Path.Combine(freshFolder, "sub"), "sub", "x");
        Write(Path.Combine(freshFolder, "sub"), "other.txt", "y");
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-arrows-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}' && printf up-copy > '{remote}/up.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local, "a.txt");

            SelectRow(app, "LocalFiles", "sub\\");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("LocalPath") == Path.Combine(local, "sub"), Short, "the folder opens");
            await app.KeyAsync(0x08); // VK_BACK
            await AppDriver.WaitAsync(() => app.Value("LocalPath") == local, Short, "back in the folder");
            await app.KeyAsync(0x28); // VK_DOWN
            await AppDriver.WaitAsync(() => IsSelected(app, "LocalFiles", "a.txt"), Short, "the row after the folder");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "a.txt"), "the row after the folder");
            Assert.IsFalse(IsSelected(app, "LocalFiles", "sub\\"), "not the folder, and not the top of the list");

            await app.ChordAsync(0x28, shift: true, until: () => IsSelected(app, "LocalFiles", "b.txt"));
            await app.ChordAsync(0x28, shift: true, until: () => IsSelected(app, "LocalFiles", "c.txt"));
            Assert.IsTrue(IsSelected(app, "LocalFiles", "a.txt"), "a stays in the selection");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "b.txt"), "b joins it");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "c.txt"), "c joins it");
            Assert.AreEqual(3, SelectedCount(app, "LocalFiles"), "a, b and c");

            await app.ChordAsync(0x26, shift: true, until: () => !IsSelected(app, "LocalFiles", "c.txt"));
            Assert.IsTrue(IsSelected(app, "LocalFiles", "a.txt"), "a is still selected");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "b.txt"), "b is still selected");
            Assert.IsFalse(IsSelected(app, "LocalFiles", "c.txt"), "c left the selection");
            Assert.AreEqual(2, SelectedCount(app, "LocalFiles"), "exactly a and b");

            await app.KeyAsync(0x28); // VK_DOWN
            await AppDriver.WaitAsync(() => SelectedCount(app, "LocalFiles") == 1, Short, "one row after Down");
            Assert.AreEqual(1, SelectedCount(app, "LocalFiles"), "Down leaves exactly one row");

            // Another folder starts fresh: nothing is selected in it.
            await NavigateAsync(app, "LocalPath", freshFolder); // only sub\, which target has too: its rows, changed
            SelectRow(app, "LocalFiles", "sub\\");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("LocalPath") == Path.Combine(freshFolder, "sub"), Short, "the folder opens");
            Assert.IsFalse(IsSelected(app, "LocalFiles", "sub"), "the file with the folder's name is not selected");
            Assert.IsFalse(IsSelected(app, "LocalFiles", "other.txt"), "nothing is selected in a new folder");

            // Insert marks rows and moves the keyboard down; marking a second time clears it.
            await NavigateAsync(app, "LocalPath", insertFolder, "a");
            FocusRow(app, "LocalFiles", "a");
            await app.KeyAsync(0x2D); // VK_INSERT
            await AppDriver.WaitAsync(() => IsSelected(app, "LocalFiles", "a"), Short, "a is marked");
            await app.KeyAsync(0x2D);
            await AppDriver.WaitAsync(() => IsSelected(app, "LocalFiles", "b"), Short, "b is marked");
            await AppDriver.WaitAsync(() => HasFocus(app, "LocalFiles", "c"), Short, "the keyboard on c");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "a"), "a is marked");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "b"), "b is marked");
            Assert.IsFalse(IsSelected(app, "LocalFiles", "c"), "c is not marked");
            Assert.IsTrue(HasFocus(app, "LocalFiles", "c"), "the keyboard moved to c");

            await app.KeyAsync(0x28);
            await app.KeyAsync(0x28);
            await app.KeyAsync(0x2D);
            await AppDriver.WaitAsync(() => IsSelected(app, "LocalFiles", "e"), Short, "e is marked");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "a"), "a stays marked");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "b"), "b stays marked");
            Assert.IsFalse(IsSelected(app, "LocalFiles", "d"), "d is not marked");

            // The arrows select the row they reach; Insert there marks it, and again unmarks it.
            SelectRow(app, "LocalFiles", "c");
            await app.KeyAsync(0x28); // VK_DOWN
            await AppDriver.WaitAsync(() => SelectedCount(app, "LocalFiles") == 1 && IsSelected(app, "LocalFiles", "d"), Short, "Down selects d");
            await app.KeyAsync(0x2D); // VK_INSERT
            await AppDriver.WaitAsync(() => HasFocus(app, "LocalFiles", "e"), Short, "the keyboard on e");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "d"), "Insert marks the row the arrow selected");
            await app.KeyAsync(0x26); // VK_UP
            await AppDriver.WaitAsync(() => HasFocus(app, "LocalFiles", "d"), Short, "the keyboard back on d");
            await app.KeyAsync(0x2D); // VK_INSERT
            await AppDriver.WaitAsync(() => !IsSelected(app, "LocalFiles", "d"), Short, "Insert unmarks a marked row");

            SelectRow(app, "LocalFiles", "a");
            await app.ChordAsync(0x28, shift: true, until: () => IsSelected(app, "LocalFiles", "b"));
            await app.KeyAsync(0x2D); // VK_INSERT
            await AppDriver.WaitAsync(() => !IsSelected(app, "LocalFiles", "b"), Short, "b is not marked");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "a"), "a is still marked");

            await app.KeyAsync(0x24); // VK_HOME
            await app.KeyAsync(0x28); // VK_DOWN, onto x\
            await app.KeyAsync(0x0D); // VK_RETURN
            await AppDriver.WaitAsync(() => app.Value("LocalPath").EndsWith("\\x", StringComparison.Ordinal), Short, "x opens");

            // The pane in use stays in use: F5 twice, the second after the file is gone.
            await NavigateAsync(app, "LocalPath", paneFolder, "pane.txt");
            await NavigateAsync(app, "RemotePath", remote, "up.txt");
            SelectRow(app, "RemoteFiles", "up.txt");
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 copied", TimeSpan.FromSeconds(30), "the copy here");
            File.Delete(Path.Combine(paneFolder, "up.txt"));

            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await AppDriver.WaitAsync(() => File.Exists(Path.Combine(paneFolder, "up.txt")), TimeSpan.FromSeconds(30), "the file is back");
            Assert.AreEqual("up-copy", File.ReadAllText(Path.Combine(paneFolder, "up.txt")), "the bytes are back");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }

        // Part 4: A_server_without_sftp_gets_a_notice
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); }
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        if (Directory.Exists(Path.Combine(_directory, "files"))) Directory.Delete(Path.Combine(_directory, "files"), recursive: true);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "sessions.json"));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "kbd",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2223,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await app.OpenSavedAsync("kbd");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Files (SFTP)", Short));
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the refusal notice");
        Assert.AreEqual("kbd: the server does not offer file transfer (SFTP)", app.Text("ConfirmText"));
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a notice has one action");
        Assert.AreEqual(1, app.Pills().Length, "a refusal opens no tab");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_command_line_and_the_panes_agree()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "down.txt"), "down");
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-console-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}/sub' && printf up > '{remote}/up.txt' && printf case > '{remote}/case.txt' && printf CASE > '{remote}/CASE.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local, "down.txt");
            await NavigateAsync(app, "RemotePath", remote, "up.txt");

            Term console = await app.FilesTerminalAsync();
            console.Element.SetFocus();
            await console.TypeAsync($"cd {remote}\r");
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == remote, Short, "cd moves the pane");
            await console.WaitForAsync($"{FixtureHost.Address}:{remote}>", TimeSpan.FromSeconds(10));

            SelectRow(app, "RemoteFiles", "case.txt");
            console.Element.SetFocus();
            await AppDriver.WaitAsync(() => console.Element.Current.HasKeyboardFocus, Short, "the command line has the keyboard");
            await console.TypeAsync("mkdir casedir\r");
            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "casedir/"), TimeSpan.FromSeconds(10), "the typed mkdir's row");
            Assert.IsTrue(IsSelected(app, "RemoteFiles", "case.txt"), "case.txt stays selected");
            Assert.IsFalse(IsSelected(app, "RemoteFiles", "CASE.txt"), "CASE.txt is another name");

            SelectRow(app, "RemoteFiles", "sub/");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == $"{remote}/sub", Short, "the folder opens");
            await console.WaitForAsync($"{remote}/sub>", TimeSpan.FromSeconds(10));

            console.Element.SetFocus();
            await console.TypeAsync($"lcd {local}\r");
            await AppDriver.WaitAsync(() => app.Value("LocalPath") == local, Short, "lcd moves this PC");

            await console.TypeAsync("put down.txt\r");
            await console.WaitForAsync("put down.txt: 1 copied", TimeSpan.FromSeconds(30));
            string shown = console.Text();
            int typedAt = shown.IndexOf("> put down.txt", StringComparison.Ordinal);
            int resultAt = shown.IndexOf("put down.txt: 1 copied", StringComparison.Ordinal);
            Assert.IsTrue(typedAt >= 0 && typedAt < resultAt, $"the line stays above its output: {shown}");
            using (var key = new PrivateKeyFile(Out("client_ed25519")))
            using (var ssh = new SshClient(FixtureHost.Address, 2222, "sshtest", key))
            {
                ssh.Connect();
                string listing = ServerRun(ssh, $"ls -A '{remote}/sub'");
                Assert.IsTrue(listing.Contains("down.txt", StringComparison.Ordinal), $"the server's sub: {listing}; pane='{app.Value("RemotePath")}'");
            }

            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "down.txt"), TimeSpan.FromSeconds(30), $"the server's pane shows it: path='{app.Value("RemotePath")}'");

            await console.TypeAsync("clear\r");
            await console.WaitForAsync($"{remote}/sub>", TimeSpan.FromSeconds(10));
            // The first put's line is still in the text read here: wait for a
            // second one, or rm is typed while this put still runs (nightly 520).
            int copiedBefore = Occurrences(console.Text(), "put down.txt: 1 copied");
            await app.KeyAsync(0x26);
            await app.KeyAsync(0x26);
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(
                () => Occurrences(console.Text(), "put down.txt: 1 copied") > copiedBefore,
                TimeSpan.FromSeconds(30),
                "the recalled put copies again");

            await console.TypeAsync("rm down.txt\r");
            try
            {
                await AppDriver.WaitAsync(() => !HasRow(app, "RemoteFiles", "down.txt"), TimeSpan.FromSeconds(30), "rm removes the row");
            }
            catch (TimeoutException ex)
            {
                // What the command line shows says whether rm ran, was refused or is still waiting (2026-12-09).
                string[] lines = console.Text().Split('\n');
                throw new TimeoutException(
                    $"{ex.Message}; the command line's last lines: {string.Join(" | ", lines.Where(line => line.Length > 0).TakeLast(8))}; status: {VisibleStatus(app)}",
                    ex);
            }

            await console.TypeAsync("exit\r");
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "exit closes the tab");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }
    }


    private static bool HasRow(AppDriver app, string listId, string name) =>
        app.Get(listId).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name)) is not null;

    /// <summary>Waits until the list shows the row: a tab shown again builds its rows a layout pass later.</summary>
    private static Task WaitRowAsync(AppDriver app, string listId, string name) =>
        AppDriver.WaitAsync(
            () => app.Find(listId)?.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name)) is not null,
            Short,
            $"{listId} shows {name}");

    /// <summary>
    /// A folder of 20,000 files, the file tab's outliers (nightly only): a
    /// reload while a folder opens, a reload with every row selected, a long
    /// listing that must not freeze the app, and closing the tab while an
    /// <c>rm -r</c> runs.
    /// </summary>
    [TestMethod]
    public async Task A_big_folder_stays_usable()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-big-{Guid.NewGuid():N}";
        using var key = new PrivateKeyFile(Out("client_ed25519"));
        using var ssh = new SshClient(FixtureHost.Address, 2222, "sshtest", key);
        ssh.Connect();
        try
        {
            await page.RunAsync($"mkdir -p '{remote}/big' && cd '{remote}/big' && seq -w 1 20000 | sed s/^/f/ | xargs touch; cd");
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "RemotePath", remote, "big/");

            // 1. A reload does not stop a folder that is opening: the folder on its way is read fresh.
            // Ctrl+R must come while big opens, so no wait for its listing here; f00001 is that wait.
            await NavigateAsync(app, "RemotePath", $"{remote}/big", listed: false);
            await app.ChordAsync(0x52, ctrl: true);
            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "f00001"), TimeSpan.FromSeconds(30), "its first file");

            // 2. A reload with all 20,000 rows selected keeps them and keeps the app
            // answering: the rows are built once and the selection is put back in one change.
            app.Get("RemoteFiles").SetFocus();
            await app.ChordAsync(0x41, ctrl: true);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("20000 selected", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "every file selected");
            _ = ServerRun(ssh, $"touch '{remote}/big/0new'");
            await app.ChordAsync(0x52, ctrl: true);
            var slowestReload = TimeSpan.Zero;
            await AppDriver.WaitAsync(
                () =>
                {
                    TimeSpan took = Ask(app);
                    if (took > slowestReload)
                    {
                        slowestReload = took;
                    }

                    return HasRow(app, "RemoteFiles", "0new");
                },
                TimeSpan.FromSeconds(60),
                "the reload's new file");
            Assert.IsLessThan(TimeSpan.FromSeconds(1), slowestReload, $"no answer during the reload took more than 1 s (slowest {slowestReload.TotalMilliseconds:F0} ms)");
            StringAssert.Contains(app.Text("StatusLine"), "20000 selected", "the reload kept the selection, and the new file is not in it");
            _ = ServerRun(ssh, $"rm '{remote}/big/0new'");

            // 3. A long listing does not freeze the app: every question is answered within a second.
            Term console = await app.FilesTerminalAsync();
            console.Element.SetFocus();
            await console.TypeAsync($"cd {remote}\r");
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == remote, TimeSpan.FromSeconds(10), "cd moves the pane");
            await console.WaitForAsync($"{FixtureHost.Address}:{remote}>", TimeSpan.FromSeconds(10));
            await console.TypeAsync("ls big\r");
            var slowest = TimeSpan.Zero;
            await AppDriver.WaitAsync(
                () =>
                {
                    TimeSpan took = Ask(app);
                    if (took > slowest)
                    {
                        slowest = took;
                    }

                    return console.Text().Contains("f20000", StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(60),
                "the listing's last name");
            Assert.IsLessThan(TimeSpan.FromSeconds(1), slowest, $"no answer took more than 1 s (slowest {slowest.TotalMilliseconds:F0} ms)");

            // 4. Closing the tab stops `rm`: the files stop going.
            await console.TypeAsync("rm -r big\r");
            await AppDriver.WaitAsync(() => 20000 - Left(ssh, $"{remote}/big") >= 20, TimeSpan.FromSeconds(30), "the files going");
            await app.ClosePillAsync(^1);
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "one pill is left");
            Assert.IsFalse(app.IsShown("ConfirmText"), "no question: rm is not a copy");
            await page.TypeAsync("echo still-$((5+5))\r");
            await page.WaitForAsync("still-10", TimeSpan.FromSeconds(10));
            // Wait until the count holds still for 300 ms (at most 5 s), in place
            // of a fixed 2 s: an rm that goes on never holds still, and the 1 s
            // window below fails it as before (the 2026-12-14 slow-test findings, B).
            long first = Left(ssh, $"{remote}/big");
            var settle = Stopwatch.StartNew();
            while (settle.Elapsed < TimeSpan.FromSeconds(5))
            {
                await AppDriver.PauseAsync(300);
                long now = Left(ssh, $"{remote}/big");
                if (now == first)
                {
                    break;
                }

                first = now;
            }

            await AppDriver.PauseAsync(1000); // A negative window, the same check again.
            long second = Left(ssh, $"{remote}/big");
            Assert.IsGreaterThan(0, second, "some files were still there when the tab closed");
            Assert.AreEqual(first, second, "the rm stopped with the tab");
        }
        finally
        {
            // The terminal may be busy with the rm, so the test removes the folder itself.
            _ = ServerRun(ssh, $"rm -rf '{remote}'");
        }
    }

    /// <summary>One question put to the app, and how long its answer took.</summary>
    private static TimeSpan Ask(AppDriver app)
    {
        var watch = Stopwatch.StartNew();
        _ = app.PillTitle(0);
        return watch.Elapsed;
    }

    /// <summary>How many of the folder's 20,000 names are left, counted on the server.</summary>
    private static int Left(SshClient ssh, string folder) =>
        int.Parse(ServerRun(ssh, $"ls -A '{folder}' 2>/dev/null | wc -l").Trim(), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Runs a command on the server once and returns its output. RunCommand
    /// already runs what it makes, so a further Execute ran each command twice
    /// (vetting V12-9).
    /// </summary>
    private static string ServerRun(SshClient ssh, string command)
    {
        using SshCommand run = ssh.CreateCommand(command);
        return run.Execute();
    }

    [TestMethod]
    public async Task The_file_panes_line_up()
    {
        string filesHome = Path.Combine(_directory, "files");
        Directory.CreateDirectory(filesHome);
        File.WriteAllText(Path.Combine(filesHome, new string('n', 60) + ".txt"), "x");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        // Three long keys (the Keyboard page's): the key row wraps inside the window.
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            { "keys": { "fileCopy": "Ctrl+Alt+Shift+PageUp", "fileMove": "Ctrl+Alt+Shift+PageDown", "fileDelete": "Ctrl+Alt+Shift+Insert" } }
            """);
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenFilesTabAsync(app);
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        app.Resize(900 * scale, 520 * scale);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);

        Rect window = app.Window.Current.BoundingRectangle;
        Rect local = app.Get("LocalPane").Current.BoundingRectangle;
        Rect remote = app.Get("RemotePane").Current.BoundingRectangle;
        Assert.AreEqual(local.Width, remote.Width, 1, "the panes are equally wide");
        Assert.AreEqual(8 * scale, remote.Left - local.Right, 1, "the panes are 8 apart");

        void Inside(string id)
        {
            Rect rect = app.Get(id).Current.BoundingRectangle;
            Assert.IsTrue(
                rect.Left >= window.Left - 1 && rect.Right <= window.Right + 1 &&
                rect.Top >= window.Top - 1 && rect.Bottom <= window.Bottom + 1,
                $"{id} is inside the window: {rect} in {window}");
        }

        foreach (string id in new[] { "LocalPane", "RemotePane", "LocalPath", "RemotePath", "LocalFiles", "RemoteFiles", "FilesRename", "FilesEdit", "FilesCopy", "FilesMove", "FilesNewFolder", "FilesDelete" })
        {
            Inside(id);
        }

        Assert.AreEqual("Ctrl+Alt+Shift+PageUp Copy", app.Text("FilesCopy"), "the key row names copy's key");
        Assert.IsTrue(
            app.Get("FilesDelete").Current.BoundingRectangle.Top > app.Get("FilesRename").Current.BoundingRectangle.Top,
            "the long keys wrap the row");
        Assert.AreEqual(
            app.Get("FilesRename").Current.BoundingRectangle.Height,
            app.Get("FilesDelete").Current.BoundingRectangle.Height,
            1,
            "the wrapped line is whole, not cut off by the bar");

        SelectRow(app, "LocalFiles", new string('n', 60) + ".txt");
        await app.KeyAsync(0x71);
        await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field");
        Inside("FilesName");
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => !app.IsShown("FilesName"), Short, "the key row is back");
        Assert.IsTrue(app.IsShown("FilesRename"), "the key row is back");

        foreach (string id in new[] { "LocalFiles", "RemoteFiles" })
        {
            var scroll = (ScrollPattern)app.Get(id).GetCurrentPattern(ScrollPattern.Pattern);
            Assert.IsFalse(scroll.Current.HorizontallyScrollable, $"{id} does not scroll sideways");
        }

        Assert.IsTrue(app.AllText().Contains(new string('n', 60), StringComparison.Ordinal), "the long name is shown");
        AutomationElement nameHeading = app.Get("LocalFiles").FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, "name"))
            ?? throw new AssertFailedException("the name heading");
        Assert.IsTrue(
            nameHeading.Current.BoundingRectangle.Right <= app.Get("LocalFiles").Current.BoundingRectangle.Right + 1,
            $"the name column fits its pane: {nameHeading.Current.BoundingRectangle} in {app.Get("LocalFiles").Current.BoundingRectangle}");
        Assert.IsTrue(
            app.Get("LocalFiles").Current.BoundingRectangle.Right <= local.Right + 1,
            "the long name does not push the columns out of the pane");

        Inside("FilesConsole");
        Rect console = app.Get("FilesConsole").Current.BoundingRectangle;
        Rect copy = app.Get("FilesCopy").Current.BoundingRectangle;
        AutomationElement statusLine = app.Window
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusLine"))
            .Cast<AutomationElement>()
            .First(status => !status.Current.IsOffscreen);
        Assert.IsTrue(console.Height >= 108 * scale, $"the command line is at least 108 high: {console}");
        Assert.IsTrue(console.Top >= copy.Bottom - 1, $"the command line is below the keys: {console} in {copy}");
        Assert.IsTrue(console.Bottom <= statusLine.Current.BoundingRectangle.Top + 1, "the command line is above the status");
        // Each edge is rounded to whole pixels: at 125 % the 6 is 7.5 and lands
        // up to 1.5 px off, so the tolerance is a pixel and a half there.
        double edge = scale % 1 == 0 ? 1 : 1.5;
        Assert.AreEqual(local.Left - (6 * scale), console.Left, edge, "the command line starts 6 left of the panes");
        Assert.AreEqual(remote.Right + (6 * scale), console.Right, edge, "the command line ends 6 right of the panes");

        string Headings(string id) => string.Join(",", app.Get(id)
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.HeaderItem))
            .Cast<AutomationElement>()
            .Where(heading => heading.Current.Name.Length > 0)
            .OrderBy(heading => heading.Current.BoundingRectangle.Left)
            .Select(heading => heading.Current.Name));
        Assert.AreEqual("name,size,changed", Headings("LocalFiles"), "this PC's headings");
        Assert.AreEqual("name,size,permissions,changed", Headings("RemoteFiles"), "the server's headings in the smallest window");
        app.Resize(1280 * scale, 840 * scale);
        await AppDriver.WaitAsync(() => Headings("RemoteFiles") == "name,size,permissions,owner,group,changed", Short, "the server's headings in a wide window");
        Assert.AreEqual("name,size,changed", Headings("LocalFiles"), "this PC's headings stay");
        app.Resize(900 * scale, 520 * scale);
        await AppDriver.WaitAsync(() => Headings("RemoteFiles") == "name,size,permissions,changed", Short, "owner and group go again");
    }

    [TestMethod]
    public async Task A_file_tab_waits_for_its_terminal()
    {
        await using var relay = new TcpRelay(2222);
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "relay",
                    folder = string.Empty,
                    host = "127.0.0.1",
                    port = relay.Port,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync(env: new Dictionary<string, string>
        {
            ["SSH_RECONNECT_INTERVAL"] = "1",
            ["SSH_OPEN_EDITOR"] = Path.Combine(_directory, "opened.txt"),
            ["SSH_EDIT_DIR"] = Path.Combine(_directory, "edit"),
        });
        await app.OpenSavedAsync("relay");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();

        // A file being edited here survives the reconnect: its next save goes to the new connection.
        // A folder of its own, so the pane has one row to find.
        string folder = $"/tmp/acc-edit-{Guid.NewGuid():N}";
        string name = $"acc-edit-{Guid.NewGuid():N}.txt";
        string opened = Path.Combine(_directory, "opened.txt");
        await page.RunAsync($"mkdir -p '{folder}' && printf before > '{folder}/{name}' && printf 'echo hi' > '{folder}/run.bat' && printf 'cre%s\n' ated");
        await page.WaitForAsync("created", TimeSpan.FromSeconds(10));
        await OpenFilesTabAsync(app);
        await NavigateAsync(app, "RemotePath", folder, name);
        SelectRow(app, "RemoteFiles", name);
        await app.KeyAsync(0x73); // F4
        await AppDriver.WaitAsync(() => File.Exists(opened) && File.ReadAllText(opened).Length > 0, Short, "the editor opens");
        string copy = OpenedLines(opened)[0].Split('\t')[1];
        Assert.AreEqual("(default)", OpenedLines(opened)[0].Split('\t')[0], "a text file opens as Windows has it");

        // A type Windows would run is edited, never opened (PLAN.md 7.1).
        await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "run.bat"), Short, "the script in the pane");
        SelectRow(app, "RemoteFiles", "run.bat");
        await app.KeyAsync(0x73); // F4
        await AppDriver.WaitAsync(() => OpenedLines(opened).Length >= 2, Short, "the script opens too");
        string how = OpenedLines(opened)[1].Split('\t')[0];
        Assert.IsTrue(how is "(edit)" or "(notepad)", $"a script from the server is edited, never run: {how}");

        relay.Drop();
        await AppDriver.WaitAsync(
            () => VisibleStatus(app).StartsWith("connection lost · waiting for", StringComparison.Ordinal),
            Short,
            "the file tab waits");
        await AppDriver.WaitAsync(
            () => VisibleStatus(app).StartsWith("connected", StringComparison.Ordinal) && app.Value("RemotePath") == folder,
            TimeSpan.FromSeconds(30),
            "the file tab comes back in the same folder");

        File.WriteAllText(copy, "after");
        await AppDriver.WaitAsync(() => VisibleStatus(app).StartsWith($"{name} saved to 127.0.0.1 · ", StringComparison.Ordinal), TimeSpan.FromSeconds(15), "a save after the reconnect goes to the server");
        AppDriver.Click(app.Pills()[0]);
        await page.RunAsync($"test \"$(cat '{folder}/{name}')\" = after && printf 'up%s\n' loaded; rm -rf '{folder}'");
        await page.WaitForAsync("uploaded", TimeSpan.FromSeconds(15));
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task F5_copies_both_ways()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "down.txt"), "down-copy");
        string syncHere = Path.Combine(local, "sync");
        Directory.CreateDirectory(syncHere);
        File.WriteAllText(Path.Combine(syncHere, "old.txt"), "here");
        File.WriteAllText(Path.Combine(syncHere, "new.txt"), "here");
        var hereTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(syncHere, "old.txt"), hereTime);
        File.SetLastWriteTimeUtc(Path.Combine(syncHere, "new.txt"), hereTime);
        string[] kept = [.. Enumerable.Range(1, 6).Select(number => Path.Combine(local, "kept", $"{number}.txt"))];
        Directory.CreateDirectory(Path.Combine(local, "kept"));
        foreach (string file in kept)
        {
            File.WriteAllText(file, "mine");
        }

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-f5-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}' && printf up-copy > '{remote}/up.txt' && mkdir -p '{remote}/sync' && printf old > '{remote}/sync/old.txt' && printf new > '{remote}/sync/new.txt' && touch -d '2020-01-01' '{remote}/sync/old.txt' && touch -d '2030-01-01' '{remote}/sync/new.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local, "down.txt");
            await NavigateAsync(app, "RemotePath", remote, "up.txt");

            SelectRow(app, "RemoteFiles", "up.txt");
            await app.KeyAsync(0x74); // VK_F5
            await StartCopyDialogAsync(app);
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 copied", TimeSpan.FromSeconds(30), "the copy here");
            Assert.AreEqual("up-copy", File.ReadAllText(Path.Combine(local, "up.txt")), "the bytes on this PC");
            // The positive control: the row the copy added is listed. Then a
            // negative window, as "not selected" holds before anything settles
            // (vetting L-21, V56-6).
            await WaitRowAsync(app, "LocalFiles", "up.txt");
            await AppDriver.PauseAsync(300); // A negative window: a selection the copy's listing would make has landed by now.
            Assert.IsFalse(IsSelected(app, "LocalFiles", "up.txt"), "the copied file is not selected here");

            await app.KeyAsync(0x09); // Tab to this PC
            SelectRow(app, "LocalFiles", "down.txt");
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 copied", TimeSpan.FromSeconds(30), "the copy to the server");

            // The panes notice changes on their own: a file another program makes
            // here shows without Ctrl+R, and one the shell makes on the server shows
            // when the file tab is shown again.
            Assert.IsFalse(HasRow(app, "LocalFiles", "made-here.txt"), "not there before it is made");
            File.WriteAllText(Path.Combine(local, "made-here.txt"), "here");
            await WaitRowAsync(app, "LocalFiles", "made-here.txt");

            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"cat '{remote}/down.txt' && touch '{remote}/made-there.txt'");
            await page.WaitForAsync("down-copy", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);
            await WaitRowAsync(app, "RemoteFiles", "made-there.txt");

            await WaitRowAsync(app, "RemoteFiles", "up.txt");
            SelectRow(app, "RemoteFiles", "up.txt");
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            string question = await app.WaitConfirmAsync();
            StringAssert.StartsWith(question, $"up.txt is already in {local}", question);
            string[] ids = ["ConfirmYesButton", "ConfirmMore1", "ConfirmMore2", "ConfirmMore3", "ConfirmMore4", "ConfirmCancelButton"];
            string[] labels = ["Overwrite", "Skip", "Overwrite All", "Skip All", "Overwrite Older", "Cancel"];
            Rect text = app.Get("ConfirmText").Current.BoundingRectangle;
            Rect[] rects = [.. ids.Select(id => app.Get(id).Current.BoundingRectangle)];
            for (int i = 0; i < ids.Length; i++)
            {
                Assert.AreEqual(labels[i], app.Get(ids[i]).Current.Name, $"{ids[i]} says {labels[i]}");
                Assert.IsTrue(rects[i].Top >= text.Bottom - 1, $"{ids[i]} is under the text: {rects[i]} text={text}");
                Assert.IsTrue(Math.Abs(rects[i].Top - rects[0].Top) <= 1, $"{ids[i]} shares the row: {rects[i].Top} vs {rects[0].Top}");
                if (i > 0)
                {
                    Assert.IsTrue(rects[i].Left >= rects[i - 1].Right - 1, $"{ids[i]} follows {ids[i - 1]}: {rects[i]} after {rects[i - 1]}");
                }
            }

            Rect window = app.Window.Current.BoundingRectangle;
            foreach (string id in new[] { "ConfirmYesButton", "ConfirmMore1", "ConfirmMore2", "ConfirmMore3", "ConfirmMore4", "ConfirmCancelButton" })
            {
                Rect rect = app.Get(id).Current.BoundingRectangle;
                Assert.IsTrue(
                    rect.Left >= window.Left - 1 && rect.Right <= window.Right + 1 &&
                    rect.Top >= window.Top - 1 && rect.Bottom <= window.Bottom + 1,
                    $"{id} is inside the window: {rect} in {window}");
            }

            AppDriver.Click(app.Get("ConfirmMore1")); // Skip
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 skipped (already there)", TimeSpan.FromSeconds(30), "the second copy skips");

            SelectRow(app, "RemoteFiles", "up.txt");
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await app.WaitConfirmAsync();
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"printf newer > '{remote}/up.txt' && printf 'upda%s\\n' ted");
            await page.WaitForAsync("updated", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 copied", TimeSpan.FromSeconds(30), "the overwrite copies");
            Assert.AreEqual("newer", File.ReadAllText(Path.Combine(local, "up.txt")), "the bytes copied are the ones there now");

            // Overwrite Older replaces only a newer file: the server's new.txt is
            // 2030 and its old.txt 2020; both copies here are 2025 (made before the
            // panes first listed them).
            await WaitRowAsync(app, "RemoteFiles", "sync/");
            SelectRow(app, "RemoteFiles", "sync/");
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await app.WaitConfirmAsync();
            AppDriver.Click(app.Get("ConfirmMore4"));
            await AppDriver.WaitAsync(
                () => app.Text("FilesProgress") == "1 copied · 1 skipped (not newer)",
                TimeSpan.FromSeconds(30),
                "Overwrite Older copies only the newer file");
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(syncHere, "new.txt")), "the newer server file replaced the old copy");
            Assert.AreEqual("here", File.ReadAllText(Path.Combine(syncHere, "old.txt")), "the older server file did not");

            // Skip with Tab, Tab, Enter, quicker than the questions come: a Tab that
            // lands beside a card, or is undone in it, must not make Enter overwrite.
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"mkdir '{remote}/kept' && for i in 1 2 3 4 5 6; do printf theirs > '{remote}/kept/'$i.txt; done; printf 'kep%s\\n' t");
            await page.WaitForAsync("kept", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);
            await WaitRowAsync(app, "RemoteFiles", "kept/");
            SelectRow(app, "RemoteFiles", "kept/");
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await app.WaitConfirmAsync();
            for (int round = 0; round < 12 && !app.Text("FilesProgress").Contains("6 ", StringComparison.Ordinal); round++)
            {
                await AppDriver.PauseAsync(1100); // Read first: the card takes no key that is typed on into it.
                for (int key = 0; key < 9; key++)
                {
                    await app.KeyAsync(key % 3 == 2 ? 0x0D : 0x09);
                }
            }

            Assert.AreEqual("mine mine mine mine mine mine", string.Join(' ', kept.Select(File.ReadAllText)), $"no file was overwritten: {app.Text("FilesProgress")}");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task The_file_keys_work()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "note.txt"), "note");
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "editor": "C:\\Tools\\edit.exe" }""");
        string opened = Path.Combine(_directory, "opened.txt");
        string edits = Path.Combine(_directory, "edit");
        await using AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_OPEN_EDITOR"] = opened,
            ["SSH_EDIT_DIR"] = edits,
        });
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-keys-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}' && printf move > '{remote}/move.txt' && printf keep > '{remote}/keep.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local, "note.txt");
            await NavigateAsync(app, "RemotePath", remote, "move.txt");

            // The selection is set after the row is built: wait for it rather
            // than read it once (vetting L-21, V56-6).
            await app.KeyAsync(0x76);
            await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field for the new folder");
            app.SetValue("FilesName", "new");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "new/"), Short, "the new folder");
            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "new/") && IsSelected(app, "RemoteFiles", "new/"), Short, "the new folder is selected");

            await app.KeyAsync(0x71);
            await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field for the rename");
            app.SetValue("FilesName", "old");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "old/"), Short, "the renamed folder");
            Assert.IsFalse(HasRow(app, "RemoteFiles", "new/"), "the old name is gone");
            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "old/") && IsSelected(app, "RemoteFiles", "old/"), Short, "the new name is selected");

            await app.KeyAsync(0x76);
            await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field for the second new folder");
            app.SetValue("FilesName", "old");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => VisibleStatus(app) == "old: already there", Short, "the existing name is refused");
            Assert.AreEqual("old: already there", VisibleStatus(app), "the refusal text");

            await app.KeyAsync(0x76);
            await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field for the folder the rename needs");
            app.SetValue("FilesName", "new");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => HasRow(app, "RemoteFiles", "new/"), Short, "the folder for the rename refusal");

            await app.KeyAsync(0x71);
            await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field for the rename refusal");
            app.SetValue("FilesName", "old");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => VisibleStatus(app) == "old: already there", Short, "the rename refuses an existing name");
            Assert.AreEqual("old: already there", VisibleStatus(app), "the rename refusal text");
            Assert.IsTrue(HasRow(app, "RemoteFiles", "new/"), "the refused rename did nothing");

            await app.KeyAsync(0x71);
            await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field for the cancelled rename");
            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("FilesName"), Short, "the key row is back");
            Assert.IsTrue(app.IsShown("FilesRename"), "the key row is back");
            Assert.IsTrue(PaneHasKeyboard(app, "RemoteFiles"), "the pane has the keyboard");

            await app.KeyAsync(0x09);
            await AppDriver.WaitAsync(() => PaneHasKeyboard(app, "LocalFiles"), Short, "the local pane has the keyboard");
            SelectRow(app, "LocalFiles", "note.txt");
            await app.KeyAsync(0x71);
            await AppDriver.WaitAsync(() => app.IsShown("FilesName"), Short, "the name field here");
            app.SetValue("FilesName", "Note.txt");
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => HasRow(app, "LocalFiles", "Note.txt"), Short, "the renamed file");
            Assert.AreEqual("Note.txt", Path.GetFileName(Directory.GetFiles(local, "Note.txt").Single()), "the name changed only in case");

            SelectRow(app, "RemoteFiles", "old/");
            await app.KeyAsync(0x77);
            Assert.AreEqual(
                $"delete old and everything in it from {FixtureHost.Address}? it cannot be undone",
                await app.WaitConfirmAsync(),
                "the delete question");
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Rect filePill = Dip(app.Pills()[1].Current.BoundingRectangle, scale);
            Assert.IsTrue(Math.Abs(Card(app).Left - filePill.Left) <= 4, $"the card starts under the file tab's pill: {Card(app)} in {filePill}");
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
            Assert.IsTrue(HasRow(app, "RemoteFiles", "old/"), "Cancel keeps the folder");

            await app.KeyAsync(0x77);
            await app.WaitConfirmAsync();
            SelectRow(app, "RemoteFiles", "new/");
            app.ConfirmYes();
            await AppDriver.WaitAsync(
                () => app.Window
                    .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusLine"))
                    .Cast<AutomationElement>()
                    .Any(status => status.Current.Name == "the selection changed · nothing deleted"),
                Short,
                "the changed selection is refused");
            Assert.IsTrue(HasRow(app, "RemoteFiles", "old/"), "the folder asked about is still there");
            Assert.IsTrue(HasRow(app, "RemoteFiles", "new/"), "the other folder is still there");

            SelectRow(app, "RemoteFiles", "old/");
            await app.KeyAsync(0x77);
            await app.WaitConfirmAsync();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 deleted", Short, "the delete");
            await AppDriver.WaitAsync(() => !HasRow(app, "RemoteFiles", "old/"), Short, "the deleted folder is gone");
            Assert.IsTrue(HasRow(app, "RemoteFiles", "new/"), "the other folder stays");

            SelectRow(app, "RemoteFiles", "move.txt");
            await app.KeyAsync(0x75);
            await StartCopyDialogAsync(app);
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 moved", Short, "the move");
            await AppDriver.WaitAsync(() => HasRow(app, "LocalFiles", "move.txt"), Short, "the moved file is here");
            Assert.AreEqual("move", File.ReadAllText(Path.Combine(local, "move.txt")), "the moved bytes");
            await AppDriver.WaitAsync(() => !HasRow(app, "RemoteFiles", "move.txt"), TimeSpan.FromSeconds(10), "the moved row is gone");
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"test -e '{remote}/move.txt' || printf 'no%s\\n' where");
            await page.WaitForAsync("nowhere", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);

            await WaitRowAsync(app, "RemoteFiles", "new/");
            SelectRow(app, "RemoteFiles", "new/");
            await app.OpenContextMenuAsync(Row(app, "RemoteFiles", "new/"));
            AppDriver.Click(await app.WaitMenuItemAsync("New Folder", Short));
            await AppDriver.WaitAsync(() => app.Get("FilesName").Current.HasKeyboardFocus, Short, "the name field from the menu");
            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("FilesName"), Short, "the name row gone");

            SelectRow(app, "RemoteFiles", "new/");
            await app.KeyAsync(0x2D); // Insert: mark new/, cursor keep
            await app.KeyAsync(0x2D); // Insert: mark keep
            await app.KeyAsync(0x5D); // VK_APPS: the menu key, which does not move the focus
            AutomationElement rename = await app.WaitMenuItemAsync("Rename", Short);
            AutomationElement edit = await app.WaitMenuItemAsync("Edit", Short);
            AutomationElement delete = await app.WaitMenuItemAsync("Delete", Short);
            Assert.IsTrue(rename.Current.IsEnabled, "Rename takes several");
            Assert.IsFalse(edit.Current.IsEnabled, "Edit needs exactly one file");
            Assert.IsTrue(delete.Current.IsEnabled, "Delete takes several");
            await app.KeyAsync(0x1B);

            SelectRow(app, "RemoteFiles", "keep.txt");
            await app.KeyAsync(0x73); // F4
            await AppDriver.WaitAsync(() => File.Exists(opened) && File.ReadAllText(opened).Length > 0, Short, "the editor opens");
            string[] line = OpenedLines(opened)[0].Split('\t');
            Assert.AreEqual(@"C:\Tools\edit.exe", line[0], "the editor from Settings");
            string copy = line[1];
            Assert.AreEqual("keep.txt", Path.GetFileName(copy), "the copy keeps the name");
            Assert.IsTrue(copy.StartsWith(edits + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), $"the copy is under SSH_EDIT_DIR: {copy}");
            Assert.AreEqual("keep", File.ReadAllText(copy), "the server's bytes");
            Assert.AreEqual($"editing keep.txt · each save goes back to {FixtureHost.Address}", VisibleStatus(app), "the editing status");

            File.WriteAllText(copy, "kept");
            await AppDriver.WaitAsync(() => VisibleStatus(app).StartsWith($"keep.txt saved to {FixtureHost.Address} · ", StringComparison.Ordinal), Short, "the save is uploaded");
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"test \"$(cat '{remote}/keep.txt')\" = kept && printf 'up%s\n' loaded; printf other > '{remote}/keep.txt'");
            await page.WaitForAsync("uploaded", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);

            File.WriteAllText(copy, "mine");
            Assert.AreEqual(
                $"keep.txt changed on {FixtureHost.Address} since it was opened here · replace it with your copy?",
                await app.WaitConfirmAsync(),
                "the conflict question");
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
            File.WriteAllText(copy, "mine2");
            await app.WaitConfirmAsync();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => VisibleStatus(app).StartsWith($"keep.txt saved to {FixtureHost.Address} · ", StringComparison.Ordinal), Short, "Yes uploads");
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"test \"$(cat '{remote}/keep.txt')\" = mine2 && printf 'rep%s\n' laced");
            await page.WaitForAsync("replaced", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);

            await WaitRowAsync(app, "RemoteFiles", "keep.txt");
            SelectRow(app, "RemoteFiles", "keep.txt");
            await app.KeyAsync(0x73);
            await AppDriver.WaitAsync(() => OpenedLines(opened).Length == 2, Short, "F4 again opens the editor again");
            Assert.AreEqual(copy, OpenedLines(opened)[1].Split('\t')[1], "the same copy, nothing downloaded");

            await app.KeyAsync(0x09);
            await AppDriver.WaitAsync(() => PaneHasKeyboard(app, "LocalFiles"), Short, "the local pane for F4 here");
            SelectRow(app, "LocalFiles", "Note.txt");
            await app.KeyAsync(0x73);
            await AppDriver.WaitAsync(() => OpenedLines(opened).Length == 3, Short, "F4 here opens the editor");
            Assert.AreEqual(Path.Combine(local, "Note.txt"), OpenedLines(opened)[2].Split('\t')[1], "a file here opens where it is");

            // A copy whose save was cancelled is the user's work: closing the
            // tab asks for it, and Save and Close uploads it (vetting F-7).
            string closeText = $"keep.txt is not saved to {FixtureHost.Address} yet · save it and close the tab?";
            string conflictText = $"keep.txt changed on {FixtureHost.Address} since it was opened here · replace it with your copy?";
            string cancelledLine = $"keep.txt was not saved to {FixtureHost.Address} · the save was cancelled";
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"printf other2 > '{remote}/keep.txt' && printf 'ch%s\n' anged");
            await page.WaitForAsync("changed", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);
            File.WriteAllText(copy, "local"); // as long as "mine2", the last upload
            await WaitQuestionAsync(app, conflictText, "the changed question before the close");
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => VisibleStatus(app) == cancelledLine, Short, "nothing uploaded");
            await app.ClosePillAsync(1);
            await WaitQuestionAsync(app, closeText, "the close question names the unsent edit");
            app.ConfirmYes();
            await WaitQuestionAsync(app, conflictText, "the conflict rule still applies at close");
            // The close path's own end is what is waited for: its key-trace
            // line (kept or closed) is written once its save has answered, and
            // there is none before this Cancel (F6-2).
            int closesBefore = CountTraceLines(app.KeyTracePath, " save-and-close ");
            int keptBefore = CountTraceLines(app.KeyTracePath, " save-and-close kept");
            app.ConfirmCancel();
            await AppDriver.WaitAsync(
                () => CountTraceLines(app.KeyTracePath, " save-and-close ") == closesBefore + 1,
                Short,
                "the Save and Close has ended");
            Assert.AreEqual(keptBefore + 1, CountTraceLines(app.KeyTracePath, " save-and-close kept"), "the tab stays open after a cancelled save");
            Assert.HasCount(2, app.Pills(), "the file tab is still in the strip");
            Assert.IsTrue(File.Exists(copy), "the copy stays on disk");
            Assert.AreEqual(cancelledLine, VisibleStatus(app), "the tab's line names the edit left behind");

            // Closing again asks again, and now also offers Close Without
            // Saving, as a save failed (F6-1); this time Yes uploads and closes.
            await app.ClosePillAsync(1);
            await WaitQuestionAsync(app, closeText, "the close question asks again");
            Assert.AreEqual("Close Without Saving", app.Text("ConfirmMore1"), "after a failed save the close question offers Close Without Saving");
            app.ConfirmYes();
            await WaitQuestionAsync(app, conflictText, "the conflict question at the second close");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the second Save and Close closes the tab");
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"test \"$(cat '{remote}/keep.txt')\" = local && printf 'ke%st\\n' p");
            await page.WaitForAsync("kept", TimeSpan.FromSeconds(10));

            // Close Without Saving closes the tab, keeps the copy and lists the
            // edit for the next start, as logoff does (F6-1).
            string unsentList = Path.Combine(edits, "unsent-edits.json");
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local, "Note.txt");
            await NavigateAsync(app, "RemotePath", remote, "keep.txt");
            SelectRow(app, "RemoteFiles", "keep.txt");
            int leftOpened = OpenedLines(opened).Length;
            await app.KeyAsync(0x73);
            await AppDriver.WaitAsync(() => OpenedLines(opened).Length == leftOpened + 1, Short, "the editor opens for Close Without Saving");
            string leftCopy = OpenedLines(opened)[leftOpened].Split('\t')[1];
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"printf other3 > '{remote}/keep.txt' && printf 'ch%s\\n' anged3");
            await page.WaitForAsync("changed3", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);
            File.WriteAllText(leftCopy, "left");
            await WaitQuestionAsync(app, conflictText, "the changed question before Close Without Saving");
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => VisibleStatus(app) == cancelledLine, Short, "the save before Close Without Saving was cancelled");
            await app.ClosePillAsync(1);
            await WaitQuestionAsync(app, closeText, "the close question with Close Without Saving");
            Assert.AreEqual("Close Without Saving", app.Text("ConfirmMore1"), "the close question offers Close Without Saving");
            AppDriver.Click(app.Get("ConfirmMore1"));
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "Close Without Saving closes the tab");
            Assert.AreEqual("left", File.ReadAllText(leftCopy), "Close Without Saving keeps the copy");
            Assert.AreEqual(
                leftCopy,
                JsonSerializer.Deserialize<Ssh.App.UnsentEdit[]>(File.ReadAllText(unsentList))?.SingleOrDefault()?.Copy,
                "Close Without Saving lists the edit for the next start");

            // Logoff cannot ask: the next start names the unsent edits, the one
            // Close Without Saving listed too, and deletes the list (T67-7).
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local, "Note.txt");
            await NavigateAsync(app, "RemotePath", remote, "keep.txt");
            SelectRow(app, "RemoteFiles", "keep.txt");
            int logoffOpened = OpenedLines(opened).Length;
            await app.KeyAsync(0x73);
            await AppDriver.WaitAsync(() => OpenedLines(opened).Length == logoffOpened + 1, Short, "the editor opens for logoff");
            string logoffCopy = OpenedLines(opened)[logoffOpened].Split('\t')[1];
            File.WriteAllText(logoffCopy, "logoff");
            await app.EndWindowsSessionAsync();

            // Eight days pass: the start's clean-up takes an old copy, never one it still has to tell about.
            string sentCopy = Path.Combine(edits, "zz-sent", "sent.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(sentCopy)!);
            File.WriteAllText(sentCopy, "sent");
            foreach (string aged in new[] { sentCopy, leftCopy, logoffCopy })
            {
                File.SetLastWriteTimeUtc(aged, DateTime.UtcNow.AddDays(-8));
                Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(aged)!, DateTime.UtcNow.AddDays(-8));
            }

            await using AppDriver reopened = await StartAsync(new Dictionary<string, string>
            {
                ["SSH_OPEN_EDITOR"] = opened,
                ["SSH_EDIT_DIR"] = edits,
            });
            await AppDriver.WaitAsync(() => reopened.IsShown("ConfirmText"), Short, "the logoff notice");
            Assert.AreEqual("2 edits were not saved to the server", reopened.Text("ConfirmText"), "logoff adds its unsent edit to the one Close Without Saving listed");
            await reopened.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !reopened.IsShown("ConfirmText"), Short, "the logoff notice is dismissed");
            Assert.IsFalse(File.Exists(unsentList), "the list is gone after it is shown");
            await AppDriver.WaitAsync(() => !File.Exists(sentCopy), Short, "the clean-up ran");
            Assert.AreEqual("left logoff", $"{File.ReadAllText(leftCopy)} {File.ReadAllText(logoffCopy)}", "the unsent edits are still there");
            Assert.IsTrue(
                new[] { leftCopy, logoffCopy }.All(copy => Directory.GetLastWriteTimeUtc(Path.GetDirectoryName(copy)!) > DateTime.UtcNow.AddDays(-1)),
                "and the next start keeps them too: a week from the notice");

            // The window's close question counts the unsent edit; Save and
            // Close uploads it before the window closes (T67-7). The watcher's
            // own upload is cancelled first, so only the window's save can have
            // sent it (F6-3).
            await reopened.OpenSavedAsync("modern");
            await AppDriver.WaitAsync(() => reopened.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the reopened tab connects");
            Term reopenedPage = await reopened.ActiveTerminalAsync();
            await OpenFilesTabAsync(reopened);
            await NavigateAsync(reopened, "LocalPath", local, "Note.txt");
            await NavigateAsync(reopened, "RemotePath", remote, "keep.txt");
            SelectRow(reopened, "RemoteFiles", "keep.txt");
            int windowOpened = OpenedLines(opened).Length;
            await reopened.KeyAsync(0x73);
            await AppDriver.WaitAsync(() => OpenedLines(opened).Length == windowOpened + 1, Short, "the editor opens for the window close");
            string windowCopy = OpenedLines(opened)[windowOpened].Split('\t')[1];
            AppDriver.Click(reopened.Pills()[0]);
            await reopenedPage.RunAsync($"printf other4 > '{remote}/keep.txt' && printf 'ch%s\\n' anged4");
            await reopenedPage.WaitForAsync("changed4", TimeSpan.FromSeconds(10));
            AppDriver.Click(reopened.Pills()[1]);
            File.WriteAllText(windowCopy, "window");
            await WaitQuestionAsync(reopened, conflictText, "the watcher's question before the window close");
            reopened.ConfirmCancel();
            await AppDriver.WaitAsync(() => VisibleStatus(reopened) == cancelledLine, Short, "the watcher uploaded nothing");
            reopened.PostClose();
            await WaitQuestionAsync(reopened, "1 session open, 1 edit not saved · save and close all?", "the window's close question saves the edit");
            Assert.AreEqual("Save and Close", reopened.Get("ConfirmYesButton").Current.Name, "the action saves");
            Assert.AreEqual("Close Without Saving", reopened.Text("ConfirmMore1"), "after a failed save the window's question offers Close Without Saving");
            reopened.ConfirmYes();
            await WaitQuestionAsync(reopened, conflictText, "the conflict question at the window close");
            reopened.ConfirmYes();
            await AppDriver.WaitAsync(() => reopened.HasExited, Short, "Save and Close closes the window");

            // The window's Save and Close uploaded the edit: read on the fixture's
            // host, not through a third app start and a login (the 2026-12-14
            // slow-test findings, B). The finally removes the folder.
            string saved = string.Empty;
            var savedWatch = Stopwatch.StartNew();
            // The folder is sshtest's, 770: the fixture host's own user reads it
            // through sudo where it has it (WSL), as before where it is in the group.
            while ((saved = (await FixtureHost.RunBashAsync($"sudo -n cat '{remote}/keep.txt' 2>/dev/null || cat '{remote}/keep.txt'")).Trim()) != "window" && savedWatch.Elapsed < TimeSpan.FromSeconds(10))
            {
                await AppDriver.PauseAsync(250);
            }

            Assert.AreEqual("window", saved, "the window's Save and Close uploaded the edit");
        }
        finally
        {
            // Through the fixture's host: the LXC container, or WSL without it
            // (F6-10); a cleanup that fails must not hide the test's failure.
            try
            {
                _ = await FixtureHost.RunBashAsync($"sudo -n rm -rf '{remote}' 2>/dev/null || rm -rf '{remote}'");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                Trace.WriteLine($"cleanup of {remote} failed: {ex.Message}");
            }
        }

        // The card shows this text: a wait for the card alone can return on the
        // card it replaces (F6-10).
        static async Task WaitQuestionAsync(AppDriver driver, string text, string step)
        {
            await AppDriver.WaitAsync(() => driver.IsShown("ConfirmCancelButton") && driver.Text("ConfirmText") == text, Short, step);
            Assert.AreEqual(text, await driver.WaitConfirmAsync(step), step);
        }
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task Files_drag_between_the_panes()
    {
        RealInput.SkipUnlessAvailable();
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        string local = Path.Combine(_directory, "files", "drag");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "down.txt"), "down");
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-drag-{Guid.NewGuid():N}";
        string pick = $"{remote}-pick";
        // Both wait for the shell's own marker: the pane must not list a folder the
        // command is still filling (gate 691: no e in the -pick folder).
        await page.RunAsync($"mkdir -p '{remote}' && mkdir -p '{remote}/pack' && printf in > '{remote}/pack/in.txt' && printf one > '{remote}/one.txt' && printf two > '{remote}/two.txt' && truncate -s 800000000 '{remote}/huge.bin' && echo made-$((40+1))");
        await page.WaitForAsync("made-41");
        await page.RunAsync($"mkdir -p '{pick}' && cd '{pick}' && for f in a b c d e; do printf $f > $f; done; cd; echo picked-$((40+2))");
        await page.WaitForAsync("picked-42");
        AutomationElement? explorer = null;
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local, "down.txt");

            // Ctrl+click adds a row to the selection, Shift+click takes a range:
            // the gestures that pick the rows a drag carries, with real modifiers.
            IntPtr window = new(app.Window.Current.NativeWindowHandle);
            await NavigateAsync(app, "RemotePath", pick, "e");
            RealInput.BringToForeground(window);
            await RealInput.ClickAsync(Row(app, "RemoteFiles", "a"), window);
            await AppDriver.WaitAsync(() => SelectedCount(app, "RemoteFiles") == 1 && IsSelected(app, "RemoteFiles", "a"), Short, "a plain click picks a");
            RealInput.BringToForeground(window);
            await RealInput.ClickAsync(Row(app, "RemoteFiles", "c"), window, ctrl: true);
            await AppDriver.WaitAsync(() => SelectedCount(app, "RemoteFiles") == 2, Short, "Ctrl+click adds c");
            Assert.IsTrue(IsSelected(app, "RemoteFiles", "a") && IsSelected(app, "RemoteFiles", "c"), "exactly a and c are selected");
            Assert.IsFalse(IsSelected(app, "RemoteFiles", "b"), "b is not selected");
            RealInput.BringToForeground(window);
            await RealInput.ClickAsync(Row(app, "RemoteFiles", "e"), window, shift: true);
            await AppDriver.WaitAsync(() => SelectedCount(app, "RemoteFiles") == 3, Short, "Shift+click takes c to e");
            Assert.IsTrue(IsSelected(app, "RemoteFiles", "c") && IsSelected(app, "RemoteFiles", "d") && IsSelected(app, "RemoteFiles", "e"), "exactly c, d and e are selected");
            Assert.IsFalse(IsSelected(app, "RemoteFiles", "a"), "a is not selected");
            Assert.IsFalse(IsSelected(app, "RemoteFiles", "b"), "b is still out");

            await NavigateAsync(app, "RemotePath", remote, "one.txt");

            FocusRow(app, "RemoteFiles", "one.txt");
            await app.KeyAsync(0x2D); // Insert: mark one.txt, cursor two.txt
            await app.KeyAsync(0x2D); // Insert: mark two.txt
            RealInput.BringToForeground(window);
            await RealInput.DragAsync(Row(app, "RemoteFiles", "one.txt"), Center(app.Get("LocalFiles")), window);
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "2 copied", TimeSpan.FromSeconds(30), "the two copied");
            Assert.IsTrue(HasRow(app, "LocalFiles", "one.txt"), "one is here");
            Assert.IsTrue(HasRow(app, "LocalFiles", "two.txt"), "two is here");

            SelectRow(app, "LocalFiles", "down.txt");
            RealInput.BringToForeground(window);
            await RealInput.DragAsync(Row(app, "LocalFiles", "down.txt"), Center(app.Get("RemoteFiles")), window, shift: true,
                afterDrop: async () =>
                {
                    try
                    {
                        await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 moved", TimeSpan.FromSeconds(30), "the move");
                    }
                    catch (TimeoutException)
                    {
                        throw new AssertFailedException($"the move did not start; progress='{app.Text("FilesProgress")}'");
                    }
                });
            // The list drops the row after "1 moved" is shown: wait for it (vetting L-21, V56-6).
            await AppDriver.WaitAsync(() => !HasRow(app, "LocalFiles", "down.txt"), Short, "gone here");

            string dropped = Path.Combine(_directory, "dropped.txt");
            File.WriteAllText(dropped, "dropped");
            using var ready = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            Forms.Form? form = null;
            IntPtr formHandle = IntPtr.Zero;
            Forms.DragDropEffects told = Forms.DragDropEffects.None;
            var thread = new Thread(() =>
            {
                Rect localRect = app.Get("LocalFiles").Current.BoundingRectangle;
                form = new Forms.Form
                {
                    Text = "drag",
                    TopMost = true,
                    StartPosition = Forms.FormStartPosition.Manual,
                    Location = new System.Drawing.Point((int)localRect.Left, (int)localRect.Top),
                    Width = 160,
                    Height = 80,
                    // No caption: the drag presses the window's centre, and at 150% a
                    // caption is taller than half of 80 px (gate 678).
                    FormBorderStyle = Forms.FormBorderStyle.None,
                    ShowInTaskbar = false,
                };
                form.Shown += (_, _) =>
                {
                    formHandle = form.Handle;
                    ready.Set();
                };
                form.MouseDown += (_, _) =>
                {
                    var data = new Forms.DataObject(Forms.DataFormats.FileDrop, new[] { dropped });
                    told = form.DoDragDrop(
                        data, Forms.DragDropEffects.Copy | Forms.DragDropEffects.Move | Forms.DragDropEffects.Link);
                    done.Set();
                };
                Forms.Application.Run(form);
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            Assert.IsTrue(ready.Wait(TimeSpan.FromSeconds(5)), "the drag window is shown");
            RealInput.BringToForeground(formHandle);
            await RealInput.DragAsync(AutomationElement.FromHandle(formHandle), Center(app.Get("RemoteFiles")), formHandle, shift: true,
                afterDrop: () => AppDriver.WaitAsync(() => done.IsSet, TimeSpan.FromSeconds(30), "the source is told the drop is done"));
            Assert.AreEqual(Forms.DragDropEffects.Copy, told, "the source was told exactly Copy");
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "1 copied", TimeSpan.FromSeconds(30), "the dropped copy");
            Assert.IsTrue(File.Exists(dropped), "the source is still here");
            form!.Invoke(() => form.Close());
            Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(5)), "the drag returned");

            // Out to a real Explorer window: the server's rows are virtual
            // files; the local rows are a FileDrop. It always copies.
            string dragged = Path.Combine(_directory, "dragged");
            Directory.CreateDirectory(dragged);

            // Only a window this test opens: one titled "dragged" may be left from
            // a run that was stopped, showing an older folder, and a drop there
            // asks Windows' own merge question no test can answer (2026-12-18).
            static AutomationElement[] ExplorerWindows() => [.. AutomationElement.RootElement
                .FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "CabinetWClass"))
                .Cast<AutomationElement>()];
            HashSet<int> earlier = [.. ExplorerWindows().Select(w => w.Current.NativeWindowHandle)];
            _ = Process.Start("explorer.exe", $"\"{dragged}\"");
            for (int i = 0; i < 100 && explorer is null; i++)
            {
                await AppDriver.PauseAsync(200);
                explorer = ExplorerWindows()
                    .FirstOrDefault(w => !earlier.Contains(w.Current.NativeWindowHandle) &&
                        w.Current.Name.Contains(Path.GetFileName(dragged), StringComparison.OrdinalIgnoreCase));
            }

            Assert.IsNotNull(explorer, "the Explorer window");
            IntPtr explorerHandle = new(explorer.Current.NativeWindowHandle);
            Rect localPane = app.Get("LocalFiles").Current.BoundingRectangle;
            Rect remotePane = app.Get("RemoteFiles").Current.BoundingRectangle;
            // Explorer's bars scale with the display: at 150% a 400 px window's middle
            // was its command bar, not its file list (gate 684). Sizes are 100% ones.
            double explorerScale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            _ = SetWindowPos(explorerHandle, HwndTopmost, (int)localPane.Left, (int)localPane.Top, (int)Math.Round(500 * explorerScale), (int)Math.Round(400 * explorerScale), SwpNoActivate);

            // Drop on Explorer's file list, found by its class: a fixed offset
            // landed on the folder tree ("This PC") where that tree is wide (2026-12-18).
            AutomationElement? items = null;
            await AppDriver.WaitAsync(
                () => (items = explorer.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "UIItemsView"))) is { } found &&
                      !found.Current.BoundingRectangle.IsEmpty,
                Short,
                "Explorer's file list");
            Rect list = items!.Current.BoundingRectangle;
            Rect frame = explorer.Current.BoundingRectangle;
            Vector intoList = new(list.Left + (list.Width / 2) - frame.Left, list.Top + (list.Height / 2) - frame.Top);
            Point toExplorerOverLocal = new Point(localPane.Left, localPane.Top) + intoList;
            Point toExplorerOverRemote = new Point(remotePane.Left, remotePane.Top) + intoList;

            // pack first: Explorer lists what arrives in this order, and a later drop
            // lands on the second row, which must not be the folder.
            SelectRow(app, "RemoteFiles", "pack/");
            RealInput.BringToForeground(window);
            await RealInput.ClickAsync(Row(app, "RemoteFiles", "one.txt"), window, ctrl: true);
            await AppDriver.WaitAsync(() => SelectedCount(app, "RemoteFiles") == 2, Short, "two server rows are marked");
            await WaitExplorerAtAsync(explorerHandle, toExplorerOverLocal);
            RealInput.BringToForeground(window);
            await RealInput.DragAsync(
                Row(app, "RemoteFiles", "pack/"),
                toExplorerOverLocal,
                window,
                afterDrop: () => AppDriver.WaitAsync(
                    () => TryRead(Path.Combine(dragged, "one.txt")) == "one" && TryRead(Path.Combine(dragged, "pack", "in.txt")) == "in",
                    TimeSpan.FromSeconds(60),
                    "the dragged server files arrive"));
            Assert.AreEqual("one", File.ReadAllText(Path.Combine(dragged, "one.txt")), "one.txt's bytes");
            Assert.AreEqual("in", File.ReadAllText(Path.Combine(dragged, "pack", "in.txt")), "in.txt's bytes");
            AppDriver.Click(app.Pills()[0]);
            await page.RunAsync($"test -e '{remote}/one.txt' && test -e '{remote}/pack/in.txt' && printf 'ke%spt'");
            await page.WaitForAsync("kept", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);

            _ = SetWindowPos(explorerHandle, HwndTopmost, (int)remotePane.Left, (int)remotePane.Top, (int)Math.Round(500 * explorerScale), (int)Math.Round(400 * explorerScale), SwpNoActivate);
            SelectRow(app, "LocalFiles", "two.txt");
            await WaitExplorerAtAsync(explorerHandle, toExplorerOverRemote);
            RealInput.BringToForeground(window);
            await RealInput.DragAsync(
                Row(app, "LocalFiles", "two.txt"),
                toExplorerOverRemote,
                window,
                afterDrop: () => AppDriver.WaitAsync(
                    () => TryRead(Path.Combine(dragged, "two.txt")) == "two",
                    TimeSpan.FromSeconds(60),
                    "the dragged local file arrives"));
            Assert.AreEqual("two", File.ReadAllText(Path.Combine(dragged, "two.txt")), "two.txt's bytes");
            Assert.IsTrue(File.Exists(Path.Combine(local, "two.txt")), "the local original stays");

            // The same row again: Explorer asks whether to replace it. The copy
            // it made is changed first, or Explorer sees identical files and
            // silently skips them.
            File.WriteAllText(Path.Combine(dragged, "two.txt"), "other");
            SelectRow(app, "LocalFiles", "two.txt");
            await WaitExplorerAtAsync(explorerHandle, toExplorerOverRemote);
            RealInput.BringToForeground(window);
            await RealInput.DragAsync(Row(app, "LocalFiles", "two.txt"), toExplorerOverRemote, window);
            await AppDriver.WaitAsync(() => SkipButton() is not null, TimeSpan.FromSeconds(15), "Explorer's replace question");
            SelectRow(app, "LocalFiles", "one.txt");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "one.txt"), "shh answers while Explorer asks");
            ((InvokePattern)SkipButton()!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await AppDriver.WaitAsync(() => CopyWindow() is null, TimeSpan.FromSeconds(20), "Explorer is done after Skip");
            Assert.AreEqual("other", File.ReadAllText(Path.Combine(dragged, "two.txt")), "the skipped file is untouched");

            // While Explorer still reads, the tab counts as copying.
            _ = SetWindowPos(explorerHandle, HwndTopmost, (int)localPane.Left, (int)localPane.Top, (int)Math.Round(500 * explorerScale), (int)Math.Round(400 * explorerScale), SwpNoActivate);
            SelectRow(app, "RemoteFiles", "huge.bin");
            await WaitExplorerAtAsync(explorerHandle, toExplorerOverLocal);
            RealInput.BringToForeground(window);
            await RealInput.DragAsync(
                Row(app, "RemoteFiles", "huge.bin"),
                toExplorerOverLocal,
                window,
                afterDrop: () => AppDriver.WaitAsync(
                    () => AppDriver.PillText(app.Pills()[1]).Contains("copying", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(30),
                    "the drag's copying badge"));
            // The drop left Explorer in front: a person clicks shh before typing.
            RealInput.BringToForeground(window);
            await app.ChordAsync(0x57, ctrl: true, shift: true);
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
            Assert.AreEqual("stop the copy and close files · modern?", app.Text("ConfirmText"));
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the drag");
            // The badge goes when Explorer has read the whole file; the size is
            // checked after it, as Explorer sizes the file before it writes it.
            // 800 MB, not 2 GB: enough for the close question while it copies
            // (the 2026-12-14 slow-test findings, B).
            await AppDriver.WaitAsync(
                () => !AppDriver.PillText(app.Pills()[1]).Contains("copying", StringComparison.Ordinal),
                TimeSpan.FromSeconds(180),
                "the badge is gone after the drag");
            Assert.AreEqual(800000000L, new FileInfo(Path.Combine(dragged, "huge.bin")).Length, "the dragged file arrives whole");
        }
        finally
        {
            if (SkipButton() is { } skip)
            {
                ((InvokePattern)skip.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            }

            if (explorer is not null)
            {
                try
                {
                    ((WindowPattern)explorer.GetCurrentPattern(WindowPattern.Pattern)).Close();
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
                {
                    // Already gone.
                }
            }

            // On the fixture's host, through sudo where it has it: the folders are
            // sshtest's, 770, and a command typed into the tab is lost once it fails.
            try
            {
                _ = await FixtureHost.RunBashAsync($"sudo -n rm -rf '{remote}' '{pick}' 2>/dev/null || rm -rf '{remote}' '{pick}'");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                Note($"cleanup failed: {ex.Message}");
            }
        }
    }

    /// <summary>Explorer's copy window: the desktop's process owns it, not the Explorer window's.</summary>
    private static AutomationElement? CopyWindow() => AutomationElement.RootElement.FindFirst(
        TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "OperationStatusWindow"));

    private static AutomationElement? SkipButton() => CopyWindow()?.FindFirst(
        TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "IdTileKeepDest"));

    private const int HwndTopmost = -1;
    private const uint SwpNoActivate = 0x10;
    private const uint GaRoot = 2;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, int after, int x, int y, int width, int height, uint flags);

    private static async Task WaitExplorerAtAsync(IntPtr explorer, Point point)
    {
        await AppDriver.WaitAsync(
            () => GetAncestor(WindowFromPoint(new NativePoint { X = (int)Math.Round(point.X), Y = (int)Math.Round(point.Y) }), GaRoot) == explorer,
            TimeSpan.FromSeconds(10),
            "the Explorer window is under the drop point");
    }

    /// <summary>Explorer writes the file after the drop; a read may meet its lock.</summary>
    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    private static Point Center(AutomationElement element)
    {
        Rect rect = element.Current.BoundingRectangle;
        return new Point(rect.Left + (rect.Width / 2), rect.Top + (rect.Height / 2));
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Closing_during_a_copy_asks()
    {
        await using var relay = new TcpRelay(2222) { BytesPerSecond = 1024 * 1024 };
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = "127.0.0.1",
                    port = relay.Port,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        await using AppDriver app = await StartAsync(env: new Dictionary<string, string> { ["SSH_RECONNECT_INTERVAL"] = "1" });
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-f5-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}' && head -c 50000000 /dev/zero > '{remote}/big.bin'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "LocalPath", local); // empty: its rows are the old folder's, changed
            await NavigateAsync(app, "RemotePath", remote, "big.bin");
            SelectRow(app, "RemoteFiles", "big.bin");
            await app.KeyAsync(0x74);
            await StartCopyDialogAsync(app);
            await AppDriver.WaitAsync(() => AppDriver.PillText(app.Pills()[1]).Contains("copying", StringComparison.Ordinal), Short, "the copying badge");

            AppDriver.Click(app.Pills()[0]);
            await page.TypeAsync("echo typing-$((2+2))\r");
            await page.WaitForAsync("typing-4", TimeSpan.FromSeconds(10));
            AppDriver.Click(app.Pills()[1]);
            await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus == "on", Short, "the file tab is active");
            await AppDriver.WaitAsync(
                () => AppDriver.PillText(app.Pills()[1]).Contains("copying", StringComparison.Ordinal),
                Short,
                "the copy is still running");

            await app.ChordAsync(0x57, ctrl: true, shift: true);
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
            Assert.AreEqual("stop the copy and close files · modern?", app.Text("ConfirmText"));
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the copy");

            app.PostClose();
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the window's close question");
            Assert.AreEqual("1 session open, 1 copy running · close all?", app.Text("ConfirmText"));
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the window");

            app.Invoke("FilesStop");
            await AppDriver.WaitAsync(() => app.Text("FilesProgress") == "stopped", TimeSpan.FromSeconds(30), "the copy stops");
            Assert.AreEqual(0, Directory.GetFiles(local).Length, "the local folder is empty");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }
    }


    /// <summary>A file with its text, made while a part needs it.</summary>
    private static void Write(string folder, string name, string text) => File.WriteAllText(Path.Combine(folder, name), text);

    private static async Task OpenFilesTabAsync(AppDriver app)
    {
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Files (SFTP)", Short));
        try
        {
            await AppDriver.WaitAsync(
                () =>
                {
                    try
                    {
                        return app.Pills().Length == 2 && app.PillTitle(1).StartsWith("files ·", StringComparison.Ordinal);
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        // The strip's UI Automation is briefly busy while the tab is added.
                        return false;
                    }
                },
                Short,
                "the file tab");
        }
        catch (TimeoutException)
        {
            throw new AssertFailedException($"the file tab: exited={app.HasExited} notice='{app.Text("ConfirmText")}'");
        }
        await AppDriver.WaitAsync(() => app.IsShown("RemoteFiles"), Short, "the server's pane");
    }

    private static async Task StartCopyDialogAsync(AppDriver app)
    {
        await app.WaitFocusAsync("CopyDialogTo", "the copy dialog's path");
        await app.KeyAsync(0x0D);
        await AppDriver.WaitAsync(() => app.Find("CopyDialog") is null, Short, "the copy dialog closes");
    }

    private static void SelectRow(AppDriver app, string listId, string name)
    {
        AutomationElement row = Row(app, listId, name);
        ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        row.SetFocus();
    }

    private static void FocusRow(AppDriver app, string listId, string name) => Row(app, listId, name).SetFocus();

    private static bool IsSelected(AppDriver app, string listId, string name) =>
        ((SelectionItemPattern)Row(app, listId, name).GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;

    private static int SelectedCount(AppDriver app, string listId) =>
        ((SelectionPattern)app.Get(listId).GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection().Length;

    private static bool HasFocus(AppDriver app, string listId, string name) =>
        Row(app, listId, name).Current.HasKeyboardFocus;

    private static bool PaneHasKeyboard(AppDriver app, string listId)
    {
        AutomationElement list = app.Get(listId);
        if (list.Current.HasKeyboardFocus)
        {
            return true;
        }

        return list.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem))
            .Cast<AutomationElement>()
            .Any(row => row.Current.HasKeyboardFocus);
    }

    /// <summary>What the app opened in a program (<c>SSH_OPEN_EDITOR</c>), read without a lock: with one, a line the app writes right then is lost.</summary>
    private static string[] OpenedLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>The active tab's status line (the other tab's is collapsed); empty while the tree is being rebuilt.</summary>
    private static string VisibleStatus(AppDriver app) => app.Window
        .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusLine"))
        .Cast<AutomationElement>()
        .FirstOrDefault(status => !status.Current.IsOffscreen)?.Current.Name ?? string.Empty;

    private static AutomationElement Row(AppDriver app, string listId, string name) =>
        app.Get(listId).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name))
        ?? throw new InvalidOperationException($"{listId} has no row {name}");

}
