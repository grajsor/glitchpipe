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

// The window tests: several windows, layouts, what comes back at the next start, Windows itself.
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task Closing_a_window_closes_its_tabs_and_exit_asks_once()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        await second.OpenSavedAsync("b");
        await AppDriver.WaitAsync(() => second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");  // a menu opened while b connects can lose its item
        await second.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(
            () => second.PillNames() is ["b tab", "c tab"] && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "b and c connect in the second window");
        await AppDriver.WaitAsync(() => app.LocalPortsTo(2222).Length == 3, Short, "three connections");
        second.PostClose();
        Assert.AreEqual("2 sessions open in this window · close it?", await second.WaitConfirmAsync(step: "closing the second window"), "closing a window asks about its own tabs, and says so while another is open");
        Assert.AreEqual("Close Window|Close All 2 Windows", $"{second.Text("ConfirmYesButton")}|{second.Text("ConfirmMore1")}", "it can close them all too");
        Assert.IsFalse(app.IsShown("ConfirmText"), "the first window asks nothing");
        second.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the closed window goes");
        await AppDriver.WaitAsync(() => app.LocalPortsTo(2222).Length == 1, Short, "its tabs close with it");
        Assert.IsFalse(app.HasExited, "the app stays with its other window");
        Assert.AreEqual("a tab", string.Join('|', app.PillNames()), "the first window keeps its tab");

        before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver third = await app.WaitNewAppWindowAsync(before, "a third window");
        await third.OpenSavedAsync("b");  // wait connected
        await AppDriver.WaitAsync(() => third.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the third window");
        string title = third.PillTitle(0);
        await third.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await third.WaitConfirmAsync());
        third.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "a window whose last tab closes goes, while another is open");

        before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver fourth = await app.WaitNewAppWindowAsync(before, "a fourth window");
        await fourth.OpenSavedAsync("c");  // wait connected
        await AppDriver.WaitAsync(() => fourth.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c connects in the fourth window");
        (_, _, string[] items) = await TabMenuAsync(app);
        Assert.AreEqual("Exit", items[^1], "Exit is the tab menu's last item");
        AppDriver.Click(await app.WaitMenuItemAsync("Exit", Short));
        Assert.AreEqual("2 sessions open in 2 windows · exit?", await app.WaitConfirmAsync(step: "Exit"), "Exit asks once, counting every window's tabs");
        Assert.IsFalse(fourth.IsShown("ConfirmText"), "the other window asks nothing");
        await app.KeyAsync(0x0D); // Enter exits
        await AppDriver.WaitAsync(() => app.HasExited, Short, "Exit closes every window and the app");
    }

    [TestMethod]
    public async Task Closing_the_only_window_saves_its_place_and_tabs()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, false, RdpClipboardNoticed: true), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");  // a menu opened while a connects can lose its item
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        double scale = app.Scale();
        Rect work = app.WorkArea();
        app.Place(new Rect(work.Left + (140 * scale), work.Top + (120 * scale), 1000 * scale, 600 * scale));
        app.PostClose();
        _ = await app.WaitConfirmAsync(step: "closing the only window");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, Short, "the app exits with its only window");
        Assert.IsFalse(Directory.Exists(Path.Combine(_directory, "crash")) && Directory.EnumerateFiles(Path.Combine(_directory, "crash")).Any(), "the close leaves no crash report");
        WindowPlacement saved = WindowPlacement.Load(Path.Combine(_directory, "window.json"))!;
        Assert.AreEqual((work.Left / scale) + 140, saved.Left, 2, "the only window's place is saved");
        Assert.AreEqual((work.Top / scale) + 120, saved.Top, 2, "the only window's place is saved (top)");
        Assert.IsTrue(saved.RdpClipboardNoticed, "the clipboard notice stays answered after a run without rdp");
        Assert.AreEqual("a|b", RecordedSessions(Path.Combine(_directory, "tabs.json")), "the only window's tabs are recorded");
    }

    [TestMethod]
    public async Task A_session_with_its_own_window_opens_there_and_comes_back_to_its_place()
    {
        object Saved(string name, bool ownWindow) => new { name, folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", ownWindow };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new { version = 5, folders = Array.Empty<string>(), sessions = new[] { Saved("plain", false), Saved("own", true) } }));
        string windowPath = Path.Combine(_directory, "window.json");
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 600, false) { ImportOffered = true }, windowPath);
        static bool Connected(AppDriver window) => window.PillCount() == 1 && window.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal);
        Rect placed;
        await using (AppDriver app = await StartAsync())
        {
            await app.OpenSavedAsync("plain");
            await AppDriver.WaitAsync(() => Connected(app), Short, "plain connects");
            IntPtr[] before = app.AppWindowHandles();
            await app.OpenSavedAsync("own");
            AppDriver own = await app.WaitNewAppWindowAsync(before, "own opens a window");
            await AppDriver.WaitAsync(() => Connected(own), Short, "own connects in its window");
            Assert.AreEqual("plain tab", string.Join('|', app.PillNames()), "the first window keeps its one tab");
            Term page = await own.ActiveTerminalAsync();
            await page.RunAsync("echo kept-$((6*7))");
            await page.WaitForAsync("kept-42");

            // Opened again while connected: the same window, the same connection.
            int[] ports = app.LocalPortsTo(2222);
            Assert.AreEqual(0, await app.StartSecondCopyAsync("own"), "the second copy hands over and exits");
            await AppDriver.PauseAsync(1000); // negative window: no tab, window or connection may come
            Assert.AreEqual(2, app.AppWindowHandles().Length, "no third window");
            Assert.AreEqual("plain tab/own tab", $"{string.Join('|', app.PillNames())}/{string.Join('|', own.PillNames())}", "no second tab");
            CollectionAssert.AreEquivalent(ports, app.LocalPortsTo(2222), "and no new connection");

            // Opened again after it ended: the same tab, with its scrollback.
            await page.RunAsync("exit");
            await AppDriver.WaitAsync(() => own.IsShown("StatusReconnect"), Short, "own ended");
            Assert.AreEqual(0, await app.StartSecondCopyAsync("own"), "the second copy hands over and exits");
            await AppDriver.WaitAsync(() => Connected(own), Short, "own connects again in its tab");
            StringAssert.Contains(page.Text(), "kept-42", "the tab keeps its scrollback");
            Assert.AreEqual(2, app.AppWindowHandles().Length, "still no third window");

            double scale = own.Scale();
            Rect work = own.WorkArea();
            own.Place(new Rect(work.Left + (60 * scale), work.Top + (50 * scale), 950 * scale, 560 * scale));
            placed = own.WindowRect();
            own.PostClose();
            _ = await own.WaitConfirmAsync();
            own.ConfirmYes();
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "own's window closes");
        }

        // Started for that session alone: one window, where own was closed.
        await using (AppDriver app = await StartAsync(args: ["own"]))
        {
            await AppDriver.WaitAsync(() => Connected(app), Short, "own connects");
            Assert.AreEqual(1, app.AppWindowHandles().Length, "no empty window beside it");
            Rect back = app.WindowRect();
            Assert.AreEqual(placed.Left, back.Left, 2, $"the place: closed at {placed}, back at {back}");
            Assert.AreEqual(placed.Top, back.Top, 2, $"the place: closed at {placed}, back at {back}");
            Assert.AreEqual(placed.Width, back.Width, 2, $"the size: closed at {placed}, back at {back}");
            Assert.AreEqual(placed.Height, back.Height, 2, $"the size: closed at {placed}, back at {back}");
            app.PostClose();
            _ = await app.WaitConfirmAsync();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "the app exits");
        }

        WindowPlacement main = WindowPlacement.Load(windowPath)!;
        Assert.AreEqual("40,40,1000,600", string.Create(CultureInfo.InvariantCulture, $"{main.Left:0},{main.Top:0},{main.Width:0},{main.Height:0}"), "the app's own place is not own's");
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = false)] // bounds a frozen app, not the test's own waits
    public async Task A_live_terminal_tab_moves_to_a_second_window()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        int port = FreePort();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", forwards = $"L {port}:127.0.0.1:2222" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        Note($"app pid {app.ProcessId}");  // the process to end if this run times out
        await app.OpenSavedAsync("a");  // wait: connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        Term a = await app.ActiveTerminalAsync();
        await a.RunAsync("echo top-$((2*3)); seq 1 120; echo before-$((6*7))");
        await a.WaitForAsync("before-42");
        // a's pill menu → Duplicate Tab; wait 2 pills, connected
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a's Duplicate connects");
        Term copy = await app.ActiveTerminalAfterAsync(a.Hwnd);
        await app.OpenSavedInNewTabAsync("b");  // wait 3 pills, connected
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        int[] ports = app.LocalPortsTo(2222);

        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "Ctrl+Shift+N opens a window");
        await AppDriver.WaitAsync(() => second.IsShown("SessionDrawer"), Short, "the new window opens on its launcher");
        Assert.AreEqual(0, second.PillCount(), "the new window has no tab");
        IntPtr[] two = app.AppWindowHandles();
        _ = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("New Window", Short));
        AppDriver third = await app.WaitNewAppWindowAsync(two, "the tab menu's New Window opens a window");
        third.PostClose();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 2, Short, "an empty window closes without a question");

        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        await DragPillToAsync(app, "a tab", TitleBarPoint(secondRect, scale), () => second.PillCount() == 1, "a's pill onto the second window", dragTrace);
        Assert.IsTrue(await app.PostedMessagesTakenAsync(TimeSpan.FromSeconds(5)), "the app answers after the move");
        Assert.AreEqual("a tab", string.Join('|', second.PillNames()), "a is in the second window");
        Assert.AreEqual("a tab|b tab", string.Join('|', app.PillNames()), "the Duplicate and b stay in the first");
        Assert.IsTrue(AppDriver.IsChildOf(second.MainWindowHandle, a.Hwnd), "a's terminal window is in the second window");
        Assert.IsFalse(AppDriver.IsChildOf(app.MainWindowHandle, a.Hwnd), "and no longer in the first");
        await AppDriver.WaitAsync(
            () => app.FocusedHwnd() == a.Hwnd && AppDriver.ForegroundWindow() == second.MainWindowHandle,
            Short, "the moved tab has the keyboard, its new window in front");
        StringAssert.Contains(a.Text(), "top-6", "the scrollback above the screen came with it");
        StringAssert.Contains(a.Text(), "before-42", "the screen came with it");
        await a.RunAsync("echo after-$((7*7))");
        await a.WaitForAsync("after-49");
        StringAssert.StartsWith(second.Text("StatusLine"), "connected", "the moved tab is still connected");
        CollectionAssert.AreEquivalent(ports, app.LocalPortsTo(2222), "nothing reconnected");
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            byte[] banner = new byte[7];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.GetStream().ReadExactlyAsync(banner, timeout.Token);
            Assert.AreEqual("SSH-2.0", Encoding.ASCII.GetString(banner), "the moved tab's forward still carries");
        }

        AppDriver.Click(app.Pills()[0]);  // wait: its ItemStatus starts "on"
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the Duplicate has the keyboard");
        await copy.RunAsync("echo copy-$((5*5))");
        await copy.WaitForAsync("copy-25");  // the Duplicate left behind still works on the shared connection
        _ = await TabMenuAsync(second);
        AppDriver.Click(await second.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => app.TopLevelWithId("ConnectDialog").Length == 1, Short, "a's form opens");
        IntPtr form = new(app.TopLevelWithId("ConnectDialog")[0].Current.NativeWindowHandle);
        Assert.AreEqual(second.MainWindowHandle, AppDriver.OwnerOf(form), "the moved tab's form is owned by its new window");
        second.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.TopLevelWithId("ConnectDialog").Length == 0, Short, "the form closes");
        await DragPillToAsync(second, "a tab", AfterLastPill(app), () => app.PillCount() == 3, "a's pill back onto the first window", dragTrace);
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the window whose last tab moved away closes");
        Assert.AreEqual("a tab|b tab|a tab", string.Join('|', app.PillNames()), "a lands after b, where it was dropped");
        await a.RunAsync("echo back-$((9*9))");
        await a.WaitForAsync("back-81");
    }

    [TestMethod]
    public async Task A_question_moves_with_its_tab()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");  // wait 2 pills, connected
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        app.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front");
        AppDriver.Click(app.Pills()[0]);  // wait: a "on"
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "a has the keyboard");
        Term a = await app.ActiveTerminalAsync();
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        Assert.AreEqual("close a?", await app.WaitConfirmAsync(step: "closing a"));
        await DragPillToAsync(app, "a tab", TitleBarPoint(secondRect, scale), () => second.PillCount() == 1, "a's pill, its question open, onto the second window", dragTrace);
        Assert.AreEqual("close a?", await second.WaitConfirmAsync(step: "the moved tab's question"), "the question moved with its tab");
        Assert.IsFalse(app.IsShown("ConfirmText"), "the first window no longer asks it");
        second.ConfirmCancel();
        await AppDriver.WaitAsync(
            () => AppDriver.ForegroundWindow() == second.MainWindowHandle && second.FocusedHwnd() == a.Hwnd,
            Short, "answered in the new window, the keyboard stays there, on the moved tab");
        await second.ChordAsync(0x57, ctrl: true, shift: true);
        Assert.AreEqual("close a?", await second.WaitConfirmAsync(step: "closing a in the new window"));
        second.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "answered in the new window: a closes, and its window with it");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays");
    }

    [TestMethod]
    public async Task A_window_under_a_dialog_takes_no_tab()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        double scale = app.Scale();
        second.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == second.MainWindowHandle, Short, "the second window is in front");
        _ = await TabMenuAsync(second);
        AppDriver.Click(await second.WaitMenuItemAsync("Settings…", Short));
        await AppDriver.WaitAsync(() => !second.Window.Current.IsEnabled, Short, "the second window is under its Settings dialog");
        (_, Rect secondRect) = StackWindows(app, second);
        await DragPillToAsync(app, "a tab", TitleBarPoint(secondRect, scale),
            () => TraceText(dragTrace).Contains("tab drop window=2 target=modal", StringComparison.Ordinal),
            "a's pill onto the window under a dialog", dragTrace);
        Assert.AreEqual("a tab|b tab", string.Join('|', app.PillNames()), "the tab goes back to its place");
        Assert.AreEqual(0, second.PillCount(), "a window under a dialog takes no tab");
    }

    [TestMethod]
    public async Task A_pill_dropped_outside_every_window_opens_a_window_there()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        Term a = await app.ActiveTerminalAsync();
        await app.OpenSavedInNewTabAsync("b");  // wait 2 pills, connected
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "b connects");
        double scale = app.Scale();
        Rect work = app.WorkArea();
        app.Place(new Rect(work.Left, work.Top, 900 * scale, 520 * scale));
        // The outline's popup makes Windows send a move at the real pointer: over the window it hides the outline (nightly 828).
        app.MoveOffRealPointer();
        Rect first = app.WindowRect();
        double dropX = first.Right + (200 * scale) < work.Right ? first.Right + (150 * scale) : first.Left - (150 * scale);
        var drop = new Point(dropX, first.Top + (300 * scale));
        Assert.IsTrue(work.Contains(drop), $"precondition: room beside the window: work {work}, window {first}");
        IntPtr[] before = app.AppWindowHandles();
        bool outline = false;
        await DragPillToAsync(app, "a tab", drop, () => app.AppWindowHandles().Length == 2, "a's pill outside every window", dragTrace,
            whileHeld: async () => outline = await SeenAsync(() => app.IsShown("TearOffOutline"), TimeSpan.FromSeconds(2)));
        AppDriver torn = await app.WaitNewAppWindowAsync(before, "the torn-off window");
        Assert.IsTrue(outline, "while held outside every window, an outline shows where the window will open");
        Assert.IsFalse(app.IsShown("TearOffOutline"), "the outline goes with the drop");
        Rect placed = torn.WindowRect();
        Rect area = AppDriver.WorkAreaAt(drop);
        Assert.IsTrue(placed.Left >= area.Left - 1 && placed.Top >= area.Top - 1 && placed.Right <= area.Right + 1 && placed.Bottom <= area.Bottom + 1, $"the new window lies inside the drop point's work area: {placed} in {area}");
        Assert.AreEqual(Math.Min(drop.X, area.Right - placed.Width), placed.Left, 2, "its left is the drop point's, shifted only as far as the work area needs");
        Assert.AreEqual(Math.Min(drop.Y, area.Bottom - placed.Height), placed.Top, 2, "its top is the drop point's, shifted only as far as the work area needs");
        Assert.AreEqual("a tab", string.Join('|', torn.PillNames()), "it holds the dropped tab");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == a.Hwnd, Short, "the torn-off tab has the keyboard");
        await a.RunAsync("echo torn-$((8*8))");
        await a.WaitForAsync("torn-64");
        _ = StackWindows(app, torn);
        await DragPillToAsync(torn, "a tab", AfterLastPill(app), () => app.PillCount() == 2, "a's pill back", dragTrace);
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the torn-off window closes when its tab leaves");
        Assert.AreEqual("b tab|a tab", string.Join('|', app.PillNames()), "a lands where it was dropped");
    }

    [TestMethod]
    public async Task A_pill_dropped_on_another_program_over_a_window_opens_a_window()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");  // wait 2 pills, connected
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        Point drop = TitleBarPoint(secondRect, scale);
        using (AppDriver.ForeignWindowOver(new Rect(drop.X - (120 * scale), secondRect.Top + (2 * scale), 240 * scale, 60 * scale)))
        {
            before = app.AppWindowHandles();
            await DragPillToAsync(app, "a tab", drop, () => app.AppWindowHandles().Length == 3, "a's pill onto another program in front of the second window", dragTrace);
        }

        AppDriver torn = await app.WaitNewAppWindowAsync(before, "the torn-off window");
        Assert.AreEqual("a tab", string.Join('|', torn.PillNames()), "the drop opens a window holding the tab");
        Assert.AreEqual(0, second.PillCount(), "the window behind the other program takes nothing");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays");
    }

    [TestMethod]
    public async Task An_unused_first_window_in_the_record_is_not_restored()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        // A stale window.json from a maximised run: the record's placement wins, maximised or not.
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, true) { ImportOffered = true }, Path.Combine(_directory, "window.json"));
        File.WriteAllText(Path.Combine(_directory, "tabs.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            tabs = new object[] { new { session = "gone" } },
            windows = new object[]
            {
                new { left = 40, top = 40, width = 1000, height = 560, tabs = new object[] { new { session = "gone" } } },
                new { left = 160, top = 60, width = 1000, height = 560, tabs = new object[] { new { session = "b" } } },
            },
            active = 1,
        }));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.PillNames() is ["b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second record's tab opens in the first window");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the connect: no second window follows
        Assert.AreEqual(1, app.AppWindowHandles().Length, "the record's unused first window opens no window");
        Assert.AreEqual("Maximize", app.Find("MaximizeButton")!.Current.Name, "the record's normal state wins over a stale maximised window.json");
        double scale = app.Scale();
        Rect placed = app.WindowRect();
        Assert.AreEqual(160 * scale, placed.Left, 2, "at the record's left");
        Assert.AreEqual(60 * scale, placed.Top, 2, "at the record's top");
    }

    [TestMethod]
    public async Task A_window_with_a_notice_stays_when_its_last_tab_closes()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "terminalFontSize": 99 }""");
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the settings notice");
        string notice = app.Text("ConfirmText");
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.PillNames() is ["a tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects under the notice");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        _ = await app.WaitNewAppWindowAsync(before, "a second window");
        app.BringToFront();
        await app.ClosePillAsync(0);
        Assert.AreEqual("close a?", await app.WaitConfirmAsync(step: "closing a"));
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("ConfirmText") && app.Text("ConfirmText") == notice, Short, "the notice comes back once the tab is closed");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the notice: the window does not close
        Assert.AreEqual(2, app.AppWindowHandles().Length, "a window still asking keeps its notice instead of closing empty");
        Assert.AreEqual(notice, app.Text("ConfirmText"), "the notice is still there to answer");
    }

    [TestMethod]
    public async Task Every_window_comes_back_at_the_next_start()
    {
        Assert.IsTrue(SystemParameters.WorkArea.Width >= 1180 && SystemParameters.WorkArea.Height >= 640, $"precondition: room for the recorded window: {SystemParameters.WorkArea}");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, false) { ImportOffered = true }, Path.Combine(_directory, "window.json"));
        File.WriteAllText(Path.Combine(_directory, "tabs.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            tabs = new object[] { new { session = "a" } },
            windows = new object[]
            {
                new { tabs = new object[] { new { session = "a" } } },
                new { left = 160, top = 60, width = 1000, height = 560, tabs = new object[] { new { session = "b" }, new { session = "a", duplicate = true } } },
            },
            active = 1,
        }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 2, Short, "both recorded windows open");
            AppDriver second = app.InWindow(app.AppWindowHandles()[1]);
            await AppDriver.WaitAsync(() => string.Join('|', second.PillNames()) == "b tab|a tab", Short, "the second window's tabs, the Duplicate after b");
            Assert.AreEqual("a tab", string.Join('|', app.PillNames()), "the first window's tab");
            double scale = second.Scale();
            Rect placed = second.WindowRect();
            Assert.AreEqual(160 * scale, placed.Left, 2, "the second window's left");
            Assert.AreEqual(60 * scale, placed.Top, 2, "the second window's top");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
            string trace = TraceText(app.KeyTracePath);
            int built = trace.IndexOf("startup phase=restore-built ", StringComparison.Ordinal);
            int connects = trace.IndexOf("startup phase=restore-connects ", StringComparison.Ordinal);
            Assert.IsTrue(built >= 0 && connects > built, $"every window is built before the first connect starts (PLAN.md 7.2): built at {built}, connects at {connects}");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(second.Pills()[index]);
                await AppDriver.WaitAsync(
                    () => second.Pills()[index].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short, $"the second window's tab {index} connects");
            }

            Assert.AreEqual(2, app.LocalPortsTo(2222).Length, "a Duplicate shares its original's connection across windows");
            _ = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Exit", Short));
            _ = await app.WaitConfirmAsync(step: "Exit");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "Exit closes the app");
        }

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "tabs.json"))))
        {
            JsonElement root = document.RootElement;
            JsonElement windows = root.GetProperty("windows");
            Assert.AreEqual(2, windows.GetArrayLength(), "Exit records every window, once");
            Assert.AreEqual("b|a*", Sessions(windows[1].GetProperty("tabs")), "the second window's tabs");
            Assert.AreEqual("a", Sessions(root.GetProperty("tabs")), "the version 2 fields hold the first window's");
            Assert.AreEqual(160, windows[1].GetProperty("left").GetDouble(), 2, "the second window's place");
        }

        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = false }));
        string crashDirectory = Path.Combine(_directory, "crash");
        Directory.CreateDirectory(crashDirectory);
        string report = Path.Combine(crashDirectory, "crash-20261217-101500.txt");
        File.WriteAllText(report, "any text");
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            StringAssert.Contains(app.Text("ConfirmText"), "3 tabs were open", "the notice counts every window's tabs");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 2, Short, "Reopen brings back every window");
            AppDriver second = app.InWindow(app.AppWindowHandles()[1]);
            await AppDriver.WaitAsync(() => string.Join('|', second.PillNames()) == "b tab|a tab", Short, "with its tabs");
            Assert.IsFalse(second.IsShown("ConfirmText"), "the restored window shows no notice of its own");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(second.Pills()[index]);
                await AppDriver.WaitAsync(
                    () => second.Pills()[index].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short, $"the reopened tab {index} connects, so closing its window asks");
            }

            // Closing one window leaves the others' state alone.
            WindowPlacement kept = WindowPlacement.Load(Path.Combine(_directory, "window.json"))!;
            second.PostClose();
            _ = await second.WaitConfirmAsync(step: "closing the second window");
            second.ConfirmYes();
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the second window closes");
            await AppDriver.WaitAsync(
                () => RecordedWindows(Path.Combine(_directory, "tabs.json")) == "a",
                Short, "the record keeps the other window, and only it");
            WindowPlacement after = WindowPlacement.Load(Path.Combine(_directory, "window.json"))!;
            Assert.AreEqual((kept.Left, kept.Top, kept.CrashNoticed, kept.ImportOffered), (after.Left, after.Top, after.CrashNoticed, after.ImportOffered), "closing a window that is not the last leaves window.json alone");
            Assert.IsTrue(after.ImportOffered, "the app flags written before are kept");

            // Logoff with two windows records both.
            IntPtr[] before = app.AppWindowHandles();
            await app.ChordAsync(0x4E, ctrl: true, shift: true);
            AppDriver again = await app.WaitNewAppWindowAsync(before, "a new second window");
            await again.OpenSavedAsync("b");  // wait connected
            await AppDriver.WaitAsync(() => again.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the new second window");
            await app.EndWindowsSessionAsync();
        }

        Assert.AreEqual("a/b", RecordedWindows(Path.Combine(_directory, "tabs.json")), "logoff records every window, once");
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = false)] // bounds a frozen app, not the test's own waits
    public async Task A_live_rdp_tab_moves_to_a_second_window()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "xrdp", folder = string.Empty, host = FixtureHost.Address, port = 3390, user = "sshtest", auth = "password", protocol = "rdp", rdp = new { } },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string rdpTrace = Path.Combine(_directory, "rdp-trace.txt"), dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = rdpTrace, ["SSH_DRAG_TRACE"] = dragTrace });
        Note($"app pid {app.ProcessId}");  // the process to end if this run times out
        await app.OpenSavedAsync("b");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        await app.OpenSavedInNewTabAsync("xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        (int w0, int h0, _) = await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30));
        string rdpPill = app.Pills()[1].Current.Name;
        IntPtr[] before = app.AppWindowHandles();
        _ = await TabMenuAsync(app);   // not the key: the remote desktop has the keyboard
        AppDriver.Click(await app.WaitMenuItemAsync("New Window", Short));
        AppDriver second = await app.WaitNewAppWindowAsync(before, "New Window");
        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        (int w1, int h1, _) = await WaitForRdpSizeAsync(app, (w0, h0), TimeSpan.FromSeconds(30));
        app.BringToFront();
        await AppDriver.WaitAsync(() => WindowsRdpTests.FocusedClass(app) == "IHWindowClass", Short, "precondition: the remote desktop has the keyboard before the move");

        // the input probe at (41, 37) and the repaint probe with 00C000, in the first window
        IntPtr input = WindowsRdpTests.FindChild(app.MainWindowHandle, "IHWindowClass");
        Assert.AreNotEqual(IntPtr.Zero, input, "precondition: the remote desktop's input window is there");
        _ = GetClientRect(input, out FullScreenRect inputClient);
        double k = w1 / (double)(inputClient.Right - inputClient.Left);
        await AppDriver.WaitAsync(
            () =>
            {
                // Each time: a window that comes up under the real pointer gets a move there from Windows, after ours.
                AppDriver.PostMove(input, 41, 37);
                (int x, int y) = RemotePointer();
                return Math.Abs(x - (41 * k)) <= 3 && Math.Abs(y - (37 * k)) <= 3;
            },
            TimeSpan.FromSeconds(10),
            "precondition: a posted move reaches the remote pointer before the move");
        PaintRemote("00C000");
        await AppDriver.WaitAsync(
            () => PixelsNear(app, "00C000") >= 500,
            TimeSpan.FromSeconds(10),
            "precondition: the remote desktop repaints before the move");

        await DragPillToAsync(app, rdpPill, TitleBarPoint(secondRect, scale), () => second.PillCount() == 1, "the rdp pill onto the second window", dragTrace);
        Assert.IsTrue(await app.PostedMessagesTakenAsync(TimeSpan.FromSeconds(5)), "the app answers after the move");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays in the first window");
        Rect work = app.WorkArea();
        second.Place(new Rect(work.Left, work.Top, secondRect.Width, secondRect.Height));
        second.BringToFront();
        (int w2, int h2, string remote) = await WaitForRdpSizeAsync(second, (w1, h1), TimeSpan.FromSeconds(30));
        Assert.AreEqual($"{w2}x{h2}", remote, "the server's display follows the moved tab");
        await AppDriver.WaitAsync(
            () => WindowsRdpTests.FocusedClass(second) == "IHWindowClass" && AppDriver.IsChildOf(second.MainWindowHandle, second.FocusedHwnd()),
            Short, "the moved remote desktop has the keyboard, inside its new window");

        // the input probe at (137, 91) in the second window
        IntPtr movedInput = WindowsRdpTests.FindChild(second.MainWindowHandle, "IHWindowClass");
        Assert.AreNotEqual(IntPtr.Zero, movedInput, "the moved remote desktop's input window is there");
        _ = GetClientRect(movedInput, out FullScreenRect movedClient);
        double movedK = w2 / (double)(movedClient.Right - movedClient.Left);
        await AppDriver.WaitAsync(
            () =>
            {
                AppDriver.PostMove(movedInput, 137, 91);
                (int x, int y) = RemotePointer();
                return Math.Abs(x - (137 * movedK)) <= 3 && Math.Abs(y - (91 * movedK)) <= 3;
            },
            TimeSpan.FromSeconds(10),
            "a posted move reaches the remote pointer after the move");

        // the repaint probe with 0000C0 in the second window
        PaintRemote("0000C0");
        await AppDriver.WaitAsync(
            () => PixelsNear(second, "0000C0") >= 500,
            TimeSpan.FromSeconds(10),
            "the moved remote desktop repaints");

        string title = second.PillTitle(0);
        await second.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await second.WaitConfirmAsync());
        second.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the moved rdp tab closes within the close wait, and its window with it");
        Assert.IsTrue(await app.PostedMessagesTakenAsync(TimeSpan.FromSeconds(5)), "the app answers after the close");
        Assert.IsFalse(app.HasExited, "the app is still up");
    }

    [TestMethod]
    public async Task A_crash_offers_to_reopen_its_tabs()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "one", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "two", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "tabs.json"), """{"version":1,"tabs":[{"session":"one"},{"session":"two"}]}""");
        var gone = new SavedSession
        {
            Name = "gone",
            Host = FixtureHost.Address,
            Port = 2222,
            User = "gone", // not the user of "one" and "two": a session that logs in to the same address keeps the password
            Auth = SavedSessionAuth.Password,
            Terminal = "xterm-256color",
        };
        string goneTarget = $"gone@{FixtureHost.Address}:2222";
        AppDriver.SavePasswordFor(_directory, goneTarget, Password);
        string windowPath = Path.Combine(_directory, "window.json");
        WindowPlacement.Save(
            new WindowPlacement(100, 100, 1280, 840, false) { ForgetAtStart = SavedSessionStore.ToJson(gone) },
            windowPath);
        string crashDirectory = Path.Combine(_directory, "crash");
        Directory.CreateDirectory(crashDirectory);
        string report = Path.Combine(crashDirectory, "crash-20261209-101500.txt");
        File.WriteAllText(report, "any text");
        var env = new Dictionary<string, string> { ["SSH_CRASH_DIR"] = crashDirectory };
        await using (AppDriver app = await StartAsync(env))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            string notice = app.Text("ConfirmText");
            Assert.AreEqual(
                $"the last session ended with an error · 2 tabs were open · report in {report}",
                notice,
                "the notice counts the recorded tabs");
            Assert.AreEqual("Reopen 2 Tabs", app.Get("ConfirmYesButton").Current.Name, "the action reopens them");
            Assert.AreEqual("Open Folder", app.Get("ConfirmMore1").Current.Name, "and the report can be opened");
            Assert.AreEqual("Cancel", app.Get("ConfirmCancelButton").Current.Name, "and there is a no");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the two tabs reopen");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(app.Pills()[index]);
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"tab {index} connects");
            }

            Assert.IsNull(app.Find("ConnectDialog"), "the start opens no empty form");
            Assert.IsFalse(AppDriver.HasPasswordFor(_directory, goneTarget), "the pending removal is done");
            Assert.IsNull(WindowPlacement.Load(windowPath)!.ForgetAtStart, "the removal is done once and not written back");

            // What the next start goes by; that it then says nothing is
            // A_crash_writes_a_report_and_the_next_start_says_so's.
            Assert.IsTrue(WindowPlacement.Load(windowPath)!.CrashTold(Path.GetFileName(report)), "Reopen notes the report as told");
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_crash_writes_a_report_and_the_next_start_says_so()
    {
        string crashDirectory = Path.Combine(_directory, "crash");

        // A fault in an action ends the action only. Its report stays there for the starts below, which must not tell of it.
        await using (AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_TEST_CRASH"] = "action", ["SSH_CRASH_DIR"] = crashDirectory }))
        {
            // With no session saved the start opens the connect dialog, and a card waits behind a dialog.
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the start's dialog");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the fault's card");
            Assert.AreEqual("the test did not work, because of a fault in the app · a report was written", app.Text("ConfirmText"));
            Assert.AreEqual(1, Directory.GetFiles(crashDirectory, "fault-*.txt").Length, "one fault report");
            Assert.AreEqual(0, Directory.GetFiles(crashDirectory, "crash-*.txt").Length, "and no crash report");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the card");
            Assert.IsFalse(app.HasExited, "the app goes on");
        }

        var crashEnv = new Dictionary<string, string>
        {
            ["SSH_TEST_CRASH"] = "ui",
            ["SSH_CRASH_DIR"] = crashDirectory,
        };
        await using (AppDriver app = await StartAsync(crashEnv))
        {
            await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(10), "the crash to end the app");
            Assert.AreEqual(3, app.ExitCode, "the fatal exit code");
        }

        string[] reports = Directory.GetFiles(crashDirectory, "crash-*.txt");
        Assert.AreEqual(1, reports.Length, "one report");
        string reportText = File.ReadAllText(reports[0]);
        StringAssert.Contains(reportText, "InvalidOperationException");
        Assert.IsFalse(reportText.Contains(Password, StringComparison.Ordinal), "no password in the report");

        var noticeEnv = new Dictionary<string, string> { ["SSH_CRASH_DIR"] = crashDirectory };
        // A report older than 30 days goes at the next start; a recent one and
        // this start's own report stay (Task 2).
        string oldReport = Path.Combine(crashDirectory, "crash-20250101-000000.txt");
        File.WriteAllText(oldReport, "old report");
        File.SetLastWriteTimeUtc(oldReport, DateTime.UtcNow.AddDays(-40));
        string recentReport = Path.Combine(crashDirectory, "crash-20261210-000000.txt");
        File.WriteAllText(recentReport, "recent report");
        File.SetLastWriteTimeUtc(recentReport, DateTime.UtcNow.AddDays(-1));
        await using (AppDriver app = await StartAsync(noticeEnv))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            string notice = app.Text("ConfirmText");
            StringAssert.Contains(notice, "the last session ended with an error · report in");
            Assert.IsTrue(notice.Contains(reports[0], StringComparison.Ordinal));
            Assert.AreEqual("OK", app.Get("ConfirmCancelButton").Current.Name, "the notice can be closed without its action");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the crash notice");
            await AppDriver.WaitAsync(
                () => !File.Exists(oldReport),
                Short,
                "the report older than 30 days is recycled at start");
            Assert.IsTrue(File.Exists(recentReport), "a report younger than 30 days stays");
            Assert.IsTrue(File.Exists(reports[0]), "the report this start noticed stays");
        }

        // A settings file with one bad value: the start says what was not
        // read, keeps the file aside, and the rest of it is in use. A crash's
        // notice comes before that one, so the report is not said again.
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "terminalFontSize": 99, "terminalFont": "Consolas" }""");
        await using (AppDriver app = await StartAsync(noticeEnv))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "a notice");
            Assert.AreEqual(
                "settings.json: terminalFontSize not read · its default is in use · the file is kept as settings.json.bad",
                app.Text("ConfirmText"),
                "the first notice names the value that was not read; the same report is noticed only once");
            Assert.AreEqual("OK", app.Get("ConfirmCancelButton").Current.Name, "the notice can be closed without its action");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the settings notice");
            Assert.IsTrue(File.Exists(Path.Combine(_directory, "settings.json.bad")), "the file is kept beside it");
            await app.OpenSettingsAsync();
            Assert.AreEqual("Consolas", app.ComboSelection("TerminalFontCombo"), "the rest of the file is kept");
        }
    }

    [TestMethod]
    public async Task A_window_that_starts_maximized_keeps_its_edges_on_screen()
    {
        File.WriteAllText(Path.Combine(_directory, "window.json"), """{"Left":100,"Top":100,"Width":1000,"Height":600,"Maximized":true}""");
        await using AppDriver app = await StartAsync();
        Rect work = app.WorkArea();
        await AppDriver.WaitAsync(() => app.Find("CloseButton") is { } close && !close.Current.BoundingRectangle.IsEmpty, Short, "the caption is drawn");
        Rect close = app.Find("CloseButton")!.Current.BoundingRectangle;
        Rect drawer = app.Find("DrawerButton")!.Current.BoundingRectangle;
        Assert.AreEqual("Restore", app.Find("MaximizeButton")!.Current.Name, "a maximized window offers Restore");
        Assert.IsTrue(close.Right <= work.Right + 1 && close.Top >= work.Top - 1, $"the close button is on screen: {close} in {work}");
        Assert.IsTrue(drawer.Left >= work.Left - 1, $"the left edge is on screen: {drawer} in {work}");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_window_comes_back_where_it_was()
    {
        File.WriteAllText(Path.Combine(_directory, "window.json"), """{"Left":100,"Top":100,"Width":1000,"Height":600,"Maximized":false}""");
        await using (AppDriver app = await StartAsync())
        {
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Rect bounds = app.Window.Current.BoundingRectangle;
            Assert.AreEqual(100 * scale, bounds.Left, 2, "the saved left");
            Assert.AreEqual(100 * scale, bounds.Top, 2, "the saved top");
            Assert.AreEqual(1000 * scale, bounds.Width, 2, "the saved width");
            Assert.AreEqual(600 * scale, bounds.Height, 2, "the saved height");

            // Physical pixels: UI Automation's Resize takes them too, and at
            // 150% an unscaled 1100 is below the window's minimum width.
            app.ResizeWhileModal((int)Math.Round(1100 * scale), (int)Math.Round(650 * scale));
            await AppDriver.WaitAsync(
                () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (1100 * scale)) <= 2,
                Short,
                "the resized window");
            app.Close();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
        }

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "window.json"))))
        {
            Assert.AreEqual(1100, document.RootElement.GetProperty("Width").GetDouble(), 2);
            Assert.AreEqual(650, document.RootElement.GetProperty("Height").GetDouble(), 2);
        }

        await using (AppDriver app = await StartAsync())
        {
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Assert.AreEqual(1100 * scale, app.Window.Current.BoundingRectangle.Width, 2, "the second start uses the saved size");
            Assert.AreEqual(650 * scale, app.Window.Current.BoundingRectangle.Height, 2, "the second start uses the saved height");
        }
    }

    [TestMethod]
    public async Task Minimum_window_fits_the_connect_row_and_status_line()
    {
        await using AppDriver app = await StartAsync();
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("EnvironmentField"), Short, "the advanced options");
        app.SetValue("EnvironmentField", "FKSHH_NOT_ACCEPTED=1");
        using var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        taken.Start();
        int takenPort = ((System.Net.IPEndPoint)taken.LocalEndpoint).Port;
        await app.SetFormForwardsAsync($"L {takenPort}:127.0.0.1:2222");
        _ = await app.ConnectAsync(Modern, password: Password);
        {
            // UI Automation works in physical pixels; the window minimum is in DIPs.
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            app.Resize(1, 1);
            await AppDriver.WaitAsync(
                () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (900 * scale)) <= 2,
                Short,
                "the minimum width");
            await AppDriver.WaitAsync(
                () => Math.Abs(app.Window.Current.BoundingRectangle.Height - (520 * scale)) <= 2,
                Short,
                "the minimum height");
            Rect window = app.Window.Current.BoundingRectangle;
            Note($"smallest window: {window.Width / scale:0}×{window.Height / scale:0} DIP at {scale * 100:0}%");
            Assert.AreEqual(900, window.Width / scale, 2, "minimum width");
            Assert.AreEqual(520, window.Height / scale, 2, "minimum height");
            void Inside(params string[] ids)
            {
                foreach (string id in ids)
                {
                    Rect bounds = app.Get(id).Current.BoundingRectangle;
                    Assert.IsTrue(bounds.Width > 0 && window.Contains(bounds), $"{id} {bounds} is outside the window {window}");
                }
            }

            Inside("StatusLine");
            string status = app.Text("StatusLine");
            string help = app.Get("StatusLine").Current.HelpText;
            Note($"status at 900 px: {status}");
            Assert.IsTrue(status.Length > 80, "the long status line is still the full text (ellipsized on screen)");
            StringAssert.StartsWith(status, "connected · ", "the visible line starts with the host");
            StringAssert.Contains(status, " · env not accepted", "the refused variable is visible before the details");
            Assert.IsTrue(status.IndexOf("fwd failed", StringComparison.Ordinal) is >= 0 and < 120, "the failed forward is in the first 120 characters");
            Assert.IsFalse(status.Contains("SHA256:", StringComparison.Ordinal), "the visible line carries no fingerprint");
            StringAssert.Matches(help, new System.Text.RegularExpressions.Regex("SHA256:[A-Za-z0-9+/=]{40,}"), "the whole fingerprint is in HelpText");
            Assert.IsTrue(help.Length > status.Length, "the whole line is in HelpText");

            await app.ExitAsync();
            await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("TargetField"), Short, "the connect row in the dialog");
            Inside("TargetField", "AuthCombo", "ConnectButton", "SaveSessionButton", "StatusLine");
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Command_line_errors_end_their_tabs_without_dialogs()
    {
        await using AppDriver app = await StartAsync(args: ["user:pw@example.invalid", "bare-host"]);
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 2 && app.Pills().All(pill => pill.Current.ItemStatus.Contains("failed", StringComparison.Ordinal)),
            Short,
            "two failed command-line tabs");

        Assert.AreEqual(0, app.ConnectDialogCount(), "no dialog for a command-line error");

        // A command-line tab that never connected has no terminal to read: its
        // status line carries the message, once its click has selected it (the
        // build VM got slower than an immediate read after its update).
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("a password cannot go on the command line", StringComparison.Ordinal), Short, "the first tab's status");
        // The deleted test asserted the whole status line; a Contains would let
        // a pill or port suffix slip in.
        Assert.AreEqual(
            "a password cannot go on the command line · type it in the tab",
            app.Text("StatusLine"),
            "the refusal on the status line");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the first tab offers Reconnect");
        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("target must be user@host[:port]", StringComparison.Ordinal), Short, "the second tab's status");
        StringAssert.Contains(app.Text("StatusLine"), "target must be user@host[:port]", "the second message");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the second tab offers Reconnect");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_second_start_opens_its_session_in_the_running_window()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "d", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using AppDriver app = await StartAsync();
        // The start selects its right-most tab once every terminal is made: a
        // click before that is undone by it (nightly 319).
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 3 && app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "three startup tabs, the right-most selected");
        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the second tab selected");

        // The user's look (2026-12-03): a jump list item opened its session as
        // the last tab but selected the first tab, whichever tab was active.
        Assert.AreEqual(0, await app.StartSecondCopyAsync("d"), "the second copy hands over and exits");
        await AppDriver.WaitAsync(() => app.Pills().Length == 4, Short, "a tab for d");
        await AppDriver.WaitAsync(
            () => app.Pills()[3].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "the handed-over session's tab is selected");
        Assert.IsFalse(app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "not the first tab");

        int code = await app.StartSecondCopyAsync("a");
        Assert.AreEqual(0, code, "the second copy hands over and exits");
        await AppDriver.WaitAsync(() => app.Pills().Length == 5, Short, "a tab for a");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the handed-over session connects");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");
    }

    [TestMethod]
    public async Task A_second_start_goes_to_the_last_window_or_the_form()
    {
        // Part 1: A_second_start_with_new_opens_the_connection_dialog
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the startup session");

        // A start with no arguments only brings the window forward.
        Assert.AreEqual(0, await app.StartSecondCopyAsync(), "the second copy exits");
        await AppDriver.PauseAsync(500); // negative window: no tab appears
        Assert.AreEqual(1, app.Pills().Length, "no new tab");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");

        // --drawer opens the drawer.
        Assert.AreEqual(0, await app.StartSecondCopyAsync("--drawer"), "the second copy exits");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");

        // --new opens the connection dialog.
        Assert.AreEqual(0, await app.StartSecondCopyAsync("--new"), "the second copy exits");
        await AppDriver.WaitAsync(
            () => app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "TargetField")) is not null,
            Short,
            "the connection dialog");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");

        // Part 2: A_second_start_goes_to_the_window_used_last
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed");
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        await second.OpenSavedAsync("b");  // wait connected
        await AppDriver.WaitAsync(() => second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the second window");
        second.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == second.MainWindowHandle, Short, "the second window is in front");
        Assert.AreEqual(0, await app.StartSecondCopyAsync("c"), "the second copy hands over and exits");
        await AppDriver.WaitAsync(() => string.Join('|', second.PillNames()) == "b tab|c tab", Short, "the handed-over session opens in the window used last");
        Assert.AreEqual("a tab", string.Join('|', app.PillNames()), "not in the first window");
        Assert.AreEqual(2, app.AppWindowHandles().Length, "a handoff opens no window");
        app.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front");
        await AppDriver.WaitAsync(() => second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c connects in the window behind");
        await AppDriver.PauseAsync(500); // negative window: a focus taken by c's connect would show within it
        IntPtr front = AppDriver.ForegroundWindow();
        if (front != app.MainWindowHandle)
        {
            string what;
            try
            {
                AutomationElement.AutomationElementInformation info = AutomationElement.FromHandle(front).Current;
                what = $"class '{info.ClassName}' name '{info.Name}' pid {info.ProcessId} (the app's is {app.ProcessId})";
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or ArgumentException or InvalidOperationException)
            {
                what = ex.GetType().Name;
            }

            Assert.Fail($"a tab connecting in the window behind leaves the front alone: front 0x{front:X} is {what}; first 0x{app.MainWindowHandle:X}, second 0x{second.MainWindowHandle:X}");
        }
        Assert.AreEqual(0, await app.StartSecondCopyAsync("--new"), "the second copy exits");
        try
        {
            await AppDriver.WaitAsync(
                () => app.TopLevelWithId("ConnectDialog") is [var form] && AppDriver.OwnerOf(new IntPtr(form.Current.NativeWindowHandle)) == app.MainWindowHandle,
                Short, "--new opens its dialog over the window used last, now the first");
        }
        catch (TimeoutException ex)
        {
            string forms = string.Join(", ", app.TopLevelWithId("ConnectDialog").Select(form => $"0x{AppDriver.OwnerOf(new IntPtr(form.Current.NativeWindowHandle)):X}"));
            throw new TimeoutException($"{ex.Message}; dialog owners [{forms}], first 0x{app.MainWindowHandle:X}, second 0x{second.MainWindowHandle:X}, foreground 0x{AppDriver.ForegroundWindow():X}, pills '{string.Join('|', app.PillNames())}' / '{string.Join('|', second.PillNames())}'", ex);
        }
    }

    /// <summary>The app's top-level windows that hold a tab strip: one, unless a second window slipped in.</summary>
    private static int MainWindowCount(AppDriver app)
    {
        var byProcess = new PropertyCondition(AutomationElement.ProcessIdProperty, app.ProcessId);
        var strip = new PropertyCondition(AutomationElement.AutomationIdProperty, "TabStrip");
        return AutomationElement.RootElement.FindAll(TreeScope.Children, byProcess).Cast<AutomationElement>()
            .Count(window => window.Current.ControlType == ControlType.Window &&
                window.Current.NativeWindowHandle != 0 &&
                window.FindFirst(TreeScope.Descendants, strip) is not null);
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_saved_session_named_on_the_command_line_connects()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "term", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "boot", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync(args: ["term"]);
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the named session connects");
        Assert.AreEqual("term", AppDriver.PillText(app.Pills()[0]).Split(' ')[0], "the named session's tab");
    }

    [TestMethod]
    public async Task A_target_on_the_command_line_connects_unnamed()
    {
        string keys = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keys);
        File.Copy(Out("client_ed25519"), Path.Combine(keys, "id_ed25519"));

        await using AppDriver app = await StartAsync(args: [$"ssh://sshtest@{FixtureHost.Address}:2222"]);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the typed target connects");
        Assert.AreEqual(1, app.Pills().Length);
        Assert.AreEqual($"{FixtureHost.Address} tab", app.Pills()[0].Current.Name, "the tab has its host's name");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_signed_update_is_offered_and_restarts_into_it()
    {
        const string Tag = "261299.1";
        string copy = Path.Combine(_directory, "GlitchPipe.exe");
        File.Copy(Exe, copy, overwrite: true);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));
        byte[] exeBytes = File.ReadAllBytes(Exe);
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        string signature = Convert.ToBase64String(
            key.SignData(exeBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        (HttpListener good, Task goodLoop, string goodUrl) = StartUpdateServer(exeBytes, signature, Tag);
        Process? restarted = null;
        HttpListener? bad = null;
        Task? badLoop = null;
        try
        {
            var env = new Dictionary<string, string>
            {
                ["SSH_UPDATE_URL"] = goodUrl,
                ["SSH_UPDATE_KEY"] = publicKey,
                ["SSH_UPDATE_VERSION"] = "261213.2",
                ["SSH_UPDATE_DELAY_MS"] = "500",
            };
            await using (AppDriver app = await AppDriver.StartAsync(copy, _directory, env, testName: TestContext.TestName))
            {
                await AppDriver.WaitAsync(
                    () => app.IsShown("UpdatePill") && app.AllText().Contains("update " + Tag, StringComparison.Ordinal),
                    TimeSpan.FromSeconds(30),
                    "UpdatePill shows update " + Tag);
                IntPtr[] windows = app.AppWindowHandles();
                await app.ChordAsync(0x4E, ctrl: true, shift: true);
                AppDriver second = await app.WaitNewAppWindowAsync(windows, "a second window");
                await AppDriver.WaitAsync(() => second.IsShown("UpdatePill"), Short, "the update pill shows in every window");
                await AppDriver.WaitAsync(
                    () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short,
                    "the startup tab connects");
                _ = await TabMenuAsync(app);
                AppDriver.Click(await app.WaitMenuItemAsync("About", Short));
                await AppDriver.WaitAsync(() => app.Find("AboutDialog") is not null, Short, "About opens");
                await AppDriver.WaitAsync(
                    () => app.Text("AboutVersionNote") == "click to update",
                    Short,
                    "the version row offers the update");
                app.Invoke("AboutUpdateLink");
                await AppDriver.WaitAsync(() => app.Find("AboutDialog") is null, Short, "About closes");
                await AppDriver.WaitAsync(() => app.IsShown("UpdateCard"), Short, "the update card");
                Assert.AreEqual($"GlitchPipe {Tag} is ready", app.Text("UpdateCardTitle"), "the card's title");
                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("UpdateCard"), Short, "Escape closes the update card");
                AppDriver.Click(app.Get("UpdatePill"));
                await AppDriver.WaitAsync(() => app.IsShown("UpdateCard"), Short, "the update card");
                Assert.AreEqual($"GlitchPipe {Tag} is ready", app.Text("UpdateCardTitle"), "the card's title");
                await app.WaitFocusAsync("UpdateRestartButton", "Restart Now is the default button");

                app.Invoke("UpdateRestartButton");
                await AppDriver.WaitAsync(() => File.Exists(copy + ".old"), TimeSpan.FromSeconds(15), "the old exe is set aside");
                await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(15), "the old process exits");
                await AppDriver.WaitAsync(() => !File.Exists(copy + ".old"), TimeSpan.FromSeconds(30), "the new instance deletes the .old exe");
                await AppDriver.WaitAsync(() => ProcessFrom(copy) is not null, Short, "a process runs from the copy's path");
                restarted = ProcessFrom(copy);
                Assert.IsNotNull(restarted, "a process runs from the copy's path");
            }

            // The restarted window would take focus from the next app's menu: close it first.
            CloseRestarted(restarted);
            restarted = null;

            // The bad signature: a fresh copy and a .sig over different bytes
            // must leave no pill, and About must say why.
            string badDirectory = Path.Combine(_directory, "bad");
            Directory.CreateDirectory(badDirectory);
            string badCopy = Path.Combine(badDirectory, "GlitchPipe.exe");
            File.Copy(Exe, badCopy, overwrite: true);
            File.WriteAllText(Path.Combine(badDirectory, "known_hosts"), KnownHostLine());
            File.WriteAllText(Path.Combine(badDirectory, "sessions.json"), JsonSerializer.Serialize(new
            {
                version = 4,
                sessions = new object[]
                {
                    new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                },
            }));
            byte[] otherBytes = [.. exeBytes, 7];
            string badSignature = Convert.ToBase64String(
                key.SignData(otherBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            (bad, badLoop, string badUrl) = StartUpdateServer(exeBytes, badSignature, Tag);
            var badEnv = new Dictionary<string, string>
            {
                ["SSH_UPDATE_URL"] = badUrl,
                ["SSH_UPDATE_KEY"] = publicKey,
                ["SSH_UPDATE_VERSION"] = "261213.2",
                ["SSH_UPDATE_DELAY_MS"] = "500",
            };
            await using AppDriver badApp = await AppDriver.StartAsync(badCopy, badDirectory, badEnv, testName: TestContext.TestName);
            // The startup tab's connect focuses its terminal, which would close a menu opened before it.
            await AppDriver.WaitAsync(
                () => badApp.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the startup tab connects");
            (IntPtr menu, _, _) = await TabMenuAsync(badApp);
            AppDriver.Click(await badApp.WaitMenuItemAsync("About", Short));
            await AppDriver.WaitAsync(() => badApp.Find("AboutDialog") is not null, Short, "About opens");
            await AppDriver.WaitAsync(
                () => badApp.Text("AboutVersionNote") == $"(update {Tag} refused: bad signature)",
                Short,
                "the update check finishes");
            // The pill is settled before the note is written: no wait.
            Assert.IsFalse(badApp.IsShown("UpdatePill"), "no pill for a signature that does not verify");
            Assert.IsNull(badApp.Find("AboutUpdateLink"), "About offers nothing to click");
        }
        finally
        {
            if (bad is not null)
            {
                bad.Stop();
                bad.Close();
                if (badLoop is not null)
                {
                    try
                    {
                        await badLoop;
                    }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
                    {
                    }
                }
            }

            good.Stop();
            good.Close();
            try
            {
                await goodLoop;
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
            {
            }

            if (restarted is null)
            {
                // A failure before the assertion may leave the restarted copy
                // running from the test folder: close it like the happy path.
                restarted = ProcessFrom(copy);
            }

            CloseRestarted(restarted);
        }

        static void CloseRestarted(Process? process)
        {
            if (process is null)
            {
                return;
            }

            if (!process.HasExited)
            {
                // Not closed: with its startup tab connected it would ask first.
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5_000);
            }

            process.Dispose();
        }
    }

    /// <summary>A tiny releases API on a free loopback port: releases/latest, the exe and its .sig.</summary>
    internal static (HttpListener Listener, Task Loop, string BaseUrl) StartUpdateServer(byte[] exeBytes, string signature, string tag)
    {
        int port = FreePort();
        string baseUrl = $"http://127.0.0.1:{port}";
        string latest = JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"{baseUrl}/release/{tag}",
            assets = new object[]
            {
                new { name = $"Ssh.App-{tag}.exe", browser_download_url = $"{baseUrl}/Ssh.App-{tag}.exe" },
                new { name = $"Ssh.App-{tag}.exe.sig", browser_download_url = $"{baseUrl}/Ssh.App-{tag}.exe.sig" },
            },
        });
        byte[] latestBytes = Encoding.UTF8.GetBytes(latest);
        byte[] signatureBytes = Encoding.UTF8.GetBytes(signature);
        var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl + "/");
        listener.Start();
        Task loop = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    break;
                }

                try
                {
                    string path = context.Request.Url?.AbsolutePath ?? string.Empty;
                    byte[]? body = path == "/releases/latest" ? latestBytes
                        : path == $"/Ssh.App-{tag}.exe" ? exeBytes
                        : path == $"/Ssh.App-{tag}.exe.sig" ? signatureBytes
                        : null;
                    if (body is null)
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                        continue;
                    }

                    context.Response.StatusCode = 200;
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                {
                    // The client went away or the listener stopped.
                }
            }
        });
        return (listener, loop, baseUrl);
    }

    /// <summary>The app process running from <paramref name="path"/>, if one is still alive.</summary>
    private static Process? ProcessFrom(string path)
    {
        string wanted = Path.GetFullPath(path);
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            try
            {
                if (!process.HasExited && process.MainModule?.FileName is { } name &&
                    string.Equals(Path.GetFullPath(name), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    return process;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Exited while read, or not readable.
            }

            process.Dispose();
        }

        return null;
    }

    [TestMethod]
    public async Task The_last_tabs_reopen_when_asked()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 1 },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the startup tab b");
            await app.OpenSavedInNewTabAsync("a");
            await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a opens");
            await app.OpenSavedInNewTabAsync("c");
            await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c opens");

            // The record is written when a tab knows its session, not only at close.
            string tabsPath = Path.Combine(_directory, "tabs.json");
            await AppDriver.WaitAsync(
                () => File.Exists(tabsPath) && RecordedSessions(tabsPath) == "b|a|c",
                Short,
                "tabs.json lists c once it connects");

            // A Duplicate is a second shell of its session, and it is recorded
            // as one, right where it sits (PLAN.md 3.6, the spec's "record every
            // terminal tab"): b|a|a*|c. The old "each session once" line is
            // replaced on purpose.
            await app.OpenContextMenuAsync(app.Pills()[1]);
            AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
            await AppDriver.WaitAsync(() => app.Pills().Length == 4 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the duplicate connects");

            await AppDriver.WaitAsync(
                () => RecordedSessions(tabsPath) == "b|a|a*|c",
                Short,
                "the record keeps the duplicate where it sits");

            // c goes into a group of its own on the right before the window closes.
            AppDriver.Click(app.Pills().First(pill => pill.Current.Name == "c tab"));
            await AppDriver.WaitAsync(() => app.Pills().First(pill => pill.Current.Name == "c tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "c has the keyboard");
            await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
            await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is not null, Short, "c in a group of its own");
            // The split is the group layout, not the session names: wait for
            // that record too (vetting L-5).
            await AppDriver.WaitAsync(() => SplitIntoTwoGroups(tabsPath), Short, "the group layout after the split");
            await AppDriver.WaitAsync(() => RecordedSessions(tabsPath) == "b|a|a*|c", Short, "the record after the split");
        }

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 4 &&
                    app.GroupPills(0).Length == 3 &&
                    app.GroupPills(1).Length == 1 &&
                    app.GroupPills(0)[2].Current.Name == "a tab" &&
                    app.GroupPills(1)[0].Current.Name == "c tab",
                Short,
                "the four tabs came back, c in its own group, the duplicate titled a tab");
            Assert.AreEqual(4, app.Pills().Length, "every terminal tab came back");
            Assert.AreEqual("b tab,a tab,a tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "the first group's tabs, in order");
            Assert.AreEqual("c tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "c came back in its group");
            Assert.IsTrue(app.Pills()[3].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "c has the keyboard again");
            for (int index = 0; index < 3; index++)
            {
                AppDriver.Click(app.GroupPills(0)[index]);
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"group 1's tab {index} connects");
            }

            // The duplicate came back as a second shell on the first a's connection.
            AppDriver.Click(app.GroupPills(0)[2]);
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("shared with a", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15),
                "the duplicate shares a's connection");

            // Opening the recorded tabs again does not shorten the record: this
            // start is one (a start of its own only to check it was ~3 s; the
            // 2026-12-14 slow-test findings, B).
            Assert.AreEqual("b|a|a*|c", RecordedSessions(Path.Combine(_directory, "tabs.json")), "a start does not shorten the record");
        }

        Assert.AreEqual("b|a|a*|c", RecordedSessions(Path.Combine(_directory, "tabs.json")), "nor does its close");

        // A connect-at-startup session the record never named joins the keyboard's
        // group at the end (vetting C-1): d is not in b|a|a*|c, and c has the keyboard.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 1 },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "d", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 2 },
            },
        }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 5, Short, "the startup tab d gets a pill");
            Assert.AreEqual("d tab", app.GroupPills(1).Last().Current.Name, "d joins the keyboard's group at the end");
            AppDriver.Click(app.GroupPills(1).Last());
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "d connects");
        }

        // Restore the sessions for the legs after it.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 1 },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = false }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "only the startup tab");
            Assert.AreEqual("b tab", app.Pills()[0].Current.Name, "b alone");
        }

        // A start with no startup sessions still records and reopens tabs.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        string noStartupTabsPath = Path.Combine(_directory, "tabs.json");
        foreach (string record in Directory.GetFiles(_directory, "tabs*.json")) // the exe's own one too
        {
            File.Delete(record);
        }

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Find("SessionDrawer") is not null || app.Find("ConnectDialog") is not null,
                Short,
                "the launcher or the dialog with no startup sessions");
            await app.OpenSavedAsync("a");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects without startup");
            await app.OpenSavedInNewTabAsync("c");
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "c connects without startup");
            await AppDriver.WaitAsync(
                () => File.Exists(noStartupTabsPath) && RecordedSessions(noStartupTabsPath) == "a|c",
                Short,
                "tabs are recorded without startup sessions");
        }

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 2 && app.Pills()[1].Current.ItemStatus == "on",
                Short,
                "the last tabs came back without startup sessions");
            Assert.AreEqual("a tab", app.Pills()[0].Current.Name, "a first");
            Assert.AreEqual("c tab", app.Pills()[1].Current.Name, "then c");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(app.Pills()[index]);
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"tab {index} connects");
            }
        }

        // A Duplicate waits only for its own original: pw, still asking for a
        // password nobody types, must not hold it (2026-12-11: a layout's
        // Duplicate stayed "new" while another tab asked).
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "pw", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = string.Empty, terminal = "xterm-256color" },
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(noStartupTabsPath, JsonSerializer.Serialize(new
        {
            version = 2,
            tabs = new object[] { new { session = "pw" }, new { session = "a" }, new { session = "a", duplicate = true } },
            keyboard = 1,
        }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "pw, a and a's duplicate");
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal), Short, "pw asks in the background");
            AppDriver.Click(app.Pills()[2]);
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("shared with a", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15),
                "the duplicate shares a's connection while pw still asks");
            Assert.IsTrue(app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal), "pw is still asking");
        }

        /// <summary>True once tabs.json's layout has a split: the two groups the chord made (vetting L-5).</summary>
        static bool SplitIntoTwoGroups(string path)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                return document.RootElement.TryGetProperty("layout", out JsonElement layout) &&
                    layout.ValueKind == JsonValueKind.Object &&
                    layout.TryGetProperty("split", out JsonElement split) &&
                    split.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(split.GetString());
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return false;
            }
        }
    }

    [TestMethod]
    public async Task A_saved_layout_opens_its_sessions_in_their_places()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        string layoutsPath = Path.Combine(_directory, "layouts.json");

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Find("SessionDrawer") is not null || app.Find("ConnectDialog") is not null, Short, "the launcher");
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        AppDriver.Click(app.Pills().First(pill => pill.Current.Name == "b tab"));
        await AppDriver.WaitAsync(
            () => app.Pills().First(pill => pill.Current.Name == "b tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "b has the keyboard");
        // b goes into a group below a: its strip is under the title bar.
        await app.ChordAsync(0x28, ctrl: true, alt: true, shift: true);
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is not null, Short, "b in a group of its own below");

        // ≡ → Save Layout…: the suggested name, the rule for an empty one, then pair.
        app.Invoke("TabMenuButton");
        AppDriver.Click(await app.WaitMenuItemAsync("Save Layout…", Short));
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutNameField"), Short, "the layout name field");
        Assert.AreEqual("layout 1", app.Value("DrawerLayoutNameField"), "the suggested name");

        // Cancel beside the field leaves the save: nothing is written.
        app.Invoke("DrawerLayoutNameCancel");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerLayoutNameField"), Short, "Cancel closes the save");
        Assert.IsFalse(File.Exists(layoutsPath), "a cancelled save writes nothing");
        app.Invoke("TabMenuButton");
        AppDriver.Click(await app.WaitMenuItemAsync("Save Layout…", Short));
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutNameField"), Short, "the layout name field again");
        await app.WaitFocusAsync("DrawerLayoutNameField", "the layout name field");
        app.SetValue("DrawerLayoutNameField", string.Empty);
        await app.TypeIntoFocusAsync(string.Empty, enter: true);
        // The posted Enter may still be queued: wait for the refusal line
        // (vetting L-17).
        await AppDriver.WaitAsync(
            () => app.Text("DrawerLayoutMessage") == SavedLayouts.NameRule,
            Short,
            "an empty name is refused, under the field");
        Assert.IsTrue(app.IsShown("DrawerLayoutNameField"), "the field keeps the bad name");
        app.SetValue("DrawerLayoutNameField", "pair");
        app.Invoke("DrawerLayoutSave");
        await AppDriver.WaitAsync(() => app.DrawerLayoutRow("pair") is not null, Short, "Save saves the pair layout");

        AutomationElement pair = app.DrawerLayoutRow("pair")!;
        AutomationElement count = pair.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerLayoutCount"))
            ?? throw new InvalidOperationException("the pair row has no tab count");
        Assert.AreEqual("2", count.Current.Name, "the row counts its tabs");
        Assert.AreEqual("a, b", pair.Current.HelpText, "the tooltip lists the tabs");
        await AppDriver.WaitAsync(() => LayoutNames(layoutsPath) == "pair" && LayoutTabs(layoutsPath, "pair") == 2, Short, "layouts.json holds pair with two tabs");

        // Close both tabs: the layout opens into an empty window. b's question
        // hangs under b's own pill in the lower strip, not under the title bar.
        Rect bPill = app.GroupPills(1)[0].Current.BoundingRectangle;
        await app.ClosePillAsync(1);
        Assert.AreEqual("close b?", await app.WaitConfirmAsync());
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect bCard = Card(app);
        Assert.IsTrue(bCard.Top >= (bPill.Bottom / scale) - 1, $"the question hangs under b's pill in the lower strip: card top {bCard.Top:0}, pill bottom {bPill.Bottom / scale:0}");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "1 tab left");
        await app.ClosePillAsync(0);
        await app.WaitConfirmAsync();
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "no tabs left");

        await app.DrawerLayoutMenuAsync("pair", "Open");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.GroupPills(1).Length == 1, Short, "pair opens in its places");
        Assert.AreEqual("a tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "a came back in group 1");
        Assert.AreEqual("b tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "b came back in its group");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "b has the keyboard again");
        for (int index = 0; index < 2; index++)
        {
            AppDriver.Click(app.Pills()[index]);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"the layout's tab {index} connects");
        }

        // A second open, with tabs open, asks once and replaces them (PLAN.md 4.5,
        // the user 2026-12-11): the beside column is replaced on purpose.
        await app.DrawerLayoutMenuAsync("pair", "Open");
        Assert.AreEqual("2 sessions open · close them and open pair?", await app.WaitConfirmAsync());
        Assert.AreEqual("Open", app.Text("ConfirmYesButton"));
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
        Assert.AreEqual(2, app.Pills().Length, "Cancel keeps the open tabs");
        AutomationElement before = app.Pills()[0];
        await app.DrawerLayoutMenuAsync("pair", "Open");
        await app.WaitConfirmAsync();
        app.ConfirmYes();
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 2 } pills && !pills.Any(pill => Automation.Compare(pill, before)) && app.GroupPills(1).Length == 1,
            Short,
            "the layout replaces the open tabs");
        Assert.AreEqual("a tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "a in group 1 again");
        Assert.AreEqual("b tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "b in its group again");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the layout's keyboard tab has it");

        // Saving over pair asks, and Replace writes the joined window: one group.
        await app.ChordAsync(0x26, ctrl: true, alt: true, shift: true); // b back up into a's group
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is null, Short, "one group again");
        // The question is in the layouts section, right under the field, not at
        // the drawer's foot where it went unseen (2026-12-11); Cancel keeps the
        // field and its name, and Replace then writes it.
        await app.SaveLayoutAsync("pair");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutCancel"), Short, "the replace question");
        Assert.AreEqual("replace the layout pair?", app.Text("DrawerLayoutMessage"));
        Assert.AreEqual("Replace", app.Text("DrawerLayoutYes"));
        Rect asked = app.Get("DrawerLayoutMessage").Current.BoundingRectangle;
        Rect field = app.Get("DrawerLayoutNameField").Current.BoundingRectangle;
        Rect tree = app.Get("DrawerTree").Current.BoundingRectangle;
        Assert.IsTrue(asked.Top >= field.Bottom - 1 && asked.Bottom <= tree.Top + 1, $"the question sits between the field and the sessions: field {field}, question {asked}, tree {tree}");
        app.Invoke("DrawerLayoutCancel");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerLayoutCancel"), Short, "the question gone after Cancel");
        Assert.AreEqual("pair", app.Value("DrawerLayoutNameField"), "Cancel keeps the field and its name");
        await app.WaitFocusAsync("DrawerLayoutNameField", "the field has the keyboard again");

        // Clicking the layout's row while saving picks it to save over: its name
        // goes into the field and the question asks; it does not open it
        // (2026-12-11: the click opened the layout).
        app.SetValue("DrawerLayoutNameField", "other");
        await app.DragAsync(app.DrawerLayoutRow("pair")!, 0); // a press and release in place, as the drawer's drag tests reach its rows
        try
        {
            await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutCancel"), Short, "the replace question after the row click");
        }
        catch (TimeoutException ex)
        {
            // Which way it went wrong (full gate 490): the save closed and the
            // click opened the layout, or the click never arrived.
            throw new TimeoutException(
                $"{ex.Message}; name field shown: {app.IsShown("DrawerLayoutNameField")}, layout opened (its question up): {app.IsShown("ConfirmText")}, pills: {app.Pills().Length}",
                ex);
        }
        Assert.AreEqual("replace the layout pair?", app.Text("DrawerLayoutMessage"), "the clicked layout is the one asked about");
        Assert.AreEqual("pair", app.Value("DrawerLayoutNameField"), "the click put its name in the field");
        Assert.IsFalse(app.IsShown("ConfirmText"), "the click did not open the layout");
        app.Invoke("DrawerLayoutYes");
        await AppDriver.WaitAsync(() => LayoutIsOneGroup(layoutsPath, "pair"), Short, "pair holds one group now");

        // Rename through the row menu, then delete: the last one hides the section.
        await app.DrawerLayoutMenuAsync("pair", "Rename…");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutNameField"), Short, "the rename field");
        Assert.AreEqual("pair", app.Value("DrawerLayoutNameField"), "the name is in the field");
        await app.WaitFocusAsync("DrawerLayoutNameField", "the rename field");
        await app.TypeIntoFocusAsync("quad", enter: true);
        await AppDriver.WaitAsync(() => app.DrawerLayoutRow("quad") is not null && app.DrawerLayoutRow("pair") is null, Short, "renamed to quad");

        await app.DrawerLayoutMenuAsync("quad", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutCancel"), Short, "the delete question");
        Assert.AreEqual("delete the layout quad?", app.Text("DrawerLayoutMessage"));
        app.Invoke("DrawerLayoutYes");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerLayoutsSection"), Short, "the section goes with the last layout");
        await AppDriver.WaitAsync(() => LayoutNames(layoutsPath) == string.Empty, Short, "layouts.json has no layouts");

        static string LayoutNames(string path)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                return string.Join(',', document.RootElement.GetProperty("layouts").EnumerateArray().Select(layout => layout.GetProperty("name").GetString()));
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException)
            {
                return "<none>";
            }
        }

        static int LayoutTabs(string path, string name)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement layout = document.RootElement.GetProperty("layouts").EnumerateArray()
                    .First(item => item.GetProperty("name").GetString() == name);
                return layout.GetProperty("tabs").GetArrayLength();
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return -1;
            }
        }

        static bool LayoutIsOneGroup(string path, string name)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement layout = document.RootElement.GetProperty("layouts").EnumerateArray()
                    .First(item => item.GetProperty("name").GetString() == name).GetProperty("layout");
                return !layout.TryGetProperty("split", out _) && layout.GetProperty("tabs").GetArrayLength() == 2;
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    [TestMethod]
    public async Task A_layout_brings_every_window_back()
    {
        object Saved(string name, bool ownWindow) => new { name, folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", ownWindow };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new { version = 5, folders = Array.Empty<string>(), sessions = new[] { Saved("plain", false), Saved("own", true) } }));
        static bool Connected(AppDriver window) => window.PillCount() == 1 && window.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal);
        Rect placed;
        await using (AppDriver app = await StartAsync())
        {
            await app.OpenSavedAsync("plain");
            await AppDriver.WaitAsync(() => Connected(app), Short, "plain connects");
            IntPtr[] before = app.AppWindowHandles();
            await app.OpenSavedAsync("own");
            AppDriver own = await app.WaitNewAppWindowAsync(before, "own opens a window");
            await AppDriver.WaitAsync(() => Connected(own), Short, "own connects in its window");
            double scale = own.Scale();
            Rect work = own.WorkArea();
            own.Place(new Rect(work.Left + (60 * scale), work.Top + (50 * scale), 950 * scale, 560 * scale));
            placed = own.WindowRect();

            // Saved from the first window, the layout has both.
            app.BringToFront();
            await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front");
            await app.SaveLayoutAsync("both");
            await AppDriver.WaitAsync(() => app.DrawerLayoutRow("both") is not null, Short, "the layout is saved");
            AutomationElement row = app.DrawerLayoutRow("both")!;
            AutomationElement count = row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerLayoutCount"));
            Assert.AreEqual("2 in 2 windows", count.Current.Name, "the row counts the tabs of every window");
            Assert.AreEqual("plain\nown", row.Current.HelpText, "the tooltip has a line for each window");

            // The × of one window closes them all.
            own.PostClose();
            Assert.AreEqual("1 session open in this window · close it?", await own.WaitConfirmAsync(step: "closing own's window"));
            own.Invoke("ConfirmMore1");
            await AppDriver.WaitAsync(() => app.HasExited, Short, "Close All 2 Windows closes the app");
        }

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.Find("SessionDrawer") is not null, Short, "the launcher");
            IntPtr[] before = app.AppWindowHandles();
            await app.DrawerLayoutMenuAsync("both", "Open");
            AppDriver own = await app.WaitNewAppWindowAsync(before, "own's window comes back");
            await AppDriver.WaitAsync(() => Connected(app) && Connected(own), Short, "both windows connect");
            Assert.AreEqual("plain tab/own tab", $"{string.Join('|', app.PillNames())}/{string.Join('|', own.PillNames())}", "each session in its window");
            Rect back = own.WindowRect();
            Assert.AreEqual(placed.Left, back.Left, 2, $"own's place: saved at {placed}, back at {back}");
            Assert.AreEqual(placed.Top, back.Top, 2, $"own's place: saved at {placed}, back at {back}");
            await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the window it was saved from is in front");

            // Opened again it asks once for both, and takes the place of both.
            before = app.AppWindowHandles();
            await app.DrawerLayoutMenuAsync("both", "Open");
            Assert.AreEqual("2 sessions open in 2 windows · close them and open both?", await app.WaitConfirmAsync());
            app.ConfirmYes();
            AppDriver again = await app.WaitNewAppWindowAsync(before, "own's window is a new one");
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 2 && Connected(app) && Connected(again), Short, "the old window is gone and both connect");
            await AppDriver.WaitAsync(() => app.LocalPortsTo(2222).Length == 2, Short, "no connection is left of the old ones");
        }
    }

    [TestMethod]
    public async Task A_start_deletes_an_old_unpacked_copy_of_the_app()
    {
        string old = Path.Combine(Path.GetTempPath(), ".net", "GlitchPipe", "test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(old);
        await File.WriteAllTextAsync(Path.Combine(old, "app.dll"), "old");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        try
        {
            await using AppDriver app = await StartAsync();
            await AppDriver.WaitAsync(() => !Directory.Exists(old), Short, "the old copy deleted");
        }
        finally
        {
            if (Directory.Exists(old))
            {
                Directory.Delete(old, recursive: true);
            }
        }
    }

    /// <summary>The right quarter of the last pill: a drop there lands after it.</summary>
    private static Point AfterLastPill(AppDriver app)
    {
        Rect last = app.Pills()[^1].Current.BoundingRectangle;
        return new Point(last.Right - (last.Width / 4), last.Top + (last.Height / 2));
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task Real_input_clicks_a_button()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Find("NewTabButton") is not null, Short, "the new tab button");
        // With no saved sessions the app opens the connection dialog at startup.
        // Closed first, so this test's real click is what opens it; one that is
        // still opening would keep the front from the main window.
        var target = new PropertyCondition(AutomationElement.AutomationIdProperty, "TargetField");
        await AppDriver.WaitAsync(() => app.FindAnywhere(target) is not null, Short, "the startup dialog");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.FindAnywhere(target) is null, Short, "the startup dialog closed");
        app.BringToFront();
        RealInput.BringToForeground(app.MainWindowHandle);
        await RealInput.ClickAsync(app.Find("NewTabButton")!, app.MainWindowHandle);
        await AppDriver.WaitAsync(
            () => app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "TargetField")) is not null,
            Short,
            "the connection dialog");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_real_fast_double_click_on_a_pills_close_only_asks()
    {
        RealInput.SkipUnlessAvailable();
        object Session(string name) => new
        {
            name,
            folder = "",
            host = FixtureHost.Address,
            port = 2222,
            user = "sshtest",
            auth = "key",
            keyPath = Out("client_ed25519"),
            terminal = "xterm-256color",
        };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new[] { Session("tab-one"), Session("tab-two"), Session("tab-three") },
        }));
        await using AppDriver app = await StartAsync(args: ["tab-one", "tab-two", "tab-three"]);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 3 } pills &&
                pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output" && HasActivityMark(pill)), // the mark: a tab still connecting closes unasked (nightly 846)
            TimeSpan.FromSeconds(20),
            "three connected tabs");
        app.BringToFront();
        RealInput.BringToForeground(app.MainWindowHandle);

        // Only the active pill shows its × (PLAN.md 7): the right-most startup tab's.
        string firstTitle = app.PillTitle(Array.FindIndex(app.Pills(), pill => pill.Current.ItemStatus == "on"));
        await RealInput.DoubleClickAsync(app.CloseTabButtons()[0], app.MainWindowHandle);
        await AppDriver.WaitAsync(
            () => app.Text("ConfirmText") == $"close {firstTitle}?", Short, "the close question");
        await AppDriver.PauseAsync(500); // negative window: the second click must not confirm or close the tab
        Assert.AreEqual(3, app.Pills().Length, "the second click did not close the tab");
        Assert.IsTrue(app.IsShown("ConfirmText"), "the card is still up");
        Assert.IsFalse(IsMaximized(app), "the second click did not maximize the window");

        await AppDriver.PauseAsync((int)GetDoubleClickTime() + 100); // negative window: past the card's guard
        // The card is a popup of the app, so it, not the main window, has the foreground.
        await RealInput.ClickAsync(
            app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "ConfirmCancelButton"))!,
            IntPtr.Zero);
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the card gone");
        Assert.AreEqual(3, app.Pills().Length, "Cancel keeps the tabs");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_real_double_click_on_the_caption_maximizes_and_restores()
    {
        RealInput.SkipUnlessAvailable();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "s", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        app.Resize(900, 520);
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer") || app.Find("NewTabButton") is not null, Short, "the launcher");
        app.BringToFront();
        RealInput.BringToForeground(app.MainWindowHandle);
        Rect plus = app.Find("NewTabButton")!.Current.BoundingRectangle;
        var point = new Point(plus.Right + 100, plus.Top + (plus.Height / 2));
        await RealInput.DoubleClickAtAsync(point, app.MainWindowHandle);
        await AppDriver.WaitAsync(() => IsMaximized(app), Short, "the window maximized");
        Rect restoredPlus = app.Find("NewTabButton")!.Current.BoundingRectangle;
        var restoredPoint = new Point(restoredPlus.Right + 100, restoredPlus.Top + (restoredPlus.Height / 2));
        await RealInput.DoubleClickAtAsync(restoredPoint, app.MainWindowHandle);
        await AppDriver.WaitAsync(() => !IsMaximized(app), Short, "the window restored");
    }

    private static bool IsMaximized(AppDriver app) =>
        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized;

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task The_taskbar_jump_list_lists_recent_sessions_and_opens_one()
    {
        RealInput.SkipUnlessAvailable();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        object Session(string name) => new
        {
            name,
            folder = "",
            host = FixtureHost.Address,
            port = 2222,
            user = "sshtest",
            auth = "key",
            keyPath = Out("client_ed25519"),
            terminal = "xterm-256color",
        };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new[] { Session("alpha"), Session("beta") },
        }));
        // Without a test's instance name the app would ask for updates by itself.
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { checkForUpdates = false }));
        var env = new Dictionary<string, string>
        {
            ["SSH_INSTANCE_NAME"] = string.Empty,
            ["SSH_RECENT_SESSIONS"] = Path.Combine(_directory, "recent-sessions.json"),
        };
        // A window smaller than the desktop: one that covers a whole small monitor
        // counts as full screen and the taskbar drops behind it (gate 685).
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 600, false), Path.Combine(_directory, "window.json"));
        // The taskbar as it was before the app: the test's button is the one
        // that shows a running window afterwards (see TaskbarButton).
        HashSet<string> taskbarBefore = [.. TaskbarButtons().Select(button => button.Current.Name)];
        await using AppDriver app = await StartAsync(env: env);
        try
        {
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer") || app.Find("NewTabButton") is not null, Short, "the launcher");
            await app.OpenSavedAsync("alpha");
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "alpha connected");
            await app.OpenSavedAsync("beta");
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "beta connected");

            app.BringToFront();
            RealInput.BringToForeground(app.MainWindowHandle);

            // Only the test's own button: never another by a likeness of name
            // (a user's pinned "Ssh (2)", another program, was right-clicked,
            // 2026-12-18). None, or more than one, means nothing is clicked.
            (AutomationElement? found, string seen) = TaskbarButton(taskbarBefore);
            if (found is not { } taskbar)
            {
                Assert.Inconclusive($"no one taskbar button newly shows the test's window (buttons: {seen}); nothing was clicked");
                return;
            }

            Rect button = taskbar.Current.BoundingRectangle;
            string picked = $"button '{taskbar.Current.Name}' at {button} of process {taskbar.Current.ProcessId}";
            await RealInput.ClickAsync(taskbar, IntPtr.Zero, right: true);

            try
            {
                await AppDriver.WaitAsync(() => JumpListItem("Quick Connect…") is not null, Short, "the jump list");
            }
            catch (TimeoutException ex)
            {
                // Which button was right-clicked, and what was under its middle (gate 684:
                // the click reached the app's own terminal on the build laptop).
                var middle = new NativePoint { X = (int)Math.Round(button.Left + (button.Width / 2)), Y = (int)Math.Round(button.Top + (button.Height / 2)) };
                IntPtr under = GetAncestor(WindowFromPoint(middle), GaRoot);
                var name = new char[256];
                int length = GetClassName(under, name, name.Length);
                string shot = AppDriver.ScreenShot("jump-list");
                throw new AssertFailedException($"{ex.Message}; {picked}; under its middle 0x{under:X} '{new string(name, 0, Math.Max(length, 0))}'; screen: {Path.GetFileName(shot)}", ex);
            }
            // The list is rebuilt once the app is idle after a connection, so
            // wait for the connection's entries rather than read once.
            foreach (string name in new[] { "beta", "alpha", "Saved Sessions…" })
            {
                await AppDriver.WaitAsync(() => JumpListItem(name) is not null, Short, $"the jump list shows {name}");
            }

            // The shell fills the list anew as it opens: take an item that stays.
            AutomationElement? alphaItem = null;
            Rect before = Rect.Empty;
            await AppDriver.WaitAsync(
                () =>
                {
                    try
                    {
                        if (alphaItem is not null && !before.IsEmpty && alphaItem.Current.BoundingRectangle == before)
                        {
                            return true;
                        }
                    }
                    catch (ElementNotAvailableException)
                    {
                    }

                    alphaItem = JumpListItem("alpha");
                    before = alphaItem?.Current.BoundingRectangle ?? Rect.Empty;
                    return false;
                },
                Short,
                "alpha in the opened jump list");
            await RealInput.ClickAsync(alphaItem!, IntPtr.Zero);
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "the item opens in the running window");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the opened alpha connects");
            Assert.AreEqual(1, MainWindowCount(app), "one main window");
        }
        finally
        {
            // A jump list left open keeps the foreground from every later test.
            if (JumpListItem("Quick Connect…") is not null)
            {
                await RealInput.KeyAsync(0x1B, expectedProcess: null);
            }

            EndStrayApps(app);
        }
    }

    [TestMethod]
    public async Task A_renamed_session_leaves_the_jump_list()
    {
        string name = "jl" + Guid.NewGuid().ToString("N")[..8];
        string renamed = "rn" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession(name, "sshtest", "key", Out("client_ed25519")));
        File.WriteAllText(Path.Combine(_directory, "recent-sessions.json"), $$"""{"version":1,"names":["{{name}}"],"removed":[]}""");
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => JumpListHolds(name) == true, Short, $"the jump list holds {name}");

        await app.EditSavedAsync(name);
        app.SetValue("FormName", renamed);
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync(renamed);
        await AppDriver.WaitAsync(() => JumpListHolds(name) == false, Short, $"the jump list drops {name} once it is renamed");
    }

    [TestMethod]
    public async Task A_favorite_is_starred_listed_and_kept_by_an_edit()
    {
        string name = "fv" + Guid.NewGuid().ToString("N")[..8];
        string renamed = "fr" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession(name, "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        // Null while the row is not there: "no star" is never read off a missing row.
        bool? Starred(string row) => app.DrawerSessionRow(row) is { } shown
            ? shown.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerRowFavorite")) is not null
            : null;

        await app.DrawerMenuAsync(name, "Favourite");
        await AppDriver.WaitAsync(() => Starred(name) == true, Short, "the row's star");
        await AppDriver.WaitAsync(() => JumpListHolds(name) == true, Short, "a favorite never connected is in the taskbar menu");

        await app.DrawerMenuAsync(name, "Duplicate");
        await app.WaitSavedAsync(name + " (2)");
        await AppDriver.WaitAsync(() => Starred(name + " (2)") is not null, Short, "the duplicate's row");
        Assert.AreEqual(false, Starred(name + " (2)"), "a duplicate is not a favorite");

        await app.EditSavedAsync(name);
        app.SetValue("FormName", renamed);
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync(renamed);
        await AppDriver.WaitAsync(() => JumpListHolds(renamed) == true, Short, "an edit in the form keeps the favorite");
        // Save closes the pending edit dialog.
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closed");

        await app.DrawerMenuAsync(renamed, "Favourite");
        await AppDriver.WaitAsync(() => Starred(renamed) == false, Short, "the star goes");
        await AppDriver.WaitAsync(() => JumpListHolds(renamed) == false, Short, "and the taskbar menu drops it");
    }

    /// <summary>
    /// The app's taskbar button, on a taskbar only (any monitor's): named after
    /// its window, or after the exe or a pinned shortcut that says "ssh". A
    /// matching button anywhere else belongs to another window, and the click
    /// lands on whatever covers it (gate 678: the app's own terminal, with two
    /// explorer processes running).
    /// </summary>
    private static List<AutomationElement> TaskbarButtons()
    {
        var buttons = new List<AutomationElement>();
        foreach (string bar in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            for (IntPtr tray = FindWindowEx(IntPtr.Zero, IntPtr.Zero, bar, null); tray != IntPtr.Zero; tray = FindWindowEx(IntPtr.Zero, tray, bar, null))
            {
                buttons.AddRange(AutomationElement.FromHandle(tray).FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>());
            }
        }

        return buttons;
    }

    /// <summary>
    /// The test app's taskbar button: the one that shows a running window it
    /// did not before the app started. Its name is no guide: a running exe's
    /// button is named after the exe ("GlitchPipe - 1 running window"), a pinned
    /// shortcut's after the shortcut ("Ssh - 1 running window pinned" on the
    /// build laptop), and a user's own copy may be pinned as "Ssh (2)".
    /// </summary>
    private static (AutomationElement? Button, string Seen) TaskbarButton(HashSet<string> before)
    {
        List<AutomationElement> buttons = TaskbarButtons();
        AutomationElement[] fresh =
        [
            .. buttons.Where(button => !before.Contains(button.Current.Name) &&
                                       button.Current.Name.Contains(" running window", StringComparison.Ordinal)),
        ];
        // Each monitor's taskbar shows the app: one name, the main taskbar's first.
        return (
            fresh.Select(button => button.Current.Name).Distinct().Count() == 1 ? fresh[0] : null,
            string.Join(", ", buttons.Select(button => $"'{button.Current.Name}'")));
    }

    /// <summary>
    /// An item of the open jump list, by its name. The list is a window of the
    /// shell's that neither UI Automation's root nor EnumWindows shows;
    /// FindWindowEx does (2026-12-03).
    /// </summary>
    private static AutomationElement? JumpListItem(string name)
    {
        // A closed list stays as a hidden ("cloaked") window with its old items.
        // Its title is "Jump List for <name>" in Windows' display language, the
        // name being the exe's description or a pinned shortcut's: take the
        // shown list, whatever its title (gate 678). Only a visible window is
        // asked: a hung program's hidden one (the laptop's XboxPcTray, run 801)
        // holds UI Automation for 15 s, the whole wait.
        const int cloaked = 14;
        for (IntPtr list = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
             list != IntPtr.Zero;
             list = FindWindowEx(IntPtr.Zero, list, "Windows.UI.Core.CoreWindow", null))
        {
            if (IsWindowVisible(list) && DwmGetWindowAttribute(list, cloaked, out int hidden, sizeof(int)) == 0 && hidden == 0 &&
                AutomationElement.FromHandle(list).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name)) is { } item)
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a taskbar jump list file holds <paramref name="text"/> (UTF-16, at
    /// any byte offset): Windows keeps each app's list in
    /// Recent\CustomDestinations\*.customDestinations-ms. Null when a file could
    /// not be read (it is being written): a wait takes neither answer from that.
    /// </summary>
    private static bool? JumpListHolds(string text)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Recent), "CustomDestinations");
        if (!Directory.Exists(folder))
        {
            return false;
        }

        byte[] needle = Encoding.Unicode.GetBytes(text);
        try
        {
            foreach (string file in Directory.GetFiles(folder, "*.customDestinations-ms"))
            {
                if (File.ReadAllBytes(file).AsSpan().IndexOf(needle) >= 0)
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? title);

    /// <summary>A failed handover can leave a second app from the test's exe; end it.</summary>
    private static void EndStrayApps(AppDriver app)
    {
        string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") ?? string.Empty;
        foreach (Process process in Process.GetProcessesByName("GlitchPipe"))
        {
            try
            {
                if (process.Id != app.ProcessId &&
                    string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process ended or cannot be inspected; nothing to end.
            }
        }
    }

    /// <summary>The top-level tabs' session names joined by '|', a Duplicate marked '*'.</summary>
    private static string RecordedSessions(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return Sessions(document.RootElement.GetProperty("tabs"));
    }

    /// <summary>Each recorded window's tabs joined by '|', windows joined by '/'; empty while unreadable.</summary>
    private static string RecordedWindows(string path)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            return string.Join('/', document.RootElement.GetProperty("windows").EnumerateArray().Select(window => Sessions(window.GetProperty("tabs"))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>The remote X display's root pointer, from rdp_x.sh's one "X Y" line.</summary>
    private static (int X, int Y) RemotePointer()
    {
        string output = Fixture("rdp_x.sh", "pointer");
        string[] matches = [.. output
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => Regex.IsMatch(line, @"^\d+ \d+$"))];
        if (matches.Length != 1)
        {
            Assert.Fail($"rdp_x.sh pointer: expected one 'X Y' line, got:\n{output}");
        }

        string[] parts = matches[0].Split(' ');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private static void PaintRemote(string rrggbb)
    {
        string output = Fixture("rdp_x.sh", "paint", rrggbb);
        Assert.AreEqual(string.Empty, output, $"rdp_x.sh paint {rrggbb}");
    }

    /// <summary>Pixels of the RDP surface's captured element within 24 of the colour in each channel.</summary>
    private static int PixelsNear(AppDriver app, string rrggbb)
    {
        (_, _, IReadOnlyList<string> pixels) = app.ElementPixels(app.Get("RdpSurface"));
        (int red, int green, int blue) = Rgb(rrggbb);
        return pixels.Count(pixel =>
        {
            (int r, int g, int b) = Rgb(pixel);
            return Near(r, g, b, red, green, blue);
        });
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out FullScreenRect rect);

    [TestMethod]
    public async Task The_maximized_window_stops_at_the_taskbar()
    {
        await using AppDriver app = await StartAsync();
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect work = SystemParameters.WorkArea;
        double workBottom = work.Bottom * scale;
        WindowPattern window = (WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern);
        Rect normal = app.Window.Current.BoundingRectangle;
        double gap = normal.Right - app.Get("CloseButton").Current.BoundingRectangle.Right;
        window.SetWindowVisualState(WindowVisualState.Maximized);
        await AppDriver.WaitAsync(
            () =>
            {
                Rect rect = app.Window.Current.BoundingRectangle;
                return window.Current.WindowVisualState == WindowVisualState.Maximized &&
                    rect.Height > 100 &&
                    rect.Bottom <= workBottom + (8 * scale);
            },
            Short,
            "the maximized window stops at the taskbar");
        Rect bounds = app.Window.Current.BoundingRectangle;
        Assert.IsTrue(bounds.Bottom <= workBottom + (8 * scale), $"the window bottom is under the taskbar: {bounds} work={work}");
        Assert.IsTrue(bounds.Bottom >= workBottom - (20 * scale), $"the window still reaches the taskbar: {bounds} work={work}");
        double workRight = work.Right * scale;
        double maximizedGap = workRight - app.Get("CloseButton").Current.BoundingRectangle.Right;
        Assert.IsTrue(Math.Abs(maximizedGap - gap) <= 1, $"the close button keeps its gap: normal {gap:0.0}, maximized {maximizedGap:0.0}");

        window.SetWindowVisualState(WindowVisualState.Normal);
        await AppDriver.WaitAsync(() => window.Current.WindowVisualState == WindowVisualState.Normal, Short, "the window is normal again");
        var transform = (TransformPattern)app.Window.GetCurrentPattern(TransformPattern.Pattern);
        Rect before = app.Window.Current.BoundingRectangle;
        transform.Resize(300, 200);
        await AppDriver.WaitAsync(
            () =>
            {
                Rect now = app.Window.Current.BoundingRectangle;
                return Math.Abs(now.Width - before.Width) > 1 || Math.Abs(now.Height - before.Height) > 1;
            },
            Short,
            "the window takes the smaller size");
        Rect smallest = app.Window.Current.BoundingRectangle;
        Assert.IsTrue(smallest.Width >= (900 * scale) - 1, $"the smallest width is 900 DIP: {smallest}");
        Assert.IsTrue(smallest.Height >= (520 * scale) - 1, $"the smallest height is 520 DIP: {smallest}");
    }
}
