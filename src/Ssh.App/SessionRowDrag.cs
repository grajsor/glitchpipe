using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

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

    private readonly ListBox _tree;
    private readonly Panel _layer;
    private readonly Action<SavedSession, string> _drop;
    private readonly Action<string> _expand;
    private Border? _ghost;
    private ListBoxItem? _highlighted;
    private SavedSession? _session;
    private Point _start;
    private string _target = string.Empty;
    private string _hoverFolder = string.Empty;
    private DateTime _hoverSince;
    private bool _pressed;
    private bool _dragging;

    public SessionRowDrag(ListBox tree, Panel layer, Action<SavedSession, string> drop, Action<string> expand)
    {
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
        }
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || _session is null)
        {
            return;
        }

        Point point = e.GetPosition(_tree);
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
        Aim(point);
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
        _ = _tree.CaptureMouse();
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

    /// <summary>The folder under the pointer, highlighted; a collapsed one opens after the hover delay.</summary>
    private void Aim(Point point)
    {
        IReadOnlyList<SessionTreeRow> rows = Rows;
        DependencyObject? hit = _tree.InputHitTest(point) as DependencyObject;
        ListBoxItem? item = hit is null ? null : ItemsControl.ContainerFromElement(_tree, hit) as ListBoxItem;
        int index = item is null ? -1 : _tree.ItemContainerGenerator.IndexFromContainer(item);
        bool inside = point.X >= 0 && point.Y >= 0 && point.X < _tree.ActualWidth && point.Y < _tree.ActualHeight;
        string folder = SessionTree.DropTarget(rows, index, inside, _session!.Folder);
        if (folder != _target)
        {
            _target = folder;
        }

        SessionTreeRow? header = rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Folder &&
            string.Equals(row.Folder, folder, StringComparison.OrdinalIgnoreCase));
        Highlight(inside ? header : null);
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
