using System.IO;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

// The jump hosts and the tunnel of an RDP tab: connecting them one through the other,
// watching the tunnel, and closing them.
public sealed partial class Session
{
    /// <summary>
    /// True while a tunnel opened by <see cref="OpenTunnelAsync"/> still has its
    /// jump connection. The tab asks it when the RDP control ends a tunneled
    /// connection: when the jump is already gone, the end belongs to the jump
    /// host, whatever message the control produced.
    /// </summary>
    internal bool TunnelConnected => _jumpClient is { IsConnected: true };

    /// <summary>The one line a lost tunnel is reported with.</summary>
    internal string TunnelLostReason => _lastError is { Length: > 0 } error ? error : "connection lost";

    /// <summary>
    /// Why the jump host last refused to open the tunnel's way on, as the
    /// server said it (<c>administratively prohibited: open failed</c>,
    /// <c>connect failed: Connection refused</c>); empty when it never did.
    /// The RDP control only sees its connection close, so the tab reports this
    /// instead of the control's generic message.
    /// </summary>
    internal string TunnelRefusal => Volatile.Read(ref _tunnelRefusal) ?? string.Empty;

    private string? _tunnelRefusal;

    /// <summary>A jump chain's earlier hops, closed last first.</summary>
    private static void DisposeHops(List<(SshClient Client, List<PrivateKeyFile> Keys)> hops)
    {
        for (int i = hops.Count - 1; i >= 0; i--)
        {
            try
            {
                hops[i].Client.Dispose();
            }
            catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                // Shutdown best effort.
            }

            DisposeKeys(hops[i].Keys);
        }
    }

    /// <summary>
    /// A tunnel's only connection is its jump host, and it has no shell whose
    /// Closed event would say the connection is gone: poll the jump client so a
    /// dead jump host ends the tab at once instead of leaving the RDP control
    /// to retry a tunnel that cannot come back.
    /// </summary>
    private async Task MonitorTunnelAsync(SshClient jump, CancellationToken token)
    {
        long? received = null;
        int silentLooks = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(MonitorEvery, token).ConfigureAwait(false);
                GiveUpWhenSilent(jump, ref received, ref silentLooks);
                if (jump.IsConnected)
                {
                    continue;
                }

                // A newer tunnel replaced this one (OpenTunnelAsync disposes the
                // old jump connection itself): its own watch owns the outcome.
                if (!ReferenceEquals(jump, _jumpClient))
                {
                    return;
                }

                RaiseTunnelLost(_lastError is { Length: > 0 } error ? error : "connection lost");
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // DisposeAsync cancelled the tunnel watch.
        }
    }

    private void RaiseTunnelLost(string reason)
    {
        if (_disposing || Interlocked.Exchange(ref _tunnelLostRaised, 1) != 0)
        {
            return;
        }

        TunnelLost?.Invoke(reason);
    }

    /// <summary>
    /// Opens a local forward on <paramref name="through"/> for
    /// <paramref name="host"/>:<paramref name="port"/> and returns its bound
    /// 127.0.0.1 port. The tunnel lives until this Session is disposed; errors
    /// are worded like the jump host's.
    /// </summary>
    public async Task<int> OpenTunnelAsync(
        JumpHost through,
        string host,
        int port,
        string knownHostsPath,
        Func<HostKeyQuestion, bool> askHostKey,
        ConnectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(through);
        ArgumentNullException.ThrowIfNull(askHostKey);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _options = options ?? new ConnectOptions();
        _lastError = null;
        string knownHosts = ExpandPath(knownHostsPath);
        if (knownHosts.Length == 0)
        {
            knownHosts = DefaultKnownHostsPath;
        }

        DisposeJump();
        _jumpLinks.Clear();
        _jumpNames.Clear();
        _olderJumps.Clear();
        Volatile.Write(ref _askHostKey, askHostKey);
        int bound = await ConnectJumpAsync(through, host, port, knownHosts, AskHostKeyWhileOpen, _options.Proxy, through.Auth.ProxyPassword, cancellationToken)
            .ConfigureAwait(false);
        JumpDisplay = string.Join(" → ", _jumpNames);

        // A tunnel has no shell and no Closed event: watch its jump connection
        // so a dead jump host reaches the tab instead of leaving the control to
        // retry a tunnel that cannot come back.
        if (_jumpLinks.Count > 0)
        {
            _tunnelMonitor?.Cancel();
            _tunnelMonitor?.Dispose();
            _tunnelMonitor = new CancellationTokenSource();
            foreach ((SshClient jump, _) in _jumpLinks)
            {
                _ = MonitorTunnelAsync(jump, _tunnelMonitor.Token);
            }
        }

        return bound;
    }

    /// <summary>The jump chain's own connections, nearest first, each through the one before it.</summary>
    private async Task<int> ConnectJumpAsync(
        JumpHost jump,
        string host,
        int port,
        string knownHosts,
        Func<HostKeyQuestion, bool> askHostKey,
        ProxySetting? proxy,
        string? proxyPassword,
        CancellationToken cancellationToken)
    {
        (string jumpUser, string jumpHost, int jumpPort) = ParseTarget(jump.Target);
        string dialHost = jumpHost;
        int dialPort = jumpPort;
        ProxySetting? dialProxy = proxy;
        if (jump.Via is { } through)
        {
            dialPort = await ConnectJumpAsync(through, jumpHost, jumpPort, knownHosts, askHostKey, proxy, proxyPassword, cancellationToken).ConfigureAwait(false);
            dialHost = "127.0.0.1";
            dialProxy = null;
        }

        try
        {
            (SshClient jumpClient, ConnectionInfo jumpInfo, List<PrivateKeyFile> jumpKeys, string? jumpPassphrase, string? jumpPassword) = await ConnectClientAsync(
                jumpUser, jumpHost, jumpPort, dialHost, dialPort, jump.Auth, jump.OlderAlgorithms, knownHosts, askHostKey, dialProxy, proxyPassword, cancellationToken)
                .ConfigureAwait(false);
            var tunnel = new ForwardedPortLocal("127.0.0.1", 0, host, (uint)port);
            tunnel.AcceptFilter = LoopbackOwner.IsThisProcess;
            Volatile.Write(ref _tunnelRefusal, null);
            tunnel.Exception += (_, e) => Volatile.Write(ref _tunnelRefusal, ServerClosed(e.Exception) ?? Cut(OneLine(e.Exception.Message), MostRefusal));

            // Recorded as soon as it is logged in: whatever fails next — even
            // AddForwardedPort on a jump host that just closed — the catch's
            // DisposeJump closes this client too (vetting D-8/T67-10).
            _jumpLinks.Add((jumpClient, jumpKeys));
            jumpClient.AddForwardedPort(tunnel);
            await Task.Run(tunnel.Start, cancellationToken).ConfigureAwait(false);
            _jumpClient = jumpClient;
            _jumpKeys = jumpKeys;
            _jumpNames.Add(jump.Name);
            if (AllowList.OlderIn(jumpInfo) is { Count: > 0 } older)
            {
                _olderJumps.Add((jump.Name, older));
            }

            JumpPassphraseUsed?.Dispose();
            JumpPassphraseUsed = Protect(jumpPassphrase);
            JumpPasswordUsed?.Dispose();
            JumpPasswordUsed = Protect(jumpPassword);
            return (int)tunnel.BoundPort;
        }
        catch (OperationCanceledException)
        {
            DisposeJump();
            throw;
        }
        catch (SshConnectException ex)
        {
            SshConnectException? unreached = NotReachedThroughJump(ex, jumpHost, jumpPort);
            DisposeJump();
            if (unreached is not null)
            {
                throw unreached;
            }

            string message = ex.KeyPath is { Length: > 0 } encrypted
                ? $"its key {DisplayKey(encrypted)} is encrypted, and a jump host cannot ask for the passphrase"
                : ex.OlderWouldHelp
                    ? ex.Message.Replace(AllowThem, "allow them in its session", StringComparison.Ordinal)
                    : ex.Message;
            throw new SshConnectException($"jump host {jump.Name}: {message}", ex)
            {
                Retryable = ex.Retryable,
                Cancelled = ex.Cancelled,
                LoginFailed = ex.LoginFailed,
                PasswordNotRefused = ex.PasswordNotRefused,
                CutAfterKey = ex.CutAfterKey,
                ChangedHostKey = ex.ChangedHostKey,
                Hop = jump,
            };
        }
        catch (Exception ex) when (ex is SshException or SocketException or InvalidOperationException)
        {
            DisposeJump();
            throw new SshConnectException($"jump host {jump.Name}: {ServerClosed(ex) ?? OneLine(ex.Message)}", ex) { Retryable = true, Hop = jump };
        }
    }

    /// <summary>
    /// The failure of a connect that the jump host before it could not carry on, in that host's own words when it
    /// gave any (PLAN.md 3.9); null for any other failure, also one of a server that was reached.
    /// </summary>
    private SshConnectException? NotReachedThroughJump(SshConnectException ex, string host, int port)
    {
        string refusal = TunnelRefusal;
        if (_jumpNames.Count == 0 || !ex.Retryable || (refusal.Length == 0 && !ex.Message.StartsWith("timed out", StringComparison.Ordinal)))
        {
            return null;
        }

        return new SshConnectException(
            $"jump host {string.Join(" → ", _jumpNames)} could not reach {DisplayHost(host, port)}: {(refusal.Length > 0 ? refusal : ex.Message)}", ex)
        {
            // Not allowed there is not allowed the next time either.
            Retryable = !refusal.StartsWith("administratively prohibited", StringComparison.Ordinal),
        };
    }

    private void DisposeJump()
    {
        for (int i = _jumpLinks.Count - 1; i >= 0; i--)
        {
            (SshClient client, List<PrivateKeyFile> keys) = _jumpLinks[i];
            try
            {
                client.Dispose();
            }
            catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                // Shutdown best effort.
            }

            DisposeKeys(keys);
        }

        _jumpLinks.Clear();
        _jumpNames.Clear();
        _jumpClient = null;
        _jumpKeys = null;
    }
}
