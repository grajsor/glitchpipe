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

    /// <summary>Frames the popup draws, off its edge, before the slide-in's clock starts.</summary>
    private const int SettleFrames = 3;

    private readonly Window _window;
    private readonly FrameworkElement _area;
    private readonly FrameworkElement _content;
    private readonly OverlayKind _kind;
    private readonly Popup? _popup;
    private readonly Window? _sheetWindow;
    private bool _sheetGone;
    private IntPtr _popupHandle;

    /// <summary>The popup window <see cref="StayAboveMain"/> has run for in this opening (vetting C-5, R126-5).</summary>
    private IntPtr _fixedUpHandle;
    private bool _open;
    private bool _hiddenWhileMinimized;
    private bool _drawerSlides = true;
    private Rect? _drawerBounds;
    private int _generation;
    private double _nudge;
    private uint _openedAt;
    private IntPtr _mouseHook;
    private readonly MouseHookProc _mouseHookProc;

    public Overlay(Window window, FrameworkElement area, FrameworkElement content, OverlayKind kind)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(content);
        _window = window;
        _area = area;
        _content = content;
        _kind = kind;
        if (kind == OverlayKind.Sheet)
        {
            _sheetWindow = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Focusable = false,
                IsTabStop = false,
                Content = content,
            };
            _sheetWindow.SourceInitialized += (_, _) =>
                HwndSource.FromHwnd(new WindowInteropHelper(_sheetWindow).Handle)?.AddHook(StayClosedAtRestore);
            _sheetWindow.Closed += (_, _) => _sheetGone = true;
            _sheetWindow.PreviewGotKeyboardFocus += (_, e) => _ = AppWindows.HoldFocus(_sheetWindow, e);
            _sheetWindow.Closing += (_, e) =>
            {
                // Alt+F4 is its Cancel, as in a dialog. The one window is shown again and again: closed, the
                // next restore of the main window would end the app. When the main window closes, this one
                // closes with it whatever it says here.
                e.Cancel = true;
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (_open && !_sheetGone)
                    {
                        CancelRequested?.Invoke();
                    }
                });
            };
        }
        else
        {
            _popup = new Popup
            {
                PlacementTarget = area,
                Placement = PlacementMode.Relative,
                AllowsTransparency = true,
                // Closing is ours (below): a drawer or card closes on a press
                // outside it, keeping the click itself.
                StaysOpen = true,
                Child = content,
            };
            OnWindowsClose(_popup, () => Close("Windows' close"));
        }

        content.PreviewKeyDown += OnContentPreviewKeyDown;
        content.KeyDown += OnContentKeyDown;
        LettersOnlyWithAlt(content);
        _mouseHookProc = OnMouseHook;
    }

    public bool IsOpen => _open;

    /// <summary>
    /// The letters of the buttons in a dialog, a sheet or a card work with Alt only, and once per press (PLAN.md 7).
    /// WPF would also take a letter without Alt that no field wanted, and press again while the keys are held.
    /// </summary>
    internal static void LettersOnlyWithAlt(UIElement content)
    {
        content.TextInput += (_, e) => e.Handled = e.Text.Length > 0; // with Alt it is in SystemText
        content.PreviewKeyDown += (_, e) => e.Handled |= e.Key == Key.System && e.SystemKey is >= Key.A and <= Key.Z && FileView.IsHeld(e);
    }

    /// <summary>A sheet's window comes forward.</summary>
    public void ComeForward() => _ = _sheetWindow?.Activate();

    /// <summary>
    /// True while this overlay is open and has the keyboard: WPF's focus is in it (a popup takes no Win32 focus,
    /// the main window keeps that), or its window or a child of it has the Win32 focus.
    /// </summary>
    public bool HasKeyboard
    {
        get
        {
            if (_open && _content.IsKeyboardFocusWithin)
            {
                return true;
            }

            if (!_open ||
                PresentationSource.FromVisual(_content) is not HwndSource source ||
                source.Handle == IntPtr.Zero)
            {
                return false;
            }

            IntPtr focus = GetFocus();
            return focus != IntPtr.Zero && (focus == source.Handle || IsChild(source.Handle, focus));
        }
    }

    /// <summary>
    /// Why the overlay last closed: <c>explicit</c>, <c>Escape</c>, a press in
    /// the window or the terminal (with its message and handle), the window
    /// moving, resizing, minimizing or being deactivated. The app puts it on
    /// the drawer button's HelpText so a test's timeout can say what closed a
    /// card or drawer.
    /// </summary>
    public string LastCloseReason { get; private set; } = string.Empty;

    /// <summary>Raised once each time the overlay closes, however it closed.</summary>
    public event Action? Closed;

    /// <summary>Alt+F4 in a sheet: its content cancels, as with Escape.</summary>
    public event Action? CancelRequested;

    /// <summary>
    /// Elements whose presses do not light-dismiss a drawer or card: the header
    /// button that toggles the drawer closes it itself, so its own press must
    /// not close and reopen it.
    /// </summary>
    public Func<DependencyObject, bool>? KeepOpenOn { get; set; }

    /// <summary>
    /// A card's left edge in the area, when it is not the area's left edge:
    /// the update card sits under the title bar's update pill (PLAN.md Updates).
    /// </summary>
    public Func<double>? CardLeft { get; set; }

    /// <summary>
    /// Where a drawer opens in the area's coordinates, whether it slides, and
    /// whether it sizes to its content up to the bounds: the keyboard tab
    /// group's rectangle, under its <c>+</c>, or full height (PLAN.md 7,
    /// drawerPlacement). Unset keeps the area's left edge and height.
    /// </summary>
    public Func<(Rect Bounds, bool Slides, bool FitsContent)>? DrawerPlace { get; init; }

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
        _content.IsHitTestVisible = true;
        _generation++; // a slide-out still running hides nothing now
        if (_popup is { IsOpen: true })
        {
            // Reopened while it still slides out: drop that slide and start
            // from the edge, so the slide-in never begins from a half-gone
            // popup (it used to land in the middle of the window).
            _content.RenderTransform = Transform.Identity;
            _popup.IsOpen = false;
        }

        _content.LayoutUpdated += OnPopupLayout;
        _fixedUpHandle = IntPtr.Zero;
        Place();
        if (_sheetWindow is { } sheet)
        {
            ShowSheet(sheet);
            Place();
        }
        else
        {
            _popup!.IsOpen = true;
        }
        _window.LocationChanged += OnWindowMoved;
        _window.SizeChanged += OnWindowResized;
        _window.StateChanged += OnWindowStateChanged;
        _window.Deactivated += OnWindowDeactivated;
        _window.PreviewMouseDown += OnWindowPress;
        if (_kind != OverlayKind.Sheet)
        {
            ComponentDispatcher.ThreadFilterMessage += OnThreadMessage;
            _mouseHook = SetWindowsHookExW(WhMouseLowLevel, _mouseHookProc, GetModuleHandleW(null), 0);
        }

        if (_kind == OverlayKind.Drawer && _drawerSlides && SystemParameters.ClientAreaAnimation)
        {
            // Off its edge until the popup window exists and has drawn: the
            // slide's clock starts on its first frame, so when the new popup's
            // first frames came late (made, laid out, focused, drawn as a
            // layered window), it jumped part of its 150 ms and slid in chopped
            // (the user, 2026-12-10 and 2026-12-13; the slide out, on a window
            // already drawn, was always smooth). It now waits for the frames
            // that draw the popup, and starts on a steady one.
            var slide = new TranslateTransform(-_content.Width, 0);
            _content.RenderTransform = slide;
            int generation = _generation;
            int framesLeft = SettleFrames;
            void OnFrame(object? sender, EventArgs e)
            {
                if (generation != _generation || !ReferenceEquals(_content.RenderTransform, slide))
                {
                    CompositionTarget.Rendering -= OnFrame;
                    return;
                }

                if (--framesLeft > 0)
                {
                    return;
                }

                CompositionTarget.Rendering -= OnFrame;
                slide.BeginAnimation(
                    TranslateTransform.XProperty,
                    new DoubleAnimation(0, SlideDuration)
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                    });
            }

            _ = _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => CompositionTarget.Rendering += OnFrame);
        }

        // A press already queued when the overlay opened belongs to what was
        // clicked before it (a terminal double-click); it must not close it.
        // Win32's GetTickCount, not Environment.TickCount: MSG.time is the
        // former, and .NET 11's TickCount leaves suspended time out (measured
        // on WSL 2026-11-28: 278 894 664 against the message's 475 286 437).
        _openedAt = GetTickCount();
        TraceOverlay($"opened {_kind}");
    }

    /// <summary>Whether a posted message was made before this opening finished.</summary>
    private bool PressedBeforeOpen(int messageTime) =>
        messageTime != 0 && unchecked((int)((uint)messageTime - _openedAt)) < 0;

    /// <summary>
    /// Closes the overlay. A drawer slides out the way it came, over 150 ms
    /// (at once with Windows' animations off); it is closed from the first
    /// moment, only still visible while it slides.
    /// </summary>
    public void Close() => Close(slide: true, reason: "explicit");

    /// <summary>The window moved, resized, minimized or lost activation: gone at once, no slide over another app.</summary>
    private void CloseNow(string reason) => Close(slide: false, reason: reason);

    /// <summary>A press or Escape closes a drawer or card with a slide when it is a drawer.</summary>
    private void Close(string reason) => Close(slide: true, reason: reason);

    private void Close(bool slide, string reason)
    {
        if (!_open)
        {
            return;
        }

        LastCloseReason = reason;
        _open = false;
        _content.IsHitTestVisible = false; // a drawer sliding out is still on screen: it takes no press (D34)
        _hiddenWhileMinimized = false;
        _content.LayoutUpdated -= OnPopupLayout;
        _popupHandle = IntPtr.Zero;
        _fixedUpHandle = IntPtr.Zero;
        int generation = ++_generation;
        if (slide && _kind == OverlayKind.Drawer && _drawerSlides && SystemParameters.ClientAreaAnimation && _popup?.IsOpen == true)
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
                    _popup!.IsOpen = false;
                    _content.RenderTransform = Transform.Identity;
                }
            };
            slideOut.BeginAnimation(TranslateTransform.XProperty, animation);
        }
        else
        {
            if (_sheetWindow is { } sheet)
            {
                sheet.Hide();
            }
            else if (_popup is not null)
            {
                _popup.IsOpen = false;
            }

            _content.RenderTransform = Transform.Identity;
        }

        _window.LocationChanged -= OnWindowMoved;
        _window.SizeChanged -= OnWindowResized;
        _window.StateChanged -= OnWindowStateChanged;
        _window.Deactivated -= OnWindowDeactivated;
        _window.PreviewMouseDown -= OnWindowPress;
        ComponentDispatcher.ThreadFilterMessage -= OnThreadMessage;
        if (_mouseHook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        Closed?.Invoke();
    }

    /// <summary>The drawer is the area's left edge and height, 300 wide; a sheet covers the area; a card keeps its size.</summary>
    private void Place()
    {
        switch (_kind)
        {
            case OverlayKind.Drawer:
                if (DrawerPlace is { } drawerPlace)
                {
                    (Rect bounds, bool slides, bool fitsContent) = drawerPlace();
                    _drawerBounds = bounds;
                    _drawerSlides = slides;
                    _content.Width = Math.Max(0, bounds.Width);
                    if (fitsContent)
                    {
                        _content.Height = double.NaN;
                        _content.MaxHeight = Math.Max(0, bounds.Height);
                    }
                    else
                    {
                        _content.Height = Math.Max(0, bounds.Height);
                        _content.MaxHeight = double.PositiveInfinity;
                    }
                }
                else
                {
                    _drawerBounds = null;
                    _drawerSlides = true;
                    _content.Width = 300;
                    _content.Height = Math.Max(0, _area.ActualHeight);
                    _content.MaxHeight = double.PositiveInfinity;
                }

                break;
            case OverlayKind.Sheet:
                double sheetWidth = Math.Max(0, _area.ActualWidth);
                double sheetHeight = Math.Max(0, _area.ActualHeight);
                _content.Width = sheetWidth;
                _content.Height = sheetHeight;
                if (_sheetWindow is { } sheet)
                {
                    sheet.Width = sheetWidth;
                    sheet.Height = sheetHeight;
                    Point topLeft = AreaTopLeft();
                    sheet.Left = topLeft.X;
                    sheet.Top = topLeft.Y;
                }

                break;
            default:
                _content.MaxHeight = Math.Max(0, _area.ActualHeight);
                break;
        }

        Reposition();
    }

    /// <summary>
    /// Owned by the window once that has been shown: WPF refuses an owner that
    /// never was (nightly 786), so the owner is set as the sheet shows.
    /// </summary>
    private void ShowSheet(Window sheet)
    {
        if (sheet.Owner is null && new WindowInteropHelper(_window).Handle != IntPtr.Zero)
        {
            sheet.Owner = _window;
        }

        sheet.Show();
    }

    /// <summary>
    /// Windows shows again at a restore what it hid at the minimise (WM_SHOWWINDOW, SW_PARENTOPENING), also a sheet
    /// that ended meanwhile. One that is closed stays closed.
    /// </summary>
    private IntPtr StayClosedAtRestore(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int showWindow = 0x0018, parentOpening = 3;
        handled |= message == showWindow && lParam == parentOpening && !_open;
        return IntPtr.Zero;
    }

    private Point AreaTopLeft()
    {
        // An area not on screen (its window never shown) has no screen point.
        if (PresentationSource.FromVisual(_area) is null)
        {
            return default;
        }

        Point physical = _area.PointToScreen(new Point(0, 0));
        return PresentationSource.FromVisual(_window)?.CompositionTarget is { } target
            ? target.TransformFromDevice.Transform(physical)
            : physical;
    }

    /// <summary>Makes the popup place itself again after the window or the area moved.</summary>
    private void Reposition()
    {
        if (_kind == OverlayKind.Sheet)
        {
            if (_sheetWindow is { } sheet)
            {
                Point topLeft = AreaTopLeft();
                sheet.Left = topLeft.X;
                sheet.Top = topLeft.Y;
            }

            return;
        }

        _nudge = _nudge == 0 ? 0.1 : 0;
        double left = 0;
        double top = 0;
        if (_kind == OverlayKind.Card && CardLeft is { } cardLeft)
        {
            left = Math.Max(0, cardLeft());
        }
        else if (_kind == OverlayKind.Drawer && _drawerBounds is { } drawerBounds)
        {
            left = drawerBounds.Left;
            top = drawerBounds.Top;
        }

        _popup!.HorizontalOffset = left + _nudge;
        _popup.VerticalOffset = top + _nudge;
    }

    private void OnPopupLayout(object? sender, EventArgs e)
    {
        if (!_open)
        {
            return;
        }

        IntPtr handle = PresentationSource.FromVisual(_content) is HwndSource source ? source.Handle : IntPtr.Zero;
        if (handle == IntPtr.Zero || _kind == OverlayKind.Sheet)
        {
            return;
        }

        if (handle == _fixedUpHandle)
        {
            // The handle did not change: the popup is above the main window
            // already, so every layout pass does not need the Win32 calls
            // (vetting C-5). A press may have filled _popupHandle before the
            // first layout, so this has its own field (vetting R126-5).
            return;
        }

        _popupHandle = handle;
        _fixedUpHandle = handle;
        StayAboveMain(handle, new WindowInteropHelper(_window).Handle);
    }

    /// <summary>
    /// A WPF Popup is a topmost window by design, so a system dialog opened
    /// from the overlay (Save As, Browse…) would open beneath it. The overlay
    /// is placed just above the main window instead, in the normal z-order: a
    /// dialog owned by the main window and activated later stays above it,
    /// while the drawer and cards stay above the terminal and the form. Clearing
    /// only the topmost style would put the popup behind the main window
    /// (found on the WSL machine, 2026-11-28, when a drawer press landed on the
    /// window underneath).
    /// </summary>
    private static void StayAboveMain(IntPtr hwnd, IntPtr main)
    {
        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((style & WsExTopmost) != 0)
        {
            _ = SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style & ~WsExTopmost));
        }

        // Owned by the main window, like the system dialogs it opens: an owned
        // window stays above its owner, and the dialog, activated later, above
        // this one. Without the owner the popup falls behind the main window.
        _ = SetWindowLongPtr(hwnd, GwlpHwndParent, main);
        _ = SetWindowPos(hwnd, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
        if (OverlayTraceOn)
        {
            TraceOverlay($"popup 0x{hwnd:X} owner 0x{main:X}, topmost={(style & WsExTopmost) != 0}, prev=0x{GetWindow(hwnd, 3):X}");
        }
    }

    /// <summary>
    /// Places a popup just above the app's other windows without moving the app
    /// itself: another app in front stays in front of both.
    /// </summary>
    internal static void PlaceAboveApp(IntPtr popup, IntPtr main)
    {
        const uint flags = SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;
        _ = SetWindowLongPtr(popup, GwlpHwndParent, main);
        _ = SetWindowPos(popup, HwndNotTopmost, 0, 0, 0, 0, flags); // now above every window that is not topmost

        // The app's highest window: one of its popups, or the main window.
        IntPtr highest = main;
        for (IntPtr walk = GetWindow(main, GwHwndPrev); walk != IntPtr.Zero; walk = GetWindow(walk, GwHwndPrev))
        {
            if (walk != popup && GetWindow(walk, GwOwner) == main && IsWindowVisible(walk))
            {
                highest = walk;
            }
        }

        IntPtr above = GetWindow(highest, GwHwndPrev);
        if (above != popup)
        {
            // Nothing above, or only a window that is always on top: the first place below those.
            bool first = above == IntPtr.Zero || (GetWindowLongPtr(above, GwlExStyle).ToInt64() & WsExTopmost) != 0;
            _ = SetWindowPos(popup, first ? IntPtr.Zero : above, 0, 0, 0, 0, flags);
        }
    }

    /// <summary>
    /// Runs <paramref name="instead"/> when Windows closes a popup's own window (Alt+F4 with the keyboard in it, or a close
    /// sent to it). WPF's <see cref="Popup"/> takes no notice of one: its window would go, and the popup still count as open.
    /// </summary>
    internal static void OnWindowsClose(Popup popup, Action instead)
    {
        popup.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(popup.Child) is HwndSource source)
            {
                source.RemoveHook(OnMessage); // opened again at once, it can still have the window of the last time
                source.AddHook(OnMessage);
            }
        };

        IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x0010 /* WM_CLOSE, which Windows makes of Alt+F4's SC_CLOSE too */)
            {
                handled = true;
                if (popup.IsOpen)
                {
                    instead();
                }
            }

            return IntPtr.Zero;
        }
    }

    private const uint GwHwndPrev = 3;
    private const uint GwOwner = 4;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const int GwlExStyle = -20;
    private const int GwlpHwndParent = -8;
    private const long WsExTopmost = 0x8;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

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
        Close("Escape");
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

        TraceOverlay($"window press ts={e.Timestamp} opened={_openedAt} kind={_kind}");
        if (PressedBeforeOpen(e.Timestamp))
        {
            TraceOverlay("window press ignored as stale");
            return; // queued before the overlay opened: it belongs to what was clicked then
        }

        TraceOverlay("window press closes the overlay");
        Close("press in the window");
    }

    private static readonly string? OverlayTracePath =
        Environment.GetEnvironmentVariable("SSH_PRESS_TRACE") is { Length: > 0 } path ? path : null;

    /// <summary>Tracing is on: a hot path checks this before building its line (vetting C-5).</summary>
    private static bool OverlayTraceOn => OverlayTracePath is not null;

    private static void TraceOverlay(string what)
    {
        if (OverlayTracePath is null)
        {
            return;
        }

        try
        {
            System.IO.File.AppendAllText(OverlayTracePath, $"{DateTime.Now:O} {what}\n");
        }
        catch (System.IO.IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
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

        if (PostedMouse.IsPosted(msg.hwnd, msg.message, msg.wParam, msg.lParam))
        {
            return; // the app's own synthetic double-click pick, not a press outside
        }

        if (PressedBeforeOpen(msg.time))
        {
            return; // a double-click's press, queued before the overlay opened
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
        if (msg.hwnd == main && KeepOpenOn is null)
        {
            // WPF's input provider can ignore a posted press when the real
            // pointer is elsewhere; the thread filter still sees it, and a card
            // closes on the press either way (the click itself still acts).
            Close($"press in the window ({PressName(msg.message)} hwnd 0x{msg.hwnd:X})");
            return;
        }

        if (msg.hwnd != main && msg.hwnd != _popupHandle && IsChild(main, msg.hwnd))
        {
            Close($"press in the terminal ({PressName(msg.message)} hwnd 0x{msg.hwnd:X})");
        }
    }

    /// <summary>
    /// A real press anywhere on the desktop, while a drawer or card is open.
    /// The thread filter above sees only the presses this thread's queue
    /// gets; the remote desktop's input window (IHWindowClass) runs on the
    /// control's own thread, so a click on the remote desktop never reached it
    /// and left the drawer open (the user, 2026-12-10). A press on a native
    /// child of the main window, whichever thread owns it, is outside the
    /// overlay. The window's own WPF content stays with <see cref="OnWindowPress"/>
    /// (it knows the drawer's button), and the app's popups are top-level
    /// windows, not children. The press is never swallowed; it still acts.
    /// </summary>
    private IntPtr OnMouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        int message = (int)wParam.ToInt64();
        if (code >= 0 && _open && message is 0x0201 or 0x0204 or 0x0207)
        {
            MouseHookData data = Marshal.PtrToStructure<MouseHookData>(lParam);
            IntPtr main = new WindowInteropHelper(_window).Handle;
            IntPtr hit = WindowFromPoint(new NativePoint { X = data.X, Y = data.Y });
            if (main != IntPtr.Zero && hit != IntPtr.Zero && hit != main && GetAncestor(hit, GetAncestorRoot) == main)
            {
                int generation = _generation;
                _ = _window.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (generation == _generation)
                    {
                        Close($"press in the terminal ({PressName(message)} hwnd 0x{hit:X}, a real press)");
                    }
                });
            }
        }

        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private const int WhMouseLowLevel = 14;
    private const uint GetAncestorRoot = 2;

    private delegate IntPtr MouseHookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int hook, MouseHookProc callback, IntPtr module, uint thread);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    private static string PressName(int message) => message switch
    {
        0x0201 => "WM_LBUTTONDOWN",
        0x0204 => "WM_RBUTTONDOWN",
        0x0207 => "WM_MBUTTONDOWN",
        _ => $"0x{message:X4}",
    };

    private void OnWindowMoved(object? sender, EventArgs e)
    {
        if (_kind == OverlayKind.Sheet)
        {
            Reposition();
            return;
        }

        CloseNow("window moved");
    }

    private void OnWindowResized(object sender, SizeChangedEventArgs e)
    {
        if (_kind == OverlayKind.Sheet)
        {
            Place();
            return;
        }

        CloseNow("window resized");
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_window.WindowState != WindowState.Minimized)
        {
            if (_hiddenWhileMinimized)
            {
                _hiddenWhileMinimized = false;
                Place();
                if (_sheetWindow is { } sheet)
                {
                    ShowSheet(sheet);
                    Place();
                }
                else
                {
                    _popup!.IsOpen = true;
                }
            }

            return;
        }

        if (_kind == OverlayKind.Sheet)
        {
            _hiddenWhileMinimized = true;
            _sheetWindow!.Hide();
            return;
        }

        _hiddenWhileMinimized = true;
        _popup!.IsOpen = false;
        _fixedUpHandle = IntPtr.Zero;
        _popupHandle = IntPtr.Zero;
        return;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_kind != OverlayKind.Sheet)
        {
            IntPtr foreground = GetForegroundWindow();
            CloseNow($"window deactivated (foreground '{WindowClass(foreground)}' 0x{foreground:X})");
        }
    }

    private static string WindowClass(IntPtr hwnd)
    {
        var name = new char[256];
        int length = GetClassName(hwnd, name, name.Length);
        return new string(name, 0, Math.Max(0, length));
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr hwnd);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int count);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();
}
