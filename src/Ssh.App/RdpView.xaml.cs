using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// One RDP tab's surface: the Remote Desktop control in a WindowsFormsHost,
/// resized to fit the tab (PLAN.md 3.13). It owns no SSH or tab logic.
/// </summary>
public sealed partial class RdpView : UserControl, IDisposable
{
    private static readonly TimeSpan ResizeDebounce = TimeSpan.FromMilliseconds(300);

    private readonly RdpControl _control;
    private DispatcherTimer? _resize;
    private RdpFit _currentFit;
    private bool _connected;
    private bool _autoReconnecting;
    private bool _disposed;
    private bool _userClosing;
    private bool _resizedByReconnecting;

    public RdpView()
    {
        InitializeComponent();
        _control = new RdpControl();
        _control.Connected += OnConnected;
        _control.LoginComplete += OnConnected;
        _control.Disconnected += OnDisconnected;
        _control.AutoReconnecting += OnAutoReconnecting;
        _control.Warning += OnWarning;
        _control.FatalError += OnFatalError;
        Host.Child = _control;
    }

    /// <summary>The size the remote desktop was last set to.</summary>
    public RdpFit CurrentFit => _currentFit;

    /// <summary>Status-line text from the control.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Message-line text when the connection ended; empty when the user closed it.</summary>
    public event Action<string>? Ended;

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

    public void Disconnect()
    {
        _userClosing = true;
        _resize?.Stop();
        try
        {
            _control.Disconnect();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // The control was never connected: nothing to disconnect.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _resize?.Stop();
        _resize = null;
        _control.Connected -= OnConnected;
        _control.LoginComplete -= OnConnected;
        _control.Disconnected -= OnDisconnected;
        _control.AutoReconnecting -= OnAutoReconnecting;
        _control.Warning -= OnWarning;
        _control.FatalError -= OnFatalError;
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
        if (_disposed || !_connected)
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
        if (_disposed || !_connected)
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
            Ended?.Invoke($"could not reconnect at {fit.Width}×{fit.Height}");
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
        if (_disposed)
        {
            return;
        }

        _connected = true;
        _autoReconnecting = false;
        StatusChanged?.Invoke(ConnectedStatus());
    }

    private void OnDisconnected(int reason)
    {
        if (_disposed)
        {
            return;
        }

        _connected = false;
        _resize?.Stop();
        if (_autoReconnecting)
        {
            // The control is reconnecting by itself; the tab stays.
            StatusChanged?.Invoke("reconnecting");
            return;
        }

        Ended?.Invoke(_userClosing ? string.Empty : _control.DescribeDisconnect(reason));
    }

    private void OnAutoReconnecting(int reason)
    {
        if (!_disposed)
        {
            _autoReconnecting = true;
            StatusChanged?.Invoke("reconnecting");
        }
    }

    private void OnWarning(int warningCode)
    {
        if (!_disposed)
        {
            StatusChanged?.Invoke(_control.DescribeDisconnect(warningCode));
        }
    }

    private void OnFatalError(int errorCode)
    {
        if (!_disposed)
        {
            _autoReconnecting = false;
            Ended?.Invoke(_control.DescribeDisconnect(errorCode));
        }
    }
}
