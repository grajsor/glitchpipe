// The forwarded agent: its count of signatures, the question before one, and what is said
namespace Ssh.App;

// when too many agent or X11 channels are open.
public sealed partial class Session
{
    private const string AgentRefusal = "agent: more than 8 at once, one was refused";

    /// <summary>The agent holds the session's key, as last looked up for any tab on this connection.</summary>
    public bool AgentForwardedHasKey => Volatile.Read(ref (_agentCounter ?? this)._agentHasKey);

    /// <summary>
    /// Signature requests the server made through this connection's forwarded
    /// agent (agent message 13, refused ones included), its own count from zero
    /// (PLAN.md 3.10).
    /// </summary>
    public int AgentSignatures => Volatile.Read(ref (_agentCounter ?? this)._agentSignatures);

    /// <summary>Raised off the UI thread each time <see cref="AgentSignatures"/> rises.</summary>
    public event Action? AgentSignatureUsed
    {
        add
        {
            Session counter = _agentCounter ?? this;
            lock (counter._agentUsedGate)
            {
                counter._agentSignatureUsed += value;
            }
        }

        remove
        {
            Session counter = _agentCounter ?? this;
            lock (counter._agentUsedGate)
            {
                counter._agentSignatureUsed -= value;
            }
        }
    }

    /// <summary>
    /// Raised off the UI thread with what to say when an agent or X11 channel is refused
    /// because too many are open: once a connection for each (PLAN.md 3.10, 3.11).
    /// </summary>
    public event Action<string>? ChannelRefused
    {
        add
        {
            Session counter = _agentCounter ?? this;
            lock (counter._agentUsedGate)
            {
                counter._channelRefused += value;
            }
        }

        remove
        {
            Session counter = _agentCounter ?? this;
            lock (counter._agentUsedGate)
            {
                counter._channelRefused -= value;
            }
        }
    }

    private Action? _agentSignatureUsed;
    private Action<string>? _channelRefused;

    /// <summary>
    /// Asked before a forwarded agent signs; it says yes at once while the
    /// setting is off (PLAN.md 3.10). A tab registers its question on the
    /// shared connection so the connection's one handler asks a tab that is
    /// still alive, never the one that happened to open the first shell (A-9).
    /// </summary>
    public Func<SignQuestion, bool>? AgentSignQuestion
    {
        get => _agentSignQuestion;
        set
        {
            Func<SignQuestion, bool>? previous = _agentSignQuestion;
            _agentSignQuestion = value;
            if (_shared is { } shared)
            {
                shared.RemoveAsker(previous);
                if (value is not null)
                {
                    shared.RegisterAsker(value);
                }
            }
        }
    }

    private Func<SignQuestion, bool>? _agentSignQuestion;

    /// <summary>The live tab that answers a sign question now, or null when none is left.</summary>
    internal Func<SignQuestion, bool>? NewestAgentSignQuestion => _shared?.NewestAsker ?? _agentSignQuestion;

    /// <summary>
    /// Whether the agent may make this signature. Those asked for together take turns (PLAN.md 3.10): one tab
    /// shows no second question with the same words, and it would count as refused without having been seen.
    /// </summary>
    private bool MaySign(SignQuestion question)
    {
        try
        {
            _signTurn.Wait(question.Gone);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            return MayForwardAgent() && (NewestAgentSignQuestion is { } ask ? ask(question) : !AsksBeforeAgentSigns() && !NewHostKeys.Holds(HostKeyId));
        }
        finally
        {
            _ = _signTurn.Release();
        }
    }

    /// <summary>True once the user allowed every signature on this connection.</summary>
    public bool AgentSigningAllowed => _shared?.AgentSigningAllowed ?? Volatile.Read(ref _agentSigningAllowed) != 0;

    /// <summary>Stops asking for this connection: later signatures pass (PLAN.md 3.10).</summary>
    public void AllowAgentSigning()
    {
        Volatile.Write(ref _agentSigningAllowed, 1);
        _shared?.AllowAgentSigning();
    }

    private void CountAgentSignature()
    {
        _ = Interlocked.Increment(ref _agentSignatures);
        Volatile.Read(ref _agentSignatureUsed)?.Invoke();
    }

    private void SayRefused(ref int said, string word)
    {
        // Before a tab listens nothing is said: the next refusal is.
        if (Volatile.Read(ref _channelRefused) is { } say && Interlocked.Exchange(ref said, 1) == 0)
        {
            say(word);
        }
    }
}
