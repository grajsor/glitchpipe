namespace Ssh.App;

/// <summary>What a session's tab is doing (PLAN.md 3.7).</summary>
internal enum TabPhase
{
    /// <summary>
    /// Nothing runs and nothing has ended: before the first connect, while a remote desktop asks for its login before
    /// it connects, and while the old connection is being closed for a new one.
    /// </summary>
    Idle,

    /// <summary>A connect runs, its questions included.</summary>
    Connecting,

    /// <summary>Connected; also while the remote desktop control reconnects by itself.</summary>
    Connected,

    /// <summary>The connection was lost, and the next try is timed.</summary>
    Waiting,

    /// <summary>It is over, and the tab says why.</summary>
    Ended,

    /// <summary>The tab is gone.</summary>
    Closed,
}

/// <summary>
/// The one place that knows what a tab is doing. Pure: no timer and no WPF, and changed on the window's thread only. An
/// open form is no phase of its own: it can be open in any of them. A call that its summary does not allow changes nothing.
/// </summary>
internal sealed class TabLifecycle
{
    /// <summary>The current phase; starts <see cref="TabPhase.Idle"/>.</summary>
    public TabPhase Phase { get; private set; }

    /// <summary>It ended because the give-up time was over, for no other reason: it tries again when the network is back.</summary>
    public bool GaveUp { get; private set; }

    /// <summary>A connect begins. Not on a connected tab, whose connection is dropped first (<see cref="Paused"/>).</summary>
    public void ConnectStarted() => Enter(TabPhase.Connecting, Phase is TabPhase.Idle or TabPhase.Waiting or TabPhase.Ended);

    /// <summary>The connect is through, or a tab that did nothing took a shell on a connection that is there.</summary>
    public void Connected() => Enter(TabPhase.Connected, Phase is TabPhase.Connecting or TabPhase.Idle);

    /// <summary>Nothing runs for now: a login is asked for first, the old connection is closed for a new one, or a lost one is being cleared away.</summary>
    public void Paused() => Enter(TabPhase.Idle, true);

    /// <summary>The connection was lost, or a try to get it back failed: the next one is timed. Not once it has ended.</summary>
    public void WaitsForNextTry() => Enter(TabPhase.Waiting, Phase is not TabPhase.Ended);

    /// <summary>It is over, from whatever it did; an ended tab can end again, for another reason.</summary>
    public void Ended(bool gaveUp = false) => Enter(TabPhase.Ended, true, gaveUp);

    /// <summary>The tab was closed: it never does anything again.</summary>
    public void Closed() => Enter(TabPhase.Closed, true);

    private void Enter(TabPhase phase, bool allowed, bool gaveUp = false)
    {
        if (!allowed || Phase == TabPhase.Closed)
        {
            return;
        }

        Phase = phase;
        GaveUp = gaveUp;
    }
}
