namespace Ssh.App;

public enum RdpPhase
{
    Connecting,
    Connected,
    /// <summary>Retrying a dropped connection.</summary>
    Reconnecting,
    ResizeReconnecting,
    Ended,
}

/// <summary>
/// <paramref name="Message"/> is one line, for the message line; <paramref name="Failed"/> picks the red "failed" badge
/// instead of the grey "closed" one.
/// </summary>
public readonly record struct RdpEnd(string Message, bool Failed)
{
    /// <summary>Ended by the control, so the message may be Windows' text with its numbered list (<see cref="ReasonText"/>).</summary>
    public bool FromControl { get; init; }
}

/// <summary>
/// An RDP tab's connection state, fed by the control's events and by resizing. No timer, COM or WPF in here. A call
/// that does not fit the current phase is ignored.
/// </summary>
public sealed class RdpLifecycle
{
    public RdpPhase Phase { get; private set; } = RdpPhase.Connecting;

    /// <summary>The number of the reconnect attempt, a resize's first one included; 0 when not reconnecting.</summary>
    public int ReconnectAttempt { get; private set; }

    public bool CanResize => Phase == RdpPhase.Connected;

    /// <summary>Raised on every phase change, and for each new attempt while <see cref="RdpPhase.Reconnecting"/>.</summary>
    public event Action<RdpPhase>? PhaseChanged;

    /// <summary>Raised at most once, and not when the user closes the tab.</summary>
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

    public void AutoReconnecting(int attempt)
    {
        if (Phase == RdpPhase.Ended)
        {
            return;
        }

        ReconnectAttempt = attempt;

        // Attempt 1 is the resize itself; real retries start at 2.
        if (Phase == RdpPhase.ResizeReconnecting && attempt == 1)
        {
            return;
        }

        Enter(RdpPhase.Reconnecting, notifyEvenIfUnchanged: true);
    }

    public void AutoReconnected() => LoggedIn();

    public void Disconnected(int reason, string description, int extendedReason = 0)
    {
        if (Phase is RdpPhase.Connecting or RdpPhase.Connected or RdpPhase.Reconnecting)
        {
            End(new RdpEnd(LineOr(description, $"disconnected (reason {reason})"), !IsNormalEnd(reason, extendedReason)));
        }
    }

    public void FatalError(string description)
    {
        if (Phase != RdpPhase.Ended)
        {
            End(new RdpEnd(LineOr(description, "the remote desktop failed"), true));
        }
    }

    /// <summary>The control reconnects to apply a resize.</summary>
    public void ResizeReconnectStarted()
    {
        if (Phase == RdpPhase.Connected)
        {
            Enter(RdpPhase.ResizeReconnecting);
        }
    }

    public void ResizeReconnectTimedOut(string message)
    {
        if (Phase == RdpPhase.ResizeReconnecting)
        {
            End(new RdpEnd(message, true));
        }
    }

    /// <summary>
    /// The message for a refused login, or null to keep Windows' text. Windows has no text for these numbers (for 8455
    /// only "An internal error has occurred."); Microsoft's list for OnDisconnected says what they mean. From 50331648
    /// on they are the RD Gateway's; the last one here is Cancel in the login window that Windows then opens.
    /// </summary>
    public static string? FailureText(int reason, int extendedReason = 0, bool heldToCredSsp = false) => reason switch
    {
        // While only CredSSP is allowed, these mean that the server chose TLS or nothing; otherwise they mean other
        // things too.
        4105 or 4361 when heldToCredSsp => "the server offered no protected login (CredSSP) this time · not connecting",
        2055 => LoginRefused,
        5639 => "a policy of this PC does not allow sending the password to this server · ask your administrator to allow it",
        5895 => "a policy of this PC sends the password only to a server that proved its identity · connect to it directly and by its full name, or ask your administrator",
        6151 => "no domain controller could be reached to check the login · check the domain in the user name and the connection to its network",
        7175 => "wrong PIN for the smart card · check it before you try again: the card locks after a few wrong ones",
        8455 => PasswordNotTaken,
        50331649 or 50331669 or 50331674 or 50331677 => GatewayRefused,
        _ when extendedReason == 10 => PasswordNotTaken,
        _ => null,
    };

    public const string LoginRefused = "login failed";

    public const string GatewayRefused = "the gateway refused the login";

    // Microsoft says "saved credentials", but means every password the app hands over, a typed one too.
    private const string PasswordNotTaken = "the server does not accept a password sent by an app · ask its administrator to allow it";

    public void StopReconnecting()
    {
        if (Phase == RdpPhase.Reconnecting)
        {
            End(new RdpEnd("you stopped reconnecting", false));
        }
    }

    /// <summary>The user closed the tab: nothing is raised.</summary>
    public void Close()
    {
        if (Phase != RdpPhase.Ended)
        {
            ReconnectAttempt = 0;
            Phase = RdpPhase.Ended;
        }
    }

    /// <summary>
    /// Reasons 1, 2 and 3 are no error, unless the extended reason says that the server turned the user down (6 to 10:
    /// out of memory, denied, not authorized, no password from an app; 256 to 267: its licences). Extended reason 4,
    /// the server's time limit for a session, is a normal end.
    /// </summary>
    public static bool IsNormalEnd(int reason, int extendedReason) =>
        reason is 1 or 2 or 3 && extendedReason is not ((>= 6 and <= 10) or (>= 256 and <= 267));

    /// <summary>
    /// The message for a normal end, by ExtendedDisconnectReasonCode; null when the app has no words for it. Windows
    /// calls a log-off "An internal error has occurred."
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

    /// <summary>Turns every run of spaces and line breaks into one space.</summary>
    private static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
