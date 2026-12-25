using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Ssh.App;

public partial class MainWindow
{
    /// <summary>True for a window opened by New Window or a tear-off (PLAN.md 7.2): no start work, no record yet.</summary>
    private bool _secondary;

    /// <summary>True when a secondary window's first render opens its launcher.</summary>
    private bool _launcherOnFirstRender;

    /// <summary>The window a drag is currently over, or null.</summary>
    private MainWindow? _dropWindow;

    /// <summary>The last point the drag's Over carried.</summary>
    private Point _dropPoint;

    /// <summary>What the last Over decided: target, none, modal, rdp or new.</summary>
    private string _dropOutcome = string.Empty;

    /// <summary>The trace's target word for the last Over: strip, group, side, none, modal, rdp or new.</summary>
    private string _dropKind = string.Empty;

    /// <summary>The window number under the last Over (for the drop trace; 0 for none).</summary>
    private int _dropNumber;

    /// <summary>Opens another window of the app with <paramref name="placement"/>; <paramref name="launcher"/> opens its launcher.</summary>
    internal static MainWindow OpenWindow(WindowPlacement placement, bool launcher)
    {
        ArgumentNullException.ThrowIfNull(placement);
        var window = new MainWindow
        {
            _secondary = true,
            _launcherOnFirstRender = launcher,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = placement.Left,
            Top = placement.Top,
            Width = placement.Width,
            Height = placement.Height,
        };
        if (placement.Maximized)
        {
            window.WindowState = WindowState.Maximized;
        }

        window.Show();
        return window;
    }

    /// <summary>New Window's place: default size, 32 DIP down and right from this window, clamped.</summary>
    private WindowPlacement NewWindowPlacement()
    {
        WindowPlacement normal = NormalPlacement;
        var raw = normal with
        {
            Left = normal.Left + 32,
            Top = normal.Top + 32,
            Width = WindowPlacement.DefaultWidth,
            Height = WindowPlacement.DefaultHeight,
            Maximized = false,
        };
        return ClampPlacement(raw);
    }

    internal static WindowPlacement ClampPlacement(WindowPlacement raw) =>
        WindowPlacement.Clamp(
            raw,
            WindowPlacement.VirtualScreen(),
            SystemParameters.WorkArea,
            WindowPlacement.MonitorWorkAreas());

    /// <summary>New Window (the menu item and Ctrl+Shift+N): default size, 32 DIP down and right, clamped, launcher open.</summary>
    private void OpenNewWindow() => _ = OpenWindow(NewWindowPlacement(), launcher: true);

    private void NewWindowMenu_Click(object sender, RoutedEventArgs e) => OpenNewWindow();

    /// <summary>
    /// Moves a live tab from one window to another in one dispatcher operation
    /// with no await (PLAN.md 7.2). False refuses and changes nothing.
    /// </summary>
    internal static bool MoveTab(
        IAppTab tab,
        MainWindow from,
        MainWindow to,
        (TabGroup<IAppTab> Group, DropSide Side, int Index) at)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (ReferenceEquals(from, to) ||
            !AppWindows.All.Contains(to) ||
            !from.Tabs.Contains(tab) ||
            from._closingTabs.Contains(tab) ||
            tab is SessionView { IsFormShown: true } ||
            !to.IsEnabled ||
            !to.Layout.Groups.Contains(at.Group))
        {
            return false;
        }

        if (ReferenceEquals(from._fullScreenView, tab))
        {
            from.LeaveFullScreen();
        }

        from.CloseDrawer();
        from._forwardsCard?.Close();

        IReadOnlyList<Question> moving = from._questions.RemoveTab(tab);
        TabHooks hooks = from._detach[tab].Hooks;
        TabPlace place = from.DetachTab(tab);

        to.CloseDrawer();
        to.Tabs.Add(tab);
        to.TabInfos.Add(to.InfoOf(tab));
        if (at.Side == DropSide.Into)
        {
            to.Layout.Add(tab, at.Group, at.Index);
        }
        else
        {
            _ = to.Layout.SplitOff(tab, at.Group, at.Side);
        }

        to.TabHostsGrid.Children.Add(tab.Element);
        to.Attach(tab, hooks);
        tab.MovedTo(to);
        foreach (Question question in moving)
        {
            _ = to.Ask(question);
        }

        from.AfterTabLeft(place, closesEmptyWindow: true);
        from.UpdateRdpKeyHook();

        to.BringForward();
        to.SelectTab(tab);
        to.SyncGroups();
        to.RequestStripLayout();
        to.ShowEmptyState();
        to.RecomputeInputTargets();
        to.UpdateRdpKeyHook();

        from.RecordTabs();
        to.RecordTabs();
        return true;
    }

    private static bool CanAcceptMove(IAppTab tab, MainWindow from, MainWindow to) =>
        !ReferenceEquals(from, to) &&
        AppWindows.All.Contains(to) &&
        from.Tabs.Contains(tab) &&
        !from._closingTabs.Contains(tab) &&
        tab is not SessionView { IsFormShown: true } &&
        to.IsEnabled &&
        AppWindows.IsNativeEnabled(to._hwnd);

    /// <summary>Whether the tab may leave this window for a new one: the source's half of step 1.</summary>
    private bool CanLeaveTab(IAppTab tab) =>
        Tabs.Contains(tab) &&
        !_closingTabs.Contains(tab) &&
        tab is not SessionView { IsFormShown: true };

    /// <summary>
    /// A window torn off at <paramref name="screenPixels"/> (PLAN.md 7.2): the
    /// monitor's work area under the point in DIP, the default size shrunk to
    /// it (never below the minimum), and the top-left at the drop point shifted
    /// the least the work area needs (never centred).
    /// </summary>
    private static WindowPlacement TearOffPlacement(Point screenPixels)
    {
        double scale = GetDpiForSystem() / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        var point = new NativePoint { X = (int)Math.Round(screenPixels.X), Y = (int)Math.Round(screenPixels.Y) };
        IntPtr monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        Rect work;
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            work = new Rect(
                info.Work.Left / scale,
                info.Work.Top / scale,
                (info.Work.Right - info.Work.Left) / scale,
                (info.Work.Bottom - info.Work.Top) / scale);
        }
        else
        {
            work = SystemParameters.WorkArea;
        }

        Point p = new(screenPixels.X / scale, screenPixels.Y / scale);
        double width = Math.Max(WindowPlacement.MinWidth, Math.Min(WindowPlacement.DefaultWidth, work.Width));
        double height = Math.Max(WindowPlacement.MinHeight, Math.Min(WindowPlacement.DefaultHeight, work.Height));
        double left = Math.Clamp(p.X, work.Left, Math.Max(work.Left, work.Right - width));
        double top = Math.Clamp(p.Y, work.Top, Math.Max(work.Top, work.Bottom - height));
        return new WindowPlacement(left, top, width, height, false);
    }

    private void ShowTearOffOutline(Point screenPoint)
    {
        WindowPlacement placement = TearOffPlacement(screenPoint);
        double scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        double system = GetDpiForSystem() / 96.0;
        if (system <= 0)
        {
            system = 1;
        }

        TearOffBox.Width = Math.Max(1, placement.Width * system / scale);
        TearOffBox.Height = Math.Max(1, placement.Height * system / scale);
        TearOffPopup.HorizontalOffset = placement.Left * system / scale;
        TearOffPopup.VerticalOffset = placement.Top * system / scale;
        TearOffBox.Opacity = 1;
        TearOffPopup.IsOpen = true;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    bool ITabDragSink.Over(IAppTab tab, Point screenPoint)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!TearOffPopup.IsOpen)
        {
            // Opened unseen at the drag's first move, inside the window: opening it
            // later, outside, made WPF send a move at the real pointer that hid it again.
            TearOffBox.Opacity = 0;
            TearOffPopup.IsOpen = true;
        }

        _dropPoint = screenPoint;
        MainWindow? under = AppWindows.At(screenPoint);
        _dropNumber = AppWindows.NumberOf(under);

        if (ReferenceEquals(under, this))
        {
            if (_dropWindow is { } previous && !ReferenceEquals(previous, this))
            {
                previous.ClearDropMarks();
            }

            // ShowDropAt moves the open marks; closing them first on every move flickered.
            TearOffBox.Opacity = 0;
            _dropWindow = this;
            bool target = ShowDropAt(tab, screenPoint);
            _dropOutcome = target ? "target" : "none";
            _dropKind = target ? _dropKind : "none";
            TraceDrop("over", _dropNumber, _dropKind);
            return target;
        }

        if (under is not null && !under.IsEnabled)
        {
            ClearEveryMark(closeTearOff: false);
            _dropWindow = null;
            _dropOutcome = "modal";
            _dropKind = "modal";
            TraceDrop("over", _dropNumber, "modal");
            return false;
        }

        if (under is not null && !CanAcceptMove(tab, this, under))
        {
            ClearEveryMark(closeTearOff: false);
            _dropWindow = null;
            _dropOutcome = "none";
            _dropKind = "none";
            TraceDrop("over", _dropNumber, "none");
            return false;
        }

        if (under is null)
        {
            if (!CanLeaveTab(tab))
            {
                ClearEveryMark(closeTearOff: false);
                _dropWindow = null;
                _dropOutcome = "none";
                _dropKind = "none";
                TraceDrop("over", 0, "none");
                return false;
            }

            ClearEveryMark(closeTearOff: false);
            _dropWindow = null;
            _dropOutcome = "new";
            _dropKind = "new";
            ShowTearOffOutline(screenPoint);
            TraceDrop("over", 0, "new");
            return false;
        }

        ClearDropMarks(closeTearOff: false);
        if (_dropWindow is { } left && !ReferenceEquals(left, this) && !ReferenceEquals(left, under))
        {
            left.ClearDropMarks();
        }

        _dropWindow = under;
        bool accepted = under.ShowDropAt(tab, screenPoint);
        _dropOutcome = accepted ? "target" : "none";
        _dropKind = accepted ? under._dropKind : "none";
        TraceDrop("over", _dropNumber, _dropKind);
        return accepted;
    }

    void ITabDragSink.Drop(IAppTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        string outcome = _dropOutcome;
        MainWindow? target = _dropWindow;
        string kind = _dropKind;
        int number = _dropNumber;
        TraceDrop("drop", number, kind);
        if (outcome == "target" && target is not null && target._dropTarget is { } at)
        {
            if (ReferenceEquals(target, this))
            {
                DropHighlightPopup.IsOpen = false;
                StripDropPopup.IsOpen = false;
                _dropTarget = null;
                if (Layout.Groups.Contains(at.Group))
                {
                    if (at.Side == DropSide.Into)
                    {
                        Layout.Move(tab, at.Group, at.Index);
                    }
                    else
                    {
                        _ = Layout.SplitOff(tab, at.Group, at.Side);
                    }

                    SelectTab(tab);
                    SyncGroups();
                    RequestStripLayout();
                    RecordTabs();
                }
            }
            else
            {
                _ = MoveTab(tab, this, target, at);
            }
        }
        else if (outcome == "new")
        {
            MainWindow opened = OpenWindow(TearOffPlacement(_dropPoint), launcher: false);
            if (!MoveTab(tab, this, opened, (opened.Layout.Groups[0], DropSide.Into, 0)))
            {
                opened._closeConfirmed = true;
                opened.Close();
            }
        }
        else
        {
            KeyboardBackToTab(); // refused: the pressed pill still has it
        }

        ClearEveryMark();
        ClearDropState();
    }

    void ITabDragSink.Cancel()
    {
        ClearEveryMark();
        ClearDropState();
    }

    bool ITabDragSink.OverAnotherStrip(ItemsControl strip, Point screenPoint) =>
        AllStrips().Any(other => !ReferenceEquals(other.Items, strip) && other.Container.IsVisible && Contains(other.Container, screenPoint)) ||
        AppWindows.At(screenPoint) != this;

    /// <summary>This window's drop target and its marks (today's Over body, plus the empty window's one group).</summary>
    private bool ShowDropAt(IAppTab tab, Point screenPoint)
    {
        Point at = TabHostsGrid.PointFromScreen(screenPoint);
        IReadOnlyDictionary<TabGroup<IAppTab>, Rect> rects = Layout.Arrange(ContentSize);
        if (Tabs.Count == 0)
        {
            TabGroup<IAppTab> only = Layout.Groups[0];
            _dropTarget = (only, DropSide.Into, 0);
            _dropKind = "group";
            ShowDropHighlight(rects.TryGetValue(only, out Rect empty) ? empty : new Rect(ContentSize), DropSide.Into);
            return true;
        }

        // Over a strip — a top-row group's segment in the title bar too: into
        // that group, at the slot under the pointer.
        foreach (GroupStrip strip in AllStrips())
        {
            if (strip.Container.IsVisible && Contains(strip.Container, screenPoint) && rects.TryGetValue(strip.Group, out Rect over))
            {
                int slot = PillSlot(strip, tab, screenPoint);
                _dropTarget = (strip.Group, DropSide.Into, slot);
                _dropKind = "strip";
                DropHighlightPopup.IsOpen = false;
                ShowStripMarker(strip, tab, slot);
                return true;
            }
        }

        foreach (TabGroup<IAppTab> group in Layout.Groups)
        {
            Rect rect = rects[group];
            if (!rect.Contains(at))
            {
                continue;
            }

            DropSide side = TabLayout<IAppTab>.DropZone(rect, at);
            if (side == DropSide.Into)
            {
                _dropTarget = (group, side, group.Tabs.Count);
                _dropKind = "group";
                ShowDropHighlight(rect, side);
                return true;
            }

            if (!Layout.CanSplit(group, side, ContentSize))
            {
                break;
            }

            _dropTarget = (group, side, 0);
            _dropKind = "side";
            ShowDropHighlight(rect, side);
            return true;
        }

        _dropTarget = null;
        _dropKind = "none";
        DropHighlightPopup.IsOpen = false;
        StripDropPopup.IsOpen = false;
        return false;
    }

    /// <summary>Closes this window's drop marks and forgets its target.</summary>
    private void ClearDropMarks(bool closeTearOff = true)
    {
        _dropTarget = null;
        DropHighlightPopup.IsOpen = false;
        StripDropPopup.IsOpen = false;
        if (closeTearOff)
        {
            TearOffPopup.IsOpen = false;
            TearOffBox.Opacity = 0;
        }
        else
        {
            // Keep the popup open while the pointer is still on a drag through
            // another window: closing and reopening it makes WPF synchronise a
            // move at the real pointer after each new popup. The box is hidden
            // by opacity, which does not hide/show the popup window.
            TearOffBox.Opacity = 0;
        }
    }

    private void ClearEveryMark(bool closeTearOff = true)
    {
        ClearDropMarks(closeTearOff);
        if (_dropWindow is { } previous && !ReferenceEquals(previous, this))
        {
            previous.ClearDropMarks();
        }
    }

    private void ClearDropState()
    {
        _dropWindow = null;
        _dropPoint = default;
        _dropOutcome = string.Empty;
        _dropKind = string.Empty;
        _dropNumber = 0;
    }

    private static void TraceDrop(string phase, int number, string target) =>
        DragTrace.Write($"tab {phase} window={number} target={target}");
}
