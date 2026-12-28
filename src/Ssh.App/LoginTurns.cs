namespace Ssh.App;

/// <summary>
/// At most eight logins at once per server (PLAN.md 3.6), as OpenSSH drops connections at random once ten have not
/// logged in. A tab on the screen may be the ninth, so that it does not wait behind background tabs that stand at a
/// question. The others wait for their turn without holding a thread.
/// </summary>
internal static class LoginTurns
{
    public const int AtOnce = 8;

    /// <summary>OpenSSH's LoginGraceTime: it has closed a login that took longer, and no longer counts it.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(2);

    /// <summary>A server counts a login a moment longer than we do, so the next one starts this much later.</summary>
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(100);

    /// <summary>The servers with logins now; this is also the lock. Nobody waits at a server that has a free place.</summary>
    private static readonly Dictionary<string, Server> Servers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes a place at <paramref name="server"/> (host:port), waiting if all are taken. Disposing the result gives it
    /// back.
    /// </summary>
    /// <param name="order">The one who started earlier (lower) goes first.</param>
    /// <param name="onScreen">Asked on any thread. A tab on the screen goes first and may be the ninth.</param>
    /// <param name="waits">Told true when it has to wait, and false when its turn has come.</param>
    public static async Task<IDisposable> TakeAsync(
        string server, long order, Func<bool> onScreen, Action<bool> waits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waiter = new Waiter(order, onScreen, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (Servers)
        {
            if (!Servers.TryGetValue(server, out Server? at))
            {
                Servers[server] = at = new Server();
            }

            if (HasPlace(at, onScreen))
            {
                at.Taken++;
                return new Place(server);
            }

            at.Waiting.Add(waiter);
        }

        try
        {
            waits(true);
            await waiter.Turn.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(Between, cancellationToken).ConfigureAwait(false);
            waits(false);
            return new Place(server);
        }
        catch
        {
            bool stillWaited;
            lock (Servers)
            {
                stillWaited = Servers[server].Waiting.Remove(waiter);
            }

            if (!stillWaited)
            {
                GiveBack(server); // its turn came just as it was cancelled
            }

            throw;
        }
    }

    /// <summary>A tab came on the screen, so the ninth place may now be free for it.</summary>
    public static void LookAgain()
    {
        lock (Servers)
        {
            foreach (Server at in Servers.Values)
            {
                CallNext(at);
            }
        }
    }

    private static bool HasPlace(Server at, Func<bool> onScreen) =>
        at.Taken < AtOnce || (at.Taken == AtOnce && onScreen());

    private static void GiveBack(string server)
    {
        lock (Servers)
        {
            Server at = Servers[server];
            at.Taken--;
            CallNext(at);
            if (at.Taken == 0)
            {
                _ = Servers.Remove(server);
            }
        }
    }

    private static void CallNext(Server at)
    {
        if (at.Waiting.MinBy(waiter => (waiter.OnScreen() ? 0 : 1, waiter.Order)) is { } next && HasPlace(at, next.OnScreen))
        {
            _ = at.Waiting.Remove(next);
            at.Taken++;
            next.Turn.SetResult();
        }
    }

    private sealed class Server
    {
        public int Taken { get; set; }

        public List<Waiter> Waiting { get; } = [];
    }

    private sealed record Waiter(long Order, Func<bool> OnScreen, TaskCompletionSource Turn);

    /// <summary>One login's place, given back once: when it is disposed, or after <see cref="Longest"/>.</summary>
    private sealed class Place : IDisposable
    {
        private readonly string _server;
        private readonly Timer _limit;
        private int _givenBack;

        public Place(string server)
        {
            _server = server;
            _limit = new Timer(_ => Dispose(), null, Longest, Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _givenBack, 1) == 0)
            {
                _limit.Dispose();
                GiveBack(_server);
            }
        }
    }
}
