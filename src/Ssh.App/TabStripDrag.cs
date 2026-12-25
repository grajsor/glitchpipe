using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;

namespace Ssh.App;

/// <summary>What a pill drag that leaves its strip does: the window decides and places it (PLAN.md 7).</summary>
public interface ITabDragSink
{
    /// <summary>The pointer is over a group: shows where the tab would land; false when the side is refused.</summary>
    bool Over(IAppTab tab, Point screenPoint);

    /// <summary>The drag ends over a group: move the tab or split the group there.</summary>
    void Drop(IAppTab tab);

    /// <summary>The gesture ended without a drop.</summary>
    void Cancel();

    /// <summary>The gesture ended in the strip, moved or put back: the pressed pill still has the keyboard.</summary>
    void Ended();

    /// <summary>Whether <paramref name="screenPoint"/> is over a strip other than <paramref name="strip"/> (the title bar's segments sit side by side).</summary>
    bool OverAnotherStrip(ItemsControl strip, Point screenPoint);
}

/// <summary>
/// Drags a tab pill along the strip to reorder the tabs (PLAN.md 7). A left
/// press that moves past Windows' drag distance becomes a
/// drag: the pressed pill follows the pointer, the others slide aside, and the
/// drop calls <c>move(from, to)</c> once. A shorter press stays an ordinary
/// click; a press on a pill's × never drags; losing the capture, or a tab
/// opened or closed meanwhile, puts everything back. The slot arithmetic is in
/// <see cref="TabReorder"/>.
/// </summary>
public sealed class TabStripDrag
{
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(150));

    private readonly ItemsControl _strip;
    private readonly Action<int, int> _move;
    private readonly Func<int, IAppTab>? _tabAt;
    private readonly ITabDragSink? _sink;
    private bool _overGroups;
    private FrameworkElement[] _containers = [];
    private TranslateTransform[] _transforms = [];
    private double[] _widths = [];
    private Point _start;
    private double _left;
    private double _stripWidth;
    private int _from;
    private int _target;
    private bool _pressed;
    private bool _dragging;
    private bool _settling;
    private int _generation;

    /// <param name="move">A reorder within the strip.</param>
    /// <param name="tabAt">The tab at a strip index, for a drag that leaves the strip (PLAN.md 7, tab groups).</param>
    /// <param name="sink">Where a drag that leaves the strip goes.</param>
    public TabStripDrag(ItemsControl strip, Action<int, int> move, Func<int, IAppTab>? tabAt = null, ITabDragSink? sink = null)
    {
        ArgumentNullException.ThrowIfNull(strip);
        ArgumentNullException.ThrowIfNull(move);
        _strip = strip;
        _move = move;
        _tabAt = tabAt;
        _sink = sink;
        strip.PreviewMouseLeftButtonDown += OnPress;
        strip.PreviewMouseMove += OnMove;
        strip.PreviewMouseLeftButtonUp += OnRelease;
        strip.LostMouseCapture += OnLostCapture;
        ((INotifyCollectionChanged)strip.Items).CollectionChanged += OnItemsChanged;
    }

    private static bool Animated => SystemParameters.ClientAreaAnimation;

    private static DependencyObject? Parent(DependencyObject element) =>
        element is Visual or Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

    private static bool IsPillButton(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is Button button)
            {
                return AutomationProperties.GetAutomationId(button) is "TabCloseButton" or "TabInputButton";
            }

            current = Parent(current);
        }

        return false;
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (_settling)
        {
            e.Handled = true; // a press during the drop's slide is not a click
            return;
        }

        DependencyObject? source = e.OriginalSource as DependencyObject;
        if (source is null || IsPillButton(source))
        {
            return;
        }

        DependencyObject? container = ItemsControl.ContainerFromElement(_strip, source);
        int index = container is null ? -1 : _strip.ItemContainerGenerator.IndexFromContainer(container);
        if (index < 0 || index >= _strip.Items.Count)
        {
            return;
        }

        _pressed = true;
        _dragging = false;
        _from = index;
        _target = index;
        _start = e.GetPosition(_strip);
        DragTrace.Write($"tab press index={index} left={Mouse.LeftButton} captured={Mouse.Captured} start={_start}");
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed)
        {
            return;
        }

        double offset = e.GetPosition(_strip).X - _start.X;
        if (DragTrace.On)
        {
            DragTrace.Write($"tab move offset={offset:0.0} left={Mouse.LeftButton} captured={Mouse.Captured}");
        }
        if (!_dragging)
        {
            Point moved = e.GetPosition(_strip);
            bool away = Math.Abs(offset) > SystemParameters.MinimumHorizontalDragDistance ||
                moved.Y < -_strip.ActualHeight || moved.Y > (_strip.ActualHeight * 2);
            if (!away)
            {
                return;
            }

            if (!BeginDrag())
            {
                _pressed = false;
                return;
            }
        }

        // Over another group: the drag becomes a group drop (PLAN.md 7), and the
        // pills stay where they are.
        if (_sink is not null && _tabAt is not null && LeavesTheStrip(e))
        {
            _overGroups = true;
            foreach (TranslateTransform transform in _transforms)
            {
                transform.X = 0;
            }

            e.Handled = true;
            _ = _sink.Over(_tabAt(_from), _strip.PointToScreen(e.GetPosition(_strip)));
            return;
        }

        if (_overGroups)
        {
            _overGroups = false;
            _sink?.Cancel();
        }

        e.Handled = true;
        _transforms[_from].X = Math.Clamp(offset, -_left, Math.Max(0, _stripWidth - _left - _widths[_from]));
        int target = TabReorder.TargetIndex(_widths, _from, _transforms[_from].X);
        if (target == _target)
        {
            return;
        }

        _target = target;
        for (int i = 0; i < _transforms.Length; i++)
        {
            if (i != _from)
            {
                Slide(i, TabReorder.Shift(_widths, _from, target, i));
            }
        }
    }

    /// <summary>
    /// True when the pointer is more than the strip's height above or below it,
    /// or that far past either end of the part of the strip on screen and over
    /// another group's strip: the strips of the title bar's groups sit side by
    /// side (PLAN.md 7). Past an end over anything else (the app's icon, the
    /// title bar's free room) it is still a reorder, and the pill stops at that
    /// end: a drag past the first pill lands first (2026-12-14: it became a
    /// drop onto nothing, since the strip is only as wide as its pills).
    /// </summary>
    private bool LeavesTheStrip(MouseEventArgs e)
    {
        Point at = e.GetPosition(_strip);
        double slack = Math.Max(_strip.ActualHeight, 32);
        if (at.Y < -slack || at.Y > _strip.ActualHeight + slack)
        {
            return true;
        }

        FrameworkElement shown = _viewport ??= FindViewport(_strip);
        Point along = e.GetPosition(shown);
        if (along.X >= -slack && along.X <= shown.ActualWidth + slack)
        {
            return false;
        }

        return _sink is not null && _sink.OverAnotherStrip(_strip, _strip.PointToScreen(at));
    }

    private FrameworkElement? _viewport;

    private static FrameworkElement FindViewport(FrameworkElement strip)
    {
        for (DependencyObject? node = strip; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollViewer viewer)
            {
                return viewer;
            }
        }

        return strip;
    }

    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        DragTrace.Write($"tab release dragging={_dragging} left={Mouse.LeftButton}");

        // Every release ends the press. A click (no drag) that left it set
        // made the next hover along the strip, no button held, a drag.
        if (!_dragging)
        {
            _pressed = false;
            return;
        }

        e.Handled = true; // the pill's Click must not run after a drag
        _pressed = false;
        _dragging = false;
        _settling = true;
        int from = _from;
        int to = _target;
        _strip.ReleaseMouseCapture();
        if (_overGroups)
        {
            _overGroups = false;
            _settling = false;
            foreach (TranslateTransform transform in _transforms)
            {
                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.X = 0;
            }

            Panel.SetZIndex(_containers[from], 0);
            if (_tabAt is not null)
            {
                _sink?.Drop(_tabAt(_from));
            }

            return;
        }

        if (!Animated)
        {
            Finish(from, to);
            return;
        }

        var animation = new DoubleAnimation(TabReorder.SlotOffset(_widths, from, to), SlideDuration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        int generation = _generation;
        animation.Completed += (_, _) =>
        {
            if (generation == _generation)
            {
                Finish(from, to);
            }
        };
        _transforms[from].BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        DragTrace.Write($"tab lost capture source={e.OriginalSource} dragging={_dragging} left={Mouse.LeftButton}");

        // Before a drag, the pill's button losing the capture ends the press
        // (its release, or the press taken away), even when the release itself
        // never reached the strip.
        if (!_dragging)
        {
            _pressed = false;
            return;
        }

        // The pill's own button loses the capture when the strip takes it (the
        // drag has begun by then); only the strip's loss (Alt+Tab, the window
        // going away) cancels the drag.
        if (!ReferenceEquals(e.OriginalSource, _strip) || _settling)
        {
            return;
        }

        _pressed = false;
        _dragging = false;
        _settling = true;
        int from = _from;
        if (_overGroups)
        {
            _overGroups = false;
            _sink?.Cancel();
        }

        if (!Animated)
        {
            Finish(from, from);
            return;
        }

        for (int i = 0; i < _transforms.Length; i++)
        {
            if (i != from)
            {
                Slide(i, 0);
            }
        }

        var animation = new DoubleAnimation(0, SlideDuration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        int generation = _generation;
        animation.Completed += (_, _) =>
        {
            if (generation == _generation)
            {
                Finish(from, from);
            }
        };
        _transforms[from].BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// A tab opened or closed (Ctrl+Shift+T/W, a startup session, Duplicate
    /// tab) while a pill is pressed, held or settling: the measured places are
    /// stale, so the gesture ends with nothing moved. The window's own
    /// <c>move</c> raises this too, after the gesture has finished.
    /// </summary>
    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_pressed && !_dragging && !_settling)
        {
            return;
        }

        _generation++; // a drop or cancel slide still running finishes nothing
        bool captured = _dragging;
        bool overGroups = _overGroups;
        _pressed = false;
        _dragging = false;
        _settling = false;
        _overGroups = false;
        foreach (TranslateTransform transform in _transforms)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }

        foreach (FrameworkElement container in _containers)
        {
            Panel.SetZIndex(container, 0);
        }

        if (overGroups)
        {
            _sink?.Cancel();
        }

        if (captured)
        {
            _strip.ReleaseMouseCapture();
        }
    }

    /// <summary>True while a pill is being dragged.</summary>
    public bool IsDragging => _dragging || _overGroups;

    /// <summary>Escape during a drag: the gesture ends and nothing moves (PLAN.md 7).</summary>
    public void Cancel()
    {
        if (!_pressed && !_dragging && !_overGroups)
        {
            return;
        }

        bool captured = _dragging;
        _pressed = false;
        _dragging = false;
        _settling = false;
        _overGroups = false;
        _generation++;
        foreach (TranslateTransform transform in _transforms)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }

        foreach (FrameworkElement container in _containers)
        {
            Panel.SetZIndex(container, 0);
        }

        _sink?.Cancel();
        if (captured)
        {
            _strip.ReleaseMouseCapture();
        }

        _sink?.Ended();
    }

    /// <summary>
    /// Measures the strip and gives every container a transform. False while
    /// the containers are not all generated yet: the press stays a click.
    /// </summary>
    private bool BeginDrag()
    {
        int count = _strip.Items.Count;
        var containers = new FrameworkElement[count];
        var widths = new double[count];
        double left = 0;
        for (int i = 0; i < count; i++)
        {
            if (_strip.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
            {
                return false;
            }

            containers[i] = container;
            widths[i] = container.ActualWidth;
            if (i < _from)
            {
                left += widths[i];
            }
        }

        _containers = containers;
        _widths = widths;
        _left = left;
        _stripWidth = _strip.ActualWidth;
        _transforms = new TranslateTransform[count];
        for (int i = 0; i < count; i++)
        {
            var transform = new TranslateTransform();
            containers[i].RenderTransform = transform;
            _transforms[i] = transform;
        }

        Panel.SetZIndex(containers[_from], 1);
        _dragging = true;
        _ = _strip.CaptureMouse();
        DragTrace.Write($"tab begin index={_from} capture={_strip.IsMouseCaptured} left={Mouse.LeftButton}");
        return true;
    }

    private void Slide(int index, double x)
    {
        TranslateTransform transform = _transforms[index];
        if (!Animated)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = x;
            return;
        }

        var animation = new DoubleAnimation(x, SlideDuration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        transform.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void Finish(int from, int to)
    {
        for (int i = 0; i < _transforms.Length; i++)
        {
            _transforms[i].BeginAnimation(TranslateTransform.XProperty, null);
            _transforms[i].X = 0;
        }

        Panel.SetZIndex(_containers[from], 0);
        _settling = false;
        if (to != from)
        {
            _move(from, to);
        }

        _sink?.Ended();
    }
}
