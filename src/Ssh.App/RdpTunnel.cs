namespace Ssh.App;

/// <summary>A remote desktop's way through its jump host: that connection, and the local port that leads on.</summary>
internal sealed class RdpTunnel(Session session, RdpTunnelFor leadsTo, int port, string via)
{
    private Action<string>? _lost;

    public Session Session => session;

    /// <summary>The jump host as the remote desktop's session names it.</summary>
    public string JumpName => leadsTo.Jump;

    public RdpTunnelFor LeadsTo => leadsTo;

    /// <summary>The port on this PC, at 127.0.0.1.</summary>
    public int Port => port;

    /// <summary>The way in words, for the status line.</summary>
    public string Via => via;

    public bool IsConnected => session.TunnelConnected;

    /// <summary>Calls <paramref name="lost"/> on a thread-pool thread when the connection dies, until <see cref="StopWatching"/>.</summary>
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
