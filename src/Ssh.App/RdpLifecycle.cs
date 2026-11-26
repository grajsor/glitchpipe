namespace Ssh.App;

/// <summary>The tab's RDP connection states.</summary>
public enum RdpPhase
{
    /// <summary>The control is connecting.</summary>
    Connecting,

    /// <summary>The desktop is live and can be resized in place.</summary>
    Connected,

    /// <summary>The control is retrying a dropped connection.</summary>
    Reconnecting,

    /// <summary>The control is reconnecting at a new size.</summary>
    ResizeReconnecting,

    /// <summary>The connection is over; the tab shows the end.</summary>
    Ended,
}

/// <summary>
/// How an RDP connection ended. <paramref name="Message"/> is the one line shown
/// on the message line; <paramref name="Failed"/> picks the red "failed" badge,
/// otherwise the grey "closed" one.
/// </summary>
public readonly record struct RdpEnd(string Message, bool Failed);

/// <summary>
/// The tab's RDP connection state, fed by the control's events and the resize
/// path. Pure: no timer, COM or WPF. A call the transition table does not list
/// leaves the state alone and raises nothing.
/// </summary>
public sealed class RdpLifecycle
{
    /// <summary>The current phase; starts <see cref="RdpPhase.Connecting"/>.</summary>
    public RdpPhase Phase { get; private set; } = RdpPhase.Connecting;

    /// <summary>
    /// The control's last reconnect attempt while <see cref="RdpPhase.Reconnecting"/>;
    /// 1 while a resize reconnect's first attempt runs; 0 otherwise.
    /// </summary>
    public int ReconnectAttempt { get; private set; }

    /// <summary>True only while <see cref="RdpPhase.Connected"/>.</summary>
    public bool CanResize => Phase == RdpPhase.Connected;

    /// <summary>
    /// Raised on every phase change, and on every <see cref="AutoReconnecting"/>
    /// call except a resize reconnect's first attempt, which stays in
    /// <see cref="RdpPhase.ResizeReconnecting"/>.
    /// </summary>
    public event Action<RdpPhase>? PhaseChanged;

    /// <summary>Raised at most once, when the connection ends for the user.</summary>
    public event Action<RdpEnd>? Ended;

    /// <summary>The control connected, or its logon completed.</summary>
    public void LoggedIn()
    {
        if (Phase is RdpPhase.Connecting or RdpPhase.Reconnecting or RdpPhase.ResizeReconnecting)
        {
            ReconnectAttempt = 0;
            Enter(RdpPhase.Connected);
        }
    }

    /// <summary>The control's reconnect attempt number <paramref name="attempt"/>.</summary>
    public void AutoReconnecting(int attempt)
    {
        if (Phase == RdpPhase.Ended)
        {
            return;
        }

        ReconnectAttempt = attempt;

        // The control runs a resize reconnect as its own auto-reconnect: its
        // first attempt is the resize itself, so the tab keeps saying it is
        // resizing; from attempt 2 the control is retrying the reconnect.
        if (Phase == RdpPhase.ResizeReconnecting && attempt == 1)
        {
            return;
        }

        Enter(RdpPhase.Reconnecting, notifyEvenIfUnchanged: true);
    }

    /// <summary>The control finished reconnecting.</summary>
    public void AutoReconnected() => LoggedIn();

    /// <summary>The control disconnected, with its reason and Windows' description.</summary>
    public void Disconnected(int reason, string description)
    {
        if (Phase is RdpPhase.Connecting or RdpPhase.Connected or RdpPhase.Reconnecting)
        {
            End(new RdpEnd(LineOr(description, $"disconnected (reason {reason})"), !IsNormalEnd(reason)));
        }
    }

    /// <summary>The control failed, with Windows' description of the failure.</summary>
    public void FatalError(string description)
    {
        if (Phase != RdpPhase.Ended)
        {
            End(new RdpEnd(LineOr(description, "the remote desktop failed"), true));
        }
    }

    /// <summary>A resize needed a reconnect, which the control started at the new size.</summary>
    public void ResizeReconnectStarted()
    {
        if (Phase == RdpPhase.Connected)
        {
            Enter(RdpPhase.ResizeReconnecting);
        }
    }

    /// <summary>The resize reconnect did not complete in time.</summary>
    public void ResizeReconnectTimedOut(string message)
    {
        if (Phase == RdpPhase.ResizeReconnecting)
        {
            End(new RdpEnd(message, true));
        }
    }

    /// <summary>
    /// The message for a failure Windows has no words for; null to keep
    /// Windows' description. 2055 is the control's "logon failed": the user
    /// name or password was refused (GetErrorDescription returns nothing).
    /// </summary>
    public static string? FailureText(int reason) => reason switch
    {
        2055 => "login failed",
        _ => null,
    };

    /// <summary>The user cancelled the control's reconnect: a normal end.</summary>
    public void StopReconnecting()
    {
        if (Phase == RdpPhase.Reconnecting)
        {
            End(new RdpEnd("you stopped reconnecting", false));
        }
    }

    /// <summary>The user closed the tab; it ends quietly.</summary>
    public void Close()
    {
        if (Phase != RdpPhase.Ended)
        {
            ReconnectAttempt = 0;
            Phase = RdpPhase.Ended;
        }
    }

    /// <summary>True for the control's reasons that are not an error: 1, 2 and 3.</summary>
    public static bool IsNormalEnd(int reason) => reason is 1 or 2 or 3;

    /// <summary>
    /// The message for a normal end, from the control's extended disconnect
    /// reason (ExtendedDisconnectReasonCode); null when the app has no words
    /// for it. Windows describes a log-off as "An internal error has occurred."
    /// </summary>
    public static string? NormalEndText(int extendedReason) => extendedReason switch
    {
        0 => "the remote session ended",
        1 => "the remote session was disconnected",
        2 => "the remote session was signed out",
        3 => "the remote session was disconnected after being idle",
        5 => "another connection took over the remote session",
        11 => "the remote session was disconnected from inside it",
        12 => "you signed out of the remote session",
        _ => null,
    };

    private void Enter(RdpPhase phase, bool notifyEvenIfUnchanged = false)
    {
        if (!notifyEvenIfUnchanged && Phase == phase)
        {
            return;
        }

        Phase = phase;
        PhaseChanged?.Invoke(phase);
    }

    private void End(RdpEnd end)
    {
        if (Phase == RdpPhase.Ended)
        {
            return;
        }

        ReconnectAttempt = 0;
        Phase = RdpPhase.Ended;
        Ended?.Invoke(end);
    }

    private static string LineOr(string description, string fallback)
    {
        string line = OneLine(description);
        return line.Length == 0 ? fallback : line;
    }

    /// <summary>Collapses runs of whitespace (including CR LF) to one space and trims.</summary>
    private static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
