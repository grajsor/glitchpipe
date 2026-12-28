namespace Ssh.App;

/// <summary>Where one forward stands.</summary>
public enum ForwardStatus
{
    /// <summary>
    /// The target has not refused since it started. <see cref="ForwardState.Reason"/> is empty, or says which
    /// <c>localhost</c> loopback it could not get.
    /// </summary>
    Listening,

    /// <summary>
    /// Could not start; <see cref="ForwardState.Reason"/> says why, <see cref="ForwardState.TryingAgain"/> whether
    /// the server is asked again.
    /// </summary>
    Failed,

    /// <summary>A connection through it could not reach the target; still listening.</summary>
    Refused,

    /// <summary>The session is not connected, so nothing listens.</summary>
    NotConnected,
}

/// <summary>Holds the last failure seen. It is a value: the session raises <c>ForwardsChanged</c> when another replaces it.</summary>
public sealed record ForwardState(PortForward Forward, ForwardStatus Status, string Reason, DateTimeOffset? RefusedAt, bool TryingAgain = false);
