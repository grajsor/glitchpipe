using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// Full screen, its strip for a remote desktop, and the hook for the keys that go there.
public partial class MainWindow
{
    private GridLength _fullScreenHeaderHeight;
    private Thickness _fullScreenResizeBorder;
    private double _fullScreenCaptionHeight;
    private DispatcherTimer? _fullScreenTimer;
    private Rect _fullScreenMonitor;
    private DateTime _fullScreenEnteredAt;
    private DateTime? _stripOnSince;
    private DateTime? _stripAwaySince;
    private bool _stripWasShown;
    private bool _rdpStripPinned;
    private WindowChrome? _fullScreenChrome;

    private void ToggleFullScreen()
    {
        if (_fullScreen)
        {
            LeaveFullScreen();
        }
        else
        {
            EnterFullScreen();
        }
    }

    private void TabMenuFullScreen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item &&
            ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu { DataContext: TabInfo info })
        {
            if (!ReferenceEquals(info.View, _active))
            {
                SelectTab(info.View);
            }
        }

        EnterFullScreen();
    }

    private void RdpExitFullScreen_Click(object sender, RoutedEventArgs e) => LeaveFullScreen();

    private void RdpStripPin_Click(object sender, RoutedEventArgs e)
    {
        _rdpStripPinned = !_rdpStripPinned;
        UpdatePinLook();
        try
        {
            WindowPlacement.Change(current =>
                (current ?? (OnSessionPlace ? WindowPlacement.Centered(SystemParameters.WorkArea) : NormalPlacement)) with { RdpStripPinned = _rdpStripPinned });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void UpdatePinLook()
    {
        RdpStripPin.Content = _rdpStripPinned ? "Unpin" : "Pin";
        AutomationProperties.SetName(RdpStripPin, _rdpStripPinned ? "Unpin the bar" : "Pin the bar");
    }

    internal void EnterFullScreen()
    {
        if (_fullScreen || _active is not SessionView { IsRdp: true, IsConnected: true } view)
        {
            return;
        }

        if (_drawer.IsOpen || _settingsDialog is not null || _forwardsCard?.IsOpen == true)
        {
            return;
        }

        if (_questions.Current is { } question)
        {
            if (!question.OnlySays || _questions.Waiting.Count > 0 || !QuestionPopup.IsOpen)
            {
                view.SayInPassing("answer the question first");
                return;
            }

            ConfirmYes_Click(this, new RoutedEventArgs());
        }

        if (_aboutDialog is { } about)
        {
            CloseAbout(about); // it would stay over the full-screen window
        }

        _fullScreen = true;
        Activate();
        _fullScreenView = view;
        _fullScreenRestore = WindowPlacement.FromWindow(this);
        _rdpStripPinned = WindowPlacement.Load()?.RdpStripPinned ?? false;
        UpdatePinLook();
        _fullScreenHeaderHeight = Root.RowDefinitions[0].Height;
        _fullScreenChrome = WindowChrome.GetWindowChrome(this);
        _fullScreenResizeBorder = _fullScreenChrome?.ResizeBorderThickness ?? new Thickness(0);
        _fullScreenCaptionHeight = _fullScreenChrome?.CaptionHeight ?? 0;
        WindowState = WindowState.Normal;
        Root.RowDefinitions[0].Height = new GridLength(0);
        HeaderBar.Visibility = Visibility.Collapsed;
        if (_fullScreenChrome is not null)
        {
            _fullScreenChrome.ResizeBorderThickness = new Thickness(0);
            _fullScreenChrome.CaptionHeight = 0;
        }
        ResizeGrip.Visibility = Visibility.Collapsed;
        view.StatusTextChanged += OnFullScreenStatus;
        CoverMonitor(MonitorPixels(new WindowInteropHelper(this).Handle));
        view.SetFullScreen(true);
        LayoutGroups();
        RdpStripTitle.Text = view.TabTitle;
        RdpStripStatus.Text = view.FullScreenStatus;
        _fullScreenEnteredAt = DateTime.UtcNow;
        _stripWasShown = false;
        _stripOnSince = null;
        _stripAwaySince = null;

        // Before the window's ordinary work, not after it as a timer is by default: the key hook takes a late one for a busy app.
        _fullScreenTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(100) };
        _fullScreenTimer.Tick += (_, _) => FullScreenTick();
        _fullScreenTimer.Start();
        view.FocusFullScreenDesktop();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateRdpKeyHook());
    }

    private void CoverMonitor(Rect monitor)
    {
        _fullScreenMonitor = monitor;
        _ = SetWindowPos(
            new WindowInteropHelper(this).Handle,
            IntPtr.Zero,
            (int)Math.Round(monitor.Left),
            (int)Math.Round(monitor.Top),
            (int)Math.Round(monitor.Width),
            (int)Math.Round(monitor.Height),
            SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    internal void LeaveFullScreen()
    {
        if (!_fullScreen)
        {
            return;
        }

        _fullScreen = false;
        UpdateRdpKeyHook("left full screen");
        _fullScreenTimer?.Stop();
        _fullScreenTimer = null;
        RdpStripPopup.IsOpen = false;
        if (_fullScreenView is { } view)
        {
            view.StatusTextChanged -= OnFullScreenStatus;
            view.SetFullScreen(false);
        }

        _fullScreenView = null;
        if (_fullScreenChrome is not null)
        {
            _fullScreenChrome.ResizeBorderThickness = _fullScreenResizeBorder;
            _fullScreenChrome.CaptionHeight = _fullScreenCaptionHeight;
        }
        Root.RowDefinitions[0].Height = _fullScreenHeaderHeight;
        HeaderBar.Visibility = Visibility.Visible;
        ResizeGrip.Visibility = WindowState == WindowState.Maximized ? Visibility.Collapsed : Visibility.Visible;
        if (_fullScreenRestore is { } restore)
        {
            WindowPlacement place = WindowPlacement.IsOnScreens(restore) ? restore : WindowPlacement.OnScreens(restore);
            if (WindowState == WindowState.Minimized)
            {
                WindowPlacement.PutMinimized(this, place);

                // Laid out at once as it will come back: the remote desktop would take the size of the whole monitor
                // less the bars first, and its own only then.
                Size back = place.ContentSize();
                Root.Width = back.Width;
                Root.Height = back.Height;
            }
            else
            {
                WindowPlacement.Put(this, place);
            }
        }

        _fullScreenRestore = null;

        // The other groups come back (the content's size change asks too); the
        // remote screen follows its surface through the resize debounce, as
        // before groups.
        RequestStripLayout();
    }

    private void OnFullScreenStatus()
    {
        if (_fullScreen && _fullScreenView is { } view)
        {
            RdpStripStatus.Text = view.FullScreenStatus;
        }

        UpdateRdpKeyHook();
    }

    /// <summary>
    /// Holds the app's low-level key hook for a full-screen RDP tab with
    /// <c>keys = fullScreen</c> while it is connected and has the keyboard;
    /// stops it with <paramref name="reason"/> (or the current condition's
    /// reason) otherwise.
    /// </summary>
    private void UpdateRdpKeyHook(string? reason = null)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (_fullScreen &&
            _fullScreenView is { } view &&
            ReferenceEquals(view, _active) &&
            view.RdpKeysFullScreen &&
            view.RdpDesktopConnected &&
            WindowState != WindowState.Minimized &&
            IsActive &&
            view.RdpControlHasKeyboard(hwnd) &&
            !RdpKeyHook.AnotherDesktopHasKeyboard())
        {
            if (_rdpKeyHook is not { IsActive: true })
            {
                _rdpKeyHook?.Close();
                _rdpKeyHook = new RdpKeyHook(this, ToggleFullScreen, keys => view.SendRdpKeys(keys), RdpKeyHook.LockThisPc);
                _rdpKeyHook.Start();
            }
        }
        else if (_rdpKeyHook is { IsActive: true })
        {
            _rdpKeyHook.Stop(reason ?? RdpKeyOffReason());
        }
    }

    private string RdpKeyOffReason()
    {
        if (!_fullScreen || _fullScreenView is not { } view || !ReferenceEquals(view, _active))
        {
            return "left full screen";
        }

        if (!view.RdpKeysFullScreen)
        {
            return "keys are not full screen only";
        }

        if (!view.RdpDesktopConnected)
        {
            return "tab disconnected";
        }

        if (WindowState == WindowState.Minimized || !IsActive)
        {
            return "window not in front";
        }

        if (RdpKeyHook.AnotherDesktopHasKeyboard())
        {
            return "another desktop has the keyboard";
        }

        return "control lost the keyboard";
    }

    private void FullScreenTick()
    {
        if (!_fullScreen)
        {
            return;
        }

        UpdateRdpKeyHook();
        _rdpKeyHook?.Tick();

        if (_active is not SessionView { IsRdp: true, IsConnected: true } || WindowState == WindowState.Minimized)
        {
            LeaveFullScreen();
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        Rect monitor = MonitorPixels(hwnd);
        if (monitor != _fullScreenMonitor || !WindowPixels(hwnd).Contains(monitor))
        {
            // Its monitor went, came back or has another size: Windows moves the window and does not fit it.
            RdpStripPopup.IsOpen = false;
            CoverMonitor(monitor);
            CoverMonitor(monitor); // on a monitor with another scaling WPF has resized it meanwhile
        }

        if (!IsActive)
        {
            RdpStripPopup.IsOpen = false;
            _stripWasShown = false;
            _stripOnSince = null;
            _stripAwaySince = null;
            return;
        }

        _ = GetCursorPos(out NativePoint cursor);
        var pointer = new Point(cursor.X, cursor.Y);
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        Rect strip = RdpStripPopup.IsOpen
            ? new Rect(
                RdpStripPopup.HorizontalOffset * scale,
                RdpStripPopup.VerticalOffset * scale,
                FullScreenStrip.Width * scale,
                FullScreenStrip.Height * scale)
            : Rect.Empty;
        DateTime now = DateTime.UtcNow;
        bool onBar = FullScreenStrip.InZone(pointer, _fullScreenMonitor) || (!strip.IsEmpty && strip.Contains(pointer));
        if (onBar)
        {
            _stripOnSince ??= now;
            _stripAwaySince = null;
        }
        else
        {
            _stripOnSince = null;
            if (_stripWasShown)
            {
                _stripAwaySince ??= now;
            }
        }

        bool shown = FullScreenStrip.Shown(
            _stripWasShown,
            _rdpStripPinned,
            now - _fullScreenEnteredAt,
            _stripOnSince is { } on ? now - on : null,
            _stripAwaySince is { } away ? now - away : null);
        if (shown)
        {
            if (!RdpStripPopup.IsOpen)
            {
                double width = FullScreenStrip.Width;
                RdpStripPopup.HorizontalOffset = (_fullScreenMonitor.Left / scale) + ((_fullScreenMonitor.Width / scale) - width) / 2;
                RdpStripPopup.VerticalOffset = _fullScreenMonitor.Top / scale;
                RdpStripPopup.Width = width;
                RdpStripPopup.Height = FullScreenStrip.Height;
                RdpStripPopup.IsOpen = true;
                RdpStripStatus.Text = _fullScreenView?.FullScreenStatus ?? string.Empty;

                // The strip's first paint can miss the screen (seen on the first
                // full screen after a split: only the parts that changed later
                // were drawn, the rest stayed black, VM 2026-12-11): once it is
                // laid out, its whole window is painted again.
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RepaintStrip);
            }
        }
        else if (RdpStripPopup.IsOpen)
        {
            RdpStripPopup.IsOpen = false;
        }

        _stripWasShown = shown;
        if (!shown)
        {
            _stripAwaySince = null;
        }
    }

    private static Rect MonitorPixels(IntPtr hwnd)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                return new Rect(
                    info.Monitor.Left,
                    info.Monitor.Top,
                    info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top);
            }
        }

        return WindowPixels(hwnd);
    }

    private static Rect WindowPixels(IntPtr hwnd) =>
        GetWindowRect(hwnd, out NativeRect rect) ? new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top) : Rect.Empty;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;
    private const uint RdwFrame = 0x0400;

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr update, IntPtr region, uint flags);

    /// <summary>Paints the whole full-screen strip again, its window included.</summary>
    private void RepaintStrip()
    {
        if (!RdpStripPopup.IsOpen || RdpStripPopup.Child is not { } strip)
        {
            return;
        }

        strip.InvalidateVisual();
        if (PresentationSource.FromVisual(strip) is HwndSource source)
        {
            _ = RedrawWindow(source.Handle, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwAllChildren | RdwUpdateNow | RdwFrame);
        }
    }
}
