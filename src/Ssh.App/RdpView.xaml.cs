using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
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
    // "resizing by reconnecting" forever; after this it ends with a message.
    private static readonly TimeSpan ResizeReconnectTimeout = TimeSpan.FromSeconds(30);

    // SSH_RDP_RESIZE=reconnect is a test hook: it makes every resize take the
    // reconnect path, as a server with no display-control channel would.
    private static readonly bool ReconnectForEveryResize =
        string.Equals(Environment.GetEnvironmentVariable("SSH_RDP_RESIZE"), "reconnect", StringComparison.Ordinal);

    private readonly RdpControl _control;
    private readonly RdpLifecycle _life = new();
    private DispatcherTimer? _resize;
    private DispatcherTimer? _resizeReconnect;
    private RdpFit? _pendingFit;
    private RdpFit _currentFit;
    private bool _disposed;
    private bool _resizedByReconnecting;

    public RdpView()
    {
        InitializeComponent();
        _control = new RdpControl();
        _control.Events.Connected += OnConnected;
        _control.Events.LoginComplete += OnLoginComplete;
        _control.Events.Disconnected += OnDisconnected;
        _control.Events.AutoReconnecting += OnAutoReconnecting;
        _control.Events.AutoReconnected += OnAutoReconnected;
        _control.Events.FatalError += OnFatalError;
        _life.PhaseChanged += OnPhaseChanged;
        _life.Ended += OnEnded;
        Host.Child = _control;
    }

    /// <summary>The size the remote desktop was last set to.</summary>
    public RdpFit CurrentFit => _currentFit;

    /// <summary>Status-line text from the control.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>How the connection ended; at most once per view.</summary>
    public event Action<RdpEnd>? Ended;

    public Task ConnectAsync(RdpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        UpdateLayout();
        _currentFit = FitNow();
        RdpTrace.Write($"connect {_currentFit.Width}x{_currentFit.Height}");
        _control.Apply(connection with { Size = _currentFit });
        _control.Connect();
        return Task.CompletedTask;
    }

    public void FocusDesktop()
    {
        if (Host.Child is not null)
        {
            Host.Focus();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _life.Close();
        _resize?.Stop();
        _resize = null;
        _resizeReconnect?.Stop();
        _resizeReconnect = null;
        _control.Events.Connected -= OnConnected;
        _control.Events.LoginComplete -= OnLoginComplete;
        _control.Events.Disconnected -= OnDisconnected;
        _control.Events.AutoReconnecting -= OnAutoReconnecting;
        _control.Events.AutoReconnected -= OnAutoReconnected;
        _control.Events.FatalError -= OnFatalError;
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

        _control.Dispose();
    }

    private void RdpView_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleResize();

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
        if (fit == _currentFit)
        {
            return;
        }

        if (!ReconnectForEveryResize && _control.TryUpdateDisplay(fit))
        {
            _currentFit = fit;
            RdpTrace.Write($"resize in-place {fit.Width}x{fit.Height}");
            StatusChanged?.Invoke(ConnectedStatus());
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
        bool started;
        try
        {
            started = _control.Reconnect(fit);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // A server that refuses to reconnect is not the end of the tab.
            RdpTrace.Write($"resize reconnect-blocked {fit.Width}x{fit.Height}");
            StatusChanged?.Invoke(BlockedStatus());
            return;
        }

        if (!started)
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
        return fit with { Width = fit.Width & ~3, Height = fit.Height & ~3 };
    }

    private string ConnectedStatus()
    {
        RdpFit fit = _currentFit;
        return $"connected · rdp · {fit.Width}×{fit.Height} @{fit.DesktopScale}%" +
            (_resizedByReconnecting ? " · resized by reconnecting" : string.Empty);
    }

    private void OnConnected()
    {
        if (_disposed)
        {
            return;
        }

        CommitPendingResize();
        _life.LoggedIn();
        RefitWhenConnected();
    }

    private void OnLoginComplete()
    {
        if (_disposed)
        {
            return;
        }

        RdpTrace.Write($"can-auto-reconnect {(_control.CanAutoReconnect ? "true" : "false")}");
        CommitPendingResize();
        _life.LoggedIn();
        RefitWhenConnected();
    }

    /// <summary>
    /// Resizes are ignored until the desktop is connected, and a resize made
    /// between a Windows server's connect and its logon can fail (the in-place
    /// channel is not open yet). Each of those points therefore checks the
    /// fit again; an unchanged fit costs nothing.
    /// </summary>
    private void RefitWhenConnected() => ScheduleResize();

    private void OnAutoReconnecting(int reason, int attempt)
    {
        if (!_disposed)
        {
            _life.AutoReconnecting(attempt);
        }
    }

    private void OnAutoReconnected()
    {
        if (_disposed)
        {
            return;
        }

        CommitPendingResize();
        _life.AutoReconnected();
        RefitWhenConnected();
    }

    private void OnDisconnected(int reason)
    {
        if (_disposed)
        {
            return;
        }

        RdpTrace.Write($"extended-reason {_control.ExtendedDisconnectReason}");
        _life.Disconnected(reason, _control.DescribeDisconnect(reason));
    }

    private void OnFatalError(int errorCode)
    {
        if (!_disposed)
        {
            _life.FatalError(_control.DescribeDisconnect(errorCode));
        }
    }

    private void OnPhaseChanged(RdpPhase phase)
    {
        if (_disposed)
        {
            return;
        }

        switch (phase)
        {
            case RdpPhase.Connected:
                StatusChanged?.Invoke(ConnectedStatus());
                break;
            case RdpPhase.Reconnecting:
                StatusChanged?.Invoke($"reconnecting · attempt {_life.ReconnectAttempt}");
                break;
            case RdpPhase.ResizeReconnecting:
                RdpFit pending = _pendingFit ?? _currentFit;
                StatusChanged?.Invoke($"resizing to {pending.Width}×{pending.Height} by reconnecting");
                break;
            default:
                break;
        }
    }

    private void OnEnded(RdpEnd end)
    {
        if (_disposed)
        {
            return;
        }

        _resize?.Stop();
        StopResizeReconnectGuard();
        Ended?.Invoke(end);
    }
}
