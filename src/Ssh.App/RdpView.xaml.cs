using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// One RDP tab's surface: the Remote Desktop control in a WindowsFormsHost,
/// resized to fit the tab (PLAN.md 3.13). It owns no SSH or tab logic; the
/// connection's phases are <see cref="RdpLifecycle"/>'s.
/// </summary>
public sealed partial class RdpView : UserControl, IDisposable
{
    private static readonly TimeSpan ResizeDebounce = TimeSpan.FromMilliseconds(300);

    // A reconnect at a new size that never comes back would leave the tab on
    // "resizing to {W}×{H} by reconnecting" forever; after this it ends with a
    // message. It covers the resize's first attempt; attempts 2 and later are
    // the control's own auto-reconnect path.
    private static readonly TimeSpan ResizeReconnectTimeout = TimeSpan.FromSeconds(30);

    // Windows fires OnConnected about a second before OnLoginComplete, and an
    // in-place resize fails in between. xrdp never fires OnLoginComplete, so
    // this long after a connect the logon is taken as done.
    private static readonly TimeSpan LogonWait = TimeSpan.FromSeconds(3);

    // With the trace on, how often and how many times a false auto-reconnect
    // flag is checked again after login-complete (15 s in all).
    private static readonly TimeSpan AutoReconnectCheck = TimeSpan.FromMilliseconds(250);
    private const int AutoReconnectChecks = 60;

    // After the last key, or the drop, what is typed still counts as meant for the desktop.
    private const int TypedOnMs = 1000;

    // SSH_RDP_RESIZE=reconnect is a test hook: it makes every resize take the
    // reconnect path, as a server with no display-control channel would.
    private static readonly bool ReconnectForEveryResize =
        string.Equals(Environment.GetEnvironmentVariable("SSH_RDP_RESIZE"), "reconnect", StringComparison.Ordinal);

    private readonly RdpControl _control;
    private readonly RdpLifecycle _life = new();
    private RdpKeys _keys = RdpKeys.Remote;
    private DispatcherTimer? _resize;
    private DispatcherTimer? _resizeReconnect;
    private DispatcherTimer? _logonWait;
    private DispatcherTimer? _autoReconnectWatch;
    private int _autoReconnectChecks;
    private RdpFit? _pendingFit;
    private RdpFit _currentFit;
    private bool _disposed;
    private bool _resizedByReconnecting;
    private bool _loggedOn;
    private readonly CbtProc _focusProc; // kept alive while the hook may call it
    private IntPtr _focusHook;
    private IntPtr _reconnectBox;
    private bool _certificateBox;
    private long _typedAt;

    public RdpView()
    {
        InitializeComponent();
        _focusProc = KeepKeyboardFromBox;
        _control = new RdpControl();
        _control.Events.Connected += OnConnected;
        _control.Events.LoginComplete += OnLoginComplete;
        _control.Events.Disconnected += OnDisconnected;
        _control.Events.AutoReconnecting += OnAutoReconnecting;
        _control.Events.AutoReconnected += OnAutoReconnected;
        _control.Events.RequestGoFullScreen += OnRequestGoFullScreen;
        _control.Events.RequestLeaveFullScreen += OnRequestLeaveFullScreen;
        _control.Events.FocusReleased += OnFocusReleased;
        _control.Events.WarningDisplayed += OnWarningDisplayed;
        _control.Events.WarningDismissed += OnWarningDismissed;
        _control.Events.FatalError += OnFatalError;
        _control.Events.RoundTripMeasured += OnRoundTripMeasured;
        _life.PhaseChanged += OnPhaseChanged;
        _life.Ended += OnEnded;
        Host.Child = _control;
        Host.MessageHook += PassKeyboardOn;
    }

    /// <summary>The session's <c>keys</c> setting.</summary>
    public RdpKeys Keys => _keys;

    /// <summary>Whether the control was told to share this PC's drives.</summary>
    public bool SharesDrives { get; private set; }

    /// <summary>True while the desktop is connected (not connecting, reconnecting or ended).</summary>
    public bool DesktopConnected => !_disposed && _life.Phase == RdpPhase.Connected;

    /// <summary>The gateway refused the login it was given, and Windows asked for another in a window of its own (PLAN.md 3.13).</summary>
    public bool GatewayRefusedLogin { get; private set; }

    /// <summary>Status-line text from the control.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>The control measured the round trip, in ms. It reports when it likes; it cannot be asked.</summary>
    public event Action<int>? RoundTripMeasured;

    /// <summary>The server confirmed the logon (not the assumed xrdp logon).</summary>
    public event Action? LoggedOn;

    /// <summary>The desktop is on screen: at the connect, and again after a reconnect, which hides it.</summary>
    public event Action? DesktopShown;

    /// <summary>The desktop reconnects, and had the keyboard.</summary>
    public event Action? DesktopLeft;

    /// <summary>The logon wait expired without the server confirming it.</summary>
    public event Action? LogonAssumed;

    /// <summary>How the connection ended; at most once per view.</summary>
    public event Action<RdpEnd>? Ended;

    public async Task ConnectAsync(RdpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        UpdateLayout();
        if (ActualWidth < 2 || ActualHeight < 2)
        {
            // A tab in a group not shown has no size yet: it connects once it
            // is shown, never at 1×1 (review F040). Dispose ends the wait.
            _sized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SizeChanged += OnFirstSize;
            try
            {
                await _sized.Task.ConfigureAwait(true);
            }
            finally
            {
                SizeChanged -= OnFirstSize;
                _sized = null;
            }

            if (_disposed)
            {
                return;
            }

            UpdateLayout();
        }

        _currentFit = FitNow();
        _keys = connection.Settings.Keys;
        SharesDrives = connection.Settings.Drives;
        RdpTrace.Write($"connect {_currentFit.Width}x{_currentFit.Height} clipboard={(connection.Settings.Clipboard ? "on" : "off")}");
        _control.Apply(connection with { Size = _currentFit });
        _focusHook = SetWindowsHookExW(CbtHook, _focusProc, IntPtr.Zero, GetWindowThreadProcessId(_control.Handle, out _));
        if (_focusHook == IntPtr.Zero)
        {
            RdpTrace.Write("reconnect-box watch failed");
        }

        _control.Connect();
    }

    private TaskCompletionSource? _sized;

    private void OnFirstSize(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width >= 2 && e.NewSize.Height >= 2)
        {
            _sized?.TrySetResult();
        }
    }

    /// <summary>
    /// Gives the remote desktop the keyboard, as a click into it does. Focusing
    /// the host only reaches the WinForms wrapper: the control reads keys in its
    /// own input window (IHWindowClass), which runs on the control's thread. A
    /// tab that was just switched to is not shown yet, so this runs once it is.
    /// </summary>
    public void FocusDesktop()
    {
        if (Host.Child is null)
        {
            return;
        }

        Host.Focus();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FocusInput);
    }

    private void FocusInput()
    {
        if (_disposed || !IsVisible || !_control.IsHandleCreated)
        {
            return;
        }

        IntPtr input = FindChild(_control.Handle, InputWindowClass);
        if (input != IntPtr.Zero)
        {
            _ = SetFocus(input);
        }
    }

    /// <summary>
    /// The window around the control reads no keys. WPF gives it the focus when the main window gets it back, so it
    /// goes on to the desktop, by the same rule as at the connect.
    /// </summary>
    private IntPtr PassKeyboardOn(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == SetFocusMessage)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (DesktopConnected && GetFocus() == hwnd && Window.GetWindow(this) is MainWindow { TabMayTakeKeyboard: true })
                {
                    FocusInput();
                }
            });
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// For each reconnect the control makes a box of its own, unseen here (<see cref="ShowOverlay"/>), that takes the
    /// keyboard from wherever the user is typing, and Enter or Escape in it ends the connection. Windows asks this hook
    /// before the focus moves, so what has it notices nothing. When the desktop itself had it, the tab takes it: it is in
    /// a window that the control has put aside, where the app's own keys do not work (PLAN.md 3.13).
    /// </summary>
    private IntPtr KeepKeyboardFromBox(int code, IntPtr wParam, IntPtr lParam)
    {
        int error = Marshal.GetLastSystemError(); // this runs inside other calls, and WPF reads their error after them
        if (code == WindowCreated)
        {
            // The box belongs to the main window, as Windows' own questions do, but is asked for by a window in the
            // control, and has no title.
            CreateStruct made = Marshal.PtrToStructure<CreateStruct>(Marshal.ReadIntPtr(lParam));
            if ((made.Style & (PopupStyle | CaptionStyle)) == (PopupStyle | BorderStyle) && IsInControl(made.Parent))
            {
                _reconnectBox = wParam;
                if (DesktopHadKeyboard())
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, () => DesktopLeft?.Invoke());
                }
            }

            _certificateBox |= (made.Style & CaptionStyle) == CaptionStyle && made.Instance == GetModuleHandle("mstscax.dll");
        }

        bool refused = code is FocusMoves or WindowActivates && _reconnectBox != IntPtr.Zero &&
            (wParam == _reconnectBox || IsChild(_reconnectBox, wParam));
        IntPtr answer = refused ? 1 : CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        Marshal.SetLastSystemError(error);
        return answer;
    }

    /// <summary>
    /// The control says that it asks something, not what. The warning about the computer's certificate is a box of its
    /// own, seen by the hook above; the login window for a gateway is Windows'.
    /// </summary>
    private void OnWarningDisplayed() => _certificateBox = false;

    private void OnWarningDismissed() => GatewayRefusedLogin |= !_certificateBox;

    /// <summary>Holds the keyboard of a desktop that reconnects.</summary>
    public void HoldKeyboard()
    {
        _typedAt = Environment.TickCount64; // somebody may be in the middle of a word
        _ = Focus();
    }

    /// <summary>
    /// What is typed on for the desktop ends here: a Tab or an arrow would go to Cancel, and the next Space or Enter press
    /// it. A Tab goes there once nothing else has been typed for a second. With Alt the keys are Windows'.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnKeyDown(e);
        if (!IsKeyboardFocused || e.Key == Key.System)
        {
            return;
        }

        long now = Environment.TickCount64;
        e.Handled = e.Key != Key.Tab || now - _typedAt < TypedOnMs;
        if (e.Key != Key.Tab)
        {
            _typedAt = now;
        }
    }

    /// <summary>As the box is made, the control has already taken the desktop's input window out of its own, with the keyboard.</summary>
    private bool DesktopHadKeyboard()
    {
        IntPtr focus = GetFocus();
        return IsInControl(focus) || (GetAncestor(focus, RootWindow) == focus && IsOfClass(focus, InputWindowClass));
    }

    private bool IsInControl(IntPtr hwnd) => _control.IsHandleCreated && IsChild(_control.Handle, hwnd);

    /// <summary>True when the control's own input window has the keyboard focus.</summary>
    public bool HasKeyboardFocus(IntPtr mainWindow)
    {
        if (_disposed || !_control.IsHandleCreated || mainWindow == IntPtr.Zero)
        {
            return false;
        }

        IntPtr input = FindChild(_control.Handle, InputWindowClass);
        if (input == IntPtr.Zero)
        {
            return false;
        }

        uint thread = GetWindowThreadProcessId(mainWindow, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetGUIThreadInfo(thread, ref info) && info.Focus == input;
    }

    /// <summary>Sends scan-code keys to the remote desktop; false when the control cannot.</summary>
    public bool SendKeys(IReadOnlyList<(ushort ScanCode, bool Extended, bool Up)> keys) => _control.SendKeys(keys);

    private const string InputWindowClass = "IHWindowClass";
    private const string DisplayWindowClass = "OPContainerClass";

    // HWND_MESSAGE: a parent that is never on screen.
    private static readonly IntPtr MessageOnlyParent = new(-3);

    // WM_CLOSE
    private const uint CloseMessage = 0x0010;

    // WM_SETFOCUS
    private const int SetFocusMessage = 0x0007;

    // WH_CBT with HCBT_CREATEWND, HCBT_ACTIVATE and HCBT_SETFOCUS
    private const int CbtHook = 5;
    private const int WindowCreated = 3;
    private const int WindowActivates = 5;
    private const int FocusMoves = 9;

    // WS_POPUP, WS_BORDER and WS_CAPTION, which is WS_BORDER and one more
    private const uint PopupStyle = 0x80000000;
    private const uint BorderStyle = 0x00800000;
    private const uint CaptionStyle = 0x00C00000;

    // GA_ROOT
    private const uint RootWindow = 2;

    private static IntPtr FindChild(IntPtr parent, string className)
    {
        IntPtr child = IntPtr.Zero;
        while ((child = FindWindowEx(parent, child, null, null)) != IntPtr.Zero)
        {
            if (IsOfClass(child, className))
            {
                return child;
            }

            IntPtr deeper = FindChild(child, className);
            if (deeper != IntPtr.Zero)
            {
                return deeper;
            }
        }

        return IntPtr.Zero;
    }

    private static bool IsOfClass(IntPtr hwnd, string className)
    {
        char[] name = new char[64];
        int length = GetClassName(hwnd, name, name.Length);
        return length == className.Length && new string(name, 0, length) == className;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int capacity);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Active;
        public IntPtr Focus;
        public IntPtr Capture;
        public IntPtr MenuOwner;
        public IntPtr MoveSize;
        public IntPtr Caret;
        public int CaretLeft;
        public int CaretTop;
        public int CaretRight;
        public int CaretBottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreateStruct
    {
        public IntPtr Parameters;
        public IntPtr Instance;
        public IntPtr Menu;
        public IntPtr Parent;
        public int Height;
        public int Width;
        public int Top;
        public int Left;
        public uint Style;
    }

    private delegate IntPtr CbtProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookExW(int hook, CbtProc callback, IntPtr module, uint thread);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ = UnhookWindowsHookEx(_focusHook);
        _sized?.TrySetResult();
        _life.Close();
        _resize?.Stop();
        _resize = null;
        _resizeReconnect?.Stop();
        _resizeReconnect = null;
        _logonWait?.Stop();
        _logonWait = null;
        _autoReconnectWatch?.Stop();
        _autoReconnectWatch = null;
        _control.Events.Connected -= OnConnected;
        _control.Events.LoginComplete -= OnLoginComplete;
        _control.Events.Disconnected -= OnDisconnected;
        _control.Events.AutoReconnecting -= OnAutoReconnecting;
        _control.Events.AutoReconnected -= OnAutoReconnected;
        _control.Events.RequestGoFullScreen -= OnRequestGoFullScreen;
        _control.Events.RequestLeaveFullScreen -= OnRequestLeaveFullScreen;
        _control.Events.FocusReleased -= OnFocusReleased;
        _control.Events.WarningDisplayed -= OnWarningDisplayed;
        _control.Events.WarningDismissed -= OnWarningDismissed;
        _control.Events.FatalError -= OnFatalError;
        _control.Events.RoundTripMeasured -= OnRoundTripMeasured;
        _life.PhaseChanged -= OnPhaseChanged;
        _life.Ended -= OnEnded;
        Host.Child = null;
        try
        {
            _control.Disconnect();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Disposing a control that never connected is not an error.
        }

        IntPtr display = DetachDisplayWindow();
        _control.Dispose();
        if (display != IntPtr.Zero)
        {
            // Outside ours it outlives the control, and its next message, such
            // as the notice that the PC was locked, crashed the app (2026-12-04).
            _ = PostMessage(display, CloseMessage, 0, 0);
        }

        // An HwndHost that only leaves the visual tree is parked, not
        // destroyed: WPF keeps its HWND and the host's GCHandle alive, and
        // with them the view and the tab (E-3). Dispose it, and let go of
        // every event a subscriber may have left on it.
        Host.Dispose();
        FullScreenRequested = null;
        LeaveRequested = null;
        LoggedOn = null;
        LogonAssumed = null;
        DesktopShown = null;
        DesktopLeft = null;
        StatusChanged = null;
        RoundTripMeasured = null;
        Ended = null;

        RdpTrace.Write("disposed");
    }

    /// <summary>
    /// The control draws in a window that belongs to a thread of its own. After
    /// a reconnect that gave up, closing the control waits for that thread while
    /// it destroys this window, and neither ever finishes: the app froze
    /// (2026-12-04). It does not happen once the window is no longer inside ours.
    /// The caller closes the returned window after the control.
    /// </summary>
    private IntPtr DetachDisplayWindow()
    {
        if (!_control.IsHandleCreated)
        {
            return IntPtr.Zero;
        }

        IntPtr display = FindChild(_control.Handle, DisplayWindowClass);
        if (display != IntPtr.Zero)
        {
            _ = SetParent(display, MessageOnlyParent);
        }

        return display;
    }

    private void RdpView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (RdpTrace.Path is not null)
        {
            RdpTrace.Write($"size-changed {e.NewSize.Width:0.##}x{e.NewSize.Height:0.##} {LayoutChain()}");
        }

        ScheduleResize();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ScheduleResize();
    }

    private void ScheduleResize()
    {
        if (_disposed || !_life.CanResize)
        {
            return;
        }

        _resize ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = ResizeDebounce };
        _resize.Stop();
        _resize.Tick -= OnResizeTick;
        _resize.Tick += OnResizeTick;
        _resize.Start();
    }

    private void OnResizeTick(object? sender, EventArgs e)
    {
        _resize?.Stop();
        if (_disposed || !_life.CanResize)
        {
            return;
        }

        RdpFit fit = FitNow();
        if (fit == _currentFit && ControlMatches(fit))
        {
            return;
        }

        if (fit == _currentFit)
        {
            // The control accepted the size before the logon but has not
            // applied it (it still reports the old desktop): try again now,
            // instead of treating the unchanged fit as done.
            RdpTrace.Write($"resize control-stale {fit.Width}x{fit.Height}");
        }

        if (!ReconnectForEveryResize && _control.TryUpdateDisplay(fit))
        {
            _currentFit = fit;
            RdpTrace.Write($"resize in-place {fit.Width}x{fit.Height}");
            StatusChanged?.Invoke(ConnectedStatus());
            return;
        }

        // Before the logon completes the in-place channel may just not be open
        // yet: the resize waits for the logon, which checks the fit again,
        // instead of being called blocked or starting a reconnect.
        if (!_loggedOn)
        {
            RdpTrace.Write($"resize waits-for-logon {fit.Width}x{fit.Height}");
            return;
        }

        // The control's Reconnect needs the server's own reconnect support: on a
        // server without it (xrdp here) Reconnect reports "started" and then
        // drops the session with reason 4360, "Failed to reconnect...", ending a
        // tab that could still have shown the desktop at its old size.
        if (!_control.CanAutoReconnect)
        {
            RdpTrace.Write($"resize reconnect-blocked {fit.Width}x{fit.Height}");
            StatusChanged?.Invoke(BlockedStatus());
            return;
        }

        // The server has no display-control channel: reconnect at the new size.
        // The control reports a reconnect it cannot start as blocked, not by
        // throwing: a server that refuses to reconnect is not the end of the tab.
        if (!_control.Reconnect(fit))
        {
            RdpTrace.Write($"resize reconnect-blocked {fit.Width}x{fit.Height}");
            StatusChanged?.Invoke(BlockedStatus());
            return;
        }

        RdpTrace.Write($"resize reconnect-started {fit.Width}x{fit.Height}");
        _pendingFit = fit;
        _life.ResizeReconnectStarted();
        if (_life.Phase == RdpPhase.ResizeReconnecting)
        {
            StartResizeReconnectGuard();
        }
    }

    /// <summary>The old size stays current until a resize reconnect has landed.</summary>
    private string BlockedStatus()
    {
        RdpFit fit = _currentFit;
        return $"connected · rdp · {fit.Width}×{fit.Height} @{fit.DesktopScale}% · resize blocked by the server";
    }

    private void StartResizeReconnectGuard()
    {
        _resizeReconnect ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = ResizeReconnectTimeout,
        };
        _resizeReconnect.Stop();
        _resizeReconnect.Tick -= OnResizeReconnectTimeout;
        _resizeReconnect.Tick += OnResizeReconnectTimeout;
        _resizeReconnect.Start();
    }

    private void StopResizeReconnectGuard()
    {
        _resizeReconnect?.Stop();
    }

    private void OnResizeReconnectTimeout(object? sender, EventArgs e)
    {
        _resizeReconnect?.Stop();
        if (_disposed || _pendingFit is not { } fit)
        {
            return;
        }

        // If the control already moved on to its own auto-reconnect, that path
        // owns the outcome; a late success still commits the pending size.
        if (_life.Phase == RdpPhase.ResizeReconnecting)
        {
            _pendingFit = null;
            _life.ResizeReconnectTimedOut($"could not reconnect at {fit.Width}×{fit.Height}");
        }
    }

    /// <summary>
    /// A resize reconnect landed: the desktop now has the pending size, and the
    /// status line says how it got there.
    /// </summary>
    private void CommitPendingResize()
    {
        if (_pendingFit is not { } fit)
        {
            return;
        }

        _pendingFit = null;
        _currentFit = fit;
        _resizedByReconnecting = true;
        StopResizeReconnectGuard();
    }

    private RdpFit FitNow()
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        RdpFit fit = RdpDisplay.For(Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1), scale);

        // xorgxrdp aligns the session's framebuffer to 4 pixels; sending an
        // even-but-not-4-aligned size made the status line 2 px wider than the
        // remote desktop. Every 4-aligned size is even too.
        RdpFit aligned = fit with { Width = fit.Width & ~3, Height = fit.Height & ~3 };
        if (RdpTrace.Path is not null)
        {
            (int controlWidth, int controlHeight) = _control.DesktopSize;
            RdpTrace.Write(
                $"fit {aligned.Width}x{aligned.Height} dip={ActualWidth:0.##}x{ActualHeight:0.##} " +
                $"control={controlWidth}x{controlHeight} {LayoutChain()}");
        }

        return aligned;
    }

    /// <summary>The control's desktop size matches the fit, or it cannot report one yet.</summary>
    private bool ControlMatches(RdpFit fit)
    {
        (int width, int height) = _control.DesktopSize;
        return (width == 0 && height == 0) || (width == fit.Width && height == fit.Height);
    }

    /// <summary>The visual ancestors' sizes, for a fit that does not match the tab's layout.</summary>
    private string LayoutChain()
    {
        var parts = new List<string>();
        for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement element)
            {
                parts.Add(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{element.GetType().Name}={element.ActualWidth:0.##}x{element.ActualHeight:0.##}"));
            }
        }

        return string.Join(" <- ", parts);
    }

    private string ConnectedStatus()
    {
        RdpFit fit = _currentFit;
        return $"connected · rdp · {fit.Width}×{fit.Height} @{fit.DesktopScale}%" +
            (_resizedByReconnecting ? " · resized by reconnecting" : string.Empty);
    }

    private void OnRoundTripMeasured(int milliseconds) => RoundTripMeasured?.Invoke(milliseconds);

    private void OnConnected()
    {
        if (_disposed)
        {
            return;
        }

        CommitPendingResize();
        _life.LoggedIn();
        StartLogonWait();
        RefitWhenConnected();
    }

    private void OnLoginComplete()
    {
        if (_disposed)
        {
            return;
        }

        bool canAutoReconnect = _control.CanAutoReconnect;
        RdpTrace.Write($"can-auto-reconnect {(canAutoReconnect ? "true" : "false")}");
        if (!canAutoReconnect)
        {
            WatchAutoReconnect();
        }

        LogonDone();
        LoggedOn?.Invoke();
        CommitPendingResize();
        _life.LoggedIn();
        RefitWhenConnected();
    }

    /// <summary>
    /// Resizes are ignored until the desktop is connected and wait while it
    /// logs on, so each of those points checks the fit again; an unchanged fit
    /// costs nothing.
    /// </summary>
    private void RefitWhenConnected() => ScheduleResize();

    /// <summary>
    /// The control's auto-reconnect flag can still be false at login-complete
    /// and turn true a little later. With the trace on, the flag is checked
    /// again every quarter second for up to 15 s and
    /// <c>can-auto-reconnect true</c> is traced when it turns, so a test waits
    /// for that line instead of a fixed pause (vetting M-5). Without the trace
    /// nothing is checked.
    /// </summary>
    private void WatchAutoReconnect()
    {
        if (RdpTrace.Path is null)
        {
            return;
        }

        _autoReconnectChecks = 0;
        _autoReconnectWatch ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = AutoReconnectCheck };
        _autoReconnectWatch.Stop();
        _autoReconnectWatch.Tick -= OnAutoReconnectWatchTick;
        _autoReconnectWatch.Tick += OnAutoReconnectWatchTick;
        _autoReconnectWatch.Start();
    }

    private void OnAutoReconnectWatchTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            _autoReconnectWatch?.Stop();
            return;
        }

        if (_control.CanAutoReconnect)
        {
            _autoReconnectWatch?.Stop();
            RdpTrace.Write("can-auto-reconnect true");
        }
        else if (++_autoReconnectChecks >= AutoReconnectChecks)
        {
            _autoReconnectWatch?.Stop();
        }
    }

    private void StartLogonWait()
    {
        if (_loggedOn)
        {
            return;
        }

        _logonWait ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = LogonWait };
        _logonWait.Stop();
        _logonWait.Tick -= OnLogonWaitTick;
        _logonWait.Tick += OnLogonWaitTick;
        _logonWait.Start();
    }

    private void OnLogonWaitTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        RdpTrace.Write("logon assumed");
        LogonDone();
        LogonAssumed?.Invoke();
        RefitWhenConnected();
    }

    private void LogonDone()
    {
        _loggedOn = true;
        _logonWait?.Stop();
    }

    private void OnAutoReconnecting(int reason, int attempt)
    {
        if (!_disposed)
        {
            // A reconnect logs on again; resizes wait for that logon too.
            _loggedOn = false;
            _logonWait?.Stop();
            _life.AutoReconnecting(attempt);
        }
    }


    /// <summary>The control asks for the window's full screen (PLAN.md 3.13).</summary>
    public event Action<bool>? FullScreenRequested;

    private void OnRequestGoFullScreen() => FullScreenRequested?.Invoke(true);

    private void OnRequestLeaveFullScreen() => FullScreenRequested?.Invoke(false);

    /// <summary>Ctrl+Alt with an arrow: the keyboard is to leave on that side (<c>leaveKeys</c>, PLAN.md 3.13).</summary>
    public event Action<DropSide>? LeaveRequested;

    // Posted: the control's input thread waits in this call, and the keyboard is taken from its window.
    private void OnFocusReleased(int direction) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => LeaveRequested?.Invoke(
        direction switch { -1 => DropSide.Left, 1 => DropSide.Right, 2 => DropSide.Top, _ => DropSide.Bottom }));

    private void OnAutoReconnected()
    {
        if (_disposed)
        {
            return;
        }

        CommitPendingResize();
        _life.AutoReconnected();
        StartLogonWait();
        RefitWhenConnected();
    }

    /// <summary>
    /// Windows' own words for a connection the control could not make (reason
    /// 516, a socket connect that failed), as its end after its own retries
    /// shows them: for an end the app makes sooner (PLAN.md 3.13).
    /// </summary>
    public string CouldNotConnectText() => _control.DescribeDisconnect(516);

    private void OnDisconnected(int reason)
    {
        if (_disposed)
        {
            return;
        }

        int extended = _control.ExtendedDisconnectReason;
        RdpTrace.Write($"extended-reason {extended}");
        string description = RdpLifecycle.IsNormalEnd(reason, extended) && RdpLifecycle.NormalEndText(extended) is { } normal
            ? normal
            : RdpLifecycle.FailureText(reason, extended, _control.HeldToCredSsp) ?? _control.DescribeDisconnect(reason);
        _life.Disconnected(reason, description, extended);
    }

    private void OnFatalError(int errorCode)
    {
        if (!_disposed)
        {
            // Not DescribeDisconnect: these codes are a list of their own (3 is
            // "a window-creation error"), not disconnect reasons.
            _life.FatalError($"the remote desktop control failed (code {errorCode})");
        }
    }

    private void OnPhaseChanged(RdpPhase phase)
    {
        if (_disposed)
        {
            return;
        }

        ShowOverlay(phase);
        switch (phase)
        {
            case RdpPhase.Connected:
                StatusChanged?.Invoke(ConnectedStatus());
                DesktopShown?.Invoke();
                break;
            case RdpPhase.Reconnecting:
            case RdpPhase.ResizeReconnecting:
                StatusChanged?.Invoke(ReconnectingText.Text);
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// While the control reconnects, its surface (and with it Windows' own
    /// "Reconnecting" box) is hidden and the tab says so in one line: the
    /// control's attempt with a cancel, or the size a resize reconnect is
    /// landing at, without one. Hidden, not collapsed: the control keeps its
    /// size and keeps reconnecting.
    /// </summary>
    private void ShowOverlay(RdpPhase phase)
    {
        bool reconnecting = phase == RdpPhase.Reconnecting;
        bool resizing = phase == RdpPhase.ResizeReconnecting;

        if (reconnecting)
        {
            // The control raises one more attempt than its limit just before it
            // gives up; "attempt 4 of 3" would be shown for that moment.
            int attempt = Math.Min(_life.ReconnectAttempt, RdpControl.MaxReconnectAttempts);
            ReconnectingText.Text = $"reconnecting · attempt {attempt} of {RdpControl.MaxReconnectAttempts}";
        }
        else if (resizing)
        {
            RdpFit pending = _pendingFit ?? _currentFit;
            ReconnectingText.Text = $"resizing to {pending.Width}×{pending.Height} by reconnecting";
        }

        CancelReconnectButton.Visibility = reconnecting ? Visibility.Visible : Visibility.Collapsed;
        Host.Visibility = reconnecting || resizing ? Visibility.Hidden : Visibility.Visible;
        Reconnecting.Visibility = reconnecting || resizing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelReconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_disposed)
        {
            RdpTrace.Write("reconnect cancelled");
            _life.StopReconnecting();
        }
    }

    private void OnEnded(RdpEnd end)
    {
        if (_disposed)
        {
            return;
        }

        _resize?.Stop();
        _logonWait?.Stop();
        _autoReconnectWatch?.Stop();
        StopResizeReconnectGuard();
        Ended?.Invoke(end);
    }
}
