namespace Ssh.App;

/// <summary>What a session's tab is doing (PLAN.md 3.7).</summary>
internal enum TabPhase
{
    /// <summary>
    /// Nothing runs and nothing has ended: before the first connect, while a remote desktop asks for its login first,
    /// and while the old connection is closed for a new one.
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
    Closed,
}

/// <summary>
/// The one place that knows what a tab is doing. No timer, no WPF; changed on the window's thread only. An open form is
/// no phase: it can be open in any of them. A call that its summary does not allow changes nothing.
/// </summary>
internal sealed class TabLifecycle
{
    public TabPhase Phase { get; private set; }

    /// <summary>Ended only because the give-up time was over: it tries again when the network is back.</summary>
    public bool GaveUp { get; private set; }

    /// <summary>A connect begins. Not on a connected tab: drop its connection first (<see cref="Paused"/>).</summary>
    public void ConnectStarted() => Enter(TabPhase.Connecting, Phase is TabPhase.Idle or TabPhase.Waiting or TabPhase.Ended);

    /// <summary>The connect is through, or an idle tab took a shell on a connection that is there.</summary>
    public void Connected() => Enter(TabPhase.Connected, Phase is TabPhase.Connecting or TabPhase.Idle);

    /// <summary>Nothing runs for now: a login is asked for first, the old connection is closed for a new one, or a lost one is being cleared away.</summary>
    public void Paused() => Enter(TabPhase.Idle, true);

    /// <summary>The connection was lost, or a retry failed: the next try is timed. Not once it has ended.</summary>
    public void WaitsForNextTry() => Enter(TabPhase.Waiting, Phase is not TabPhase.Ended);

    /// <summary>The connection is over, whatever it was doing. An ended tab can end again, for another reason.</summary>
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
