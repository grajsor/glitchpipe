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

// The window tests: tabs, groups, their menu, and input to all tabs.
public sealed partial class AcceptanceTests
{
    // ========================================================= tabs, window

    [TestMethod]
    public async Task Five_tabs_and_a_server_going_away()
    {
        // This test answers the one host-key prompt in the terminal and counts
        // the message boxes (none).
        await using AppDriver app = await StartAsync(trustFixtureHost: false);
        var pages = new List<Term>();
        for (int i = 0; i < 5; i++)
        {
            if (i > 0)
            {
                await app.OpenNewConnectionAsync();
            }

            if (i == 0)
            {
                app.SetValue("TargetField", Modern);
                app.SelectAuth("password");
                app.SetValue("PasswordField", Password);
                app.Invoke("ConnectButton");
                Term first = await app.ActiveTerminalAsync();
                await WaitHostKeyAsync(app, first);
                await first.TypeAsync("yes");
                await first.EnterAsync();
                await AppDriver.WaitAsync(
                    () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short,
                    "the first tab connects after the host key");
            }
            else
            {
                _ = i % 2 == 0
                    ? await app.ConnectAsync(Modern, password: Password)
                    : await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
            }

            Term page = await app.ActiveTerminalAsync();
            Assert.IsFalse(pages.Contains(page), "each tab has its own terminal");
            pages.Add(page);
            await page.RunAsync($"PS1='$ '; echo tab-{i}-$(({i}*100+1)); top -d 1");
            await page.WaitForAsync("load average");
        }

        Assert.IsNull(app.Dialog(), "the host key was asked in the terminal, not in a system dialog");
        Note($"five connected tabs running top: {app.WorkingSetMb():0} MB working set, {app.WorkingSetMb(privateBytes: true):0} MB private (one process)");

        // Every tab kept its program and output while hidden.
        for (int i = 0; i < 5; i++)
        {
            AppDriver.Click(app.Pills()[i]);
            await WaitActiveAsync(app, pages[i]);
            Assert.IsTrue(await pages[i].ContainsAsync("load average"), $"tab {i} still runs top");
        }

        // A hidden tab keeps receiving output at full speed.
        await pages[4].TypeAsync("q");
        await pages[4].WaitForAsync("\n$"); // top takes what is typed before it has quit
        await pages[4].RunAsync("seq 1 300000; echo bg-$((12+12))");
        AppDriver.Click(app.Pills()[0]);
        var watch = Stopwatch.StartNew();
        await pages[4].WaitForAsync("bg-24", TimeSpan.FromSeconds(60));
        Note($"300 000 lines in a hidden tab: {watch.ElapsedMilliseconds} ms");

        // Switching away from a full-screen program and back keeps it. (The
        // Ctrl+Tab / Ctrl+Shift+T/W shortcuts need real modifier keys, which
        // posted messages cannot fake: they are in ACCEPTANCE.md's manual list.)
        await pages[0].TypeAsync("q");
        await pages[0].WaitForAsync("\n$");
        await pages[0].RunAsync("vim -u NONE");
        await pages[0].WaitForAsync("\n~\n");
        AppDriver.Click(app.Pills()[1]);
        await WaitActiveAsync(app, pages[1]);
        AppDriver.Click(app.Pills()[0]);
        await WaitActiveAsync(app, pages[0]);
        Assert.IsTrue(await pages[0].ContainsAsync("\n~\n"), "vim is still there");

        // The + pill opens the dialog, not a sixth tab; middle-click asks
        // before closing a connected one.
        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(
            () => app.Find("ConnectDialog") is not null && app.Pills().Length == 5,
            Short,
            "the new-connection dialog with five tabs");
        Assert.AreEqual("new connection", app.Text("ConnectDialogTitle"), "the dialog title");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        // (The pill's close button and menu are in
        // Connected_tab_programs_paste_and_close; middle-click
        // and Ctrl+Shift+W need real input. Closing the window is below.)

        // The server goes away: every tab says so and keeps its scrollback.
        StopFixture();
        try
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Take(5).All(p =>
                {
                    string text = AppDriver.PillText(p);
                    return text.EndsWith("closed", StringComparison.Ordinal) ||
                        text.EndsWith("retrying", StringComparison.Ordinal);
                }),
                TimeSpan.FromSeconds(30),
                "every connected tab to say closed or retrying");
            StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "closed", "a typed password waits for r");
            StringAssert.EndsWith(AppDriver.PillText(app.Pills()[1]), "retrying", "a key tab retries on its own");
            AppDriver.Click(app.Pills()[0]);
            // The click and the tab switch are separate UI Automation steps; on a
            // slow (locked) desktop the read can still see the previous tab's
            // "not connected". Wait for the state the assertion is about.
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("disconnected · ", StringComparison.Ordinal),
                Short,
                "the first tab's disconnected status");
            StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · ");
            // Tab 1 was in vim (alternate screen) when the server went away: the
            // tab must return to the normal screen, where the scrollback is.
            // (top cleared the screen that held its echo; top's last frame is
            // what the normal screen shows.)
            await pages[0].WaitForAsync("load average", TimeSpan.FromSeconds(5));
            Assert.IsFalse(await pages[0].ContainsAsync("\n~\n"), "vim's alternate screen is gone");
        }
        finally
        {
            await StartFixtureAsync();
        }

        // Reconnecting one tab leaves the others closed. The password is asked
        // again in the tab's terminal: it is never kept.
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");
        await pages[0].TypeAsync("r");
        await pages[0].WaitForAsync("Password:", Short);
        await pages[0].TypeAsync(Password);
        await pages[0].EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the reconnect");
        Assert.IsTrue(await pages[0].ContainsAsync("load average"), "the old output is still there");
        // The others are as they were: a typed password (tabs 2 and 4) still
        // waits for r, and a key tab (1 and 3) retries on its own, so with the
        // 5 s first retry (PLAN.md 3.7, 2026-12-11) it may be back already.
        foreach (int other in new[] { 2, 4 })
        {
            StringAssert.EndsWith(AppDriver.PillText(app.Pills()[other]), "closed", $"tab {other}'s typed password still waits for r");
        }

        foreach (int other in new[] { 1, 3 })
        {
            Assert.IsFalse(AppDriver.PillText(app.Pills()[other]).EndsWith("closed", StringComparison.Ordinal), $"key tab {other} retries on its own, or is back");
        }

        // The key tabs come back on their own (the schedule's 5, 15, 30 s);
        // the typed-password tabs wait for r. Then three sessions are open.
        bool Back(int tab) => app.Pills()[tab].Current.ItemStatus is { } status &&
            !status.Contains("retrying", StringComparison.Ordinal) && !status.Contains("closed", StringComparison.Ordinal);
        await AppDriver.WaitAsync(() => Back(1) && Back(3), TimeSpan.FromSeconds(90), "the key tabs reconnected on their own");

        // Reconnect All (PLAN.md 3.7): the two tabs that wait for r both ask for
        // their password again, from one click; then no tab shows Reconnect.
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement reconnectAll = await app.WaitMenuItemAsync("Reconnect All", Short);
        Assert.IsTrue(reconnectAll.Current.IsEnabled, "two tabs show Reconnect");
        AppDriver.Click(reconnectAll);
        await AppDriver.WaitAsync(
            () => app.Pills()[2].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
                  app.Pills()[4].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            Short,
            "both typed-password tabs ask again");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.IsFalse((await app.WaitMenuItemAsync("Reconnect All", Short)).Current.IsEnabled, "no tab shows Reconnect now");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(
            () => app.FindAnywhere(new PropertyCondition(AutomationElement.NameProperty, "Reconnect All")) is null,
            Short,
            "the menu closed");

        // Closing the window asks once with the count; No keeps it.
        app.Close();
        Assert.AreEqual("3 sessions open · close all?", await app.WaitConfirmAsync(step: "the first close"));
        Assert.AreEqual("Close All", app.Text("ConfirmYesButton"));
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the close question to go");
        Assert.IsFalse(app.HasExited);
        app.Close();
        _ = await app.WaitConfirmAsync(step: "the second close");
        await app.KeyAsync(0x0D); // Enter closes (PLAN.md 7)
        await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
    }

    private static async Task WaitActiveAsync(AppDriver app, Term page)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Short)
        {
            if (ReferenceEquals(await app.ActiveTerminalAsync(), page))
            {
                return;
            }

            await AppDriver.PauseAsync(100);
        }

        throw new TimeoutException("the expected tab did not become active");
    }

    /// <summary>
    /// Whether the mark's pixels hold the checkmark's green or the exclamation
    /// point's blue, and how wide each colour runs (the check is wide, the
    /// exclamation narrow, so the shapes are distinguishable from a dot).
    /// </summary>
    private static (bool Green, bool Blue, int GreenWidth, int BlueWidth) MarkColours(AppDriver app, AutomationElement pill)
    {
        (int width, _, IReadOnlyList<string> pixels) = app.ElementPixels(
            ActivityMark(pill) ?? throw new InvalidOperationException("the pill has no visible activity mark"));
        int greenLeft = int.MaxValue, greenRight = -1, blueLeft = int.MaxValue, blueRight = -1;
        for (int i = 0; i < pixels.Count; i++)
        {
            string pixel = pixels[i];
            (int r, int g, int b) = (Convert.ToInt32(pixel[1..3], 16), Convert.ToInt32(pixel[3..5], 16), Convert.ToInt32(pixel[5..7], 16));
            int x = i % width;
            if (g > r + 30 && g > b + 20)
            {
                greenLeft = Math.Min(greenLeft, x);
                greenRight = Math.Max(greenRight, x);
            }

            if (b > r + 30 && b > g + 30)
            {
                blueLeft = Math.Min(blueLeft, x);
                blueRight = Math.Max(blueRight, x);
            }
        }

        return (greenRight >= 0, blueRight >= 0, greenLeft > greenRight ? 0 : greenRight - greenLeft + 1, blueLeft > blueRight ? 0 : blueRight - blueLeft + 1);
    }

    /// <summary>
    /// Tab groups (design 2026-12-11, PLAN.md 7): a tab moves to a group of its
    /// own by keys, both front terminals are on screen and do not overlap, the
    /// keyboard goes between groups, sending to all tabs reaches every group's
    /// tabs, closing the last tab of a group leaves no empty group, Join All
    /// Tabs puts them back, Arrange Tabs… spreads them, and a split on group
    /// 1's left keeps each strip's own tabs. (A shown tab's marks are
    /// A_background_tab_shows_new_output's.)
    /// </summary>
    [TestCategory("Release")]
    [TestMethod]
    public async Task Tabs_split_into_groups_and_join_again()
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
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a opens");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b opens");
        await app.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c opens");

        // c has the keyboard; Ctrl+Alt+Shift+Right moves it into a group of its own on the right.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "a second group strip");
        Assert.AreEqual("a tab,b tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "the first group keeps a and b");
        Assert.AreEqual("c tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "the moved tab has a group of its own");
        Assert.IsTrue(app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "c has the keyboard");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal), "b is its group's front tab");
        Assert.IsTrue(app.Pills()[0].Current.ItemStatus.StartsWith("off", StringComparison.Ordinal), "a is behind b");

        // Both front tabs are on screen, and side by side.
        await AppDriver.WaitAsync(() => app.ShownTerminals().Length == 2, Short, "both groups' front terminals on screen");
        AutomationElement[] shown = app.ShownTerminals();
        Assert.AreEqual(2, shown.Length, "both groups' front terminals are on screen");
        Rect left = shown[0].Current.BoundingRectangle;
        Rect right = shown[1].Current.BoundingRectangle;
        Assert.IsFalse(left.IntersectsWith(right), $"the two terminals do not overlap ({left} and {right})");
        await AppDriver.WaitAsync(() => app.ShownTabSurfaces().Length == 2, Short, "both groups' tab surfaces");
        AutomationElement[] surfaces = app.ShownTabSurfaces();
        Rect leftGroup = surfaces[0].Current.BoundingRectangle;
        Rect rightGroup = surfaces[1].Current.BoundingRectangle;

        // Each group's tabs sit in the title bar over that group, and the bar
        // around them still drags the window (HTCAPTION, 2).
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect cPill = app.GroupPills(1)[0].Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(cPill.Left - right.Left) <= 12 * scale, $"c's pill starts over its group: pill {cPill}, group {right}");
        Rect bPill = app.GroupPills(0)[^1].Current.BoundingRectangle;
        Rect firstPlus = app.Get("NewTabButton").Current.BoundingRectangle;
        Rect secondPlus = app.Get("GroupNewTabButton").Current.BoundingRectangle;
        Assert.IsTrue(firstPlus.Left >= bPill.Right && firstPlus.Left - bPill.Right <= 10 * scale, $"group 1's + follows its last pill: {bPill} then {firstPlus}");
        Assert.IsTrue(secondPlus.Left >= cPill.Right && secondPlus.Left - cPill.Right <= 10 * scale, $"group 2's + follows its last pill: {cPill} then {secondPlus}");
        double gapX = firstPlus.Right + (20 * scale);
        double gapY = bPill.Top + (bPill.Height / 2);
        Assert.IsTrue(gapX < cPill.Left - (20 * scale), $"an empty stretch of the bar after group 1's +: {firstPlus} then {cPill}");
        Assert.AreEqual(2, app.HitTest(gapX, gapY), $"the empty title bar after group 1's + drags the window ({gapX:0},{gapY:0})");

        // Ctrl+Alt+Left gives the other group the keyboard and shows b.
        await app.ChordAsync(0x25, ctrl: true, alt: true);
        await WaitChordAsync(
            app,
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) &&
                  app.Pills()[2].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal),
            "the keyboard goes left, leaving c shown");
        Term b = await app.ActiveTerminalAsync();
        await b.RunAsync("echo left-$((2*21))");
        await b.WaitForAsync("left-42");

        // The keyboard group's terminal takes typing; the other one is not told.
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the keyboard goes right");
        Term c = await app.ActiveTerminalAsync();
        Assert.IsFalse(c.Text().Contains("left-42", StringComparison.Ordinal), "c did not receive b's typing");

        // A press in the other group's terminal gives it the keyboard, without
        // changing either group's front tab; Ctrl+Shift+T and the drawer follow it.
        (double bx, double by) = b.CellCenter("left-42", 1);
        await b.ClickAsync(bx, by);
        await AppDriver.WaitAsync(
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) &&
                  app.Pills()[2].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal),
            Short,
            "a press in the other group's terminal gives it the keyboard");
        await b.RunAsync("echo here-$((6*7))");
        await b.WaitForAsync("here-42");
        Assert.IsFalse(c.Text().Contains("here-42", StringComparison.Ordinal), "typing goes where the press was");
        await app.ChordAsync(0x54, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "Ctrl+Shift+T opens the drawer in the group the press chose");
        Rect pressDrawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(
            Math.Abs(pressDrawer.Left - leftGroup.Left) <= 2 * scale,
            $"Ctrl+Shift+T opens the drawer in the group the press chose: drawer {pressDrawer}, group {leftGroup}");
        Assert.IsTrue(
            Math.Abs(pressDrawer.Top - leftGroup.Top) <= 2 * scale,
            $"Ctrl+Shift+T opens the drawer in the group the press chose: drawer {pressDrawer}, group {leftGroup}");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "c has the keyboard again");

        // A group's + opens the new tab in that group: group 1 takes the keyboard, then the launcher opens.
        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) && app.IsShown("SessionDrawer"),
            Short,
            "group 1's + gives b the keyboard and opens the launcher");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the keyboard goes right again");

        // The drawer opens where the keyboard group's next tab will go
        // (PLAN.md 7, drawerPlacement): inside the right group by default.
        double tolerance = 2 * scale;
        app.Invoke("GroupNewTabButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer opens for the right group's +");
        Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(drawer.Left - rightGroup.Left) <= tolerance, $"the drawer opens inside the right group: drawer {drawer}, group {rightGroup}");
        Assert.IsTrue(Math.Abs(drawer.Top - rightGroup.Top) <= tolerance, $"the drawer opens inside the right group: drawer {drawer}, group {rightGroup}");
        Assert.IsTrue(Math.Abs(drawer.Bottom - rightGroup.Bottom) <= tolerance, $"the drawer opens inside the right group: drawer {drawer}, group {rightGroup}");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");

        // under the +: left at that group's +, clamped to keep 300 on screen.
        await app.OpenSettingsAsync();
        app.SelectCombo("DrawerPlacementCombo", "under the +");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "settings saved");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");
        Rect plus = app.Get("GroupNewTabButton").Current.BoundingRectangle;
        app.Invoke("GroupNewTabButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer hangs under the right group's +");
        drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        double expectedLeft = Math.Min(plus.Left, right.Right - (300 * scale));
        Assert.IsTrue(Math.Abs(drawer.Left - expectedLeft) <= tolerance, $"the drawer hangs under the right group's +: drawer {drawer}, + {plus}, group {rightGroup}");
        Assert.IsTrue(Math.Abs(drawer.Top - rightGroup.Top) <= tolerance, $"the drawer hangs under the right group's +: drawer {drawer}, group {rightGroup}");
        Assert.IsTrue(drawer.Height < rightGroup.Height - (40 * scale), $"under the + the drawer is as tall as its short list, not the group: drawer {drawer}, group {rightGroup}");
        Rect newSession = app.Get("DrawerNewSession").Current.BoundingRectangle;
        Assert.IsTrue(drawer.Contains(newSession), "the drawer's buttons stay in view under the +");
        // The list itself shows, not only the parts around it (the user, 2026-12-16: two rows of many).
        await AppDriver.WaitAsync(
            () => app.DrawerRows().Count(row => !row.Current.IsOffscreen && row.Current.BoundingRectangle.Height > 0 && drawer.Contains(row.Current.BoundingRectangle)) == 3,
            Short,
            "under the + the list shows its sessions");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");

        // The drawer button is not a new tab: it opens the classic drawer, at the
        // window's left edge and full height with no mark, whatever the setting
        // (the user, 2026-12-16).
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer button opens the drawer");
        drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(drawer.Left - leftGroup.Left) <= tolerance, $"the drawer button opens the classic drawer: drawer {drawer}, left {leftGroup}");
        Assert.IsTrue(Math.Abs(drawer.Height - leftGroup.Height) <= tolerance, $"the drawer button opens the classic drawer: drawer {drawer}, left {leftGroup}");
        Assert.IsFalse(app.IsShown("DrawerTarget"), "the drawer button marks no group");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed");

        // full height, marked: as before, with the right group marked while open.
        await app.OpenSettingsAsync();
        app.SelectCombo("DrawerPlacementCombo", "full height, marked");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "settings saved");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");
        app.Invoke("GroupNewTabButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer opens for the right group's +");
        drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(drawer.Left - leftGroup.Left) <= tolerance, $"the full-height drawer as before: drawer {drawer}, left {leftGroup}");
        Assert.IsTrue(Math.Abs(drawer.Height - leftGroup.Height) <= tolerance, $"the full-height drawer as before: drawer {drawer}, left {leftGroup}");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerTarget"), Short, "the target group is marked");
        Rect target = app.Get("DrawerTarget").Current.BoundingRectangle;
        Assert.IsTrue(
            Math.Abs(target.Left - rightGroup.Left) <= tolerance &&
            Math.Abs(target.Top - rightGroup.Top) <= tolerance &&
            Math.Abs(target.Right - rightGroup.Right) <= tolerance &&
            Math.Abs(target.Bottom - rightGroup.Bottom) <= tolerance,
            $"the target group is marked: target {target}, group {rightGroup}");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerTarget"), Short, "the mark goes with the drawer");

        // Sending to all tabs reaches the tabs of every group, shown or not.
        (IntPtr sendMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(sendMenu), Short, "the send menu closed");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · input to ", StringComparison.Ordinal), Short, "sending is on");
        await c.RunAsync("echo all-$((3*3))");
        await c.WaitForAsync("all-9");
        // Each read waits for the clicked tab's own terminal: right after the
        // click the focus can still be in the tab that already shows all-9
        // (vetting L-2).
        Term previous = c;
        foreach (string tab in new[] { "a", "b" })
        {
            AppDriver.Click(app.Pills().First(pill => pill.Current.Name == tab + " tab"));
            await AppDriver.WaitAsync(
                () => app.Pills().First(pill => pill.Current.Name == tab + " tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                Short,
                $"{tab} has the keyboard");
            Term reader = await app.ActiveTerminalAfterAsync(previous.Hwnd);
            await reader.WaitForAsync("all-9");
            previous = reader;
        }

        (IntPtr offMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(offMenu), Short, "sending is off again");

        // Closing the last tab of c's group leaves one group, and the keyboard goes to b.
        AppDriver.Click(app.Pills().First(pill => pill.Current.Name == "c tab"));
        await AppDriver.WaitAsync(() => app.Pills().First(pill => pill.Current.Name == "c tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "c has the keyboard");
        await app.ChordAsync(0x57, ctrl: true, shift: true); // Ctrl+Shift+W
        Assert.AreEqual("close c?", await app.WaitConfirmAsync(step: "closing a connected tab"));
        app.Invoke("ConfirmYesButton");
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is null, Short, "the emptied group is gone");
        Assert.AreEqual(2, app.Pills().Length, "two tabs are left");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "b took the keyboard");

        // Split again and join: one strip, in reading order, b in front.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "a second group again");
        Assert.IsTrue(app.IsShown("JoinTabsButton"), "the join button shows while there are groups");
        app.Invoke("JoinTabsButton");
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is null, Short, "joining leaves one strip");
        Assert.AreEqual("a tab,b tab", string.Join(',', app.Pills().Select(pill => pill.Current.Name)), "the tabs join in reading order");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "b keeps the keyboard");
        Assert.IsFalse(app.IsShown("JoinTabsButton"), "the join button hides with one group");

        // Arrange Tabs… (PLAN.md 7): four tabs; the keyboard tab takes the first
        // slot of the shape, and a shape with more slots than tabs is not made.
        await app.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c opens again");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 4, Short, "a fourth tab");
        // Its name, read now: the arrangements below rebuild the strips, and an
        // element read after that may be gone (UIA ElementNotAvailable).
        string keyboard = app.Pills().First(pill => pill.Current.ItemStatus.StartsWith("on", StringComparison.Ordinal)).Current.Name;

        (IntPtr arrangeMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Arrange Tabs…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(arrangeMenu), Short, "the tab menu closes");
        await AppDriver.WaitAsync(() => app.Find("ArrangeGrid") is not null, Short, "the arrange picker");
        app.Invoke("ArrangeGrid");
        await AppDriver.WaitAsync(() => app.AllStrips().Length == 4, Short, "the grid's four strips");
        Assert.AreEqual(1, app.GroupPills(0).Length, "the keyboard tab alone in the top-left group");
        Assert.AreEqual(4, app.Pills().Length, "every tab is in the grid");
        Assert.IsTrue(app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the keyboard tab fronts the first slot");
        Assert.AreEqual(keyboard, app.Pills()[0].Current.Name, "the keyboard tab is the first slot's");

        // One strip: every tab back in one strip, the keyboard tab in front.
        (IntPtr pickerMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Arrange Tabs…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(pickerMenu), Short, "the tab menu closes again");
        await AppDriver.WaitAsync(() => app.Find("ArrangeOneStrip") is not null, Short, "the picker again");
        app.Invoke("ArrangeOneStrip");
        await AppDriver.WaitAsync(() => app.AllStrips().Length == 1, Short, "one strip again");
        Assert.AreEqual(4, app.Pills().Length, "the four tabs in the one strip");
        Assert.IsTrue(app.Pills().Any(pill => pill.Current.Name == keyboard && pill.Current.ItemStatus.StartsWith("on", StringComparison.Ordinal)), "the keyboard tab is on");

        // A split on group 1's left: the new group is the first, and each strip
        // shows its own group's tabs (the first strip is not the old one's list).
        string[] joined = [.. app.Pills().Select(pill => pill.Current.Name)];
        int on = Array.FindIndex(app.Pills(), pill => pill.Current.ItemStatus.StartsWith("on", StringComparison.Ordinal));
        await app.ChordAsync(0x25, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "a group split off on the left");
        Assert.AreEqual(joined[on], string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "the keyboard tab alone in the new left group");
        Assert.AreEqual(
            string.Join(',', joined.Where((_, index) => index != on)),
            string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)),
            "the other tabs stay in their group, in order");
    }

    [TestMethod]
    public async Task A_background_tab_shows_new_output()
    {
        string bellTrace = Path.Combine(_directory, "bell.trace");
        // A window with room to grow: the default size already fills a 1280x752
        // desktop (the build laptop), and maximizing gained nothing (gate 685).
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 600, false), Path.Combine(_directory, "window.json"));
        (AppDriver app, Term first) = await ConnectedAsync(new Dictionary<string, string> { ["SSH_BELL_TRACE"] = bellTrace });
        await using (app)
        {
            app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        StringAssert.StartsWith(await app.ConnectAsync(Modern, password: Password), "connected");
            Term second = await app.ActiveTerminalAsync();

            // B is active; A is connected and quiet, so it shows a green check.
            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus == "off",
                Short,
                "the quiet background tab");
            Assert.IsTrue(HasActivityMark(app.Pills()[0]), "the quiet tab shows its mark");
            (bool quietGreen, bool quietBlue, int checkWidth, _) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Green || m.Blue, "the quiet mark is painted");
            Assert.IsTrue(quietGreen, "the quiet tab's mark is green");
            Assert.IsFalse(quietBlue, "the quiet tab's mark is not blue");
            Assert.IsTrue(checkWidth >= 4, $"the checkmark is {checkWidth} px wide");

            // A prints after a delay while B is the active tab.
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            // 1.5 s covers the switch to B; a print before it fails the wait
            // below instead of passing it (the 2026-12-14 slow-test findings, D).
            await first.RunAsync("PS1='$ '; sleep 1.5; echo done-42");
            await first.WaitForAsync("sleep 1.5; echo done-42");
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);

            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus == "off · new output",
                TimeSpan.FromSeconds(10),
                "the background tab's new output");
            Assert.AreEqual("on", app.Pills()[1].Current.ItemStatus, "the active tab is on");
            Assert.IsTrue(HasActivityMark(app.Pills()[0]), "the background tab shows its mark");
            (bool newGreen, bool newBlue, _, int bangWidth) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Blue, "the new-output mark is painted");
            Assert.IsTrue(newBlue, "the new-output mark is blue");
            Assert.IsFalse(newGreen, "the new-output mark is not green");
            Assert.IsTrue(bangWidth + 2 < checkWidth, $"the exclamation point is {bangWidth} px wide, the checkmark {checkWidth} px");

            // Looking at it clears the mark.
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus == "on",
                Short,
                "the mark to clear on activation");
            Assert.AreEqual("off", app.Pills()[1].Current.ItemStatus, "B is only off, not new output");
            (bool clearedGreen, bool clearedBlue, _, _) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Green, "the cleared mark is painted");
            Assert.IsTrue(clearedGreen && !clearedBlue, "the mark is a green check again");

            // A full-screen program redraws the alternate screen; that is not
            // output to read on the normal screen, however long it runs. htop
            // (unlike this top) really holds the alternate screen.
            await first.RunAsync("htop -d 5");
            await first.WaitForAsync("Tasks");
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);
            await AppDriver.PauseAsync((int)TimeSpan.FromSeconds(2).TotalMilliseconds); // negative window: 1.5-2 s still covers several redraws (vetting L-3)
            Assert.AreEqual("off", app.Pills()[0].Current.ItemStatus, "htop's redraws are not activity");

            // A bell on the alternate screen (htop is still up in A) while B is
            // active marks A's pill, and does not flash a tab that is not shown.
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await first.TypeAsync("q"); // htop ends
            // As above: a bell before B is active would fail the wait, not pass it.
            await first.RunAsync("tput smcup; sleep 1.5; printf '\\a'; sleep 20; tput rmcup");
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "off · bell", TimeSpan.FromSeconds(10), "a bell on the alternate screen marks the background tab");
            Assert.IsTrue(app.Pills()[0].FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabBellMark")) is { Current.IsOffscreen: false }, "the bell mark shows");
            StringAssert.Contains(AppDriver.ReadShared(bellTrace), " · mark", "the trace has the mark");
            Assert.IsFalse(AppDriver.ReadShared(bellTrace).Contains(" · flash", StringComparison.Ordinal), "a background tab does not flash");

            // Maximized, the terminal is over 75 % of the screen's area, where a
            // WPF popup stops: the flash must still cover all of it, and go.
            Rect normal = second.Element.Current.BoundingRectangle;
            app.Invoke("MaximizeButton");
            await AppDriver.WaitAsync(
                () => second.Element.Current.BoundingRectangle.Height > normal.Height + 100,
                Short,
                "the maximized terminal");
            Rect terminal = second.Element.Current.BoundingRectangle;
            using (var watching = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                Task<(Rect Flash, TimeSpan Shown)> flashWatch = Task.Run(() => WatchFlash(app, terminal, watching.Token));
                await second.RunAsync("printf '\\a'");
                await AppDriver.WaitAsync(() => AppDriver.ReadShared(bellTrace).Contains(" · flash", StringComparison.Ordinal), Short, "the active tab flashes (the default)");
                (Rect flash, TimeSpan shown) = await flashWatch;
                Assert.IsFalse(flash.IsEmpty, "the flash shows over the terminal");
                Assert.IsTrue(
                    flash.Left <= terminal.Left + 2 && flash.Top <= terminal.Top + 2 &&
                    flash.Right >= terminal.Right - 2 && flash.Bottom >= terminal.Bottom - 2,
                    $"the flash covers the terminal: flash {flash}, terminal {terminal}");
                Assert.IsTrue(shown < TimeSpan.FromSeconds(1), $"the flash goes within a second; it stayed {shown.TotalMilliseconds:0} ms");
            }

            app.Invoke("MaximizeButton");
            await AppDriver.WaitAsync(
                () => second.Element.Current.BoundingRectangle.Height < terminal.Height - 100,
                Short,
                "the restored window");
            Assert.IsFalse(AppDriver.ReadShared(bellTrace).Contains(" · beep", StringComparison.Ordinal), "flash is silent");

            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "looking clears the bell");
            await first.CtrlAsync('c'); // end the tput sequence's sleep before typing at the prompt

            // The tone and its length are settings; Play sounds the typed values.
            await app.OpenSettingsAsync();
            app.SelectCombo("BellCombo", "beep");
            app.SetValue("BellToneField", "440");
            app.SetValue("BellLengthField", "300");
            app.Invoke("PlayBellToneButton");
            await AppDriver.WaitAsync(
                () => AppDriver.ReadShared(bellTrace).Contains("bell settings · play 440 Hz 300 ms", StringComparison.Ordinal),
                Short,
                "Play sounds the typed values");
            app.Invoke("OkSettingsButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
            {
                Assert.AreEqual(440, document.RootElement.GetProperty("bellToneHertz").GetInt32(), "the tone's pitch is saved");
                Assert.AreEqual(300, document.RootElement.GetProperty("bellToneMilliseconds").GetInt32(), "the tone's length is saved");
                Assert.AreEqual("beep", document.RootElement.GetProperty("bell").GetString(), "the bell is beep");
            }

            await first.RunAsync("printf '\\a'");
            await AppDriver.WaitAsync(
                () => AppDriver.ReadShared(bellTrace).Contains(" · beep 440 Hz 300 ms", StringComparison.Ordinal),
                Short,
                "a bell sounds the saved tone");

            // + opens the dialog; no unconnected tab is made.
            app.Invoke("NewTabButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the new-connection dialog");
            Assert.AreEqual(2, app.Pills().Length, "no third tab before Connect");
            app.Invoke("CancelDialogButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");

            // Tab groups (PLAN.md 7): a tab that is shown, without the
            // keyboard, is being looked at, so output that lands while it is
            // shown raises no mark. B prints on a delay; A moves to a group of
            // its own, which leaves B as group 1's front and shown.
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);
            // The typed line does not contain the marker, so the wait for the
            // line cannot pass on the command itself (vetting L-1).
            await second.RunAsync("sleep 3; printf 'shown-%s\\n' out");
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
            await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "A's group of its own");
            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal) &&
                      app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                Short,
                "B shown beside the keyboard's group");
            // The delayed output lands while B is shown but not front: wait for
            // it in B's own readable buffer, then the mark must still be quiet
            // (vetting L-1: a wait, not a fixed pause).
            await second.WaitForAsync("shown-out", Short);
            (bool shownGreen, bool shownBlue, _, _) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Green || m.Blue, "the shown tab's mark is painted");
            Assert.IsTrue(shownGreen, "the shown tab's mark is the quiet checkmark");
            Assert.IsFalse(shownBlue, "a shown tab takes no new-output mark");
            Assert.IsFalse(
                app.Pills()[0].Current.ItemStatus.Contains("new output", StringComparison.Ordinal),
                $"a shown tab's status has no new output ({string.Join(" | ", app.Pills().Select(p => p.Current.Name + "=" + p.Current.ItemStatus))})");

            // The output did arrive while it was shown: its terminal has it.
            await app.ChordAsync(0x25, ctrl: true, alt: true);
            await WaitChordAsync(app, () => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "B takes the keyboard");
            Term shownAgain = await app.ActiveTerminalAsync();
            await shownAgain.WaitForAsync("shown-out");
        }
    }

    [TestMethod]
    public async Task Tabs_move_with_ctrl_shift_page_keys()
    {
        string hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ')[..2] is [string type, string blob]
            ? $"[{FixtureHost.Address}]:2222 {type} {blob}\n"
            : throw new InvalidOperationException();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), hostKey);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
        await AppDriver.WaitAsync(
            () => string.Join(",", app.PillNames()) == "a tab,b tab,c tab",
            TimeSpan.FromSeconds(20),
            "the three names");

        // The right-most startup tab is active now; select the first one
        // before the chord so its expected orders stay the same.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "the first tab is active");
        Term first = await app.ActiveTerminalAsync();
        await first.MouseAsync(Term.WmLButtonDown, 20, 20, 1);
        await first.MouseAsync(Term.WmLButtonUp, 20, 20, 0);
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == first.Hwnd, Short, "the terminal has the keyboard");
        await app.ChordAsync(
            0x22,
            ctrl: true,
            shift: true,
            until: () => string.Join(",", app.PillNames()) == "b tab,a tab,c tab"); // PageDown
        await AppDriver.WaitAsync(
            () => string.Join(",", app.PillNames()) == "b tab,a tab,c tab",
            Short,
            "the active tab moved one place");
        Assert.AreEqual("on", app.Pills()[1].Current.ItemStatus, "the moved tab stays active");

        AppDriver.Click(app.Pills()[1]);
        app.Window.SetFocus();
        await app.ChordAsync(
            0x21,
            ctrl: true,
            shift: true,
            until: () => string.Join(",", app.PillNames()) == "a tab,b tab,c tab"); // PageUp
        await AppDriver.WaitAsync(
            () => string.Join(",", app.PillNames()) == "a tab,b tab,c tab",
            Short,
            "PageUp restores the order");

        // PageUp left the moved tab, a, active at the left end: the chord
        // below must find it there, or "changes nothing" would hold for any
        // tab (vetting L-21). A click on it would change nothing to wait for.
        await AppDriver.WaitAsync(
            () => app.PillNames()[0] == "a tab" && app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "a is active at the left end");
        await app.ChordAsync(0x21, ctrl: true, shift: true, until: () => true);
        await AppDriver.PauseAsync(200); // negative window, anchored on the chord's own marker
        Assert.AreEqual("a tab,b tab,c tab", string.Join(",", app.PillNames()), "PageUp at the left end changes nothing");
    }

    [TestMethod]
    public async Task Saved_commands_are_sent_from_the_tab_menu()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new[]
            {
                new { name = "fixture", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", commands = "both = echo own-$((50+5))" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
        {
            commands = "stamp = echo app-$((40+2))\nboth = echo app-both",
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("fixture");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the first tab");
        Term first = await app.ActiveTerminalAsync();
        await app.OpenSavedInNewTabAsync("fixture");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second tab");
        Term second = await app.ActiveTerminalAsync();
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first tab is active");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AutomationElement parent = await app.WaitMenuItemAsync("Send Command", Short);
        Assert.IsTrue(parent.Current.IsEnabled, $"Send Command is enabled; type={parent.Current.ControlType.ProgrammaticName}");
        ((ExpandCollapsePattern)parent.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AutomationElement stampItem = await app.WaitMenuItemAsync("stamp", Short);
        AutomationElement[] subItems = [.. parent.FindAll(TreeScope.Subtree, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem)).Cast<AutomationElement>()];
        string[] names = [.. subItems.Select(item => item.Current.Name).Where(name => name is "both" or "stamp" or "Edit Commands…")];
        Assert.AreEqual("both, stamp, Edit Commands…", string.Join(", ", names), "the submenu's names and order");
        AppDriver.Click(stampItem);
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the command menu closed");
        await first.WaitForAsync("app-42");
        await AppDriver.PauseAsync(1000); // a negative window: the second tab must not have received it
        Assert.IsFalse(second.Text().Contains("app-42", StringComparison.Ordinal), "the second tab got nothing");

        (menu, _, _) = await TabMenuAsync(app);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("both", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the merged menu closed");
        await first.WaitForAsync("own-55");

        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        (menu, _, _) = await TabMenuAsync(app);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("stamp", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the broadcast menu closed");
        await second.WaitForAsync("app-42");

        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the broadcast menu closed");
        await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains(" · input to ", StringComparison.Ordinal), Short, "sending is off again");
        AppDriver.Click(app.Pills()[1]);
        await second.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the second tab ended");
        (menu, _, _) = await TabMenuAsync(app);
        AutomationElement endedSend = await app.WaitMenuItemAsync("Send Command", Short);
        Assert.IsTrue(endedSend.Current.IsEnabled == false, "Send Command is shown and not enabled");

        AppDriver.Click(app.Pills()[0]);
        (menu, _, _) = await TabMenuAsync(app);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Commands…", Short));
        await AppDriver.WaitAsync(() => app.Find("SettingsCommands") is not null && app.Get("SettingsCommands").Current.HasKeyboardFocus, Short, "Edit Commands opens Settings focused on commands");
        Assert.IsTrue(((SelectionItemPattern)app.Get("SettingsPageCommands").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected, "the Commands page is selected");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_tab_menu_acts_on_the_active_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        // The bindable "send command" key (vetting B-4): a free chord.
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """{ "keys": { "sendCommand": "Ctrl+Alt+Shift+F11" } }""");
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the first tab connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second tab connects");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "Duplicate Tab adds a third tab");
        Assert.AreEqual("b", AppDriver.PillText(app.Pills()[2]).Split(' ')[0], "the third tab duplicates the active b");
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes before its action");
        // The keyboard part below asks for Duplicate Tab on the active tab; a
        // duplicate that is still connecting has no such item. Wait for it.
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the duplicated tab connects");

        Term page = await app.ActiveTerminalAsync();
        IntPtr[] beforeMenu = app.TopLevelWindows();
        app.BringToFront();
        AutomationElement tabMenuButton = app.Get("TabMenuButton");
        Assert.IsTrue(tabMenuButton.Current.IsKeyboardFocusable, $"the tab menu button is focusable (enabled={tabMenuButton.Current.IsEnabled}, offscreen={tabMenuButton.Current.IsOffscreen}, type={tabMenuButton.Current.ControlType.ProgrammaticName}, bounds={tabMenuButton.Current.BoundingRectangle})");
        tabMenuButton.SetFocus();
        await app.KeyAsync(0x0D);
        _ = await app.WaitMenuItemAsync("Duplicate Tab", Short); // Enter opens the tab menu
        IntPtr keyboardMenu = await NewWindowAsync(app, beforeMenu, "the keyboard-opened tab menu");
        await AppDriver.EscapeWindowAsync(keyboardMenu);
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(keyboardMenu), Short, "Escape closes the keyboard-opened menu");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "Escape returns the keyboard to the terminal");

        // Activate a, then close it from the menu: a is gone and b's tabs remain.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a active");
        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Close Tab", Short));
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmYesButton"), Short, "closing a connected tab asks");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "a is closed");
        Assert.IsTrue(app.Pills().All(pill => AppDriver.PillText(pill).Split(' ')[0] == "b"), "only b's tabs remain");

        // The bound "send command" key opens the tab menu's Send Command
        // submenu (vetting B-4). With no saved commands, Edit Commands… is
        // the submenu's item.
        await app.ChordAsync(0x7A, ctrl: true, alt: true, shift: true);
        AutomationElement? sendItem = null;
        try
        {
            sendItem = await app.WaitMenuItemAsync("Edit Commands…", Short);
        }
        catch (TimeoutException)
        {
        }

        Assert.IsNotNull(sendItem, "the send-command key opens Send Command");
    }

    [TestMethod]
    public async Task The_pill_menu_is_the_tab_menu_and_selects_all()
    {
        // Part 1: The_pill_menu_is_the_tab_menu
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
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "b connects and is the active tab");

        // a is the first pill and is not active; the menu key on it opens the tab menu.
        IntPtr[] before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        IntPtr menu = await NewWindowAsync(app, before, "a's pill menu");
        AutomationElement root = AutomationElement.FromHandle(menu);
        string[] items = [.. root
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name)];
        Assert.AreEqual(
            "Copy|Paste|Select All|Mark Text|Find…|Files (SFTP)|Forwards…|Send Command|Install Public Key…|Duplicate Tab|Reconnect|Edit Session…|Close Tab|Terminal|All Tabs|Layouts",
            string.Join('|', items),
            "a pill's menu is the tab menu");
        int separators = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Separator)).Count;
        Assert.AreEqual(3, separators, "the tab menu's separators: after Find, Install Public Key and Close Tab");

        // Duplicate Tab acts on a's tab without switching to it.
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "Duplicate Tab adds a third tab");
        // A Duplicate opens right after its original, in its group (PLAN.md 7).
        Assert.IsTrue(
            AppDriver.PillText(app.Pills()[1]).StartsWith('a'),
            $"the pill after a's is the duplicate: {AppDriver.PillText(app.Pills()[1])}");
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the duplicate connects");

        // Forwards… makes a's tab active first, so the card shows a's set.
        before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        menu = await NewWindowAsync(app, before, "a's pill menu again");
        AppDriver.Click(await app.WaitMenuItemAsync("Forwards…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes");
        await AppDriver.WaitAsync(() => app.IsShown("ForwardAdd"), Short, "the Forwards card");
        await WaitForwardRowAsync(app, $"L {port}:127.0.0.1:2222");

        // Part 2: The_tab_menu_selects_all
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the forwards card closed");
        { string closing = app.PillTitle(2); await app.ClosePillAsync(2); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("seq 1 2000; echo end-$((6*7))");
        await page.WaitForAsync("end-42");
        string first = page.Text().Split('\n').First(line => line.Trim().Length > 0).TrimEnd();

        DataObject? clipboard = SnapshotClipboard();
        try
        {
            SetClipboardText("ssh-select-all-sentinel");
            (IntPtr menu2, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Select All", Short));
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu2), Short, "the menu closes after Select All");
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the terminal has the keyboard again");
            await app.ChordAsync(0x43, ctrl: true, shift: true);
            string copied = await WaitCopiedAsync("ssh-select-all-sentinel", "the Select All copy");
            string all = copied.TrimEnd();
            string lastLine = page.Text().TrimEnd().Split('\n').Last(line => line.Trim().Length > 0).TrimEnd();
            StringAssert.StartsWith(all, first, "the copy starts at the first line the terminal holds");
            StringAssert.Contains(all, "end-42", "the copy reaches the output end");
            StringAssert.EndsWith(all, lastLine, "the copy reaches the buffer's last line");

            // The menu's Find… opens the find field with the keyboard.
            (menu2, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Find…", Short));
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu2), Short, "the menu closes after Find");
            await AppDriver.WaitAsync(() => app.IsShown("FindField"), Short, "the find field");
            await app.WaitFocusAsync("FindField", "the find field's focus");
            Note(app.FocusDiagnosis());
            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("FindField"), Short, "Escape closes the find");

            // The menu's Copy copies the selection and Paste pastes the clipboard.
            await page.RunAsync("clear; printf 'Menu%s\\n' CopyWord");
            await page.WaitForAsync("MenuCopyWord");
            (double wordX, double wordY) = page.CellCenter("MenuCopyWord", 3);
            // The double-click copies the word as it selects it, and that write
            // lands a little after the click: wait for it, or it replaces the
            // sentinel below and the menu's own Copy is never what is checked
            // (nightly 519: the late menu Copy then replaced the paste text).
            SetClipboardText("ssh-select-word-sentinel");
            await page.DoubleClickAsync(wordX, wordY);
            Assert.AreEqual("MenuCopyWord", (await WaitCopiedAsync("ssh-select-word-sentinel", "the double-click's copy")).Trim(), "the double-click copies the word");
            SetClipboardText("ssh-menu-sentinel");

            (menu2, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Copy", Short));
            string fromMenu = await WaitCopiedAsync("ssh-menu-sentinel", "Copy from the menu");
            Assert.AreEqual(
                "MenuCopyWord",
                fromMenu.Trim(),
                $"clipboard trace:\n{TraceTail(app.TracePath(".clipboard.txt"), 10)}");
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu2), Short, "the menu closes after Copy");

            SetClipboardText("echo menu-paste-$((8+8))");
            (menu2, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Paste", Short));
            await page.WaitForAsync("echo menu-paste-$((8+8))");
            await page.EnterAsync();
            await page.WaitForAsync("menu-paste-16");
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu2), Short, "the menu closes after Paste");
        }
        finally
        {
            RestoreClipboard(clipboard);
        }

        // Part 3: Reset_screen_and_scrollback_repairs_the_terminal
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term resetPage = await app.ActiveTerminalAsync();

        await resetPage.RunAsync("seq 1 3000; echo flood-$((3+3))");
        await resetPage.WaitForAsync("flood-6");
        await resetPage.RunAsync("printf '\\e(0'; printf '\\e[?1h'");
        StringAssert.Contains(resetPage.Text(), "2999", "the history holds the flood");

        (IntPtr menu3, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Reset Screen and Scrollback", Short));
        await AppDriver.WaitAsync(() => app.Text("StatusLine") == "screen reset", Short, "the reset status");
        await AppDriver.WaitAsync(() => !resetPage.Text().Contains("2999", StringComparison.Ordinal), Short, "the flood is gone");
        Assert.IsFalse(resetPage.Text().Split('\n').Any(line => line.Trim() == "17"), "the reset emptied the scrollback");
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu3), Short, "the menu closes after Reset");

        await resetPage.RunAsync("echo ok-$((6*7))");
        await resetPage.WaitForAsync("ok-42");
        await resetPage.KeyAsync(0x26, 0x48, extended: true);
        await resetPage.EnterAsync();
        await AppDriver.WaitAsync(
            () => resetPage.Text().Split("ok-42", StringSplitOptions.None).Length >= 3,
            Short,
            "Up recalls the echo in normal cursor mode");
    }

    [TestMethod]
    public async Task The_tab_menu_shows_only_what_applies()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "a", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "{{Out("client_ed25519").Replace("\\", "\\\\")}}", "terminal": "xterm-256color" },
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string rdpTrace = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = rdpTrace });
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");

        (IntPtr menu, AutomationElement root, string[] items) = await TabMenuAsync(app);
        Assert.AreEqual("Copy|Paste|Select All|Mark Text|Find…|Files (SFTP)|Forwards…|Send Command|Install Public Key…|Duplicate Tab|Reconnect|Edit Session…|Close Tab|Terminal|All Tabs|Layouts|Sessions|Search Commands…|Go to Tab…|New Window|Reopen Closed|Settings…|About|Exit", string.Join('|', items), "an SSH tab's items are the same in the same places");
        Assert.IsFalse((await app.WaitMenuItemAsync("Copy", Short)).Current.IsEnabled, "Copy is greyed without a selection");
        Assert.IsFalse((await app.WaitMenuItemAsync("Leave This Tab Out", Short)).Current.IsEnabled, "leave-out is greyed while sending is off");
        string[] greyedBeforeSelection = ["Copy", "Leave This Tab Out", "Join All Tabs", "Reconnect All", "Go to Tab…", "Reopen Closed"];
        foreach (string name in items.Except(greyedBeforeSelection))
        {
            Assert.IsTrue((await app.WaitMenuItemAsync(name, Short)).Current.IsEnabled, $"{name} is enabled");
        }
        // The top level's own separators: an opened submenu's lines are its own.
        AutomationElement topLevel = TreeWalker.ControlViewWalker.GetParent(await app.WaitMenuItemAsync("Copy", Short));
        int separators = topLevel.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Separator)).Count;
        Assert.AreEqual(5, separators, "separators after Find, Install Public Key and Close Tab, before New Window and before Exit");
        await CloseTabMenuAsync(app, menu);

        // A right-click on the title bar's free space opens the same menu as the
        // menu button, not Windows' window menu (PLAN.md 7).
        IntPtr[] beforeTitle = app.TopLevelWindows();
        System.Windows.Point clicked = app.PostTitleBarRightClick(0.4);
        IntPtr titleMenu = await NewWindowAsync(app, beforeTitle, "the title bar's menu");
        Rect titleBounds = AutomationElement.FromHandle(titleMenu).Current.BoundingRectangle;
        Assert.AreEqual(clicked.X, titleBounds.Left, 2, "the menu opens where the title bar was clicked (x)");
        Assert.AreEqual(clicked.Y, titleBounds.Top, 2, "the menu opens where the title bar was clicked (y)");
        string[] titleItems = [.. AutomationElement.FromHandle(titleMenu)
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name)];
        Assert.AreEqual(string.Join('|', items), string.Join('|', titleItems), "the title bar opens the menu button's menu");
        await CloseTabMenuAsync(app, titleMenu);
        // A second right-click elsewhere opens it there too: the click's own
        // position, not WPF's idea of the mouse (it has none over the title bar
        // once a menu has closed, and the menu went to the top-left corner).
        beforeTitle = app.TopLevelWindows();
        clicked = app.PostTitleBarRightClick(0.6);
        titleMenu = await NewWindowAsync(app, beforeTitle, "the title bar's second menu");
        titleBounds = AutomationElement.FromHandle(titleMenu).Current.BoundingRectangle;
        Assert.AreEqual(clicked.X, titleBounds.Left, 2, "a second right-click opens the menu where it was (x)");
        Assert.AreEqual(clicked.Y, titleBounds.Top, 2, "a second right-click opens the menu where it was (y)");
        await CloseTabMenuAsync(app, titleMenu);

        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("printf 'MenuCopyWord\\n'");
        await page.WaitForAsync("MenuCopyWord");
        (double x, double y) = page.CellCenter("MenuCopyWord", 3);
        await page.DoubleClickAsync(x, y);
        (menu, _, items) = await TabMenuAsync(app);
        Assert.AreEqual("Copy|Paste|Select All|Mark Text|Find…|Files (SFTP)|Forwards…|Send Command|Install Public Key…|Duplicate Tab|Reconnect|Edit Session…|Close Tab|Terminal|All Tabs|Layouts|Sessions|Search Commands…|Go to Tab…|New Window|Reopen Closed|Settings…|About|Exit", string.Join('|', items), "a selection adds Copy");
        Assert.IsTrue((await app.WaitMenuItemAsync("Copy", Short)).Current.IsEnabled, "a selection enables Copy");
        await CloseTabMenuAsync(app, menu);

        // No unconnected tab or RDP form exists any more: the form is a
        // dialog, and a tab is only made by Connect. Closing the last tab
        // leaves the empty state, where the tab menu has no tab to act on.
        string lastTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {lastTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last tab closed");
        (menu, _, items) = await TabMenuAsync(app);
        Assert.AreEqual("Layouts|Sessions|Search Commands…|Go to Tab…|New Window|Reopen Closed|Settings…|About|Exit", string.Join('|', items), "no tab: Layouts, Sessions, Search Commands, New Window, Settings and About");
        AppDriver.Click(await app.WaitMenuItemAsync("Settings…", Short));
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is not null, Short, "Settings opens from the tab menu");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Escape closes Settings");
        (menu, _, items) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("About", Short));
        await AppDriver.WaitAsync(() => app.Find("AboutDialog") is not null, Short, "About opens");
        Assert.IsTrue(app.Window.Current.IsEnabled, "About leaves the main window taking input");
        Assert.AreEqual("Gryzor / Skid Row", app.Text("AboutMadeBy"), "who made it");
        StringAssert.Matches(app.Text("AboutBuilt"), new Regex(@"^\d{4}-\d\d-\d\d \d\d:\d\d$"), "the build's date and time");
        Rect about = app.Get("AboutDialog").Current.BoundingRectangle;
        foreach (string id in new[] { "AboutVersion", "AboutExe", "AboutRuntime", "AboutRunning", "AboutCloseButton" })
        {
            Assert.IsTrue(about.Contains(app.Get(id).Current.BoundingRectangle), $"{id} is inside the box");
        }

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("AboutDialog") is null, Short, "Escape closes About");
        Assert.IsTrue(app.IsShown("EmptyState"), "the empty state");

        // An RDP tab has only the tab items.
        await app.OpenSavedAsync("xrdp");
        await app.AnswerRdpCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the RDP tab connects");
        string rdpTitle = app.PillTitle(0);
        (menu, _, items) = await TabMenuAsync(app);
        Assert.AreEqual("Duplicate Tab|Reconnect|Edit Session…|Full Screen|Close Tab|All Tabs|Layouts|Sessions|Search Commands…|Go to Tab…|New Window|Reopen Closed|Settings…|About|Exit", string.Join('|', items), "an RDP tab has only the tab items");
        await CloseTabMenuAsync(app, menu);

        // Edit Session on the connected RDP tab: Reconnect uses the form, so
        // the clipboard setting it now carries is what the new connect has.
        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes before Edit Session");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "Edit Session opens the RDP form");
        Assert.AreEqual(ToggleState.On, ToggleOf(app, "RdpClipboardCheck"), "the rdp row starts with the clipboard shared");
        Toggle(app, "RdpClipboardCheck");
        app.Invoke("ConnectButton");
        Assert.AreEqual($"reconnect {rdpTitle} with these settings?", await app.WaitConfirmAsync("the RDP reconnect question"), "RDP Connect asks first");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "Reconnect closes the form");
        await AppDriver.WaitAsync(
            () => TraceCount(rdpTrace, " connect ") >= 2,
            TimeSpan.FromSeconds(30),
            "the RDP reconnect starts");
        // The certificate pin counts for its own connection, so a new connect asks again.
        await app.AnswerRdpCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => TraceLineCount(TraceText(rdpTrace), "connected") >= 2,
            TimeSpan.FromSeconds(30),
            "the RDP tab reconnects");
        StringAssert.EndsWith(LastTraceLine(rdpTrace, " connect ").TrimEnd(), " clipboard=off", "the reconnect used the form's clipboard setting");
        Assert.IsTrue(TraceLineCount(TraceText(rdpTrace), "clipboard=on") >= 1, $"the first connect had it on:\n{TraceText(rdpTrace)}");

        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the RDP tab closed");
    }

    [TestMethod]
    public async Task Focus_returns_after_a_question_or_a_notice()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        await using (AppDriver app = await StartAsync())
        {
            await app.OpenSavedAsync("a");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
            Term first = await app.ActiveTerminalAsync();
            await app.ChordAsync(0x57, ctrl: true, shift: true);
            _ = await app.WaitConfirmAsync();
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == first.Hwnd, Short, "Cancel returns the keyboard");

            await app.ChordAsync(0x57, ctrl: true, shift: true);
            _ = await app.WaitConfirmAsync();
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape answers the close question");
            Assert.AreEqual(1, app.Pills().Length, "Escape on the close question keeps the tab open");

            await app.OpenSavedInNewTabAsync("b");
            await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
            await app.ChordAsync(0x57, ctrl: true, shift: true);
            _ = await app.WaitConfirmAsync();
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "Enter closes b");
            Term remaining = await app.ActiveTerminalAsync();
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == remaining.Hwnd, Short, "Yes returns the keyboard to the remaining tab");
        }

        // A crash report with no tabs in the record, so its notice's action is
        // Open Folder; the start then ends in the drawer's launcher.
        string crashDirectory = Path.Combine(_directory, "crash");
        string openedFolder = Path.Combine(_directory, "opened-folder.txt");
        Directory.CreateDirectory(crashDirectory);
        string newest = Path.Combine(crashDirectory, "crash-20261209-101500.txt");
        File.WriteAllText(newest, "any text");
        foreach (string record in Directory.GetFiles(_directory, "tabs*.json")) // the exe's own one too
        {
            File.Delete(record);
        }

        await using (AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_CRASH_DIR"] = crashDirectory,
            ["SSH_OPEN_FOLDER"] = openedFolder,
        }))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the notice action dismisses it");
            Assert.IsTrue(File.Exists(openedFolder), "the notice's action wrote the seam file, not Explorer");
            Assert.AreEqual(newest + "\n", AppDriver.ReadShared(openedFolder), "the action showed the newest report");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the launcher after the notice");
            AutomationElement row = app.DrawerSessionRow("a") ?? throw new InvalidOperationException("the a row");
            ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            row.SetFocus();
            await app.DrawerMenuAsync("a", "Delete");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
            app.Invoke("DrawerQuestionCancel");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a")?.Current.HasKeyboardFocus == true, Short, "Cancel returns the keyboard to the row");
            await app.KeyAsync(0x28);
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("b")?.Current.HasKeyboardFocus == true, Short, "Down moves the selection");

            await app.DrawerMenuAsync("a", "Delete");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionYes"), Short, "the delete question again");
            app.Invoke("DrawerQuestionYes");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is null, Short, "a is deleted");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("b")?.Current.HasKeyboardFocus == true, Short, "Delete keeps the keyboard in the tree");

            app.Invoke("DrawerNewSession");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from New Session");
            await WaitHostFieldFocusAsync(app);
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Closing_tabs_on_dead_connections_stays_responsive()
    {
        await using var relay = new TcpRelay(2222);
        // The relay's port is a new host to the app: trust the fixture's key
        // there, as a person would have (since login-prompts stage 2 an unknown
        // key is asked in the terminal, which this test does not answer).
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ');
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        await using AppDriver app = await StartAsync();

        for (int i = 0; i < 3; i++)
        {
            if (i > 0)
            {
                app.Invoke("NewTabButton");
                await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, $"the dialog for tab {i + 1}");
            }

            await app.ConnectAsync($"sshtest@127.0.0.1:{relay.Port}", password: Password);
        }

        relay.Freeze();

        // Two connected tabs close one after another; the frozen sockets must
        // not hold the UI thread while their teardown waits.
        for (int remaining = 2; remaining >= 1; remaining--)
        {
            string title = app.PillTitle(app.Pills().Length - 1);
            await app.ClosePillAsync(^1);
            Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());
            var watch = Stopwatch.StartNew();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == remaining, TimeSpan.FromSeconds(1), "the tab to close");
            watch.Stop();
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(1), $"closing took {watch.Elapsed}");
        }

        // The last connected tab goes with the window; the exit is bounded too.
        app.Close();
        Assert.AreEqual("1 session open · close it?", await app.WaitConfirmAsync());
        var exit = Stopwatch.StartNew();
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(3), "the app to exit");
        exit.Stop();
        Assert.IsTrue(exit.Elapsed < TimeSpan.FromSeconds(3), $"exit took {exit.Elapsed}");
    }

    /// <summary>
    /// Watches for the bell's flash: a visible window of the app's, other than the
    /// main one, over the terminal's top-left. Its largest rectangle, and how long it
    /// stayed; an empty rectangle when none showed before the token ends.
    /// </summary>
    private static (Rect Flash, TimeSpan Shown) WatchFlash(AppDriver app, Rect terminal, CancellationToken token)
    {
        Rect largest = Rect.Empty;
        Stopwatch? shown = null;
        while (!token.IsCancellationRequested)
        {
            Rect? flash = app.OtherVisibleWindows()
                .Where(r => r.Contains(new Point(terminal.Left + 4, terminal.Top + 4)))
                .Select(r => (Rect?)r)
                .FirstOrDefault();
            if (flash is { } seen)
            {
                shown ??= Stopwatch.StartNew();
                if (largest.IsEmpty || seen.Height * seen.Width > largest.Height * largest.Width)
                {
                    largest = seen;
                }
            }
            else if (shown is not null)
            {
                return (largest, shown.Elapsed);
            }

            Thread.Sleep(2);
        }

        return (largest, shown?.Elapsed ?? TimeSpan.Zero);
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Typed_input_goes_to_every_tab_not_left_out()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "d", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = string.Empty, terminal = "xterm-256color" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        await app.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c connects");

        for (int index = 0; index < 3; index++)
        {
            Term prompt = await ShowTabAsync(app, index);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"tab {index} connects");
            await prompt.RunAsync("PS1='$ '; clear");
        }

        Term page = await ShowTabAsync(app, 0);

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(
            () => Enumerable.Range(0, 3).All(index => InputMarked(app.Pills()[index])),
            Short,
            "all three pills show the input mark");
        StringAssert.Contains(app.Text("StatusLine"), " · input to 3 tabs", "all three receive");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.AreEqual(ToggleState.On, await ToggleOfAsync(app, "Send Input to All Tabs"), "sending shows as checked");
        await app.EscapeAsync();

        Assert.AreEqual("on", app.Pills()[0].Current.ItemStatus, "a is active before the menu");
        await app.OpenContextMenuAsync(app.Pills()[2]);
        AppDriver.Click(await app.WaitMenuItemAsync("Leave This Tab Out", Short));
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus == "on" && app.Pills()[2].Current.ItemStatus != "on",
            Short,
            "leaving a tab out keeps the active tab");
        await AppDriver.WaitAsync(() => !InputMarked(app.Pills()[2]), Short, "c's mark goes");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · input to 2 tabs", StringComparison.Ordinal), Short, "two receive");

        await app.OpenContextMenuAsync(app.Pills()[2]);
        Assert.AreEqual(ToggleState.On, await ToggleOfAsync(app, "Leave This Tab Out"), "a left-out tab shows as checked");
        await app.EscapeAsync();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.AreEqual(ToggleState.Off, await ToggleOfAsync(app, "Leave This Tab Out"), "a tab still in is not checked");
        await app.EscapeAsync();

        // The pill's mark does the same in one click (PLAN.md 5): c's dimmed
        // mark takes it back, a second click leaves it out again, and neither
        // click changes the active tab.
        Assert.IsNotNull(PillPart(app.Pills()[2], "TabLeftOutMark"), "a left-out tab shows a dimmed mark while sending is on");
        AppDriver.Click(PillPart(app.Pills()[2], "TabInputButton") ?? throw new AssertFailedException("c's pill has no input mark button"));
        await AppDriver.WaitAsync(() => InputMarked(app.Pills()[2]), Short, "the pill's mark takes c back in");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · input to 3 tabs", StringComparison.Ordinal), Short, "three receive again");
        Assert.AreEqual("on", app.Pills()[0].Current.ItemStatus, "the mark's click keeps the active tab");
        AppDriver.Click(PillPart(app.Pills()[2], "TabInputButton") ?? throw new AssertFailedException("c's pill has no input mark button"));
        await AppDriver.WaitAsync(() => !InputMarked(app.Pills()[2]), Short, "a second click leaves c out again");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · input to 2 tabs", StringComparison.Ordinal), Short, "two receive again");

        page = await ShowTabAsync(app, 0);
        await page.RunAsync("echo sent-$((7*6))");
        await page.WaitForAsync("sent-42");
        Term pageB = await ShowTabAsync(app, 1);
        await pageB.WaitForAsync("sent-42");
        // A second receiver in the first group: from tab 1, tab 0 must get it
        // too (vetting L-12: the old check only read the tab beside the sender).
        await pageB.RunAsync("echo back-$((6*7))");
        page = await ShowTabAsync(app, 0);
        await page.WaitForAsync("back-42");
        Term pageC = await ShowTabAsync(app, 2);
        // Negative window: a left-out tab has time to show a relayed line.
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(pageC.Text().Contains("sent-42", StringComparison.Ordinal), "a left-out tab got nothing");
        Assert.IsFalse(pageC.Text().Contains("back-42", StringComparison.Ordinal), "a left-out tab got nothing from the second sender");

        page = await ShowTabAsync(app, 0);
        DataObject? clipboard = SnapshotClipboard();
        try
        {
            SetClipboardText("pasted-1");
            await app.OpenContextMenuAsync(app.Pills()[0]);
            AppDriver.Click(await app.WaitMenuItemAsync("Paste", Short));
            pageB = await ShowTabAsync(app, 1);
            await pageB.WaitForAsync("pasted-1");
        }
        finally
        {
            RestoreClipboard(clipboard);
        }

        // A program's cursor-position question: each terminal answers its own
        // shell once; the answer must not be typed into the other tabs. Input
        // goes to every tab, so the clear typed here clears b too.
        page = await ShowTabAsync(app, 0);
        await page.RunAsync("clear");
        await page.RunAsync("(sleep 1; printf '\\033[6n') & cat -v");
        await page.WaitForAsync("^[[");
        pageB = await ShowTabAsync(app, 1);
        await pageB.WaitForAsync("^[[");
        // Negative window: a relayed answer would arrive after this.
        await AppDriver.PauseAsync(500);
        page = await ShowTabAsync(app, 0);
        Assert.AreEqual(1, Occurrences(page.Text(), "^[["), "a's terminal answered once");
        pageB = await ShowTabAsync(app, 1);
        Assert.AreEqual(1, Occurrences(pageB.Text(), "^[["), "b's terminal answered once");
        page = await ShowTabAsync(app, 0);
        await page.CtrlAsync('c');

        // A password typed at a login question is for that server alone: the
        // other tabs would show it, send it and run it as a command.
        await app.OpenSavedInNewTabAsync("d");
        Term login = await app.ActiveTerminalAfterAsync(page.Hwnd);
        await login.WaitForAsync("Password:", Short);
        await login.TypeAsync(Password);
        await login.EnterAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 4 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "d connects");
        for (int index = 0; index < 3; index++)
        {
            Term other = await ShowTabAsync(app, index);
            Assert.IsFalse(other.Text().Contains(Password, StringComparison.Ordinal), $"tab {index} got the password typed at another tab's login question");
        }

        // d connected while sending was on: it is left out until its mark is clicked.
        page = await ShowTabAsync(app, 0);
        await page.RunAsync("echo early-$((6*8))");
        pageB = await ShowTabAsync(app, 1);
        await pageB.WaitForAsync("early-48");
        login = await ShowTabAsync(app, 3);
        StringAssert.Contains(app.Text("StatusLine"), " · left out of the input to all tabs");
        // Negative window: d has time to show a relayed line.
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(login.Text().Contains("early-48", StringComparison.Ordinal), "a tab that came later got nothing");
        AppDriver.Click(PillPart(app.Pills()[3], "TabInputButton") ?? throw new AssertFailedException("d's pill has no input mark button"));
        await AppDriver.WaitAsync(() => InputMarked(app.Pills()[3]), Short, "the pill's mark takes d in");
        page = await ShowTabAsync(app, 0);
        await page.RunAsync("echo taken-$((5*5))");
        login = await ShowTabAsync(app, 3);
        await login.WaitForAsync("taken-25");

        await ShowTabAsync(app, 1);
        await app.OpenContextMenuAsync(app.Pills()[1]);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => Enumerable.Range(0, 3).All(index => !InputMarked(app.Pills()[index])), Short, "no pill shows the mark");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.AreEqual(ToggleState.Off, await ToggleOfAsync(app, "Send Input to All Tabs"), "off shows as unchecked");
        Assert.IsFalse((await app.WaitMenuItemAsync("Leave This Tab Out", Short)).Current.IsEnabled, "leave-out is greyed while sending is off");
        await app.EscapeAsync();
        page = await ShowTabAsync(app, 0);
        await page.RunAsync("echo alone");
        pageB = await ShowTabAsync(app, 1);
        // Negative window: b has time to show a relayed line.
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(pageB.Text().Contains("alone", StringComparison.Ordinal), "sending is off");

        static async Task<ToggleState> ToggleOfAsync(AppDriver app, string name)
        {
            AutomationElement item = await app.WaitMenuItemAsync(name, Short);
            return ((TogglePattern)item.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
        }

        static async Task<Term> ShowTabAsync(AppDriver app, int index)
        {
            // The terminal the click must move away from (vetting L-2/L-12).
            Term before = await app.ActiveTerminalAsync();
            bool already = app.Pills()[index].Current.ItemStatus == "on";
            AppDriver.Click(app.Pills()[index]);
            await AppDriver.WaitAsync(() => app.Pills()[index].Current.ItemStatus == "on", Short, $"tab {index} is active");
            return already ? await app.ActiveTerminalAsync() : await app.ActiveTerminalAfterAsync(before.Hwnd);
        }

        static AutomationElement? PillPart(AutomationElement pill, string automationId) =>
            pill.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId)) is { } part &&
            !part.Current.IsOffscreen ? part : null;

        static bool InputMarked(AutomationElement pill) =>
            pill.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabInputMark")) is { } mark &&
            !mark.Current.IsOffscreen;
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Duplicate_opens_a_second_shell_on_the_same_connection()
    {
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
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the startup session");

        Term original = await app.ActiveTerminalAsync();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the shared copy");
        Term copy = await app.ActiveTerminalAfterAsync(original.Hwnd); // the copy's own, not the first tab's (vetting L-12)
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("shared with", StringComparison.Ordinal), Short, $"the shared status: '{app.Text("StatusLine")}'");
        Assert.IsFalse(copy.Text().Contains("Password:", StringComparison.Ordinal), "the copy does not log in");

        Assert.AreEqual(1, app.SshConnects(2222), "no second connection");

        // A shared tab cannot edit forwards: the menu item is there, disabled,
        // and its tooltip names the tab that holds them.
        int menusBefore = app.TopLevelWindows().Length;
        await app.OpenContextMenuAsync(app.Pills()[^1]);
        AutomationElement? forwards = null;
        try
        {
            await AppDriver.WaitAsync(
                () => (forwards = app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "TabMenuForwards"))) is not null,
                TimeSpan.FromSeconds(3),
                "the Forwards item");
        }
        catch (TimeoutException)
        {
            string items = string.Join(
                " | ",
                AutomationElement.RootElement.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
                    .Cast<AutomationElement>()
                    .Select(item => item.Current.Name));
            Assert.Fail(
                $"the Forwards item: pills [{string.Join(" | ", app.PillNames())}], status '{app.Text("StatusLine")}', menu items [{items}]");
        }

        Assert.IsFalse(forwards!.Current.IsEnabled, "the shared tab cannot edit forwards");
        StringAssert.Contains(
            (string)forwards.GetCurrentPropertyValue(AutomationElement.HelpTextProperty),
            "forwards belong to",
            "the tooltip names the owner");
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => app.TopLevelWindows().Length <= menusBefore, Short, "the menu closed");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Close Tab", Short));
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmYesButton"), Short, "closing a connected tab asks");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the first tab closed");
        await copy.RunAsync("echo kept-$((6*7))");
        await copy.WaitForAsync("kept-42", Short);
    }

    [TestMethod]
    public async Task Duplicate_falls_back_and_keeps_the_note()
    {
        // Part 1: Duplicate_falls_back_to_a_new_connection_when_refused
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

        await using AppDriver app = await StartAsync(env: new Dictionary<string, string> { ["SSH_MAX_SHARED_SHELLS"] = "1" });
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the startup session");

        Term original = await app.ActiveTerminalAsync();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the fallback copy");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("new connection: the server allows no more shells on one", StringComparison.Ordinal),
            Short,
            "the fallback's status");
        await AppDriver.WaitAsync(() => app.SshConnects(2222) == 2, Short, "two connections");
        // The count alone would also accept a second attempt that never
        // connected (the line is written before the connect), so the copy must
        // have a working shell on it, as a user would find: the copy's own
        // terminal, not the first tab's (vetting L-12).
        Term copy = await app.ActiveTerminalAfterAsync(original.Hwnd);
        await copy.RunAsync("echo fallback-42");
        await copy.WaitForAsync("fallback-42", Short);

        // Part 2: A_duplicated_tab_keeps_its_unsaved_note
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), ForwardSessionsJson("KEEP=1"));
        // A copy on the shared connection has no Forwards card: this one connects anew.
        await app.OpenSavedAsync("s");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenForwardsCardAsync(app);
        int port = FreePort();
        using (new FileStream(app.SessionsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // The file is held: the forward is this tab's only.
            AddLocalForward(app, port);
            await WaitForwardRowAsync(app, $"L {port}:127.0.0.1:2222");
            await AppDriver.WaitAsync(() => app.IsShown("ForwardUnsaved"), Short, "the change could not be saved");
        }

        app.Invoke("ForwardClose");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the card closes");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine") is var status
                && (status.StartsWith("new connection: ", StringComparison.Ordinal)
                    || status.StartsWith("connected", StringComparison.Ordinal)),
            Short,
            "the duplicate connects with the tab's set");
        await OpenForwardsCardAsync(app);
        await AppDriver.WaitAsync(() => app.IsShown("ForwardUnsaved"), Short, "the duplicate's changes are unsaved against the saved session");
        Assert.IsTrue(app.IsShown("ForwardSave"), "the duplicate can save them");
    }

    /// <summary>
    /// The settings' tab title and tab font (PLAN.md 5, 7), on a tab opened from
    /// the saved session <paramref name="name"/> (<paramref name="user"/> at
    /// <paramref name="host"/>) and on one connected by
    /// <paramref name="connectTyped"/> (no saved session). Shared with a probe
    /// that runs it against another server.
    /// </summary>
    internal static async Task TabTitlesFollowTheSettingsAsync(
        AppDriver app, string name, string user, string host, Func<Task> connectTyped)
    {
        TimeSpan wait = TimeSpan.FromSeconds(15);
        string Active() => app.Pills()[^1].Current.Name;

        async Task ChooseAsync(string title, string? font = null, string? width = null)
        {
            await app.OpenSettingsAsync();
            app.SelectCombo("TabTitleCombo", title);
            if (font is not null)
            {
                app.SelectCombo("TabFontCombo", font);
            }

            if (width is not null)
            {
                app.SelectCombo("TabFontWidthCombo", width);
            }

            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", wait, "the settings saved");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), wait, "the settings card closed");
        }

        // The default is the saved session's name.
        await app.OpenSavedAsync(name);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), wait, $"{name} connected");
        await AppDriver.WaitAsync(() => Active() == $"{name} tab", wait, $"the tab titled {name}");

        // Each mode, applied to the open tab when saved.
        await ChooseAsync("user@name");
        await AppDriver.WaitAsync(() => Active() == $"{user}@{name} tab", wait, "user@name");
        await ChooseAsync("host");
        await AppDriver.WaitAsync(() => Active() == $"{host} tab", wait, "host");
        await ChooseAsync("user@host");
        await AppDriver.WaitAsync(() => Active() == $"{user}@{host} tab", wait, "user@host");

        // The tab font is applied too: the same title is narrower condensed than normal.
        double TitleWidth()
        {
            AutomationElement pill = app.Pills()[^1];
            AutomationElement text = pill.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, $"{user}@{host}")))
                ?? throw new InvalidOperationException("no title text in the pill");
            return text.Current.BoundingRectangle.Width;
        }

        await ChooseAsync("user@host", "Bahnschrift", "normal");
        double normal = TitleWidth();
        await ChooseAsync("user@host", "Bahnschrift", "condensed");
        double condensed = TitleWidth();
        Assert.IsTrue(condensed < normal * 0.95, $"a condensed tab font is narrower: {condensed:0} against {normal:0} px");

        // A tab with no saved session falls back to the host in the name modes.
        await ChooseAsync("name");
        await app.OpenNewConnectionAsync();
        await connectTyped();
        await AppDriver.WaitAsync(() => Active() == $"{host} tab", wait, "a typed connection titled by its host");
    }

    [TestMethod]
    public async Task Tab_titles_and_the_tab_font_follow_the_settings()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "nas", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await TabTitlesFollowTheSettingsAsync(app, "nas", "sshtest", FixtureHost.Address, () => app.ConnectAsync(Modern, keyPath: Out("client_ed25519")));
    }

    [TestMethod]
    public async Task Startup_makes_the_right_most_tab_active()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "d", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = false },
            },
        }));

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
            await AppDriver.WaitAsync(
                () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "the right-most startup tab is active");
            await AppDriver.WaitAsync(
                () => app.Pills()[1].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
                Short,
                "every waiting tab says asks");
            Term c = await app.ActiveTerminalAsync();
            Assert.AreEqual(c.Hwnd, app.FocusedHwnd(), "the right-most tab's terminal has the keyboard");

            // The Startup page orders them: today's order first, only d addable.
            string Items() => string.Join(", ", app.ListItems("StartupList"));
            AutomationElement Row(string name) => app.Get("StartupList").FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, name)))
                ?? throw new InvalidOperationException($"no Startup row {name}");
            void SelectRow(string name) =>
                ((SelectionItemPattern)Row(name).GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            string Selected() => ((SelectionPattern)app.Get("StartupList").GetCurrentPattern(SelectionPattern.Pattern))
                .Current.GetSelection().FirstOrDefault()?.Current.Name ?? string.Empty;
            bool Enabled(string id) => app.Get(id).Current.IsEnabled;

            await app.OpenSettingsAsync();
            app.Invoke("SettingsPageStartup");
            await AppDriver.WaitAsync(() => app.IsShown("StartupList"), Short, "the Startup page");
            Assert.AreEqual("a, b, c", Items(), "today's order");
            Assert.AreEqual("d", string.Join(", ", app.ComboItems("StartupAddCombo")), "only a session not in the list");
            Assert.IsFalse(Enabled("StartupUpButton"), "Up needs a selection");
            Assert.IsFalse(Enabled("StartupDownButton"), "Down needs a selection");
            Assert.IsFalse(Enabled("StartupRemoveButton"), "Remove needs a selection");

            // Moving a row and then Escape: nothing is written.
            SelectRow("c");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "a, c, b", Short, "c moved up once");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "c, a, b", Short, "c moved up twice");
            Assert.AreEqual("c", Selected(), "the moved row stays selected");
            Assert.IsFalse(Enabled("StartupUpButton"), "c is at the top");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Escape closes Settings");
            Assert.IsFalse(
                File.ReadAllText(app.SessionsPath).Contains("startupOrder", StringComparison.Ordinal),
                "Cancel writes nothing");
            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("StartupList"), Short, "Settings opens on Startup");
            Assert.AreEqual("a, b, c", Items(), "the old order after a cancel");

            // The real order: c, a, b, then OK writes it.
            SelectRow("c");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "a, c, b", Short, "c up once again");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "c, a, b", Short, "c up twice again");
            SelectRow("b");
            app.Invoke("StartupRemoveButton");
            await AppDriver.WaitAsync(() => Items() == "c, a", Short, "b removed");
            app.SelectCombo("StartupAddCombo", "b");
            app.Invoke("StartupAddButton");
            await AppDriver.WaitAsync(() => Items() == "c, a, b", Short, "b added at the end");
            Assert.AreEqual("b", Selected(), "the added row is selected");
            app.Invoke("OkSettingsButton");
            await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "OK closes Settings");
            using (JsonDocument saved = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
            {
                JsonElement RowFor(string name) => saved.RootElement.GetProperty("sessions").EnumerateArray()
                    .First(session => session.GetProperty("name").GetString() == name);
                Assert.AreEqual(1, RowFor("c").GetProperty("startupOrder").GetInt32(), "c first");
                Assert.AreEqual(2, RowFor("a").GetProperty("startupOrder").GetInt32(), "a second");
                Assert.AreEqual(3, RowFor("b").GetProperty("startupOrder").GetInt32(), "b third");
                Assert.IsFalse(RowFor("d").GetProperty("startup").GetBoolean(), "d is not at startup");
                Assert.IsFalse(RowFor("d").TryGetProperty("startupOrder", out _), "d has no place");
            }
        }

        // A start on the same folder opens c, a, b, and b is active.
        await using (AppDriver again = await StartAsync())
        {
            await AppDriver.WaitAsync(() => again.Pills().Length == 3, Short, "three startup tabs after the order");
            Assert.AreEqual("c tab, a tab, b tab", string.Join(", ", again.PillNames()), "the new order");
            await AppDriver.WaitAsync(
                () => again.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "the right-most tab is active");

            await again.OpenSettingsAsync();
            again.Invoke("SettingsPageStartup");
            await AppDriver.WaitAsync(() => again.IsShown("StartupList"), Short, "the Startup page again");
            AutomationElement Row(string name) => again.Get("StartupList").FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, name)))
                ?? throw new InvalidOperationException($"no Startup row {name}");
            AutomationElement? Mark(string name)
            {
                AutomationElement? mark = Row(name).FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "StartupActiveMark"));
                return mark is not null && !mark.Current.IsOffscreen ? mark : null;
            }
            void SelectRow(string name) =>
                ((SelectionItemPattern)Row(name).GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            bool Enabled(string id) => again.Get(id).Current.IsEnabled;

            Assert.IsNotNull(Mark("b"), "no choice: the last row shows the active mark");
            Assert.IsNull(Mark("a"), "only the last row shows the mark");
            Assert.IsNull(Mark("c"), "only the last row shows the mark");
            Assert.IsFalse(Enabled("StartupActiveButton"), "Make Active needs a selection");
            SelectRow("a");
            again.Invoke("StartupActiveButton");
            await AppDriver.WaitAsync(() => Mark("a") is not null && Mark("b") is null, Short, "a is marked active");
            Assert.IsFalse(Enabled("StartupActiveButton"), "Make Active is greyed on the chosen row");
            Assert.IsNull(Mark("c"), "only a is marked");
            again.Invoke("OkSettingsButton");
            await AppDriver.WaitAsync(() => again.Find("SettingsDialog") is null, Short, "OK closes Settings");
            using (JsonDocument saved = JsonDocument.Parse(File.ReadAllText(again.SessionsPath)))
            {
                JsonElement RowFor(string name) => saved.RootElement.GetProperty("sessions").EnumerateArray()
                    .First(session => session.GetProperty("name").GetString() == name);
                Assert.IsTrue(RowFor("a").GetProperty("startupActive").GetBoolean(), "a is marked active");
                Assert.IsFalse(RowFor("b").TryGetProperty("startupActive", out _), "b has no startupActive");
                Assert.IsFalse(RowFor("c").TryGetProperty("startupActive", out _), "c has no startupActive");
            }
        }

        // A third start on the same folder opens c, a, b, and the chosen a is active.
        await using AppDriver chosen = await StartAsync();
        await AppDriver.WaitAsync(() => chosen.Pills().Length == 3, Short, "three startup tabs after the choice");
        Assert.AreEqual("c tab, a tab, b tab", string.Join(", ", chosen.PillNames()), "the order is kept");
        await AppDriver.WaitAsync(
            () => chosen.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the chosen tab is active");
        Term active = await chosen.ActiveTerminalAsync();
        Assert.AreEqual(active.Hwnd, chosen.FocusedHwnd(), "the chosen tab's terminal has the keyboard");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Startup_sessions_connect_in_their_own_tabs()
    {
        // Known host keys for every fixture port, so no host-key prompt hides
        // the login question.
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "a-key", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm", startup = true },
                new { name = "b-saved", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "c-ask", folder = "", host = FixtureHost.Address, port = 2223, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "d-not", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = false },
            },
        }));

        // The saved password exists before the app starts.
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);
        AppDriver? app = null;
        try
        {
            app = await StartAsync();
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
            // The mark is a connected tab's. The test selects neither tab: one
            // whose terminal does not load in the background never connects.
            await AppDriver.WaitAsync(
                () => app.Pills().Take(2).All(HasActivityMark),
                TimeSpan.FromSeconds(20),
                "a-key and b-saved connect in the background");
            Assert.AreEqual("a-key tab|b-saved tab", string.Join('|', app.PillNames().Take(2)), "titled by their sessions' names (the default tab title)");
            Assert.AreEqual("c-ask tab", app.Pills()[2].Current.Name, "the asking session is titled by its name before it connects");
            await AppDriver.WaitAsync(
                () => app.Pills()[2].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
                Short,
                "the asking tab says asks");
            // c-ask is the right-most startup tab, so it is active and its
            // terminal already has the keyboard (goal 7).
            await AppDriver.WaitAsync(
                () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                Short,
                "c-ask selected");
            Term ask = await app.ActiveTerminalAsync();
            await ask.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
            await ask.WaitForAsync("Username: sshtest", Short);
            await ask.WaitForAsync("Password:", Short);
            Note($"focused before the terminal check: '{AutomationElement.FocusedElement?.Current.AutomationId}'");
            Assert.AreEqual(ask.Hwnd, app.FocusedHwnd(), "the asking tab's terminal has the keyboard");
            await ask.TypeAsync(Password);
            await ask.EnterAsync();
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c-ask connects");
            await AppDriver.WaitAsync(
                () => !app.Pills()[2].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
                Short,
                "the asking state is cleared once connected");
        }
        finally
        {
            if (app is not null)
            {
                await app.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Closing the last tab leaves a fresh one: only the window's own close
    /// quits the app (PLAN.md 7). Needs no server.
    /// </summary>
    [TestCategory("Release")]
    [TestMethod]
    public async Task Closing_the_last_tab_leaves_the_empty_state()
    {
        await using AppDriver app = await StartAsync(args: ["sshtest@127.0.0.1:1"]);
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the command-line tab");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the failed tab's links");
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "a command-line failure opens no dialog");

        await app.ClosePillAsync(0);
        Assert.IsNull(app.Dialog(), "closing a failed tab asks nothing");
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "no header question either");
        await AppDriver.WaitAsync(
            () => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"),
            Short,
            "the empty state after the last tab");
        Assert.IsFalse(app.HasExited, "the app is up");
        Assert.IsTrue(app.IsShown("EmptyState"), "the empty state");
        Assert.IsTrue(app.IsShown("EmptySavedSessions"), "its Saved Sessions action");

        app.Invoke("EmptyNewConnection");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from New Connection");
        await WaitHostFieldFocusAsync(app);
        Assert.AreEqual(string.Empty, app.Value("TargetField"), "the new form is empty");
    }

    /// <summary>
    /// Posts a drag until the expected pill order appears. WPF sometimes drops
    /// mouse messages posted to a window (for instance while the desktop is
    /// locked, or the real pointer is elsewhere); retrying the same gesture
    /// separates that from a broken drag. After three losses
    /// <see cref="AssertPostedMouseLanded"/> decides.
    /// </summary>
    private async Task DragPillUntilAsync(AppDriver app, int index, double dx, string[] expected, string what)
    {
        string[] before = app.PillNames();
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            app.BringToFront();
            await AppDriver.PauseAsync(150);
            await app.DragAsync(app.Pills()[index], dx);
            if (await OrderReachedAsync(app, expected, TimeSpan.FromSeconds(5)))
            {
                return;
            }

            // Any change means the posted drag reached the strip; only a
            // drag that moved nothing is the locked/desktop problem.
            if (!app.PillNames().SequenceEqual(before))
            {
                return;
            }

            Note($"{what}: the posted drag did not reach the app (attempt {attempt} of 3)");
        }

        AssertPostedMouseLanded(false, $"{what}: three posted drags; pills [{string.Join(" | ", app.PillNames())}]");
    }

    private static async Task<bool> OrderReachedAsync(AppDriver app, string[] expected, TimeSpan timeout)
    {
        try
        {
            await AppDriver.WaitAsync(
                () => string.Join("|", app.PillNames()) == string.Join("|", expected),
                timeout,
                "the pill order");
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// A pill can be pressed, held and dragged to another place in the strip,
    /// and the window's own order moves with it (PLAN.md 7). The
    /// mouse is posted to the app's own window, never sent with SendInput.
    /// The tabs are local programs (the launch card and its list), named after
    /// their programs: the strip drags any tab alike, and three SSH logins with
    /// two saved sessions took half of the test's 42 s (2026-12-14).
    /// </summary>
    [TestMethod]
    public async Task Tab_pills_reorder_by_dragging()
    {
        if (AppDriver.DesktopIsLocked())
        {
            Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)");
        }

        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "localProgram": "ping.exe -t 127.0.0.1" }""");
        await using AppDriver app = await StartAsync();

        // ping from the card, then cmd and powershell from its list: three
        // pills with three names, the last one active.
        await app.ShowDrawerAsync();
        app.Invoke("DrawerLaunch");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the ping tab");
        await LaunchFromListAsync(app, "Command Prompt (cmd.exe)", 2);
        await LaunchFromListAsync(app, "Windows PowerShell (powershell.exe)", 3);
        string[] started = app.PillNames();
        Assert.AreEqual(3, started.Distinct().Count(), $"three named pills: [{string.Join(" | ", started)}]");
        StringAssert.StartsWith(started[0], "ping", "the card's program is first");
        string[] afterDragging = [started[1], started[2], started[0]];
        string[] afterClosing = [started[0], started[1]];
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("running · powershell", StringComparison.Ordinal), Short, "powershell runs");

        // Posted mouse input needs the app's own window in front; a real
        // press would activate it, a posted one cannot.
        app.BringToFront();
        await AppDriver.PauseAsync(200);

        // Past the end: the first pill lands last, and a drag never selects.
        // Sabotage for an unlocked run: drag pill 1 instead of pill 0.
        Rect first = app.Pills()[0].Current.BoundingRectangle;
        Rect last = app.Pills()[2].Current.BoundingRectangle;
        await DragPillUntilAsync(
            app,
            0,
            (last.Right - (first.X + (first.Width / 2))) + 200,
            afterDragging,
            "the dragged pill to land last");
        StringAssert.StartsWith(app.Text("StatusLine"), "running · powershell", "the drag did not select a tab");

        // A click, then the hand moves along the strip with no button held
        // (on its way to Settings, say): nothing is dragged. Once the
        // click left the strip thinking the button was still down, and the
        // pill followed the pointer. Right after a drag that landed, so
        // posted presses are reaching the app and the step tests something.
        Rect clicked = app.Pills()[0].Current.BoundingRectangle;
        await app.ClickThenHoverAsync(app.Pills()[0], app.Pills()[2].Current.BoundingRectangle.Right - clicked.X);
        Rect hovered = app.Pills()[0].Current.BoundingRectangle;
        Assert.AreEqual(clicked.X, hovered.X, 2, $"the clicked pill followed the pointer, from x {clicked.X:0} to {hovered.X:0}");
        CollectionAssert.AreEqual(afterDragging, app.PillNames(), "after a click and a hover");

        // A press on × that moves reorders nothing and closes nothing: the
        // active pill's ×, found in the pill, not by searching the window.
        // After a drag that landed, as the step above.
        AutomationElement close = app.Pills()[1].FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "TabCloseButton"))
            ?? throw new InvalidOperationException("the active pill has no ×");
        await app.DragAsync(close, 60);
        Assert.IsTrue(await app.PostedMessagesTakenAsync(Short), "the app took the press on ×");
        CollectionAssert.AreEqual(afterDragging, app.PillNames(), "after the press on ×: the × did not close or move a tab");
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a moved press on × asks nothing");

        // A 3 px move is a click is in ACCEPTANCE.md's By hand list: WPF
        // buttons ignore mouse presses posted to the window (the + button
        // does not react either), so only a real hand can show the click.

        // The window's order moved too: close the middle tab (powershell, the
        // active one) and the tab now at index 1, ping, is shown. With the
        // window's order unmoved it would be cmd.
        string middleTitle = app.PillTitle(1);
        await app.ClosePillAsync(1);
        Assert.AreEqual($"close {middleTitle}?", await app.WaitConfirmAsync(), "a running local tab asks, as a connected one");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the middle tab to close");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("running · ping", StringComparison.Ordinal),
            Short,
            "closing picked the tab now at the same index (ping)");

        // And back to the front: past the first pill, onto the app's icon
        // (2026-12-14: that dropped onto nothing and the tab stayed last). The
        // icon itself, not a fixed 50 px: at 100 % that is outside the window,
        // where a drop rightly opens a window of its own (run 797).
        Rect icon = app.Get("DrawerButton").Current.BoundingRectangle;
        Rect moving = app.Pills()[1].Current.BoundingRectangle;
        await DragPillUntilAsync(
            app,
            1,
            (icon.X + (icon.Width / 2)) - (moving.X + (moving.Width / 2)),
            afterClosing,
            "the dragged pill to land first");

        // A tab closed while a pill is held (Ctrl+Shift+W does it from the
        // keyboard; here the third pill's × through UI Automation) ends the
        // drag: nothing moves, and the drop's old places never reach the
        // window's order, where they used to throw and end the app. The
        // held pill has to be seen following the pointer first, or the
        // posted press missed and the close would test nothing.
        bool heldDrag = false;
        for (int attempt = 1; attempt <= 3 && !heldDrag; attempt++)
        {
            if (app.Pills().Length < 3)
            {
                await app.ShowDrawerAsync();
                app.Invoke("DrawerLaunch");
                await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "a third tab again");
            }

            app.BringToFront();
            await AppDriver.PauseAsync(200);
            Rect held = app.Pills()[0].Current.BoundingRectangle;
            Rect end = app.Pills()[2].Current.BoundingRectangle;
            await app.DragAsync(
                app.Pills()[0],
                (end.Right - (held.X + (held.Width / 2))) + 50,
                whileHeld: async () =>
                {
                    try
                    {
                        await AppDriver.WaitAsync(
                            () => app.Pills()[0].Current.BoundingRectangle.X != held.X,
                            TimeSpan.FromSeconds(2),
                            "the held pill to follow the pointer");
                        heldDrag = true;
                    }
                    catch (TimeoutException)
                    {
                        Note($"the mid-drag close: the posted drag did not reach the app (attempt {attempt} of 3)");
                    }

                    string draggedTitle = app.PillTitle(2);
                    await app.ClosePillAsync(2);
                    await AppDriver.WaitAsync(() => app.IsShown("ConfirmCancelButton") || app.Pills().Length == 2, Short, "the third tab to ask or close");
                    if (app.IsShown("ConfirmCancelButton"))
                    {
                        Assert.AreEqual($"close {draggedTitle}?", await app.WaitConfirmAsync());
                        app.ConfirmYes();
                    }

                    await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the third tab to close mid-drag");
                });
            Assert.IsFalse(app.HasExited, "closing a tab mid-drag ended the app");
            CollectionAssert.AreEqual(afterClosing, app.PillNames(), "after a tab closed mid-drag");
            Assert.AreEqual(held.X, app.Pills()[0].Current.BoundingRectangle.X, 2, "the held pill went back to its place");
        }

        AssertPostedMouseLanded(heldDrag, "the mid-drag close: the held drag");
    }

    /// <summary>The drawer, the launch card's ▾ and one shell from its list: a new local tab (PLAN.md 3.15).</summary>
    private static async Task LaunchFromListAsync(AppDriver app, string shell, int tabs)
    {
        await app.ShowDrawerAsync();
        app.Invoke("DrawerLaunchMore");
        AppDriver.Click(await app.WaitMenuItemAsync(shell, Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == tabs, Short, $"the {shell} tab");
    }

    /// <summary>
    /// <c>+</c> never leaves the view however many tabs are open: the pill
    /// titles shrink evenly to 40 DIP, then the strip scrolls and the active
    /// pill is kept in view (PLAN.md 7).
    /// </summary>
    [TestMethod]
    public async Task Many_tabs_keep_the_new_tab_button_reachable()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("new", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(args: [.. Enumerable.Repeat("new", 13)]);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(() => app.Pills().Length == 13, Short, "thirteen command-line tabs");
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first tab selected at start");
        await ActivePillOnScreenAsync(app, 13, 0);
        AssertPlusReachable(app, 13);

        // Selecting the last tab scrolls its pill into view beside +. A UIA
        // click on the pill also focuses it, which scrolls the strip by itself
        // and would hide the BringPillIntoView behaviour under test, so the
        // keyboard switches tabs instead (the user action Ctrl+Tab, PLAN.md 7).
        for (int step = 0; step < 12; step++)
        {
            await app.ChordAsync(0x09, ctrl: true);
        }

        Note($"after 12 Ctrl+Tab: pills={string.Join(",", app.Pills().Select(p => p.Current.ItemStatus))}; chord={app.LastChordDiagnostics}");
        await AppDriver.WaitAsync(() => app.Pills()[^1].Current.ItemStatus == "on", Short, "the last tab selected");
        await ActivePillOnScreenAsync(app, 13);
        AssertPlusReachable(app, 13);

        // A resize does not re-scroll the strip (only a selection does): only
        // + must still be reachable, at both sizes.
        app.Resize(1278, 800);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        AssertPlusReachable(app, 13);
        app.Resize(900, 520);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        AssertPlusReachable(app, 13);

        // Selecting the first tab scrolls it into view.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first tab active");
        await ActivePillOnScreenAsync(app, 13, 0);
    }

    /// <summary>
    /// A tab's question hangs in the card under that pill and names the tab;
    /// every pill stays visible, the card is below the header and inside the
    /// window, the clicked × is not inside it, and it follows the window. The
    /// window's own question hangs at the right, under the caption buttons
    /// (SCREENS.md 7.10). Needs the fixture.
    /// </summary>
    [TestCategory("Release")]
    [TestMethod]
    public async Task A_tab_question_hangs_under_its_pill_and_names_it()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("sshtest at the fixture", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(args: [.. Enumerable.Repeat("sshtest at the fixture", 6)]);
        app.Resize(1200, 520);
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 6 } pills &&
                pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output" && HasActivityMark(pill)),
            TimeSpan.FromSeconds(20),
            "six connected tabs");

        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect window = app.Window.Current.BoundingRectangle;
        double windowLeft = window.Left / scale;
        double windowRight = window.Right / scale;
        double headerBottom = app.Get("MinimizeButton").Current.BoundingRectangle.Bottom / scale;

        // The left-most pill: the card hangs under it, names it, and leaves
        // every pill visible; the × that was clicked is not in the card. Only
        // the active pill shows a × (PLAN.md 7), so the pill is selected first.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on" && app.CloseTabButtons().Length == 1, Short, "the first tab selected, with its ×");
        string title = app.PillTitle(0);
        Rect pill = Dip(app.Pills()[0].Current.BoundingRectangle, scale);
        Rect close = Dip(app.CloseTabButtons()[0].Current.BoundingRectangle, scale);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());
        Assert.IsTrue(app.Pills().All(shown => !shown.Current.IsOffscreen), "every pill stays visible while the question is up");
        Rect card = Card(app);
        Assert.IsTrue(card.Top >= headerBottom, "the card hangs below the header");
        Assert.IsFalse(card.Contains(close.Left + (close.Width / 2), close.Top + (close.Height / 2)), "the clicked × is not inside the card");
        Assert.IsTrue(card.Left >= windowLeft && card.Right <= windowRight, "the card stays inside the window");
        Assert.IsTrue(Math.Abs(card.Left - pill.Left) <= 4, "the card starts under its pill");

        // It follows the window: moving the window moves the card with its pill.
        app.Move(window.Left + 120, window.Top + 60);
        await AppDriver.WaitAsync(() => Math.Abs(Card(app).Left - card.Left) > 1, Short, "the card to follow the window");
        window = app.Window.Current.BoundingRectangle;
        windowLeft = window.Left / scale;
        windowRight = window.Right / scale;
        Rect movedPill = Dip(app.Pills()[0].Current.BoundingRectangle, scale);
        Assert.IsTrue(Math.Abs(Card(app).Left - movedPill.Left) <= 4, "the card follows the window");

        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
        Assert.AreEqual(6, app.Pills().Length, "Cancel keeps the tab");

        // The right-most pill: its card is pushed left to stay in the window.
        int last = app.Pills().Length - 1;
        AppDriver.Click(app.Pills()[last]);
        await AppDriver.WaitAsync(() => app.Pills()[last].Current.ItemStatus == "on", Short, "the last tab selected");
        string lastTitle = app.PillTitle(last);
        Rect lastX = Dip(app.CloseTabButtons()[0].Current.BoundingRectangle, scale);
        await app.ClosePillAsync(last);
        Assert.AreEqual($"close {lastTitle}?", await app.WaitConfirmAsync());
        Assert.IsTrue(app.Pills().All(shown => !shown.Current.IsOffscreen), "every pill stays visible while the question is up");
        card = Card(app);
        Assert.IsTrue(card.Top >= headerBottom, "the card hangs below the header");
        Assert.IsFalse(card.Contains(lastX.Left + (lastX.Width / 2), lastX.Top + (lastX.Height / 2)), "the clicked × is not inside the card");
        Assert.IsTrue(card.Left >= windowLeft && card.Right <= windowRight, "the card stays inside the window");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");

        // The keyboard close (Ctrl+Shift+W) asks for the active tab's card.
        AppDriver.Click(app.Pills()[2]);
        await AppDriver.WaitAsync(() => app.Pills()[2].Current.ItemStatus == "on", Short, "the third tab selected");
        string chordTitle = app.PillTitle(2);
        Rect chordPill = Dip(app.Pills()[2].Current.BoundingRectangle, scale);
        Rect chordX = Dip(app.CloseTabButtons()[0].Current.BoundingRectangle, scale);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        Assert.AreEqual($"close {chordTitle}?", await app.WaitConfirmAsync());
        Assert.IsTrue(app.Pills().All(shown => !shown.Current.IsOffscreen), "every pill stays visible while the question is up");
        card = Card(app);
        Assert.IsTrue(card.Top >= headerBottom, "the card hangs below the header");
        Assert.IsFalse(card.Contains(chordX.Left + (chordX.Width / 2), chordX.Top + (chordX.Height / 2)), "the clicked × is not inside the card");
        Assert.IsTrue(card.Left >= windowLeft && card.Right <= windowRight, "the card stays inside the window");
        Assert.IsTrue(Math.Abs(card.Left - chordPill.Left) <= 4, "the card starts under its pill");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
        Assert.AreEqual(6, app.Pills().Length, "Cancel keeps the tab");

        // The window's own question hangs at the right, under the caption buttons.
        app.Close();
        Assert.AreEqual("6 sessions open · close all?", await app.WaitConfirmAsync());
        AssertQuestionHangsUnderTheCaptionButtons(app);
        app.ConfirmCancel();
    }

    /// <summary>
    /// Two questions wait their turn: the first stays on the card and its pill
    /// says question open; the second opens at once (the user's own action),
    /// the first goes back in line and its pill says question waiting with a
    /// `?` mark; answering the second brings the first back, and the same
    /// question asked twice does not queue. Needs the fixture.
    /// </summary>
    [TestMethod]
    public async Task Questions_wait_their_turn()
    {
        // Distinct titles: the two questions are otherwise the same text and
        // "the first question comes back" could not tell them apart.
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
                pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output" && HasActivityMark(pill)),
            TimeSpan.FromSeconds(20),
            "three connected tabs");

        string firstTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {firstTitle}?", await app.WaitConfirmAsync());
        Assert.AreEqual("question open", PillHelpText(app, 0), "the first tab's question is on the card");

        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus == "on", Short, "the second tab selected");
        string secondTitle = app.PillTitle(1);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Text("ConfirmText") == $"close {secondTitle}?", Short, "the second question on the card");

        Assert.AreEqual("question waiting", PillHelpText(app, 0), "the first tab shows its waiting question");
        Assert.IsTrue(app.IsShown("TabQuestionMark"), "the waiting mark is on a pill");
        Assert.AreEqual("question open", PillHelpText(app, 1));

        // The same question again must not queue a second copy.
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await AppDriver.PauseAsync(500); // negative window: no second copy may join the line
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => app.Text("ConfirmText") == $"close {firstTitle}?", Short, "the first question comes back");

        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the card gone");
        Assert.AreEqual(3, app.Pills().Length, "Cancel keeps the tabs");
        Assert.IsTrue(app.Pills().All(pill => pill.Current.HelpText.Length == 0), "no question state is left on a pill");
    }

    /// <summary>The pill's HelpText, which carries its question state.</summary>
    private static string PillHelpText(AppDriver app, int index) => app.Pills()[index].Current.HelpText;

    /// <summary>
    /// A modal dialog disables the window: the question card hides and comes
    /// back when the dialog closes, so no question shows behind it. Needs the
    /// fixture.
    /// </summary>
    [TestMethod]
    public async Task A_question_waits_behind_a_modal_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("new", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(args: ["new"]);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 1 } pills &&
                pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output" && HasActivityMark(pill)),
            TimeSpan.FromSeconds(20),
            "one connected tab");

        string title = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());

        // Settings' modal disables the window: the card waits behind it.
        await app.OpenSettingsAsync();
        await AppDriver.PauseAsync(1000); // negative window: no question may show behind Settings
        Assert.IsFalse(app.IsShown("ConfirmText"), "no question shows behind Settings");
        app.Invoke("CancelSettingsButton");
        Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync(), "the question opens when Settings closes");

        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the question gone");
        Assert.AreEqual(1, app.Pills().Length, "the window is still open");
    }

    private static async Task ActivePillOnScreenAsync(AppDriver app, int pills, int index = -1)
    {
        AutomationElement plus = app.Get("NewTabButton");
        await AppDriver.WaitAsync(
            () =>
            {
                AutomationElement[] now = app.Pills();
                int at = index < 0 ? now.Length - 1 : index;
                return now.Length > at &&
                    !now[at].Current.IsOffscreen &&
                    now[at].Current.BoundingRectangle.Right <= plus.Current.BoundingRectangle.Left + 2;
            },
            Short,
            $"the active pill on screen beside + with {pills} tabs");
    }

    /// <summary>
    /// <c>+</c> is on screen, inside the window and left of the caption
    /// buttons; the active pill shows; no title is crushed below the 40 DIP
    /// floor (a title whose whole text is shorter, such as <c>new</c>, is not
    /// clipped by it; the floor itself is unit-tested in TabStripLayoutTests).
    /// </summary>
    private static void AssertPlusReachable(AppDriver app, int pills)
    {
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect window = app.Window.Current.BoundingRectangle;
        AutomationElement plus = app.Get("NewTabButton");
        Assert.IsFalse(plus.Current.IsOffscreen, $"{pills} tabs: + is off screen");
        Rect button = plus.Current.BoundingRectangle;
        Assert.IsTrue(
            button.Left >= window.Left - 1 && button.Right <= window.Right + 1 &&
            button.Top >= window.Top - 1 && button.Bottom <= window.Bottom + 1,
            $"{pills} tabs: + at {button} is outside the window {window}");
        double minimize = app.Get("MinimizeButton").Current.BoundingRectangle.Left;
        Assert.IsTrue(
            button.Right <= minimize + 1,
            $"{pills} tabs: + ends at {button.Right:0}, under the caption buttons from {minimize:0}");

        AutomationElement[] shown = app.Pills();
        Assert.AreEqual(pills, shown.Length);
        Assert.IsFalse(shown[^1].Current.IsOffscreen, $"{pills} tabs: the active pill is off screen");
        foreach (AutomationElement pill in shown)
        {
            AutomationElement title = pill.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                ?? throw new InvalidOperationException($"a pill has no title: {AppDriver.PillText(pill)}");
            double width = title.Current.BoundingRectangle.Width / scale;
            bool shortText = title.Current.Name.Length <= 3;

            // A short title ("new") is narrower than the 40 DIP floor; it must
            // only not be crushed. Bahnschrift Condensed draws it at 17.6 DIP, Segoe UI 12 at about 21.
            Assert.IsTrue(
                width >= (shortText ? 16 : 39),
                $"{pills} tabs: pill title '{title.Current.Name}' is {width:0.0} DIP wide");
        }
    }
}
