using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;

namespace Ssh.App;

public enum AuthKind
{
    Key,
    Password,
    Kerberos,
    Agent,
}

/// <summary>What the user chose in the connect form.</summary>
public sealed class AuthRequest
{
    public AuthKind Kind { get; init; }

    /// <summary>Empty for a key request means the OpenSSH default key.</summary>
    public string KeyPath { get; init; } = string.Empty;

    public string? Passphrase { get; set; }

    public string? Password { get; set; }

    /// <summary>
    /// Asks for an encrypted key's passphrase (display name, attempt); null
    /// cancels. Used only when the key is opened without a passphrase and the
    /// agent has no unlocked copy.
    /// </summary>
    public Func<string, int, string?>? AskPassphrase { get; set; }

    /// <summary>
    /// Asks for a password (attempt); null cancels. Used when no password is
    /// set, and again after the server refuses a saved or typed one.
    /// </summary>
    public Func<int, string?>? AskPassword { get; set; }

    /// <summary>
    /// Asks for the password as a keyboard-interactive prompt words it, given as to <see cref="AskKeyboardPrompt"/>:
    /// what the app takes for the password may be something else. <see cref="AskPassword"/> asks when it is not set.
    /// </summary>
    public Func<string, string?>? AskPasswordPrompt { get; set; }

    /// <summary>
    /// The server refused what it was given, <c>the password</c>, say, and asks once more: called before the next
    /// question. Not called for a password that it took and asks one more step after.
    /// </summary>
    public Action<string>? TryRefused { get; set; }

    /// <summary>The server let the login in. A question that is still open then has no use: a push was approved, say.</summary>
    public Action? LoggedIn { get; set; }

    /// <summary>
    /// The password saved for this login, null when there is none: the first
    /// answer when <see cref="Password"/> is empty. Called when the server asks,
    /// so after the host key is accepted, and never on the UI thread.
    /// </summary>
    public Func<string?>? SavedPassword { get; set; }

    /// <summary>
    /// <see cref="AskPassword"/> and <see cref="SavedPassword"/> are only for a server that wants a password after it
    /// accepted the key: a refused key goes back to the connection dialog, which has a field for the password.
    /// </summary>
    public bool PasswordAfterKeyOnly { get; init; }

    /// <summary>
    /// Asks for a further hidden keyboard-interactive prompt; null ends the login. The text is the server's, sanitized
    /// by <see cref="KeyboardInteractivePolicy.PromptText"/>, with <c>(user@host) </c> in front of its last line.
    /// </summary>
    public Func<string, string?>? AskKeyboardPrompt { get; set; }

    /// <summary>
    /// Asks for an echoed keyboard-interactive prompt, worded as for <see cref="AskKeyboardPrompt"/>; not set
    /// answers it empty, as this app did before stage 2.
    /// </summary>
    public Func<string, string?>? AskEchoedPrompt { get; set; }

    /// <summary>
    /// What a server says during its login, never empty: its banner and its keyboard-interactive
    /// instruction, once per request, sanitized by <see cref="KeyboardInteractivePolicy.LoginText"/>. Before it,
    /// why no default key is offered.
    /// </summary>
    public Action<string>? ShowLoginText { get; set; }

    /// <summary>
    /// The instruction of the keyboard-interactive request that asks now, sanitized as above: a page that asks has no
    /// terminal above its question. Empty when there is none, and while the password method asks.
    /// </summary>
    public string Instruction { get; set; } = string.Empty;

    /// <summary>Display names of the keys offered, for refusal messages.</summary>
    public IReadOnlyList<string> KeyPaths { get; set; } = [];

    /// <summary>
    /// For a proxy with a user (<see cref="ConnectOptions.Proxy"/>), on the target's request;
    /// <see cref="Session"/> hands it to the hop that dials the proxy. Never stored here.
    /// </summary>
    public string? ProxyPassword { get; set; }

    /// <summary>
    /// Makes the Kerberos context for a host; null means Windows SSPI
    /// (<see cref="SspiKerberosContext"/>). LiveTests put the fixture's realm here.
    /// </summary>
    public Func<string, IGssapiContext>? KerberosContext { get; init; }

    /// <summary>Delegate the Kerberos ticket to the server (PLAN.md 3.12); off unless asked for.</summary>
    public bool DelegateKerberos { get; init; }

    /// <summary>
    /// Drops the questions, which point at the tab that asked them: the
    /// connection's login methods keep this request, and a closed tab must not
    /// stay reachable through a connection its copy still uses (vetting F12-2).
    /// </summary>
    public void ForgetQuestions()
    {
        AskPassphrase = null;
        AskPassword = null;
        AskPasswordPrompt = null;
        TryRefused = null;
        LoggedIn = null;
        SavedPassword = null;
        AskKeyboardPrompt = null;
        AskEchoedPrompt = null;
        ShowLoginText = null;
        ForgetSecrets();
    }

    /// <summary>
    /// Drops the plain secrets once the login can no longer read them; Duplicate
    /// and reconnect use <see cref="Session.PasswordUsed"/> and the like (D1).
    /// </summary>
    public void ForgetSecrets()
    {
        Passphrase = null;
        Password = null;
        ProxyPassword = null;
    }
}

/// <summary>Per-connection options (PLAN.md 3.4, 3.5), already resolved against the settings.</summary>
public sealed record ConnectOptions
{
    /// <summary>Zero turns keepalives off.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Offer <c>zlib@openssh.com</c> before <c>none</c>.</summary>
    public bool Compression { get; init; }

    /// <summary>
    /// Offer the older algorithms too, after the others (PLAN.md 3.4). For the target alone: a jump host has its own
    /// (<see cref="JumpHost.OlderAlgorithms"/>).
    /// </summary>
    public bool OlderAlgorithms { get; init; }

    /// <summary>Sent as <c>env</c> requests after <c>COLORTERM</c>; the server decides (AcceptEnv).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Environment { get; init; } = [];

    /// <summary>Started after login; one that fails is named and the session stays.</summary>
    public IReadOnlyList<PortForward> Forwards { get; init; } = [];

    /// <summary>Null connects directly. Its password travels in <see cref="AuthRequest.ProxyPassword"/>.</summary>
    public ProxySetting? Proxy { get; init; }

    /// <summary>The command that serves the files (PLAN.md 7.1); empty is the server's own SFTP.</summary>
    public string FilesCommand { get; init; } = string.Empty;

    /// <summary>Null connects directly; else the target is reached through this host (PLAN.md 3.9).</summary>
    public JumpHost? Jump { get; init; }

    /// <summary>Lend the server the local SSH agent (PLAN.md 3.10); off unless asked for.</summary>
    public bool ForwardAgent { get; init; }

    /// <summary>Offer every agent key; otherwise only the session's authenticated key.</summary>
    public bool ForwardAllAgentKeys { get; init; }

    /// <summary>Forward the server's X11 programs to this X server (PLAN.md 3.11); null is off.</summary>
    public X11Display? X11 { get; init; }

    /// <summary>
    /// The connection's timeout: the TCP connect, each wait for the server
    /// while connecting, and the file tab's SFTP start. The app always uses
    /// 10 s; only tests set it shorter, so a test that waits it out need not
    /// take 10 s (the 2026-12-14 slow-test findings, D).
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// A hop on the way to the target: a saved session's target and the auth it
/// connects with; <paramref name="Via"/> is the one before it.
/// </summary>
public sealed record JumpHost(string Name, string Target, AuthRequest Auth, JumpHost? Via = null)
{
    /// <summary>This host's own session allows older algorithms (PLAN.md 3.9), whatever the target's does.</summary>
    public bool OlderAlgorithms { get; init; }
}

/// <summary>An unknown host key: the UI decides whether to trust it.</summary>
public sealed class HostKeyQuestion
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string KeyType { get; init; }

    public required string Fingerprint { get; init; }

    /// <summary>
    /// Other key types known_hosts already holds for this host (friendly
    /// names, e.g. <c>RSA</c>). Non-empty means the server presented a type we
    /// have never seen for a host we know: the UI must say so.
    /// </summary>
    public IReadOnlyList<string> OtherKnownTypes { get; init; } = [];

    /// <summary>known_hosts is UTF-16 and is not written: the key counts for this connection only, and the UI must say so.</summary>
    public bool NotSaved { get; init; }

    public bool Accept { get; set; }
}

/// <summary>
/// A host key that does not match the stored one: enough for the tab to word
/// its question and to replace the entry (PLAN.md 2.1).
/// </summary>
public sealed record ChangedHostKey(
    string Host,
    int Port,
    string KeyType,
    byte[] KeyBlob,
    string Offered,
    string Stored);

/// <summary>A connect failure already reduced to one user-facing line.</summary>
public sealed class SshConnectException : Exception
{
    public SshConnectException()
    {
    }

    public SshConnectException(string message)
        : base(message)
    {
    }

    public SshConnectException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The concrete encrypted key the user must unlock, when known.</summary>
    public string? KeyPath { get; init; }

    /// <summary>
    /// The key the server sent when it does not match the stored one, so the tab
    /// can offer to replace it (PLAN.md 2.1); null for every other failure.
    /// </summary>
    public ChangedHostKey? ChangedHostKey { get; init; }

    /// <summary>
    /// The server refused the key, or there is no default one, and a password (or
    /// keyboard-interactive) may still work, so the UI can ask for one, as ssh(1) does.
    /// </summary>
    public bool PasswordAllowed { get; init; }

    /// <summary>The login did not go through, for whatever reason; false once the server took it and only the shell failed.</summary>
    public bool LoginFailed { get; init; }

    /// <summary>
    /// The server did not say no to the password it was sent: it took it and wanted one more step, a code, say, which
    /// failed, or the user ended the login at a question after it, or the server had no room or was going down.
    /// </summary>
    public bool PasswordNotRefused { get; init; }

    /// <summary>The server refused a key and then only cut the line, which may have been for that.</summary>
    public bool CutAfterKey { get; init; }

    /// <summary>The user cancelled a login question (passphrase or password).</summary>
    public bool Cancelled { get; init; }

    /// <summary>
    /// The server could not be reached or the connection broke: trying again
    /// later may work. False for refusals (auth, host key, algorithms), and set so
    /// once a login's <see cref="CutAfterKey"/> repeats itself.
    /// </summary>
    public bool Retryable { get; set; }

    /// <summary>
    /// The server was refused for its algorithms, and the target's session would reach it if it allowed the older ones.
    /// False for a jump host: that is another session's choice, which the message names.
    /// </summary>
    public bool OlderWouldHelp { get; init; }

    /// <summary>The jump host whose own connection failed; null when it was the target's, or the way to a host failed.</summary>
    public JumpHost? Hop { get; init; }
}

public delegate void SessionDataHandler(ReadOnlySpan<byte> data);

/// <summary>
/// One SSH connection and its interactive shell, if the account has one, with no UI dependency. The
/// allow-list is applied, the host key is checked against
/// <c>known_hosts</c>, and raw shell bytes are raised through
/// <see cref="DataReceived"/>.
/// </summary>
public sealed partial class Session : IShellInput, IAsyncDisposable
{
    // 32 KiB keeps each read's string under the large-object threshold
    // (documentation/BENCHMARKS.md). SSH_READ_KIB=64 is the measuring seam for
    // comparing the two; anything else is the default.
    private static readonly int ShellBufferSize =
        (Environment.GetEnvironmentVariable("SSH_READ_KIB") == "64" ? 64 : 32) * 1024;

    /// <summary>The key trace, read once: null when SSH_KEY_TRACE is unset or empty, as StartupTrace.</summary>
    private static readonly string? KeyTrace =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } trace ? trace : null;
    private static readonly string[] DefaultKeyNames = ["id_rsa", "id_ecdsa", "id_ed25519"];

    /// <summary>
    /// A shell channel's receive window: the server may send this much before the
    /// terminal has read it, and it is reopened only as the terminal reads
    /// (fkshh.14). A slow terminal therefore holds back only its own shell; the
    /// connection's other channels keep running.
    /// </summary>
    private const uint ReceiveWindow = 1024 * 1024;

    private static readonly System.Buffers.SearchValues<char> NotInHost =
        System.Buffers.SearchValues.Create(" \t,*?!#|[]\"'\\/@");

    // The cell the control draws pictures on, whatever the font, and answers to CSI 16 t.
    private const uint CellPixelWidth = 10;
    private const uint CellPixelHeight = 20;

    private readonly Lock _gate = new();
    private readonly Lock _forwardsGate = new();
    private readonly List<ForwardRuntime> _forwardRuntimes = [];

    /// <summary>
    /// Held for each request about an R on this connection, asking again included: one that is removed while the server
    /// is asked for it is stopped once it listens. Never taken inside <see cref="_forwardsGate"/>.
    /// </summary>
    private readonly Lock _remoteForwardRequests = new();

    /// <summary>
    /// How long after the last answer a refused R is asked for again (PLAN.md 3.5), 5 minutes in all: the server can
    /// hold the old connection's port until it notices the loss.
    /// </summary>
    private static readonly TimeSpan[] AskAgainAfter =
        [.. new[] { 5, 10, 20, 40, 60, 60, 60, 45 }.Select(seconds => TimeSpan.FromSeconds(seconds))];
    private SshClient? _client;
    private ShellStream? _shell;
    private SharedClient? _shared;
    private List<PrivateKeyFile>? _keyFiles;
    private SshClient? _jumpClient;
    private List<PrivateKeyFile>? _jumpKeys;
    private readonly List<(SshClient Client, List<PrivateKeyFile> Keys)> _jumpLinks = [];
    private readonly List<string> _jumpNames = [];
    private bool _disposing;
    private bool _disposed;
    private bool _handlerFailed;
    private bool _writerFailed;
    private string? _hostKeyReject;

    /// <summary>The changed key of this attempt, for the tab's Replace question.</summary>
    private ChangedHostKey? _changedHostKey;
    private string? _lastError;
    private CancellationTokenSource? _monitor;

    /// <summary>When the server gave the shell; 0 until then.</summary>
    private long _shellStartedAt;

    /// <summary>Something was written to the shell that the terminal did not answer by itself.</summary>
    private volatile bool _shellWrittenTo;

    /// <summary>The shell failed right after its start, with nothing sent to it (PLAN.md 3.16).</summary>
    private volatile bool _shellFailedAtOnce;

    /// <summary>The reader is handing a piece of output over, which a log whose folder is behind can hold up.</summary>
    private volatile bool _delivering;

    /// <summary>The thread that hands the output to the terminal: what is written from it is the terminal's own answer.</summary>
    private int _readerThread;

    /// <summary>1 once a shared shell's reader, writer and monitor have started.</summary>
    private int _shellStarted;

    /// <summary>The shell's writer, once started; tests wait for it to end after a close.</summary>
    private Task? _writeLoop;
    private CancellationTokenSource? _tunnelMonitor;
    private int _tunnelLostRaised;
    private int _closedRaised;

    /// <summary><see cref="Closed"/> has been raised, or is being raised.</summary>
    public bool HasClosed => Volatile.Read(ref _closedRaised) != 0;
    private readonly ManualResetEventSlim _shellExited = new();
    private readonly System.Threading.Channels.Channel<byte[]> _outgoing =
        System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private int _sizePending;

    /// <summary>
    /// Raised on the session's reader thread, in order. A slow handler slows
    /// the remote down instead of buffering without limit. The span is valid only
    /// during the call; keep a copy if you need it.
    /// </summary>
    public event SessionDataHandler? DataReceived;

    public event Action<string>? Closed;

    /// <summary>
    /// Raised once by <see cref="ConnectAsync"/>, on its thread, when the login is through and before the shell's first
    /// output is read: what the terminal answers to that output must find its way back.
    /// </summary>
    public event Action? ShellStarting;

    /// <summary>
    /// Raised at most once, on the reader thread, after the last output: the server ended the shell at once and
    /// the connection goes on without one (PLAN.md 3.16). <see cref="HasShell"/> is false from here.
    /// </summary>
    public event Action? ShellEndedAtOnce;

    /// <summary>
    /// Raised at most once, on a thread-pool thread, when the jump connection
    /// of a tunnel opened by <see cref="OpenTunnelAsync"/> is lost. The argument
    /// is the jump client's last error, one line, or <c>connection lost</c>.
    /// Never raised once <see cref="DisposeAsync"/> has started, and never for
    /// a shell session.
    /// </summary>
    public event Action<string>? TunnelLost;

    /// <summary>
    /// Set before <see cref="Closed"/>: true when the connection broke, false
    /// when the server closed the shell (exit, logout).
    /// </summary>
    public bool ConnectionLost { get; private set; }

    public string Host { get; private set; } = string.Empty;

    public int Port { get; private set; } = 22;

    public string User { get; private set; } = string.Empty;

    /// <summary>The passphrase that opened the key; encrypted in memory, never stored (PLAN.md 7).</summary>
    public ProtectedSecret? PassphraseUsed { get; private set; }

    /// <summary>The password the server accepted; encrypted in memory; null when none was used.</summary>
    public ProtectedSecret? PasswordUsed { get; private set; }

    /// <summary>The passphrase that opened the jump host's key; encrypted in memory, never stored.</summary>
    public ProtectedSecret? JumpPassphraseUsed { get; private set; }

    /// <summary>The password the jump host accepted; encrypted in memory; null when none was used.</summary>
    public ProtectedSecret? JumpPasswordUsed { get; private set; }

    public uint Columns { get; private set; } = 120;

    public uint Rows { get; private set; } = 40;

    public bool IsConnected => _client is { IsConnected: true };

    /// <summary>
    /// False for an account the server gives no terminal or no shell (PLAN.md 3.16): the
    /// connection stays, for Files and the forwards, and nothing can be typed.
    /// </summary>
    public bool HasShell => _shell is not null;

    /// <summary>The server gave a shell and ended it at once (PLAN.md 3.16).</summary>
    public bool ShellFailedAtOnce => _shellFailedAtOnce;

    /// <summary>The tab's terminal has said that there is no shell.</summary>
    internal bool MissingShellNoted { get; set; }

    /// <summary>True while another session shares this one's connection (PLAN.md 3.6).</summary>
    public bool IsShared => _shared is { Count: > 1 };

    /// <summary>
    /// Bytes the shell has received that the terminal has not read yet (a test
    /// seam for the paced window, PLAN.md 6).
    /// </summary>
    public long UnreadOutput => _shell?.Length ?? 0;

    /// <summary>How many sessions, this one included, run on the connection.</summary>
    public int SharedCount => _shared?.Count ?? 1;

    public string KeyExchangeAlgorithm { get; private set; } = string.Empty;

    public string CipherAlgorithm { get; private set; } = string.Empty;

    public string MacAlgorithm { get; private set; } = string.Empty;

    /// <summary>The older algorithms the connection to the target uses (PLAN.md 2.2); empty for most.</summary>
    public IReadOnlyList<string> OlderAlgorithms { get; private set; } = [];

    /// <summary>The jump hosts whose own connection uses older ones, nearest first.</summary>
    private readonly List<(string Name, IReadOnlyList<string> Algorithms)> _olderJumps = [];

    /// <summary><c> · older algorithms</c>, <c> · older algorithms to bastion</c>, or empty while none is in use: a status line's warning.</summary>
    internal string OlderWarning
    {
        get
        {
            string jumps = string.Join(", ", _olderJumps.Select(jump => jump.Name));
            return OlderAlgorithms.Count == 0
                ? jumps.Length == 0 ? string.Empty : $" · older algorithms to {jumps}"
                : jumps.Length == 0 ? " · older algorithms" : $" · older algorithms, also to {jumps}";
        }
    }

    /// <summary>Which they are, for the tooltip: <c> · older: aes256-ctr, hmac-sha2-256</c>.</summary>
    internal string OlderDetails =>
        (OlderAlgorithms.Count > 0 ? $" · older: {string.Join(", ", OlderAlgorithms)}" : string.Empty) +
        string.Concat(_olderJumps.Select(jump => $" · older to {jump.Name}: {string.Join(", ", jump.Algorithms)}"));

    public string HostKeyAlgorithm { get; private set; } = string.Empty;

    public string HostKeyFingerprint { get; private set; } = string.Empty;

    public string ServerVersion { get; private set; } = string.Empty;

    /// <summary>The TERM value sent to the server.</summary>
    public string TerminalType { get; private set; } = TerminalTypes.Default;

    /// <summary>True when the server accepted <c>COLORTERM=truecolor</c>.</summary>
    public bool ColorTermAdvertised { get; private set; }

    /// <summary>The session's environment variables the server did not accept.</summary>
    public IReadOnlyList<string> RefusedEnvironment { get; private set; } = [];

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

    private readonly ForwardedChannelBudget _x11Budget = new(16);

    /// <summary>At most 8 agent channels at once; the ninth ends at once (PLAN.md 3.10).</summary>
    public ForwardedChannelBudget AgentChannels { get; } = new(8);

    private const string AgentRefusal = "agent: more than 8 at once, one was refused";

    /// <summary>The input queue's 8 MiB budget; a write over it is refused, not queued.</summary>
    public InputBacklog Backlog { get; } = new(8 * 1024 * 1024);

    /// <summary>The server accepted agent forwarding (asked for with <see cref="ConnectOptions.ForwardAgent"/>).</summary>
    public bool AgentForwarded { get; private set; }

    /// <summary>This shell asked the server for agent forwarding.</summary>
    public bool AgentForwardingAsked { get; private set; }

    /// <summary>The authenticated public key blob; null for password, keyboard-interactive and Kerberos.</summary>
    public byte[]? AuthenticatedKeyBlob { get; private set; }

    public bool AgentForwardedAllKeys { get; private set; }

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

    /// <summary>Raised off the UI thread when another tab on the connection has let go of it: <see cref="SharedCount"/> is lower.</summary>
    public event Action? SharedLeft
    {
        add
        {
            if (_shared is { } shared)
            {
                shared.Left += value;
            }
        }

        remove
        {
            if (_shared is { } shared)
            {
                shared.Left -= value;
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

    private readonly object _agentUsedGate = new();
    private Action? _agentSignatureUsed;
    private int _agentSignatures;
    private bool _agentHasKey;
    private Action<string>? _channelRefused;
    private int _agentRefusalSaid;
    private int _x11RefusalSaid;

    // The session whose connection this one shares (a Duplicate): the agent
    // handlers belong to the connection and count on the session that made it.
    private Session? _agentCounter;

    // "Allow for this connection": the forwarded agent then signs without a
    // second question (PLAN.md 3.10).
    private int _agentSigningAllowed;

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

    // The tab's host-key question, read through this field: the connection's
    // HostKeyReceived handler holds this session, never the tab, and once
    // DisposeAsync clears it a later host key (a re-key) is refused (F12-2).
    private Func<HostKeyQuestion, bool>? _askHostKey;

    // The logins this session made: their questions point at the tab, and the
    // connection's auth methods keep them; DisposeAsync forgets them (F12-2).
    private readonly List<AuthRequest> _logins = [];

    /// <summary>The live tab that answers a sign question now, or null when none is left.</summary>
    internal Func<SignQuestion, bool>? NewestAgentSignQuestion => _shared?.NewestAsker ?? _agentSignQuestion;

    // Of the session that answers the connection's agent channels.
    private readonly SemaphoreSlim _signTurn = new(1, 1);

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
            return MayForwardAgent() && (NewestAgentSignQuestion is { } ask ? ask(question) : !AsksBeforeAgentSigns());
        }
        finally
        {
            _ = _signTurn.Release();
        }
    }

    /// <summary>
    /// Whether to ask before each signature, read as each "every key" agent channel
    /// opens: with it off that channel is a plain pass-through on one pipe, until it is on.
    /// </summary>
    public Func<bool> AsksBeforeAgentSigns { get; set; } = () => false;

    /// <summary>
    /// Whether agent forwarding is allowed at all (Settings), read as a shell asks for it, as an agent channel opens and
    /// at each of its requests: taken back, it holds for a connection that is already up (PLAN.md 3.10).
    /// </summary>
    public Func<bool> MayForwardAgent { get; set; } = () => true;

    private static long _made;

    /// <summary>Which session was made earlier: its login's turn comes earlier too (PLAN.md 3.6).</summary>
    private readonly long _order = Interlocked.Increment(ref _made);

    /// <summary>Whether its tab is on the screen, where it logs in before the others that wait; asked on any thread.</summary>
    public Func<bool> IsOnScreen { get; set; } = () => false;

    /// <summary>The host whose login waits for its turn, and null once it has come; told on any thread.</summary>
    public Action<string?>? LoginWaits { get; set; }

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

    // The forwarding handlers belong to the client, not to one shell: a shared
    // Duplicate registers them once with the first shell and then copies these
    // (PLAN.md 3.6, 3.10 and 3.11).
    private bool _agentAnswered;
    private bool _x11Answered;
    private byte[]? _x11Cookie;

    /// <summary>The server accepted X11 forwarding (asked for with <see cref="ConnectOptions.X11"/>).</summary>
    public bool X11Forwarded { get; private set; }

    /// <summary>The jump host's saved-session name, or empty.</summary>
    public string JumpDisplay { get; private set; } = string.Empty;

    /// <summary>
    /// Whether the other session is on the same server. One address can be two machines, in two networks behind two jump
    /// hosts or proxies: another host key by another way in is another server. By the same way in it counts as the same: its
    /// key was replaced, or several machines answer to the name.
    /// </summary>
    internal bool IsOnServerOf(Session other) =>
        User == other.User && Host == other.Host && Port == other.Port &&
        (HostKeyFingerprint == other.HostKeyFingerprint || (JumpDisplay == other.JumpDisplay && ProxyDisplay == other.ProxyDisplay));

    /// <summary>
    /// How long the server took to answer the last <see cref="MeasureRoundTrip"/>,
    /// or how long the one on its way has waited when that is longer: the whole
    /// way, jump host and proxy included, and what a key press waits for too
    /// (queues, lost packets, a busy server). Null until a first answer.
    /// </summary>
    public TimeSpan? RoundTrip => (_client ?? _jumpClient)?.RoundTrip;

    /// <summary>The fastest answer on this connection, or null like <see cref="RoundTrip"/>.</summary>
    public TimeSpan? LowestRoundTrip => (_client ?? _jumpClient)?.LowestRoundTrip;

    /// <summary>
    /// Where <see cref="RoundTrip"/> is measured to when that is not the tab's
    /// own host: the jump host's name for an RDP tunnel, else empty.
    /// </summary>
    public string RoundTripTo => _client is null && _jumpClient is not null ? JumpDisplay : string.Empty;

    /// <summary>
    /// Asks the server for a reply, for <see cref="RoundTrip"/>; returns at once.
    /// Nothing is sent with keepalives off: such a connection is left to idle.
    /// </summary>
    public void MeasureRoundTrip()
    {
        if (_options.KeepAlive > TimeSpan.Zero)
        {
            (_client ?? _jumpClient)?.MeasureRoundTrip();
        }
    }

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

    /// <summary>The proxy the connection went through (<c>socks5 host:1080</c>), or empty.</summary>
    public string ProxyDisplay => _options.Proxy?.Display ?? string.Empty;

    /// <summary><c>zlib@openssh.com</c> or <c>none</c>, as negotiated.</summary>
    public string CompressionAlgorithm { get; private set; } = string.Empty;

    private ConnectOptions _options = new();

    /// <summary>Display form used in messages: <c>host:22</c> or <c>[host]:2222</c>.</summary>
    public static string DisplayHost(string host, int port) => port == 22 ? $"{host}:{port}" : $"[{host}]:{port}";

    /// <summary>
    /// One plain TCP connect to <paramref name="host"/>:<paramref name="port"/>, whichever of its
    /// addresses answers, closed at once: null when the port answers, or the check was cancelled;
    /// otherwise the message a connect gives. Never throws for network errors.
    /// </summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5); // a refusal took over 3 s on a busy laptop: Windows retries a connect after a reset (nightly 856)

    public static async Task<string?> ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            (await HostSocket.ConnectAsync(host, port, timeoutSource.Token).ConfigureAwait(false)).Dispose();
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return $"timed out connecting to {DisplayHost(host, port)}";
        }
        catch (SocketException ex)
        {
            return DescribeSocket(ex, host, port);
        }
    }

    public static (string User, string Host, int Port) ParseTarget(string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        string text = target.Trim();

        int at = text.LastIndexOf('@');
        if (at <= 0 || at == text.Length - 1)
        {
            throw new SshConnectException("target must be user@host[:port]");
        }

        string user = text[..at];
        string rest = text[(at + 1)..];
        string host;
        string portText;

        if (rest.StartsWith('['))
        {
            int close = rest.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                throw new SshConnectException("target must be user@host[:port]");
            }

            host = rest[1..close];
            string tail = rest[(close + 1)..];
            portText = tail.StartsWith(':') ? tail[1..] : string.Empty;
            if ((tail.Length > 0 && !tail.StartsWith(':')) || tail == ":")
            {
                throw new SshConnectException("target must be user@host[:port]");
            }
        }
        else
        {
            int colon = rest.LastIndexOf(':');
            if (colon > 0 && rest.IndexOf(':') == colon)
            {
                host = rest[..colon];
                portText = rest[(colon + 1)..];
                if (portText.Length == 0)
                {
                    throw new SshConnectException("target must be user@host[:port]");
                }
            }
            else
            {
                host = rest;
                portText = string.Empty;
            }
        }

        // More than one colon without brackets is only a bare IPv6 address
        // (as ssh(1) accepts it, port 22); anything else is ambiguous.
        if (host.Contains(':', StringComparison.Ordinal) &&
            !(System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? address) &&
              address.AddressFamily == AddressFamily.InterNetworkV6))
        {
            throw new SshConnectException("target must be user@host[:port]");
        }

        // These would change the meaning of a known_hosts line (a list, a
        // pattern, a comment or a second field), so they are never a host.
        if (host.Length == 0 || host.AsSpan().IndexOfAny(NotInHost) >= 0 || host.Any(char.IsControl))
        {
            throw new SshConnectException("target must be user@host[:port]");
        }

        int port = 22;
        if (portText.Length > 0 && (!int.TryParse(portText, out port) || port is < 1 or > 65535))
        {
            throw new SshConnectException("target must be user@host[:port]");
        }

        return (user, host, port);
    }

    public static string ExpandPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        if (trimmed == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) ||
            trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            trimmed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                trimmed[2..]);
        }

        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    public static string DefaultKnownHostsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".ssh",
        "known_hosts");

    /// <summary>The folder OpenSSH's default key lookup uses; SSH_KEY_DIR overrides it for tests.</summary>
    public static string KeyDirectory
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
            return string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")
                : ExpandPath(overridePath);
        }
    }

    /// <summary>
    /// The files OpenSSH without -i tries, in its order, if they exist:
    /// id_rsa, id_ecdsa, id_ed25519.
    /// </summary>
    public static IReadOnlyList<string> DefaultKeyFiles()
    {
        string directory = KeyDirectory;
        return DefaultKeyNames
            .Select(name => Path.Combine(directory, name))
            .Where(File.Exists)
            .ToArray();
    }

    /// <summary>
    /// A key path as typed or saved: <c>~/.ssh/name</c> means the key folder,
    /// so it names the same file <see cref="DisplayKey"/> shows (SSH_KEY_DIR in tests).
    /// </summary>
    public static string ResolveKeyPath(string path)
    {
        string trimmed = path.Trim();
        return trimmed.StartsWith("~/.ssh/", StringComparison.Ordinal) || trimmed.StartsWith(@"~\.ssh\", StringComparison.Ordinal)
            ? Path.Combine(KeyDirectory, trimmed[7..])
            : ExpandPath(trimmed);
    }

    /// <summary>
    /// What kind of file a key path as typed or saved names: that of
    /// <paramref name="opened"/>, the file that would be opened, with
    /// <c>~</c> and <c>%…%</c> filled in (PLAN.md 2.3). Nothing is opened.
    /// The user's own profile is no share to ask about, also when Windows keeps
    /// it on one: it is open already.
    /// </summary>
    public static PathKind KindOfKey(string path, out string opened)
    {
        opened = ResolveKeyPath(path);
        PathKind kind = PathKinds.Of(opened);
        return kind == PathKind.Network && IsInOwnProfile(opened, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            ? PathKind.Local
            : kind;
    }

    /// <summary>By the text alone, so nothing is asked of a share; a way up again (<c>..</c>) counts as outside.</summary>
    internal static bool IsInOwnProfile(string opened, string profile) =>
        profile.Length > 0 &&
        opened.Replace('/', '\\').StartsWith(profile.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase) &&
        !opened.Split('/', '\\').Contains("..");

    /// <summary>Display name for a key: ~/.ssh/name for the key folder, else the path.</summary>
    public static string DisplayKey(string path)
    {
        // GetFullPath asks the disk for the long name of a part with "~" in it:
        // a share's path is compared as it is, since a key list shows it unasked.
        string full = KindOfKey(path, out string opened) is PathKind.Network or PathKind.Device ? opened : Path.GetFullPath(opened);
        string directory = Path.GetFullPath(KeyDirectory);
        if (string.Equals(Path.GetDirectoryName(full), directory, StringComparison.OrdinalIgnoreCase))
        {
            return $"~/.ssh/{Path.GetFileName(full)}";
        }

        return path;
    }

    /// <summary>
    /// A key file's public key blob without opening the key: the <c>.pub</c>
    /// beside it, else the clear header of an OpenSSH key file (an encrypted
    /// one too). Null when neither gives it.
    /// </summary>
    public static byte[]? PublicKeyOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            string pub = path + ".pub";
            if (File.Exists(pub) &&
                File.ReadAllText(pub).Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries) is [_, string base64, ..])
            {
                return Convert.FromBase64String(base64);
            }

            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024)
            {
                return null;
            }

            const string Begin = "-----BEGIN OPENSSH PRIVATE KEY-----";
            const string End = "-----END OPENSSH PRIVATE KEY-----";
            string text = File.ReadAllText(path);
            int begin = text.IndexOf(Begin, StringComparison.Ordinal);
            int end = text.IndexOf(End, StringComparison.Ordinal);
            if (begin < 0 || end < begin)
            {
                return null;
            }

            byte[] data = Convert.FromBase64String(string.Concat(text[(begin + Begin.Length)..end].Where(c => !char.IsWhiteSpace(c))));
            ReadOnlySpan<byte> magic = "openssh-key-v1\0"u8;
            if (!data.AsSpan().StartsWith(magic))
            {
                return null;
            }

            // cipher, kdf, kdf options, then the key count and the first public key.
            int position = magic.Length;
            for (int i = 0; i < 3; i++)
            {
                _ = ReadBlob(data, ref position);
            }

            return ReadUInt32(data, ref position) >= 1 ? ReadBlob(data, ref position) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static uint ReadUInt32(byte[] data, ref int position)
    {
        uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
        position += 4;
        return value;
    }

    private static byte[] ReadBlob(byte[] data, ref int position)
    {
        uint length = ReadUInt32(data, ref position);
        if (length > data.Length - position)
        {
            throw new ArgumentOutOfRangeException(nameof(data), "a length past the end of the key");
        }

        byte[] blob = data.AsSpan(position, (int)length).ToArray();
        position += (int)length;
        return blob;
    }

    private static (List<PrivateKeyFile> Keys, string? PassphraseUsed) LoadExplicitKey(AuthRequest auth)
    {
        string keyPath = ResolveKeyPath(auth.KeyPath);
        auth.KeyPaths = [DisplayKey(auth.KeyPath)];
        try
        {
            return ([OpenKey(keyPath, auth.Passphrase)], string.IsNullOrEmpty(auth.Passphrase) ? null : auth.Passphrase);
        }
        catch (SshPassPhraseNullOrEmptyException ex)
        {
            throw new SshConnectException(
                $"key is encrypted — enter passphrase for {DisplayKey(auth.KeyPath)}", ex)
            {
                KeyPath = keyPath,
            };
        }
        catch (FileNotFoundException ex)
        {
            throw new SshConnectException($"key file not found: {keyPath}", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new SshConnectException($"key file not found: {keyPath}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SshConnectException($"cannot read key file: {keyPath}", ex);
        }
        catch (Exception ex) when (ex is SshException or CryptographicException)
        {
            string message = IsWrongPassphrase(ex)
                ? "wrong passphrase for the key"
                : OneLine(ex.Message);
            throw new SshConnectException(message, ex);
        }
    }

    private const string NoDefaultKey = "no default key in ~/.ssh (id_rsa, id_ecdsa, id_ed25519)";

    private static (List<PrivateKeyFile> Keys, string? PassphraseUsed) LoadDefaultKeys(AuthRequest auth)
    {
        IReadOnlyList<string> candidates = DefaultKeyFiles();
        if (candidates.Count == 0)
        {
            throw new SshConnectException(NoDefaultKey) { PasswordAllowed = true };
        }

        string? unreadable = null;
        var unencrypted = new List<(string Path, PrivateKeyFile File)>();
        var encrypted = new List<string>();
        foreach (string path in candidates)
        {
            try
            {
                unencrypted.Add((path, OpenKey(path, null)));
            }
            catch (SshPassPhraseNullOrEmptyException)
            {
                encrypted.Add(path);
            }
            catch (Exception ex) when (ex is SshConnectException or SshException or CryptographicException or IOException or UnauthorizedAccessException)
            {
                // Passed over, as ssh(1) does: named only when no key is left to offer.
                unreadable ??= ex is SshConnectException ? ex.Message : $"could not read default key {DisplayKey(path)}: {OneLine(ex.Message)}";
            }
        }

        if (unencrypted.Count > 0)
        {
            auth.KeyPaths = unencrypted.Select(item => DisplayKey(item.Path)).ToArray();
            return (unencrypted.Select(item => item.File).ToList(), null);
        }

        if (encrypted.Count == 0)
        {
            throw new SshConnectException(unreadable!) { PasswordAllowed = true };
        }

        string encryptedPath = encrypted[0];
        if (string.IsNullOrEmpty(auth.Passphrase))
        {
            throw new SshConnectException(
                $"key is encrypted — enter passphrase for {DisplayKey(encryptedPath)}")
            {
                KeyPath = encryptedPath,
            };
        }

        try
        {
            var file = OpenKey(encryptedPath, auth.Passphrase);
            auth.KeyPaths = [DisplayKey(encryptedPath)];
            return ([file], auth.Passphrase);
        }
        catch (Exception ex) when (ex is SshException or CryptographicException)
        {
            string message = IsWrongPassphrase(ex)
                ? $"wrong passphrase for the key {DisplayKey(encryptedPath)}"
                : OneLine(ex.Message);
            throw new SshConnectException(message, ex);
        }
    }

    /// <summary>
    /// Asks for the passphrase at most three times, as ssh(1) does; a null
    /// answer cancels the login, and three wrong ones fail as before.
    /// </summary>
    private static (List<PrivateKeyFile> Keys, string? PassphraseUsed) AskForEncryptedKey(
        string keyPath,
        AuthRequest auth,
        bool isDefault)
    {
        string name = KeyDisplayName(keyPath);
        for (int attempt = 0; ; attempt++)
        {
            // Null once the session was disposed meanwhile (ForgetQuestions): a cancel.
            string? passphrase = auth.AskPassphrase?.Invoke(name, attempt);
            if (passphrase is null)
            {
                throw new SshConnectException("login cancelled") { Cancelled = true };
            }

            try
            {
                var file = OpenKey(keyPath, passphrase);
                auth.KeyPaths = [DisplayKey(keyPath)];
                return ([file], passphrase);
            }
            catch (Exception ex) when (ex is SshPassPhraseNullOrEmptyException || IsWrongPassphrase(ex))
            {
                // Enter alone is a wrong passphrase too: it asks again, and the
                // third ends the tab. It used to escape the connect (a frozen
                // tab, and a crash from Duplicate, 2026-12-11).
                if (attempt == 2)
                {
                    string message = isDefault
                        ? $"wrong passphrase for the key {DisplayKey(keyPath)}"
                        : "wrong passphrase for the key";
                    throw new SshConnectException(message, ex);
                }
            }
            catch (Exception ex) when (ex is SshException or UnauthorizedAccessException)
            {
                throw new SshConnectException($"cannot read the key {DisplayKey(keyPath)}: {OneLine(ex.Message)}", ex);
            }
        }
    }

    internal static bool IsWrongPassphrase(Exception ex) =>
        ex is CryptographicException ||
        (ex is SshException && ex.Message.Contains("random check bytes", StringComparison.OrdinalIgnoreCase));

    /// <summary>The key's .pub comment, else its file name.</summary>
    private static string KeyDisplayName(string path)
    {
        string resolved = ResolveKeyPath(path);
        try
        {
            string publicKey = resolved + ".pub";
            if (File.Exists(publicKey))
            {
                string[] parts = File.ReadAllText(publicKey).Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                // It is printed in the terminal, and the file may be somebody else's: one line, no escapes.
                if (parts.Length == 3 && KeyboardInteractivePolicy.PromptText(parts[2].Trim().Split('\n')[0]) is { Length: > 0 } comment)
                {
                    return comment;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file name is the fallback.
        }

        return Path.GetFileName(resolved);
    }

    /// <summary>
    /// A key and, as OpenSSH finds it, the certificate <c>&lt;key&gt;-cert.pub</c>
    /// beside it (PLAN.md 2.3). A certificate for another key is an error.
    /// </summary>
    private static PrivateKeyFile OpenKey(string path, string? passphrase)
    {
        string certificate = path + "-cert.pub";
        if (!File.Exists(certificate))
        {
            return ReadKey(path, passphrase);
        }

        try
        {
            return ReadKey(path, passphrase, certificate);
        }
        catch (ArgumentException ex)
        {
            throw new SshConnectException($"{DisplayKey(certificate)} does not certify {DisplayKey(path)}", ex);
        }
    }

    /// <summary>
    /// A key file, with what SSH.NET throws made into the three cases every
    /// caller handles: an encrypted PKCS#8 key without a passphrase is
    /// <see cref="SshPassPhraseNullOrEmptyException"/>, with a wrong one a
    /// <see cref="CryptographicException"/>, and a file it cannot read
    /// (DSA, damaged base64, …) an <see cref="SshConnectException"/>; an
    /// <see cref="ArgumentException"/> from a cut-short key is damaged too
    /// unless a certificate was passed, where OpenKey names the certificate
    /// mismatch. Nothing else reaches an async void caller and ends the app.
    /// </summary>
    internal static PrivateKeyFile ReadKey(string path, string? passphrase, string? certificate = null)
    {
        try
        {
            return certificate is null ? new PrivateKeyFile(path, passphrase) : new PrivateKeyFile(path, passphrase, certificate);
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException ex)
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                throw new SshPassPhraseNullOrEmptyException("the key is encrypted");
            }

            throw new CryptographicException("wrong passphrase", ex);
        }
        catch (SshException ex) when (!string.IsNullOrEmpty(passphrase) &&
            (ex is SshConnectionException { DisconnectReason: DisconnectReason.MacError } ||
             ex.Message.StartsWith("MAC verification failed", StringComparison.Ordinal) ||
             ex.Message.StartsWith("Invalid passphrase", StringComparison.Ordinal)))
        {
            // AES-GCM and ChaCha20-Poly1305 (MAC error), PuTTY (MAC
            // verification failed) and ssh.com (Invalid passphrase) keys all
            // mean a wrong passphrase here, as PKCS#8 above does.
            throw new CryptographicException("wrong passphrase", ex);
        }
        catch (Exception ex) when ((ex is not (SshException or CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)) ||
            (ex is ArgumentException && certificate is null))
        {
            string reason = ex is ArgumentException ? "the file is damaged" : OneLine(ex.Message);
            throw new SshConnectException($"cannot read the key {DisplayKey(path)}: {reason}", ex);
        }
    }

    private static void DisposeKeys(List<PrivateKeyFile>? keyFiles)
    {
        if (keyFiles is null)
        {
            return;
        }

        foreach (PrivateKeyFile file in keyFiles)
        {
            try
            {
                file.Dispose();
            }
            catch (Exception ex) when (ex is SshException or ObjectDisposedException)
            {
                // Shutdown best effort.
            }
        }
    }

    public async Task ConnectAsync(
        string target,
        AuthRequest auth,
        uint columns,
        uint rows,
        string knownHostsPath,
        Func<HostKeyQuestion, bool> askHostKey,
        string terminal = TerminalTypes.Default,
        ConnectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(askHostKey);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TerminalTypes.IsValid(terminal))
        {
            throw new SshConnectException("terminal type must be xterm-256color, xterm-direct or xterm");
        }

        TerminalType = terminal;
        _options = options ?? new ConnectOptions();
        FilesCommand = _options.FilesCommand;
        (string user, string host, int port) = ParseTarget(target);
        Columns = Math.Max(columns, 1);
        Rows = Math.Max(rows, 1);
        _hostKeyReject = null;
        _changedHostKey = null;
        _lastError = null;
        DisposeSecrets();
        _handlerFailed = false;
        _writerFailed = false;
        ColorTermAdvertised = false;
        _agentSignatures = 0;
        _agentHasKey = false;
        _agentRefusalSaid = 0;
        _x11RefusalSaid = 0;
        _agentCounter = null;
        Volatile.Write(ref _askHostKey, askHostKey);

        string knownHosts = ExpandPath(knownHostsPath);
        if (knownHosts.Length == 0)
        {
            knownHosts = DefaultKnownHostsPath;
        }

        // A jump host (PLAN.md 3.9): its own connection, host-key check and
        // login first, through the proxy if there is one; the target is then
        // dialled through a local forward on it and checked under its own name.
        string connectHost = host;
        int connectPort = port;
        ProxySetting? proxy = _options.Proxy;
        string? proxyPassword = auth.ProxyPassword;
        JumpDisplay = string.Empty;
        _olderJumps.Clear();
        if (_options.Jump is { } jump)
        {
            _jumpLinks.Clear();
            _jumpNames.Clear();
            connectPort = await ConnectJumpAsync(jump, host, port, knownHosts, AskHostKeyWhileOpen, proxy, proxyPassword, cancellationToken).ConfigureAwait(false);
            connectHost = "127.0.0.1";
            proxy = null;
            JumpDisplay = string.Join(" → ", _jumpNames);
        }

        SshClient client;
        ConnectionInfo connectionInfo;
        List<PrivateKeyFile> keyFiles;
        string? passphraseUsed;
        string? passwordUsed;
        try
        {
            (client, connectionInfo, keyFiles, passphraseUsed, passwordUsed) = await ConnectClientAsync(
                user, host, port, connectHost, connectPort, auth, _options.OlderAlgorithms, knownHosts, AskHostKeyWhileOpen, proxy, proxyPassword, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DisposeJump();
            throw;
        }
        catch (SshConnectException ex) when (_jumpClient is not null)
        {
            SshConnectException? unreached = NotReachedThroughJump(ex, host, port);
            DisposeJump();
            throw unreached ?? ex;
        }

        ShellStream? shell;
        try
        {
            // The connect token can expire between authentication and the
            // shell; clean up the half-open connection instead of surviving it.
            cancellationToken.ThrowIfCancellationRequested();

            // Off the UI thread: a remote forward waits for the server's answer.
            await Task.Run(() => StartForwards(client), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            shell = OpenShell(client);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            DisposeKeys(keyFiles);
            DisposeQuietly(client);
            DisposeJump();
            throw;
        }
        catch (Exception ex)
        {
            string message = DescribeConnectError(ex, auth, host, port, proxy);
            DisposeKeys(keyFiles);
            DisposeQuietly(client);
            DisposeJump();
            throw new SshConnectException(message, ex)
            {
                Retryable = IsRetryable(ex),
                ChangedHostKey = _changedHostKey,
            };
        }

        _keyFiles = keyFiles;
        _client = client;
        SshClient? jumpClient = _jumpClient;
        List<PrivateKeyFile>? jumpKeys = _jumpKeys;
        // A chain's earlier hops go with the connection too, after the last one.
        List<(SshClient Client, List<PrivateKeyFile> Keys)> earlierHops = [.. _jumpLinks.Where(link => !ReferenceEquals(link.Client, jumpClient))];
        _shared = new SharedClient(client, () =>
        {
            DisposeConnection(client, jumpClient, jumpKeys, keyFiles);
            DisposeHops(earlierHops);
        })
        {
            ForwardsAgent = AgentForwarded,
        };
        if (_agentSignQuestion is { } ownAsker)
        {
            // The question was set before the connection existed.
            _shared.RegisterAsker(ownAsker);
        }

        if (Volatile.Read(ref _agentSigningAllowed) != 0)
        {
            // "Allow for this connection" was given before the connection
            // existed (a login script's signature): it holds for it (F12-5).
            _shared.AllowAgentSigning();
        }

        _shell = shell;
        Host = host;
        Port = port;
        User = user;
        PassphraseUsed = Protect(passphraseUsed);
        PasswordUsed = Protect(passwordUsed);
        KeyExchangeAlgorithm = connectionInfo.CurrentKeyExchangeAlgorithm ?? string.Empty;
        CipherAlgorithm = connectionInfo.CurrentClientEncryption ?? string.Empty;
        MacAlgorithm = connectionInfo.CurrentClientHmacAlgorithm ?? string.Empty;
        OlderAlgorithms = AllowList.OlderIn(connectionInfo);
        HostKeyAlgorithm = connectionInfo.CurrentHostKeyAlgorithm ?? string.Empty;
        ServerVersion = connectionInfo.ServerVersion ?? string.Empty;
        CompressionAlgorithm = connectionInfo.CurrentClientCompressionAlgorithm ?? string.Empty;

        WatchShell(shell);
        ShellStarting?.Invoke();
        StartShell(shell);
    }

    /// <summary>
    /// Listens for a shell's errors and its close. A shared shell does this as
    /// soon as it opens: it may exit before its tab starts reading it, and that
    /// close must still read as an exit, not a loss.
    /// </summary>
    private void WatchShell(ShellStream? shell)
    {
        if (shell is null)
        {
            return; // no shell: the client says what became of the connection
        }

        shell.ErrorOccurred += (_, e) => _lastError = DescribeLoss(e.Exception);
        // SSH.NET raises this only for the server's channel close, never for a
        // broken connection: it is what tells an exit from a loss.
        shell.Closed += (_, _) => _shellExited.Set();
        if (!shell.CanWrite && _client is { IsConnected: true })
        {
            _shellExited.Set(); // it was closed before this listened
        }
    }

    /// <summary>Starts a watched shell: backpressure, the reader, the writer and the monitor; without a shell the monitor alone.</summary>
    private void StartShell(ShellStream? shell)
    {
        if (shell is not null)
        {
            // Backpressure is the shell channel's window, paced by the reader
            // (fkshh.14): SSH.NET's receive thread never stops, so the connection's
            // other channels keep running while the terminal is behind.
            _ = Task.Factory.StartNew(() => ReadLoop(shell), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _writeLoop = Task.Run(() => WriteLoopAsync(shell), CancellationToken.None);
        }

        _monitor = new CancellationTokenSource();
        _ = MonitorConnectionAsync(_monitor.Token);
        _ = AskForForwardsAgainAsync(_client, _monitor.Token);
    }

    /// <summary>The shell's writer task, null before the shell starts (tests).</summary>
    internal Task? WriteLoop => _writeLoop;

    /// <summary>
    /// Starts a shared shell's reader, writer and monitor, once. A shared shell
    /// opened for a Duplicate waits for it until that tab has subscribed.
    /// </summary>
    public void StartSharedShell()
    {
        if (_client is null || Interlocked.Exchange(ref _shellStarted, 1) != 0)
        {
            return;
        }

        StartShell(_shell);
    }

    /// <summary>
    /// A second shell on this session's connection (PLAN.md 3.6): its own pty
    /// and channels, no login and no jump host crossed again. Null with
    /// <paramref name="refusal"/> when the server will not open another. A session
    /// without a shell has asked for one: its copy has none either (PLAN.md 3.16).
    /// </summary>
    public Session? OpenSharedShell(uint columns, uint rows, out string? refusal)
    {
        refusal = null;
        SharedClient? owner = _shared;
        SshClient? client = _client;
        if (owner is null || client is not { IsConnected: true })
        {
            refusal = "the connection is gone";
            return null;
        }

        // The test seam (PLAN.md 3.6): OpenSSH's MaxSessions refuses the extra
        // shell; the setting forces that answer on a fixture that allows it.
        int max = int.TryParse(Environment.GetEnvironmentVariable("SSH_MAX_SHARED_SHELLS"), out int limit) && limit > 0
            ? limit
            : int.MaxValue;
        if (owner.Count >= max)
        {
            refusal = NoMoreShells;
            return null;
        }

        // Count the new user before the shell opens: once the last other user
        // releases (count 0) the connection is disposed, so a shell opened
        // after that would sit on a connection that is going away (Task 1).
        if (!owner.TryAdd())
        {
            refusal = "the connection is gone";
            return null;
        }

        var shared = new Session
        {
            _shared = owner,
            _agentCounter = _agentCounter ?? this,
            MayForwardAgent = MayForwardAgent,
            _client = client,
            _options = _options,
            FilesCommand = FilesCommand,
            TerminalType = TerminalType,
            Host = Host,
            Port = Port,
            User = User,
            PassphraseUsed = CopyOf(PassphraseUsed),
            PasswordUsed = CopyOf(PasswordUsed),
            JumpDisplay = JumpDisplay,
            Columns = Math.Max(columns, 1),
            Rows = Math.Max(rows, 1),
            KeyExchangeAlgorithm = KeyExchangeAlgorithm,
            CipherAlgorithm = CipherAlgorithm,
            MacAlgorithm = MacAlgorithm,
            OlderAlgorithms = OlderAlgorithms,
            HostKeyAlgorithm = HostKeyAlgorithm,
            HostKeyFingerprint = HostKeyFingerprint,
            ServerVersion = ServerVersion,
            CompressionAlgorithm = CompressionAlgorithm,
            AuthenticatedKeyBlob = AuthenticatedKeyBlob,
            _agentAnswered = _agentAnswered,
            _x11Answered = _x11Answered,
            _x11Cookie = _x11Cookie,
        };
        shared._olderJumps.AddRange(_olderJumps);
        try
        {
            if (HasShell)
            {
                shared._shell = shared.OpenShell(client);
                if (!shared.HasShell)
                {
                    refusal = NoMoreShells;
                    owner.Release();
                    return null;
                }

                if (shared.AgentForwarded)
                {
                    owner.ForwardsAgent = true;
                }

                shared.WatchShell(shared._shell);
            }

            return shared;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            refusal = IsLive(client) && ex.Message.StartsWith("Failed to open a channel", StringComparison.Ordinal)
                ? NoMoreShells
                : DescribeRefusal(client, ex);
            owner.Release();
            return null;
        }
    }

    private const string NoMoreShells = "the server allows no more shells on one";

    /// <summary>
    /// Opens the server's files on this session's connection (PLAN.md 7.1): no
    /// login, no jump host crossed again. Blocks while the SFTP channel opens;
    /// call it off the UI thread. Null with <paramref name="refusal"/> when the
    /// server will not offer files.
    /// </summary>
    public RemoteFiles? OpenFiles(out string? refusal) => OpenFiles(FilesCommand, out refusal);

    /// <summary>The command that serves the files from now on (PLAN.md 7.1): the session's as it connected, or as Save has it since.</summary>
    internal string FilesCommand { get; set; } = string.Empty;

    /// <summary>
    /// The same with a given command, for a file tab that opens its files again: with the rights it had. A command
    /// that fails is a refusal; the server's own SFTP is never asked in its place.
    /// </summary>
    internal RemoteFiles? OpenFiles(string command, out string? refusal)
    {
        refusal = null;
        SharedClient? owner = _shared;
        SshClient? client = _client;
        if (owner is null || client is not { IsConnected: true })
        {
            refusal = "the connection is gone";
            return null;
        }

        // The file tab counts as a user of the connection before its channel
        // opens, so the last tab on it cannot close it under us.
        if (!owner.TryAdd())
        {
            refusal = "the connection is gone";
            return null;
        }
        SftpClient? browsing = null;
        try
        {
            browsing = client.OpenSftpClient(client.ConnectionInfo.Timeout, command.Length > 0 ? command : null);
            browsing.OperationTimeout = TimeSpan.FromSeconds(30);
            return new RemoteFiles(this, owner, client, browsing, command);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            refusal = (command.Length > 0 && client.IsConnected ? Ssh.App.FilesCommand.Refusal(ex) : null) ?? DescribeFilesRefusal(ex, client.IsConnected);
            DisposeQuietly(browsing);
            owner.Release();
            return null;
        }
    }

    /// <summary>
    /// Install Public Key… (PLAN.md 2.3): runs <see cref="PublicKeyInstall.Command"/>
    /// for <paramref name="line"/> over this connection, a command channel of
    /// its own, never typed into the shell. True when it added the line, false
    /// when the key was there already; null with <paramref name="refusal"/>
    /// (the server's first error line) when it could not.
    /// </summary>
    public bool? InstallPublicKey(string line, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(line);
        refusal = null;
        SharedClient? owner = _shared;
        SshClient? client = _client;
        if (owner is null || client is not { IsConnected: true } || !owner.TryAdd())
        {
            refusal = "the connection is gone";
            return null;
        }

        try
        {
            using SshCommand command = client.CreateCommand(PublicKeyInstall.Command(line));
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            string output = command.Execute();
            if (output.Contains(PublicKeyInstall.Added, StringComparison.Ordinal))
            {
                return true;
            }

            if (output.Contains(PublicKeyInstall.Already, StringComparison.Ordinal))
            {
                return false;
            }

            string error = command.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
                ?? $"the command ended with {command.ExitStatus?.ToString(CultureInfo.InvariantCulture) ?? "no status"}";
            refusal = Cut(OneLine(error), MostRefusal);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            refusal = !client.IsConnected || ex is SshConnectionException or SocketException or ObjectDisposedException
                ? "the connection is gone"
                : ex is SshOperationTimeoutException ? "the server did not answer" : Cut(OneLine(ex.Message), MostRefusal);
            return null;
        }
        finally
        {
            owner.Release();
        }
    }

    /// <summary>What came in place of an answer; also why a file tab opens its channel again (PLAN.md 7.1).</summary>
    internal const string FilesUnreadable = "the server's file transfer (SFTP) sent something else · does a login script print text?";

    /// <summary>SSH.NET's words for an answer it could not read, which are the app's too.</summary>
    internal const string UnreadableMessage = "the server sent a message that cannot be read";

    /// <summary>It worked, and the server ended it; the connection is there.</summary>
    internal const string FilesClosed = "the server closed the file transfer";

    internal const string NoFiles = "the server does not offer file transfer (SFTP)";

    private static string DescribeFilesRefusal(Exception ex, bool connected) => ex switch
    {
        SshConnectionException => "the connection is gone",
        _ when !connected => "the connection is gone",
        SshOperationTimeoutException => "the server's file transfer (SFTP) did not answer · does a login script print text?",
        NotSupportedException => "the server's file transfer (SFTP) is a version this app does not speak",
        // SSH.NET has no kinds for these.
        SshException when ex.Message.Contains("Subsystem", StringComparison.Ordinal) ||
            ex.Message.Contains("Channel was closed", StringComparison.Ordinal) => NoFiles,
        SshException when ex.Message.StartsWith("Failed to open a channel", StringComparison.Ordinal) =>
            "the server allows no more channels on this connection",
        SftpException => NoFiles,
        SshException => FilesUnreadable,
        _ => "the connection is gone",
    };

    /// <summary>
    /// The server's answer could not be read, or its channel closed: SSH.NET says so as a plain
    /// <see cref="SshException"/>, never one of its kinds, and nothing more can be asked there.
    /// </summary>
    internal static bool EndsChannel(Exception ex) => ex.GetType() == typeof(SshException);

    /// <summary>How long a close waits for a server that does not take it.</summary>
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    /// <summary>The connection is there. A client that was closed meanwhile throws instead of saying so.</summary>
    internal static bool IsLive(SshClient client)
    {
        try
        {
            return client.IsConnected;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Why a connection ended, in words for its tab.</summary>
    private static string DescribeLoss(Exception ex) =>
        EndsChannel(ex) ? UnreadableMessage : ServerClosed(ex) ?? OneLine(ex.Message);

    /// <summary>
    /// An end that came from the server, in the app's words for SSH.NET's: with what the server said when it said
    /// goodbye, without SSH.NET's name for its number. Null for any other exception.
    /// </summary>
    private static string? ServerClosed(Exception ex)
    {
        if (ex is not SshConnectionException { Message: { } message })
        {
            return null;
        }

        if (message is "An established connection was aborted by the server." or "Client not connected." ||
            ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
        {
            return ClosedByServer;
        }

        return GoodbyePattern().Match(message) is not { Success: true } goodbye ? null
            : SaysNothing(goodbye.Groups["text"].Value) ? ClosedByServer
            : $"{ClosedByServer}: {Cut(OneLine(goodbye.Groups["text"].Value))}";
    }

    /// <summary>What a refused request is told with, Windows' longer sentences included; the server's part of it can be any length.</summary>
    private const int MostRefusal = 300;

    private const string ClosedByServer = "the server closed the connection";

    [GeneratedRegex(@"^The connection was closed by the server: (?<text>.*) \(\w+\)\.$", RegexOptions.Singleline)]
    private static partial Regex GoodbyePattern();

    private static bool SaysNothing(string text) => text.All(c => c == '.' || char.IsWhiteSpace(c));

    /// <summary>A server's or a proxy's own words, no longer than a status line can take, and never half a character.</summary>
    private static string Cut(string text, int most = 120) =>
        text.Length <= most ? text : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)] + "…";

    /// <summary>One line of the server's own for a message: nothing in it is obeyed, and it is no longer than a line can take.</summary>
    internal static string ServerWords(string line) => Cut(OneLine(line));

    /// <summary>
    /// Why a request failed: the server's refusal in its words, or how the connection ended with it.
    /// Who waits for an answer hears of the end a moment before the client says it.
    /// </summary>
    private static string DescribeRefusal(SshClient client, Exception ex) =>
        EndsChannel(ex) && SpinWait.SpinUntil(() => !IsLive(client), TimeSpan.FromMilliseconds(200)) ? DescribeLoss(ex) : ServerClosed(ex) ?? Cut(OneLine(ex.Message), MostRefusal);

    /// <summary>Closes a client whose opening failed; the reason is known already, whatever the close throws.</summary>
    private static void DisposeQuietly(IDisposable? client)
    {
        try
        {
            client?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // The connection is going away anyway.
        }
    }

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

    /// <summary>The last session on a connection: the client, the jump host and the keys go with it.</summary>
    private static void DisposeConnection(
        SshClient? client, SshClient? jump, List<PrivateKeyFile>? jumpKeys, List<PrivateKeyFile>? keys)
    {
        try
        {
            client?.Dispose();
        }
        catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
        {
            // Shutdown best effort.
        }

        try
        {
            jump?.Dispose();
        }
        catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
        {
            // Shutdown best effort.
        }

        DisposeKeys(jumpKeys);
        DisposeKeys(keys);
    }

    /// <summary>
    /// Queues bytes for the remote. Never blocks: a large paste or a full
    /// remote window must not stall the caller (the UI thread).
    /// </summary>
    public bool Write(ReadOnlySpan<byte> data)
    {
        if (_shell is null || data.IsEmpty)
        {
            return false;
        }

        return Write(data.ToArray(), takeOwnership: true);
    }

    /// <summary>Hands an already-encoded array to the queue; ownership avoids a copy.</summary>
    public bool Write(byte[] data, bool takeOwnership = false)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_shell is null || data.Length == 0)
        {
            return false;
        }

        if (!Backlog.TryReserve(data.Length))
        {
            return false;
        }

        if (Environment.CurrentManagedThreadId != _readerThread)
        {
            _shellWrittenTo = true;
        }

        byte[] queued = takeOwnership ? data : data.ToArray();
        if (!_outgoing.Writer.TryWrite(queued))
        {
            Backlog.Release(queued.Length);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Drains ShellStream. ShellStream keeps every received byte until Read is
    /// called, so reading (not its DataReceived event) is what frees memory.
    /// Read returns 0 once the channel or session is gone and the buffer is empty.
    /// </summary>
    private void ReadLoop(ShellStream shell)
    {
        byte[] buffer = new byte[ShellBufferSize];
        _readerThread = Environment.CurrentManagedThreadId;
        try
        {
            int count;
            while ((count = shell.Read(buffer, 0, buffer.Length)) > 0)
            {
                _delivering = true;
                try
                {
                    DataReceived?.Invoke(buffer.AsSpan(0, count));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    // The terminal side is the consumer; if it fails, the tab
                    // must end visibly instead of staying "connected" while
                    // this loop is gone. A handler failure is not a network
                    // loss and must not be retried into.
                    _handlerFailed = true;
                    _lastError = $"terminal handler failed: {OneLine(ex.Message)}";
                    break;
                }
                finally
                {
                    _delivering = false;
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or SshException or IOException or SocketException)
        {
            _lastError ??= ServerClosed(ex) ?? OneLine(ex.Message);
        }

        string reason = _lastError is { Length: > 0 } error ? error : "connection closed";

        // Half a second tells a server that keeps the connection from one that ends it with the shell.
        if (_shellFailedAtOnce && !_handlerFailed && _client is { } client &&
            !SpinWait.SpinUntil(() => _disposing || !client.IsConnected, TimeSpan.FromMilliseconds(500)))
        {
            WithoutShell();
            ShellEndedAtOnce?.Invoke();
            return;
        }

        RaiseClosed(reason);
    }

    /// <summary>The connection goes on for Files and the forwards alone (PLAN.md 3.16).</summary>
    private void WithoutShell()
    {
        _shell = null;
        ColorTermAdvertised = false;
        RefusedEnvironment = [];
        AgentForwarded = false;
        AgentForwardedAllKeys = false;
        X11Forwarded = false;
    }

    private async Task WriteLoopAsync(ShellStream shell)
    {
        try
        {
            await foreach (byte[] data in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (Interlocked.Exchange(ref _sizePending, 0) == 1)
                    {
                        try
                        {
                            shell.ChangeWindowSize(Columns, Rows, Columns * CellPixelWidth, Rows * CellPixelHeight);
                        }
                        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or SshException or IOException or SocketException)
                        {
                            // The terminal may resize one last time while the session closes.
                        }
                    }

                    shell.Write(data, 0, data.Length);
                    // Write only fills ShellStream's buffer; Flush sends it.
                    shell.Flush();
                }
                finally
                {
                    Backlog.Release(data.Length);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            if (!shell.CanWrite)
            {
                return; // its channel is closed: the reader ends it after the last output, or says that the connection goes on
            }

            // An end the receiver saw ends this send too, and its reason comes a moment later: that is the one to give.
            _ = SpinWait.SpinUntil(() => _lastError is not null || !shell.CanWrite, TimeSpan.FromMilliseconds(200));

            // A send that waited for the server's window is let go before the channel or the client says that it ended.
            if (!shell.CanWrite || _client is not { IsConnected: true, EndedWith: null })
            {
                return; // the reader or the monitor ends it, after the last output and as the exit or the loss it is
            }

            // Input can no longer reach the remote: the session is over even if
            // reads still work. Say why instead of ignoring keystrokes.
            _writerFailed = true;
            _lastError ??= ServerClosed(ex) ?? $"cannot send to the server: {OneLine(ex.Message)}";
            RaiseClosed(_lastError);
        }
    }

    /// <summary>
    /// The terminal was resized. The size is the session's at once, and the
    /// window-change is sent by the writer, in order with the keys around it, so
    /// a stalled connection never holds the window (V12).
    /// </summary>
    public void Resize(uint columns, uint rows)
    {
        Columns = Math.Max(columns, 1);
        Rows = Math.Max(rows, 1);
        if (Interlocked.Exchange(ref _sizePending, 1) == 0)
        {
            // A marker with no bytes: the writer sends the latest size before the
            // next item, and a burst of resizes queues one marker.
            _ = _outgoing.Writer.TryWrite(Array.Empty<byte>());
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _disposing = true;

        // A disposing tab must not be asked for signatures any more: the
        // connection's handler then asks the newest tab still alive (A-9).
        _shared?.RemoveAsker(_agentSignQuestion);
        // Drop the closure over this tab's view: a closed original otherwise
        // stays reachable through the connection for as long as a copy lives (T-3).
        _agentSignQuestion = null;
        ShellStarting = null;
        IsOnScreen = () => false;
        LoginWaits = null;
        // The same for the host-key question and the login questions, which
        // the connection's handlers and auth methods keep (F12-2).
        Volatile.Write(ref _askHostKey, null);
        AuthRequest[] logins;
        lock (_logins)
        {
            logins = [.. _logins];
            _logins.Clear();
        }

        foreach (AuthRequest login in logins)
        {
            login.ForgetQuestions();
        }
        _monitor?.Cancel();
        _tunnelMonitor?.Cancel();
        _ = _outgoing.Writer.TryComplete();

        ShellStream? shell;
        SshClient? client;
        List<PrivateKeyFile>? keyFiles;
        SshClient? jump;
        List<PrivateKeyFile>? jumpKeys;
        List<(SshClient Client, List<PrivateKeyFile> Keys)> earlierHops;
        lock (_gate)
        {
            shell = _shell;
            client = _client;
            keyFiles = _keyFiles;
            jump = _jumpClient;
            jumpKeys = _jumpKeys;

            // The hops before the last one (a chain): closed after it, last first.
            earlierHops = [.. _jumpLinks.Where(link => !ReferenceEquals(link.Client, jump))];
            _jumpLinks.Clear();
            _jumpNames.Clear();
            _shell = null;
            _client = null;
            _keyFiles = null;
            _jumpClient = null;
            _jumpKeys = null;
        }

        // The shell/client teardown can wait on the channel-close timeout, or
        // on a socket that is gone but not reset. Never do that on the caller's
        // thread (the UI thread, for a tab close or the window close). A write
        // loop blocked in Socket.Send can hold a ShellStream lock, so the
        // cleanup is bounded too; process exit finishes an abandoned one.
        Task cleanup = Task.Run(() =>
        {
            Task ending = Task.Run(() =>
            {
                // A closed tab's forwards belong to the tab, not to the shared
                // connection: stop them before the count is released (D-3). All
                // at once, and before the shell: a reconnect needs their ports,
                // and on a dead line each close waits for the server.
                List<ForwardedPort> ports;
                lock (_forwardsGate)
                {
                    ports = [.. _forwardRuntimes.SelectMany(runtime => runtime.Ports)];
                    _forwardRuntimes.Clear();
                }

                StopPorts(client, ports);

                try
                {
                    shell?.Dispose();
                }
                catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
                {
                    // Shutdown best effort: the connection is going away anyway.
                }
            });

            // A server that takes nothing more holds these for ever: the connection is given up all the
            // same, and its close ends them.
            _ = Task.WaitAny([ending], CloseWait);
            if (_shared is { } shared)
            {
                shared.Release();
            }
            else
            {
                DisposeConnection(client, jump, jumpKeys, keyFiles);
                DisposeHops(earlierHops);
            }
        });

        try
        {
            // Longer than the wait inside it: a reconnect needs the ports that the connection's own end frees.
            await cleanup.WaitAsync(CloseWait + CloseWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = cleanup.ContinueWith(
                task => { _ = task.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        _monitor?.Dispose();
        _monitor = null;
        _tunnelMonitor?.Dispose();
        _tunnelMonitor = null;
        DisposeSecrets();
    }

    /// <summary>Drops the typed secrets: a close or a fresh connect does not keep them.</summary>
    private void DisposeSecrets()
    {
        PassphraseUsed?.Dispose();
        PasswordUsed?.Dispose();
        JumpPassphraseUsed?.Dispose();
        JumpPasswordUsed?.Dispose();
        PassphraseUsed = null;
        PasswordUsed = null;
        JumpPassphraseUsed = null;
        JumpPasswordUsed = null;
    }

    /// <summary>A secret for the tab to keep, or null for none; encrypted at once (PLAN.md 7).</summary>
    private static ProtectedSecret? Protect(string? secret) =>
        string.IsNullOrEmpty(secret) ? null : new ProtectedSecret(secret);

    /// <summary>A Duplicate's own copy, so disposing one tab never empties another's.</summary>
    private static ProtectedSecret? CopyOf(ProtectedSecret? secret) =>
        secret is null ? null : new ProtectedSecret(secret.Reveal());

    /// <summary>
    /// ShellStream disposes itself when the session drops but does not raise
    /// Closed; poll the client so a killed server or lost socket reaches the
    /// UI even when no data was flowing.
    /// </summary>
    private async Task MonitorConnectionAsync(CancellationToken token)
    {
        long? received = null;
        int silentLooks = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(MonitorEvery, token).ConfigureAwait(false);
                SshClient? client = _client;
                if (client is null)
                {
                    return;
                }

                GiveUpWhenSilent(client, ref received, ref silentLooks);
                if (!client.IsConnected && !(_shellFailedAtOnce && _shellExited.IsSet && HasShell)) // the reader ends that one
                {
                    if (_shell is { DataAvailable: true } || _delivering)
                    {
                        continue; // the end comes after the last output, for the log and the modes it leaves (PLAN.md 5, 6)
                    }

                    RaiseClosed(_lastError is { Length: > 0 } error ? error : "connection lost");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // DisposeAsync cancelled the monitor.
        }
    }

    private static readonly TimeSpan MonitorEvery = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// A server that died behind a connection that stays up (a jump host's, a proxy's) is a loss: an answer has been
    /// due for three keepalives, and nothing at all came meanwhile (PLAN.md 3.7). The tab asks for the answers
    /// (<see cref="MeasureRoundTrip"/>). Counted in the monitor's looks, not by the clock, which runs on while the
    /// PC sleeps; whichever tab on the connection sees it first ends it for all.
    /// </summary>
    private void GiveUpWhenSilent(SshClient client, ref long? received, ref int silentLooks)
    {
        if (_options.KeepAlive <= TimeSpan.Zero)
        {
            return;
        }

        long? now = client.ReceivedWhileWaiting;
        silentLooks = now is not null && now == received ? silentLooks + 1 : 0;
        received = now;
        TimeSpan limit = TimeSpan.FromSeconds(Math.Max(15, 3 * _options.KeepAlive.TotalSeconds));
        if (silentLooks * MonitorEvery >= limit)
        {
            client.GiveUp(string.Create(CultureInfo.InvariantCulture, $"no answer from the server for {limit.TotalSeconds:0} s"));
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
    /// The tab's host-key question while this session is open; refused once it
    /// is disposed. The connection holds this, so it never holds the tab (F12-2).
    /// </summary>
    private bool AskHostKeyWhileOpen(HostKeyQuestion question) =>
        Volatile.Read(ref _askHostKey) is { } ask && ask(question);

    /// <summary>
    /// The keys of an open connection are renewed: the host key it began with goes on, whatever became of its entry, and
    /// no other does. Nobody can be asked now, the terminal is the shell's. A <c>@revoked</c> line still ends it.
    /// </summary>
    private static void VerifyRenewal(HostKeyEventArgs e, byte[] accepted, string host, int port, string knownHostsPath)
    {
        e.CanTrust = accepted.AsSpan().SequenceEqual(e.HostKey);
        try
        {
            if (KnownHosts.For(knownHostsPath).Check(host, port, e.HostKeyName, e.HostKey).State == KnownHostsState.Revoked)
            {
                e.CanTrust = false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not to be read just now: the key was checked when the connection began.
        }
    }

    /// <summary>The shortest RSA host key that is taken, ssh's own limit (PLAN.md 2.1).</summary>
    private const int MinRsaHostKeyBits = 1024;

    private void VerifyHostKey(
        HostKeyEventArgs e,
        string host,
        int port,
        string knownHostsPath,
        Func<HostKeyQuestion, bool> askHostKey)
    {
        string display = DisplayHost(host, port);
        string keyType = e.HostKeyName;
        string fingerprint = "SHA256:" + e.FingerPrintSHA256;
        HostKeyAlgorithm = keyType;
        HostKeyFingerprint = fingerprint;

        string friendly = FriendlyKeyType(keyType);
        if (friendly == "RSA" && e.KeyLength < MinRsaHostKeyBits)
        {
            // Before known_hosts: whoever can work out so short a key passes for the server, also with a key accepted once.
            e.CanTrust = false;
            _hostKeyReject = string.Create(
                CultureInfo.InvariantCulture,
                $"host key for {display} is RSA {e.KeyLength} bits, too short to be safe (at least {MinRsaHostKeyBits}) · the server needs a new host key");
            return;
        }

        KnownHosts hosts = KnownHosts.For(knownHostsPath);
        KnownHostsResult result;
        bool notSaved;
        try
        {
            result = hosts.Check(host, port, keyType, e.HostKey);
            notSaved = result.State == KnownHostsState.Unknown && hosts.CannotBeWritten();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            e.CanTrust = false;
            _hostKeyReject = $"cannot read known_hosts: {OneLine(ex.Message)}";
            return;
        }

        switch (result.State)
        {
            case KnownHostsState.Known:
                e.CanTrust = true;
                return;

            case KnownHostsState.Revoked:
                e.CanTrust = false;
                _hostKeyReject = $"host key for {display} is revoked ({friendly} {fingerprint})";
                return;

            case KnownHostsState.Changed:
                e.CanTrust = false;
                _changedHostKey = new ChangedHostKey(host, port, keyType, [.. e.HostKey], fingerprint, result.Fingerprint);
                _hostKeyReject =
                    $"host key changed for {display} — server sent {friendly} {fingerprint}, stored {result.Fingerprint}";
                return;

            default:
                var question = new HostKeyQuestion
                {
                    Host = host,
                    Port = port,
                    KeyType = friendly,
                    Fingerprint = fingerprint,
                    OtherKnownTypes = [.. KnownTypesOrEmpty(hosts, host, port)
                        .Where(type => type != KnownHosts.NormalizeKeyType(keyType))
                        .Select(FriendlyKeyType)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)],
                    NotSaved = notSaved,
                };

                bool accepted;
                try
                {
                    accepted = askHostKey(question);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    accepted = false;
                }

                if (!accepted)
                {
                    e.CanTrust = false;
                    _hostKeyReject = $"host key for {display} was not trusted";
                    return;
                }

                if (notSaved)
                {
                    e.CanTrust = true;
                    return;
                }

                try
                {
                    hosts.Append(host, port, keyType, e.HostKey);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    e.CanTrust = false;
                    _hostKeyReject = $"could not update known_hosts: {OneLine(ex.Message)}";
                    return;
                }

                e.CanTrust = true;
                return;
        }
    }

    private void RaiseClosed(string reason)
    {
        if (_disposing || Interlocked.Exchange(ref _closedRaised, 1) != 0)
        {
            return;
        }

        // Called on the reader, writer or monitor thread, never the UI's. After
        // an exit the server drops TCP at once, and SSH.NET raises the channel's
        // Closed on yet another thread: give it a moment before calling it a loss.
        ConnectionLost = _handlerFailed
            ? false
            : _writerFailed
                ? _client is not { IsConnected: true }
                : _shell is null || !_shellExited.Wait(TimeSpan.FromMilliseconds(500));
        Closed?.Invoke(reason);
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

    /// <summary>
    /// One SSH connection with its auth, host-key check and allow-list:
    /// <paramref name="host"/> and <paramref name="port"/> are who it is (for
    /// known_hosts, Kerberos and messages), <paramref name="connectHost"/> and
    /// <paramref name="connectPort"/> where to dial (a jump host's tunnel);
    /// <paramref name="older"/> is this server's own session's choice.
    /// </summary>
    private async Task<(SshClient Client, ConnectionInfo Info, List<PrivateKeyFile> Keys, string? PassphraseUsed, string? PasswordUsed)> ConnectClientAsync(
        string user,
        string host,
        int port,
        string connectHost,
        int connectPort,
        AuthRequest auth,
        bool older,
        string knownHosts,
        Func<HostKeyQuestion, bool> askHostKey,
        ProxySetting? proxy,
        string? proxyPassword,
        CancellationToken cancellationToken)
    {
        // Every new SSH connection says so in the key trace, before it is made,
        // so an attempt that fails counts too: the acceptance tests count their
        // app's own connections this way instead of reading the shared sshd log,
        // which other tests write to at the same time (2026-12-05). The target
        // is host/port, never the jump tunnel's connectHost/connectPort.
        if (KeyTrace is { } tracePath)
        {
            KeyTraceFile.Append(
                tracePath,
                string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} ssh-connect {user}@{host}:{port}"));
        }

        // The scoped forwarded agent lends only the key that logged in the
        // target (PLAN.md 3.10): a jump host's key, signed on an earlier hop,
        // is forgotten here, and the target connects last (review F012).
        AuthenticatedKeyBlob = null;

        // The connection's auth methods keep this request and its questions,
        // which point at the tab: DisposeAsync forgets them (F12-2).
        lock (_logins)
        {
            _logins.Add(auth);
        }

        var keyFiles = new List<PrivateKeyFile>();
        var methods = new List<AuthenticationMethod>();
        IGssapiContext? kerberos = null;
        bool loginCancelled = false;
        bool passwordTried = false; // one was sent or asked for
        bool passwordTyped = false; // the last one sent, by the user
        bool passwordInKeyboard = false; // it was the answer to a keyboard-interactive prompt
        string? stepAsked = null; // what the server asked besides the password
        bool askedAgain = false; // a keyboard-interactive request was refused, and another one sent
        AuthenticationMethod? lastTried = null;
        string? noKey = null; // why no default key is offered; the login goes on to the password
        string? passphraseUsed = null;
        string? lastPassword = null;
        RecordingPrivateKeyAuthenticationMethod? keyMethod = null;
        PromptedPasswordAuthenticationMethod? passwordMethod = null;
        RepeatedKeyboardInteractiveAuthenticationMethod? keyboardMethod = null;
        if (auth.Kind == AuthKind.Key)
        {
            try
            {
                (List<PrivateKeyFile> loaded, string? passphrase) = await Task.Run(
                    () => string.IsNullOrWhiteSpace(auth.KeyPath) ? LoadDefaultKeys(auth) : LoadExplicitKey(auth),
                    cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                keyFiles.AddRange(loaded);
                passphraseUsed = passphrase;
                keyMethod = new RecordingPrivateKeyAuthenticationMethod(
                    user,
                    keyFiles.Select(key => new RecordingKeySource(AllowList.OnlyAllowed(key), this)).ToArray());
                methods.Add(keyMethod);
            }
            catch (SshConnectException ex) when (ex.PasswordAllowed && auth is { AskPassword: not null, PasswordAfterKeyOnly: false })
            {
                noKey = ex.Message;
                if (noKey != NoDefaultKey)
                {
                    auth.ShowLoginText?.Invoke(noKey);
                }
            }
            catch (SshConnectException ex) when (ex.KeyPath is { Length: > 0 } && string.IsNullOrEmpty(auth.Passphrase))
            {
                // The key is encrypted. Like ssh(1), sign with the agent's
                // unlocked copy of it when the agent has one; only then is
                // the passphrase never asked for. Other agent keys are not offered.
                IReadOnlyList<string> encrypted = string.IsNullOrWhiteSpace(auth.KeyPath)
                    ? DefaultKeyFiles()
                    : [ResolveKeyPath(auth.KeyPath)];
                byte[][] publicKeys = [.. encrypted.Select(PublicKeyOf).OfType<byte[]>()];
                IPrivateKeySource? agent = await Task.Run(() => SshAgent.KeysFor(publicKeys), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                if (agent is null)
                {
                    if (auth.AskPassphrase is null)
                    {
                        throw;
                    }

                    (List<PrivateKeyFile> loaded, string? passphrase) = AskForEncryptedKey(
                        ResolveKeyPath(ex.KeyPath),
                        auth,
                        isDefault: string.IsNullOrWhiteSpace(auth.KeyPath));
                    keyFiles.AddRange(loaded);
                    passphraseUsed = passphrase;
                    keyMethod = new RecordingPrivateKeyAuthenticationMethod(
                        user,
                        keyFiles.Select(key => new RecordingKeySource(AllowList.OnlyAllowed(key), this)).ToArray());
                    methods.Add(keyMethod);
                }
                else
                {
                    auth.KeyPaths = [.. encrypted.Select(path => $"{DisplayKey(path)} (in the agent)")];
                    keyMethod = new RecordingPrivateKeyAuthenticationMethod(user, new RecordingKeySource(agent, this));
                    methods.Add(keyMethod);
                }
            }
        }
        else if (auth.Kind == AuthKind.Agent)
        {
            // The agent's pipe is I/O: off the caller's (UI) thread.
            IPrivateKeySource agent = await Task.Run(() => SshAgent.Keys(), cancellationToken).ConfigureAwait(false);
            keyMethod = new RecordingPrivateKeyAuthenticationMethod(user, new RecordingKeySource(agent, this));
            methods.Add(keyMethod);
        }
        else if (auth.Kind == AuthKind.Kerberos)
        {
            kerberos = auth.KerberosContext?.Invoke(host) ?? new SspiKerberosContext(host, auth.DelegateKerberos);
            methods.Add(new GssapiWithMicAuthenticationMethod(user, kerberos));
        }
        else if (string.IsNullOrEmpty(auth.Password) && auth.AskPassword is null)
        {
            throw new SshConnectException("no password entered");
        }

        if (auth.Kind == AuthKind.Password || noKey is not null)
        {
            methods.Add(MakePasswordMethod());
            methods.Add(MakeKeyboardInteractive());
        }
        else if (keyMethod is not null)
        {
            // Of what comes after the key only a password may be tried before it is accepted.
            methods.Add(new SecondStepAuthenticationMethod(MakeKeyboardInteractive(), FirstStepAccepted));
            if (auth.AskPassword is not null)
            {
                methods.Add(auth.Kind == AuthKind.Agent || auth.PasswordAfterKeyOnly
                    ? new SecondStepAuthenticationMethod(MakePasswordMethod(), FirstStepAccepted)
                    : MakePasswordMethod());
            }
        }

        var connectionInfo = new ConnectionInfo(
            connectHost,
            connectPort,
            user,
            proxy?.Kind ?? ProxyTypes.None,
            proxy?.Host,
            proxy?.Port ?? 0,
            proxy is { User.Length: > 0 } ? proxy.User : null,
            proxy is { User.Length: > 0 } ? proxyPassword : null,
            [.. methods])
        {
            Timeout = _options.Timeout,
            ChannelCloseTimeout = TimeSpan.FromSeconds(5),
            MaxSessions = 100,
            RetryAttempts = 1, // a channel that is refused is not asked for again
        };
        AllowList.Apply(connectionInfo, _options.Compression, older);
        // The known_hosts read is file I/O: off the caller's (UI) thread too
        // (vetting D-5). A cancel here must dispose what the prefix loaded
        // (vetting T67-12).
        try
        {
            await Task.Run(() => PreferKnownHostKeyTypes(connectionInfo, host, port, knownHosts), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            auth.ForgetSecrets();
            (kerberos as IDisposable)?.Dispose();
            DisposeKeys(keyFiles);
            throw;
        }

        var client = new SshClient(connectionInfo)
        {
            KeepAliveInterval = _options.KeepAlive > TimeSpan.Zero ? _options.KeepAlive : Timeout.InfiniteTimeSpan,
        };
        byte[]? hostKey = null;
        client.HostKeyReceived += (_, e) =>
        {
            if (hostKey is not null)
            {
                VerifyRenewal(e, hostKey, host, port, knownHosts);
                return;
            }

            VerifyHostKey(e, host, port, knownHosts, askHostKey);
            hostKey = e.CanTrust ? [.. e.HostKey] : null;
        };
        client.ErrorOccurred += (_, e) => _lastError = DescribeLoss(e.Exception);
        int bannerLines = KeyboardInteractivePolicy.MaxBannerLines;
        connectionInfo.AuthenticationBanner += (_, e) =>
        {
            // A server may send several; the lines are counted together.
            if (bannerLines > 0)
            {
                bannerLines -= ShowServerText(e.BannerMessage, bannerLines);
            }
        };

        // SSH.NET's cancellable connect: a cancel closes the socket while it
        // connects or reads the server's identification, where Connect() kept
        // it until its own 10 s timeout (the 2026-12-14 slow-test findings,
        // E4), and so it does during key exchange and login (fkshh.28). It has
        // its place at the server until that has really ended (PLAN.md 3.6).
        Task connect = Task.Run(
            async () =>
            {
                using IDisposable place = await LoginTurns.TakeAsync(
                    string.Create(CultureInfo.InvariantCulture, $"{host}:{port}"),
                    _order,
                    IsOnScreen,
                    waits => LoginWaits?.Invoke(waits ? host : null),
                    cancellationToken).ConfigureAwait(false);
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            },
            CancellationToken.None);
        try
        {
            await connect.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            auth.LoggedIn?.Invoke();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            (kerberos as IDisposable)?.Dispose();
            DisposeKeys(keyFiles);
            _ = connect.ContinueWith(
                task =>
                {
                    // The background Connect may still finish after the wait was
                    // cancelled; dispose the client again so a late success cannot
                    // keep the socket (and a tunnel) open.
                    _ = task.Exception;
                    DisposeQuietly(client);
                    auth.ForgetSecrets();
                    lastPassword = null;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
        catch (Exception ex)
        {
            auth.ForgetSecrets();
            bool passwordSent = lastPassword is not null;
            lastPassword = null;
            (kerberos as IDisposable)?.Dispose();
            // The password is asked on a thread of its own, and a question the lost
            // connection took with it ends in a null as well: only one the login took is a cancel.
            bool cancelled = ex is SshConnectException { Cancelled: true } || (loginCancelled && passwordMethod?.Cancelled == true);
            string[]? taken = MethodsTaken(ex);
            DisconnectReason? goodbye = (ex as SshConnectionException)?.DisconnectReason;

            // SSH_MSG_USERAUTH_PASSWD_CHANGEREQ, the only one of that number a password can be answered with.
            bool expired = passwordSent && !passwordInKeyboard && ex is SshException &&
                ex.Message.StartsWith("Message type 60 is not valid", StringComparison.Ordinal);
            string message = cancelled
                ? "login cancelled"
                : expired
                    ? "the password has expired · the server wants a new one · change it there first"
                    : ex is SshAuthenticationException && auth.Kind != AuthKind.Kerberos
                        ? DescribeRefusedLogin(taken, passwordSent)
                        : DescribeConnectError(ex, auth, host, port, proxy);
            // After a refused key the server lists the methods that can still
            // succeed; ssh(1) goes on to ask for a password when one is there.
            bool passwordAllowed = auth.Kind == AuthKind.Key && ex is SshAuthenticationException && !FirstStepAccepted() &&
                (keyMethod?.AllowedAuthentications ?? taken) is { } allowed &&
                allowed.Any(method => method is "password" or "keyboard-interactive");
            DisposeKeys(keyFiles);
            DisposeQuietly(client);
            throw new SshConnectException(message, ex)
            {
                Cancelled = cancelled,
                PasswordAllowed = passwordAllowed,
                LoginFailed = true,
                PasswordNotRefused = PasswordTaken() || expired || (ex is SshConnectException && !askedAgain) ||
                    goodbye is DisconnectReason.TooManyConnections or DisconnectReason.ServiceNotAvailable,
                CutAfterKey = keyMethod is { AllowedAuthentications: not null, KeyAccepted: false } && !passwordTried &&
                    goodbye is DisconnectReason.ConnectionLost or DisconnectReason.None && ServerClosed(ex) is not null,
                Retryable = IsRetryable(ex),
                ChangedHostKey = _changedHostKey,
                OlderWouldHelp = ex is SshConnectionException { ServerOffer: { } offer } &&
                    AllowList.MissingWithOlder(offer, _options.Compression) is null,
            };
        }

        // The context's only use was authentication.
        (kerberos as IDisposable)?.Dispose();
        auth.ForgetSecrets();
        // The auth methods' closures keep this local for the connection's life (D1).
        string? accepted = lastPassword;
        lastPassword = null;

        return (client, connectionInfo, keyFiles, passphraseUsed, accepted);

        // The password counts in a key login too: its fallback may be what the
        // server accepted.
        bool FirstStepAccepted() => keyMethod?.KeyAccepted == true || passwordMethod?.Accepted == true || keyboardMethod?.Accepted == true;

        // An accepted key stays the login's key for agent forwarding; a signed one that did not
        // complete the login is not (review F012).
        void ForgetRefusedKey()
        {
            if (keyMethod?.KeyAccepted != true)
            {
                AuthenticatedKeyBlob = null;
            }
        }

        int ShowServerText(string text, int maxLines)
        {
            string shown = KeyboardInteractivePolicy.LoginText(text ?? string.Empty, maxLines);
            if (shown.Length == 0)
            {
                return 0;
            }

            auth.ShowLoginText?.Invoke(shown);
            return shown.Count(c => c == '\n') + 1;
        }

        // The server took the last password sent as one step of the login, and wants another.
        bool PasswordTaken() => passwordInKeyboard ? keyboardMethod?.Accepted == true : passwordMethod?.Accepted == true;

        string Refused(bool passwordSent) => (passwordSent, stepAsked) switch
        {
            (true, null) => "the password",
            (true, _) => $"the password or {stepAsked}",
            (false, null) => "keyboard-interactive",
            _ => stepAsked,
        };

        // Who asks, as ssh(1) says it: the server's words could pass for the app's or another host's.
        string AsServer(string text) => text.Insert(text.LastIndexOf('\n') + 1, $"({user}@{host}) ");

        RepeatedKeyboardInteractiveAuthenticationMethod MakeKeyboardInteractive()
        {
            // What a prompt may call the login: a host by its first name too, a user without its domain.
            string[] names = [user, user[(user.LastIndexOf('\\') + 1)..], host, host.Split('.')[0]];
            KeyboardInteractivePolicy? policy = null;
            bool answered = false;
            bool sayRefused = false;
            var keyboard = new RepeatedKeyboardInteractiveAuthenticationMethod(user, attempt =>
            {
                bool second = FirstStepAccepted();

                // One request for a second step, unless the server took the password and wants something else, and none
                // once the password method has had its tries. A server that takes the password only here answers once a
                // request: as many of them as the password method has.
                if (attempt == 0
                    ? second ? passwordMethod is { Accepted: true, AllowedAuthentications: var next } && next?.Contains("keyboard-interactive") != true : passwordTried
                    : second || !answered || attempt >= PasswordTries())
                {
                    return false;
                }

                lastTried = keyboardMethod;
                answered = false;
                askedAgain = sayRefused = attempt > 0;

                // After an accepted step every prompt is the terminal's, never a stored secret, and none of it is kept
                // for reuse. The questions are read through the request, which DisposeAsync can clear, instead of
                // holding the tab's own delegates (F12-2).
                policy = new KeyboardInteractivePolicy(
                    second ? null : text => AnswerPassword(attempt, AsServer(text)),
                    auth.AskKeyboardPrompt is null ? null : text => AskStep(auth.AskKeyboardPrompt, text),
                    auth.AskEchoedPrompt is null ? null : text => AskStep(auth.AskEchoedPrompt, text),
                    names);
                return true;

                string? AskStep(Func<string, string?>? ask, string text)
                {
                    if (stepAsked != "the code")
                    {
                        stepAsked = KeyboardInteractivePolicy.NamesCode(text, names) ? "the code" : "the answer";
                    }

                    return ask?.Invoke(AsServer(text));
                }
            });
            keyboard.AuthenticationPrompt += (_, e) =>
            {
                ForgetRefusedKey();
                if (sayRefused)
                {
                    sayRefused = false;
                    auth.TryRefused?.Invoke(Refused(lastPassword is not null));
                }

                auth.Instruction = KeyboardInteractivePolicy.LoginText(e.Instruction);
                _ = ShowServerText(e.Instruction, KeyboardInteractivePolicy.MaxLoginTextLines);
                foreach (AuthenticationPrompt prompt in e.Prompts)
                {
                    // What is thrown here ends the login: nothing is sent for the question and nothing more is asked.
                    string? answer;
                    try
                    {
                        answer = policy!.Answer(prompt);
                    }
                    catch (TimeoutException ex)
                    {
                        throw new SshConnectException($"authentication failed: no answer within {LoginPrompt.TimeoutSeconds} s", ex);
                    }

                    if (answer is null)
                    {
                        cancellationToken.ThrowIfCancellationRequested(); // the connect was cancelled, not the question
                        throw loginCancelled
                            ? new SshConnectException("login cancelled") { Cancelled = true }
                            : new SshConnectException(auth.AskKeyboardPrompt is null
                                ? "keyboard-interactive needs an answer only the window can ask"
                                : "authentication failed: keyboard-interactive was cancelled");
                    }

                    prompt.Response = answer;
                }

                answered |= e.Prompts.Count > 0; // a request may only say something
            };
            return keyboardMethod = keyboard;
        }

        PromptedPasswordAuthenticationMethod MakePasswordMethod() =>
            passwordMethod = new PromptedPasswordAuthenticationMethod(
                user,
                attempt =>
                {
                    auth.Instruction = string.Empty;
                    lastTried = passwordMethod;
                    if (attempt > 0)
                    {
                        auth.TryRefused?.Invoke("the password");
                    }

                    return AnswerPassword(attempt, prompt: null);
                },
                PasswordTries());

        int PasswordTries() => auth.AskPassword is null ? 1 : 3;

        // The prompt is keyboard-interactive's; the password method has none.
        string? AnswerPassword(int attempt, string? prompt)
        {
            ForgetRefusedKey();
            passwordTried = true;

            // One that nobody was asked for answers once, and once more when the server took it by
            // keyboard-interactive and then wants it by the password method too.
            string? known = lastPassword is null
                ? string.IsNullOrEmpty(auth.Password) ? auth.SavedPassword?.Invoke() : auth.Password
                : !passwordTyped && passwordInKeyboard && PasswordTaken() ? lastPassword : null;
            string? answer = known;
            if (string.IsNullOrEmpty(answer))
            {
                answer = prompt is not null && auth.AskPasswordPrompt is { } ask ? ask(prompt) : auth.AskPassword?.Invoke(attempt);
                if (answer is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    loginCancelled = true;
                    return null;
                }

                passwordTyped = true;
                loginCancelled = false; // set by a question that ended because the server had gone on to this one
            }

            passwordInKeyboard = prompt is not null;
            lastPassword = answer;
            return answer;
        }

        // What the server said no to, which is not always what the login began with.
        string DescribeRefusedLogin(string[]? taken, bool passwordSent)
        {
            string? accepted = keyMethod?.KeyAccepted == true ? (passwordMethod?.Accepted == true ? "the key and the password" : "the key")
                : passwordMethod?.Accepted == true ? "the password"
                : keyboardMethod?.Accepted == true ? (passwordInKeyboard ? "the password" : "the first step") : null;
            if (accepted is not null)
            {
                string[] next = (lastTried ?? keyMethod)?.AllowedAuthentications ?? [];
                return next.Length == 0 || next.Any(name => methods.Any(method => method.Name == name))
                    ? $"authentication failed: the server accepted {accepted} and refused the next step"
                    : $"authentication failed: the server accepted {accepted} and also wants {Cut(OneLine(string.Join(", ", next)), MostRefusal)}";
            }

            if (taken is not null)
            {
                string method = keyMethod is null ? "password" : "key";
                return $"{(noKey is null ? string.Empty : noKey + " · ")}the server does not offer {method} authentication" +
                    (taken.Length > 0 ? $" · it takes {Cut(OneLine(string.Join(", ", taken)), MostRefusal)}" : string.Empty) +
                    (noKey == NoDefaultKey && taken.Contains("publickey") ? " · to use your SSH agent's keys, set the session to agent" : string.Empty);
            }

            string refused = Refused(passwordSent);
            string wayIn = string.Empty;
            if (keyMethod is not null && (keyMethod.AllowedAuthentications is not null || !passwordSent))
            {
                // What to do about it, and a password only when the server takes one. After a key file the login
                // goes on to that: the dialog by asking for it, a tab by the password method alone.
                string[] left = keyMethod.AllowedAuthentications ?? [];
                bool takesPassword = left.Any(name => name is "password" or "keyboard-interactive");
                bool goesOn = auth.Kind != AuthKind.Agent && takesPassword && (auth.PasswordAfterKeyOnly || left.Contains("password"));
                wayIn = passwordSent || goesOn ? string.Empty
                    : " · add your public key to ~/.ssh/authorized_keys there" + (takesPassword ? ", or set the session to password" : string.Empty);
                string key = auth.Kind == AuthKind.Agent
                    ? "every key in the agent"
                    : $"the {(auth.KeyPaths.Count == 1 ? "key" : "keys")} {string.Join(", ", auth.KeyPaths)}";
                refused = passwordSent ? $"{key} and {refused}" : key;
            }

            return $"authentication failed: the server refused {refused}{wayIn}";
        }
    }

    /// <summary>The methods the server takes, when the login has none of them; null for any other failure.</summary>
    private static string[]? MethodsTaken(Exception ex) =>
        ex is SshAuthenticationException && NoMethodPattern().Match(ex.Message) is { Success: true } match
            ? match.Groups["methods"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;

    [GeneratedRegex(@"^No (?:suitable authentication method found.*?\((?<methods>.*)\)|authentication methods defined)", RegexOptions.Singleline)]
    private static partial Regex NoMethodPattern();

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

    /// <summary>Unreachable, timed out or cut off: worth another try. Never a host-key or auth refusal.</summary>
    private bool IsRetryable(Exception ex) => _hostKeyReject is null && ex switch
    {
        SocketException or SshOperationTimeoutException => true,

        // None is what SSH.NET gives a request on a connection that is gone already; the last two are a server's
        // goodbye for now: it is full, or going down.
        SshConnectionException connection => connection.InnerException is SocketException or IOException ||
            connection.DisconnectReason is DisconnectReason.ConnectionLost or DisconnectReason.None or
                DisconnectReason.TooManyConnections or DisconnectReason.ServiceNotAvailable,
        ProxyException proxy => !ProxyRefusals.Any(refusal => proxy.Message.StartsWith(refusal, StringComparison.Ordinal)),
        _ => false,
    };

    /// <summary>
    /// How a proxy says that it does not take the user or does not allow the target, and what no proxy can be asked
    /// for, in SSH.NET's words: it has no kinds for these. Any other answer is about now (PLAN.md 3.8).
    /// </summary>
    private static readonly string[] ProxyRefusals =
    [
        "HTTP: Status code 401,",
        "HTTP: Status code 403,",
        "HTTP: Status code 407,",
        "SOCKS5: Connection not allowed by ruleset",
        "SOCKS5: Username/Password authentication failed",
        "SOCKS5: No acceptable authentication methods",
        "SOCKS4: Client is not running identd",
        "SOCKS4: Client's identd",
        "SOCKS4 only supports IPv4",
        "SOCKS5: SOCKS 5 cannot support host names",
        "Proxy username is too long",
        "Proxy password is too long",
    ];

    /// <summary>
    /// What ssh(1) does: when known_hosts already holds keys for this host,
    /// ask for those types first, so a server that still has them presents one
    /// we can verify instead of a new type that could only be trusted blindly. An RSA
    /// key too short to be taken is no reason to ask for RSA: the server may have another.
    /// </summary>
    private static void PreferKnownHostKeyTypes(ConnectionInfo info, string host, int port, string knownHostsPath)
    {
        IReadOnlySet<string> known = KnownTypesOrEmpty(KnownHosts.For(knownHostsPath), host, port, MinRsaHostKeyBits);
        if (known.Count == 0)
        {
            return;
        }

        int position = 0;
        foreach (string name in AllowList.HostKey)
        {
            if (known.Contains(KnownHosts.NormalizeKeyType(name)) && info.HostKeyAlgorithms.ContainsKey(name))
            {
                info.HostKeyAlgorithms.SetPosition(name, position++);
            }
        }
    }

    private static IReadOnlySet<string> KnownTypesOrEmpty(KnownHosts hosts, string host, int port, int minRsaBits = 0)
    {
        try
        {
            return hosts.KnownTypes(host, port, minRsaBits: minRsaBits);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>();
        }
    }

    /// <summary>The key type as the sentences name it: <c>ED25519</c>, <c>RSA</c>, …</summary>
    public static string FriendlyKeyType(string keyType) => keyType switch
    {
        "ssh-ed25519" => "ED25519",
        var t when t.StartsWith("ecdsa-", StringComparison.Ordinal) => "ECDSA",
        "ssh-rsa" or "rsa-sha2-256" or "rsa-sha2-512" => "RSA",
        _ => keyType.ToUpperInvariant(),
    };

    /// <param name="through">The proxy this very connection goes through; none behind a jump host.</param>
    private string DescribeConnectError(Exception ex, AuthRequest auth, string host, int port, ProxySetting? through)
    {
        if (_hostKeyReject is { Length: > 0 } hostKeyReject)
        {
            return hostKeyReject;
        }

        // Through a proxy, a socket error is about the proxy, and the proxy
        // reports its own refusals (unreachable target, authentication).
        if (through is { } proxy)
        {
            switch (ex)
            {
                case ProxyException refused:
                    return $"proxy {proxy.Display}: {Cut(OneLine(refused.Message))}";
                case SocketException socket:
                    return $"proxy: {DescribeSocket(socket, proxy.Host, proxy.Port)}";
                case SshConnectionException { InnerException: SocketException socket }:
                    return $"proxy: {DescribeSocket(socket, proxy.Host, proxy.Port)}";
            }
        }

        switch (ex)
        {
            case SshConnectException connect:
                return connect.Message;

            case SshPassPhraseNullOrEmptyException:
                return "key is encrypted — enter passphrase";

            // Every other login's refusal is worded where its steps are known (ConnectClientAsync).
            case SshAuthenticationException:
                return MethodsTaken(ex) is not null
                    ? "the server does not offer kerberos (gssapi-with-mic)"
                    : "authentication failed: the server refused kerberos";

            case SshOperationTimeoutException login when login.Message.StartsWith("the server did not answer the login", StringComparison.Ordinal):
                return login.Message;

            // It answered, only not as an SSH server does.
            case SshOperationTimeoutException { InnerException.InnerException: SshConnectionException { ReceivedText: { } said } }:
                return NoSshServer("did not say it is an SSH server", said, host, port);

            case SshOperationTimeoutException:
                return string.Create(CultureInfo.InvariantCulture, $"timed out connecting to {DisplayHost(host, port)} after {_options.Timeout.TotalSeconds:0.#} s");

            case SocketException socket:
                return DescribeSocket(socket, host, port);

            case SshConnectionException connection when connection.InnerException is SocketException socket:
                return DescribeSocket(socket, host, port);

            case SshConnectionException { ReceivedText: { } said } connection:
                return NoSshServer(
                    connection.DisconnectReason == DisconnectReason.ConnectionLost
                        ? "closed the connection before it said it is an SSH server"
                        : "did not say it is an SSH server",
                    said,
                    host,
                    port);

            case SshConnectionException connection:
                return DescribeConnection(connection, host, port, _options.Compression);

            case OperationCanceledException:
                return "connect cancelled";

            case CryptographicException:
                return "wrong passphrase for the key";

            case FileNotFoundException:
                return $"key file not found: {auth.KeyPath}";

            case DirectoryNotFoundException:
                return $"key file not found: {auth.KeyPath}";

            case UnauthorizedAccessException:
                return $"cannot read key file: {auth.KeyPath}";

            case IOException io:
                return OneLine(io.Message);

            case SshException ssh:
                return OneLine(ssh.Message);

            default:
                return OneLine(ex.Message);
        }
    }

    /// <summary>A port that is no SSH server, or one too busy to be one, with what it said instead (PLAN.md 3.16).</summary>
    private static string NoSshServer(string did, string said, string host, int port)
    {
        string text = $"{DisplayHost(host, port)} {did} · is the port right?";
        return SaysNothing(said) ? text : $"{text} · it said: {Cut(OneLine(said))}";
    }

    /// <summary>What a refusal that the older algorithms would end says to do; a jump host's names its own session.</summary>
    private const string AllowThem = "allow them in the session";

    private static string DescribeConnection(SshConnectionException ex, string host, int port, bool compression)
    {
        if (ServerClosed(ex) is { } closed)
        {
            // Without a word of its own the server is named: there may be several in between.
            return closed == ClosedByServer ? $"{DisplayHost(host, port)} closed the connection" : closed;
        }

        string message = OneLine(ex.Message);
        Match match = NegotiationPattern().Match(message);
        if (match.Success)
        {
            string kind = match.Groups["kind"].Value switch
            {
                "client encryption" or "server encryption" => "cipher",
                "client MAC" or "server MAC" => "MAC",
                "client compression" or "server compression" => "compression",
                var other => other,
            };
            // ext-info-* and kex-strict-* are protocol markers sent in the kex
            // list, not algorithms anyone could pick.
            static string[] Named(IEnumerable<string> offers) => [.. offers
                .Where(name => !name.StartsWith("ext-info-", StringComparison.Ordinal) &&
                               !name.StartsWith("kex-strict-", StringComparison.Ordinal))];
            string[] offers = Named(match.Groups["offers"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (ex.ServerOffer is { } all)
            {
                if (AllowList.MissingWithOlder(all, compression) is not var (missing, others))
                {
                    return $"the server needs older algorithms · {AllowThem} · it offers only {string.Join(',', offers)}";
                }

                // Not the first kind without a match, when the older ones would only bring the next one up.
                (kind, offers) = (missing, Named(others.Select(FileWords.Visible)));
            }

            return $"no common {kind}: server offers only {string.Join(',', offers)}{(offers.Any(IsOld) ? " · too old for this app" : string.Empty)}";
        }

        if (message.Contains("Host key validation failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Host key received", StringComparison.OrdinalIgnoreCase))
        {
            return "host key was not trusted";
        }

        return message;
    }

    /// <summary>An algorithm the app leaves out for its age (PLAN.md 2.2); others may be newer than the app, or only not in its list.</summary>
    private static bool IsOld(string algorithm) =>
        algorithm.StartsWith("ssh-rsa", StringComparison.Ordinal) || algorithm.StartsWith("ssh-dss", StringComparison.Ordinal) ||
        OldAlgorithms.Any(old => algorithm.Contains(old, StringComparison.Ordinal));

    private static readonly string[] OldAlgorithms = ["sha1", "md5", "cbc", "3des", "arcfour", "ripemd", "blowfish", "cast128"];

    private static string DescribeSocket(SocketException ex, string host, int port) => ex.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData => $"cannot resolve {host}",
        SocketError.TryAgain or SocketError.NoRecovery => $"cannot resolve {host}: the name server did not answer",
        SocketError.ConnectionRefused => $"connection refused by {DisplayHost(host, port)}",
        SocketError.TimedOut => $"timed out connecting to {DisplayHost(host, port)}",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.HostDown => $"network unreachable for {DisplayHost(host, port)}",
        SocketError.NetworkDown => "no network",
        SocketError.AccessDenied => $"this PC did not let the app out to {DisplayHost(host, port)} · a firewall?",
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NetworkReset or SocketError.NotConnected or SocketError.Shutdown =>
            $"{DisplayHost(host, port)} closed the connection",

        // Windows' own words for the rest.
        _ => $"network error for {DisplayHost(host, port)}: {OneLine(ex.Message)}",
    };

    private static string OneLine(string message)
    {
        string text = message.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim()
            .TrimEnd('.');
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }

        // A server's disconnect description is in here: never an escape (review F010).
        return text.Length == 0 ? "connection failed" : FileWords.Visible(text);
    }

    [GeneratedRegex(@"^No matching (?<kind>[a-zA-Z ]+?) algorithm \(server offers (?<offers>[^)]*)\)$")]
    private static partial Regex NegotiationPattern();

    /// <summary>The account's shell; null when the server refuses it a terminal or a shell, and the connection is there (PLAN.md 3.16).</summary>
    private ShellStream? OpenShell(SshClient client)
    {
        IDictionary<TerminalModes, uint> modes = new Dictionary<TerminalModes, uint>
        {
            [TerminalModes.IUTF8] = 1,
            [TerminalModes.VERASE] = 0x7F,
        };

        try
        {
            // On a thread of its own: when the server closes the channel between two requests, SSH.NET waits out its
            // time limit for an answer that cannot come. Looked at twice: one that came before the close still counts.
            ShellStream? asked = null;
            Task<ShellStream?> opening = Task.Factory.StartNew(
                () => OpenShellWithEnvironment(client, modes, made => asked = made),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            for (bool closed = false; Task.WaitAny([opening], 250) < 0;)
            {
                if (closed)
                {
                    // What it still throws at its time limit is no news to anyone.
                    _ = opening.ContinueWith(static late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    WithoutShell();
                    return null;
                }

                closed = Volatile.Read(ref asked) is { CanWrite: false } && client.IsConnected;
            }

            return opening.GetAwaiter().GetResult();
        }
        catch (MissingMemberException)
        {
            // SSH.NET 2026.0.1 has no public way to send an `env` channel
            // request. If the pinned internals ever move, fall back to the
            // public path: the shell still opens, only the environment is missing.
            ColorTermAdvertised = false;
            RefusedEnvironment = [.. _options.Environment.Select(pair => pair.Key)];
            return client.CreateShellStream(
                TerminalType,
                Columns,
                Rows,
                Columns * CellPixelWidth,
                Rows * CellPixelHeight,
                ShellBufferSize,
                modes);
        }
    }

    /// <summary>
    /// SSH.NET exposes neither <c>ChannelSession.SendEnvironmentVariableRequest</c>
    /// nor a ShellStream overload that takes environment variables, and an
    /// OpenSSH server only accepts <c>env</c> while the session is still in the
    /// larval state (before the shell request). This drives ShellStream's own
    /// channel through the pinned internals: open and pty; the rest goes together (<c>RequestShell</c>, fkshh).
    /// </summary>
    private ShellStream? OpenShellWithEnvironment(SshClient client, IDictionary<TerminalModes, uint> modes, Action<ShellStream> made)
    {
        PropertyInfo? sessionProperty = typeof(SshClient).GetProperty(
            "Session",
            BindingFlags.Instance | BindingFlags.NonPublic);
        object? sshSession = sessionProperty?.GetValue(client);
        if (sshSession is null)
        {
            throw new MissingMemberException(typeof(SshClient).FullName, "Session");
        }

        ConstructorInfo? constructor = typeof(ShellStream)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .FirstOrDefault(c =>
            {
                ParameterInfo[] parameters = c.GetParameters();
                return parameters.Length == 3 &&
                    parameters[1].ParameterType == typeof(int) &&
                    parameters[2].ParameterType == typeof(bool);
            });
        if (constructor is null)
        {
            throw new MissingMemberException(typeof(ShellStream).FullName, ".ctor(ISession, int, bool)");
        }

        var shell = (ShellStream)constructor.Invoke([sshSession, ShellBufferSize, false]);
        made(shell);
        try
        {
            // The window opens only as the terminal reads (fkshh.14), so a slow
            // terminal holds back this shell instead of the whole connection.
            shell.PaceReceiveWindow(ReceiveWindow);

            FieldInfo? channelField = typeof(ShellStream).GetField(
                "_channel",
                BindingFlags.Instance | BindingFlags.NonPublic);
            object? channel = channelField?.GetValue(shell);
            if (channel is null)
            {
                throw new MissingMemberException(typeof(ShellStream).FullName, "_channel");
            }

            Type channelType = channel.GetType();
            EventInfo requests = channelType.GetEvent("RequestReceived") ?? throw new MissingMemberException(channelType.FullName, "RequestReceived");
            requests.AddEventHandler(channel, Delegate.CreateDelegate(requests.EventHandlerType!, this, ((Action<object?, EventArgs>)OnShellRequest).Method));
            _ = InvokeChannel(channelType, channel, "Open");

            bool pseudoTerminal = (bool)InvokeChannel(
                channelType,
                channel,
                "SendPseudoTerminalRequest",
                TerminalType,
                Columns,
                Rows,
                Columns * CellPixelWidth,
                Rows * CellPixelHeight,
                modes)!;
            if (!pseudoTerminal)
            {
                return NoShell();
            }

            // Agent forwarding (PLAN.md 3.10): the server's agent channels get
            // fresh connections to the local agent's pipe; asked before the shell.
            AgentForwarded = false;
            AgentForwardedAllKeys = false;
            AgentForwardingAsked = false;
            if (_options.ForwardAgent)
            {
                if (_options.ForwardAllAgentKeys)
                {
                    if (!_agentAnswered)
                    {
                        client.ForwardAgent(() =>
                        {
                            bool asks = AsksBeforeAgentSigns();
                            if (!AgentChannels.TryOpen(
                                // Asking blocks until the user answers: off SSH.NET's receive
                                // thread, so the connection's other channels keep running.
                                () => asks
                                    ? ScopedAgentStream.EveryKey(
                                        request => SshAgent.ExchangeAsync(request, TimeSpan.FromSeconds(60)),
                                        CountAgentSignature,
                                        MaySign)
                                    : new AgentCountStream(SshAgent.OpenPipe(), CountAgentSignature),
                                out Stream stream,
                                // A pass-through cannot ask: it ends once the setting is on, and the program's next channel asks.
                                () => MayForwardAgent() && (asks || !AsksBeforeAgentSigns())))
                            {
                                SayRefused(ref _agentRefusalSaid, AgentRefusal);
                            }

                            return stream;
                        });
                        _agentAnswered = true;
                    }

                    AgentForwardedAllKeys = true;
                }
                else
                {
                    byte[]? key = AuthenticatedKeyBlob;
                    _ = Lent();
                    if (!_agentAnswered)
                    {
                        client.ForwardAgent(() =>
                        {
                            if (!AgentChannels.TryOpen(
                                () => new ScopedAgentStream(
                                    Lent(),
                                    request => SshAgent.ExchangeAsync(request, TimeSpan.FromSeconds(60)),
                                    CountAgentSignature,
                                    MaySign),
                                out Stream stream,
                                MayForwardAgent))
                            {
                                SayRefused(ref _agentRefusalSaid, AgentRefusal);
                            }

                            return stream;
                        });
                        _agentAnswered = true;
                    }

                    // Looked up for each channel: the key can come to the agent, or leave it, while the connection is up.
                    byte[][] Lent()
                    {
                        bool held = key is not null && SshAgent.KeysFor([key]) is not null;
                        Volatile.Write(ref (_agentCounter ?? this)._agentHasKey, held);
                        return held ? [key!] : [];
                    }
                }

                // Switched off since the login began: not asked for, but a Duplicate may ask later (PLAN.md 3.10).
                AgentForwardingAsked = MayForwardAgent();
            }

            // X11 forwarding (PLAN.md 3.11): a one-time cookie for this
            // connection; each x11 channel must present it (X11GateStream).
            X11Forwarded = false;
            byte[]? x11Cookie = null;
            if (_options.X11 is { } display)
            {
                byte[] cookie = _x11Cookie ??= X11GateStream.NewCookie();
                if (!_x11Answered)
                {
                    client.ForwardX11(() =>
                    {
                        if (!_x11Budget.TryOpen(() => new X11GateStream(display, cookie), out Stream stream))
                        {
                            SayRefused(ref _x11RefusalSaid, "X11: more than 16 at once, one was refused");
                        }

                        return stream;
                    });
                    _x11Answered = true;
                }

                x11Cookie = X11GateStream.Hex(cookie);
            }

            // One round trip for all of them (PLAN.md 3.4), and only now: a server that gives no terminal is asked for none.
            KeyValuePair<string, string>[] environment = [new("COLORTERM", "truecolor"), .. _options.Environment];
            var accepted = shell.RequestShell(environment, AgentForwardingAsked, x11Cookie, (uint)(_options.X11?.Screen ?? 0));
            _shellStartedAt = Stopwatch.GetTimestamp();
            ColorTermAdvertised = accepted.Environment[0];
            RefusedEnvironment = [.. environment.Where((_, i) => i > 0 && !accepted.Environment[i]).Select(pair => pair.Key)];
            AgentForwarded = AgentForwardingAsked && (accepted.Agent || _shared is { ForwardsAgent: true });
            X11Forwarded = accepted.X11;
            return accepted.Shell ? shell : NoShell();
        }
        catch when (!shell.CanWrite && client.EndedWith is null && IsLive(client))
        {
            return NoShell(); // the server closed the channel between two requests: no shell either
        }
        catch
        {
            shell.Dispose();
            if (client.EndedWith is { } end)
            {
                throw end; // what failed here failed with the connection
            }

            throw;
        }

        // Its channel is closed: a server that allows one for each connection has it for Files.
        ShellStream? NoShell()
        {
            shell.Dispose();
            if (SpinWait.SpinUntil(() => client.EndedWith is not null, TimeSpan.FromMilliseconds(200)))
            {
                throw client.EndedWith!; // it refused more than the shell
            }

            WithoutShell();
            return null;
        }
    }

    /// <summary>
    /// The server says how the shell ended, on SSH.NET's receive thread and before it closes the shell's channel. One that
    /// failed right after its start, with nothing sent to it, is an account without a shell (PLAN.md 3.16).
    /// </summary>
    private void OnShellRequest(object? sender, EventArgs e)
    {
        if (e.GetType().GetProperty("Info")?.GetValue(e) is not RequestInfo info)
        {
            return;
        }

        bool failed = info.RequestName == "exit-signal" ||
            (info.RequestName == "exit-status" && info.GetType().GetProperty("ExitStatus")?.GetValue(info) is uint and not 0);
        if (failed && !_shellWrittenTo &&
            (_shellStartedAt == 0 || Stopwatch.GetElapsedTime(_shellStartedAt) < TimeSpan.FromSeconds(5)))
        {
            _shellFailedAtOnce = true;
        }
    }

    private static object? InvokeChannel(Type channelType, object channel, string name, params object?[] args)
    {
        MethodInfo? method = channelType
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
        if (method is null)
        {
            throw new MissingMemberException(channelType.FullName, name);
        }

        try
        {
            return method.Invoke(channel, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    /// <summary>Records the public key whose signature completed authentication.</summary>
    private sealed class RecordingKeySource : IPrivateKeySource
    {
        public RecordingKeySource(IPrivateKeySource inner, Session session)
        {
            HostKeyAlgorithms = [.. inner.HostKeyAlgorithms.Select(algorithm => new RecordingAlgorithm(algorithm, session))];
        }

        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; }
    }

    private sealed class RecordingAlgorithm : HostAlgorithm
    {
        private readonly HostAlgorithm _inner;
        private readonly Session _session;

        public RecordingAlgorithm(HostAlgorithm inner, Session session)
            : base(inner.Name)
        {
            _inner = inner;
            _session = session;
        }

        public override byte[] Data => _inner.Data;

        public override byte[] Sign(byte[] data)
        {
            byte[] signature = _inner.Sign(data);
            _session.AuthenticatedKeyBlob = (byte[])_inner.Data.Clone();
            return signature;
        }

        public override bool VerifySignature(byte[] data, byte[] signature) => _inner.VerifySignature(data, signature);
    }

    /// <summary>
    /// Remembers that the server accepted the key with partial success: the
    /// key completed its step and a later step (keyboard-interactive) must run.
    /// </summary>
    private sealed class RecordingPrivateKeyAuthenticationMethod : PrivateKeyAuthenticationMethod
    {
        public RecordingPrivateKeyAuthenticationMethod(string username, params IPrivateKeySource[] keyFiles)
            : base(username, keyFiles)
        {
        }

        public bool KeyAccepted { get; private set; }

        public override AuthenticationResult Authenticate(Renci.SshNet.Session session)
        {
            AuthenticationResult result = base.Authenticate(session);
            if (result == AuthenticationResult.PartialSuccess)
            {
                KeyAccepted = true;
            }

            return result;
        }
    }

    /// <summary>
    /// Keyboard-interactive as this app uses it: a request is sent only when <paramref name="starts"/> says so (0 for
    /// the first of a turn), and after a refused one it is asked again while the server still takes the method.
    /// </summary>
    private sealed class RepeatedKeyboardInteractiveAuthenticationMethod(string username, Func<int, bool> starts)
        : KeyboardInteractiveAuthenticationMethod(username)
    {
        /// <summary>The server took the answers and wants one more step.</summary>
        public bool Accepted { get; private set; }

        public override AuthenticationResult Authenticate(Renci.SshNet.Session session)
        {
            var result = AuthenticationResult.Failure;
            for (int attempt = 0; starts(attempt); attempt++)
            {
                result = base.Authenticate(session);
                Accepted |= result == AuthenticationResult.PartialSuccess;
                if (result != AuthenticationResult.Failure || AllowedAuthentications?.Contains(Name) != true)
                {
                    break;
                }
            }

            return result;
        }
    }

    /// <summary>
    /// What a key login may be asked once its key is accepted. Until then it has no method's name, so a server that
    /// takes nothing but this method gets no try of it, and the login ends with what the server does take.
    /// </summary>
    private sealed class SecondStepAuthenticationMethod(AuthenticationMethod step, Func<bool> firstStepAccepted)
        : AuthenticationMethod(step.Username)
    {
        public override string Name => firstStepAccepted() ? step.Name : "(after the first step)";

        public override AuthenticationResult Authenticate(Renci.SshNet.Session session)
        {
            if (!firstStepAccepted())
            {
                return AuthenticationResult.Failure;
            }

            AuthenticationResult result = step.Authenticate(session);
            AllowedAuthentications = step.AllowedAuthentications;
            return result;
        }
    }

}

/// <summary>One signature the server asks the forwarded agent for (PLAN.md 3.10).</summary>
/// <param name="KeyBlob">The public key blob from the request; empty when it cannot be read.</param>
/// <param name="Gone">Cancelled when the channel ends: nobody waits for the signature any more.</param>
public sealed record SignQuestion(byte[] KeyBlob, CancellationToken Gone = default);


/// <summary>
/// A pass-through for the "all keys" forwarded agent channel: it reads each
/// client-to-agent frame's length and type byte and counts a signature
/// request (13), changing nothing (PLAN.md 3.10). With the setting to ask before
/// each signature on, the channel is a <see cref="ScopedAgentStream.EveryKey"/>
/// instead, which asks off SSH.NET's receive thread.
/// </summary>
internal sealed class AgentCountStream(Stream inner, Action signRequested) : Stream
{
    private readonly byte[] _prefix = new byte[4];
    private int _prefixHave;
    private int _frameLength;
    private int _remaining;
    private bool _inBody;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }

    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);

    public override void Write(byte[] buffer, int offset, int count)
    {
        Count(new ReadOnlySpan<byte>(buffer, offset, count));
        inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Count(buffer);
        inner.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Count(new ReadOnlySpan<byte>(buffer, offset, count));
        return inner.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Count(buffer.Span);
        return inner.WriteAsync(buffer, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Reads the 4-byte length and the type byte of each frame as it passes.</summary>
    private void Count(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            if (_inBody)
            {
                if (_remaining == _frameLength && value == 13)
                {
                    signRequested();
                }

                if (--_remaining == 0)
                {
                    _inBody = false;
                    _prefixHave = 0;
                }

                continue;
            }

            _prefix[_prefixHave++] = value;
            if (_prefixHave < 4)
            {
                continue;
            }

            _prefixHave = 0;
            uint length = BinaryPrimitives.ReadUInt32BigEndian(_prefix);
            if (length == 0 || length > ScopedAgentStream.MaxFrame)
            {
                continue;
            }

            _frameLength = (int)length;
            _remaining = _frameLength;
            _inBody = true;
        }
    }
}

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
