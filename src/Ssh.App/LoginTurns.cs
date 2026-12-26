namespace Ssh.App;

/// <summary>
/// At most eight logins at a time at one server (PLAN.md 3.6): OpenSSH drops connections at random once ten have
/// not logged in yet. A tab on the screen may be the ninth, so that it does not wait behind background tabs that
/// stand at a question. The rest wait here for their turn, for which no thread is held.
/// </summary>
internal static class LoginTurns
{
    public const int AtOnce = 8;

    /// <summary>OpenSSH's LoginGraceTime: it has closed a login that took longer, and counts it no more.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(2);

    /// <summary>A server counts a login a moment longer than it lasts for us: the next one starts this much after it.</summary>
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(100);

    /// <summary>The servers somebody logs in to now; nobody waits at one that has a place free for him. The lock too.</summary>
    private static readonly Dictionary<string, Server> Servers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes a place at <paramref name="server"/> (host:port), waiting for one when all are taken; disposing the answer
    /// gives it back.
    /// </summary>
    /// <param name="order">Who started earlier (the lower) goes first.</param>
    /// <param name="onScreen">Asked, on any thread: a tab on the screen goes before the others and may be the ninth.</param>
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
                GiveBack(server); // its turn came as it was cancelled
            }

            throw;
        }
    }

    /// <summary>A tab has come on the screen: when it waits, the ninth place may be free for it.</summary>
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

    /// <summary>Gives a free place to the one whose turn it is, if there are both.</summary>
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
