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

// The window tests: the remote desktop.
public sealed partial class AcceptanceTests
{
    /// <summary>The control's own reasons that mean the session ended normally.</summary>
    private static readonly int[] NormalRdpEndReasons = [1, 2, 3];

    /// <summary>
    /// Waits for an RDP tab's connected status while answering Windows' own
    /// certificate question if it shows: that dialog blocks the connect until
    /// answered, so one helper answers it inside the wait (vetting L-6).
    /// <paramref name="connected"/> is the state to wait for, the connected
    /// RDP status by default; a slow VM's late question is still answered.
    /// </summary>
    private static async Task ConnectedRdpAsync(AppDriver app, Func<bool>? connected = null, string what = "the rdp connection", TimeSpan? timeout = null)
    {
        connected ??= () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal);
        await AppDriver.WaitAsync(
            () => app.AnswerRdpCertificateIfShown() is var _ && connected(),
            timeout ?? TimeSpan.FromSeconds(30),
            what);
    }

    [TestMethod]
    public async Task Rdp_full_screen_covers_the_monitor_and_the_strip_leaves_it()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "xrdp", folder = string.Empty, host = FixtureHost.Address, port = 3390, user = "sshtest", auth = "password", protocol = "rdp", rdp = new { } },
                new { name = "ssh", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string windowPath = Path.Combine(_directory, "window.json");
        // Small enough for a 1280x752 desktop (1920x1200 at 150%, the build laptop): a
        // bigger window is moved by Windows and its saved place differs (gate 685).
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, false, RdpClipboardNoticed: true) { RdpStripPinned = true }, windowPath);
        string tracePath = Path.Combine(_directory, "rdp-full-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });
        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(app, what: "the RDP session connects");
        (int Width, int Height, string _) = await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(() => app.Pills().Length > 0, Short, "the RDP pill");
        Rect before = app.Window.Current.BoundingRectangle;
        string title = app.PillTitle(0);
        Rect monitor = MonitorPixels(app);
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        app.BringToFront();
        await AppDriver.PauseAsync(300);

        await WaitRdpReadyAsync(app, "the first menu");
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AutomationElement normalItem = await app.WaitMenuItemAsync("Full Screen", Short);
        Assert.IsFalse(normalItem.Current.IsOffscreen, "a connected RDP tab offers Full Screen");
        await CloseTabMenuAsync(app, menu);

        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "the window covers the monitor");

        Assert.IsFalse(app.IsShown("DrawerButton"), "the header is gone");
        Assert.IsFalse(app.IsShown("StatusLine"), "the status line is gone");
        Rect surfaceRect = app.Get("RdpSurface").Current.BoundingRectangle;
        Assert.IsTrue(SameRect(surfaceRect, monitor, 1), $"the remote desktop covers the monitor; surface={surfaceRect} monitor={monitor} window={app.Window.Current.BoundingRectangle}");
        (int FitWidth, int FitHeight, string Remote) = await WaitForRdpSizeAsync(app, (Width, Height), TimeSpan.FromSeconds(15));
        int expectedWidth = (int)Math.Floor(monitor.Width / 4) * 4;
        int expectedHeight = (int)Math.Floor(monitor.Height / 4) * 4;
        Assert.AreEqual($"{expectedWidth}x{expectedHeight}", Remote, "the remote size is the monitor's, rounded to 4");

        Rect strip = app.Get("RdpStrip").Current.BoundingRectangle;
        Assert.AreEqual(monitor.Top, strip.Top, 1, "the strip is at the monitor's top");
        Assert.AreEqual(28 * scale, strip.Height, 1, "the strip is 28");
        Assert.AreEqual(520 * scale, strip.Width, 1, "the strip is 520");
        Assert.AreEqual(monitor.Left + (monitor.Width / 2), strip.Left + (strip.Width / 2), 1, "the strip is centred");
        Rect stripTitle = app.Get("RdpStripTitle").Current.BoundingRectangle;
        Rect stripStatus = app.Get("RdpStripStatus").Current.BoundingRectangle;
        Rect stripPin = app.Get("RdpStripPin").Current.BoundingRectangle;
        Rect stripExit = app.Get("RdpExitFullScreen").Current.BoundingRectangle;
        foreach (Rect element in new[] { stripTitle, stripStatus, stripPin, stripExit })
        {
            Assert.IsTrue(element.Left >= strip.Left && element.Right <= strip.Right && element.Top >= strip.Top && element.Bottom <= strip.Bottom, $"inside the strip: {element} in {strip}");
        }

        Assert.IsTrue(stripTitle.Right <= stripStatus.Left && stripStatus.Right <= stripPin.Left && stripPin.Right <= stripExit.Left, "title, status, pin, exit, left to right");
        Assert.AreEqual(title, app.Text("RdpStripTitle"), "the strip names the tab");
        StringAssert.StartsWith(app.Text("RdpStripStatus"), "connected");
        Assert.AreEqual("Exit Full Screen", app.Get("RdpExitFullScreen").Current.Name, "the exit's name");
        Assert.IsFalse(ShowsWindowOfClass(app, "BBarWindowClass"), "the control's own connection bar is not shown: the strip is the only bar");

        app.Invoke("RdpExitFullScreen");
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), TimeSpan.FromSeconds(15), "the window is back");
        Assert.IsTrue(app.IsShown("DrawerButton"), "the header is back");
        Assert.IsTrue(app.IsShown("StatusLine"), "the status line is back");
        Assert.IsFalse(app.IsShown("RdpStrip"), "the strip is gone");
        (int BackWidth, int BackHeight, string _) = await WaitForRdpSizeAsync(app, (FitWidth, FitHeight), TimeSpan.FromSeconds(15));
        Assert.AreEqual((Width, Height), (BackWidth, BackHeight), "the remote size is back");

        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Maximized);
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized,
            Short,
            "the window is maximised");
        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "maximised, then full screen");
        // The strip opens on the next full-screen tick, a moment after the window
        // covers the monitor: the build laptop got here first (gate 684).
        await AppDriver.WaitAsync(() => app.Find("RdpExitFullScreen") is not null, Short, "the strip's exit");
        app.Invoke("RdpExitFullScreen");
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized,
            TimeSpan.FromSeconds(15),
            "leaving full screen keeps the maximised window");

        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Normal);
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Normal,
            Short,
            "the window is normal before the SSH tab");
        // The state changes before the window has moved back: the drawer's row
        // is clicked where it will be.
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), Short, "the normal window is back in place");
        // A double click on the row opens it in a new tab beside the connected
        // RDP tab. Just after full screen the remote desktop's control can still
        // hold the keyboard, so the row menu's Menu key missed it (gate runs 375
        // and 407, focus runs 500 and 502); a real mouse double click does not
        // depend on the keyboard (a posted one did nothing on the drawer's own
        // window). Without real input the row menu has to do.
        await app.ShowDrawerAsync();
        AutomationElement sshRow = app.DrawerSessionRow("ssh") ?? throw new InvalidOperationException("the ssh row is not in the drawer");
        System.Windows.Rect rowRect = sshRow.Current.BoundingRectangle;
        if (RealInput.Available)
        {
            await RealInput.DoubleClickAsync(sshRow, IntPtr.Zero);
        }
        else
        {
            await app.OpenSavedInNewTabAsync("ssh");
        }

        try
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "ssh opens in a new tab");
        }
        catch (TimeoutException ex)
        {
            string trace = TraceText(tracePath);
            string shotAfter = AppDriver.ScreenShot("after-double-click");
            throw new TimeoutException($"{ex.Message}; row at {rowRect}, screenshot '{shotAfter}'; status '{app.Text("StatusLine")}', pill '{app.Pills()[0].Current.ItemStatus}'; rdp trace tail:\n{trace[Math.Max(0, trace.Length - 4000)..]}", ex);
        }
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the SSH tab connects");
        (menu, _, _) = await TabMenuAsync(app);
        AutomationElement? sshItem = app.Find("TabMenuFullScreen");
        Assert.IsTrue(sshItem is null || sshItem.Current.IsOffscreen, "an SSH tab has no Full Screen");
        await CloseTabMenuAsync(app, menu);

        // Tab groups (PLAN.md 7): the SSH tab in a group of its own beside the
        // RDP tab, so the last full screen starts from a split window.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is not null, Short, "the SSH tab in a group of its own");
        AppDriver.Click(app.Pills()[0]);

        // Both groups' status lines are on screen now, so the RDP tab's pill
        // says when it has the keyboard ("on", with no state word: connected).
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus == "on",
            TimeSpan.FromSeconds(15),
            "the RDP tab has the keyboard, connected");
        await AppDriver.PauseAsync(300);
        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Maximized);
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized,
            Short,
            "maximised before the last full screen");
        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "full screen for the close");
        await AppDriver.WaitAsync(
            () => SameRect(app.Get("RdpSurface").Current.BoundingRectangle, monitor, 1),
            Short,
            $"from a split, the remote desktop still covers the monitor: {app.Get("RdpSurface").Current.BoundingRectangle} in {monitor}");
        Assert.AreEqual(0, app.ShownTerminals().Length, "the other group's terminal is hidden in full screen");

        app.Close();
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(5), "the window closes");
        WindowPlacement saved = WindowPlacement.Load(windowPath)!;
        Assert.IsTrue(saved.Maximized, "the maximised state is saved");
        Assert.AreEqual(100, saved.Left, 1, "the normal left is saved");
        Assert.AreEqual(100, saved.Top, 1, "the normal top is saved");
        Assert.AreEqual(1000, saved.Width, 1, "the normal width is saved");
        Assert.AreEqual(600, saved.Height, 1, "the normal height is saved");
        Assert.IsTrue(saved.RdpStripPinned, "the pin is kept at close");
    }

    [TestMethod]
    public async Task Rdp_full_screen_ends_with_the_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        WindowPlacement.Save(new WindowPlacement(100, 100, 1280, 840, false, RdpClipboardNoticed: true), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(app, what: "the RDP session connects");

        Rect before = app.Window.Current.BoundingRectangle;
        Rect monitor = MonitorPixels(app);
        IntPtr menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "the window covers the monitor");

        var pattern = (WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern);
        pattern.SetWindowVisualState(WindowVisualState.Minimized);
        await AppDriver.WaitAsync(() => pattern.Current.WindowVisualState == WindowVisualState.Minimized, TimeSpan.FromSeconds(15), "the window is minimised");
        await AppDriver.PauseAsync(500); // a window that comes back by itself does so at once
        Assert.AreEqual(WindowVisualState.Minimized, pattern.Current.WindowVisualState, "the window stays minimised");
        pattern.SetWindowVisualState(WindowVisualState.Normal);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), TimeSpan.FromSeconds(15), "the window comes back where it was before full screen");
        Assert.IsTrue(app.IsShown("DrawerButton"), "the header is back after minimising");
        Assert.IsTrue(app.IsShown("StatusLine"), "the status line is back after minimising");

        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "full screen again");

        var watch = Stopwatch.StartNew();
        TimeSpan nextLogOff = TimeSpan.Zero;
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            app.AnswerRdpCertificateIfShown();
            if (app.IsShown("StatusReconnect") && app.Text("StatusLine").StartsWith("disconnected · ", StringComparison.Ordinal))
            {
                break;
            }

            if (watch.Elapsed >= nextLogOff)
            {
                Note($"rdp_end.sh at {watch.Elapsed.TotalSeconds:0.0}s: {Fixture("rdp_end.sh").Trim()}");
                nextLogOff = watch.Elapsed + TimeSpan.FromSeconds(2);
            }

            await Task.Delay(200);
        }

        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), TimeSpan.FromSeconds(15), "the tab's end leaves full screen");
        Assert.IsTrue(app.IsShown("RdpEndedCard"), "the ended card is shown");
        Assert.IsTrue(app.IsShown("RdpEndedReconnect"), "its Reconnect is shown");
        Assert.IsFalse(app.IsShown("RdpStrip"), "the strip is gone");
    }

    /// <summary>The window's tab menu, opened from its header button.</summary>
    /// <summary>
    /// The tab menu shows Full Screen only while the RDP tab is connected when
    /// it opens. A resize (maximising) makes the fixture's server reconnect a
    /// moment later, so the menu may open in that moment without the item
    /// (full gate 499: the VM's trace shows the menu opening ~1 s after the
    /// maximise; focus run 501: the menu listed the item, then closed before
    /// the click). The menu opens once the RDP pill says "on"; a menu without
    /// the item, or one that closes before the click, is opened again once the
    /// tab is back, as a user would, and a second miss fails with what it had.
    /// </summary>
    private static async Task WaitRdpReadyAsync(AppDriver app, string what) =>
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus == "on",
            TimeSpan.FromSeconds(30),
            $"the RDP tab connected, with the keyboard, before {what}");

    private static async Task<IntPtr> ClickFullScreenAsync(AppDriver app)
    {
        string first = string.Empty;
        for (int attempt = 1; ; attempt++)
        {
            await WaitRdpReadyAsync(app, attempt == 1 ? "Full Screen" : "Full Screen, again");
            (IntPtr menu, _, string[] items) = await TabMenuAsync(app);
            AutomationElement? item = null;
            if (items.Contains("Full Screen"))
            {
                // Null when the menu closed under the click: the reconnect took the keyboard.
                item = await app.WaitMenuItemOrCloseAsync(menu, "Full Screen", TimeSpan.FromSeconds(3));
            }

            if (item is not null)
            {
                AppDriver.Click(item);
                return menu;
            }

            string seen = $"[{string.Join(" | ", items)}], pill '{app.Pills()[0].Current.ItemStatus}'";
            Assert.AreEqual(1, attempt, $"the tab menu offers Full Screen once the RDP tab is back: first {first}, then {seen}");
            first = seen;
            if (app.TopLevelWindows().Contains(menu))
            {
                await CloseTabMenuAsync(app, menu);
            }

            await AppDriver.PauseAsync(1000); // the resize's reconnect starts a moment later: let it begin
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task An_rdp_session_asks_its_password_in_a_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });
        await app.OpenSavedAsync("xrdp");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the RDP login dialog");
        Assert.IsFalse(app.Text("StatusLine").StartsWith("connecting to", StringComparison.Ordinal), "nothing is contacted yet");
        Assert.IsFalse(app.IsShown("ConnectButton"), "the RDP form is not shown");
        StringAssert.Contains(app.Text("RdpLoginTarget"), $"sshtest@{FixtureHost.Address}:3390");
        Assert.AreEqual("sshtest", app.Value("RdpLoginUser"));
        await app.WaitFocusAsync("RdpLoginPassword", "the password box has the focus");
        Assert.IsTrue(app.IsShown("RdpLoginSave"), "a saved RDP session offers save");
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "RdpLoginSave"), "save starts unticked");

        // An empty Connect says so and keeps the dialog.
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.Text("RdpLoginMessage") == "enter the password", Short, "the empty password message");
        Assert.IsTrue(app.IsShown("RdpLoginDialog"), "the dialog stays for an empty password");

        // An empty user is refused the same way: the password must not be
        // carried into a later connect under another user.
        app.SetValue("RdpLoginUser", "");
        app.SetValue("RdpLoginPassword", "leak-check");
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.Text("RdpLoginMessage") == "enter the user", Short, "the empty user message");
        Assert.IsTrue(app.IsShown("RdpLoginDialog"), "the dialog stays for an empty user");
        app.SetValue("RdpLoginUser", "sshtest");
        app.SetValue("RdpLoginPassword", Password);

        Rect dialog = app.Find("RdpLoginDialog")!.Current.BoundingRectangle;
        foreach (string id in new[] { "RdpLoginTarget", "RdpLoginUser", "RdpLoginPassword", "RdpLoginSave", "RdpLoginConnect", "RdpLoginCancel" })
        {
            Assert.IsTrue(dialog.Contains(app.Find(id)!.Current.BoundingRectangle), $"{id} sits inside the dialog");
        }

        Rect user = app.Find("RdpLoginUser")!.Current.BoundingRectangle;
        Rect password = app.Find("RdpLoginPassword")!.Current.BoundingRectangle;
        Assert.AreEqual(user.Left, password.Left, 0.5, "the fields line up");
        Rect connect = app.Find("RdpLoginConnect")!.Current.BoundingRectangle;
        Rect cancel = app.Find("RdpLoginCancel")!.Current.BoundingRectangle;
        Assert.AreEqual(connect.Top, cancel.Top, 0.5, "Connect and Cancel sit on one row");
        Assert.IsTrue(cancel.Left >= connect.Right - 0.5, "Cancel sits after Connect");
        Assert.IsTrue(connect.Right > dialog.Left + (dialog.Width / 2), "the actions sit at the bottom right");
        double dialogScale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Assert.IsTrue(connect.Bottom <= dialog.Bottom && dialog.Bottom - connect.Bottom <= 24 * dialogScale, "the actions sit at the bottom");

        Toggle(app, "RdpLoginSave");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await ConnectedRdpAsync(
            app,
            () => app.Text("StatusLine").StartsWith("connected · rdp", StringComparison.Ordinal),
            "the RDP login");
        await AppDriver.WaitAsync(() => TraceText(tracePath).Contains("logon assumed", StringComparison.Ordinal), Short, "the assumed xrdp logon");
        Assert.IsNull(app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "xrdp never confirms the logon, so nothing is saved");
        StringAssert.Contains(app.Text("StatusLine"), "password not saved yet: the server has not confirmed the logon");
        await app.ClosePillAsync(0);
        _ = await app.WaitConfirmAsync();
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the tab closes");
        Assert.IsNull(app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "closing the tab stores nothing either");
    }

    [TestMethod]
    public async Task A_background_rdp_tab_waits_until_shown()
    {
        // Part 1: A_background_rdp_tab_asks_when_shown
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "a-rdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {}, "startup": true },
              { "name": "b-rdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {}, "startup": true },
              { "name": "c-key", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "startup": true } ] }
            """);
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
        await AppDriver.WaitAsync(
            () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the key tab is active");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
                  app.Pills()[1].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "both background RDP tabs say asks");

        await AppDriver.PauseAsync(1000); // negative window: a tab that is not shown must not open a dialog
        Assert.IsNull(app.Find("RdpLoginDialog"), "no dialog for a background tab");

        // Tab groups (PLAN.md 7): a tab that is shown but does not have the
        // keyboard keeps its question waiting. The key tab moves to a group of
        // its own; the RDP tab left as group 1's front is shown, and still asks.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "the key tab's own group");
        await AppDriver.WaitAsync(
            () => app.Pills().Any(pill => pill.Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal) && pill.Current.ItemStatus.Contains("asks", StringComparison.Ordinal)),
            Short,
            "a shown RDP tab keeps asks");
        string statuses = string.Join(" | ", app.Pills().Select(pill => pill.Current.Name + "=" + pill.Current.ItemStatus));
        Assert.IsTrue(
            app.Pills()[1].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal) &&
            app.Pills()[1].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            $"the second RDP tab is shown and still asks: {statuses}");
        await AppDriver.PauseAsync(1000); // negative window: a shown tab without the keyboard opens nothing
        Assert.IsNull(app.Find("RdpLoginDialog"), "no dialog while the RDP tab is only shown");

        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the shown RDP tab asks");
        Assert.AreEqual("sshtest", app.Value("RdpLoginUser"));
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("failed", StringComparison.Ordinal), Short, "the cancelled tab");

        // Cancel ends the tab, and Reconnect asks again.
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("login cancelled", StringComparison.Ordinal), Short, "the cancelled login");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's Reconnect");
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "Reconnect asks again");
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("login cancelled", StringComparison.Ordinal) && !app.IsShown("RdpLoginDialog"),
            Short,
            "the cancelled reconnect");
        Assert.IsFalse(app.IsShown("RdpLoginDialog"), "the reconnect's dialog is gone");

        // The second tab was waiting without ever being shown; closing it
        // must not open a dialog for a tab that is gone.
        int waiting = Array.FindLastIndex(app.Pills(), pill => pill.Current.ItemStatus.Contains("asks", StringComparison.Ordinal));
        await app.ClosePillAsync(waiting);
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the waiting tab closes");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the closed tab
        Assert.IsNull(app.Find("RdpLoginDialog"), "a tab closed while it waits opens nothing");

        // Part 2: An_ended_background_rdp_tab_leaves_the_keyboard_alone
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await using var relay = new TcpRelay(2222, holdUpstream: true);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        string key = JsonSerializer.Serialize(Out("client_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "a", "folder": "", "host": {{JsonSerializer.Serialize(FixtureHost.Address)}}, "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{key}}, "terminal": "xterm-256color" },
              { "name": "b", "folder": "", "host": {{JsonSerializer.Serialize(FixtureHost.Address)}}, "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{key}}, "terminal": "xterm-256color" },
              { "name": "hop-held", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": "sshtest",
                "auth": "key", "keyPath": {{key}}, "terminal": "xterm-256color" },
              { "name": "rdp-held", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "hop-held", "rdp": {} } ] }
            """);

        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a opens");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b opens");
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "b in a group of its own");
        await app.OpenSavedInNewTabAsync("rdp-held");
        await AppDriver.WaitAsync(() => relay.Accepted == 1, Short, "the rdp tab's jump host connection");
        await app.ChordAsync(0x25, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "group 1 takes the keyboard");

        Assert.IsFalse(app.IsShown("RdpEndedReconnect"), "precondition: the rdp tab is still connecting when group 1 takes the keyboard");
        relay.Drop();
        await AppDriver.WaitAsync(() => app.IsShown("RdpEndedReconnect"), Short, "the background rdp tab ends with its card");
        // Focus() runs in the same dispatcher operation that shows the card, so no wait is needed for a steal.
        Assert.IsFalse(app.Get("RdpEndedReconnect").Current.HasKeyboardFocus, "the ended background tab's Reconnect does not take the keyboard");
        Assert.IsTrue(app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "a keeps the keyboard");
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await app.WaitFocusAsync("RdpEndedReconnect", "the ended tab's Reconnect takes the keyboard when its group does");
    }

    [TestMethod]
    public async Task An_rdp_tab_asks_an_unknown_jump_host_in_its_dialog()
    {
        // Part 1: An_rdp_tab_asks_its_jump_host_key_in_its_dialog
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Empty); // the jump host is unknown
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password); // its name before 2026-12-24: the start gives it the jump host's

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "the jump host's key dialog");
        StringAssert.Contains(
            app.Text("RdpHostKeyText"),
            $"The authenticity of host '[{FixtureHost.Address}]:2222' can't be established.");
        Assert.IsNull(app.Dialog(), "no system dialog for the jump host's key");
        await app.WaitFocusAsync("RdpHostKeyCancel", "Cancel is the default");

        Rect dialog = app.Find("RdpHostKeyDialog")!.Current.BoundingRectangle;
        foreach (string id in new[] { "RdpHostKeyText", "RdpHostKeyAccept", "RdpHostKeyCancel" })
        {
            Assert.IsTrue(dialog.Contains(app.Find(id)!.Current.BoundingRectangle), $"{id} sits inside the dialog");
        }

        Rect accept = app.Find("RdpHostKeyAccept")!.Current.BoundingRectangle;
        Rect cancel = app.Find("RdpHostKeyCancel")!.Current.BoundingRectangle;
        Assert.AreEqual(accept.Top, cancel.Top, 0.5, "Accept and Cancel sit on one row");
        Assert.IsTrue(cancel.Left >= accept.Right - 0.5, "Cancel sits after Accept");
        Assert.IsTrue(accept.Right > dialog.Left + (dialog.Width / 2), "the actions sit at the bottom right");
        double dialogScale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Assert.IsTrue(accept.Bottom <= dialog.Bottom && dialog.Bottom - accept.Bottom <= 24 * dialogScale, "the actions sit at the bottom");

        // Declining writes nothing and ends the tab as the box did.
        app.Invoke("RdpHostKeyCancel");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("was not trusted", StringComparison.Ordinal), Short, "the declined key's ending");
        StringAssert.Contains(app.Text("StatusLine"), $"host key for [{FixtureHost.Address}]:2222 was not trusted");
        Assert.IsFalse(
            File.Exists(app.KnownHostsPath) && File.ReadAllText(app.KnownHostsPath).Length > 0,
            "declining writes nothing");

        // A changed key is a hard failure here: no Replace, unlike an SSH tab.
        byte[] other = new byte[51];
        Random.Shared.NextBytes(other);
        string wrong = $"[{FixtureHost.Address}]:2222 ssh-ed25519 {Convert.ToBase64String(other)}\n";
        File.WriteAllText(app.KnownHostsPath, wrong);
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains($"host key changed for [{FixtureHost.Address}]:2222", StringComparison.Ordinal), Short, "the changed key's ending");
        // Negative window: the SSH tab's question comes right after its ending.
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(app.IsShown("ConfirmYesButton"), "no Replace for a remote desktop's jump host");
        Assert.AreEqual(wrong, File.ReadAllText(app.KnownHostsPath), "the stored key stays");
        File.WriteAllText(app.KnownHostsPath, string.Empty);

        // Reconnect asks again; accepting saves the jump host's key and the
        // saved RDP password reaches the connected tab (no login dialog).
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "Reconnect asks the key again");
        app.Invoke("RdpHostKeyAccept");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the connected rdp tab");
        string[] lines = File.ReadAllLines(app.KnownHostsPath);
        Assert.AreEqual(1, lines.Length, "one line for the jump host's key");
        StringAssert.Contains(lines[0], $"[{FixtureHost.Address}]:2222");
        Assert.IsNull(app.Dialog(), "both questions were in the tab");

        // Part 2: An_rdp_tab_connected_from_its_form_asks_its_jump_host_over_it
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Empty); // the jump host is unknown
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "hop", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "hop", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:3390 via {FixtureHost.Address}:2222", Password);

        await app.EditSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the session's form");
        app.Invoke("ConnectButton");

        // The jump host's key is unknown: its page opens over the form.
        try
        {
            await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "the jump host's key page over the form");
        }
        catch (TimeoutException ex)
        {
            // What the tab was doing instead, so a hang says where it waits.
            AutomationElement? box = app.Dialog();
            throw new TimeoutException(
                $"{ex.Message}; status '{app.Text("StatusLine")}', message '{app.Text("MessageLine")}', " +
                $"pill '{app.Pills().FirstOrDefault()?.Current.ItemStatus}', form shown {app.IsShown("ConnectButton")}, " +
                $"login page {app.IsShown("RdpLoginDialog")}, system box '{(box is null ? string.Empty : AppDriver.DialogText(box))}'",
                ex);
        }
        StringAssert.Contains(app.Text("RdpHostKeyText"), $"The authenticity of host '[{FixtureHost.Address}]:2222' can't be established.");
        app.Invoke("RdpHostKeyAccept");

        // Then the jump host's password, also over the form.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the jump host's password page over the form");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop");
        await app.WaitFocusAsync("RdpLoginPassword", "the jump password box has the focus");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via hop (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the jump, connected from its form");
        Assert.AreEqual(1, File.ReadAllLines(app.KnownHostsPath).Count(line => line.Contains(":2222", StringComparison.Ordinal)), "the accepted jump key is kept");
    }

    [TestMethod]
    public async Task A_background_rdp_tab_waits_with_its_jump_host_key()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Empty); // the jump host is unknown
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "a-rdp", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {}, "startup": true },
              { "name": "b-key", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "startup": true } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:3390 via {FixtureHost.Address}:2222", Password);

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "two startup tabs");
        await AppDriver.WaitAsync(
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the key tab is active");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the background RDP tab says asks");

        await AppDriver.PauseAsync(1000); // negative window: a tab that is not shown must not open a page
        Assert.IsNull(app.Find("RdpHostKeyDialog"), "no page for a background tab");

        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "the shown RDP tab asks");
        app.Invoke("RdpHostKeyCancel");
    }

    /// <summary><c>hop</c> asks for its password; <c>inner</c> is a key session through it.</summary>
    private void SeedPasswordJump()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222) + KnownHostLine(2223));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "hop", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "inner", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2223, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "jump": "hop" } ] }
            """);
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Closing_the_window_with_an_rdp_tab_exits_promptly()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        for (int attempt = 1; attempt <= 1; attempt++) // one round: the nightly repeats it (vetting L-19/L-20)
        {
            // AppDriver's dispose removes its prefix's credentials, so each
            // iteration starts with its own saved RDP password.
            AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
            await using AppDriver app = await StartAsync();
            Assert.IsNotNull(app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "the RDP password was saved for this app");
            await OpenSavedSessionAsync(app, "xrdp");
            try
            {
                await ConnectedRdpAsync(
                    app,
                    () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    "the RDP session to connect");
            }
            catch (TimeoutException)
            {
                throw new AssertFailedException($"RDP did not connect; status '{app.Text("StatusLine")}', message '{app.Text("MessageLine")}'");
            }
            app.Close();
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
            app.ConfirmYes();
            await AppDriver.WaitAsync(
                () => app.HasExited,
                TimeSpan.FromSeconds(3),
                $"the RDP window to close (attempt {attempt})");
        }
    }

    [TestMethod]
    public async Task An_rdp_session_says_the_clipboard_is_shared_and_warns_once()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        await using AppDriver app = await StartAsync(clipboardNoticed: false);

        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(
            app,
            () => app.Text("StatusLine").Contains("clipboard shared", StringComparison.Ordinal),
            "the clipboard is named in the status");
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the clipboard notice");
        StringAssert.Contains(app.Text("ConfirmText"), "clipboard shared with");
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a notice has one action");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the notice");

        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.IsShown("EmptyNewConnection"), Short, "the empty state after the last tab");

        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(
            app,
            () => app.Text("StatusLine").Contains("clipboard shared", StringComparison.Ordinal),
            "the second connection");
        await AppDriver.PauseAsync(500); // negative window, anchored on the second connection
        Assert.IsFalse(app.IsShown("ConfirmText"), "the clipboard notice is shown once");
    }

    [TestMethod]
    public async Task Rdp_reconnect_tries_once()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // The RDP control sends its connection request at once; the ended card's
        // cause check (PLAN.md 3.13) connects and sends nothing, and is not a
        // reconnect. Count the two apart.
        int rdpConnects = 0;
        int bareConnects = 0;
        using var stop = new CancellationTokenSource();
        Task acceptLoop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                    bool sent = client.Client.Poll(300_000, SelectMode.SelectRead) && client.Client.Available > 0;
                    if (sent)
                    {
                        Interlocked.Increment(ref rdpConnects);
                    }
                    else
                    {
                        Interlocked.Increment(ref bareConnects);
                    }
                    client.Client.LingerState = new LingerOption(true, 0);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }
            }
        });

        try
        {
            File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
            {
                version = 4,
                sessions = new object[]
                {
                    new { name = "fake-rdp", folder = "", host = "127.0.0.1", port, user = "sshtest", auth = "password", protocol = "rdp", rdp = new { }, startup = true },
                },
            }));
            AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:{port}", Password);

            await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RECONNECT_INTERVAL"] = "1" });
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, TimeSpan.FromSeconds(20), "the startup RDP tab");
            await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), TimeSpan.FromSeconds(20), "the failed RDP tab's links");

            // The startup connect failed, so the ended card's cause check connects once;
            // count it before taking the "before" counts, or it could land after them.
            await AppDriver.WaitAsync(() => Volatile.Read(ref bareConnects) == 1, Short, "the startup failure's cause check");

            int before = Volatile.Read(ref rdpConnects);
            int bareBefore = Volatile.Read(ref bareConnects);

            app.Invoke("StatusReconnect");
            await AppDriver.WaitAsync(() => Volatile.Read(ref rdpConnects) == before + 1, Short, "one reconnect attempt");
            bool reconnecting = false;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(4)) // negative window: no timed retry and no retry wording
            {
                reconnecting |= app.Text("StatusLine").Contains("reconnecting", StringComparison.Ordinal);
                await AppDriver.PauseAsync(50);
            }

            Assert.AreEqual(before + 1, Volatile.Read(ref rdpConnects), "one attempt, no timed retries");
            Assert.AreEqual(bareBefore + 1, Volatile.Read(ref bareConnects), "the ended card's cause check connects once, and sends nothing");
            Assert.IsFalse(reconnecting, "the RDP tab never says reconnecting");
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await acceptLoop;
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Rdp_opens_a_saved_session_and_fits_the_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });
        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);

        async Task<(int Width, int Height, string Remote)> WaitRdpAsync((int, int)? different, TimeSpan timeout, string what)
        {
            try
            {
                return await WaitForRdpSizeAsync(app, different, timeout);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"{ex.Message}; {what} trace:\n{TraceText(tracePath)}", ex);
            }
        }

        (int Width, int Height, string Remote) = await WaitRdpAsync(null, TimeSpan.FromSeconds(30), "first fit");
        Assert.AreEqual(0, Width % 2, "the width is even");
        Assert.AreEqual(0, Height % 2, "the height is even");
        Assert.IsTrue(Width >= 200 && Height >= 200, $"{Width}×{Height} is clamped to at least 200×200");
        Assert.AreEqual($"{Width}x{Height}", Remote, "the remote desktop has the tab's size");
        Assert.IsFalse(HasActivityMark(app.Pills()[0]), "an RDP tab has no activity mark");

        app.Resize(1100, 800);
        (int NewWidth, int NewHeight, string NewRemote) = await WaitRdpAsync((Width, Height), TimeSpan.FromSeconds(15), "resize fit");
        Assert.AreNotEqual((Width, Height), (NewWidth, NewHeight), "a resize changes the remote size");
        Assert.AreEqual($"{NewWidth}x{NewHeight}", NewRemote, "the remote desktop follows the resize");
        Assert.AreEqual(0, NewWidth % 2);
        Assert.AreEqual(0, NewHeight % 2);

        // The drawer opens and closes over the connected desktop: the remote
        // display keeps its size and the tab never says it is resizing.
        string rdpStatus = app.Text("StatusLine");
        Assert.IsFalse(rdpStatus.Contains("certificate not verified", StringComparison.Ordinal), "a direct RDP connection is not tunnel-warned");
        await app.ShowDrawerAsync();
        await AppDriver.PauseAsync(500); // the drawer stays open long enough to resize the desktop if it would
        await app.HideDrawerAsync();
        await AppDriver.PauseAsync(ResizeDebounceMs + 500); // negative window: a resize would start after the debounce
        Assert.AreEqual(rdpStatus, app.Text("StatusLine"), "the drawer did not resize the remote desktop");
        Assert.IsFalse(app.Text("StatusLine").Contains("resizing", StringComparison.Ordinal), "never resizing");

        // Closing the only, connected tab asks, then leaves a fresh tab: the
        // app stays up (PLAN.md 7).
        Assert.AreEqual(1, app.Pills().Length);
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.IsShown("EmptyNewConnection") && app.PillCount() == 0, Short, "the empty state after the last tab");
        Assert.IsFalse(app.HasExited, "the app is still up");
        Assert.IsNull(app.Dialog(), "no error dialog");
        app.Invoke("EmptyNewConnection"); await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from the empty state"); Assert.AreEqual(string.Empty, app.Value("TargetField"), "the fresh form is empty");
    }

    /// <summary>
    /// A window resized while the tab is still connecting (here: while the
    /// certificate question is up) is fitted once the desktop is connected,
    /// instead of keeping the size the connect started with.
    /// </summary>
    [TestMethod]
    public async Task Rdp_a_resize_while_connecting_is_fitted_once_connected()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        await OpenSavedSessionAsync(app, "xrdp");
        await AppDriver.WaitAsync(() => app.Dialog() is not null, Short, "the rdp certificate dialog");
        string before = TraceText(tracePath);
        Match started = Regex.Match(before, @"connect (\d+)x(\d+)");
        Assert.IsTrue(started.Success, $"the trace records the size the connect started with:\n{before}");
        if (TraceLineCount(before, "connected") > 0)
        {
            Assert.Inconclusive($"the control connected before its certificate question, so this resize is not one made while connecting:\n{before}");
        }

        // UI Automation refuses to resize a window under a modal dialog, so
        // this resizes it the way a window manager does.
        app.ResizeWhileModal(1000, 700);
        await app.AnswerRdpCertificateAsync(Short);

        // Without the refit the status keeps the connect size, and this times out.
        (int, int) connectSize = (
            int.Parse(started.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(started.Groups[2].Value, CultureInfo.InvariantCulture));
        (int Width, int Height, string Remote) fit;
        try
        {
            fit = await WaitForRdpSizeAsync(app, connectSize, TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}; connect {connectSize} trace:\n{TraceText(tracePath)}", ex);
        }

        string trace = TraceText(tracePath);
        Note($"connect {connectSize}, fitted {fit.Width}x{fit.Height}, trace:\n{trace}");
        Assert.AreEqual($"{fit.Width}x{fit.Height}", fit.Remote, "the remote desktop has the fitted size");
        StringAssert.Contains(trace, $"resize in-place {fit.Width}x{fit.Height}", "the connected desktop was fitted in place");
        Assert.IsFalse(trace.Contains("reconnect-blocked", StringComparison.Ordinal),
            $"a resize before the logon waits for it; it is not reported blocked:\n{trace}");
    }

    /// <summary>
    /// Review Focus 5: a server that cannot resize in place either reconnects at
    /// the new size or says it blocked the resize; it never reports a size the
    /// remote desktop does not have. The hook makes xrdp take this path even
    /// though it can resize in place.
    /// </summary>
    [TestMethod]
    public async Task Rdp_a_server_that_cannot_resize_in_place_reconnects_or_says_so()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_RDP_RESIZE"] = "reconnect",
            ["SSH_RDP_TRACE"] = tracePath,
        });

        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        (int Width, int Height, string _) = await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30));

        app.Resize(1100, 800);

        // The status and rdp_size.sh must agree once the status has stopped
        // changing for 2 s: until then the reconnect may still be moving the
        // remote desktop. (5 s proved the same and cost 3 s a run.)
        string status = string.Empty;
        var watch = Stopwatch.StartNew();
        TimeSpan statusSince = TimeSpan.Zero;
        bool ended = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(45))
        {
            app.AnswerRdpCertificateIfShown();
            string now = app.Text("StatusLine");
            if (now != status)
            {
                status = now;
                statusSince = watch.Elapsed;
            }
            else if (status.StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                (status.EndsWith(" · resized by reconnecting", StringComparison.Ordinal) ||
                 status.Contains(" · resize blocked by the server", StringComparison.Ordinal)) &&
                watch.Elapsed - statusSince >= TimeSpan.FromSeconds(2))
            {
                break;
            }

            if (app.IsShown("StatusReconnect"))
            {
                ended = true;
                break;
            }

            await AppDriver.PauseAsync(250);
        }

        string remote = Fixture("rdp_size.sh").Trim();
        string trace = TraceText(tracePath);
        Match size = Regex.Match(status, @"^connected · rdp · (\d+)×(\d+) @(\d+)%");
        bool reconnected = size.Success && status.EndsWith(" · resized by reconnecting", StringComparison.Ordinal);
        bool blocked = size.Success && status.Contains(" · resize blocked by the server", StringComparison.Ordinal);
        Note($"outcome: reconnected={reconnected} blocked={blocked} old={Width}x{Height} " +
            $"status='{status}' rdp_size.sh='{remote}' ended={ended} trace:\n{trace}");
        Assert.IsFalse(ended, $"the tab ended during the resize; status '{status}', trace:\n{trace}");
        Assert.IsTrue(reconnected || blocked,
            $"within 45 s the tab neither reconnected at the new size nor said the server blocked it; " +
            $"status '{status}', rdp_size.sh '{remote}', trace:\n{trace}");
        Assert.IsFalse(trace.Contains("resize in-place ", StringComparison.Ordinal),
            "the hook skips the in-place resize");

        (int NewWidth, int NewHeight) = (
            int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture));
        Assert.AreEqual($"{NewWidth}x{NewHeight}", remote, "the status never shows a size the remote desktop does not have");
        if (reconnected)
        {
            Assert.AreNotEqual((Width, Height), (NewWidth, NewHeight), "a reconnect reports the new size");
            StringAssert.Contains(trace, $"reconnect-started {NewWidth}x{NewHeight}");
        }
        else
        {
            Assert.AreEqual((Width, Height), (NewWidth, NewHeight), "a blocked resize keeps the old size");
            StringAssert.Contains(trace, "resize reconnect-blocked ");
        }

        // Closing the connected tab leaves the app up in its empty state.
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the rdp tab closed");
        Assert.IsFalse(app.HasExited, "the app is still up");
        Assert.IsNull(app.Dialog(), "no error dialog");
    }

    [TestMethod]
    public async Task Rdp_settings_and_credentials_follow_the_form()
    {
        // Part 1: Rdp_settings_are_saved_from_the_form
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });
        app.SelectCombo("ProtocolCombo", "rdp");
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "3390");
        app.SetValue("UserField", "sshtest");
        app.SetValue("FormName", "dc");
        if (((TogglePattern)app.Get("RdpClipboardCheck").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On)
        {
            Toggle(app.Get("RdpClipboardCheck"));
        }

        Toggle(app.Get("RdpPrintersCheck"));
        app.SelectCombo("RdpAudioCombo", "off");
        app.SelectCombo("RdpKeysCombo", "full screen only");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed after Save");

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(session => session.GetProperty("name").GetString() == "dc");
            Assert.AreEqual("rdp", row.GetProperty("protocol").GetString());
            JsonElement rdp = row.GetProperty("rdp");
            Assert.IsFalse(rdp.GetProperty("clipboard").GetBoolean());
            Assert.IsFalse(rdp.GetProperty("printers").GetBoolean());
            Assert.AreEqual("off", rdp.GetProperty("audio").GetString());
            Assert.AreEqual("fullScreen", rdp.GetProperty("keys").GetString());
        }

        await app.EditSavedAsync("dc");
        Assert.AreEqual("off", app.ComboSelection("RdpAudioCombo"), "re-selecting the session refills audio");
        Assert.AreEqual("full screen only", app.ComboSelection("RdpKeysCombo"), "and keys");
        Assert.AreEqual(ToggleState.Off,
            ((TogglePattern)app.Get("RdpClipboardCheck").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState);

        // Part 2: Rdp_form_asks_and_an_unsaved_form_keeps_its_credential
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closed");
        DeleteSessions();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);
        await app.OpenNewConnectionAsync();
        // A credential exists under the RDP target the form will type; an
        // unsaved form must not use it.
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        app.SelectCombo("ProtocolCombo", "rdp");
        Assert.AreEqual("3389", app.Value("PortField"), "the rdp port replaces ssh's default");

        // What the form shows, read once: an absent id searched the whole window
        // and its popups each time, twelve times (the 2026-12-14 slow-test findings, B).
        HashSet<string> shown = app.ShownIdsIn("ConnectDialog");
        Assert.IsFalse(shown.Contains("KeyPathField"), "rdp has no key");
        Assert.IsFalse(shown.Contains("TerminalCombo"), "rdp has no terminal type");
        Assert.IsFalse(shown.Contains("FontCombo"), "rdp has no font");
        Assert.IsFalse(shown.Contains("EnvironmentField"), "rdp has no environment");
        Assert.IsFalse(shown.Contains("EditForwardsButton"), "rdp has no forwards");
        Assert.IsFalse(shown.Contains("FormForwardsList"), "rdp has no forwards");
        Assert.IsFalse(shown.Contains("ProxyField"), "rdp has no proxy");
        Assert.IsFalse(shown.Contains("X11Field"), "rdp has no X11");
        Assert.IsFalse(shown.Contains("ForwardAgentCheck"), "rdp has no agent forwarding");
        Assert.IsFalse(shown.Contains("DelegateKerberosCheck"), "rdp has no kerberos delegation");
        Assert.IsFalse(shown.Contains("KeepAliveField"), "rdp has no keepalive");
        Assert.IsFalse(shown.Contains("CompressionCombo"), "rdp has no compression");
        Assert.IsTrue(shown.Contains("RdpClipboardCheck"), "the rdp settings are shown");
        Assert.IsTrue(shown.Contains("JumpCombo"), "an rdp session can still go through ssh");

        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "3390");
        app.SelectCombo("UserModeCombo", "ask (login as)");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "login as: enter the user name", Short, "the login as question");
        await app.WaitFocusAsync("UserField", "the user field takes the focus");

        app.SetValue("UserField", "sshtest");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "enter password", Short, "the password question");
        Assert.AreEqual("enter password", app.Text("MessageLine"),
            "an unsaved form asks for its password instead of using a saved credential");
        await app.WaitFocusAsync("PasswordField", "the password box takes the focus");

        // The stored credential must not reach the control: it was never told
        // to connect, and no certificate dialog comes.
        await AppDriver.PauseAsync(500);
        Assert.AreEqual(0, CountTraceLines(tracePath, " connect "), "the control was not told to connect");
        Assert.IsNull(app.Dialog(), "no certificate dialog for an unsaved form");

        app.SetValue("PasswordField", Password);
        Toggle(app.Get("SavePasswordCheck"));
        app.SetValue("FormName", "x-form");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "saved x-form", Short, "the saved session");

        app.Invoke("ConnectButton");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp form connection");

        Assert.AreEqual(Password, app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "the password is under the rdp target");
        Assert.IsNull(app.SavedPassword($"sshtest@{FixtureHost.Address}:3390"), "not under the ssh target");

        // Part 3: Editing_an_rdp_session_keeps_its_settings_and_moves_its_password
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "folders": ["work"], "sessions": [
              { "name": "dc", "folder": "work", "host": "dc.lan", "port": 3389, "user": "bmr",
                "auth": "password", "protocol": "rdp",
                "rdp": { "clipboard": false, "drives": true, "audio": "off", "keys": "fullScreen" } },
              { "name": "pw", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);
        AppDriver.SavePasswordFor(_directory, "rdp:bmr@dc.lan:3389", Password);

        // Edit shows the form's rdp rows with the session's own settings.
        await app.EditSavedAsync("dc");
        Assert.IsFalse(app.IsShown("KeyPathField"), "an rdp session has no key");
        Assert.IsFalse(app.IsShown("TerminalCombo"), "an rdp session has no terminal type");
        Assert.AreEqual("rdp", app.ComboSelection("ProtocolCombo"));
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "RdpClipboardCheck"));
        Assert.AreEqual(ToggleState.On, ToggleOf(app, "RdpDrivesCheck"));
        Assert.AreEqual("off", app.ComboSelection("RdpAudioCombo"));
        Assert.AreEqual("full screen only", app.ComboSelection("RdpKeysCombo"));

        // A new host keeps the rdp block and moves the saved password to the new target.
        app.SetValue("TargetField", "dc2.lan");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => File.ReadAllText(app.SessionsPath).Contains("dc2.lan", StringComparison.Ordinal), Short, "the rdp edit");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(session => session.GetProperty("name").GetString() == "dc");
            Assert.AreEqual("rdp", row.GetProperty("protocol").GetString());
            Assert.AreEqual("password", row.GetProperty("auth").GetString());
            Assert.AreEqual("work", row.GetProperty("folder").GetString());
            JsonElement rdp = row.GetProperty("rdp");
            Assert.IsFalse(rdp.GetProperty("clipboard").GetBoolean());
            Assert.IsTrue(rdp.GetProperty("drives").GetBoolean());
            Assert.AreEqual("off", rdp.GetProperty("audio").GetString());
            Assert.AreEqual("fullScreen", rdp.GetProperty("keys").GetString());
        }

        await AppDriver.WaitAsync(() => app.SavedPassword("rdp:bmr@dc2.lan:3389") is not null, Short, "the moved rdp password");
        // The app writes the new target, then forgets the old one: wait for both.
        try
        {
            await AppDriver.WaitAsync(() => app.SavedPassword("rdp:bmr@dc.lan:3389") is null, Short, "the old target is forgotten");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{ex.Message}; message={app.Text("MessageLine")}; credentials:\n{TraceTail(app.TracePath(".credentials.txt"), 10)}",
                ex);
        }

        // A new port takes the SSH session's saved password along; it connects without asking.
        await app.EditSavedAsync("pw");
        app.SetValue("PortField", "2223");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2223") is not null, Short, "the moved password");
        try
        {
            await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2222") is null, Short, "the old target is forgotten");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{ex.Message}; message={app.Text("MessageLine")}; credentials:\n{TraceTail(app.TracePath(".credentials.txt"), 10)}",
                ex);
        }
        await app.OpenSavedAsync("pw");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connects with the moved password");

        // Switching to key auth forgets it.
        await app.EditSavedAsync("pw");
        app.SelectAuth("key");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2223") is null, Short, "the forgotten password");

        // A new session takes rdp's default port only from ssh's default.
        await app.ShowDrawerAsync();
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session closes the drawer");
        app.SelectCombo("ProtocolCombo", "rdp");
        Assert.AreEqual("3389", app.Value("PortField"));
        app.SetValue("PortField", "3390");
        app.SelectCombo("ProtocolCombo", "ssh");
        Assert.AreEqual("3390", app.Value("PortField"), "a typed port is not a default");
        app.SelectAuth("key");
        Assert.IsTrue(app.IsShown("KeyPathField"), "ssh has its key row back");
        Assert.IsTrue(app.IsShown("TerminalCombo"), "and its terminal row");
    }

    [TestMethod]
    public async Task An_rdp_domain_startup_session_connects_without_asking()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp-domain", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "WORKGROUP\\sshtest",
                "auth": "password", "protocol": "rdp", "startup": true, "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $@"rdp:WORKGROUP\sshtest@{FixtureHost.Address}:3390", Password);

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(
            () => app.Dialog() is not null ||
            app.Text("MessageLine") == "enter password" ||
            app.Text("StatusLine") == "enter password",
            TimeSpan.FromSeconds(30),
            "the startup session's certificate dialog");
        Assert.IsFalse(
            app.Text("MessageLine") == "enter password" || app.Text("StatusLine") == "enter password",
            "the startup domain session found its saved password");
        await app.AnswerRdpCertificateAsync(Short);

        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) ||
                  (app.IsShown("StatusReconnect") && app.Text("StatusLine").StartsWith("disconnected · ", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(30),
            "the startup session to connect or end");
        StringAssert.StartsWith(app.Text("StatusLine"), "connected · rdp · ", "the startup domain session connects");
        Assert.AreEqual(1, app.Pills().Length, "one startup tab");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("clipboard shared", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the clipboard is shared");

        // The default test profile has already noticed the clipboard.
        await AppDriver.PauseAsync(2000);
        Assert.IsFalse(app.IsShown("ConfirmText"), "the default test profile has already noticed the clipboard");
    }

    [TestMethod]
    public async Task Duplicate_tab_of_an_rdp_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);

        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the original rdp tab");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
        // A copy asks for its RDP password in the dialog (PLAN.md 3.13);
        // Escape ends the copy's login like Cancel, and Edit Session… opens
        // the form, which holds the copied settings.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the duplicate's rdp login dialog");
        await app.WaitFocusAsync("RdpLoginPassword", "the duplicate's password box has the focus");
        StringAssert.Contains(app.Text("RdpLoginTarget"), FixtureHost.Address);
        Note(app.FocusDiagnosis());
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "Escape ends the copy's login with Reconnect");
        StringAssert.Contains(app.Text("StatusLine"), "login cancelled", "Escape ends the login as Cancel does");
        Assert.IsNull(app.Find("RdpLoginDialog"), "the dialog is gone after Escape");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("TargetField"), Short, "the form after Edit Session");
        Assert.AreEqual(FixtureHost.Address, app.Value("TargetField"));
        Assert.AreEqual("3390", app.Value("PortField"));
        Assert.AreEqual("sshtest", app.Value("UserField"));
        Assert.AreEqual("rdp", app.ComboSelection("ProtocolCombo"));
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Rdp_through_an_ssh_session()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} },
              { "name": "no-rdp", "folder": "", "host": "127.0.0.1", "port": 2222, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:3390 via {FixtureHost.Address}:2222", Password);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:2222 via {FixtureHost.Address}:2222", "not-sent");

        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp-tunnel");
        string question = await app.WaitConfirmAsync("the first-use question");
        StringAssert.StartsWith(question, "xrdp-tunnel: first connection to 127.0.0.1:3390 through modern · certificate SHA256:");
        StringAssert.EndsWith(question, " · trust it?");
        await app.WaitFocusAsync("ConfirmCancelButton", "Cancel is the default");
        app.ConfirmYes();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via modern (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tunnel connection");

        Assert.IsFalse(app.Text("StatusLine").Contains("certificate not verified", StringComparison.Ordinal), "a pinned certificate is verified");
        Assert.IsNull(app.Dialog(), "no warning from Windows");
        string pinsPath = Path.Combine(_directory, "rdp_known_hosts");
        string[] pins = File.ReadAllLines(pinsPath);
        Assert.AreEqual(1, pins.Length, "one pin");
        StringAssert.StartsWith(pins[0], $"[127.0.0.1]:3390 via [{FixtureHost.Address}]:2222 SHA256:");
        Match match = Regex.Match(app.Text("StatusLine"), @" · via modern \(:(\d+)\)");
        Assert.IsTrue(match.Success, app.Text("StatusLine"));
        int tunnelPort = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(IsPortOpen(tunnelPort), "the tunnel is listening while the tab is open");

        // Closing the rdp tab closes its tunnel; the empty state keeps the app up.
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the rdp tab closed");
        for (int i = 0; i < 50 && IsPortOpen(tunnelPort); i++)
        {
            await AppDriver.PauseAsync(100);
        }

        Assert.IsFalse(IsPortOpen(tunnelPort), "closing the tab closes the tunnel");
        Assert.IsFalse(app.HasExited);

        string pinned = pins[0];
        File.WriteAllText(pinsPath, Regex.Replace(pinned, @"SHA256:\S+", "SHA256:" + new string('A', 43)) + "\n"); // another key too: with the pinned one it is a renewed certificate
        await OpenSavedSessionAsync(app, "xrdp-tunnel");
        string changed = await app.WaitConfirmAsync("the changed-certificate question");
        StringAssert.StartsWith(changed, "xrdp-tunnel: the certificate of 127.0.0.1:3390 through modern changed · stored SHA256:AAAA");
        StringAssert.EndsWith(changed, " · replace the stored certificate?");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => app.Text("StatusLine") == "disconnected · certificate changed · not connecting", Short, "Cancel does not connect");
        Assert.IsNull(app.Dialog(), "nothing was handed to the control");
        app.Invoke("StatusReconnect");
        await app.WaitConfirmAsync("the question again");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "Replace connects");
        Assert.AreEqual(pinned, File.ReadAllLines(pinsPath).Single(), "the real certificate is pinned again, in the same line");

        // A pinned server whose certificate cannot be read (sshd answers here) gets no connection and no password.
        File.AppendAllText(pinsPath, pinned.Replace("[127.0.0.1]:3390 ", "[127.0.0.1]:2222 ", StringComparison.Ordinal) + "\n");
        await OpenSavedSessionAsync(app, "no-rdp");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine") == "disconnected · the certificate of 127.0.0.1:2222 could not be read · it is pinned · not connecting",
            TimeSpan.FromSeconds(30),
            "the refusal of a pinned server that shows no certificate");
    }

    [TestMethod]
    public async Task An_rdp_tab_asks_its_jump_hosts_first()
    {
        // Part 1: An_rdp_tab_asks_its_jump_host_before_itself
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "hop", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", terminal = "xterm-256color" },
                new { name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest", auth = "password", protocol = "rdp", jump = "hop", rdp = new { } },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the first login dialog");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop", "the jump host first");
        Assert.IsFalse(app.IsShown("RdpLoginSave"), "a jump password is not saved from here");
        await app.WaitFocusAsync("RdpLoginPassword", "the jump password box has the focus");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.IsShown("RdpLoginDialog") && !app.Text("RdpLoginTarget").Contains("jump host", StringComparison.Ordinal),
            Short,
            "then the target");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via hop (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the jump");
        Assert.AreEqual(1, app.SshConnects(2222), "one tunnel");

        // Part 2: An_rdp_tab_asks_its_jump_hosts_passphrase_in_its_dialog
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new
                {
                    name = "hop", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest",
                    auth = "key", keyPath = Out("client_ed25519_enc"), terminal = "xterm-256color",
                },
                new
                {
                    name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest",
                    auth = "password", protocol = "rdp", jump = "hop", rdp = new { },
                },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:3390 via {FixtureHost.Address}:2222", Password);

        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), TimeSpan.FromSeconds(30), "the jump host's passphrase dialog");

        // Cancel ends the RDP tab; Reconnect asks its passphrase again.
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("disconnected · login cancelled", StringComparison.Ordinal),
            Short,
            "the cancelled login");
        Assert.IsFalse(app.IsShown("RdpLoginDialog"), "the dialog is gone");
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), TimeSpan.FromSeconds(30), "Reconnect asks the passphrase again");

        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop");
        Assert.AreEqual("the key ssh-fixture is encrypted", app.Text("RdpLoginMessage"), "the page says what it wants");
        Assert.AreEqual("passphrase", app.Get("RdpLoginPassword").Current.Name, "the box says passphrase");
        Assert.IsFalse(app.IsShown("RdpLoginSave"), "a jump passphrase is not saved from here");
        await app.WaitFocusAsync("RdpLoginPassword", "the passphrase box has the focus");
        Rect label = app.Get("RdpLoginPasswordLabel").Current.BoundingRectangle;
        Rect box = app.Get("RdpLoginPassword").Current.BoundingRectangle;
        Assert.IsTrue(label.Right <= box.Left, $"the passphrase label ends left of the box: {label} vs {box}");

        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(() => app.Text("RdpLoginMessage") == "enter the passphrase", Short, "the empty passphrase");
        app.SetValue("RdpLoginPassword", "wrong-passphrase");
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.Text("RdpLoginMessage") == "wrong passphrase for the key ssh-fixture",
            TimeSpan.FromSeconds(30),
            "the wrong passphrase");
        app.SetValue("RdpLoginPassword", "fixture-passphrase");
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via hop (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the jump");

        // Part 3: An_rdp_tab_says_why_its_jump_host_refused_the_tunnel
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Delete(Path.Combine(_directory, "keys", "id_ed25519"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "nowhere", "folder": "", "host": "127.0.0.1", "port": 1, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:1 via {FixtureHost.Address}:2222", Password);

        await OpenSavedSessionAsync(app, "nowhere");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("disconnected · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(60),
            "the rdp tab ends");
        StringAssert.StartsWith(
            app.Text("StatusLine"),
            "disconnected · jump host modern refused the tunnel to [127.0.0.1]:1: connect failed",
            "the jump host's own reason, not the control's generic message");

        // Part 4: An_rdp_jump_must_be_an_ssh_session
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} },
              { "name": "other", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:3390 via {FixtureHost.Address}:2222", Password);

        await OpenSavedSessionAsync(app, "xrdp-tunnel");

        // A password jump asks in the dialog; Cancel ends the login.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the jump host's dialog");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host modern");
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the cancelled login");
        StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · login cancelled");
        await app.EditSessionAsync();

        // Only an SSH session can be a jump host.
        Assert.AreEqual("none,modern", string.Join(",", app.ComboItems("JumpCombo")), "other is a remote desktop");
    }

    [TestMethod]
    public async Task An_rdp_tab_asks_every_hop_of_its_jump_chain()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "outer", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", terminal = "xterm-256color" },
                new { name = "mid", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", jump = "outer" },
                new { name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest", auth = "password", protocol = "rdp", jump = "mid", rdp = new { } },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the first login dialog");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host outer", "the nearest hop asks first");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.IsShown("RdpLoginDialog") && !app.Text("RdpLoginTarget").Contains("jump host", StringComparison.Ordinal),
            Short,
            "then the target");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via mid (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the chain");
        Assert.AreEqual(2, app.SshConnects(2222), "one connection per hop");
    }

    [TestMethod]
    public async Task A_jump_host_asks_its_login_in_the_terminal()
    {
        // Part 1: Cancelling_the_target_login_closes_the_jump_tunnel
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "hop", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", terminal = "xterm-256color" },
                new { name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest", auth = "password", protocol = "rdp", jump = "hop", rdp = new { } },
            },
        }));
        int logOffset = FixtureHost.ReadLog("modern.log").Length;

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the jump host's login");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.IsShown("RdpLoginDialog") && !app.Text("RdpLoginTarget").Contains("jump host", StringComparison.Ordinal),
            Short,
            "the target's login");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("disconnected · login cancelled", StringComparison.Ordinal),
            Short,
            "the cancelled login");
        await AppDriver.WaitAsync(
            () => FixtureHost.ReadLog("modern.log")[logOffset..].Contains("Disconnected from", StringComparison.Ordinal),
            Short,
            "the jump tunnel ends");

        // Part 2: A_wrong_jump_password_asks_again_and_three_end_the_tab
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        SeedPasswordJump();
        await OpenSavedSessionAsync(app, "inner");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:");
        int prompts = Occurrences(term.Text(), "Password:");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await term.TypeAsync("definitely-wrong");
            await term.EnterAsync();
            if (attempt < 2)
            {
                await AppDriver.WaitAsync(
                    () => Occurrences(term.Text(), "Password:") > prompts, Short, "the next password prompt");
                prompts = Occurrences(term.Text(), "Password:");
                StringAssert.Contains(term.Text(), "Access denied");
            }
        }

        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab");
        StringAssert.Contains(app.Text("StatusLine"), "disconnected · jump host hop: authentication failed: the server refused the password");
        Assert.AreEqual(0, app.SshConnects(2223), "the target is never contacted");

        // Part 3: A_jump_host_asks_its_password_in_the_terminal
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        SeedPasswordJump();
        await OpenSavedSessionAsync(app, "inner");
        Term jumpTerm = await app.ActiveTerminalAsync();
        await jumpTerm.WaitForAsync($"Please enter login information for {FixtureHost.Address}.");
        await jumpTerm.WaitForAsync("Password:");

        // Escape at the jump host's question ends the tab, before the target.
        await jumpTerm.EscapeAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's Reconnect");
        StringAssert.Contains(jumpTerm.Text(), "^C");
        Assert.AreEqual(1, Occurrences(jumpTerm.Text(), "Password:"), "only the jump host asked");
        Assert.IsFalse(jumpTerm.Text().Contains("Accept and save?", StringComparison.Ordinal), "no target question was printed");
        StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · login cancelled");

        // Reconnect: the jump asks again, and its password is not kept.
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => Occurrences(jumpTerm.Text(), "Password:") >= 2,
            Short,
            "Reconnect asks the jump host again");
        await jumpTerm.TypeAsync(Password);
        await jumpTerm.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the connection through the jump");
        StringAssert.Contains(app.Text("StatusLine"), " · via jump hop");
        Assert.IsFalse(jumpTerm.Text().Contains(Password, StringComparison.Ordinal), "the jump password is not in the scrollback");
        await AppDriver.PauseAsync(500); // negative window: the jump's password is never offered for saving
        Assert.IsFalse(app.IsShown("SaveOfferSave"), "the jump password is never offered for saving");

        // Part 4: Duplicate_reuses_the_jump_password
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        SeedPasswordJump();
        await OpenSavedSessionAsync(app, "inner");
        Term term4 = await app.ActiveTerminalAsync();
        await term4.WaitForAsync("Password:");
        await term4.TypeAsync(Password);
        await term4.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the first connection");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
        Term copyTerm = await app.ActiveTerminalAfterAsync(term4.Hwnd); // the copy's own, not the first tab's (vetting L-12)
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the copy connects");
        Assert.IsFalse(copyTerm.Text().Contains("Password:", StringComparison.Ordinal), "the copy does not ask for the jump password");
    }

    [TestMethod]
    public async Task Closing_while_an_rdp_tunnel_opens_leaves_nothing_behind()
    {
        // Part 1: Closing_an_rdp_tab_while_its_tunnel_opens_leaves_nothing_behind
        await using var relay = new TcpRelay(2222, holdUpstream: true);
        SeedSlowTunnelSessions(relay);

        await using AppDriver app = await StartAsync();
        await OpenSlowTunnelAsync(app);

        // The tab says what it is doing before the jump host has finished connecting.
        await AppDriver.WaitAsync(() => relay.Accepted == 1, TimeSpan.FromSeconds(5), "the jump host connection");
        string status = app.Text("StatusLine");
        Note($"opening: accepted={relay.Accepted} status='{status}'");
        Assert.IsNull(app.Find("ConnectDialog"), "no dialog opens while the tunnel opens");
        Assert.IsFalse(app.IsShown("StatusReconnect"), "no Reconnect while connecting");
        Assert.IsFalse(app.IsShown("StatusEditSession"), "no Edit Session while connecting");
        StringAssert.StartsWith(status, "connecting to 127.0.0.1 via slow");

        // One tunnel, however long it takes to open.
        await AppDriver.PauseAsync((int)TimeSpan.FromSeconds(1).TotalMilliseconds);
        Assert.AreEqual(1, relay.Accepted, "one opening starts one tunnel");

        // The other tab keeps the app up. The connecting tab may not ask.
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmCancelButton") || app.PillCount() == 0, Short, "the rdp tab to ask or close");
        if (app.IsShown("ConfirmCancelButton"))
        {
            Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
            app.ConfirmYes();
        }

        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the rdp tab to close");
        relay.Release();
        await AppDriver.WaitAsync(() => relay.Open == 0, TimeSpan.FromSeconds(10), "the app to close its jump connection");
        Assert.IsNull(app.Dialog(), "no dialog after the tab closed");
        Assert.IsFalse(app.HasExited, "the app is still up");

        // Part 2: Closing_the_app_while_an_rdp_tunnel_opens_exits_cleanly
        File.Delete(Path.Combine(_directory, "keys", "id_ed25519"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await using var relay2 = new TcpRelay(2222, holdUpstream: true);
        SeedSlowTunnelSessions(relay2);

        await OpenSlowTunnelAsync(app);
        await AppDriver.WaitAsync(() => relay2.Accepted == 1, TimeSpan.FromSeconds(5), "the jump host connection");

        // Closing a window with no connected tab does not ask; confirm if it does.
        app.Close();
        await AppDriver.WaitAsync(
            () => app.HasExited || app.IsShown("ConfirmCancelButton"),
            Short,
            "the window to close or ask");
        if (!app.HasExited)
        {
            _ = await app.WaitConfirmAsync();
            app.ConfirmYes();
        }

        relay2.Release();
        await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(10), "the app to exit");
        await AppDriver.WaitAsync(() => relay2.Open == 0, TimeSpan.FromSeconds(10), "the app to close its jump connection");
    }

    /// <summary>
    /// Task 5's slow jump host: the relay holds sshd's banner, so the tunnel
    /// cannot finish until <see cref="TcpRelay.Release"/>.
    /// </summary>
    private void SeedSlowTunnelSessions(TcpRelay relay)
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        string hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ')[..2] is [string type, string blob]
            ? $"[127.0.0.1]:{relay.Port} {type} {blob}\n"
            : throw new InvalidOperationException("the fixture host key is not a public key line");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), hostKey);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "slow", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-slow", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "slow", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:3390 via 127.0.0.1:{relay.Port}", Password);
    }

    /// <summary>A second tab keeps the app up; the first opens xrdp-slow through the held tunnel.</summary>
    private static async Task OpenSlowTunnelAsync(AppDriver app)
    {
        int before = app.PillCount();
        await OpenSavedSessionAsync(app, "xrdp-slow");
        await AppDriver.WaitAsync(() => app.Pills().Length == before + 1, Short, "the slow tunnel tab");
    }

    [TestMethod]
    public async Task Rdp_a_dropped_connection_never_hangs_on_reconnecting()
    {
        await using var relay = new TcpRelay(3390);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:{relay.Port}", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp connection");

        // The control either recovers or gives up; it must never sit on
        // "reconnecting" with the tab still there. (xrdp offers no reconnect:
        // WindowsRdpTests.A_long_drop_ends_the_tab_failed has the giving up.)
        relay.Drop();
        var watch = Stopwatch.StartNew();
        bool cameBack = false;
        bool ended = false;
        string status = string.Empty;
        while (watch.Elapsed < TimeSpan.FromSeconds(90))
        {
            app.AnswerRdpCertificateIfShown();
            status = app.Text("StatusLine");
            string soFar = TraceText(tracePath);
            string message = app.Text("MessageLine");
            string pill = AppDriver.PillText(app.Pills()[0]);
            if (status.StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                (TraceLineCount(soFar, "auto-reconnected") > 0 || TraceLineCount(soFar, "login-complete") >= 2))
            {
                cameBack = true;
                break;
            }

            if (app.IsShown("StatusReconnect") &&
                status.StartsWith("disconnected · ", StringComparison.Ordinal) &&
                pill.EndsWith("failed", StringComparison.Ordinal))
            {
                ended = true;
                break;
            }

            await AppDriver.PauseAsync(250);
        }

        string trace = TraceText(tracePath);
        Note($"cameBack={cameBack} ended={ended} status='{status}' trace:\n{trace}");
        Assert.IsFalse(status.StartsWith("reconnecting", StringComparison.Ordinal),
            $"the tab was still on 'reconnecting' after 90 s; status '{status}', trace:\n{trace}");
        Assert.IsTrue(cameBack || ended,
            $"within 90 s the tab neither came back nor ended; status '{status}', " +
            $"message '{app.Text("MessageLine")}', trace:\n{trace}");
    }

    [TestMethod]
    public async Task Rdp_a_remote_log_off_closes_the_tab_quietly()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp connection");

        // rdp_size.sh proves xrdp's X display is up, not that the .xsession's
        // xterm has launched: killing the xterm before it exists is a no-op and
        // the tab would stay connected. Retry the log-off inside the wait loop,
        // so an xterm that appears a moment later still ends the session.
        string beforeLogOff = (await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30))).Remote;
        Note($"rdp_size.sh before the log-off: {beforeLogOff}");
        var watch = Stopwatch.StartNew();
        string status = string.Empty;
        string message = string.Empty;
        string pill = string.Empty;
        TimeSpan nextLogOff = TimeSpan.Zero;
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            app.AnswerRdpCertificateIfShown();
            status = app.Text("StatusLine");
            message = app.Text("MessageLine");
            pill = AppDriver.PillText(app.Pills()[0]);
            if (app.IsShown("StatusReconnect") &&
                status.StartsWith("disconnected · ", StringComparison.Ordinal) &&
                pill.EndsWith("closed", StringComparison.Ordinal))
            {
                break;
            }

            if (watch.Elapsed >= nextLogOff)
            {
                Note($"rdp_end.sh at {watch.Elapsed.TotalSeconds:0.0}s: {Fixture("rdp_end.sh").Trim()}");
                nextLogOff = watch.Elapsed + TimeSpan.FromSeconds(2);
            }

            await AppDriver.PauseAsync(200);
        }

        string trace = TraceText(tracePath);
        Note($"log-off: status='{status}' message='{message}' pill='{pill}' trace:\n{trace}");
        int reason = LastDisconnectReason(trace);
        CollectionAssert.Contains(NormalRdpEndReasons, reason,
            $"a log-off must end with reason 1, 2 or 3; trace:\n{trace}");
        Assert.IsTrue(app.IsShown("StatusReconnect"), $"the ended tab's links are back; trace:\n{trace}");
        Assert.IsTrue(pill.EndsWith("closed", StringComparison.Ordinal),
            $"a log-off is a quiet close, not a failure; pill '{pill}', trace:\n{trace}");
        Assert.IsTrue(
            status.StartsWith("disconnected · ", StringComparison.Ordinal) &&
            status.Length > "disconnected · ".Length,
            $"the status says disconnected and why; status '{status}', trace:\n{trace}");
    }

    [TestMethod]
    public async Task Rdp_a_dropped_tunnel_ends_the_tab_and_closes_its_port()
    {
        // WSL's NAT mode (its default) relays Windows' localhost, and sshd logs
        // the relay's port, never the app's: there the jump host is WSL's own
        // address, which Windows reaches directly, port and all (2026-12-18).
        string jumpHost = FixtureHost.Address;
        if (FixtureHost.Remote is null &&
            (await FixtureHost.RunBashAsync("wslinfo --networking-mode 2>/dev/null || true")).Trim() == "nat")
        {
            jumpHost = (await FixtureHost.RunBashAsync("hostname -I")).Trim().Split(' ')[0];
            string[] key = File.ReadAllText(Out("host_ed25519.pub")).Split(' ');
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[{jumpHost}]:2222 {key[0]} {key[1]}\n");
        }

        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "modern", "folder": "", "host": "{{jumpHost}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:3390 via {jumpHost}:2222", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        string LastLevel() => TraceText(tracePath)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Last(line => line.Contains("authentication level", StringComparison.Ordinal));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        int logOffset = FixtureHost.ReadLog("modern.log").Length;
        await OpenSavedSessionAsync(app, "xrdp-tunnel");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via modern (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tunnel connection");
        StringAssert.EndsWith(LastLevel(), "authentication level 0", "the pinned tunnel connection skips Windows' check");
        Assert.IsFalse(app.Text("StatusLine").Contains("certificate not verified", StringComparison.Ordinal), "a pinned certificate is verified");
        Match match = Regex.Match(app.Text("StatusLine"), @" · via modern \(:(\d+)\)");
        Assert.IsTrue(match.Success, app.Text("StatusLine"));
        int tunnelPort = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(IsPortOpen(tunnelPort), "the tunnel is listening while the tab is open");

        int disconnectsBefore = Regex.Count(TraceText(tracePath), @"disconnected reason=");

        // The kill names this app's own connection: the local port of the
        // app's one connection to the jump host, from Windows' TCP table for
        // the app's process, never the log's newest login, which can be
        // another process's (vetting K-1/L-16/V12-5). The fixture must have
        // logged that same port in, or something between would make the
        // kill miss.
        int[] ownPorts = app.LocalPortsTo(2222);
        Assert.AreEqual(1, ownPorts.Length, $"the app has one connection to the jump host: [{string.Join(", ", ownPorts)}]");
        int clientPort = ownPorts[0];
        await AppDriver.WaitAsync(
            () => Regex.IsMatch(FixtureHost.ReadLog("modern.log")[logOffset..], $@"Accepted publickey for sshtest from \S+ port {clientPort} ssh2"),
            Short,
            $"the fixture's log of the app's connection from port {clientPort}");
        string killed = Fixture("ssh_kill.sh", clientPort.ToString(CultureInfo.InvariantCulture)).Trim();
        Note($"ssh_kill.sh {clientPort}: {killed}");
        StringAssert.Contains(killed, "killed ", "the kill found the app's own connection");
        var watch = Stopwatch.StartNew();
        string status = string.Empty;
        string message = string.Empty;
        string pill = string.Empty;
        bool portClosed = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            app.AnswerRdpCertificateIfShown();
            status = app.Text("StatusLine");
            message = app.Text("MessageLine");
            pill = AppDriver.PillText(app.Pills()[0]);
            portClosed = !IsPortOpen(tunnelPort);

            // The ended state the asserts below check. It used to wait for text
            // in the message line and for a Connect button, which a tab opened
            // from the drawer never has, so the loop always ran its full 20 s
            // (the 2026-12-14 slow-test findings, B).
            if (portClosed && pill.EndsWith("failed", StringComparison.Ordinal) && app.IsShown("StatusReconnect"))
            {
                // A window for a second report of the same dead tunnel, which
                // the disconnect count below must not see.
                await AppDriver.PauseAsync(2000);
                status = app.Text("StatusLine");
                message = app.Text("MessageLine");
                pill = AppDriver.PillText(app.Pills()[0]);
                break;
            }

            await AppDriver.PauseAsync(250);
        }

        string trace = TraceText(tracePath);
        int disconnects = Regex.Count(trace, @"disconnected reason=") - disconnectsBefore;
        Note($"tunnel drop after {watch.Elapsed.TotalSeconds:0.0} s: status='{status}' message='{message}' pill='{pill}' portOpen={!portClosed} disconnected={disconnects} trace:\n{trace}");
        Assert.IsFalse(status.StartsWith("reconnecting", StringComparison.Ordinal),
            $"the tab was still on 'reconnecting' at the deadline; trace:\n{trace}");
        Assert.IsTrue(portClosed, $"the tunnel port {tunnelPort} is closed after the tab ended; trace:\n{trace}");
        Assert.IsTrue(app.IsShown("StatusReconnect"), $"the ended tab links are back; trace:\n{trace}");
        Assert.IsTrue(pill.EndsWith("failed", StringComparison.Ordinal),
            $"the drop is a failure; pill '{pill}', trace:\n{trace}");
        StringAssert.Contains(status, "jump host modern: ", "the jump is named in the status");
        Assert.IsTrue(disconnects <= 1, $"the control reports the dead tunnel at most once; trace:\n{trace}");
        Assert.IsFalse(app.HasExited, "the app is still up");
        Assert.IsTrue(app.IsShown("RdpEndedCard"), "the ended rdp tab shows its card");
        StringAssert.Contains(app.Text("RdpEndedText"), "jump host modern: ", "the card says why");
        Assert.IsFalse(app.IsShown("RdpEndedCause"), "a tab through a jump host runs no port check");
        app.Invoke("RdpEndedEdit");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && !app.IsShown("RdpEndedCard"), Short, "Edit session opens the form and the card goes");

        // The same tab, now direct: the form opened on the ended session is
        // pointed at the fixture and its jump cleared, then Connect. (Open
        // would not carry the pinned field: it adds a tab and removes the
        // ended one. The form connects in place, which is the path the vet's
        // finding describes.)
        // An rdp session's form opens with its advanced options shown (the jump
        // host is there), so nothing is clicked: AdvancedButton would hide them.
        await AppDriver.WaitAsync(() => app.IsShown("JumpCombo"), Short, "an rdp session's form shows its jump host");

        app.SelectCombo("JumpCombo", "none");
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "3390");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        await ConnectedRdpAsync(app);
        Assert.AreEqual(1, app.Pills().Length, "it stayed in the same tab");
        StringAssert.EndsWith(LastLevel(), "authentication level 2", "a direct connection in the same tab keeps Windows' check");
    }

    private static int LastDisconnectReason(string trace)
    {
        MatchCollection matches = Regex.Matches(trace, @"disconnected reason=(\d+)");
        return matches.Count == 0
            ? -1
            : int.Parse(matches[matches.Count - 1].Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private struct FullScreenMonitor
    {
        public int Size;
        public FullScreenRect Monitor;
        public FullScreenRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref FullScreenMonitor info);

    private static Rect MonitorPixels(AppDriver app)
    {
        IntPtr monitor = MonitorFromWindow(new IntPtr(app.Window.Current.NativeWindowHandle), 2);
        var info = new FullScreenMonitor { Size = Marshal.SizeOf<FullScreenMonitor>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            return new Rect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top);
        }

        throw new AssertFailedException("cannot read the window's monitor");
    }

    /// <summary>Whether the app has a visible top-level window of that class.</summary>
    private static bool ShowsWindowOfClass(AppDriver app, string className) =>
        app.TopLevelWindows().Any(hwnd =>
            IsWindowVisible(hwnd) &&
            string.Equals(AutomationElement.FromHandle(hwnd).Current.ClassName, className, StringComparison.Ordinal));

    private static bool SameRect(Rect first, Rect second, double tolerance) =>
        Math.Abs(first.Left - second.Left) <= tolerance &&
        Math.Abs(first.Top - second.Top) <= tolerance &&
        Math.Abs(first.Width - second.Width) <= tolerance &&
        Math.Abs(first.Height - second.Height) <= tolerance;
}
