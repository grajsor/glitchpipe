namespace Ssh.App;

/// <summary>Where one forward stands (spec 2 and 3).</summary>
public enum ForwardStatus
{
    /// <summary>Listening; its target has not refused since it started.</summary>
    Listening,

    /// <summary>Could not start; <see cref="ForwardState.Reason"/> says why.</summary>
    Failed,

    /// <summary>A connection through it could not reach the target; still listening.</summary>
    Refused,

    /// <summary>The session is not connected; the card shows this, nothing listens.</summary>
    NotConnected,
}

/// <summary>
/// One forward of a session's current set, with the last failure seen. The
/// snapshot types are values; the session raises <c>ForwardsChanged</c> when
/// one replaces another.
/// </summary>
public sealed record ForwardState(PortForward Forward, ForwardStatus Status, string Reason, DateTimeOffset? RefusedAt);
