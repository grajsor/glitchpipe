using System.Globalization;
using System.IO;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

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
    // comparing the two; anything else is the default. A local tab reads as much.
    internal static readonly int ShellBufferSize =
        (Environment.GetEnvironmentVariable("SSH_READ_KIB") == "64" ? 64 : 32) * 1024;

    /// <summary>The key trace, read once: null when SSH_KEY_TRACE is unset or empty, as StartupTrace.</summary>
    private static readonly string? KeyTrace =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } trace ? trace : null;
    private static readonly string[] DefaultKeyNames = ["id_rsa", "id_ecdsa", "id_ed25519"];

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

    /// <summary>
    /// The server and its key, for <see cref="NewHostKeys"/>: of the one that logs in now, each jump host in turn and
    /// the target last. There before any login, so also before <see cref="Host"/> is.
    /// </summary>
    internal string HostKeyId { get; private set; } = string.Empty;

    internal static string HostKeyIdOf(string host, int port, string fingerprint) => $"{KnownHosts.LookupName(host, port)} {fingerprint}";

    public string ServerVersion { get; private set; } = string.Empty;

    /// <summary>The TERM value sent to the server.</summary>
    public string TerminalType { get; private set; } = TerminalTypes.Default;

    /// <summary>True when the server accepted <c>COLORTERM=truecolor</c>.</summary>
    public bool ColorTermAdvertised { get; private set; }

    /// <summary>The session's environment variables the server did not accept.</summary>
    public IReadOnlyList<string> RefusedEnvironment { get; private set; } = [];

    private readonly ForwardedChannelBudget _x11Budget = new(16);

    /// <summary>At most 8 agent channels at once; the ninth ends at once (PLAN.md 3.10).</summary>
    public ForwardedChannelBudget AgentChannels { get; } = new(8);

    /// <summary>The input queue's 8 MiB budget; a write over it is refused, not queued.</summary>
    public InputBacklog Backlog { get; } = new(8 * 1024 * 1024);

    /// <summary>The server accepted agent forwarding (asked for with <see cref="ConnectOptions.ForwardAgent"/>).</summary>
    public bool AgentForwarded { get; private set; }

    /// <summary>This shell asked the server for agent forwarding.</summary>
    public bool AgentForwardingAsked { get; private set; }

    /// <summary>The authenticated public key blob; null for password, keyboard-interactive and Kerberos.</summary>
    public byte[]? AuthenticatedKeyBlob { get; private set; }

    public bool AgentForwardedAllKeys { get; private set; }

    private readonly object _agentUsedGate = new();
    private int _agentSignatures;
    private bool _agentHasKey;
    private int _agentRefusalSaid;
    private int _x11RefusalSaid;

    // The session whose connection this one shares (a Duplicate): the agent
    // handlers belong to the connection and count on the session that made it.
    private Session? _agentCounter;

    // "Allow for this connection": the forwarded agent then signs without a
    // second question (PLAN.md 3.10).
    private int _agentSigningAllowed;

    // The tab's host-key question, read through this field: the connection's
    // HostKeyReceived handler holds this session, never the tab, and once
    // DisposeAsync clears it a later host key (a re-key) is refused (F12-2).
    private Func<HostKeyQuestion, bool>? _askHostKey;

    // The logins this session made: their questions point at the tab, and the
    // connection's auth methods keep them; DisposeAsync forgets them (F12-2).
    private readonly List<AuthRequest> _logins = [];

    // Of the session that answers the connection's agent channels.
    private readonly SemaphoreSlim _signTurn = new(1, 1);

    /// <summary>
    /// Whether to ask before each signature. Read as each "every key" agent channel opens, too: with it off
    /// that channel also signs with SHA-1 for an RSA key.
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

    /// <summary>The proxy the connection went through (<c>socks5 host:1080</c>), or empty.</summary>
    public string ProxyDisplay => _options.Proxy?.Display ?? string.Empty;

    /// <summary><c>zlib@openssh.com</c> or <c>none</c>, as negotiated.</summary>
    public string CompressionAlgorithm { get; private set; } = string.Empty;

    private ConnectOptions _options = new();

    /// <summary>Display form used in messages: <c>host:22</c> or <c>[host]:2222</c>.</summary>
    public static string DisplayHost(string host, int port) => port == 22 ? $"{host}:{port}" : $"[{host}]:{port}";

    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5); // a refusal took over 3 s on a busy laptop: Windows retries a connect after a reset (nightly 856)

    /// <summary>How <see cref="ProbeAsync"/>'s answer begins when nobody answered in time.</summary>
    internal const string TimedOutConnecting = "timed out connecting to ";

    /// <summary>
    /// One plain TCP connect to <paramref name="host"/>:<paramref name="port"/>, whichever of its
    /// addresses answers, closed at once: null when the port answers, or the check was cancelled;
    /// otherwise the message a connect gives. Never throws for network errors.
    /// </summary>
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
            return TimedOutConnecting + DisplayHost(host, port);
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
            string message = DescribeConnectError(ex, auth, host, port, proxy, out ConnectFailure failure);
            DisposeKeys(keyFiles);
            DisposeQuietly(client);
            DisposeJump();
            throw new SshConnectException(message, ex)
            {
                Failure = failure,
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

    /// <summary>The command that serves the files from now on (PLAN.md 7.1): the session's as it connected, or as Save has it since.</summary>
    internal string FilesCommand { get; set; } = string.Empty;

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

                GiveUpWhenSilent(client, ref received);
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
    private volatile int _silentLooks;

    /// <summary>How long an answer has been due with nothing at all from the server; zero again with its next byte.</summary>
    public TimeSpan NoAnswerFor => _silentLooks * MonitorEvery;

    /// <summary>
    /// A server that died behind a connection that stays up (a jump host's, a proxy's) is a loss: an answer has been
    /// due for three keepalives, and nothing at all came meanwhile (PLAN.md 3.7). The tab asks for the answers
    /// (<see cref="MeasureRoundTrip"/>). Counted in the monitor's looks, not by the clock, which runs on while the
    /// PC sleeps; whichever tab on the connection sees it first ends it for all.
    /// </summary>
    private void GiveUpWhenSilent(SshClient client, ref long? received)
    {
        if (_options.KeepAlive <= TimeSpan.Zero)
        {
            return;
        }

        long? now = client.ReceivedWhileWaiting;
        _silentLooks = now is not null && now == received ? _silentLooks + 1 : 0;
        received = now;
        TimeSpan limit = TimeSpan.FromSeconds(Math.Max(15, 3 * _options.KeepAlive.TotalSeconds));
        if (NoAnswerFor >= limit)
        {
            client.GiveUp(string.Create(CultureInfo.InvariantCulture, $"no answer from the server for {limit.TotalSeconds:0} s"));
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

    private static readonly string[] OldAlgorithms = ["sha1", "md5", "cbc", "3des", "arcfour", "ripemd", "blowfish", "cast128"];
}
