using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Ssh.App;

/*
 The interop values here were checked against C:\Windows\System32\mstscax.dll
 (type library MSTSCLib) on this machine, 2026-11-25:

 - IMsTscAxEvents DIID {336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6}: OnConnected = 2,
   OnLoginComplete = 3, OnDisconnected = 4, OnWarning = 11 (deliberately not
   declared), OnFatalError = 10, OnAutoReconnecting = 17 (reason, attemptCount,
   in/out continue), OnAutoReconnected = 33, OnFocusReleased = 23 (direction).
   OnAutoReconnecting2 = 34 is unused.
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

    /// <summary>
    /// DISPID 23: the user pressed a release key (Ctrl+Alt+Home or
    /// Ctrl+Alt+Right) and the control asks the app to take the keyboard back.
    /// </summary>
    public event Action<int>? FocusReleased;

    void IMsTscAxEvents.OnConnected()
    {
        RdpTrace.Write("connected");
        Connected?.Invoke();
    }

    void IMsTscAxEvents.OnLoginComplete()
    {
        RdpTrace.Write("login-complete");
        LoginComplete?.Invoke();
    }

    void IMsTscAxEvents.OnDisconnected(int discReason)
    {
        RdpTrace.Write($"disconnected reason={discReason}");
        Disconnected?.Invoke(discReason);
    }

    void IMsTscAxEvents.OnFatalError(int errorCode)
    {
        RdpTrace.Write($"fatal-error code={errorCode}");
        FatalError?.Invoke(errorCode);
    }

    void IMsTscAxEvents.OnAutoReconnecting(int disconnectReason, int attemptCount, ref int continueStatus)
    {
        RdpTrace.Write($"auto-reconnecting reason={disconnectReason} attempt={attemptCount}");
        AutoReconnecting?.Invoke(disconnectReason, attemptCount);

        // autoReconnectContinueAutomatic: let the control keep reconnecting.
        // 1 would be autoReconnectContinueStop, which is the old bug.
        continueStatus = 0;
    }

    void IMsTscAxEvents.OnAutoReconnected()
    {
        RdpTrace.Write("auto-reconnected");
        AutoReconnected?.Invoke();
    }

    void IMsTscAxEvents.OnFocusReleased(int direction)
    {
        RdpTrace.Write($"focus-released direction={direction}");
        FocusReleased?.Invoke(direction);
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

    [DispId(23)]
    void OnFocusReleased(int direction);

    [DispId(33)]
    void OnAutoReconnected();
}
