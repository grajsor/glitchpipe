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
/// A popup over the content area (PLAN.md 4.2). WPF cannot draw over the native terminal and RDP windows, so drawer,
/// settings card and sheets are top-level windows, and opening one never resizes a session.
/// </summary>
public sealed class Overlay
{
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(150));

    /// <summary>Frames drawn off the edge before the slide starts.</summary>
    private const int SettleFrames = 3;

    private readonly Window _window;
    private readonly FrameworkElement _area;
    private readonly FrameworkElement _content;
    private readonly OverlayKind _kind;
    private readonly Popup? _popup;
    private readonly Window? _sheetWindow;
    private bool _sheetGone;
    private IntPtr _popupHandle;

    /// <summary><see cref="StayAboveMain"/> has run for this popup window in this opening.</summary>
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
                // Alt+F4 cancels. Never close this reused window: the next restore would end the app. It still closes
                // with the main window.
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
                // We close it on an outside press, and the click still acts.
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
    /// Dialog, sheet and card button letters need Alt and act once per press (PLAN.md 7). WPF would also take an unused
    /// letter without Alt, and repeat while held.
    /// </summary>
    internal static void LettersOnlyWithAlt(UIElement content)
    {
        content.TextInput += (_, e) => e.Handled = e.Text.Length > 0; // with Alt it is in SystemText
        content.PreviewKeyDown += (_, e) => e.Handled |= e.Key == Key.System && e.SystemKey is >= Key.A and <= Key.Z && FileView.IsHeld(e);
    }

    /// <summary>Only a sheet comes forward.</summary>
    public void ComeForward() => _ = _sheetWindow?.Activate();

    /// <summary>True when open and WPF's focus is in it (a popup takes no Win32 focus), or the Win32 focus is in its window.</summary>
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
    /// Why it last closed: <c>explicit</c>, <c>Escape</c>, a press (with message and handle), or the window moving,
    /// resizing, minimizing or deactivating. Put on the drawer button's HelpText for test timeouts.
    /// </summary>
    public string LastCloseReason { get; private set; } = string.Empty;

    /// <summary>Raised once each time the overlay closes, however it closed.</summary>
    public event Action? Closed;

    /// <summary>Alt+F4 in a sheet: its content cancels, as with Escape.</summary>
    public event Action? CancelRequested;

    /// <summary>Presses here do not dismiss: the drawer's button closes it itself, and would otherwise reopen it.</summary>
    public Func<DependencyObject, bool>? KeepOpenOn { get; set; }

    /// <summary>For a card not at the area's left edge: the update card under the update pill (PLAN.md Updates).</summary>
    public Func<double>? CardLeft { get; set; }

    /// <summary>
    /// A drawer's bounds in the area, whether it slides and fits its content: under the keyboard group's <c>+</c>, or
    /// full height (PLAN.md 7, drawerPlacement). Unset: left edge, full height.
    /// </summary>
    public Func<(Rect Bounds, bool Slides, bool FitsContent)>? DrawerPlace { get; init; }

    /// <summary>The app's own keys, handled while the overlay has the keyboard.</summary>
    public Func<KeyEventArgs, bool>? Shortcuts { get; set; }

    /// <summary>
    /// WPF moves only its own focus, so a native terminal would keep the keystrokes. Deferred until the content is laid
    /// out and focused.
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
            // Still sliding out: restart from the edge, or it lands mid-window.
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
            // Wait off-edge until the new popup has drawn: the slide's clock starts on its first frame, so late first
            // frames made it jump and look chopped.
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

        // A press queued before opening (a terminal double-click) must not close it. GetTickCount matches MSG.time;
        // .NET 11's TickCount leaves out suspended time.
        _openedAt = GetTickCount();
        TraceOverlay($"opened {_kind}");
    }

    /// <summary>Whether the message predates this opening.</summary>
    private bool PressedBeforeOpen(int messageTime) =>
        messageTime != 0 && unchecked((int)((uint)messageTime - _openedAt)) < 0;

    /// <summary>A drawer slides out over 150 ms (at once when animations are off) but counts as closed immediately.</summary>
    public void Close() => Close(slide: true, reason: "explicit");

    /// <summary>Closes at once, so nothing slides over another app.</summary>
    private void CloseNow(string reason) => Close(slide: false, reason: reason);

    /// <summary>A press or Escape.</summary>
    private void Close(string reason) => Close(slide: true, reason: reason);

    private void Close(bool slide, string reason)
    {
        if (!_open)
        {
            return;
        }

        LastCloseReason = reason;
        _open = false;
        _content.IsHitTestVisible = false; // no presses while it slides out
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

    /// <summary>Without DrawerPlace a drawer is 300 wide at the left; a sheet covers the area; a card keeps its size.</summary>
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

    /// <summary>WPF refuses an owner never shown, so set it at showing.</summary>
    private void ShowSheet(Window sheet)
    {
        if (sheet.Owner is null && new WindowInteropHelper(_window).Handle != IntPtr.Zero)
        {
            sheet.Owner = _window;
        }

        sheet.Show();
    }

    /// <summary>
    /// A restore reshows what the minimise hid (WM_SHOWWINDOW, SW_PARENTOPENING), even a sheet closed meanwhile; block
    /// that.
    /// </summary>
    private IntPtr StayClosedAtRestore(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int showWindow = 0x0018, parentOpening = 3;
        handled |= message == showWindow && lParam == parentOpening && !_open;
        return IntPtr.Zero;
    }

    private Point AreaTopLeft()
    {
        // A never-shown window has no screen point.
        if (PresentationSource.FromVisual(_area) is null)
        {
            return default;
        }

        Point physical = _area.PointToScreen(new Point(0, 0));
        return PresentationSource.FromVisual(_window)?.CompositionTarget is { } target
            ? target.TransformFromDevice.Transform(physical)
            : physical;
    }

    /// <summary>After the window or area moved.</summary>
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
            // Already above the main window. Its own field, as a press may set _popupHandle before the first layout.
            return;
        }

        _popupHandle = handle;
        _fixedUpHandle = handle;
        StayAboveMain(handle, new WindowInteropHelper(_window).Handle);
    }

    /// <summary>
    /// A Popup is topmost, which would hide system dialogs (Save As, Browse) under it. So place it just above the main
    /// window, keeping dialogs above and the terminal below. Only clearing topmost would put it behind the main window.
    /// </summary>
    private static void StayAboveMain(IntPtr hwnd, IntPtr main)
    {
        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((style & WsExTopmost) != 0)
        {
            _ = SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style & ~WsExTopmost));
        }

        // Without this owner it falls behind the main window; a later dialog with the same owner stays above.
        _ = SetWindowLongPtr(hwnd, GwlpHwndParent, main);
        _ = SetWindowPos(hwnd, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
        if (OverlayTraceOn)
        {
            TraceOverlay($"popup 0x{hwnd:X} owner 0x{main:X}, topmost={(style & WsExTopmost) != 0}, prev=0x{GetWindow(hwnd, 3):X}");
        }
    }

    /// <summary>Above the app's windows without moving the app; another app in front stays there.</summary>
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
            // Above nothing, or only topmost windows: go just below those.
            bool first = above == IntPtr.Zero || (GetWindowLongPtr(above, GwlExStyle).ToInt64() & WsExTopmost) != 0;
            _ = SetWindowPos(popup, first ? IntPtr.Zero : above, 0, 0, 0, 0, flags);
        }
    }

    /// <summary>
    /// WPF ignores Windows closing a popup's window (Alt+F4, a sent close): it would vanish yet count as open. This
    /// runs <paramref name="instead"/>.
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

    /// <summary>Checked by hot paths before building a line.</summary>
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
    /// WPF never sees presses on native windows (terminal, RDP), so this filter does. WPF content goes to
    /// <see cref="OnWindowPress"/>, which knows the drawer's button.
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

        // Only native children (the terminal) are outside. Other top-level windows are the overlay's menus and
        // drop-downs; closing on them lost Delete's question.
        IntPtr main = new WindowInteropHelper(_window).Handle;
        if (msg.hwnd == main && KeepOpenOn is null)
        {
            // WPF may ignore a posted press when the real pointer is elsewhere; this filter still sees it and closes,
            // and the click acts.
            Close($"press in the window ({PressName(msg.message)} hwnd 0x{msg.hwnd:X})");
            return;
        }

        if (msg.hwnd != main && msg.hwnd != _popupHandle && IsChild(main, msg.hwnd))
        {
            Close($"press in the terminal ({PressName(msg.message)} hwnd 0x{msg.hwnd:X})");
        }
    }

    /// <summary>
    /// Catches real presses the thread filter misses: the RDP input window (IHWindowClass) runs on its own thread.
    /// Native children of the main window are outside; WPF content stays with <see cref="OnWindowPress"/>, and popups
    /// are not children. The press still acts.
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
