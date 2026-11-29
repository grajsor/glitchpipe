using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// Drags a session row onto a folder header to move it there (PLAN.md 4.2): the
/// row's name follows the pointer as a ghost, the folder a drop would target is
/// highlighted, and the drop reports the session and the folder. The gesture is
/// the app's own (preview mouse events and capture, as the tab strip's), so the
/// tests can post it; Escape or losing the mouse cancels it, and a collapsed
/// folder under the pointer opens after the guide's hover delay.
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
    private readonly Action<SavedSession, string> _drop;
    private readonly Action<string> _expand;
    private readonly FrameworkElement _noFolderBar;
    private readonly DispatcherTimer _scrollTimer;
    private Point _lastPoint;
    private Point _lastBarPoint;
    private int _scrollDirection;
    private Border? _ghost;
    private ListBoxItem? _highlighted;
    private SavedSession? _session;
    private Point _start;
    private string _target = string.Empty;
    private string _hoverFolder = string.Empty;
    private DateTime _hoverSince;
    private bool _pressed;
    private bool _dragging;

    /// <param name="noFolderBar">Shown while dragging (over the filter): letting go on it takes the session out of its folder.</param>
    public SessionRowDrag(ListBox tree, Panel layer, FrameworkElement noFolderBar, Action<SavedSession, string> drop, Action<string> expand)
    {
        ArgumentNullException.ThrowIfNull(noFolderBar);
        _noFolderBar = noFolderBar;
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = SlowestScroll };
        _scrollTimer.Tick += OnScrollTick;
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(drop);
        ArgumentNullException.ThrowIfNull(expand);
        _tree = tree;
        _layer = layer;
        _drop = drop;
        _expand = expand;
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
        _session = null;
        DependencyObject? source = e.OriginalSource as DependencyObject;
        ListBoxItem? item = source is null ? null : ItemsControl.ContainerFromElement(_tree, source) as ListBoxItem;
        if (item?.DataContext is SessionTreeRow { Kind: SessionTreeRowKind.Session, Session: { } session })
        {
            _pressed = true;
            _session = session;
            _start = e.GetPosition(_tree);
            _target = session.Folder;
            DragTrace.Write($"row press name={session.Name} left={Mouse.LeftButton} captured={Mouse.Captured} start={_start}");
        }
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || _session is null)
        {
            return;
        }

        Point point = e.GetPosition(_tree);
        DragTrace.Write($"row move point={point} left={Mouse.LeftButton} captured={Mouse.Captured}");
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
        _dragging = true;
        var text = new TextBlock
        {
            Text = _session!.Name,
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
        _noFolderBar.Visibility = Visibility.Visible;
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
    /// What a drop here would do, shown by lighting exactly one target: the
    /// folder header a row or header means, or the "no folder" bar (on the bar,
    /// or on a session without a folder). Nowhere else lights up, and a drop
    /// there moves nothing. A collapsed folder opens after the hover delay.
    /// </summary>
    private void Aim(Point point, Point barPoint)
    {
        IReadOnlyList<SessionTreeRow> rows = Rows;
        DropArea area = Contains(_noFolderBar, barPoint) ? DropArea.NoFolderBar
            : Contains(_tree, point) ? DropArea.Tree
            : DropArea.Outside;
        int index = -1;
        if (area == DropArea.Tree && _tree.InputHitTest(point) is DependencyObject hit &&
            ItemsControl.ContainerFromElement(_tree, hit) is ListBoxItem item)
        {
            index = _tree.ItemContainerGenerator.IndexFromContainer(item);
        }

        string folder = SessionTree.DropTarget(rows, index, area, _session!.Folder);
        _target = folder;
        bool onTarget = area == DropArea.NoFolderBar || (area == DropArea.Tree && index >= 0);
        SessionTreeRow? header = onTarget && folder.Length > 0
            ? rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Folder &&
                string.Equals(row.Folder, folder, StringComparison.OrdinalIgnoreCase))
            : null;
        Highlight(header);
        LightBar(onTarget && folder.Length == 0);
        if (header is { Expanded: false } && !string.Equals(folder, _session?.Folder, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(folder, _hoverFolder, StringComparison.OrdinalIgnoreCase))
            {
                _hoverFolder = folder;
                _hoverSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - _hoverSince > ExpandDelay)
            {
                _hoverFolder = string.Empty;
                _expand(folder);
            }
        }
        else
        {
            _hoverFolder = string.Empty;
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
    }

    /// <summary>Near the tree's top or bottom edge a drag scrolls it, and aims again at what is now under the pointer.</summary>
    private void OnScrollTick(object? sender, EventArgs e)
    {
        if (!_dragging || _scrollDirection == 0 || FindScrollViewer(_tree) is not { } viewer)
        {
            return;
        }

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

        Aim(_lastPoint, _lastBarPoint);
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
        _highlighted = item;
    }

    private static void Drop(ListBoxItem item) => item.ClearValue(Control.BackgroundProperty);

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
            return;
        }

        e.Handled = true;
        SavedSession session = _session!;
        string target = _target;
        End();
        if (!string.Equals(session.Folder, target, StringComparison.OrdinalIgnoreCase))
        {
            _drop(session, target);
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
    }
}
