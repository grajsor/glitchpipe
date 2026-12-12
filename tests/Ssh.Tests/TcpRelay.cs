using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Ssh.Tests;

/// <summary>
/// A test-side TCP relay in front of a fixture port. <see cref="Drop"/> resets
/// the client connection the way a network drop does while the relay keeps
/// listening, so the control's own reconnect can try again; with
/// <c>holdUpstream</c> the server's first bytes are held until
/// <see cref="Release"/>, which keeps an SSH handshake from finishing.
/// </summary>
public sealed class TcpRelay : IAsyncDisposable
{
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly bool _holdUpstream;
    private readonly TcpListener _listener;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _nextHold;
    private readonly List<TaskCompletionSource> _held = [];
    private readonly List<Pair> _pairs = [];
    private readonly List<Task> _work = [];
    private readonly object _gate = new();
    private int _accepted;
    private int _open;
    private bool _disposed;
    private volatile bool _frozen;

    /// <summary>Listens on a free loopback port and relays to the fixture's <paramref name="upstreamPort"/>.</summary>
    public TcpRelay(int upstreamPort, bool holdUpstream = false, int listenPort = 0)
        : this(FixtureHost.Address, upstreamPort, holdUpstream, listenPort)
    {
    }

    /// <summary>
    /// Listens on a free loopback port (or <paramref name="listenPort"/>) and
    /// relays to <paramref name="upstreamHost"/>:<paramref name="upstreamPort"/>.
    /// </summary>
    public TcpRelay(string upstreamHost, int upstreamPort, bool holdUpstream = false, int listenPort = 0)
    {
        _upstreamHost = upstreamHost;
        _upstreamPort = upstreamPort;
        _holdUpstream = holdUpstream;
        _listener = new TcpListener(IPAddress.Loopback, listenPort);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Track(AcceptLoopAsync());
    }

    /// <summary>The loopback port clients connect to.</summary>
    public int Port { get; }

    /// <summary>
    /// Bytes a second each way; 0 is unlimited. Set it before a connection is
    /// accepted; the average is kept with a stopwatch, at most 50 ms of idle time
    /// is banked, and the sockets get 64 KiB buffers, so a copy is paced rather
    /// than bursty.
    /// </summary>
    public int BytesPerSecond { get; set; }

    /// <summary>The most idle time a paced pump may spend as a burst; see the pump.</summary>
    private const double MaxCreditMilliseconds = 50;

    /// <summary>Client connections accepted so far.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>Relayed pairs whose client side is still open.</summary>
    public int Open => Volatile.Read(ref _open);

    private long _toUpstream;
    private long _toClient;

    /// <summary>Bytes relayed from the client to the server so far.</summary>
    public long ToUpstream => Interlocked.Read(ref _toUpstream);

    /// <summary>Bytes relayed from the server to the client so far.</summary>
    public long ToClient => Interlocked.Read(ref _toClient);

    /// <summary>Resets every open pair (a TCP RST to the client) and keeps listening.</summary>
    public void Drop()
    {
        Pair[] pairs;
        lock (_gate)
        {
            pairs = [.. _pairs];
        }

        foreach (Pair pair in pairs)
        {
            pair.Close();
        }
    }

    /// <summary>Stops accepting new connections; pairs already open stay open.</summary>
    public void StopListening()
    {
        try
        {
            _listener.Stop();
        }
        catch (SocketException)
        {
            // Already stopped.
        }
    }

    /// <summary>Lets a <c>holdUpstream</c> relay pass the server's bytes on.</summary>
    public void Release()
    {
        _released.TrySetResult();
        Interlocked.Exchange(ref _nextHold, null)?.TrySetResult();
        TaskCompletionSource[] held;
        lock (_held)
        {
            held = [.. _held];
            _held.Clear();
        }

        foreach (TaskCompletionSource hold in held)
        {
            hold.TrySetResult();
        }
    }

    /// <summary>Holds the next pair upstream bytes until <see cref="Release"/>.</summary>
    public void HoldNext() => _nextHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Stops copying in both directions while keeping every socket open: the
    /// link goes silent without a reset, as a dead-but-not-closed connection
    /// does. Reads already in flight are cancelled too, so a chunk that was on
    /// the wire is not delivered after the freeze (vetting K-7).
    /// </summary>
    public void Freeze()
    {
        _frozen = true;
        Pair[] pairs;
        lock (_gate)
        {
            pairs = [.. _pairs];
        }

        foreach (Pair pair in pairs)
        {
            pair.CancelRead();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        StopListening();
        Drop();
        Task[] work;
        lock (_gate)
        {
            work = [.. _work];
        }

        try
        {
            await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A socket that will not close must not hang the test run.
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            if (Volatile.Read(ref _disposed))
            {
                client.Dispose();
                return;
            }

            Interlocked.Increment(ref _accepted);
            Track(HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        var upstream = new TcpClient();
        Pair? pair = null;
        try
        {
            await upstream.ConnectAsync(_upstreamHost, _upstreamPort).ConfigureAwait(false);
            if (BytesPerSecond > 0)
            {
                client.ReceiveBufferSize = 64 * 1024;
                client.SendBufferSize = 64 * 1024;
                upstream.ReceiveBufferSize = 64 * 1024;
                upstream.SendBufferSize = 64 * 1024;
            }

            pair = new Pair(client, upstream, this);
            lock (_gate)
            {
                if (_disposed)
                {
                    pair.Close();
                    return;
                }

                _pairs.Add(pair);
                Interlocked.Increment(ref _open);
                pair.Counted = true;
            }

            TaskCompletionSource? hold = Interlocked.Exchange(ref _nextHold, null);
            if (hold is not null)
            {
                lock (_held)
                {
                    _held.Add(hold);
                }
            }

            Task? gate = hold?.Task ?? (_holdUpstream ? _released.Task : null);
            Task toUpstream = PumpAsync(pair, client, upstream, gate: null);
            Task toClient = PumpAsync(pair, upstream, client, gate);
            await Task.WhenAll(toUpstream, toClient).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            // The upstream end refused: the client sees a closed connection.
        }
        finally
        {
            if (pair is not null)
            {
                pair.Close();
                lock (_gate)
                {
                    _pairs.Remove(pair);
                }
            }
            else
            {
                client.Dispose();
                upstream.Dispose();
            }
        }
    }

    private async Task PumpAsync(Pair pair, TcpClient from, TcpClient to, Task? gate)
    {
        bool ended = false;
        try
        {
            if (gate is not null)
            {
                _ = await Task.WhenAny(gate, pair.Closed.Task, pair.OtherEnded.Task).ConfigureAwait(false);
                if (pair.Closed.Task.IsCompleted)
                {
                    return;
                }

                if (!gate.IsCompleted)
                {
                    // The other direction ended normally while this one was
                    // still held: nothing is left to deliver to, so this one
                    // ends too and the pair closes (nightly 525: a held pair
                    // never closed after the app hung up).
                    ended = true;
                    return;
                }
            }

            NetworkStream source = from.GetStream();
            NetworkStream target = to.GetStream();
            byte[] buffer = new byte[16 * 1024];
            int rate = BytesPerSecond;
            long sent = 0;
            var pace = Stopwatch.StartNew();
            while (true)
            {
                if (_frozen)
                {
                    try
                    {
                        await pair.Closed.Task.WaitAsync(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Keep the sockets open and copy nothing.
                    }

                    if (pair.Closed.Task.IsCompleted)
                    {
                        return;
                    }

                    continue;
                }

                int read;
                try
                {
                    read = await source.ReadAsync(buffer, pair.Reads.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Freeze cut this read off: the top of the loop holds.
                    continue;
                }

                if (read == 0)
                {
                    // A normal end of stream: this direction is done, and the
                    // other one may finish. Only Drop resets with linger 0
                    // (vetting K-8).
                    try
                    {
                        // The other side may have closed the pair (a Drop, the
                        // test's dispose): TcpClient.Client is null then.
                        to.Client?.Shutdown(SocketShutdown.Send);
                    }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                    {
                        // Already gone.
                    }

                    ended = true;
                    return;
                }

                if (_frozen)
                {
                    // Frozen between the read and the write: the chunk is held,
                    // never delivered (vetting K-7).
                    continue;
                }

                if (ReferenceEquals(from, pair.Client))
                {
                    Interlocked.Add(ref _toUpstream, read);
                }
                else
                {
                    Interlocked.Add(ref _toClient, read);
                }

                await target.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                if (rate > 0)
                {
                    // A link does not bank its idle time: at most 50 ms of credit
                    // (about three ticks of Windows' timer, so a late wake-up does
                    // not lower the rate) is kept, and a quiet spell never comes
                    // back as a burst at full speed (2026-12-11).
                    sent += read;
                    double elapsed = pace.Elapsed.TotalMilliseconds;
                    double due = sent * 1000.0 / rate;
                    if (due < elapsed - MaxCreditMilliseconds)
                    {
                        due = elapsed - MaxCreditMilliseconds;
                        sent = (long)(due * rate / 1000.0);
                    }

                    double behind = due - elapsed;
                    if (behind > 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(behind)).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // A closed side ends the pump.
        }
        finally
        {
            pair.PumpEnded(abort: !ended);
        }
    }

    private void Track(Task task)
    {
        lock (_gate)
        {
            _work.Add(task);
        }
    }

    private sealed class Pair
    {
        private readonly TcpRelay _relay;
        private int _closed;
        private int _pumps = 2;

        public Pair(TcpClient client, TcpClient upstream, TcpRelay relay)
        {
            Client = client;
            Upstream = upstream;
            _relay = relay;
        }

        public TcpClient Client { get; }

        public TcpClient Upstream { get; }

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set when one direction ended normally: a direction still held at its gate ends then too.</summary>
        public TaskCompletionSource OtherEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Cuts a read already in flight: <see cref="TcpRelay.Freeze"/> uses it (vetting K-7).</summary>
        public CancellationTokenSource Reads { get; } = new();

        public bool Counted { get; set; }

        public void CancelRead()
        {
            try
            {
                Reads.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The pair is gone.
            }
        }

        /// <summary>
        /// One direction ended. A normal end lets the other one finish and the
        /// pair closes when it does; an error, or <see cref="TcpRelay.Drop"/>,
        /// closes both now (vetting K-8).
        /// </summary>
        public void PumpEnded(bool abort)
        {
            if (abort)
            {
                Close();
                return;
            }

            if (Interlocked.Decrement(ref _pumps) == 0)
            {
                Close(abort: false);
            }
            else
            {
                OtherEnded.TrySetResult();
            }
        }

        public void Close() => Close(abort: true);

        public void Close(bool abort)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            Closed.TrySetResult();
            CancelRead();
            if (abort)
            {
                try
                {
                    Client.Client.LingerState = new LingerOption(true, 0);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    // Already gone.
                }
            }

            Client.Dispose();
            Upstream.Dispose();
            if (Counted)
            {
                Counted = false;
                Interlocked.Decrement(ref _relay._open);
            }
        }
    }
}
