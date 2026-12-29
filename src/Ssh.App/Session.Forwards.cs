using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

// The port forwards (L, R and D): starting, adding, removing and asking again,
// and what is known about each.
public sealed partial class Session
{
    /// <summary>One entry per configured line, in the order they started. It is a copy, safe to read on any thread.</summary>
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

    /// <summary>Raised on any thread when a forward starts, stops, is refused or recovers.</summary>
    public event Action? ForwardsChanged;

    /// <summary>The listening forwards, in short form (<c>L 8080</c>).</summary>
    public IReadOnlyList<string> ActiveForwards =>
        [.. Forwards.Where(forward => forward.Status is ForwardStatus.Listening or ForwardStatus.Refused)
            .Select(forward => forward.Forward.Display)];

    public IReadOnlyList<string> FailedForwards =>
        [.. Forwards.Where(forward => forward.Status == ForwardStatus.Failed)
            .Select(forward => $"{forward.Forward.Display} ({forward.Reason})")];

    /// <summary>Listening or refused forwards that are not bound to loopback. The status line must say so.</summary>
    public IReadOnlyList<string> ExposedForwards =>
        [.. Forwards.Where(forward => forward.Status is ForwardStatus.Listening or ForwardStatus.Refused &&
                !PortForward.IsLoopback(forward.Forward.BindHost))
            .Select(forward => forward.Forward.Display)];

    /// <summary>Closing waits for it: the next copy needs the ports.</summary>
    private Task _takingForwards = Task.CompletedTask;

    /// <summary>
    /// Starts the forwards of a closed tab in this shared shell, which has none of its own, as a login starts them. Call
    /// it on the UI thread, while the tab is open.
    /// </summary>
    public async Task TakeForwardsAsync(IReadOnlyList<PortForward> forwards)
    {
        if (_client is not { } client || _monitor is not { } monitor || forwards.Count == 0)
        {
            return;
        }

        CancellationToken token = monitor.Token;
        _takingForwards = Task.Run(() => StartForwards(client, forwards), CancellationToken.None);
        await _takingForwards.ConfigureAwait(false);
        _ = AskForForwardsAgainAsync(client, token);
    }

    private void StartForwards(SshClient client, IReadOnlyList<PortForward> forwards)
    {
        List<ForwardRuntime> runtimes = [.. forwards.Select(forward => new ForwardRuntime(forward))];

        // Lines on localhost go last. They take both loopbacks, except one that another line of the same port names.
        foreach (ForwardRuntime runtime in runtimes.OrderBy(runtime => IsLocalhost(runtime.Forward)))
        {
            Started started = StartForward(client, runtime);
            lock (_forwardsGate)
            {
                runtime.Take(started);
            }
        }

        bool closed;
        lock (_forwardsGate)
        {
            // The tab closed while they started, and a shared connection lives on.
            closed = _disposed;
            if (!closed)
            {
                _forwardRuntimes.Clear();
                _forwardRuntimes.AddRange(runtimes);
            }
        }

        if (closed)
        {
            StopPorts(client, runtimes.SelectMany(runtime => runtime.Ports));
            return;
        }

        ForwardsChanged?.Invoke();
    }

    /// <summary>
    /// Asks again for each R that the server refused at login (PLAN.md 3.5), until it listens, is removed or the
    /// connection ends. A Duplicate has none, as they belong to its original.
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
                // The tab closed while the server was asked, and it only stopped the forwards it knew.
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
    /// Adds a forward while connected; call it off the UI thread. Null means it is listening, otherwise the reason it
    /// could not start, and nothing has changed.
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
            // The tab closed while the forward started, and it only stopped the forwards it knew.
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

    /// <summary>Call it off the UI thread.</summary>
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
    /// The result of a start: the listening ports and a note for the row, or no ports and why. <c>AskAgain</c> is set
    /// when the server may allow an R later, after it refused it or did not answer.
    /// </summary>
    private sealed record Started(IReadOnlyList<ForwardedPort> Ports, string Reason, bool AskAgain = false);

    /// <summary>
    /// Starts a forward. An L or D on <c>localhost</c> is two ports, one per loopback, as in ssh(1), and it listens if
    /// either does. For an R, SSH.NET sends the name <c>localhost</c> to the server.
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

                // A PC without IPv6 has only one loopback, so that is not reported.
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
    /// How a refusal is noticed, without a timer: RequestReceived comes before the channel opens, and our SSH.NET patch
    /// raises Exception when the server cannot open it. So a good connection clears the refusal and a refused one sets
    /// it again.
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

    /// <summary>Stops the ports in parallel, as on a dead line each waits for its connections and for the server.</summary>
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
            // The port failed to tell a gone connection to stop listening.
        }
    }

    /// <summary>One configured forward and its ports, guarded by <see cref="_forwardsGate"/>.</summary>
    private sealed class ForwardRuntime(PortForward forward)
    {
        public PortForward Forward { get; } = forward;

        /// <summary>The ports that listen: two for <c>localhost</c>, otherwise one.</summary>
        public IReadOnlyList<ForwardedPort> Ports { get; private set; } = [];

        public ForwardStatus Status { get; set; } = ForwardStatus.Failed;

        public string Reason { get; set; } = string.Empty;

        /// <summary>Says which loopback it listens on alone, and why. Empty when it listens on all that was asked for.</summary>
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
