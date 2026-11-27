using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace Ssh.App;

public enum OverlayKind
{
    /// <summary>Slides in from the area's left edge, as tall as the area, light-dismissed.</summary>
    Drawer,

    /// <summary>At the area's top-left, its content's size, light-dismissed, no animation.</summary>
    Card,

    /// <summary>Covers the area, not light-dismissed, follows the window.</summary>
    Sheet,
}

/// <summary>
/// A popup over the window's content area (PLAN.md 4.2). The terminal and the
/// remote desktop are native windows WPF cannot draw over, so the session
/// drawer, the settings card and the import/export sheets are top-level popup
/// windows placed over the area: opening one never resizes a session.
/// </summary>
public sealed class Overlay
{
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(150));

    private readonly Window _window;
    private readonly FrameworkElement _area;
    private readonly FrameworkElement _content;
    private readonly OverlayKind _kind;
    private readonly Popup _popup;
    private IntPtr _popupHandle;
    private bool _open;
    private bool _hiddenWhileMinimized;
    private int _generation;
    private double _nudge;

    public Overlay(Window window, FrameworkElement area, FrameworkElement content, OverlayKind kind)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(content);
        _window = window;
        _area = area;
        _content = content;
        _kind = kind;
        _popup = new Popup
        {
            Child = content,
            PlacementTarget = area,
            Placement = PlacementMode.Relative,
            AllowsTransparency = true,
            // Closing is ours (below): a drawer or card closes on a press
            // outside it, keeping the click itself.
            StaysOpen = true,
        };
        content.PreviewKeyDown += OnContentPreviewKeyDown;
        content.KeyDown += OnContentKeyDown;
    }

    public bool IsOpen => _open;

    /// <summary>Raised once each time the overlay closes, however it closed.</summary>
    public event Action? Closed;

    /// <summary>
    /// Elements whose presses do not light-dismiss a drawer or card: the header
    /// button that toggles the drawer closes it itself, so its own press must
    /// not close and reopen it.
    /// </summary>
    public Func<DependencyObject, bool>? KeepOpenOn { get; set; }

    /// <summary>The app's own keys, handled while the overlay has the keyboard.</summary>
    public Func<KeyEventArgs, bool>? Shortcuts { get; set; }

    /// <summary>
    /// Gives the popup window the Win32 keyboard after its content has taken
    /// WPF's focus. WPF alone moves only its own focus, and a native terminal
    /// that had the keyboard would keep the user's keystrokes; a popup is a
    /// window of its own. Deferred, so the content is laid out and focused.
    /// </summary>
    public void TakeKeyboard() =>
        _ = _window.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_open && PresentationSource.FromVisual(_content) is HwndSource source && source.Handle != IntPtr.Zero)
            {
                _ = SetFocus(source.Handle);
            }
        });

    public void Open()
    {
        if (_open)
        {
            return;
        }

        _open = true;
        _generation++; // a slide-out still running hides nothing now
        _content.LayoutUpdated += OnPopupLayout;
        Place();
        _popup.IsOpen = true;
        _window.LocationChanged += OnWindowMoved;
        _window.SizeChanged += OnWindowResized;
        _window.StateChanged += OnWindowStateChanged;
        _window.Deactivated += OnWindowDeactivated;
        _window.PreviewMouseDown += OnWindowPress;
        if (_kind != OverlayKind.Sheet)
        {
            ComponentDispatcher.ThreadFilterMessage += OnThreadMessage;
        }

        if (_kind == OverlayKind.Drawer && SystemParameters.ClientAreaAnimation)
        {
            var slide = new TranslateTransform(-_content.Width, 0);
            _content.RenderTransform = slide;
            slide.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(0, SlideDuration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                });
        }
    }

    /// <summary>
    /// Closes the overlay. A drawer slides out the way it came, over 150 ms
    /// (at once with Windows' animations off); it is closed from the first
    /// moment, only still visible while it slides.
    /// </summary>
    public void Close() => Close(slide: true);

    /// <summary>The window moved, resized, minimized or lost activation: gone at once, no slide over another app.</summary>
    private void CloseNow() => Close(slide: false);

    private void Close(bool slide)
    {
        if (!_open)
        {
            return;
        }

        _open = false;
        _hiddenWhileMinimized = false;
        _content.LayoutUpdated -= OnPopupLayout;
        _popupHandle = IntPtr.Zero;
        int generation = ++_generation;
        if (slide && _kind == OverlayKind.Drawer && SystemParameters.ClientAreaAnimation && _popup.IsOpen)
        {
            var slideOut = new TranslateTransform(0, 0);
            _content.RenderTransform = slideOut;
            var animation = new DoubleAnimation(-_content.Width, SlideDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            };
            animation.Completed += (_, _) =>
            {
                if (generation == _generation)
                {
                    _popup.IsOpen = false;
                    _content.RenderTransform = Transform.Identity;
                }
            };
            slideOut.BeginAnimation(TranslateTransform.XProperty, animation);
        }
        else
        {
            _popup.IsOpen = false;
            _content.RenderTransform = Transform.Identity;
        }

        _window.LocationChanged -= OnWindowMoved;
        _window.SizeChanged -= OnWindowResized;
        _window.StateChanged -= OnWindowStateChanged;
        _window.Deactivated -= OnWindowDeactivated;
        _window.PreviewMouseDown -= OnWindowPress;
        ComponentDispatcher.ThreadFilterMessage -= OnThreadMessage;
        Closed?.Invoke();
    }

    /// <summary>The drawer is the area's left edge and height, 300 wide; a sheet covers the area; a card keeps its size.</summary>
    private void Place()
    {
        switch (_kind)
        {
            case OverlayKind.Drawer:
                _content.Width = 300;
                _content.Height = Math.Max(0, _area.ActualHeight);
                break;
            case OverlayKind.Sheet:
                _content.Width = Math.Max(0, _area.ActualWidth);
                _content.Height = Math.Max(0, _area.ActualHeight);
                break;
            default:
                _content.MaxHeight = Math.Max(0, _area.ActualHeight);
                break;
        }

        Reposition();
    }

    /// <summary>Makes the popup place itself again after the window or the area moved.</summary>
    private void Reposition()
    {
        _nudge = _nudge == 0 ? 0.1 : 0;
        _popup.HorizontalOffset = _nudge;
        _popup.VerticalOffset = _nudge;
    }

    private void OnPopupLayout(object? sender, EventArgs e)
    {
        if (_open)
        {
            _popupHandle = PresentationSource.FromVisual(_content) is HwndSource source ? source.Handle : IntPtr.Zero;
        }
    }

    /// <summary>
    /// Gives the popup window the Win32 keyboard focus: WPF would otherwise
    /// move only its own focus, and a native terminal (which had the keyboard)
    /// would keep the user's keystrokes.
    /// </summary>
    private void Activate()
    {
        if (_open && PresentationSource.FromVisual(_content) is HwndSource source && source.Handle != IntPtr.Zero)
        {
            _ = SetFocus(source.Handle);
        }
    }

    /// <summary>Escape closes a drawer or card; a field that handled it keeps the overlay open.</summary>
    private void OnContentKeyDown(object sender, KeyEventArgs e)
    {
        if (_kind == OverlayKind.Sheet || e.Key != Key.Escape || e.Handled)
        {
            return;
        }

        e.Handled = true;
        Close();
    }

    private void OnContentPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Shortcuts is { } shortcuts && shortcuts(e))
        {
            e.Handled = true;
        }
    }

    private void OnWindowPress(object sender, MouseButtonEventArgs e)
    {
        if (_kind == OverlayKind.Sheet)
        {
            return;
        }

        if (KeepOpenOn is { } keep && e.OriginalSource is DependencyObject source && keep(source))
        {
            return;
        }

        Close();
    }

    /// <summary>
    /// A press on a native window of the app (the terminal, the remote desktop)
    /// is outside the overlay too, and WPF never sees those messages; this
    /// filter does. The window's own WPF content is handled by
    /// <see cref="OnWindowPress"/>, which can tell a press on the drawer's own
    /// button apart.
    /// </summary>
    private void OnThreadMessage(ref MSG msg, ref bool handled)
    {
        if (handled || _kind == OverlayKind.Sheet ||
            msg.message is not (0x0201 or 0x0204 or 0x0207)) // WM_L/R/MBUTTONDOWN
        {
            return;
        }

        if (_popupHandle == IntPtr.Zero)
        {
            _popupHandle = PresentationSource.FromVisual(_content) is HwndSource source ? source.Handle : IntPtr.Zero;
        }

        // Only the main window's native children (the terminal) are outside.
        // The app's other top-level windows are its own popups: a row menu, a
        // drop-down, its submenus. A press there belongs to the overlay; it
        // used to close the drawer under its own menu (losing Delete's
        // question) and the settings card under its own drop-down.
        IntPtr main = new WindowInteropHelper(_window).Handle;
        if (msg.hwnd != main && msg.hwnd != _popupHandle && IsChild(main, msg.hwnd))
        {
            Close();
        }
    }

    private void OnWindowMoved(object? sender, EventArgs e)
    {
        if (_kind == OverlayKind.Sheet)
        {
            Reposition();
            return;
        }

        CloseNow();
    }

    private void OnWindowResized(object sender, SizeChangedEventArgs e)
    {
        if (_kind == OverlayKind.Sheet)
        {
            Place();
            return;
        }

        CloseNow();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_window.WindowState != WindowState.Minimized)
        {
            if (_hiddenWhileMinimized)
            {
                _hiddenWhileMinimized = false;
                Place();
                _popup.IsOpen = true;
            }

            return;
        }

        if (_kind == OverlayKind.Sheet)
        {
            _hiddenWhileMinimized = true;
            _popup.IsOpen = false;
            return;
        }

        CloseNow();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_kind != OverlayKind.Sheet)
        {
            CloseNow();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);
}
