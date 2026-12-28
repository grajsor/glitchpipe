// The forwarded agent: its count of signatures, the question before one, and what is said when too many agent or X11
// channels are open.
namespace Ssh.App;

public sealed partial class Session
{
    private const string AgentRefusal = "agent: more than 8 at once, one was refused";

    /// <summary>As last looked up by any tab on this connection.</summary>
    public bool AgentForwardedHasKey => Volatile.Read(ref (_agentCounter ?? this)._agentHasKey);

    /// <summary>
    /// How many signatures the server asked of this connection's forwarded agent (agent message 13), refused ones
    /// included (PLAN.md 3.10).
    /// </summary>
    public int AgentSignatures => Volatile.Read(ref (_agentCounter ?? this)._agentSignatures);

    /// <summary>Raised off the UI thread.</summary>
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
    /// Raised off the UI thread with the text to show, when a channel is refused because too many are open. This
    /// happens once per connection for agent channels and once for X11 (PLAN.md 3.10, 3.11).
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
    /// Asked before a forwarded agent signs; it says yes at once while the setting is off (PLAN.md 3.10). A tab
    /// registers it on the shared connection, so a tab that is still open is asked, not just the one that opened the
    /// first shell.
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

    /// <summary>Null when no tab is left.</summary>
    internal Func<SignQuestion, bool>? NewestAgentSignQuestion => _shared?.NewestAsker ?? _agentSignQuestion;

    /// <summary>
    /// Whether the agent may make this signature. Requests made together take turns (PLAN.md 3.10), as a tab shows no
    /// second question with the same words, and it would count as refused unseen.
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

    public bool AgentSigningAllowed => _shared?.AgentSigningAllowed ?? Volatile.Read(ref _agentSigningAllowed) != 0;

    /// <summary>Later signatures on this connection are not asked about (PLAN.md 3.10).</summary>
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
        // While no tab listens nothing is said, and a later refusal still is.
        if (Volatile.Read(ref _channelRefused) is { } say && Interlocked.Exchange(ref said, 1) == 0)
        {
            say(word);
        }
    }
}
