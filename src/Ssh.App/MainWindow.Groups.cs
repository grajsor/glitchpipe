using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

// Tab groups: their places and dividers, where a dragged tab drops, and moving tabs between groups.
public partial class MainWindow
{
    /// <summary>Groups are numbered from 1, in reading order.</summary>
    private int GroupNumber(TabGroup<IAppTab> group)
    {
        for (int i = 0; i < Layout.Groups.Count; i++)
        {
            if (ReferenceEquals(Layout.Groups[i], group))
            {
                return i + 1;
            }
        }

        return 1;
    }

    /// <summary>The same pill data serves whichever strip the tab is in.</summary>
    private TabInfo InfoOf(IAppTab view) =>
        _infos.TryGetValue(view, out TabInfo? info) ? info : _infos[view] = new TabInfo(view);

    /// <summary>Null while the tab is not in the layout.</summary>
    private TabGroup<IAppTab>? TryGroupOf(IAppTab view)
    {
        foreach (TabGroup<IAppTab> group in Layout.Groups)
        {
            if (group.IndexOf(view) >= 0)
            {
                return group;
            }
        }

        return null;
    }

    /// <summary>The size that splits and drops are measured against.</summary>
    internal Size ContentSize => new(Math.Max(0, TabHostsGrid.ActualWidth), Math.Max(0, TabHostsGrid.ActualHeight));

    /// <summary>
    /// One strip per group, created once and removed with its group. <see cref="TabInfos"/> still holds every tab. The
    /// first strip carries the single strip's ids.
    /// </summary>
    private void SyncGroups()
    {
        for (int index = 0; index < Layout.Groups.Count; index++)
        {
            TabGroup<IAppTab> group = Layout.Groups[index];
            if (!_strips.TryGetValue(group, out GroupStrip? strip))
            {
                strip = BuildStrip(group);
                _strips[group] = strip;
            }

            NameStrip(strip, index);
        }

        foreach ((TabGroup<IAppTab> group, GroupStrip strip) in _strips.ToList())
        {
            if (!Layout.Groups.Contains(group))
            {
                Detach(strip);
                _strips.Remove(group);
                continue;
            }

            for (int i = 0; i < group.Tabs.Count; i++)
            {
                TabInfo info = InfoOf(group.Tabs[i]);
                int at = strip.Infos.IndexOf(info);
                if (at < 0)
                {
                    strip.Infos.Insert(i, info);
                }
                else if (at != i)
                {
                    strip.Infos.Move(at, i);
                }
            }

            while (strip.Infos.Count > group.Tabs.Count)
            {
                strip.Infos.RemoveAt(strip.Infos.Count - 1);
            }
        }
    }

    private void Detach(GroupStrip strip)
    {
        TitleStripsLayer.Children.Remove(strip.Container);
        GroupStripsLayer.Children.Remove(strip.Container);
        strip.Items.ItemsSource = null;
        _ = _drags.Remove(strip.Drag);
    }

    /// <summary>
    /// Places front tabs and strips (PLAN.md 7). A top-row group's strip is in the title bar; a lower group keeps a 32
    /// px strip inside its rectangle.
    /// </summary>
    internal void LayoutGroups()
    {
        if (TabHostsGrid.ActualWidth <= 0 || TabHostsGrid.ActualHeight <= 0)
        {
            return; // the panel's size change asks again
        }

        SyncGroups();
        Size area = ContentSize;

        // RDP full screen covers a split too (PLAN.md 3.13). The other groups' tabs are hidden without being resized,
        // and strips and dividers go until it ends.
        if (_fullScreen && _fullScreenView is { } full)
        {
            foreach (IAppTab tab in Tabs)
            {
                if (ReferenceEquals(tab, full))
                {
                    TabGroupsPanel.SetBounds(tab.Element, new Rect(area));
                    tab.Element.Visibility = Visibility.Visible;
                }
                else if (tab.Element.Visibility == Visibility.Visible)
                {
                    tab.Element.Visibility = Visibility.Collapsed;
                }
            }

            GroupStripsLayer.Visibility = Visibility.Collapsed;
            TabHostsGrid.InvalidateArrange();
            return;
        }

        IReadOnlyDictionary<TabGroup<IAppTab>, Rect> rects = Layout.Arrange(area);
        bool oneGroup = Layout.Groups.Count == 1;
        JoinTabsButton.Visibility = oneGroup ? Visibility.Collapsed : Visibility.Visible;
        GroupStripsLayer.Visibility = oneGroup ? Visibility.Collapsed : Visibility.Visible;

        // The title bar's room, and how much ≡ ⊟ take at its right end.
        double barWidth = Math.Max(0, StripArea.ActualWidth);
        double buttons = StripButtons.ActualWidth > 0
            ? StripButtons.ActualWidth
            : StripButtons.DesiredSize.Width;
        buttons += StripButtons.Margin.Left + StripButtons.Margin.Right;

        List<(GroupStrip Strip, double Left, double Right)> segments = [];
        for (int index = 0; index < Layout.Groups.Count; index++)
        {
            TabGroup<IAppTab> group = Layout.Groups[index];
            Rect rect = rects[group];
            bool titleBar = rect.Top <= 0.5;
            Rect content = titleBar
                ? rect
                : new Rect(rect.X, rect.Y + TabLayout<IAppTab>.StripHeight, rect.Width, Math.Max(0, rect.Height - TabLayout<IAppTab>.StripHeight));
            foreach (IAppTab tab in group.Tabs)
            {
                if (ReferenceEquals(tab, group.Front))
                {
                    TabGroupsPanel.SetBounds(tab.Element, content);
                    tab.Element.Visibility = Visibility.Visible;
                }
                else
                {
                    TabGroupsPanel.SetBounds(tab.Element, null);
                }
            }

            if (!_strips.TryGetValue(group, out GroupStrip? strip))
            {
                continue;
            }

            strip.TitleBar = titleBar;
            if (titleBar)
            {
                // Placed below, once every top-row segment is known.
                double left = TabHostsGrid.TranslatePoint(new Point(rect.Left, 0), TitleStripsLayer).X;
                double right = TabHostsGrid.TranslatePoint(new Point(rect.Right, 0), TitleStripsLayer).X;
                segments.Add((strip, left, right));
                if (!TitleStripsLayer.Children.Contains(strip.Container))
                {
                    GroupStripsLayer.Children.Remove(strip.Container);
                    TitleStripsLayer.Children.Add(strip.Container);
                }

                // No background, so that the rest of the title bar still drags the window.
                strip.Container.Background = null;

                Canvas.SetTop(strip.Container, 0);
                strip.Container.Height = Math.Max(0, rect.Height > 0 ? Math.Min(StripArea.ActualHeight, rect.Height) : StripArea.ActualHeight);
            }
            else
            {
                if (!GroupStripsLayer.Children.Contains(strip.Container))
                {
                    TitleStripsLayer.Children.Remove(strip.Container);
                    GroupStripsLayer.Children.Add(strip.Container);
                }

                strip.Container.Background = (Brush)FindResource("Panel");

                Canvas.SetLeft(strip.Container, rect.X);
                Canvas.SetTop(strip.Container, rect.Y);
                strip.Container.Width = rect.Width;
                strip.Container.Height = TabLayout<IAppTab>.StripHeight;
                strip.Width = rect.Width;
            }
        }

        PlaceTitleSegments(segments, Math.Max(0, barWidth - buttons));
        DrawDividers();
        TabHostsGrid.InvalidateArrange();
    }

    /// <summary>
    /// A 1 px line in each 6 px gap, the whole gap being the hit area. Drag, or double-click to equalize (PLAN.md 7).
    /// Elements are reused, so a drag keeps its capture.
    /// </summary>
    private void DrawDividers()
    {
        IReadOnlyList<LayoutDivider> dividers = Layout.Dividers(ContentSize);
        while (_dividers.Count > dividers.Count)
        {
            GroupStripsLayer.Children.Remove(_dividers[^1]);
            _dividers.RemoveAt(_dividers.Count - 1);
        }

        for (int i = 0; i < dividers.Count; i++)
        {
            LayoutDivider divider = dividers[i];
            if (i >= _dividers.Count)
            {
                Grid hit = new() { Background = Brushes.Transparent };
                AutomationProperties.SetAutomationId(hit, "GroupDivider");
                hit.MouseLeftButtonDown += Divider_Pressed;
                hit.MouseMove += Divider_Moved;
                hit.MouseLeftButtonUp += Divider_Released;
                hit.LostMouseCapture += (_, _) => _dragging = null;
                _ = GroupStripsLayer.Children.Add(hit);
                _dividers.Add(hit);
            }

            if (_dividers[i] is not Grid area)
            {
                continue;
            }

            area.Tag = divider;
            area.Width = divider.Direction == SplitDirection.Columns ? TabLayout<IAppTab>.Gap : Math.Max(0, divider.Bounds.Width);
            area.Height = divider.Direction == SplitDirection.Rows ? TabLayout<IAppTab>.Gap : Math.Max(0, divider.Bounds.Height);
            Canvas.SetLeft(area, divider.Bounds.X);
            Canvas.SetTop(area, divider.Bounds.Y);
            area.Cursor = divider.Direction == SplitDirection.Columns ? Cursors.SizeWE : Cursors.SizeNS;
            if (area.Children.Count == 0)
            {
                _ = area.Children.Add(new System.Windows.Shapes.Line
                {
                    Stroke = (Brush)FindResource("Line"),
                    StrokeThickness = 1,
                    IsHitTestVisible = false,
                });
            }

            var line = (System.Windows.Shapes.Line)area.Children[0];
            if (divider.Direction == SplitDirection.Columns)
            {
                line.X1 = line.X2 = TabLayout<IAppTab>.Gap / 2;
                line.Y1 = 0;
                line.Y2 = Math.Max(0, divider.Bounds.Height);
            }
            else
            {
                line.Y1 = line.Y2 = TabLayout<IAppTab>.Gap / 2;
                line.X1 = 0;
                line.X2 = Math.Max(0, divider.Bounds.Width);
            }
        }
    }

    private Point _dividerStart;
    private LayoutDivider? _dragging;

    private void Divider_Pressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Grid area || area.Tag is not LayoutDivider divider)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            Layout.Equalize(divider);
            LayoutGroups();
            RecordTabs();
            e.Handled = true;
            return;
        }

        _dragging = divider;
        _dividerStart = e.GetPosition(TabHostsGrid);
        _ = area.CaptureMouse();
        e.Handled = true;
    }

    private void Divider_Moved(object sender, MouseEventArgs e)
    {
        if (_dragging is not { } divider)
        {
            return;
        }

        // Past a group's minimum, the pointer has to come back before the divider moves again.
        Point now = e.GetPosition(TabHostsGrid);
        bool columns = divider.Direction == SplitDirection.Columns;
        double delta = columns ? now.X - _dividerStart.X : now.Y - _dividerStart.Y;
        double moved = Layout.DragDivider(divider, delta, ContentSize);
        if (moved == 0)
        {
            return;
        }

        _dividerStart = columns ? new Point(_dividerStart.X + moved, _dividerStart.Y) : new Point(_dividerStart.X, _dividerStart.Y + moved);
        LayoutGroups();
    }

    private void Divider_Released(object sender, MouseButtonEventArgs e)
    {
        _dragging = null;
        if (sender is Grid area)
        {
            area.ReleaseMouseCapture();
        }

        RecordTabs();
    }

    // ---------------------------------------------------- drops between groups

    /// <summary>
    /// Where a drag that left its strip would drop: the group under it, on a side or in the middle (PLAN.md 7). A side the
    /// layout refuses shows nothing.
    /// </summary>
    private (TabGroup<IAppTab> Group, DropSide Side, int Index)? _dropTarget;

    private static bool Contains(FrameworkElement element, Point screenPoint)
    {
        Point local = element.PointFromScreen(screenPoint);
        return local.X >= 0 && local.Y >= 0 && local.X <= element.ActualWidth && local.Y <= element.ActualHeight;
    }

    /// <summary>
    /// How many of the strip's other pills are left of the pointer: where the tab ends up, as
    /// <see cref="TabLayout{TTab}.Move"/> reads a reorder, or is inserted.
    /// </summary>
    private static int PillSlot(GroupStrip strip, IAppTab dragged, Point screenPoint)
    {
        double x = strip.Items.PointFromScreen(screenPoint).X;
        int index = 0;
        foreach (TabInfo info in strip.Infos)
        {
            if (ReferenceEquals(info.View, dragged) ||
                strip.Items.ItemContainerGenerator.ContainerFromItem(info) is not FrameworkElement pill)
            {
                continue;
            }

            if (pill.TranslatePoint(new Point(pill.ActualWidth / 2, 0), strip.Items).X < x)
            {
                index++;
            }
        }

        return index;
    }

    /// <summary>Marks the whole group, or the half that a side drop takes.</summary>
    private void ShowDropHighlight(Rect rect, DropSide side)
    {
        StripDropPopup.IsOpen = false;
        Rect shown = side switch
        {
            DropSide.Left => new Rect(rect.X, rect.Y, rect.Width / 2, rect.Height),
            DropSide.Right => new Rect(rect.X + (rect.Width / 2), rect.Y, rect.Width / 2, rect.Height),
            DropSide.Top => new Rect(rect.X, rect.Y, rect.Width, rect.Height / 2),
            DropSide.Bottom => new Rect(rect.X, rect.Y + (rect.Height / 2), rect.Width, rect.Height / 2),
            _ => rect,
        };

        DropHighlightBox.Width = Math.Max(1, shown.Width);
        DropHighlightBox.Height = Math.Max(1, shown.Height);
        Point screen = TabHostsGrid.PointToScreen(new Point(shown.X, shown.Y));
        double scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        DropHighlightPopup.HorizontalOffset = screen.X / scale;
        DropHighlightPopup.VerticalOffset = screen.Y / scale;
        DropHighlightPopup.IsOpen = true;
    }

    /// <summary>A bar at <paramref name="slot"/>, kept within the visible part of a scrolled strip.</summary>
    private void ShowStripMarker(GroupStrip strip, IAppTab dragged, int slot)
    {
        var others = new List<(double Left, double Right)>();
        foreach (TabInfo info in strip.Infos)
        {
            if (ReferenceEquals(info.View, dragged) ||
                strip.Items.ItemContainerGenerator.ContainerFromItem(info) is not FrameworkElement pill)
            {
                continue;
            }

            double left = pill.TranslatePoint(new Point(0, 0), strip.Items).X;
            others.Add((left, left + pill.ActualWidth));
        }

        double scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        Point at = strip.Items.PointToScreen(new Point(TabStripLayout.InsertX(others, slot), 0));
        double first = strip.Scroller.PointToScreen(new Point(0, 0)).X;
        double last = strip.Scroller.PointToScreen(new Point(strip.Scroller.ActualWidth, 0)).X;
        double x = Math.Clamp(at.X, first, Math.Max(first, last));
        StripDropBar.Height = Math.Max(1, strip.Items.ActualHeight);
        StripDropPopup.HorizontalOffset = (x / scale) - (StripDropBar.Width / 2);
        StripDropPopup.VerticalOffset = at.Y / scale;
        StripDropPopup.IsOpen = true;
    }

    private void MoveWithinGroup(TabGroup<IAppTab> group, int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= group.Tabs.Count || to >= group.Tabs.Count)
        {
            return;
        }

        Layout.Move(group.Tabs[from], group, to);
        SyncGroups();
        RequestStripLayout();
        RecordTabs();
    }

    /// <summary>Does nothing when the tab is already at that end of the strip.</summary>
    private void MoveActiveTab(int by)
    {
        if (_active is not null && TryGroupOf(_active) is { } group)
        {
            int at = group.IndexOf(_active);
            MoveWithinGroup(group, at, at + by);
        }
    }

    /// <summary>Ctrl+Alt with an arrow: the neighbouring group takes the keyboard.</summary>
    private void FocusGroup(DropSide side)
    {
        if (_active is null || TryGroupOf(_active) is not { } from)
        {
            return;
        }

        if (Layout.Neighbour(from, side, ContentSize)?.Front is { } front)
        {
            SelectTab(front);
        }
    }

    /// <summary>
    /// Ctrl+Alt+Shift with an arrow: the keyboard tab goes to the neighbouring group's end, or without one splits its
    /// group on that side, if usable. It keeps the keyboard.
    /// </summary>
    private void MoveTabToGroup(DropSide side)
    {
        if (_active is null || TryGroupOf(_active) is not { } from)
        {
            return;
        }

        IAppTab active = _active;
        if (Layout.Neighbour(from, side, ContentSize) is { } neighbour)
        {
            Layout.Move(active, neighbour, neighbour.Tabs.Count);
        }
        else if (Layout.CanSplit(from, side, ContentSize))
        {
            _ = Layout.SplitOff(active, from, side);
        }
        else
        {
            return;
        }

        SelectTab(active);
        RequestStripLayout();
        RecordTabs();
    }

    internal void JoinAllTabs()
    {
        if (_active is null || Layout.Groups.Count < 2 || TryGroupOf(_active) is null)
        {
            return;
        }

        Layout.Join(_active);
        SelectTab(_active);
        SyncGroups();
        RequestStripLayout();
        RecordTabs();
    }

    private void JoinTabsButton_Click(object sender, RoutedEventArgs e) => JoinAllTabs();
}
