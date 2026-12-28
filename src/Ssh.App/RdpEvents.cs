using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Ssh.App;

/*
 The interop values here were checked against C:\Windows\System32\mstscax.dll
 (type library MSTSCLib) on this machine, 2026-11-25:

 - IMsTscAxEvents DIID {336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6}: OnConnected = 2,
   OnLoginComplete = 3, OnDisconnected = 4, OnWarning = 11 (deliberately not
   declared), OnFatalError = 10, OnAutoReconnecting = 17 (reason, attemptCount,
   in/out continue), OnAutoReconnected = 33. OnAutoReconnecting2 = 34 is unused.
 - Full screen (checked 2026-12-09, mstscax.dll 10.0.26100.8875):
   OnEnterFullScreenMode = 5, OnLeaveFullScreenMode = 6,
   OnRequestGoFullScreen = 8, OnRequestLeaveFullScreen = 9.
 - OnFocusReleased = 23 (checked 2026-12-26, the same mstscax.dll): -1, 1, 2 and
   -2 for Ctrl+Alt with the left, right, up and down arrow, on the window's
   thread; only with AllowAxToContainerEvents (RdpControl.Apply).
 - OnAuthenticationWarningDisplayed = 18 and OnAuthenticationWarningDismissed = 19
   (checked 2026-12-27, the same mstscax.dll), on the window's thread: around the
   warning about the computer's certificate, and around Windows' login window for
   a gateway that refused the login. They do not say which of the two it is.
 - The in/out continue argument is AutoReconnectContinueState, an int enum:
   autoReconnectContinueAutomatic = 0, autoReconnectContinueStop = 1,
   autoReconnectContinueManual = 2. It must not be marshalled as a BOOL:
   true would be 1, which stops reconnecting.
*/

/// <summary>Opt-in RDP event trace; <c>SSH_RDP_TRACE</c> names the file.</summary>
public static class RdpTrace
{
    /// <summary>The trace file, or null for no trace. Tests may set it.</summary>
    public static string? Path { get; set; } =
        Environment.GetEnvironmentVariable("SSH_RDP_TRACE") is { Length: > 0 } path ? path : null;

    public static void Write(string line)
    {
        string? path = Path;
        if (path is null)
        {
            return;
        }

        try
        {
            string stamp = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            File.AppendAllText(path, $"{stamp} {line}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tracing must never break a connection.
        }
    }
}

/// <summary>
/// The Remote Desktop control's event sink. It implements the connection point's dispinterface, so calls come through
/// real COM marshalling; tests drive it the same way.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class RdpEvents : IMsTscAxEvents
{
    public static readonly Guid EventsIid = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");

    /// <summary>DISPID 2.</summary>
    public event Action? Connected;

    /// <summary>DISPID 3.</summary>
    public event Action? LoginComplete;

    /// <summary>DISPID 4, with the disconnect reason.</summary>
    public event Action<int>? Disconnected;

    /// <summary>DISPID 10, with the error code.</summary>
    public event Action<int>? FatalError;

    /// <summary>DISPID 17: a reconnect attempt, with its reason and number. The sink always lets the control go on.</summary>
    public event Action<int, int>? AutoReconnecting;

    /// <summary>DISPID 33.</summary>
    public event Action? AutoReconnected;

    /// <summary>DISPID 8.</summary>
    public event Action? RequestGoFullScreen;

    /// <summary>DISPID 9.</summary>
    public event Action? RequestLeaveFullScreen;

    /// <summary>Ctrl+Alt with an arrow; DISPID 23, with the arrow: -1 left, 1 right, 2 up, -2 down.</summary>
    public event Action<int>? FocusReleased;

    /// <summary>The control is about to ask about a certificate, or for a login; DISPID 18.</summary>
    public event Action? WarningDisplayed;

    /// <summary>That question is answered; DISPID 19.</summary>
    public event Action? WarningDismissed;

    /// <summary>The measured round trip to the remote computer, in ms; DISPID 32.</summary>
    public event Action<int>? RoundTripMeasured;

    // The sink is made on the thread the control lives on and calls it on.
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    /// <summary>
    /// Runs a handler inside the control's call. COM would turn its exception into an error code that the control
    /// ignores, leaving the tab half done. So it is thrown again on the dispatcher, outside the call, and reaches the
    /// crash report like any other (App).
    /// </summary>
    private void Handle(Action handler)
    {
        try
        {
            handler();
        }
        catch (Exception ex)
        {
            ExceptionDispatchInfo captured = ExceptionDispatchInfo.Capture(ex);
            _ = _dispatcher.BeginInvoke(() => captured.Throw());
        }
    }

    void IMsTscAxEvents.OnConnected()
    {
        RdpTrace.Write("connected");
        Handle(() => Connected?.Invoke());
    }

    void IMsTscAxEvents.OnLoginComplete()
    {
        RdpTrace.Write("login-complete");
        Handle(() => LoginComplete?.Invoke());
    }

    void IMsTscAxEvents.OnDisconnected(int discReason)
    {
        RdpTrace.Write($"disconnected reason={discReason}");
        Handle(() => Disconnected?.Invoke(discReason));
    }

    void IMsTscAxEvents.OnFatalError(int errorCode)
    {
        RdpTrace.Write($"fatal-error code={errorCode}");
        Handle(() => FatalError?.Invoke(errorCode));
    }

    void IMsTscAxEvents.OnAutoReconnecting(int disconnectReason, int attemptCount, ref int continueStatus)
    {
        RdpTrace.Write($"auto-reconnecting reason={disconnectReason} attempt={attemptCount}");
        Handle(() => AutoReconnecting?.Invoke(disconnectReason, attemptCount));

        // 0 is autoReconnectContinueAutomatic: the control keeps reconnecting. 1 would be autoReconnectContinueStop.
        continueStatus = 0;
    }

    void IMsTscAxEvents.OnAutoReconnected()
    {
        RdpTrace.Write("auto-reconnected");
        Handle(() => AutoReconnected?.Invoke());
    }

    void IMsTscAxEvents.OnEnterFullScreenMode()
    {
        RdpTrace.Write("enter-full-screen");
    }

    void IMsTscAxEvents.OnLeaveFullScreenMode()
    {
        RdpTrace.Write("leave-full-screen");
    }

    void IMsTscAxEvents.OnRequestGoFullScreen()
    {
        RdpTrace.Write("request-go-full-screen");
        Handle(() => RequestGoFullScreen?.Invoke());
    }

    void IMsTscAxEvents.OnRequestLeaveFullScreen()
    {
        RdpTrace.Write("request-leave-full-screen");
        Handle(() => RequestLeaveFullScreen?.Invoke());
    }

    void IMsTscAxEvents.OnFocusReleased(int direction)
    {
        RdpTrace.Write($"focus-released direction={direction}");
        Handle(() => FocusReleased?.Invoke(direction));
    }

    void IMsTscAxEvents.OnAuthenticationWarningDisplayed()
    {
        RdpTrace.Write("warning-displayed");
        Handle(() => WarningDisplayed?.Invoke());
    }

    void IMsTscAxEvents.OnAuthenticationWarningDismissed()
    {
        RdpTrace.Write("warning-dismissed");
        Handle(() => WarningDismissed?.Invoke());
    }

    void IMsTscAxEvents.OnNetworkStatusChanged(uint qualityLevel, int bandwidth, int rtt)
    {
        RdpTrace.Write($"rdp-network quality={qualityLevel} bandwidth={bandwidth} rtt={rtt}");
        // A connection often starts with exactly these values, before anything is measured.
        if (rtt >= 0 && (qualityLevel, bandwidth, rtt) != (1u, 512, 400))
        {
            Handle(() => RoundTripMeasured?.Invoke(rtt));
        }
    }
}

[ComImport]
[Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
internal interface IMsTscAxEvents
{
    [DispId(2)]
    void OnConnected();

    [DispId(3)]
    void OnLoginComplete();

    [DispId(4)]
    void OnDisconnected(int discReason);

    [DispId(10)]
    void OnFatalError(int errorCode);

    [DispId(17)]
    void OnAutoReconnecting(int disconnectReason, int attemptCount, ref int continueStatus);

    [DispId(32)]
    void OnNetworkStatusChanged(uint qualityLevel, int bandwidth, int rtt);

    [DispId(33)]
    void OnAutoReconnected();

    [DispId(5)]
    void OnEnterFullScreenMode();

    [DispId(6)]
    void OnLeaveFullScreenMode();

    [DispId(8)]
    void OnRequestGoFullScreen();

    [DispId(9)]
    void OnRequestLeaveFullScreen();

    [DispId(23)]
    void OnFocusReleased(int direction);

    [DispId(18)]
    void OnAuthenticationWarningDisplayed();

    [DispId(19)]
    void OnAuthenticationWarningDismissed();
}
