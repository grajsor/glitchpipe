namespace Ssh.App;

/// <summary>The way a remote desktop takes through its jump host: the connection to that host, and the local port that leads on.</summary>
internal sealed class RdpTunnel(Session session, RdpTunnelFor leadsTo, int port, string via)
{
    private Action<string>? _lost;

    /// <summary>The connection to the jump host.</summary>
    public Session Session => session;

    /// <summary>The jump host as the remote desktop's session names it.</summary>
    public string JumpName => leadsTo.Jump;

    public RdpTunnelFor LeadsTo => leadsTo;

    /// <summary>The port on this PC, at 127.0.0.1.</summary>
    public int Port => port;

    /// <summary>The way in words, for the status line.</summary>
    public string Via => via;

    public bool IsConnected => session.TunnelConnected;

    /// <summary>Says when the connection dies, on a thread-pool thread, until <see cref="StopWatching"/>.</summary>
    public void Watch(Action<RdpTunnel, string> lost)
    {
        _lost = reason => lost(this, reason);
        session.TunnelLost += _lost;
    }

    public void StopWatching()
    {
        if (_lost is { } lost)
        {
            session.TunnelLost -= lost;
            _lost = null;
        }
    }
}
