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
    private const double Choice = 200;
    private const double Name = 336;
    private const double Line = 592;
    // The form's value column (UI redo design 2, revised 2026-12-01): the user
    // row is choice 200, 12, the inline "if empty" label (72 px at 13 px), the
    // gap and the if-empty choice 200; 500 leaves the gap room for a wider
    // interface font.
    private const double ValueColumn = 500;

    /// <summary>The dialog, as the app's FormMetrics.Width: 16 padding and a 1 px border each side, the 144 + 500 form grid and the scroll bar's gutter.</summary>
    private static double Dialog => 34 + 144 + ValueColumn + SystemParameters.VerticalScrollBarWidth;

    // A checkbox row is tighter than a field row (the user, 2026-11-30: the
    // four rdp boxes "close together", between the old 19 and a field row's 33).
    private const double CheckRow = 26;
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(10);

    /// <summary>The forwards line field's tooltip (stage 4, Task 1: it says what a line is).</summary>
    private const string ForwardLineTooltip =
        "a forward in OpenSSH's notation, as ssh -L, -R and -D take it: L 8080:host:80 (a port here to the server side), R 9000:localhost:22 (a port on the server to this side), D 1080 (a SOCKS proxy here); [bind:] first listens elsewhere than 127.0.0.1";

    /// <summary>The note under the forwards line field.</summary>
    private const string ForwardLineNote = "OpenSSH notation: L 8080:host:80 · R 9000:localhost:22 · D 1080";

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
        catch (IOException)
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
        app.ResizeWhileModal(1000, 600);
        await AppDriver.WaitAsync(
            () => Math.Abs(app.Window.Current.BoundingRectangle.Width - 1000) <= 2,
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

    [TestMethod]
    public async Task The_form_lists_its_forwards()
    {
        await using AppDriver app = await StartAsync();
        await EditWithAdvancedAsync(app, "WinCI-PF");

        AutomationElement[] rows = [];
        await AppDriver.WaitAsync(
            () => (rows = app.FormForwardRows()).Length == 2,
            Short,
            "the form's two forwards");
        Assert.AreEqual("L 4096:127.0.0.1:4096", rows[0].Current.Name, "the first row is named by its line");
        Assert.AreEqual("R 0.0.0.0:9000:127.0.0.1:22", rows[1].Current.Name, "the second row is named by its line");
        Assert.AreEqual(
            "localhost:4096 here → 127.0.0.1:4096 on BUILD_VM_HOST",
            RowText(rows[0], 0),
            "the first row's sentence");
        Assert.AreEqual("L 4096:127.0.0.1:4096", RowText(rows[0], 1), "the first row's OpenSSH line");
        Assert.AreEqual(
            "port 9000 on BUILD_VM_HOST, open to its network → 127.0.0.1:22 here",
            RowText(rows[1], 0),
            "the second row's sentence");
        Assert.AreEqual(
            "exposed beyond this machine: R 0.0.0.0:9000",
            app.Text("ForwardsExposure"),
            "the exposure warning");

        // Edit opens the dialog filled in and adds no tab.
        Assert.AreEqual("CI / WinCI-PF", app.Text("ConnectDialogTitle"), "the dialog's title");
        Assert.AreEqual("test", app.Value("UserField"), "the session's user");
        Assert.AreEqual(0, app.Pills().Length, "Edit adds no tab");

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
    }

    /// <summary>One of a row's two text lines, 0 the sentence and 1 the OpenSSH line.</summary>
    private static string RowText(AutomationElement row, int index) =>
        row.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .ElementAt(index)
            .Current.Name;

    [TestMethod]
    public async Task Edit_forwards_opens_the_editor_in_the_dialog()
    {
        await using AppDriver app = await StartAsync();
        await EditWithAdvancedAsync(app, "WinCI-PF");
        app.Invoke("EditForwardsButton");

        await AppDriver.WaitAsync(
            () => app.Text("ConnectDialogTitle") == "forwards · CI / WinCI-PF",
            Short,
            "the editor's title");
        Assert.AreEqual(1, app.ConnectDialogCount(), "the editor is the dialog, not a second window");
        AutomationElement[] rows = [];
        await AppDriver.WaitAsync(() => (rows = app.CardRows()).Length == 2, Short, "the card's two rows");
        Assert.AreEqual("L 4096:127.0.0.1:4096", rows[0].Current.Name, "the first row's line");
        Assert.AreEqual("R 0.0.0.0:9000:127.0.0.1:22", rows[1].Current.Name, "the second row's line");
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
    }

    [TestMethod]
    public async Task The_forwards_editor_lines_up()
    {
        await using AppDriver app = await StartAsync();
        await EditWithAdvancedAsync(app, "WinCI-PF");
        app.Invoke("EditForwardsButton");
        await AppDriver.WaitAsync(() => app.Find("ForwardRows") is not null, Short, "the editor");

        AutomationElement[] rows = [];
        await AppDriver.WaitAsync(() => (rows = app.CardRows()).Length == 2, Short, "the card's two rows");
        Rect list = Bounds(app, "ForwardRows");
        double scale = Scale(app);
        foreach (AutomationElement row in rows)
        {
            AutomationElement remove = row.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ForwardRemove"))
                ?? throw new AssertFailedException("a row has no Remove button");
            Rect bounds = remove.Current.BoundingRectangle;
            Assert.IsTrue(
                bounds.Left >= list.Left - scale && bounds.Right <= list.Right + scale &&
                bounds.Top >= list.Top - scale && bounds.Bottom <= list.Bottom + scale,
                $"Remove at {bounds} lies inside the list at {list}");
        }

        ScrollPattern scroll = ScrollOf(app, "ForwardRows");
        Assert.IsFalse(scroll.Current.HorizontallyScrollable, "ForwardRows does not scroll sideways");

        Rect line = Bounds(app, "ForwardLineField");
        AutomationElement dialog = app.Get("ConnectDialog");
        foreach (string label in new[] { "direction", "port", "or a line" })
        {
            AutomationElement text = dialog.FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                    new PropertyCondition(AutomationElement.NameProperty, label)))
                ?? throw new AssertFailedException($"the {label} label is shown");
            Rect bounds = text.Current.BoundingRectangle;
            Assert.IsTrue(
                bounds.Right <= line.Left + scale,
                $"the {label} label fits its column: it ends {(bounds.Right - line.Left) / scale:0.#} past the value edge");
        }

        Assert.AreEqual(line.Right, Bounds(app, "ForwardTargetField").Right, scale, "the target and the line end at the value edge");

        // The dialog's title names the page: the editor has no heading or card of its own (Task 1).
        Assert.IsFalse(app.IsShown("ForwardsTitle"), "the dialog's title names the page; no heading");

        // The editor's grid is the form's: its label column starts at the dialog's value edge.
        double edge = DialogValueEdgeX(app, "ConnectDialog");
        Assert.AreEqual(edge, line.Left, scale, "the editor's value edge is the form's");

        // The direction choice says which side in the choice width (Task 1's shorter wording).
        string[] directions = await ComboItemsAsync(app, "ForwardKindCombo");
        var typeface = new Typeface(new FontFamily("Cascadia Mono"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double comboWidth = Bounds(app, "ForwardKindCombo").Width / scale;
        foreach (string direction in directions)
        {
            double natural = new FormattedText(direction, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 13, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
            Assert.IsTrue(
                natural + 30 <= comboWidth,
                $"{direction} fits the direction choice: {natural:0.#} + 30 > {comboWidth:0.#}");
        }

        // The line field says what a line is, and the note under it spells the notation out.
        Assert.AreEqual(
            ForwardLineTooltip,
            app.Get("ForwardLineField").Current.HelpText,
            "the line field says what a line is");
        Assert.AreEqual(ForwardLineNote, app.Text("ForwardLineNote"), "the note under the line");
        Rect note = Bounds(app, "ForwardLineNote");
        Assert.AreEqual(edge, note.Left, scale, "the note starts at the editor's value edge");
        Assert.IsTrue(note.Top >= line.Bottom, $"the note is under the line field: {note.Top:0} above {line.Bottom:0}");
    }

    /// <summary>
    /// A dialog's value edge: its 1 px border, its 16 px content margin and the
    /// 144 label column. Settings adds its 152 px category list and 12 px gap.
    /// </summary>
    internal static double DialogValueEdgeX(AppDriver app, string dialogId) =>
        Bounds(app, dialogId).Left + ((1 + 16 + 144) * Scale(app))
        + (dialogId == "SettingsDialog" ? 164 * Scale(app) : 0);

    /// <summary>Whether a list item is the selected one (the settings categories).</summary>
    private static bool IsSelectedItem(AppDriver app, string automationId) =>
        ((SelectionItemPattern)app.Get(automationId).GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;

    /// <summary>A combo's item names, read by expanding it with its own arrow.</summary>
    private static async Task<string[]> ComboItemsAsync(AppDriver app, string comboId)
    {
        AutomationElement combo = app.Get(comboId);
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement[] items = [];
        await AppDriver.WaitAsync(
            () => (items = [.. combo.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                .Cast<AutomationElement>()]).Length > 0,
            Short,
            $"{comboId}'s items");
        expand.Collapse();
        return [.. items.Select(item => item.Current.Name)];
    }

    /// <summary>The element of a list that scrolls, either the list itself or the scroller inside it.</summary>
    private static ScrollPattern ScrollOf(AppDriver app, string automationId)
    {
        AutomationElement element = app.Get(automationId);
        if (element.TryGetCurrentPattern(ScrollPattern.Pattern, out object? own))
        {
            return (ScrollPattern)own;
        }

        AutomationElement host = element.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.IsScrollPatternAvailableProperty, true))
            ?? throw new AssertFailedException($"{automationId} has no scroller");
        return (ScrollPattern)host.GetCurrentPattern(ScrollPattern.Pattern);
    }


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
            if (app.Find(id) is not { } field)
            {
                continue; // where shown
            }

            Rect bounds = field.Current.BoundingRectangle;
            Assert.IsFalse(bounds.IsEmpty, $"{id} has bounds");
            Assert.IsTrue(bounds.Right <= barLeft, $"{id} ends left of the scroll bar: {bounds.Right:0} past {barLeft:0}");
        }
    }

    [TestMethod]
    public async Task The_forwards_editor_keeps_its_buttons_at_the_smallest_window()
    {
        await using AppDriver app = await StartAsync();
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
        var scroll = (ScrollPattern)card.GetCurrentPattern(ScrollPattern.Pattern);
        Assert.IsTrue(scroll.Current.VerticallyScrollable, "the editor scrolls at the smallest window");
        scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
        await AppDriver.WaitAsync(() => app.Find("ForwardDone") is { } done && !done.Current.IsOffscreen, Short, "Done in view");
        app.Invoke("ForwardDone");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardRows"), Short, "Done goes back to the form");
        Assert.AreEqual(6, app.FormForwardRows().Length, "the working list came back");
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

        // A click on the disabled main window must not reach it, so the modal stays.
        var window = new IntPtr(app.Window.Current.NativeWindowHandle);
        await AppDriver.PostClickAsync(window, app.Get("TabStrip"));
        await Task.Delay(1000); // the negative window: a press must not close a modal
        Assert.IsTrue(app.IsShown("SettingsCard"), "a click in the main window leaves Settings open");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_settings_form_lines_up()
    {
        await using AppDriver app = await StartAsync();
        await app.OpenSettingsAsync();
        double scale = Scale(app);
        Assert.AreEqual(152, Bounds(app, "SettingsCategories").Width / scale, 1, "the category list is 152 wide");

        Rect dialog = app.Get("SettingsDialog").Current.BoundingRectangle;
        double listTop = Bounds(app, "SettingsCategories").Top;
        void AssertSameDialog(string page)
        {
            Rect now = app.Get("SettingsDialog").Current.BoundingRectangle;
            Assert.AreEqual(dialog.Top, now.Top, 1, $"the dialog does not move on {page}");
            Assert.AreEqual(dialog.Height, now.Height, 1, $"the dialog keeps its height on {page}");
            Assert.AreEqual(listTop, Bounds(app, "SettingsCategories").Top, 1, $"the list does not move on {page}");
        }

        // Appearance
        await AppDriver.WaitAsync(() => app.IsShown("InterfaceFontCombo"), Short, "the Appearance page");
        AssertSameDialog("Appearance");
        AssertStartsAtValueEdgeIn(
            app,
            "SettingsDialog",
            "InterfaceFontCombo", "TerminalFontCombo", "TabTitleCombo", "ColorSchemeCombo", "TabFontCombo");
        AssertSameWidth(app, Name, "InterfaceFontCombo");
        AssertSameWidth(app, Choice, "TabTitleCombo", "ColorSchemeCombo");
        AssertSameWidth(app, Number, "TerminalFontSizeField");

        double right = DialogValueEdgeX(app, "SettingsDialog") + (ValueColumn * scale);
        Assert.AreEqual(DialogValueEdgeX(app, "SettingsDialog"), Bounds(app, "ColorSchemeSwatches").Left, scale, "the colours strip starts at the value edge");
        Assert.IsTrue(Bounds(app, "ColorSchemeSwatches").Right <= right, "the colours strip ends inside the value column");
        Assert.AreEqual(right, Bounds(app, "TerminalFontSizeField").Right, scale, "TerminalFontSizeField ends at the value edge");
        Assert.AreEqual(right, Bounds(app, "TabFontWidthCombo").Right, scale, "TabFontWidthCombo ends at the value edge");
        AssertLabelsNotClipped(app, "Cascadia Mono", "SettingsDialog", "InterfaceFontCombo", minLabels: 7);

        // Terminal
        app.Invoke("SettingsPageTerminal");
        await AppDriver.WaitAsync(() => app.IsShown("BellCombo"), Short, "the Terminal page");
        AssertSameDialog("Terminal");
        AssertStartsAtValueEdgeIn(
            app,
            "SettingsDialog",
            "BellCombo", "BellToneField", "BellLengthField", "WordDelimitersField", "ClickDriftField", "RightClickPastesCheck",
            "EditMultiLinePasteCheck", "ServerSetsClipboardCheck", "ScrollbackLinesField", "ScrollToBottomOnInputCheck",
            "LogFolderField", "LogKeepDaysField", "LogTimestampsCheck");
        AssertSameWidth(app, Choice, "BellCombo");
        AssertSameWidth(app, Number, "ClickDriftField", "ScrollbackLinesField", "BellToneField", "BellLengthField");
        AssertSameWidth(app, ValueColumn, "LogFolderField");
        Assert.AreEqual(right, Bounds(app, "DefaultDelimitersButton").Right, scale, "DefaultDelimitersButton ends at the value edge");
        Rect toneField = Bounds(app, "BellToneField");
        Rect lengthField = Bounds(app, "BellLengthField");
        Rect toneHint = Bounds(app, "BellToneHint");
        Rect play = Bounds(app, "PlayBellToneButton");
        Assert.IsTrue(play.Left - toneHint.Right >= 8 * scale, $"Play sits 8 px right of the Hz hint: {play} after {toneHint}");
        Assert.IsTrue(play.Right <= right, $"Play ends inside the value column: {play} in {right}");
        Assert.IsTrue(lengthField.Top >= toneField.Bottom, $"the length sits below the tone: {lengthField} vs {toneField}");
        Assert.AreEqual((toneField.Top + toneField.Bottom) / 2, (play.Top + play.Bottom) / 2, scale, $"Play is centred on the tone field: {play} on {toneField}");
        Assert.AreEqual(
            Bounds(app, "ClickDriftField").Top - Bounds(app, "WordDelimitersField").Top,
            lengthField.Top - toneField.Top,
            scale,
            "the tone row is as tall as the other one-line rows");
        Assert.AreEqual(
            CheckRow * scale,
            Bounds(app, "EditMultiLinePasteCheck").Top - Bounds(app, "RightClickPastesCheck").Top,
            scale,
            "the two copy checkboxes are a checkbox row apart");
        Assert.AreEqual(
            CheckRow * scale,
            Bounds(app, "ServerSetsClipboardCheck").Top - Bounds(app, "EditMultiLinePasteCheck").Top,
            scale,
            "the clipboard checkbox is a checkbox row below the paste one");
        Assert.AreEqual(
            CheckRow * scale,
            Bounds(app, "LogKeepDaysField").Top - Bounds(app, "LogTimestampsCheck").Top,
            scale,
            "keep logs is a row below the timestamps checkbox");
        AssertLabelsNotClipped(app, "Cascadia Mono", "SettingsDialog", "WordDelimitersField", minLabels: 6);

        // Connections
        app.Invoke("SettingsPageConnections");
        await AppDriver.WaitAsync(() => app.IsShown("KeepAliveDefaultField"), Short, "the Connections page");
        AssertSameDialog("Connections");
        AssertStartsAtValueEdgeIn(
            app,
            "SettingsDialog",
            "KeepAliveDefaultField", "CompressionDefaultCombo", "WakeProgramField", "AgentForwardingCheck");
        AssertSameWidth(app, Number, "KeepAliveDefaultField");
        Assert.AreEqual(right, Bounds(app, "BrowseWakeProgramButton").Right, scale, "BrowseWakeProgramButton ends at the value edge");
        AssertLabelsNotClipped(app, "Cascadia Mono", "SettingsDialog", "KeepAliveDefaultField", minLabels: 3);

        // Files
        app.Invoke("SettingsPageFiles");
        await AppDriver.WaitAsync(() => app.IsShown("EditorField"), Short, "the Files page");
        AssertSameDialog("Files");
        AssertStartsAtValueEdgeIn(app, "SettingsDialog", "EditorField", "ViewerField");
        Assert.AreEqual(right, Bounds(app, "BrowseEditorButton").Right, scale, "BrowseEditorButton ends at the value edge");
        Assert.AreEqual(right, Bounds(app, "BrowseViewerButton").Right, scale, "BrowseViewerButton ends at the value edge");
        Assert.AreEqual(Bounds(app, "BrowseEditorButton").Left, Bounds(app, "BrowseViewerButton").Left, scale, "the two Browse buttons line up");
        Assert.IsTrue(Bounds(app, "ViewerField").Top > Bounds(app, "EditorField").Bottom, "viewer is the row below editor");
        AssertLabelsNotClipped(app, "Cascadia Mono", "SettingsDialog", "EditorField", minLabels: 1);

        // The keyboard skips a page that is not shown: Tab from the last field
        // goes to its button, then to the footer, never into a hidden page.
        app.Get("EditorField").SetFocus();
        await app.ChordAsync(0x09);
        await app.WaitFocusAsync("BrowseEditorButton", "Tab from the editor goes to its Browse button");
        await app.ChordAsync(0x09);
        await app.WaitFocusAsync("ViewerField", "Tab from the editor's Browse goes to the viewer");
        await app.ChordAsync(0x09);
        await app.WaitFocusAsync("BrowseViewerButton", "Tab from the viewer goes to its Browse button");
        await app.ChordAsync(0x09);
        await AppDriver.WaitAsync(
            () => app.Find("DefaultsSettingsButton")?.Current.HasKeyboardFocus == true ||
                app.Find("CancelSettingsButton")?.Current.HasKeyboardFocus == true ||
                app.Find("ApplySettingsButton")?.Current.HasKeyboardFocus == true ||
                app.Find("OkSettingsButton")?.Current.HasKeyboardFocus == true,
            Short,
            "Tab from Browse goes to the footer");

        // Startup
        app.Invoke("SettingsPageStartup");
        await AppDriver.WaitAsync(() => app.IsShown("StartupList"), Short, "the Startup page");
        AssertSameDialog("Startup");
        AssertStartsAtValueEdgeIn(app, "SettingsDialog", "StartupList", "StartupAddCombo", "ReopenTabsCheck");
        Assert.AreEqual(ValueColumn, Bounds(app, "StartupList").Width / scale, 1, "the list is the value column wide");
        Assert.AreEqual(right, Bounds(app, "StartupAddButton").Right, scale, "StartupAddButton ends at the value edge");
        Assert.AreEqual(
            DialogValueEdgeX(app, "SettingsDialog"),
            Bounds(app, "StartupUpButton").Left,
            scale,
            "the order buttons start at the value edge");
        Assert.AreEqual(Bounds(app, "StartupUpButton").Top, Bounds(app, "StartupDownButton").Top, scale, "Up and Down share a top");
        Assert.AreEqual(Bounds(app, "StartupUpButton").Top, Bounds(app, "StartupRemoveButton").Top, scale, "Up and Remove share a top");
        AssertLabelsNotClipped(app, "Cascadia Mono", "SettingsDialog", "StartupList", minLabels: 2);

        // Keyboard: as tall as the other pages, its list scrolling inside it,
        // on the form grid: top, middle and bottom of the list, every label in
        // the label column and whole, every key box across the value column.
        app.Invoke("SettingsPageKeyboard");
        await AppDriver.WaitAsync(() => app.IsShown("Key_sessions"), Short, "the Keyboard page");
        AssertSameDialog("Keyboard");
        Assert.IsTrue(app.IsShown("KeysPutBackButton"), "Put back every key shows below the list");
        AutomationElement keys = app.Get("KeyboardScroll");
        var scroll = (ScrollPattern)keys.GetCurrentPattern(ScrollPattern.Pattern);
        Assert.IsTrue(scroll.Current.VerticallyScrollable, "the key list scrolls");
        double edge = DialogValueEdgeX(app, "SettingsDialog");
        AssertStartsAtValueEdgeIn(app, "SettingsDialog", "Key_sessions", "KeysPutBackButton");
        Assert.AreEqual(right, Bounds(app, "Key_sessions").Right, scale, "a key box ends at the value column's end, as the other pages' values");
        var typeface = new Typeface(new FontFamily("Cascadia Mono"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var rowsSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (double percent in new[] { 0.0, 50.0, 100.0 })
        {
            scroll.SetScrollPercent(ScrollPattern.NoScroll, percent);
            await Task.Delay(200);
            Rect list = keys.Current.BoundingRectangle;
            AutomationElement[] shown =
            [
                .. keys.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition).Cast<AutomationElement>()
                    .Where(element => !element.Current.BoundingRectangle.IsEmpty && list.Contains(element.Current.BoundingRectangle)),
            ];
            AutomationElement[] fields = [.. shown.Where(element => element.Current.AutomationId.StartsWith("Key_", StringComparison.Ordinal))];
            foreach (AutomationElement field in fields)
            {
                Rect box = field.Current.BoundingRectangle;
                rowsSeen.Add(field.Current.AutomationId);
                Assert.AreEqual(edge, box.Left, scale, $"{field.Current.AutomationId} starts at the value edge");
                Assert.AreEqual(right, box.Right, scale, $"{field.Current.AutomationId} ends at the value column's end");
                AutomationElement? label = shown.FirstOrDefault(text =>
                    text.Current.ControlType == ControlType.Text && text.Current.AutomationId.Length == 0 &&
                    text.Current.BoundingRectangle.Right <= box.Left &&
                    Math.Abs(((text.Current.BoundingRectangle.Top + text.Current.BoundingRectangle.Bottom) / 2) - ((box.Top + box.Bottom) / 2)) < box.Height / 2);
                Assert.IsNotNull(label, $"{field.Current.AutomationId} has its label beside it");
                Rect words = label.Current.BoundingRectangle;
                Assert.AreEqual(edge - (144 * scale), words.Left, scale, $"{label.Current.Name} starts where the other pages' labels start");
                double natural = new FormattedText(label.Current.Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 13, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
                Assert.IsTrue(words.Left + ((natural + 4) * scale) <= box.Left - (14 * scale), $"{label.Current.Name} is whole, clear of the mark: {words} vs {box}");
            }
        }

        Assert.IsTrue(rowsSeen.Contains("Key_sessions") && rowsSeen.Contains("Key_pasteBoxPaste") && rowsSeen.Count >= 20, $"the rows were measured: {string.Join(", ", rowsSeen)}");

        // Commands: the seventh page, a box down the value column, the dialog
        // unchanged in size.
        app.Invoke("SettingsPageCommands");
        await AppDriver.WaitAsync(() => app.IsShown("SettingsCommands"), Short, "the Commands page");
        AssertSameDialog("Commands");
        Rect commands = Bounds(app, "SettingsCommands");
        Assert.AreEqual(DialogValueEdgeX(app, "SettingsDialog"), commands.Left, scale, "commands start at the value edge");
        Assert.AreEqual(right, commands.Right, scale, "commands end at the value column's edge");
        Assert.IsTrue(commands.Height >= 200 * scale, $"commands fill the page: {commands}");
        Assert.IsTrue(Bounds(app, "FormScroll").Contains(commands), "commands are inside the settings form");

        // What the box is for is said above it, in the value column.
        Rect note = Bounds(app, "SettingsCommandsNote");
        Assert.IsTrue(note.Bottom <= commands.Top + 1, $"the note is above the box: {note} then {commands}");
        Assert.IsTrue(Bounds(app, "FormScroll").Contains(note), "the note is inside the settings form");
        string noteText = string.Join(" ", app.Get("SettingsCommandsNote")
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>().Select(text => text.Current.Name));
        StringAssert.Contains(noteText, "Send Command", "the note says where the commands go");
        StringAssert.Contains(noteText, "disk = df -h", "the note has an example");
        foreach (AutomationElement line in app.Get("SettingsCommandsNote").FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
        {
            Rect lineRect = line.Current.BoundingRectangle;
            Assert.IsTrue(lineRect.Left >= commands.Left - 1 && lineRect.Right <= commands.Right + 1, $"a note line stays in the value column: {line.Current.Name} at {lineRect}");
        }

        // Text typed into the box starts at its top, not in its middle.
        app.SetValue("SettingsCommands", "disk = df -h");
        Rect firstLine = ((TextPattern)app.Get("SettingsCommands").GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetBoundingRectangles()[0];
        Assert.IsTrue(firstLine.Top - commands.Top < 16 * scale, $"the first line is at the top of the box: {firstLine} in {commands}");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_drawer_lines_up()
    {
        await using AppDriver app = await StartAsync();

        // A form field's height, measured on the connection form.
        await app.OpenNewConnectionAsync();
        await AppDriver.WaitAsync(() => app.Find("TargetField") is not null, Short, "the connection form");
        double field = Bounds(app, "TargetField").Height;
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closed");

        string coloured = Catalogue.SessionsJson().Replace("\"name\":\"pi5.local\"", "\"name\":\"pi5.local\",\"colour\":\"red\"", StringComparison.Ordinal);
        File.WriteAllText(app.SessionsPath, coloured);
        await app.ShowDrawerAsync();
        await app.OpenContextMenuAsync(app.DrawerFolderRow("home")!);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Colour", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("blue", Short));
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("home")!.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderColour")) is not null, Short, "the folder's colour");
        double scale = Scale(app);
        Rect drawer = Bounds(app, "SessionDrawer");
        Rect NameBounds(string name) => app.DrawerSessionRow(name)!
            .FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                    new PropertyCondition(AutomationElement.NameProperty, name)))!
            .Current.BoundingRectangle;
        AutomationElement colouredRow = app.DrawerSessionRow("pi5.local")!;
        AutomationElement stripe = colouredRow.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerRowColour"))!;
        Assert.IsNotNull(stripe, "the coloured row has a stripe");
        Rect stripeBounds = stripe.Current.BoundingRectangle;
        Assert.AreEqual(2 * scale, stripeBounds.Width, 1, "the stripe is 2 wide");
        Assert.AreEqual(14 * scale, stripeBounds.Height, 1, "the stripe is 14 high");
        Assert.IsTrue(colouredRow.Current.BoundingRectangle.Contains(stripeBounds), "the stripe is inside its row");
        Assert.IsTrue(stripeBounds.Left > NameBounds("pi5.local").Left, "the stripe is right of the name");
        Assert.AreEqual(NameBounds("pi5.local").Left, NameBounds("home.host.test ++ home-PC (office)").Left, 1, "coloured and plain names share a left edge");
        AutomationElement folderRow = app.DrawerFolderRow("home")!;
        AutomationElement folderStripe = folderRow.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderColour"))!;
        Assert.IsNotNull(folderStripe, "the folder row has its colour");
        Rect folderStripeBounds = folderStripe.Current.BoundingRectangle;
        Assert.AreEqual(2 * scale, folderStripeBounds.Width, 1, "the folder stripe is 2 wide");
        Assert.AreEqual(14 * scale, folderStripeBounds.Height, 1, "the folder stripe is 14 high");
        Assert.IsTrue(folderRow.Current.BoundingRectangle.Contains(folderStripeBounds), "the folder stripe is inside its row");
        Assert.AreEqual("blue", folderStripe.Current.Name, "the folder stripe is blue");
        Assert.IsTrue(folderStripeBounds.Left > folderRow.Current.BoundingRectangle.Left + (20 * scale), "the folder stripe is right of the folder name");
        double CountLeft(AutomationElement row) => row.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Where(item => item.Current.Name.Length > 0 && char.IsDigit(item.Current.Name[0]))
            .Select(item => item.Current.BoundingRectangle.Left)
            .DefaultIfEmpty(double.MaxValue)
            .Min();
        Assert.IsTrue(folderStripeBounds.Right <= CountLeft(folderRow) + 1, "the folder stripe is left of the count");
        AutomationElement plainFolder = app.DrawerFolderRow("work")!;
        double ColouredCountRight() => folderRow.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Where(item => item.Current.Name.Length > 0 && char.IsDigit(item.Current.Name[0]))
            .Select(item => item.Current.BoundingRectangle.Right)
            .DefaultIfEmpty(0)
            .Max();
        double PlainCountRight() => plainFolder.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Where(item => item.Current.Name.Length > 0 && char.IsDigit(item.Current.Name[0]))
            .Select(item => item.Current.BoundingRectangle.Right)
            .DefaultIfEmpty(0)
            .Max();
        Assert.AreEqual(PlainCountRight(), ColouredCountRight(), 1, "the count keeps its right edge");
        Assert.AreEqual(field, Bounds(app, "DrawerFilter").Height, scale, "the filter is a form field's height");

        string[] buttons = ["DrawerNewSession", "DrawerNewFolder", "DrawerImport", "DrawerExport", "DrawerSettings"];
        double height = Bounds(app, "DrawerNewSession").Height;
        foreach (string id in buttons)
        {
            Assert.AreEqual(height, Bounds(app, id).Height, scale, $"{id} is a footer button's height");
        }

        Assert.AreEqual(Bounds(app, "DrawerNewSession").Top, Bounds(app, "DrawerNewFolder").Top, scale, "New Session and New Folder share a top");
        Assert.AreEqual(Bounds(app, "DrawerImport").Top, Bounds(app, "DrawerExport").Top, scale, "Import… and Export… share a top");
        Assert.AreEqual(Bounds(app, "DrawerExport").Top, Bounds(app, "DrawerSettings").Top, scale, "Export… and ⚙ share a top");
        Assert.AreEqual(
            6 * scale,
            Bounds(app, "DrawerImport").Top - Bounds(app, "DrawerNewSession").Bottom,
            scale,
            "the second footer row is 6 below the first");
        Assert.AreEqual(drawer.Left + (14 * scale), Bounds(app, "DrawerNewSession").Left, scale, "New Session sits 14 from the drawer's left");
        Assert.AreEqual(drawer.Right - ((1 + 14) * scale), Bounds(app, "DrawerSettings").Right, scale, "⚙ sits 14 from the drawer's border");
        foreach (string id in buttons)
        {
            Rect bounds = Bounds(app, id);
            Assert.IsTrue(drawer.Contains(bounds), $"{id} at {bounds} lies inside the drawer {drawer}");
        }
    }

    [TestMethod]
    public async Task Import_and_export_line_up()
    {
        await using AppDriver app = await StartAsync();
        double scale = Scale(app);

        await app.OpenImportAsync();
        double importEdge = DialogValueEdgeX(app, "ImportSheet");
        AssertHeaderHasNoBrightHandle(app, "ImportList", "import");
        Assert.AreEqual(importEdge, Bounds(app, "ImportSourceCombo").Left, scale, "the import source starts at the value edge");
        Assert.AreEqual(importEdge, Bounds(app, "ImportFolderField").Left, scale, "the import folder starts at the value edge");
        Assert.AreEqual(Name, Bounds(app, "ImportSourceCombo").Width / scale, 1, "the source is a name field");
        Assert.AreEqual(Choice, Bounds(app, "ImportFolderField").Width / scale, 1, "the folder is the form's folder class");
        app.Invoke("ImportCancelButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ImportSheet"), Short, "the import sheet closed");

        await app.OpenExportAsync();
        double exportEdge = DialogValueEdgeX(app, "ExportSheet");
        AssertHeaderHasNoBrightHandle(app, "ExportList", "export");
        AssertPasswordsLabel(app, "ExportSheet", "ExportPasswordsCheck", "export");
        Assert.AreEqual(exportEdge, Bounds(app, "ExportPasswordsCheck").Left, scale, "the export passwords box starts at the value edge");
        Assert.AreEqual(exportEdge, Bounds(app, "ExportNote").Left, scale, "the export note starts at the value edge");
        Toggle(app, "ExportPasswordsCheck");
        await AppDriver.WaitAsync(() => app.IsShown("ExportPassphraseField"), Short, "the passphrase fields");
        Assert.AreEqual(exportEdge, Bounds(app, "ExportPassphraseField").Left, scale, "the passphrase starts at the value edge");
        Assert.AreEqual(Choice, Bounds(app, "ExportPassphraseField").Width / scale, 1, "the passphrase is a choice field");
        Assert.AreEqual(Choice, Bounds(app, "ExportPassphraseAgainField").Width / scale, 1, "the repeat is a choice field");
        Toggle(app, "ExportPasswordsCheck");
    }

    /// <summary>
    /// The table's header strip has no bright pixel: a stock Thumb gripper
    /// paints a white block at every column edge. The brightest thing a header
    /// draws is its Dim text (#8A93A3), so 0xB0 leaves room for anti-aliasing
    /// and none for white.
    /// </summary>
    private static void AssertHeaderHasNoBrightHandle(AppDriver app, string listId, string sheet)
    {
        BitmapSource shot = Catalogue.CaptureWindow(app);
        AutomationElement list = app.Get(listId);
        Rect strip = Rect.Empty;
        foreach (AutomationElement header in list.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.HeaderItem)))
        {
            Rect bounds = header.Current.BoundingRectangle;
            strip = strip.IsEmpty ? bounds : Rect.Union(strip, bounds);
        }

        Assert.IsFalse(strip.IsEmpty, $"the {sheet} table has header items");
        Rect window = app.Window.Current.BoundingRectangle;
        int left = (int)Math.Floor(strip.Left - window.Left);
        int top = (int)Math.Floor(strip.Top - window.Top);
        int right = (int)Math.Ceiling(strip.Right - window.Left);
        int bottom = (int)Math.Ceiling(strip.Bottom - window.Top);
        Assert.IsTrue(
            left >= 0 && top >= 0 && right <= shot.PixelWidth && bottom <= shot.PixelHeight,
            $"the {sheet} table's header lies in the capture: {strip} in {window}");

        int stride = shot.PixelWidth * 4;
        byte[] pixels = new byte[stride * shot.PixelHeight];
        shot.CopyPixels(pixels, stride, 0);
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                int at = (y * stride) + (x * 4);
                if (pixels[at] > 0xB0 || pixels[at + 1] > 0xB0 || pixels[at + 2] > 0xB0)
                {
                    Assert.Fail(
                        $"the {sheet} table's header has no bright handle: {x},{y} is #{pixels[at + 2]:X2}{pixels[at + 1]:X2}{pixels[at]:X2}");
                }
            }
        }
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

    [TestMethod]
    public async Task The_bars_are_slim()
    {
        // The header, in the empty state.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), """{"version":4,"folders":[],"sessions":[]}""");
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.IsShown("EmptyState"), Short, "the empty state");
            Assert.AreEqual("GLPi", app.Window.Current.Name, "the window's name");
            double scale = Scale(app);
            Rect maximize = Bounds(app, "MaximizeButton");
            Assert.AreEqual(40, maximize.Height / scale, 1, "the header is 40, Windows Terminal's tab strip");
            foreach (string id in new[] { "DrawerButton", "NewTabButton", "TabMenuButton" })
            {
                // The app's icon is centred in the header; ▾ and + (as Windows
                // Terminal's ∨ and +) are the tabs' height on the header's bottom
                // edge, so their glyphs line up with the tab titles.
                Rect bounds = Bounds(app, id);
                Assert.AreEqual(32, bounds.Height / scale, 1, $"{id} is as high as a tab: {bounds.Height / scale:0.#}");
                if (id == "DrawerButton")
                {
                    Assert.AreEqual(maximize.Top + (maximize.Height / 2), bounds.Top + (bounds.Height / 2), scale, "the icon is centred in the header");
                }
                else
                {
                    Assert.AreEqual(maximize.Bottom, bounds.Bottom, scale, $"{id} stands on the header's bottom edge: {bounds} in {maximize}");
                }

                // The user's look at the 32 header: 30 px pills touched its top. Above
                // the button, at least 2 px of air; below, it stands on the edge.
                Assert.IsTrue(
                    bounds.Top >= maximize.Top + (2 * scale),
                    $"{id} has air above it in the header: {bounds} in {maximize}");
            }

            Rect window = app.Window.Current.BoundingRectangle;
            Assert.IsTrue(Bounds(app, "NewTabButton").Top >= window.Top + (2 * scale), "the + is below the window's top edge");
        }

        // The status line, on an ended tab (the catalogue's 14-ended-tab shot).
        await using (AppDriver app = await AppDriver.StartAsync(
            Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE")!,
            _directory,
            args: ["sshtest@127.0.0.1:1"],
            testName: TestContext.TestName))
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.IsShown("StatusReconnect"), Short, "the ended tab");
            double scale = Scale(app);
            // The tab, shaped like Windows Terminal's: 32 high on the header's
            // bottom edge (the title's 12 px font is checked by eye).
            Rect header = Bounds(app, "MaximizeButton");
            Rect tab = app.Pills()[0].Current.BoundingRectangle;
            Assert.AreEqual(32, tab.Height / scale, 1, $"the tab is 32 high: {tab.Height / scale:0.#}");
            Assert.AreEqual(header.Bottom, tab.Bottom, scale, $"the tab stands on the header's bottom edge: {tab} in {header}");

            // The order the user asked for: the app's icon, the tabs close beside
            // it, then + and the tab menu; no scroll arrows for one tab.
            Rect window = app.Window.Current.BoundingRectangle;
            Rect brand = Bounds(app, "DrawerButton");
            Rect plus = Bounds(app, "NewTabButton");
            Rect tabMenu = Bounds(app, "TabMenuButton");
            Rect minimize = Bounds(app, "MinimizeButton");
            Assert.IsTrue((tab.Left - brand.Right) / scale <= 14, $"the first tab sits close to the app's icon: {(tab.Left - brand.Right) / scale:0} apart");
            Assert.IsTrue((tab.Left - window.Left) / scale <= 46, $"the first tab starts near the window's left edge: {(tab.Left - window.Left) / scale:0}");
            Assert.IsTrue(tab.Right <= plus.Left, $"+ comes after the tab: {tab} then {plus}");
            Assert.IsTrue((plus.Left - tab.Right) / scale <= 8, $"+ sits close to the last tab: {(plus.Left - tab.Right) / scale:0} apart");
            Assert.IsTrue(plus.Right <= tabMenu.Left, $"the tab menu comes after +: {plus} then {tabMenu}");
            Assert.IsTrue(tabMenu.Right <= minimize.Left, $"the tab menu is left of the caption buttons: {tabMenu}, {minimize}");
            Assert.IsFalse(app.IsShown("TabScrollLeft") || app.IsShown("TabScrollRight"), "one tab needs no scroll arrows");

            Rect reconnect = Bounds(app, "StatusReconnect");
            Assert.IsTrue(reconnect.Height / scale <= 20, $"the bar's buttons fit 20: {reconnect.Height / scale:0.#}");
            Assert.IsTrue(
                window.Bottom - reconnect.Bottom <= ((6 + 1 + 2) * scale),
                $"Reconnect sits at the window's bottom: {window.Bottom - reconnect.Bottom:0} px below it");
            Rect line = Bounds(app, "StatusLine");
            Assert.AreEqual(
                line.Top + (line.Height / 2),
                reconnect.Top + (reconnect.Height / 2),
                scale,
                "the status line and Reconnect are centred together");

            // The resize grip: 14 square in the window's bottom-right corner, right
            // of the status line's last button, and the system's bottom-right
            // sizing border wherever a pointer lands on it.
            Rect grip = Bounds(app, "ResizeGrip");
            Assert.AreEqual(14, grip.Width / scale, 1, $"the grip is 14 wide: {grip.Width / scale:0.#}");
            Assert.AreEqual(14, grip.Height / scale, 1, $"the grip is 14 high: {grip.Height / scale:0.#}");
            Assert.AreEqual(window.Right, grip.Right, scale, $"the grip is at the window's right edge: {grip} in {window}");
            Assert.AreEqual(window.Bottom, grip.Bottom, scale, $"the grip is at the window's bottom edge: {grip} in {window}");
            Rect edit = Bounds(app, "StatusEditSession");
            Assert.IsTrue(edit.Right <= grip.Left, $"the status line's last button ends before the grip: {edit} then {grip}");
            foreach ((double x, double y) in new[] { (grip.Left + 1, grip.Top + 1), (grip.Left + (grip.Width / 2), grip.Top + (grip.Height / 2)), (grip.Right - 1, grip.Bottom - 1) })
            {
                Assert.AreEqual(17, app.HitTest(x, y), $"the grip at ({x:0},{y:0}) sizes from the bottom-right corner");
            }

            Assert.AreEqual(1, app.HitTest(grip.Left - (20 * scale), grip.Top + (2 * scale)), "left of the grip, the status line is the window's own");

            // A maximized window has no grip; restored, it is back.
            var visual = (WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern);
            visual.SetWindowVisualState(WindowVisualState.Maximized);
            await AppDriver.WaitAsync(() => !app.IsShown("ResizeGrip"), Short, "no grip while maximized");
            visual.SetWindowVisualState(WindowVisualState.Normal);
            await AppDriver.WaitAsync(() => app.IsShown("ResizeGrip"), Short, "the grip back after a restore");

            // The tab menu opens below the header, never over the first tab's title.
            (IntPtr menu, AutomationElement root, string[] menuItems) = await TabMenuAsync(app);
            Assert.AreEqual(
                "Copy|Paste|Select All|Find…|Forwards…|Files (SFTP)|Log to File|Reset Screen and Scrollback|Send Command|Duplicate Tab|Edit Session…|Send Input to All Tabs|Leave This Tab Out|Close Tab|Settings|About",
                string.Join('|', menuItems),
                "an ended SSH tab keeps every item in place");
            string[] greyed = ["Copy", "Paste", "Forwards…", "Files (SFTP)", "Log to File", "Send Command", "Send Input to All Tabs", "Leave This Tab Out"];
            foreach (string name in greyed)
            {
                Assert.IsFalse((await app.WaitMenuItemAsync(name, Short)).Current.IsEnabled, $"an ended SSH tab greys what needs a connection: {name}");
            }

            foreach (string name in menuItems.Except(greyed))
            {
                Assert.IsTrue((await app.WaitMenuItemAsync(name, Short)).Current.IsEnabled, $"an ended SSH tab leaves this enabled: {name}");
            }

            Rect first = (await app.WaitMenuItemAsync("Copy", Short)).Current.BoundingRectangle;
            Assert.IsTrue(first.Top >= header.Bottom, $"the tab menu opens below the header: its first item at {first.Top:0}, the header ends at {header.Bottom:0}");
            await AppDriver.EscapeWindowAsync(menu);
        }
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
    }

    /// <summary>Presses a scroll arrow until it is dimmed at its end (at most <paramref name="limit"/> times), each press moving the strip.</summary>
    private static async Task PressUntilAtEndAsync(AppDriver app, string id, int limit)
    {
        for (int press = 0; press < limit && app.Get(id).Current.ItemStatus != "end"; press++)
        {
            string before = string.Join(",", app.Pills().Select(pill => pill.Current.BoundingRectangle.Left.ToString("0", CultureInfo.InvariantCulture)));
            app.Invoke(id);
            await AppDriver.WaitAsync(
                () => string.Join(",", app.Pills().Select(pill => pill.Current.BoundingRectangle.Left.ToString("0", CultureInfo.InvariantCulture))) != before,
                Short,
                $"{id} to move the tabs");
        }

        await AppDriver.WaitAsync(() => app.Get(id).Current.ItemStatus == "end", Short, $"{id} dimmed at the end");
        // Dimmed, never disabled: a disabled arrow passed a double-click to the
        // header, which maximized the window (the user's look).
        Assert.IsTrue(app.Get(id).Current.IsEnabled, $"{id} at its end stays enabled, so it keeps its clicks");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_ssh_form_lines_up()
    {
        await using AppDriver app = await StartAsync();
        // A known host key for the form's host, so its host-key row shows below.
        File.WriteAllText(app.KnownHostsPath, $"BUILD_VM_HOST ssh-ed25519 {Convert.ToBase64String(new byte[32])}\n");
        await EditWithAdvancedAsync(app, "WinCI-PF");

        AssertStartsAtValueEdge(
            app,
            "ProtocolCombo", "TargetField", "UserField", "AuthCombo", "PasswordField",
            "TerminalCombo", "FontCombo", "FormName", "FormFolder", "FormColour", "StartupCheck", "LogCheck", "JumpCombo",
            "WakeMacField", "WakeWaitField",
            "KeepAliveField", "CompressionCombo", "ProxyField", "ProxyPasswordField", "FormForwardsList",
            "EditForwardsButton", "ForwardsExposure", "X11Field", "EnvironmentField", "LoginCommandsField", "SessionCommandsField");
        AssertSameWidth(app, Choice, "ProtocolCombo", "UserField", "UserModeCombo", "AuthCombo", "TerminalCombo", "FormFolder", "FormColour", "CompressionCombo");
        AssertSameWidth(app, Name, "PasswordField", "ProxyPasswordField", "FormName", "ProxyField", "JumpCombo", "EnvironmentField", "LoginCommandsField");
        AssertSameWidth(app, Number, "PortField", "FontSizeField", "KeepAliveField", "WakeWaitField");
        AssertSameWidth(app, ValueColumn, "FormForwardsList");

        Rect loginCommands = Bounds(app, "LoginCommandsField");
        Rect sessionCommands = Bounds(app, "SessionCommandsField");
        Assert.AreEqual(loginCommands.Left, sessionCommands.Left, 1, "saved commands start at the login commands' left");
        Assert.AreEqual(loginCommands.Width, sessionCommands.Width, 1, "saved commands have the login commands' width");
        Assert.AreEqual(loginCommands.Height, sessionCommands.Height, 1, "saved commands have the login commands' height");
        Assert.IsTrue(sessionCommands.Top > loginCommands.Bottom, "saved commands are below the login commands");
        ((ScrollPattern)app.Get("ConnectScroll").GetCurrentPattern(ScrollPattern.Pattern)).SetScrollPercent(ScrollPattern.NoScroll, 100);
        await AppDriver.WaitAsync(() => Bounds(app, "ConnectDialog").Contains(Bounds(app, "SessionCommandsField")), Short, "saved commands are inside the form");
        ((ScrollPattern)app.Get("ConnectScroll").GetCurrentPattern(ScrollPattern.Pattern)).SetScrollPercent(ScrollPattern.NoScroll, 0);
        Rect folderRow = Bounds(app, "FormFolder");
        Rect colourRow = Bounds(app, "FormColour");
        Assert.AreEqual(folderRow.Left, colourRow.Left, 1, "colour is left aligned with folder");
        Assert.IsTrue(colourRow.Top > folderRow.Bottom, "colour is the row below folder");
        Assert.IsTrue(Bounds(app, "ConnectScroll").Contains(colourRow), "colour is inside the form's scroll area");

        double right = Bounds(app, "UserModeCombo").Right;
        Assert.AreEqual(right, Bounds(app, "PortField").Right, 1, "host and port end at the value column's edge");
        Assert.AreEqual(right, Bounds(app, "FontSizeField").Right, 1, "font and size end at the value column's edge");
        Assert.AreEqual(right, Bounds(app, "FormForwardsList").Right, 1, "the forwards list is the value column");
        Assert.AreEqual(DialogValueEdgeX(app, "ConnectDialog"), Bounds(app, "TargetField").Left, Scale(app), "the form's value edge");
        app.SelectAuth("key");
        await AppDriver.WaitAsync(() => app.Find("BrowseKeyButton") is not null, Short, "the key row");
        Assert.AreEqual(right, Bounds(app, "BrowseKeyButton").Right, 1, "key and Browse… end at the value column's edge");
        Assert.AreEqual(right, Bounds(app, "WakeLookupButton").Right, 1, "wake MAC and Look up end at the value column's edge");

        // The host keys known for the host sit in the value column, under the host row.
        Assert.AreEqual(
            DialogValueEdgeX(app, "ConnectDialog"),
            Bounds(app, "HostKeyState").Left,
            Scale(app),
            "the known host keys start at the value column's edge");
        Assert.IsTrue(
            Bounds(app, "ForgetHostKeysButton").Right <= Bounds(app, "TargetField").Right + 0.5,
            "Forget host keys ends inside the value column");

        AssertLabelsNotClipped(app, "Cascadia Mono");

        // The if-empty choice shares the user field's row.
        Rect user = Bounds(app, "UserField");
        Rect mode = Bounds(app, "UserModeCombo");
        Assert.AreEqual(
            user.Top + (user.Height / 2),
            mode.Top + (mode.Height / 2),
            2 * Scale(app),
            "the if empty choice is on the user field's row");
        Assert.IsTrue(mode.Left >= user.Right, $"the if empty choice starts right of the user field: {mode.Left:0} in {user}");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_form_fits_the_smallest_window()
    {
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
    }

    [TestMethod]
    public async Task Labels_fit_with_a_wider_interface_font()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            JsonSerializer.Serialize(new { interfaceFont = "Courier New" }));
        await using AppDriver app = await StartAsync();
        await EditWithAdvancedAsync(app, "WinCI-PF");

        AssertLabelsNotClipped(app, "Courier New");
    }

    [TestMethod]
    public async Task A_long_jump_host_keeps_its_width()
    {
        string longName = "a-very-long-saved-session-name-for-the-jump-host-list-0123456"[..60];
        string sessions = Catalogue.SessionsJson().Replace(
            "\"name\":\"pi5.local\"",
            $"\"name\":\"{longName}\"",
            StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), sessions);
        await using AppDriver app = await StartAsync();
        await EditWithAdvancedAsync(app, "WinCI-PF");

        AutomationElement combo = app.Get("JumpCombo");
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement? item = null;
        await AppDriver.WaitAsync(
            () => (item = combo.FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, longName)))) is not null,
            Short,
            "the long name in the jump list");
        ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
        await AppDriver.WaitAsync(
            () => ((SelectionPattern)combo.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection() is [{ } chosen] &&
                chosen.Current.Name == longName,
            Short,
            "the long name chosen");

        AssertSameWidth(app, Name, "JumpCombo");
    }

    [TestMethod]
    public async Task Agent_options_are_hidden_not_disabled()
    {
        await using AppDriver app = await StartAsync();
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
        Assert.IsNull(app.Find("AgentAllKeysCheck"), "every key waits for forward agent");
        Assert.IsNull(app.Find("AgentForwardingNote"), "the note goes with the switch on");
        AssertStartsAtValueEdge(app, "ForwardAgentCheck");

        ((TogglePattern)app.Get("ForwardAgentCheck").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        await AppDriver.WaitAsync(() => app.Find("AgentAllKeysCheck") is not null, Short, "every key shown under forward agent");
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

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_rdp_form_lines_up()
    {
        await using AppDriver app = await StartAsync();
        await EditWithAdvancedAsync(app, "winvm");

        string[] boxes = ["RdpClipboardCheck", "RdpDrivesCheck", "RdpPrintersCheck", "RdpSmartCardsCheck"];
        AssertStartsAtValueEdge(app, boxes);
        Assert.IsTrue(app.IsShown("WakeMacField"), "the wake MAC is there for rdp too");
        double row = (Bounds(app, "UserModeCombo").Top - Bounds(app, "UserField").Top) / Scale(app);
        for (int i = 1; i < boxes.Length; i++)
        {
            double gap = (Bounds(app, boxes[i]).Top - Bounds(app, boxes[i - 1]).Top) / Scale(app);
            Assert.AreEqual(CheckRow, gap, 1, $"{boxes[i]} is one checkbox row below {boxes[i - 1]}");
        }

        AssertSameWidth(app, Choice, "RdpAudioCombo", "RdpKeysCombo");
    }

    [TestMethod]
    public async Task Protocol_switch_keeps_the_grid()
    {
        await using AppDriver app = await StartAsync();
        app.Resize(1100, 900);
        await app.HideDrawerAsync();
        await app.EditSavedAsync("WinCI-PF");
        string[] rdp = ["ProtocolCombo", "TargetField", "UserField", "PasswordField", "RdpClipboardCheck", "RdpDrivesCheck", "RdpPrintersCheck", "RdpSmartCardsCheck", "RdpAudioCombo", "RdpKeysCombo", "FormName"];
        string[] ssh = ["ProtocolCombo", "TargetField", "UserField", "AuthCombo", "TerminalCombo", "FontCombo", "FormName"];

        foreach ((string protocol, string shown, string[] rows) in new[] { ("rdp", "RdpAudioCombo", rdp), ("ssh", "TerminalCombo", ssh), ("rdp", "RdpAudioCombo", rdp) })
        {
            await ChooseAsync(app, "ProtocolCombo", protocol);
            await AppDriver.WaitAsync(() => app.Find(shown) is not null, Short, $"the {protocol} fields");
            AssertStartsAtValueEdge(app, rows);
            double row = (Bounds(app, "UserModeCombo").Top - Bounds(app, "UserField").Top) / Scale(app);
            double[] tops = [.. rows.Select(id => Bounds(app, id).Top / Scale(app)).Order()];
            for (int i = 1; i < tops.Length; i++)
            {
                Assert.IsTrue(tops[i] - tops[i - 1] >= CheckRow - 1, $"{protocol}: no row closer than a checkbox row ({CheckRow}) to the one above: {string.Join(", ", tops.Select(top => top.ToString("0.#", CultureInfo.InvariantCulture)))}");
            }
        }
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
