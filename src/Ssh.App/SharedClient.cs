using Renci.SshNet;

namespace Ssh.App;

/// <summary>One <see cref="SshClient"/> and the sessions sharing it; the last release disposes it.</summary>
internal sealed class SharedClient
{
    private readonly Action _lastRelease;
    private readonly object _askersGate = new();
    private readonly List<Func<SignQuestion, bool>> _askers = [];
    private int _agentSigningAllowed;
    private bool _forwardsAgent;
    private int _count = 1;

    public SharedClient(SshClient client, Action lastRelease)
    {
        Client = client;
        _lastRelease = lastRelease;
    }

    public SshClient Client { get; }

    /// <summary>
    /// True once the server agreed to forward the agent. OpenSSH says so to the first shell that asks and no to every
    /// later one, though the agent works in them all (PLAN.md 3.10).
    /// </summary>
    public bool ForwardsAgent
    {
        get => Volatile.Read(ref _forwardsAgent);
        set => Volatile.Write(ref _forwardsAgent, value);
    }

    /// <summary>The live tab that answers a sign question now: the newest registered, or null.</summary>
    public Func<SignQuestion, bool>? NewestAsker
    {
        get
        {
            lock (_askersGate)
            {
                return _askers.Count > 0 ? _askers[^1] : null;
            }
        }
    }

    /// <summary>A tab's question joins the connection's; registering again makes it the newest.</summary>
    public void RegisterAsker(Func<SignQuestion, bool> ask)
    {
        lock (_askersGate)
        {
            _ = _askers.Remove(ask);
            _askers.Add(ask);
        }
    }

    /// <summary>True once the user allowed every signature on this connection.</summary>
    public bool AgentSigningAllowed => Volatile.Read(ref _agentSigningAllowed) != 0;

    /// <summary>Stops asking for this connection: later signatures pass (PLAN.md 3.10).</summary>
    public void AllowAgentSigning() => Volatile.Write(ref _agentSigningAllowed, 1);

    public void RemoveAsker(Func<SignQuestion, bool>? ask)
    {
        if (ask is null)
        {
            return;
        }

        lock (_askersGate)
        {
            _ = _askers.Remove(ask);
        }
    }

    public int Count => Volatile.Read(ref _count);

    /// <summary>A user has gone and others are left. Raised on the thread that released.</summary>
    public event Action? Left;

    public void Add() => Interlocked.Increment(ref _count);

    /// <summary>
    /// Counts one more user only while the connection has one left; false once
    /// the last release is disposing it. <see cref="Add"/> is for callers that
    /// already hold a user.
    /// </summary>
    public bool TryAdd()
    {
        while (true)
        {
            int count = Volatile.Read(ref _count);
            if (count <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _count, count + 1, count) == count)
            {
                return true;
            }
        }
    }

    /// <summary>One session left; true when it was the last and the connection was disposed.</summary>
    public bool Release()
    {
        if (Interlocked.Decrement(ref _count) != 0)
        {
            Left?.Invoke();
            return false;
        }

        _lastRelease();
        return true;
    }
}
