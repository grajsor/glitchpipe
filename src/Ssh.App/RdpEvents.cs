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

    /// <summary>Appends a timestamped line; a trace that cannot be written is ignored.</summary>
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
            // The trace is a diagnostic aid; it must never break a connection.
        }
    }
}

/// <summary>
/// The Remote Desktop control's event sink. It implements the connection
/// point's dispinterface, so the control calls it through real COM marshalling;
/// tests drive it the same way.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class RdpEvents : IMsTscAxEvents
{
    public static readonly Guid EventsIid = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");

    /// <summary>The session connected; DISPID 2.</summary>
    public event Action? Connected;

    /// <summary>The logon finished; DISPID 3.</summary>
    public event Action? LoginComplete;

    /// <summary>The control disconnected; DISPID 4, with the disconnect reason.</summary>
    public event Action<int>? Disconnected;

    /// <summary>The control failed; DISPID 10, with the error code.</summary>
    public event Action<int>? FatalError;

    /// <summary>DISPID 17: a reconnect attempt. The handler writes the continue status.</summary>
    public event Action<int, int>? AutoReconnecting;

    /// <summary>The control reconnected; DISPID 33.</summary>
    public event Action? AutoReconnected;

    /// <summary>The control asks to go full screen; DISPID 8.</summary>
    public event Action? RequestGoFullScreen;

    /// <summary>The control asks to leave full screen; DISPID 9.</summary>
    public event Action? RequestLeaveFullScreen;

    /// <summary>Ctrl+Alt with an arrow; DISPID 23, with the arrow: -1 left, 1 right, 2 up, -2 down.</summary>
    public event Action<int>? FocusReleased;

    /// <summary>The control is about to ask about a certificate, or for a login; DISPID 18.</summary>
    public event Action? WarningDisplayed;

    /// <summary>That question is answered; DISPID 19.</summary>
    public event Action? WarningDismissed;

    /// <summary>The control measured the round trip to the remote computer, in ms; DISPID 32.</summary>
    public event Action<int>? RoundTripMeasured;

    // The sink is made on the thread the control lives on and calls it on.
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    /// <summary>
    /// Runs a handler inside the control's call. COM would turn its exception
    /// into an error code that the control ignores, and the tab would go on half
    /// done: it is thrown again on the dispatcher, outside the call, and goes the
    /// way every other one does (the crash report, App).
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

        // autoReconnectContinueAutomatic: let the control keep reconnecting.
        // 1 would be autoReconnectContinueStop, which is the old bug.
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
        // A connection often starts with exactly these values, before anything
        // is measured (real Windows hosts 1-2 ms away, nightlies 782 and 805).
        if (rtt >= 0 && (qualityLevel, bandwidth, rtt) != (1u, 512, 400))
        {
            Handle(() => RoundTripMeasured?.Invoke(rtt));
        }
    }
}

/// <summary>The connection point's dispinterface; internal because the sink is the public type.</summary>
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
