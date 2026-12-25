using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// The form grid (UI redo design 1-3), checked through UI Automation bounding
/// rectangles: every value starts at one edge, a width class is one width, no
/// label is clipped, nothing scrolls sideways. These need no ssh fixture, only
/// the published exe, so they run wherever a desktop does.
/// </summary>
[TestClass]
[TestCategory("Acceptance")]
public sealed class LayoutTests
{
    private const double Number = 72;
    private const double Name = 336;
    private const double Line = 592;
    // The form's value column (UI redo design 2, revised 2026-12-01): the user
    // row is choice 200, 12, the inline "if empty" label (72 px at 13 px), the
    // gap and the if-empty choice 200; 500 leaves the gap room for a wider
    // interface font.
    private const double ValueColumn = 500;

    /// <summary>The dialog, as the app's FormMetrics.Width: 16 padding and a 1 px border each side, the 144 + 500 form grid and the scroll bar's gutter.</summary>
    private static double Dialog => 34 + 144 + ValueColumn + SystemParameters.VerticalScrollBarWidth;

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(10);

    private string _directory = string.Empty;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Setup()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE") != "1")
        {
            Assert.Inconclusive("set SSH_ACCEPTANCE=1 to run the layout tests (they open windows)");
        }

        _directory = Path.Combine(Path.GetTempPath(), "ssh-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), Catalogue.SessionsJson());
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (_directory.Length > 0)
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The app may hold a file a moment longer; the folder is in %TEMP%.
        }
    }

    [TestMethod]
    public async Task The_form_is_a_dialog_over_the_window()
    {
        await using AppDriver app = await StartEmptyAsync();

        AutomationElement? dialog = null;
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the ConnectDialog");
        IntPtr dialogHwnd = new(dialog!.Current.NativeWindowHandle);
        IntPtr mainHwnd = new(app.Window.Current.NativeWindowHandle);
        Assert.AreEqual(mainHwnd, GetWindow(dialogHwnd, GwOwner), "the dialog is owned by the main window");

        Rect dialogBounds = dialog.Current.BoundingRectangle;
        Rect main = app.Window.Current.BoundingRectangle;
        double scale = Scale(app);
        Assert.AreEqual(Dialog, dialogBounds.Width / scale, 2, "the dialog is the DialogWidth constant wide");
        Assert.AreEqual(main.Left + (main.Width / 2), dialogBounds.Left + (dialogBounds.Width / 2), 2 * scale, "centred on the main window");
        Assert.IsTrue(dialogBounds.Top >= main.Top && dialogBounds.Bottom <= main.Bottom, $"the dialog is inside the main window: {dialogBounds} in {main}");
        Assert.AreEqual("new connection", app.Text("ConnectDialogTitle"), "the dialog's title");
        Assert.IsFalse(app.IsShown("FormTitle"), "the form's own title is hidden in the dialog");
        Assert.IsFalse(app.Window.Current.IsEnabled, "the main window takes no input while the dialog is open");

        // The dialog follows the window as it is resized and moved.
        app.ResizeWhileModal((int)Math.Round(1000 * scale), (int)Math.Round(600 * scale));
        await AppDriver.WaitAsync(
            () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (1000 * scale)) <= 2,
            Short,
            "the main window resized");
        await CenterFollowsAsync(app, dialog, scale);

        Rect before = app.Window.Current.BoundingRectangle;
        app.Move(before.Left + 100, before.Top + 100);
        await AppDriver.WaitAsync(
            () => Math.Abs(app.Window.Current.BoundingRectangle.Left - (before.Left + 100)) <= 2 &&
                Math.Abs(app.Window.Current.BoundingRectangle.Top - (before.Top + 100)) <= 2,
            Short,
            "the main window moved");
        await CenterFollowsAsync(app, dialog, scale);

        // Over a maximized window the dialog centres on the maximized window,
        // and a second dialog does too.
        _ = ShowWindow(mainHwnd, SwMaximize);
        await AppDriver.WaitAsync(() => IsZoomed(mainHwnd), Short, "the maximized window");
        await CenteredOverMaximizedAsync(app, dialog, scale, "the first dialog");

        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        app.Invoke("EmptyNewConnection");
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the dialog from New Connection");
        await CenteredOverMaximizedAsync(app, dialog!, scale, "the dialog opened over the maximized window");

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        await AppDriver.WaitAsync(() => app.Window.Current.IsEnabled, Short, "the main window enabled again");
        Assert.AreEqual("no connections", app.Text("EmptyState"), "the empty state after closing it");
        Assert.IsTrue(app.IsShown("EmptyNewConnection"), "the empty state's New Connection");
        Assert.IsTrue(app.IsShown("EmptySavedSessions"), "the empty state's Saved Sessions");

        // Closing the window closes the dialog with it.
        app.Invoke("EmptyNewConnection");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog before the close");
        _ = PostMessage(mainHwnd, WmClose, 0, 0);
        await AppDriver.WaitAsync(() => app.HasExited, Short, "the app to exit");
        Assert.AreEqual(0, app.ExitCode, "the app closed normally");
        Assert.AreEqual(0, app.TopLevelWindows().Length, "no window is left, the dialog included");
    }

    private static async Task CenterFollowsAsync(AppDriver app, AutomationElement dialog, double scale)
    {
        await AppDriver.WaitAsync(
            () =>
            {
                Rect main = app.Window.Current.BoundingRectangle;
                Rect bounds = dialog.Current.BoundingRectangle;
                return Math.Abs(main.Left + (main.Width / 2) - (bounds.Left + (bounds.Width / 2))) <= 2 * scale &&
                    bounds.Bottom <= main.Bottom + 1;
            },
            Short,
            "the dialog centred on x and inside the window");
    }

    private static Task CenteredOverMaximizedAsync(AppDriver app, AutomationElement dialog, double scale, string what) =>
        AppDriver.WaitAsync(
            () =>
            {
                Rect main = app.Window.Current.BoundingRectangle;
                Rect bounds = dialog.Current.BoundingRectangle;
                return Math.Abs(main.Left + (main.Width / 2) - (bounds.Left + (bounds.Width / 2))) <= 2 * scale &&
                    bounds.Top >= main.Top - 1 &&
                    bounds.Bottom <= main.Bottom + 1;
            },
            Short,
            $"{what}: centred over the maximized window");
    private async Task<AppDriver> StartEmptyAsync()
    {
        File.WriteAllText(
            Path.Combine(_directory, "sessions.json"),
            """{"version":4,"folders":[],"sessions":[]}""");
        return await StartAsync();
    }

    private const uint WmClose = 0x0010;
    private const int SwMaximize = 3;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);
    private const uint GwOwner = 4;

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);


    /// <summary>One of a row's two text lines, 0 the sentence and 1 the OpenSSH line.</summary>
    private static string RowText(AutomationElement row, int index) =>
        row.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .ElementAt(index)
            .Current.Name;


    /// <summary>
    /// A dialog's value edge: its 1 px border, its 16 px content margin and the
    /// 144 label column; a section card's 1 px frame and 10 px padding too
    /// (every dialog and sheet has its rows in section cards). Settings adds
    /// its 152 px category list and 12 px gap.
    /// </summary>
    internal static double DialogValueEdgeX(AppDriver app, string dialogId) =>
        Bounds(app, dialogId).Left + ((1 + 16 + 144) * Scale(app))
        + (dialogId is "ConnectDialog" or "SettingsDialog" or "ImportSheet" or "ExportSheet" ? 11 * Scale(app) : 0)
        + (dialogId == "SettingsDialog" ? 164 * Scale(app) : 0);

    /// <summary>Whether a list item is the selected one (the settings categories).</summary>
    private static bool IsSelectedItem(AppDriver app, string automationId) =>
        ((SelectionItemPattern)app.Get(automationId).GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;


    /// <summary>
    /// Every field of the form ends left of the form's vertical scroll bar, so
    /// the bar never covers one. Its x does not depend on the vertical offset,
    /// so a field is measured where it is (a WPF form field has no
    /// ScrollItemPattern to bring it into view with).
    /// </summary>
    private static async Task AssertFieldsLeftOfTheScrollBarAsync(AppDriver app)
    {
        AutomationElement scroller = FormScroller(app);
        Rect area = scroller.Current.BoundingRectangle;
        AutomationElement? bar = null;
        await AppDriver.WaitAsync(
            () => (bar = scroller
                    .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ScrollBar))
                    .Cast<AutomationElement>()
                    .FirstOrDefault(candidate => Math.Abs(candidate.Current.BoundingRectangle.Right - area.Right) <= 2 * Scale(app))) is { } found &&
                !found.Current.IsOffscreen,
            Short,
            "the form's vertical scroll bar");

        double barLeft = bar!.Current.BoundingRectangle.Left;
        Assert.IsTrue(bar.Current.BoundingRectangle.Height >= area.Height - (2 * Scale(app)), "it is the form's bar, not one inside a field");
        foreach (string id in new[]
        {
            "TargetField", "PortField", "UserField", "UserModeCombo", "FormName", "FormFolder",
            "ProxyField", "EnvironmentField", "FontSizeField", "KeyPathField",
        })
        {
            // Only these are conditional; every other field must be there, so a
            // renamed id fails instead of leaving the check smaller (vetting
            // M-3).
            bool conditional = id is "ProxyField" or "EnvironmentField" or "KeyPathField";
            if (app.Find(id) is not { } field)
            {
                Assert.IsTrue(conditional, $"{id} is in the form");
                continue;
            }

            Rect bounds = field.Current.BoundingRectangle;
            Assert.IsFalse(bounds.IsEmpty, $"{id} has bounds");
            Assert.IsTrue(bounds.Right <= barLeft, $"{id} ends left of the scroll bar: {bounds.Right:0} past {barLeft:0}");
        }
    }


    [TestMethod]
    public async Task Settings_is_a_dialog_over_the_window()
    {
        await using AppDriver app = await StartAsync();
        await app.OpenSettingsAsync();

        AutomationElement dialog = app.Get("SettingsDialog");
        Assert.AreEqual("settings", app.Text("SettingsDialogTitle"), "the dialog's title");
        double scale = Scale(app);
        Rect bounds = dialog.Current.BoundingRectangle;
        Rect main = app.Window.Current.BoundingRectangle;
        Assert.AreEqual(Dialog + 164, bounds.Width / scale, 2, "the dialog is the form's width plus the category list");
        Assert.AreEqual(main.Left + (main.Width / 2), bounds.Left + (bounds.Width / 2), 2 * scale, "centred on the main window");
        Assert.IsTrue(bounds.Top >= main.Top && bounds.Bottom <= main.Bottom, $"the dialog is inside the main window: {bounds} in {main}");
        Assert.IsFalse(app.Window.Current.IsEnabled, "the main window takes no input");

        // Escape closes without saving: the value set here is not there next time.
        app.Invoke("SettingsPageConnections");
        await AppDriver.WaitAsync(() => app.IsShown("KeepAliveDefaultField"), Short, "the Connections page");
        string keepAlive = app.Value("KeepAliveDefaultField");
        app.SetValue("KeepAliveDefaultField", "45");
        app.Invoke("SettingsPageAppearance");
        await AppDriver.WaitAsync(() => app.IsShown("InterfaceFontCombo"), Short, "Appearance again");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Escape closes Settings");
        await app.OpenSettingsAsync();
        app.Invoke("SettingsPageConnections");
        await AppDriver.WaitAsync(() => app.IsShown("KeepAliveDefaultField"), Short, "Connections again");
        Assert.AreEqual(keepAlive, app.Value("KeepAliveDefaultField"), "Escape does not save");
        app.Invoke("SettingsPageAppearance");
        await AppDriver.WaitAsync(() => app.IsShown("InterfaceFontCombo"), Short, "back on Appearance");

        Assert.IsTrue(IsSelectedItem(app, "SettingsPageAppearance"), "Appearance first");
        app.Invoke("SettingsPageConnections");
        await AppDriver.WaitAsync(() => app.IsShown("KeepAliveDefaultField") && !app.IsShown("InterfaceFontCombo"), Short, "only the chosen page shows");
        app.SetValue("KeepAliveDefaultField", "99999");
        app.Invoke("SettingsPageAppearance");
        await AppDriver.WaitAsync(() => app.IsShown("InterfaceFontCombo"), Short, "back on Appearance");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => app.IsShown("KeepAliveDefaultField"), Short, "Save jumps to the bad value's page");
        await app.WaitFocusAsync("KeepAliveDefaultField", "the bad field has the keyboard");
        app.SetValue("KeepAliveDefaultField", keepAlive);
        await app.ChordAsync(0x09, ctrl: true); // Ctrl+Tab
        await AppDriver.WaitAsync(() => app.IsShown("EditorField"), Short, "Ctrl+Tab moves on to Files");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Escape closes");
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("EditorField"), Short, "Settings opens on the page it closed on");

        // A click on the disabled main window must not reach it, so the modal
        // stays. First prove the posted press was taken by the UI thread: a
        // marker posted after it comes back only after the press was handled
        // (the press trace only sees presses while a drawer or card is open,
        // and Settings is neither). A press never taken would make the
        // negative check pass by itself (vetting M-22).
        var window = new IntPtr(app.Window.Current.NativeWindowHandle);
        await AppDriver.PostClickAsync(window, app.Get("TabStrip"));
        bool arrived = await app.PostedMessagesTakenAsync(Short);

        // A press that never arrives is Inconclusive only on a locked desktop,
        // which drops posted mouse input; on an unlocked one it fails, and it
        // is never a silent pass (vetting M-22).
        if (!arrived)
        {
            if (AppDriver.DesktopIsLocked())
            {
                Assert.Inconclusive("the press on the main window never arrived: the desktop is locked");
            }

            Assert.Fail("the posted press reached the app: it never arrived, on an unlocked desktop");
        }

        await Task.Delay(1000); // the negative window: a press must not close a modal
        Assert.IsTrue(app.IsShown("SettingsCard"), "a click in the main window leaves Settings open");

        // A reused window: the second open is the same modal dialog, and closing
        // the main window after Settings was used leaves no hidden window behind.
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Settings closes before the second open");
        await app.OpenSettingsAsync();
        Assert.AreEqual("SettingsDialog", app.Get("SettingsDialog").Current.AutomationId, "the second open is the same dialog");
        Assert.AreEqual("settings", app.Text("SettingsDialogTitle"), "and its title");
        Assert.IsFalse(app.Window.Current.IsEnabled, "the main window takes no input on the second open");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Settings closes again");
        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Close();
        await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(10), "the app exits with Settings closed");
    }

    private static AutomationElement Label(AppDriver app, string sheetId, string text)
    {
        AutomationElement sheet = app.Get(sheetId);
        return sheet.FindFirst(
            TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, text)))
            ?? throw new InvalidOperationException($"the {sheetId} has no {text} label");
    }

    /// <summary>A sheet's passwords label sits in the label column and is centred on its checkbox.</summary>
    internal static void AssertPasswordsLabel(AppDriver app, string sheetId, string checkId, string sheet)
    {
        double scale = Scale(app);
        double edge = DialogValueEdgeX(app, sheetId);
        AutomationElement labelElement = Label(app, sheetId, "passwords");
        Rect label = labelElement.Current.BoundingRectangle;
        var typeface = new Typeface(new FontFamily("Cascadia Mono"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double natural = new FormattedText(
            labelElement.Current.Name,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            13,
            Brushes.Black,
            1).WidthIncludingTrailingWhitespace;
        Assert.IsTrue(
            label.Left + (natural * scale) < edge,
            $"the {sheet} passwords label ends left of the value edge: {label.Left + (natural * scale):0} not < {edge:0}");
        Rect check = Bounds(app, checkId);
        Assert.AreEqual(
            check.Top + (check.Height / 2),
            label.Top + (label.Height / 2),
            2 * scale,
            $"the {sheet} passwords label is centred on its checkbox");
    }

    private static void Toggle(AppDriver app, string automationId) =>
        ((TogglePattern)app.Get(automationId).GetCurrentPattern(TogglePattern.Pattern)).Toggle();

    /// <summary>The window's tab menu, opened from its header button.</summary>
    private static async Task<(IntPtr Handle, AutomationElement Root, string[] Items)> TabMenuAsync(AppDriver app)
    {
        IntPtr[] before = app.TopLevelWindows();
        app.Invoke("TabMenuButton");
        IntPtr[] fresh = [];
        await AppDriver.WaitAsync(() => (fresh = [.. app.TopLevelWindows().Except(before)]).Length == 1, Short, "the tab menu");
        AutomationElement root = AutomationElement.FromHandle(fresh[0]);
        string[] items = [.. root
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name)];
        return (fresh[0], root, items);
    }

    /// <summary>
    /// An ended SSH tab's menu keeps every item, greys what needs a connection
    /// and opens below the header; the resize grip sizes the window from its
    /// corner and is gone while the window is maximized.
    /// </summary>
    [TestMethod]
    public async Task An_ended_tab_greys_its_menu_and_the_grip_resizes()
    {
        // A sessions file, so a first start offers no import.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), """{"version":4,"folders":[],"sessions":[]}""");
        await using AppDriver app = await AppDriver.StartAsync(
            Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE")!,
            _directory,
            args: ["sshtest@127.0.0.1:1"],
            testName: TestContext.TestName);
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.IsShown("StatusReconnect"), Short, "the ended tab");
        double scale = Scale(app);

        Rect grip = Bounds(app, "ResizeGrip");
        foreach ((double x, double y) in new[] { (grip.Left + 1, grip.Top + 1), (grip.Left + (grip.Width / 2), grip.Top + (grip.Height / 2)), (grip.Right - 1, grip.Bottom - 1) })
        {
            Assert.AreEqual(17, app.HitTest(x, y), $"the grip at ({x:0},{y:0}) sizes from the bottom-right corner");
        }

        Assert.AreEqual(1, app.HitTest(grip.Left - (20 * scale), grip.Top + (2 * scale)), "left of the grip, the status line is the window's own");
        var visual = (WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern);
        visual.SetWindowVisualState(WindowVisualState.Maximized);
        await AppDriver.WaitAsync(() => !app.IsShown("ResizeGrip"), Short, "no grip while maximized");
        visual.SetWindowVisualState(WindowVisualState.Normal);
        await AppDriver.WaitAsync(() => app.IsShown("ResizeGrip"), Short, "the grip back after a restore");

        Rect header = Bounds(app, "MaximizeButton");
        (IntPtr menu, _, string[] menuItems) = await TabMenuAsync(app);
        Assert.AreEqual(
            "Copy|Paste|Select All|Find…|Files (SFTP)|Forwards…|Send Command|Install Public Key…|Duplicate Tab|Reconnect|Edit Session…|Close Tab|Terminal|All Tabs|Layouts|Sessions|New Window|Settings|About|Exit",
            string.Join('|', menuItems),
            "an ended SSH tab keeps every item in place");
        string[] greyed = ["Copy", "Paste", "Forwards…", "Files (SFTP)", "Install Public Key…", "Log to File", "Send Command", "Send Input to All Tabs", "Join All Tabs", "Leave This Tab Out"];
        foreach (string name in greyed)
        {
            Assert.IsFalse((await app.WaitMenuItemAsync(name, Short)).Current.IsEnabled, $"an ended SSH tab greys what needs a connection: {name}");
        }

        foreach (string name in menuItems.Except(greyed))
        {
            Assert.IsTrue((await app.WaitMenuItemAsync(name, Short)).Current.IsEnabled, $"an ended SSH tab leaves this enabled: {name}");
        }

        Rect first = (await app.WaitMenuItemAsync("Copy", Short)).Current.BoundingRectangle;
        Assert.IsTrue(first.Top >= header.Bottom, $"the tab menu opens below the header, not over the tabs: its first item at {first.Top:0}, the header ends at {header.Bottom:0}");
        await AppDriver.EscapeWindowAsync(menu);
    }

    /// <summary>
    /// More tabs than fit: the scroll arrows appear left of + and the tab menu,
    /// and none of the four ever scrolls away; the arrows walk the strip to
    /// either end and are disabled there.
    /// </summary>
    [TestMethod]
    public async Task Many_tabs_scroll_with_fixed_arrows()
    {
        const int count = 16;
        await using AppDriver app = await AppDriver.StartAsync(
            Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE")!,
            _directory,
            args: [.. Enumerable.Repeat("sshtest@127.0.0.1:1", count)],
            testName: TestContext.TestName);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(() => app.Pills().Length == count, Short, $"{count} tabs");
        await AppDriver.WaitAsync(() => app.IsShown("TabScrollLeft") && app.IsShown("TabScrollRight"), Short, "the scroll arrows");
        await AppDriver.WaitAsync(() => app.Pills()[^1].Current.ItemStatus.Contains("failed", StringComparison.Ordinal), Short, "the tabs have ended, which makes their pills narrower");

        double scale = Scale(app);
        Rect left = Bounds(app, "TabScrollLeft");
        Rect right = Bounds(app, "TabScrollRight");
        Rect plus = Bounds(app, "NewTabButton");
        Rect tabMenu = Bounds(app, "TabMenuButton");
        Rect minimize = Bounds(app, "MinimizeButton");
        Assert.IsTrue(left.Right <= right.Left && right.Right <= plus.Left && plus.Right <= tabMenu.Left && tabMenu.Right <= minimize.Left,
            $"the order is < > + menu, then the caption buttons: {left} {right} {plus} {tabMenu} {minimize}");

        // To the left end: the first tab shows beside the ssh mark, < is disabled.
        await PressUntilAtEndAsync(app, "TabScrollLeft", count);
        AutomationElement first = app.Pills()[0];
        Assert.IsFalse(first.Current.IsOffscreen, "the first tab shows at the left end");
        Assert.IsTrue(first.Current.BoundingRectangle.Left >= Bounds(app, "DrawerButton").Right, "the first tab is right of the app's icon");
        Assert.AreEqual(string.Empty, app.Get("TabScrollRight").Current.ItemStatus, "> is live at the left end");

        // To the right end: the last tab ends before the arrows, > is disabled.
        await PressUntilAtEndAsync(app, "TabScrollRight", count);
        AutomationElement last = app.Pills()[^1];
        Assert.IsFalse(last.Current.IsOffscreen, "the last tab shows at the right end");
        Assert.IsTrue(last.Current.BoundingRectangle.Right <= Bounds(app, "TabScrollLeft").Left + scale,
            $"the last tab ends before the arrows: {last.Current.BoundingRectangle} and {Bounds(app, "TabScrollLeft")}");
        Assert.AreEqual(string.Empty, app.Get("TabScrollLeft").Current.ItemStatus, "< is live at the right end");

        // None of the fixed buttons moved while the tabs scrolled.
        foreach ((string id, Rect before) in new[] { ("TabScrollLeft", left), ("TabScrollRight", right), ("NewTabButton", plus), ("TabMenuButton", tabMenu) })
        {
            Assert.AreEqual(before, Bounds(app, id), $"{id} stays put while the tabs scroll");
        }

        // Tab groups (PLAN.md 7): at the smallest window, three groups put two
        // strips in the title bar over their groups' columns and one inside
        // its group; every strip brings each of its pills into view with its
        // own arrows, and + ▾ stay in reach left of the caption buttons.
        app.Resize(900, 520);
        await AppDriver.WaitAsync(() => Math.Abs(app.Window.Current.BoundingRectangle.Width - (900 * scale)) <= 2, Short, "the smallest window again");
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is not null, Short, "a second group");

        // Five more tabs into the right group, so both top-row strips overflow.
        for (int moved = 0; moved < 5; moved++)
        {
            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the left group's first tab has the keyboard");
            await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
            await AppDriver.WaitAsync(() => app.GroupPills(1).Length == moved + 2, Short, "another tab in the right group");
        }

        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the left group's first tab has the keyboard");
        await app.ChordAsync(0x28, ctrl: true, alt: true, shift: true);
        await AppDriver.WaitAsync(
            () => app.AllStrips().Length == 3,
            Short,
            $"three strips ({string.Join(", ", app.AllStrips().Select(strip => strip.Current.Name))})");

        Rect window = app.Window.Current.BoundingRectangle;
        Rect menuButton = Bounds(app, "TabMenuButton");
        Rect plusButton = Bounds(app, "NewTabButton");
        Rect minimizeButton = Bounds(app, "MinimizeButton");
        Assert.IsTrue(window.Contains(plusButton), $"the + is inside the window: {plusButton} in {window}");
        Assert.IsTrue(window.Contains(menuButton), $"the tab menu is inside the window: {menuButton} in {window}");
        Assert.IsTrue(plusButton.Right <= menuButton.Left && menuButton.Right <= minimizeButton.Left,
            $"the buttons are + then menu, left of the caption buttons: {plusButton} {menuButton} {minimizeButton}");

        int overflowing = 0;
        foreach (AutomationElement strip in app.AllStrips())
        {
            Rect bounds = strip.Current.BoundingRectangle;
            // The strip's arrows sit just right of its pills, inside the segment.
            Rect around = new(bounds.Left, bounds.Top, bounds.Width + (64 * scale), bounds.Height);
            AutomationElement[] pills = [.. strip.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabPill")).Cast<AutomationElement>()];
            string report = string.Join(" · ", app.AllStrips().Select(one =>
                $"{one.Current.Name} {one.Current.BoundingRectangle} pills={one.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabPill")).Count}"));
            Assert.IsTrue(pills.Length > 0, $"the strip {strip.Current.Name} holds pills: {report}");

            // The arrows sit inside the segment, just right of the pills.
            AutomationElement? arrow = app.Window
                .FindAll(
                    TreeScope.Descendants,
                    new OrCondition(
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "GroupScrollRight"),
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "TabScrollRight")))
                .Cast<AutomationElement>()
                .FirstOrDefault(candidate => around.Contains(new Point(
                    candidate.Current.BoundingRectangle.Left + (candidate.Current.BoundingRectangle.Width / 2),
                    candidate.Current.BoundingRectangle.Top + (candidate.Current.BoundingRectangle.Height / 2))));

            bool fits = pills.All(pill => pill.Current.BoundingRectangle.Right <= bounds.Right + 1 &&
                                          pill.Current.BoundingRectangle.Left >= bounds.Left - 1);
            if (fits)
            {
                // A strip whose tabs fit shows no arrows: there is nothing to scroll.
                Assert.IsTrue(
                    arrow is null || arrow.Current.IsOffscreen,
                    $"a strip that fits shows no arrows: {strip.Current.Name} {bounds}; pills {string.Join(",", pills.Select(pill => pill.Current.BoundingRectangle.ToString(CultureInfo.InvariantCulture)))}; arrow {arrow?.Current.AutomationId} {arrow?.Current.BoundingRectangle} offscreen={arrow?.Current.IsOffscreen}");
                continue;
            }

            overflowing++;
            Assert.IsNotNull(arrow, $"the overflowing strip {strip.Current.Name} shows its arrows: {report}");
            AutomationElement furthest = pills[^1];
            for (int press = 0; press < 40 && furthest.Current.BoundingRectangle.Right > bounds.Right + 1; press++)
            {
                ((InvokePattern)arrow.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                await AppDriver.PauseAsync(40);
            }

            Rect lastBounds = furthest.Current.BoundingRectangle;
            Assert.IsTrue(lastBounds.Right <= bounds.Right + 1 && lastBounds.Left >= bounds.Left - 1,
                $"the last pill of {strip.Current.Name} comes into view: {lastBounds} in {bounds}");
        }

        // Both title-bar strips overflow in this window: one strip is not enough
        // for the check to mean anything (vetting M-2).
        Assert.IsTrue(overflowing >= 2, $"{overflowing} strips took the overflow branch");
    }

    /// <summary>Presses a scroll arrow until it is dimmed at its end (at most <paramref name="limit"/> times), each press moving the strip.</summary>
    private static async Task PressUntilAtEndAsync(AppDriver app, string id, int limit)
    {
        // An arrow scrolls the whole strip, so one pill's left edge shows the
        // move: the pills are read once, not all sixteen on every poll (about
        // 3 s a press; the 2026-12-14 slow-test findings, B).
        AutomationElement arrow = app.Get(id);
        AutomationElement first = app.Pills()[0];
        for (int press = 0; press < limit && arrow.Current.ItemStatus != "end"; press++)
        {
            double before = first.Current.BoundingRectangle.Left;
            app.Invoke(id);
            await AppDriver.WaitAsync(
                () => Math.Abs(first.Current.BoundingRectangle.Left - before) > 0.5,
                Short,
                $"{id} to move the tabs");
        }

        await AppDriver.WaitAsync(() => app.Get(id).Current.ItemStatus == "end", Short, $"{id} dimmed at the end");
        // Dimmed, never disabled: a disabled arrow passed a double-click to the
        // header, which maximized the window (the user's look).
        Assert.IsTrue(app.Get(id).Current.IsEnabled, $"{id} at its end stays enabled, so it keeps its clicks");
    }

    [TestMethod]
    public async Task The_form_and_its_forwards_fit_and_edit()
    {
        // Part 1: The_form_fits_the_smallest_window
        await using AppDriver app = await StartAsync();
        await EditWithAdvancedAsync(app, "WinCI-PF");

        // No field runs under the form's scroll bar: before the resize, and after it.
        await AssertFieldsLeftOfTheScrollBarAsync(app);
        app.ResizeWhileModal(900, 520);
        await AppDriver.WaitAsync(() => app.Window.Current.BoundingRectangle.Width < 1000 * Scale(app), Short, "the smallest window");
        // The moved fields test waited for its own 900: a width under 1000 is
        // not the smallest window it asserts at.
        await AppDriver.WaitAsync(
            () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (900 * Scale(app))) <= 2,
            Short,
            "the smallest window");
        await AssertFieldsLeftOfTheScrollBarAsync(app);

        AutomationElement scroller = FormScroller(app);
        var scroll = (ScrollPattern)scroller.GetCurrentPattern(ScrollPattern.Pattern);
        Assert.IsFalse(scroll.Current.HorizontallyScrollable, "the form does not scroll sideways");
        AutomationElement? dialog = null;
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the dialog at the smallest window");
        Rect bounds = dialog!.Current.BoundingRectangle;
        Rect connect = Bounds(app, "ConnectButton");
        Assert.IsTrue(bounds.Contains(connect), $"Connect is in the dialog: {connect} in {bounds}");
        Assert.IsTrue(
            bounds.Height <= (app.Window.Current.BoundingRectangle.Height - (48 * Scale(app))) + 1,
            $"the dialog fits the window's height less 48: {bounds.Height:0} in {app.Window.Current.BoundingRectangle.Height:0}");
        Assert.IsTrue(Bounds(app, "UserField").Right <= scroller.Current.BoundingRectangle.Right, "the widest field ends inside the form");

        // Part 2: The_forwards_editor_keeps_its_buttons_at_the_smallest_window
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), Catalogue.SessionsJson());
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await EditWithAdvancedAsync(app, "WinCI-PF");
        app.ResizeWhileModal(900, 520);
        await AppDriver.WaitAsync(
            () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (900 * Scale(app))) <= 2,
            Short,
            "the smallest window");
        app.Invoke("EditForwardsButton");
        await AppDriver.WaitAsync(() => app.IsShown("ForwardRows"), Short, "the editor");
        foreach (int port in new[] { 5000, 5001, 5002, 5003 })
        {
            int before = app.CardRows().Length;
            app.SetValue("ForwardLineField", $"L {port}:127.0.0.1:{port}");
            app.Invoke("ForwardAdd");
            await AppDriver.WaitAsync(() => app.CardRows().Length == before + 1, Short, $"the row for {port}");
        }

        Assert.AreEqual(6, app.CardRows().Length, "the card is taller than the dialog allows");

        AutomationElement card = app.Get("ForwardsScroller");
        var cardScroll = (ScrollPattern)card.GetCurrentPattern(ScrollPattern.Pattern);
        Assert.IsTrue(cardScroll.Current.VerticallyScrollable, "the editor scrolls at the smallest window");
        cardScroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
        await AppDriver.WaitAsync(() => app.Find("ForwardDone") is { } done && !done.Current.IsOffscreen, Short, "Done in view");
        app.Invoke("ForwardDone");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardRows"), Short, "Done goes back to the form");
        Assert.AreEqual(6, app.FormForwardRows().Length, "the working list came back");

        // Part 3: The_form_lists_its_forwards
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), Catalogue.SessionsJson());
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await EditWithAdvancedAsync(app, "WinCI-PF");

        AutomationElement[] rows = [];
        await AppDriver.WaitAsync(
            () => (rows = app.FormForwardRows()).Length == 2,
            Short,
            "the form's two forwards");
        Assert.AreEqual("L 4096:127.0.0.1:4096", rows[0].Current.Name, "the first row is named by its line");
        Assert.AreEqual("R 0.0.0.0:9000:127.0.0.1:22", rows[1].Current.Name, "the second row is named by its line");
        Assert.AreEqual(
            "localhost:4096 here → 127.0.0.1:4096 on 192.0.2.12",
            RowText(rows[0], 0),
            "the first row's sentence");
        Assert.AreEqual("L 4096:127.0.0.1:4096", RowText(rows[0], 1), "the first row's OpenSSH line");
        Assert.AreEqual(
            "port 9000 on 192.0.2.12, open to its network → 127.0.0.1:22 here",
            RowText(rows[1], 0),
            "the second row's sentence");
        Assert.AreEqual(
            "exposed beyond this machine: R 0.0.0.0:9000",
            app.Text("ForwardsExposure"),
            "the exposure warning");

        // Edit opens the dialog filled in and adds no tab.
        Assert.AreEqual("CI / WinCI-PF", app.Text("ConnectDialogTitle"), "the dialog's title");
        Assert.AreEqual("test", app.Value("UserField"), "the session's user");
        Assert.AreEqual(0, app.PillCount(), "Edit adds no tab");

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");

        await EditWithAdvancedAsync(app, "pi5.local");
        await AppDriver.WaitAsync(() => app.IsShown("FormForwardsNone"), Short, "the none line");
        Assert.AreEqual("none", app.Text("FormForwardsNone"), "a session without forwards says none");
        Assert.AreEqual(0, app.FormForwardRows().Length, "and lists no row");
        Assert.IsFalse(app.IsShown("ForwardsExposure"), "and exposes nothing");

        // Each forward is read back as a sentence, for a target typed with its user and port.
        app.SetValue("TargetField", $"sshtest@{FixtureHost.Address}:2222");
        await app.SetFormForwardsAsync("L 4096:127.0.0.1:4096", "R 0.0.0.0:4097:127.0.0.1:4097");
        string[] readBack =
        [
            $"localhost:4096 here → 127.0.0.1:4096 on {FixtureHost.Address}",
            $"port 4097 on {FixtureHost.Address}, open to its network → 127.0.0.1:4097 here",
        ];
        string[] sentences = [];
        await AppDriver.WaitAsync(
            () => app.FormForwardRows() is { Length: 2 } rows &&
                (sentences = [.. rows.Select(row => RowText(row, 0))]).SequenceEqual(readBack),
            Short,
            "the sentences for both forwards");
        Assert.AreEqual(readBack[0], sentences[0], "the first forward's sentence");
        Assert.AreEqual(readBack[1], sentences[1], "the second forward's sentence");

        // Part 4: Edit_forwards_opens_the_editor_in_the_dialog
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), Catalogue.SessionsJson());
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await EditWithAdvancedAsync(app, "WinCI-PF");
        app.Invoke("EditForwardsButton");

        await AppDriver.WaitAsync(
            () => app.Text("ConnectDialogTitle") == "forwards · CI / WinCI-PF",
            Short,
            "the editor's title");
        Assert.AreEqual(1, app.ConnectDialogCount(), "the editor is the dialog, not a second window");
        AutomationElement[] rows4 = [];
        await AppDriver.WaitAsync(() => (rows4 = app.CardRows()).Length == 2, Short, "the card's two rows");
        Assert.AreEqual("L 4096:127.0.0.1:4096", rows4[0].Current.Name, "the first row's line");
        Assert.AreEqual("R 0.0.0.0:9000:127.0.0.1:22", rows4[1].Current.Name, "the second row's line");
        Assert.IsFalse(app.IsShown("ForwardOpen"), "a saved list has no Open in browser");

        // An invalid line is refused by the editor and adds no row.
        app.SetValue("ForwardLineField", "L nonsense");
        app.Invoke("ForwardAdd");
        await AppDriver.WaitAsync(
            () => app.Text("ForwardError") == "forward: L nonsense is not L/R [bind:]port:host:port or D [bind:]port",
            Short,
            "the parse error for an invalid line");
        Assert.AreEqual(2, app.CardRows().Length, "no row for an invalid line");

        app.SetValue("ForwardLineField", "L 5000:127.0.0.1:5000");
        app.Invoke("ForwardAdd");
        await AppDriver.WaitAsync(() => app.CardRows().Length == 3, Short, "three rows in the editor");
        app.Invoke("ForwardClose");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "Cancel goes back to the form");
        Assert.AreEqual(2, app.FormForwardRows().Length, "Cancel keeps the form's list");

        app.Invoke("EditForwardsButton");
        await AppDriver.WaitAsync(() => app.CardRows().Length == 2, Short, "the editor again");
        app.SetValue("ForwardLineField", "L 5000:127.0.0.1:5000");
        app.Invoke("ForwardAdd");
        await AppDriver.WaitAsync(() => app.CardRows().Length == 3, Short, "three rows again");
        app.Invoke("ForwardDone");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "Done goes back to the form");
        string[] lines = [.. app.FormForwardRows().Select(row => row.Current.Name)];
        string[] expected = ["L 4096:127.0.0.1:4096", "R 0.0.0.0:9000:127.0.0.1:22", "L 5000:127.0.0.1:5000"];
        CollectionAssert.AreEqual(expected, lines, "Done copies the working list back");

        app.Invoke("EditForwardsButton");
        await AppDriver.WaitAsync(() => app.CardRows().Length == 3, Short, "the editor with three rows");
        app.SetValue("ForwardLineField", "L 5000:127.0.0.1:6000");
        app.Invoke("ForwardAdd");
        await AppDriver.WaitAsync(
            () => app.Text("ForwardError").StartsWith("already forwarded: ", StringComparison.Ordinal),
            Short,
            "the duplicate refusal");
        StringAssert.Contains(app.Text("ForwardError"), "already forwarded: L 5000", "the live tab's copy");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "Escape goes back to the form");
        Assert.AreNotEqual(0, app.ConnectDialogCount(), "Escape leaves the dialog open");
        Assert.IsTrue(app.IsShown("EditForwardsButton"), "the form is back");
        Assert.AreEqual(3, app.FormForwardRows().Length, "Escape keeps the list");

        app.Invoke("SaveSessionButton");
        string saved = string.Empty;
        await AppDriver.WaitAsync(
            () =>
            {
                saved = File.ReadAllText(Path.Combine(_directory, "sessions.json"));
                return saved.Contains(
                    "\"forwards\": \"L 4096:127.0.0.1:4096\\nR 0.0.0.0:9000:127.0.0.1:22\\nL 5000:127.0.0.1:5000\"",
                    StringComparison.Ordinal);
            },
            Short,
            "the three lines saved");
        StringAssert.Contains(saved, "\"name\": \"WinCI-PF\"");

        // Part 5: Agent_options_hide_with_the_switch_and_grey_under_forward_agent
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), Catalogue.SessionsJson());
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await EditWithAdvancedAsync(app, "WinCI-PF");

        Assert.IsNull(app.Find("ForwardAgentCheck"), "the global switch is off: no greyed forward agent");
        Assert.IsNull(app.Find("AgentAllKeysCheck"), "the global switch is off: no greyed every key");
        Assert.IsNotNull(app.Find("AgentForwardingNote"), "the note says why");
        AssertStartsAtValueEdge(app, "AgentForwardingNote");

        // The dialog is modal: close it before the main window's drawer can be used.
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");

        await app.OpenSettingsAsync();
        ((TogglePattern)app.Get("AgentForwardingCheck").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "agent forwarding saved");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");

        await EditWithAdvancedAsync(app, "WinCI-PF");
        await AppDriver.WaitAsync(() => app.Find("ForwardAgentCheck") is not null, Short, "forward agent shown once Settings allows it");
        await AppDriver.WaitAsync(() => app.Find("AgentAllKeysCheck") is not null, Short, "every key shown under forward agent");
        Assert.IsFalse(app.Get("AgentAllKeysCheck").Current.IsEnabled, "every key is greyed while forward agent is off");
        Assert.IsNull(app.Find("AgentForwardingNote"), "the note goes with the switch on");
        AssertStartsAtValueEdge(app, "ForwardAgentCheck");

        ((TogglePattern)app.Get("ForwardAgentCheck").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        await AppDriver.WaitAsync(() => app.Get("AgentAllKeysCheck").Current.IsEnabled, Short, "every key usable once forward agent is on");
        double indent = (Bounds(app, "AgentAllKeysCheck").Left - Bounds(app, "ForwardAgentCheck").Left) / Scale(app);
        Assert.AreEqual(20, indent, 1, "every key sits one box in, under forward agent");

        ((TogglePattern)app.Get("AgentAllKeysCheck").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        await AppDriver.WaitAsync(
            () => ((TogglePattern)app.Get("AgentAllKeysCheck").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On,
            Short,
            "every key checked");

        // Ticking every key and saving stores the every-key choice.
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "2222");
        app.SetValue("UserField", "sshtest");
        app.SetValue("FormName", "agent-all");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(
            () => File.Exists(app.SessionsPath) && File.ReadAllText(app.SessionsPath).Contains("\"forwardAllAgentKeys\": true", StringComparison.Ordinal),
            Short,
            "the every-key choice saved");
    }


    /// <summary>
    /// An ended RDP tab's card at the smallest window: the reason and both
    /// ways on inside the tab's area, Escape leaves only the card, and the
    /// same session opened again shows its own card (PLAN.md 3.13).
    /// </summary>
    [TestMethod]
    public async Task The_rdp_ended_card_fits()
    {
        File.WriteAllText(
            Path.Combine(_directory, "sessions.json"),
            JsonSerializer.Serialize(new
            {
                version = 5,
                folders = Array.Empty<string>(),
                sessions = new object[]
                {
                    new { name = "asleep", folder = "", host = FixtureHost.Address, port = 3399, user = "sshtest", auth = "password", protocol = "rdp", rdp = new { }, terminal = "xterm-256color" },
                },
            }));
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3399", "not-used");
        await using AppDriver app = await StartAsync();
        app.Resize(900, 520);
        await AppDriver.WaitAsync(
            () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (900 * Scale(app))) <= 2,
            Short,
            "the smallest window");

        // The port is closed, so opening the session ends its tab at once.
        await app.OpenSavedAsync("asleep");
        await AppDriver.WaitAsync(() => app.IsShown("RdpEndedCard"), TimeSpan.FromSeconds(30), "the ended rdp tab's card");
        await AppDriver.WaitAsync(() => app.IsShown("RdpEndedCause"), Short, "the card's cause line");
        StringAssert.StartsWith(app.Text("RdpEndedCause"), "connection refused by ", "the port check's result");
        Assert.IsFalse(app.Text("RdpEndedText").Contains("Make sure", StringComparison.Ordinal), "the advice after the list is cut");
        StringAssert.Contains(app.Text("RdpEndedText"), "3)", "the list stays");

        Rect window = app.Window.Current.BoundingRectangle;
        Rect status = Bounds(app, "StatusLine");
        Rect card = Bounds(app, "RdpEndedCard");
        Rect cause = Bounds(app, "RdpEndedCause");
        Rect text = Bounds(app, "RdpEndedText");
        Rect reconnect = Bounds(app, "RdpEndedReconnect");
        Rect edit = Bounds(app, "RdpEndedEdit");
        Assert.IsTrue(
            card.Left >= window.Left && card.Right <= window.Right && card.Top >= window.Top && card.Bottom <= status.Top,
            $"the card is inside the tab area: card {card}, window {window}, status line {status}");
        Assert.IsTrue(card.Contains(cause), $"the cause is inside the card: {cause} in {card}");
        Assert.IsTrue(card.Contains(text), $"the reason is inside the card: {text} in {card}");
        Assert.IsTrue(card.Contains(reconnect), $"Reconnect is inside the card: {reconnect} in {card}");
        Assert.IsTrue(card.Contains(edit), $"Edit session is inside the card: {edit} in {card}");
        Assert.IsFalse(reconnect.IntersectsWith(edit), $"the two buttons do not overlap: {reconnect} and {edit}");

        // Escape leaves the card; the status line's buttons stay.
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("RdpEndedCard"), Short, "Escape collapses the card");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the status-line Reconnect stays");

        // The same session opened again shows its own card.
        await app.OpenSavedAsync("asleep");
        await AppDriver.WaitAsync(() => app.IsShown("RdpEndedCard"), TimeSpan.FromSeconds(30), "the card after reopening");
    }

    private static async Task ChooseAsync(AppDriver app, string comboId, string item)
    {
        AutomationElement combo = app.Get(comboId);
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement? choice = null;
        await AppDriver.WaitAsync(
            () => (choice = combo.FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, item)))) is not null,
            Short,
            $"{item} in {comboId}");
        ((SelectionItemPattern)choice!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    internal static Rect Bounds(AppDriver app, string automationId)
    {
        Rect pixels = app.Get(automationId).Current.BoundingRectangle;
        Assert.IsFalse(pixels.IsEmpty, $"{automationId} has no bounds (not shown?)");
        return pixels;
    }

    /// <summary>Device pixels per layout unit (1.25 at 125 % scaling).</summary>
    internal static double Scale(AppDriver app) =>
        GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;

    internal static void AssertStartsAtValueEdge(AppDriver app, params string[] ids) =>
        AssertStartsAtValueEdgeIn(app, "ConnectDialog", ids);

    /// <summary>
    /// Every value of a dialog's form starts at that dialog's value edge. A
    /// distinct name, not an optional parameter: an optional one silently takes
    /// the first field's id as the dialog's (it did, and the form test went red).
    /// </summary>
    internal static void AssertStartsAtValueEdgeIn(AppDriver app, string dialogId, params string[] ids)
    {
        double edge = DialogValueEdgeX(app, dialogId);
        double tolerance = Scale(app);
        string[] off = [.. ids
            .Select(id => (id, left: Bounds(app, id).Left))
            .Where(item => Math.Abs(item.left - edge) > tolerance)
            .Select(item => $"{item.id} at {(item.left - edge) / Scale(app):0.#}")];
        Assert.AreEqual(0, off.Length, $"every value starts at the value edge; off by layout units: {string.Join(", ", off)}");
    }

    internal static void AssertSameWidth(AppDriver app, double width, params string[] ids)
    {
        double scale = Scale(app);
        string[] off = [.. ids
            .Select(id => (id, width: Bounds(app, id).Width / scale))
            .Where(item => Math.Abs(item.width - width) > 1)
            .Select(item => $"{item.id} {item.width:0.#}")];
        Assert.AreEqual(0, off.Length, $"the {width} class is {width} wide; not: {string.Join(", ", off)}");
    }

    /// <summary>
    /// Every label (a lowercase text starting in the label column) fits its
    /// column: set in <paramref name="font"/> at 13 px, its text and a 4-unit
    /// gap fit between the label's left and the value edge, and it does not
    /// run past the value edge. A TextBlock that overflows its width reports
    /// its text's full extent, so the second check sees an overflow directly.
    /// </summary>
    internal static void AssertLabelsNotClipped(AppDriver app, string font, string dialogId = "ConnectDialog", string firstField = "FormName", int minLabels = 10)
    {
        double edge = DialogValueEdgeX(app, dialogId);
        double scale = Scale(app);
        AutomationElement scroller = FormScroller(app, firstField);
        var typeface = new Typeface(new FontFamily(font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var clipped = new List<string>();
        var measured = new List<string>();
        foreach (AutomationElement text in scroller.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
        {
            Rect bounds = text.Current.BoundingRectangle;
            string words = text.Current.Name;
            if (bounds.IsEmpty || words.Length == 0 || bounds.Left >= edge - scale || !words.Any(char.IsLower) ||
                text.Current.AutomationId.Length > 0 ||
                TreeWalker.ControlViewWalker.GetParent(text)?.Current.ControlType == ControlType.Button)
            {
                // Not a label: a heading, the form's title (FormTitle), or a button's text.
                continue;
            }

            double column = (edge - bounds.Left) / scale;
            double natural = new FormattedText(words, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 13, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
            measured.Add($"{words}={natural:0.#}/{column:0.#}");
            if (natural + 4 > column || bounds.Right > edge + scale)
            {
                clipped.Add($"{words} ({natural:0.#} + 4 > {column:0.#}, or ends at {(bounds.Right - edge) / scale:0.#} past the edge)");
            }
        }

        Assert.IsTrue(measured.Count >= minLabels, $"the form's labels were measured: {string.Join(", ", measured)}");
        Assert.AreEqual(0, clipped.Count, $"no label is clipped: {string.Join(", ", clipped)}");
    }

    /// <summary>A dialog form's scroll area: the first ancestor of its first field that scrolls vertically.</summary>
    internal static AutomationElement FormScroller(AppDriver app, string firstField = "FormName")
    {
        // The field itself may be a combo with its own scroll provider: start above it.
        AutomationElement? current = TreeWalker.RawViewWalker.GetParent(app.Get(firstField));
        AutomationElement? notScrollable = null;
        while (current is not null)
        {
            if (current.GetCurrentPropertyValue(AutomationElement.IsScrollPatternAvailableProperty) is true)
            {
                if (((ScrollPattern)current.GetCurrentPattern(ScrollPattern.Pattern)).Current.VerticallyScrollable)
                {
                    return current;
                }

                // A page shorter than the dialog: the scroller is still the page's area.
                notScrollable ??= current;
            }

            current = TreeWalker.RawViewWalker.GetParent(current);
        }

        return notScrollable ?? throw new AssertFailedException("the form's scroll area was not found");
    }

    private Task<AppDriver> StartAsync() =>
        AppDriver.StartAsync(
            Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } exe
                ? exe
                : throw new InvalidOperationException("SSH_ACCEPTANCE_EXE is not set"),
            _directory,
            testName: TestContext.TestName);

    private static async Task EditWithAdvancedAsync(AppDriver app, string session)
    {
        app.Resize(1100, 900);
        await app.EditSavedAsync(session);
        await app.HideDrawerAsync();
        if (app.Find("JumpCombo") is null)
        {
            app.Invoke("AdvancedButton");
            await AppDriver.WaitAsync(() => app.Find("JumpCombo") is not null, Short, "the advanced options");
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
