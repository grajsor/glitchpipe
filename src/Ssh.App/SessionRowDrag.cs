using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// Drags a session or a folder row to its place in the drawer (PLAN.md 4.2): the
/// row's name follows the pointer as a ghost, the target folder is lit or the
/// drop line shows where the row lands, and the drop reports the row and the
/// spot. The gesture is the app's own (preview mouse events and capture, as the
/// tab strip's), so the tests can post it; Escape or losing the mouse cancels
/// it, and a collapsed folder under the pointer opens after the guide's hover
/// delay.
/// </summary>
public sealed class SessionRowDrag
{
    private static readonly TimeSpan ExpandDelay = TimeSpan.FromMilliseconds(700);

    /// <summary>How close to the tree's top or bottom edge a drag scrolls it.</summary>
    private const double ScrollZone = 40;

    /// <summary>A row every 150 ms at the zone's inner edge, every 40 ms against the tree's edge.</summary>
    private static readonly TimeSpan SlowestScroll = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FastestScroll = TimeSpan.FromMilliseconds(40);

    private readonly ListBox _tree;
    private readonly Panel _layer;
    private readonly Func<bool> _filtered;
    private readonly Action<SessionTreeRow, DropSpot> _drop;
    private readonly Action<string> _expand;
    private readonly Action _refused;
    private readonly FrameworkElement _noFolderBar;
    private readonly DispatcherTimer _scrollTimer;
    private Point _lastPoint;
    private Point _lastBarPoint;
    private int _scrollDirection;
    private Border? _ghost;
    private ListBoxItem? _highlighted;
    private SessionTreeRow? _row;
    private SavedSession? _session;
    private DropSpot _spot;
    private TextBlock? _line;
    private Point _start;
    private string _hoverFolder = string.Empty;
    private DateTime _hoverSince;
    private bool _pressed;
    private bool _dragging;
    private bool _wasDrag; // this press became a drag or was refused as one: letting go is not a click

    /// <param name="noFolderBar">Shown while dragging (over the filter): letting go on it takes the session out of its folder.</param>
    /// <param name="filtered">Whether the drawer's filter has text: then only the folder changes, and no line shows.</param>
    /// <param name="drop">Where the dragged row was let go; never called with <see cref="DropKind.None"/>.</param>
    /// <param name="refused">Called once when a folder drag would start while the filter has text.</param>
    public SessionRowDrag(
        ListBox tree, Panel layer, FrameworkElement noFolderBar, Func<bool> filtered,
        Action<SessionTreeRow, DropSpot> drop, Action<string> expand, Action refused)
    {
        ArgumentNullException.ThrowIfNull(noFolderBar);
        _noFolderBar = noFolderBar;
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = SlowestScroll };
        _scrollTimer.Tick += OnScrollTick;
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(filtered);
        ArgumentNullException.ThrowIfNull(drop);
        ArgumentNullException.ThrowIfNull(expand);
        ArgumentNullException.ThrowIfNull(refused);
        _tree = tree;
        _layer = layer;
        _filtered = filtered;
        _drop = drop;
        _expand = expand;
        _refused = refused;
        tree.PreviewMouseLeftButtonDown += OnPress;
        tree.PreviewMouseMove += OnMove;
        tree.PreviewMouseLeftButtonUp += OnRelease;
        tree.LostMouseCapture += OnLostCapture;
        tree.PreviewKeyDown += OnKeyDown;
    }

    private IReadOnlyList<SessionTreeRow> Rows =>
        _tree.ItemsSource as IReadOnlyList<SessionTreeRow> ?? [];

    /// <summary>Ends a drag with nothing moved: a rebuild of the rows passes through here.</summary>
    public void Cancel()
    {
        if (!_dragging && !_pressed)
        {
            return;
        }

        bool captured = _dragging;
        _pressed = false;
        _dragging = false;
        Finish();
        if (captured && _tree.IsMouseCaptured)
        {
            _tree.ReleaseMouseCapture();
        }
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _pressed = false;
        _dragging = false;
        _row = null;
        _session = null;
        _wasDrag = false;
        DependencyObject? source = e.OriginalSource as DependencyObject;
        if (source is not null && (SessionDrawer.FindAncestor<ToggleButton>(source) is not null || SessionDrawer.FindAncestor<TextBox>(source) is not null))
        {
            return; // a folder's arrow or rename field: a click, never a drag
        }

        ListBoxItem? item = source is null ? null : ItemsControl.ContainerFromElement(_tree, source) as ListBoxItem;
        if (item?.DataContext is SessionTreeRow { Kind: SessionTreeRowKind.Session, Session: { } session } sessionRow)
        {
            _pressed = true;
            _row = sessionRow;
            _session = session;
            _start = e.GetPosition(_tree);
            DragTrace.Write($"row press name={session.Name} left={Mouse.LeftButton} captured={Mouse.Captured} start={_start}");
        }
        else if (item?.DataContext is SessionTreeRow { Kind: SessionTreeRowKind.Folder } folderRow)
        {
            _pressed = true;
            _row = folderRow;
            _start = e.GetPosition(_tree);
            DragTrace.Write($"folder press name={folderRow.Folder} left={Mouse.LeftButton} captured={Mouse.Captured} start={_start}");
        }
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || _row is null)
        {
            return;
        }

        Point point = e.GetPosition(_tree);
        if (DragTrace.On)
        {
            DragTrace.Write($"row move point={point} left={Mouse.LeftButton} captured={Mouse.Captured}");
        }
        if (!_dragging)
        {
            if (Math.Abs(point.Y - _start.Y) <= SystemParameters.MinimumVerticalDragDistance &&
                Math.Abs(point.X - _start.X) <= SystemParameters.MinimumHorizontalDragDistance)
            {
                return;
            }

            BeginDrag();
            if (!_dragging)
            {
                return;
            }
        }

        e.Handled = true;
        Follow(e.GetPosition(_layer));
        _lastPoint = point;
        _lastBarPoint = e.GetPosition(_noFolderBar);
        (int direction, TimeSpan interval) = point.X < 0 || point.X >= _tree.ActualWidth
            ? (0, SlowestScroll)
            : AutoScroll(point.Y, _tree.ActualHeight);
        _scrollDirection = direction;
        if (direction != 0 && _scrollTimer.Interval != interval)
        {
            _scrollTimer.Interval = interval;
        }

        Aim(_lastPoint, _lastBarPoint);
    }

    private void BeginDrag()
    {
        if (_row is null)
        {
            return;
        }

        _wasDrag = true;
        if (_row.Kind == SessionTreeRowKind.Folder && _filtered())
        {
            _refused();
            _pressed = false;
            return;
        }

        _dragging = true;
        string name = _row.Kind == SessionTreeRowKind.Folder ? _row.Folder : _session!.Name;
        var text = new TextBlock
        {
            Text = name,
            Foreground = (Brush)_layer.FindResource("Bright"),
            FontFamily = _tree.FontFamily,
            FontSize = 12,
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(text, "DrawerDragGhost");
        _ghost = new Border
        {
            Style = (Style)_layer.FindResource("DrawerDragGhost"),
            Child = text,
        };
        _layer.Children.Add(_ghost);
        // Rows show only the drop target while dragging, not the hover colour.
        _tree.Tag = DraggingTag;
        _noFolderBar.Visibility = _row.Kind == SessionTreeRowKind.Folder ? Visibility.Collapsed : Visibility.Visible;
        _scrollTimer.Start();
        _ = _tree.CaptureMouse();
        DragTrace.Write($"row begin capture={_tree.IsMouseCaptured} left={Mouse.LeftButton} bar={_noFolderBar.Visibility}/{_noFolderBar.IsVisible}");
    }

    private void Follow(Point point)
    {
        if (_ghost is null)
        {
            return;
        }

        Canvas.SetLeft(_ghost, point.X + 12);
        Canvas.SetTop(_ghost, point.Y + 8);
    }

    /// <summary>The tree's <c>Tag</c> while a drag runs; the row template hides its hover colour on it.</summary>
    public const string DraggingTag = "dragging";

    /// <summary>
    /// What a drop here would do, shown by lighting one target (the folder
    /// header a row or header means, or the "no folder" bar) or by the line
    /// between two rows. Nowhere else shows anything, and a drop there moves
    /// nothing. A collapsed folder opens after the hover delay.
    /// </summary>
    private void Aim(Point point, Point barPoint)
    {
        if (_row is null)
        {
            return;
        }

        IReadOnlyList<SessionTreeRow> rows = Rows;
        DropArea area = Contains(_noFolderBar, barPoint) ? DropArea.NoFolderBar
            : Contains(_tree, point) ? DropArea.Tree
            : DropArea.Outside;
        int index = -1;
        double fraction = 0.5;
        ListBoxItem? pointerRow = null;
        if (area == DropArea.Tree && _tree.InputHitTest(point) is DependencyObject hit &&
            ItemsControl.ContainerFromElement(_tree, hit) is ListBoxItem item)
        {
            index = _tree.ItemContainerGenerator.IndexFromContainer(item);
            pointerRow = item;
            Rect bounds = RowBounds(item, _tree);
            if (bounds.Height > 0)
            {
                fraction = Math.Clamp((point.Y - bounds.Top) / bounds.Height, 0, 1);
            }
        }

        bool folder = _row.Kind == SessionTreeRowKind.Folder;
        DropSpot spot;
        if (folder)
        {
            spot = SessionTree.FolderDrop(rows, index, fraction, area, _row.Folder);
        }
        else if (_filtered())
        {
            spot = FilteredSpot(rows, index, area);
        }
        else
        {
            spot = SessionTree.SessionDrop(rows, index, fraction, area, _session!);
        }

        _spot = spot;
        SessionTreeRow? header = !folder && spot.Kind == DropKind.Into && spot.Folder.Length > 0 ? HeaderOf(rows, spot.Folder) : null;
        Highlight(header);
        LightBar(!folder && spot.Kind == DropKind.Into && spot.Folder.Length == 0);
        ShowLine(rows, spot, pointerRow, index);
        if (!folder && header is { Expanded: false } && !string.Equals(spot.Folder, _session!.Folder, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(spot.Folder, _hoverFolder, StringComparison.OrdinalIgnoreCase))
            {
                _hoverFolder = spot.Folder;
                _hoverSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - _hoverSince > ExpandDelay)
            {
                _hoverFolder = string.Empty;
                _expand(spot.Folder);
            }
        }
        else
        {
            _hoverFolder = string.Empty;
        }
    }

    /// <summary>While the filter has text, only the folder changes; the line would be ambiguous.</summary>
    private DropSpot FilteredSpot(IReadOnlyList<SessionTreeRow> rows, int index, DropArea area)
    {
        string folder = SessionTree.DropTarget(rows, index, area, _session!.Folder);
        bool onTarget = area == DropArea.NoFolderBar || (area == DropArea.Tree && index >= 0);
        return !onTarget || string.Equals(folder, _session.Folder, StringComparison.OrdinalIgnoreCase)
            ? DropSpot.None
            : new DropSpot(DropKind.Into, folder, -1, -1);
    }

    private static SessionTreeRow? HeaderOf(IReadOnlyList<SessionTreeRow> rows, string folder) =>
        rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Folder &&
            string.Equals(row.Folder, folder, StringComparison.OrdinalIgnoreCase));

    private static Rect RowBounds(ListBoxItem item, UIElement relativeTo)
    {
        Point at = item.TranslatePoint(new Point(0, 0), relativeTo);
        return new Rect(at, new Size(item.ActualWidth, item.ActualHeight));
    }

    /// <summary>
    /// The line a <see cref="DropKind.Between"/> drop shows: 2 px of <c>Acc</c>
    /// on the edge it means, 10 px inside the row at the left (26 px for a
    /// place inside a folder) and 8 px at the right.
    /// </summary>
    private void ShowLine(IReadOnlyList<SessionTreeRow> rows, DropSpot spot, ListBoxItem? pointerRow, int index)
    {
        if (spot.Kind != DropKind.Between || spot.Line < 0)
        {
            HideLine();
            return;
        }

        double? rowTop = spot.Line < rows.Count && _tree.ItemContainerGenerator.ContainerFromIndex(spot.Line) is ListBoxItem row
            ? RowBounds(row, _layer).Top
            : null;
        double? previousBottom = spot.Line > 0 && _tree.ItemContainerGenerator.ContainerFromIndex(spot.Line - 1) is ListBoxItem previous
            ? RowBounds(previous, _layer).Bottom
            : null;
        Point treeAt = _tree.TranslatePoint(new Point(0, 0), _layer);
        double top = LineTop(rowTop, previousBottom, spot.Line <= index, treeAt.Y, treeAt.Y + _tree.ActualHeight);
        if (pointerRow is null)
        {
            HideLine();
            return;
        }

        Rect bounds = RowBounds(pointerRow, _layer);
        double inset = spot.Folder.Length > 0 ? 26 : 10;
        if (_line is null)
        {
            _line = new TextBlock
            {
                IsHitTestVisible = false,
                FontSize = 2,
                LineHeight = 2,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_line, "DrawerDropLine");
            _line.SetResourceReference(TextBlock.BackgroundProperty, "Acc");
            _layer.Children.Add(_line);
        }

        _line.Width = Math.Max(0, bounds.Width - (inset + 8));
        _line.Height = 2;
        Canvas.SetLeft(_line, bounds.Left + inset);
        Canvas.SetTop(_line, top);
    }

    private void HideLine()
    {
        if (_line is not null)
        {
            _layer.Children.Remove(_line);
            _line = null;
        }
    }

    private static bool Contains(FrameworkElement element, Point point) =>
        element.IsVisible && point.X >= 0 && point.Y >= 0 && point.X < element.ActualWidth && point.Y < element.ActualHeight;

    private void LightBar(bool lit)
    {
        if (lit)
        {
            _noFolderBar.SetResourceReference(Border.BackgroundProperty, "RowSel");
        }
        else
        {
            _noFolderBar.ClearValue(Border.BackgroundProperty);
        }

        if (_noFolderBar is Border { Child: TextBlock text })
        {
            text.SetResourceReference(TextBlock.ForegroundProperty, lit ? "SelFg" : "Fg");
        }
    }

    /// <summary>
    /// Near the tree's top or bottom edge a drag scrolls it, and every tick aims
    /// again: a pointer held still on a closed folder must open it, and a list
    /// that scrolled must mean the row now under the pointer.
    /// </summary>
    private void OnScrollTick(object? sender, EventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        if (_scrollDirection != 0 && FindScrollViewer(_tree) is { } viewer)
        {
            // One row per tick: the list scrolls by items, not pixels, so an
            // offset step of 6 was six rows at a time and jumped to the end.
            if (_scrollDirection < 0)
            {
                viewer.LineUp();
            }
            else
            {
                viewer.LineDown();
            }

            _tree.UpdateLayout();
        }

        Aim(_lastPoint, _lastBarPoint);
    }

    /// <summary>
    /// The top of the 2 px drop line: 1 px above the edge, kept inside the
    /// list. The edge is the row's top, else the previous row's bottom, else
    /// the list's top or bottom (by <paramref name="above"/>).
    /// </summary>
    public static double LineTop(double? rowTop, double? previousBottom, bool above, double treeTop, double treeBottom)
    {
        double edge = rowTop ?? previousBottom ?? (above ? treeTop : treeBottom);
        return Math.Clamp(edge - 1, treeTop, treeBottom - 2);
    }

    /// <summary>
    /// Whether a drag held at <paramref name="y"/> (DIP from the list's top) in a
    /// list <paramref name="height"/> tall scrolls it, which way, and how often a
    /// row: within 40 DIP of the top or bottom edge, faster the deeper in (150 ms
    /// at the zone's inner edge, 40 ms against the list's edge); outside the
    /// list, or between the zones, not at all.
    /// </summary>
    public static (int Direction, TimeSpan Interval) AutoScroll(double y, double height)
    {
        if (y < 0 || y >= height)
        {
            return (0, SlowestScroll);
        }

        (int direction, double distance) = y <= ScrollZone ? (-1, y)
            : height - y <= ScrollZone ? (1, height - y)
            : (0, ScrollZone);
        if (direction == 0)
        {
            return (0, SlowestScroll);
        }

        double depth = (ScrollZone - distance) / ScrollZone; // 0 at the inner edge, 1 at the list's edge
        double ms = SlowestScroll.TotalMilliseconds - (depth * (SlowestScroll.TotalMilliseconds - FastestScroll.TotalMilliseconds));
        return (direction, TimeSpan.FromMilliseconds(ms));
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindScrollViewer(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private void Highlight(SessionTreeRow? row)
    {
        if (_highlighted is not null)
        {
            Drop(_highlighted);
            _highlighted = null;
        }

        if (row is null || _tree.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem item)
        {
            return;
        }

        item.Background = (Brush)_tree.FindResource("RowSel");
        item.Tag = "drop";
        _highlighted = item;
    }

    private static void Drop(ListBoxItem item)
    {
        item.ClearValue(Control.BackgroundProperty);
        item.ClearValue(FrameworkElement.TagProperty);
    }

    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        DragTrace.Write($"row release dragging={_dragging} left={Mouse.LeftButton}");

        if (!_dragging)
        {
            _pressed = false;
            if (_wasDrag)
            {
                e.Handled = true;
                if (_tree.IsMouseCaptured)
                {
                    _tree.ReleaseMouseCapture();
                }
            }

            return;
        }

        e.Handled = true;
        SessionTreeRow row = _row!;
        DropSpot spot = _spot;
        End();
        if (spot.Kind != DropKind.None)
        {
            _drop(row, spot);
        }
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        DragTrace.Write($"row lost capture source={e.OriginalSource} dragging={_dragging} left={Mouse.LeftButton}");

        // Before a drag, a lost capture ends the press. Once dragging, only the
        // tree's own loss (Alt+Tab, the window going away) cancels it: a row
        // that loses the capture when the tree takes it must not stop the
        // ghost following the pointer (the tab strip's 3d2dd40 rule).
        if (!_dragging)
        {
            _pressed = false;
            return;
        }

        if (!ReferenceEquals(e.OriginalSource, _tree))
        {
            return;
        }

        Cancel();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_dragging && e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
    }

    private void End()
    {
        _pressed = false;
        _dragging = false;
        Finish();
        if (_tree.IsMouseCaptured)
        {
            _tree.ReleaseMouseCapture();
        }
    }

    private void Finish()
    {
        _hoverFolder = string.Empty;
        _scrollTimer.Stop();
        _scrollDirection = 0;
        _tree.ClearValue(FrameworkElement.TagProperty);
        LightBar(false);
        _noFolderBar.Visibility = Visibility.Collapsed;
        HideLine();
        if (_highlighted is not null)
        {
            Drop(_highlighted);
            _highlighted = null;
        }

        if (_ghost is not null)
        {
            _layer.Children.Remove(_ghost);
            _ghost = null;
        }

        _session = null;
        _row = null;
        _spot = DropSpot.None;
    }
}
