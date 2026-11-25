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

    private readonly RdpControl _control;
    private readonly RdpLifecycle _life = new();
    private DispatcherTimer? _resize;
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

        if (_control.TryUpdateDisplay(fit))
        {
            _currentFit = fit;
            StatusChanged?.Invoke(ConnectedStatus());
            return;
        }

        // The server has no display-control channel: reconnect at the new size.
        _resizedByReconnecting = true;
        _currentFit = fit;
        try
        {
            _control.Reconnect(fit);
            StatusChanged?.Invoke(ConnectedStatus());
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            _life.FatalError($"could not reconnect at {fit.Width}×{fit.Height}");
        }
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
        if (!_disposed)
        {
            _life.LoggedIn();
        }
    }

    private void OnLoginComplete()
    {
        if (_disposed)
        {
            return;
        }

        RdpTrace.Write($"can-auto-reconnect {(_control.CanAutoReconnect ? "true" : "false")}");
        _life.LoggedIn();
    }

    private void OnAutoReconnecting(int reason, int attempt)
    {
        if (!_disposed)
        {
            _life.AutoReconnecting(attempt);
        }
    }

    private void OnAutoReconnected()
    {
        if (!_disposed)
        {
            _life.AutoReconnected();
        }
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
                // Task 6 replaces the fit with the pending one.
                StatusChanged?.Invoke($"resizing to {_currentFit.Width}×{_currentFit.Height} by reconnecting");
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
        Ended?.Invoke(end);
    }
}
