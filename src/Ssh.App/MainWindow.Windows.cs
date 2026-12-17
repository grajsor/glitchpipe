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

    /// <summary>New Window (the menu item and Ctrl+Shift+N): default size, 32 DIP down and right, clamped, launcher open.</summary>
    private void OpenNewWindow()
    {
        WindowPlacement normal = WindowPlacement.FromWindow(this);
        var raw = normal with
        {
            Left = normal.Left + 32,
            Top = normal.Top + 32,
            Width = WindowPlacement.DefaultWidth,
            Height = WindowPlacement.DefaultHeight,
            Maximized = false,
        };
        WindowPlacement placement = WindowPlacement.Clamp(
            raw,
            WindowPlacement.VirtualScreen(),
            SystemParameters.WorkArea,
            WindowPlacement.MonitorWorkAreas());
        _ = OpenWindow(placement, launcher: true);
    }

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
        to.IsEnabled;

    bool ITabDragSink.Over(IAppTab tab, Point screenPoint)
    {
        ArgumentNullException.ThrowIfNull(tab);
        _dropPoint = screenPoint;
        MainWindow? under = AppWindows.At(screenPoint);
        _dropNumber = AppWindows.NumberOf(under);

        if (ReferenceEquals(under, this))
        {
            if (_dropWindow is { } previous && !ReferenceEquals(previous, this))
            {
                previous.ClearDropMarks();
            }

            _dropWindow = this;
            bool target = ShowDropAt(tab, screenPoint);
            _dropOutcome = target ? "target" : "none";
            _dropKind = target ? _dropKind : "none";
            TraceDrop("over", _dropNumber, _dropKind);
            return target;
        }

        if (under is not null && !under.IsEnabled)
        {
            ClearEveryMark();
            _dropWindow = null;
            _dropOutcome = "modal";
            _dropKind = "modal";
            TraceDrop("over", _dropNumber, "modal");
            return false;
        }

        if (under is not null && !CanAcceptMove(tab, this, under))
        {
            ClearEveryMark();
            _dropWindow = null;
            _dropOutcome = "none";
            _dropKind = "none";
            TraceDrop("over", _dropNumber, "none");
            return false;
        }

        if (under is null)
        {
            ClearEveryMark();
            _dropWindow = null;
            _dropOutcome = "none";
            _dropKind = "none";
            TraceDrop("over", 0, "none");
            return false;
        }

        ClearEveryMark();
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
            DropHighlightPopup.IsOpen = false;
            StripDropPopup.IsOpen = false;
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
    private void ClearDropMarks()
    {
        _dropTarget = null;
        DropHighlightPopup.IsOpen = false;
        StripDropPopup.IsOpen = false;
    }

    private void ClearEveryMark()
    {
        ClearDropMarks();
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
