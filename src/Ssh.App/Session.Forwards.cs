using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

// The port forwards (L, R and D): starting, adding, removing and asking again,
// and what is known about each.
public sealed partial class Session
{
    /// <summary>
    /// The session's forwards, one entry per configured line, in the order
    /// they started. A snapshot; safe to read from any thread.
    /// </summary>
    public IReadOnlyList<ForwardState> Forwards
    {
        get
        {
            lock (_forwardsGate)
            {
                return [.. _forwardRuntimes.Select(runtime =>
                    new ForwardState(runtime.Forward, runtime.Status, runtime.Reason, runtime.RefusedAt, runtime.TryingAgain))];
            }
        }
    }

    /// <summary>Raised on any thread after a forward starts, stops, refuses or recovers.</summary>
    public event Action? ForwardsChanged;

    /// <summary>The forwards that are listening, short form (<c>L 8080</c>).</summary>
    public IReadOnlyList<string> ActiveForwards =>
        [.. Forwards.Where(forward => forward.Status is ForwardStatus.Listening or ForwardStatus.Refused)
            .Select(forward => forward.Forward.Display)];

    /// <summary>The forwards that could not start, with the reason.</summary>
    public IReadOnlyList<string> FailedForwards =>
        [.. Forwards.Where(forward => forward.Status == ForwardStatus.Failed)
            .Select(forward => $"{forward.Forward.Display} ({forward.Reason})")];

    /// <summary>Active forwards whose bind is not loopback: the status line must say so.</summary>
    public IReadOnlyList<string> ExposedForwards =>
        [.. Forwards.Where(forward => forward.Status is ForwardStatus.Listening or ForwardStatus.Refused &&
                !PortForward.IsLoopback(forward.Forward.BindHost))
            .Select(forward => forward.Forward.Display)];

    private void StartForwards(SshClient client)
    {
        var runtimes = new List<ForwardRuntime>(_options.Forwards.Count);
        runtimes.AddRange(_options.Forwards.Select(forward => new ForwardRuntime(forward)));

        // One on localhost last: it takes both loopbacks, and leaves the one that another line of its port names.
        foreach (ForwardRuntime runtime in runtimes.OrderBy(runtime => IsLocalhost(runtime.Forward)))
        {
            Started started = StartForward(client, runtime);
            lock (_forwardsGate)
            {
                runtime.Take(started);
            }
        }

        lock (_forwardsGate)
        {
            _forwardRuntimes.Clear();
            _forwardRuntimes.AddRange(runtimes);
        }

        ForwardsChanged?.Invoke();
    }

    /// <summary>
    /// Asks again for each R that the server refused at the login (PLAN.md 3.5), until it listens, is removed, or the
    /// connection ends. A Duplicate has none: they are its original's.
    /// </summary>
    private async Task AskForForwardsAgainAsync(SshClient? client, CancellationToken token)
    {
        for (int turn = 0; turn < AskAgainAfter.Length; turn++)
        {
            List<ForwardRuntime> refused;
            lock (_forwardsGate)
            {
                refused = [.. _forwardRuntimes.Where(runtime => runtime.TryingAgain)];
            }

            if (client is null || refused.Count == 0)
            {
                return;
            }

            try
            {
                await Task.Delay(AskAgainAfter[turn], token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            foreach (ForwardRuntime runtime in refused)
            {
                if (!IsLive(client))
                {
                    return;
                }

                AskAgain(client, runtime, last: turn == AskAgainAfter.Length - 1);
            }
        }
    }

    private void AskAgain(SshClient client, ForwardRuntime runtime, bool last)
    {
        Started started;
        bool gone;
        bool changed = false;
        lock (_remoteForwardRequests)
        {
            lock (_forwardsGate)
            {
                if (_disposed || !_forwardRuntimes.Contains(runtime))
                {
                    return;
                }
            }

            started = StartForward(client, runtime);
            lock (_forwardsGate)
            {
                // The tab closed while the server was asked, and has stopped the ones it knew.
                gone = _disposed;
                if (!gone)
                {
                    string before = runtime.Reason;
                    runtime.Take(started);
                    runtime.TryingAgain &= !last;
                    changed = !runtime.TryingAgain || runtime.Reason != before;
                }
            }
        }

        if (gone)
        {
            StopPorts(client, started.Ports);
        }
        else if (changed)
        {
            ForwardsChanged?.Invoke();
        }
    }

    /// <summary>
    /// Adds a started forward to the connected session. The caller runs this
    /// off the UI thread (like <see cref="StartForwards"/>); null means it is
    /// listening, else the reason it could not start and the set is unchanged.
    /// </summary>
    public string? AddForward(PortForward forward)
    {
        ArgumentNullException.ThrowIfNull(forward);
        if (forward.Kind != ForwardKind.Remote)
        {
            return StartAdded(forward);
        }

        lock (_remoteForwardRequests)
        {
            return StartAdded(forward);
        }
    }

    private string? StartAdded(PortForward forward)
    {
        SshClient? client = _client;
        if (client is not { IsConnected: true })
        {
            return "not connected";
        }

        lock (_forwardsGate)
        {
            if (_forwardRuntimes.Count >= PortForward.MaxForwards)
            {
                return $"at most {PortForward.MaxForwards} forwards";
            }

            if (_forwardRuntimes.Any(runtime => PortForward.SameListenEndpoint(runtime.Forward, forward)))
            {
                return $"already forwarded: {forward.Display}";
            }
        }

        var runtime = new ForwardRuntime(forward);
        Started started = StartForward(client, runtime);
        if (started.Ports.Count == 0)
        {
            return started.Reason;
        }

        bool closed;
        lock (_forwardsGate)
        {
            // The tab closed while the forward started, and has stopped the ones it knew.
            closed = _disposed;
            if (!closed)
            {
                runtime.Take(started);
                _forwardRuntimes.Add(runtime);
            }
        }

        if (closed)
        {
            StopPorts(client, started.Ports);
            return "not connected";
        }

        ForwardsChanged?.Invoke();
        return null;
    }

    /// <summary>Stops and forgets a forward; the caller runs this off the UI thread.</summary>
    public bool RemoveForward(PortForward forward)
    {
        ArgumentNullException.ThrowIfNull(forward);
        if (forward.Kind != ForwardKind.Remote)
        {
            return StopRemoved(forward);
        }

        lock (_remoteForwardRequests)
        {
            return StopRemoved(forward);
        }
    }

    private bool StopRemoved(PortForward forward)
    {
        ForwardRuntime? runtime;
        lock (_forwardsGate)
        {
            int index = _forwardRuntimes.FindIndex(candidate => candidate.Forward == forward);
            if (index < 0)
            {
                return false;
            }

            runtime = _forwardRuntimes[index];
            _forwardRuntimes.RemoveAt(index);
        }

        StopPorts(_client, runtime.Ports);
        ForwardsChanged?.Invoke();
        return true;
    }

    private static ForwardedPort CreateForwardedPort(PortForward forward, string bindHost) => forward.Kind switch
    {
        ForwardKind.Local => new ForwardedPortLocal(bindHost, (uint)forward.BindPort, forward.Host, (uint)forward.HostPort),
        ForwardKind.Remote => new ForwardedPortRemote(bindHost, (uint)forward.BindPort, forward.Host, (uint)forward.HostPort),
        _ => new ForwardedPortDynamic(bindHost, (uint)forward.BindPort),
    };

    /// <summary>
    /// What came of a start: the ports that listen, with what the row adds to `listening`; or none, with why, and
    /// whether the server may allow it later: an R that it refused, or did not answer in time.
    /// </summary>
    private sealed record Started(IReadOnlyList<ForwardedPort> Ports, string Reason, bool AskAgain = false);

    /// <summary>
    /// Starts a forward. An L or D on <c>localhost</c> is two ports, one for each loopback, as for ssh(1): it listens
    /// when one of them does. The library asks the server for an R's <c>localhost</c> by that name.
    /// </summary>
    private Started StartForward(SshClient client, ForwardRuntime runtime)
    {
        PortForward forward = runtime.Forward;
        bool bothLoopbacks = forward.Kind != ForwardKind.Remote && IsLocalhost(forward);
        var ports = new List<ForwardedPort>();
        string? listens = null;
        string? fails = null;
        Started? failure = null;
        foreach (string bindHost in bothLoopbacks ? ["127.0.0.1", "::1"] : new[] { forward.BindHost })
        {
            ForwardedPort? port = null;
            try
            {
                port = CreateForwardedPort(forward, bindHost);
                Attach(runtime, port);
                client.AddForwardedPort(port);
                port.Start();
                ports.Add(port);
                listens = bindHost;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                bool refused = port is ForwardedPortRemote { IsRefused: true };
                failure ??= new Started([], refused ? $"the server will not listen on {forward.BindPort}: in use there, or not allowed" : DescribeRefusal(client, ex),
                    refused || (port is ForwardedPortRemote && ex is SshOperationTimeoutException));
                if (port is not null)
                {
                    StopPort(client, port);
                }

                // A PC without IPv6 has only the one loopback, and nothing is said.
                if (ex is not SocketException { SocketErrorCode: SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported })
                {
                    string address = $"{PortForward.Bracket(bindHost)}:{forward.BindPort}";
                    fails = ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ? $"{address} is in use" : $"{address}: {OneLine(ex.Message)}";
                }
            }
        }

        return listens is null ? failure! : new Started(ports, fails is null ? string.Empty : $"on {listens} only · {fails}");
    }

    private static bool IsLocalhost(PortForward forward) =>
        string.Equals(forward.BindHost, "localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The refusal signal (spec 2): RequestReceived comes before the channel
    /// opens and, with fkshh.5, the server's open failure raises Exception, so
    /// a good connection clears and a refused one sets it again at once. No
    /// timer.
    /// </summary>
    private void Attach(ForwardRuntime runtime, ForwardedPort port)
    {
        port.RequestReceived += (_, _) => ClearRefused(runtime);
        port.Exception += (_, e) => SetRefused(runtime, e.Exception);
    }

    private void ClearRefused(ForwardRuntime runtime)
    {
        bool changed;
        lock (_forwardsGate)
        {
            changed = runtime.Status == ForwardStatus.Refused;
            if (changed)
            {
                runtime.Status = ForwardStatus.Listening;
                runtime.Reason = runtime.Partly;
                runtime.RefusedAt = null;
            }
        }

        if (changed)
        {
            ForwardsChanged?.Invoke();
        }
    }

    private void SetRefused(ForwardRuntime runtime, Exception exception)
    {
        string reason = Cut(OneLine(exception.Message), MostRefusal);
        lock (_forwardsGate)
        {
            runtime.Status = ForwardStatus.Refused;
            runtime.Reason = reason;
            runtime.RefusedAt = DateTimeOffset.Now;
        }

        ForwardsChanged?.Invoke();
    }

    /// <summary>Stops ports side by side: on a dead line each waits for its connections and for the server.</summary>
    private static void StopPorts(SshClient? client, IEnumerable<ForwardedPort> ports) =>
        Task.WaitAll([.. ports.Select(port => Task.Factory.StartNew(
            () => StopPort(client, port),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default))]);

    private static void StopPort(SshClient? client, ForwardedPort port)
    {
        try
        {
            client?.RemoveForwardedPort(port);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // The connection is already going away; the port is disposed anyway.
        }

        try
        {
            port.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // It asked the server to stop listening on a connection that is gone.
        }
    }

    /// <summary>One configured forward and its live ports; guarded by <see cref="_forwardsGate"/>.</summary>
    private sealed class ForwardRuntime(PortForward forward)
    {
        public PortForward Forward { get; } = forward;

        /// <summary>What listens for it: two for <c>localhost</c> here, one for any other.</summary>
        public IReadOnlyList<ForwardedPort> Ports { get; private set; } = [];

        public ForwardStatus Status { get; set; } = ForwardStatus.Failed;

        public string Reason { get; set; } = string.Empty;

        /// <summary>The loopback it listens on alone, and why; empty for one that listens on all it was asked for.</summary>
        public string Partly { get; private set; } = string.Empty;

        public DateTimeOffset? RefusedAt { get; set; }

        /// <summary>The server refused it, or did not answer in time, and is asked again.</summary>
        public bool TryingAgain { get; set; }

        public void Take(Started started)
        {
            Ports = started.Ports;
            TryingAgain = started.AskAgain;
            Partly = started.Ports.Count > 0 ? started.Reason : string.Empty;

            // A connection may have come, and its target refused it, before the start was over.
            if (Status != ForwardStatus.Refused)
            {
                Status = started.Ports.Count > 0 ? ForwardStatus.Listening : ForwardStatus.Failed;
                Reason = started.Reason;
            }
        }
    }
}
