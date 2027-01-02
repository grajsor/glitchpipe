using System.Globalization;
using System.IO;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

public delegate void SessionDataHandler(ReadOnlySpan<byte> data);

/// <summary>One SSH connection and its shell, if the account has one. Nothing in here depends on the UI.</summary>
public sealed partial class Session : IShellInput, IAsyncDisposable
{
    // 32 KiB keeps each read's string under the large-object threshold (documentation/BENCHMARKS.md). SSH_READ_KIB=64
    // is for comparing the two.
    internal static readonly int ShellBufferSize =
        (Environment.GetEnvironmentVariable("SSH_READ_KIB") == "64" ? 64 : 32) * 1024;

    /// <summary>The file for the key trace (SSH_KEY_TRACE), or null.</summary>
    private static readonly string? KeyTrace =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } trace ? trace : null;
    private static readonly string[] DefaultKeyNames = ["id_rsa", "id_ecdsa", "id_ed25519"];

    private static readonly System.Buffers.SearchValues<char> NotInHost =
        System.Buffers.SearchValues.Create(" \t,*?!#|[]\"'\\/@");

    // The cell size the control draws pictures on and reports (CSI 16 t), whatever the font.
    private const uint CellPixelWidth = 10;
    private const uint CellPixelHeight = 20;

    private readonly Lock _gate = new();
    private readonly Lock _forwardsGate = new();
    private readonly List<ForwardRuntime> _forwardRuntimes = [];

    /// <summary>
    /// Held while the server is asked about a remote forward: one removed meanwhile is stopped once it listens. Never
    /// taken inside <see cref="_forwardsGate"/>.
    /// </summary>
    private readonly Lock _remoteForwardRequests = new();

    /// <summary>
    /// The waits before a refused remote forward is asked for again (PLAN.md 3.5), 5 minutes in all: the server can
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

    private ChangedHostKey? _changedHostKey;

    /// <summary>An RDP tab's tunnel asks about a new type of key too, as its tab has no card for it.</summary>
    private bool _asksNewType;
    private string? _lastError;
    private CancellationTokenSource? _monitor;

    /// <summary>When the server gave the shell; 0 until then.</summary>
    private long _shellStartedAt;

    /// <summary>Something other than the terminal's own answers was sent to the shell.</summary>
    private volatile bool _shellWrittenTo;

    private volatile bool _shellFailedAtOnce;

    /// <summary>The reader is handing output over; a log in a slow folder can hold it up.</summary>
    private volatile bool _delivering;

    /// <summary>What is written from this thread is the terminal's own answer, not the user's typing.</summary>
    private int _readerThread;

    /// <summary>1 once a shared shell's reader, writer and monitor have started.</summary>
    private int _shellStarted;

    private Task? _writeLoop;
    private CancellationTokenSource? _tunnelMonitor;
    private int _tunnelLostRaised;
    private int _closedRaised;

    /// <summary>Also true while <see cref="Closed"/> is being raised.</summary>
    public bool HasClosed => Volatile.Read(ref _closedRaised) != 0;
    private readonly ManualResetEventSlim _shellExited = new();
    private readonly System.Threading.Channels.Channel<byte[]> _outgoing =
        System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private int _sizePending;

    /// <summary>
    /// Raised in order on the reader thread; a slow handler slows the server down instead of filling memory. The span
    /// is valid only during the call.
    /// </summary>
    public event SessionDataHandler? DataReceived;

    public event Action<string>? Closed;

    /// <summary>
    /// Raised once, on <see cref="ConnectAsync"/>'s thread, after the login and before the shell's first output is
    /// read: the terminal may have to answer that output.
    /// </summary>
    public event Action? ShellStarting;

    /// <summary>
    /// Raised at most once, on the reader thread after the last output: the shell ended at once and the connection goes
    /// on without one (PLAN.md 3.16).
    /// </summary>
    public event Action? ShellEndedAtOnce;

    /// <summary>
    /// Raised at most once, on a thread-pool thread, when a tunnel (<see cref="OpenTunnelAsync"/>) loses its jump
    /// connection. Never for a shell session, nor once <see cref="DisposeAsync"/> has started. The argument is the last
    /// error, or <c>connection lost</c>.
    /// </summary>
    public event Action<string>? TunnelLost;

    /// <summary>
    /// True when the connection broke, false when the server ended the shell (exit, logout). Set before
    /// <see cref="Closed"/>.
    /// </summary>
    public bool ConnectionLost { get; private set; }

    /// <summary>
    /// True when the end came from this side: the terminal failed, or nothing could be sent and the server had not
    /// closed the connection. Set before <see cref="Closed"/>.
    /// </summary>
    public bool FailedHere { get; private set; }

    public string Host { get; private set; } = string.Empty;

    public int Port { get; private set; } = 22;

    public string User { get; private set; } = string.Empty;

    /// <summary>The passphrase that opened the key. Never stored (PLAN.md 7).</summary>
    public ProtectedSecret? PassphraseUsed { get; private set; }

    /// <summary>The password the server accepted, or null.</summary>
    public ProtectedSecret? PasswordUsed { get; private set; }

    /// <summary>The same for the jump host's key.</summary>
    public ProtectedSecret? JumpPassphraseUsed { get; private set; }

    /// <summary>The password the jump host accepted, or null.</summary>
    public ProtectedSecret? JumpPasswordUsed { get; private set; }

    public uint Columns { get; private set; } = 120;

    public uint Rows { get; private set; } = 40;

    public bool IsConnected => _client is { IsConnected: true };

    /// <summary>False when the server gives the account no terminal or shell (PLAN.md 3.16): Files and the forwards still work.</summary>
    public bool HasShell => _shell is not null;

    /// <summary>The server gave a shell and ended it at once, before anything was sent to it (PLAN.md 3.16).</summary>
    public bool ShellFailedAtOnce => _shellFailedAtOnce;

    /// <summary>The tab's terminal has said that there is no shell.</summary>
    internal bool MissingShellNoted { get; set; }

    /// <summary>Another session uses this connection too (PLAN.md 3.6).</summary>
    public bool IsShared => _shared is { Count: > 1 };

    /// <summary>Bytes received that the terminal has not read yet. For tests of the flow control (PLAN.md 6).</summary>
    public long UnreadOutput => _shell?.Length ?? 0;

    public int SharedCount => _shared?.Count ?? 1;

    public string KeyExchangeAlgorithm { get; private set; } = string.Empty;

    public string CipherAlgorithm { get; private set; } = string.Empty;

    public string MacAlgorithm { get; private set; } = string.Empty;

    /// <summary>The older algorithms this connection uses (PLAN.md 2.2); usually empty.</summary>
    public IReadOnlyList<string> OlderAlgorithms { get; private set; } = [];

    /// <summary>The jump hosts whose own connection uses older ones, nearest first.</summary>
    private readonly List<(string Name, IReadOnlyList<string> Algorithms)> _olderJumps = [];

    /// <summary>The status line's warning; empty when none is in use.</summary>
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

    /// <summary>The same with the names, for the tooltip.</summary>
    internal string OlderDetails =>
        (OlderAlgorithms.Count > 0 ? $" · older: {string.Join(", ", OlderAlgorithms)}" : string.Empty) +
        string.Concat(_olderJumps.Select(jump => $" · older to {jump.Name}: {string.Join(", ", jump.Algorithms)}"));

    public string HostKeyAlgorithm { get; private set; } = string.Empty;

    public string HostKeyFingerprint { get; private set; } = string.Empty;

    /// <summary>
    /// The server being logged in to and its key, for <see cref="NewHostKeys"/>: each jump host in turn, the target
    /// last. Set before the login, so before <see cref="Host"/>.
    /// </summary>
    internal string HostKeyId { get; private set; } = string.Empty;

    internal static string HostKeyIdOf(string host, int port, string fingerprint) => $"{KnownHosts.LookupName(host, port)} {fingerprint}";

    public string ServerVersion { get; private set; } = string.Empty;

    /// <summary>The TERM value sent to the server.</summary>
    public string TerminalType { get; private set; } = TerminalTypes.Default;

    /// <summary>The server accepted <c>COLORTERM=truecolor</c>.</summary>
    public bool ColorTermAdvertised { get; private set; }

    /// <summary>The names of the environment variables the server refused.</summary>
    public IReadOnlyList<string> RefusedEnvironment { get; private set; } = [];

    private readonly ForwardedChannelBudget _x11Budget = new(16);

    /// <summary>A channel over the budget is ended at once (PLAN.md 3.10).</summary>
    public ForwardedChannelBudget AgentChannels { get; } = new(8);

    /// <summary>A write that would go over the budget is refused, not queued.</summary>
    public InputBacklog Backlog { get; } = new(8 * 1024 * 1024);

    public bool AgentForwarded { get; private set; }

    public bool AgentForwardingAsked { get; private set; }

    /// <summary>The public key that logged in; null when another method did.</summary>
    public byte[]? AuthenticatedKeyBlob { get; private set; }

    public bool AgentForwardedAllKeys { get; private set; }

    private readonly object _agentUsedGate = new();
    private int _agentSignatures;
    private bool _agentHasKey;
    private int _agentRefusalSaid;
    private int _x11RefusalSaid;

    // For a Duplicate: the session that made the connection. The agent's signatures are counted there.
    private Session? _agentCounter;

    // "Allow for this connection": the forwarded agent signs without asking again (PLAN.md 3.10).
    private int _agentSigningAllowed;

    // The connection's handler reaches the tab's question only through this field: once DisposeAsync clears it, the
    // closed tab is let go and a later host key (a re-key) is refused.
    private Func<HostKeyQuestion, bool>? _askHostKey;

    // The connection keeps these logins, and their questions point at the tab: DisposeAsync clears those.
    private readonly List<AuthRequest> _logins = [];

    // One signature question at a time, on the session that answers the connection's agent channels.
    private readonly SemaphoreSlim _signTurn = new(1, 1);

    /// <summary>
    /// Whether to ask before each signature. Also read when an "every key" agent channel opens: with it off, that
    /// channel signs with SHA-1 for an RSA key too.
    /// </summary>
    public Func<bool> AsksBeforeAgentSigns { get; set; } = () => false;

    /// <summary>What Settings say. Read at every use, so turning it off also stops it on connections that are up (PLAN.md 3.10).</summary>
    public Func<bool> MayForwardAgent { get; set; } = () => true;

    private static long _made;

    /// <summary>Sessions made earlier log in earlier (PLAN.md 3.6).</summary>
    private readonly long _order = Interlocked.Increment(ref _made);

    /// <summary>A tab on the screen logs in before the others that wait. Called on any thread.</summary>
    public Func<bool> IsOnScreen { get; set; } = () => false;

    /// <summary>Told the host whose login waits for its turn, then null when the turn comes. Called on any thread.</summary>
    public Action<string?>? LoginWaits { get; set; }

    // The forwarding handlers belong to the connection, not to one shell: the first shell registers them, and a
    // Duplicate copies these fields (PLAN.md 3.6, 3.10, 3.11).
    private bool _agentAnswered;
    private bool _x11Answered;
    private byte[]? _x11Cookie;

    public bool X11Forwarded { get; private set; }

    /// <summary>The jump host's saved-session name, <c>a → b</c> for a chain, or empty.</summary>
    public string JumpDisplay { get; private set; } = string.Empty;

    /// <summary>
    /// The same address with another host key is another machine only when it is also reached another way (jump host,
    /// proxy). Reached the same way, its key was replaced or several machines share the name.
    /// </summary>
    internal bool IsOnServerOf(Session other) =>
        User == other.User && Host == other.Host && Port == other.Port &&
        (HostKeyFingerprint == other.HostKeyFingerprint || (JumpDisplay == other.JumpDisplay && ProxyDisplay == other.ProxyDisplay));

    /// <summary>
    /// How long the last <see cref="MeasureRoundTrip"/> took, or how long the current one has waited if that is longer;
    /// null until a first answer. It covers the whole way, jump host and proxy included.
    /// </summary>
    public TimeSpan? RoundTrip => (_client ?? _jumpClient)?.RoundTrip;

    /// <summary>The fastest answer on this connection; null like <see cref="RoundTrip"/>.</summary>
    public TimeSpan? LowestRoundTrip => (_client ?? _jumpClient)?.LowestRoundTrip;

    /// <summary>The jump host's name when <see cref="RoundTrip"/> reaches only that far (an RDP tunnel), else empty.</summary>
    public string RoundTripTo => _client is null && _jumpClient is not null ? JumpDisplay : string.Empty;

    /// <summary>
    /// Asks the server for a reply, for <see cref="RoundTrip"/>, and returns at once. Sends nothing with keepalives
    /// off: such a connection is left to idle.
    /// </summary>
    public void MeasureRoundTrip()
    {
        if (_options.KeepAlive > TimeSpan.Zero)
        {
            (_client ?? _jumpClient)?.MeasureRoundTrip();
        }
    }

    /// <summary>Such as <c>socks5 host:1080</c>; empty without a proxy.</summary>
    public string ProxyDisplay => _options.Proxy?.Display ?? string.Empty;

    /// <summary><c>zlib@openssh.com</c> or <c>none</c>.</summary>
    public string CompressionAlgorithm { get; private set; } = string.Empty;

    private ConnectOptions _options = new();

    public static string DisplayHost(string host, int port) => port == 22 ? $"{host}:{port}" : $"[{host}]:{port}";

    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5); // Windows retries a refused connect, which took over 3 s on a busy laptop

    /// <summary>How <see cref="ProbeAsync"/>'s answer begins when nobody answered in time.</summary>
    internal const string TimedOutConnecting = "timed out connecting to ";

    /// <summary>
    /// One plain TCP connect to any of the host's addresses, closed at once. Null when the port answers or the check
    /// was cancelled, otherwise the error text; network errors never throw.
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

        // More than one colon without brackets can only be a bare IPv6 address, as in ssh(1).
        if (host.Contains(':', StringComparison.Ordinal) &&
            !(System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? address) &&
              address.AddressFamily == AddressFamily.InterNetworkV6))
        {
            throw new SshConnectException("target must be user@host[:port]");
        }

        // These would change the meaning of a known_hosts line (a list, a pattern, a comment or a second field).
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
        FailedHere = false;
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

        // The jump host comes first (PLAN.md 3.9): its own connection, host-key check and login, through the proxy if
        // any. The target is then dialled through it and checked under its own name.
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
            // The connect can time out between login and shell: the half-open connection must go too.
            cancellationToken.ThrowIfCancellationRequested();

            // Off the UI thread: a remote forward waits for the server's answer.
            await Task.Run(() => StartForwards(client, _options.Forwards), cancellationToken).ConfigureAwait(false);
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
            // "Allow for this connection" was given before there was one (a login script's signature).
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
    /// A shared shell is watched as soon as it opens: it may exit before its tab reads it, and that must still count as
    /// an exit, not a loss.
    /// </summary>
    private void WatchShell(ShellStream? shell)
    {
        if (shell is null)
        {
            return; // no shell: the client says what became of the connection
        }

        shell.ErrorOccurred += (_, e) => _lastError = DescribeLoss(e.Exception);
        // Raised only when the server closes the channel, never for a broken connection: it tells an exit from a loss.
        shell.Closed += (_, _) => _shellExited.Set();
        if (!shell.CanWrite && _client is { IsConnected: true })
        {
            _shellExited.Set(); // it was closed before this listened
        }
    }

    private void StartShell(ShellStream? shell)
    {
        if (shell is not null)
        {
            // The reader paces the shell channel's window: a slow terminal slows only its own shell, not the
            // connection's other channels.
            _ = Task.Factory.StartNew(() => ReadLoop(shell), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _writeLoop = Task.Run(() => WriteLoopAsync(shell), CancellationToken.None);
        }

        _monitor = new CancellationTokenSource();
        _ = MonitorConnectionAsync(_monitor.Token);
        _ = AskForForwardsAgainAsync(_client, _monitor.Token);
    }

    /// <summary>Null before the shell starts. For tests, which wait for it to end after a close.</summary>
    internal Task? WriteLoop => _writeLoop;

    /// <summary>The command that serves the files (PLAN.md 7.1): the one the session connected with, or the one saved since.</summary>
    internal string FilesCommand { get; set; } = string.Empty;

    /// <summary>How long a close waits for a server that has stopped taking anything.</summary>
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    /// <summary>False also for a client closed meanwhile, whose IsConnected throws.</summary>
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

    /// <summary>Closes a client that failed to open.</summary>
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

    /// <summary>Called when the last session leaves the connection.</summary>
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

    /// <summary>Queues bytes for the server and returns at once: a large paste or a slow server must not block the UI thread.</summary>
    public bool Write(ReadOnlySpan<byte> data)
    {
        if (_shell is null || data.IsEmpty)
        {
            return false;
        }

        return Write(data.ToArray(), takeOwnership: true);
    }

    /// <summary><paramref name="takeOwnership"/> saves a copy: the caller must not change the array afterwards.</summary>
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
    /// Reading is what frees ShellStream's memory; its DataReceived event does not. Read returns 0 once the channel or
    /// the connection is gone and the buffer is empty.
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
                    // If the terminal fails, end the tab visibly instead of leaving it "connected" with no reader. This
                    // is not a network loss: no reconnect.
                    _handlerFailed = true;
                    FailedHere = true;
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
                return; // its channel is closed: the reader reports the end after the last output, or that the connection goes on
            }

            // If the receiver saw the connection end, its reason is the one to give, and it comes a moment later.
            _ = SpinWait.SpinUntil(() => _lastError is not null || !shell.CanWrite, TimeSpan.FromMilliseconds(200));

            // A send that waits for the server's window fails before the channel or the client reports the end.
            if (!shell.CanWrite || _client is not { IsConnected: true, EndedWith: null })
            {
                return; // the reader or the monitor reports it after the last output, as an exit or a loss
            }

            // Nothing can be sent any more: end the session and say why, instead of ignoring keys.
            _writerFailed = true;
            string? closed = ServerClosed(ex);
            if (closed is null)
            {
                FailedHere = true;
            }

            _lastError ??= closed ?? $"cannot send to the server: {OneLine(ex.Message)}";
            RaiseClosed(_lastError);
        }
    }

    /// <summary>
    /// Takes the new size at once. The writer tells the server, in order with the keys around it, so a stalled
    /// connection never holds the window up.
    /// </summary>
    public void Resize(uint columns, uint rows)
    {
        Columns = Math.Max(columns, 1);
        Rows = Math.Max(rows, 1);
        if (Interlocked.Exchange(ref _sizePending, 1) == 0)
        {
            // An empty item makes the writer send the latest size before the next one; a burst of resizes queues only
            // one.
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

        // From here the newest tab still open is asked about signatures.
        _shared?.RemoveAsker(_agentSignQuestion);
        // A Duplicate can keep the connection alive: clear all that points at this tab, or the closed tab stays in
        // memory. RaiseClosed says nothing once _disposing is set, so clearing Closed loses no message.
        _agentSignQuestion = null;
        ShellStarting = null;
        Closed = null;
        ShellEndedAtOnce = null;
        IsOnScreen = () => false;
        LoginWaits = null;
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

        // Closing can wait on a timeout or a dead socket: never on the UI thread, and not for ever, since a write stuck
        // in Socket.Send can hold a ShellStream lock. Process exit finishes an abandoned one.
        Task cleanup = Task.Run(() =>
        {
            Task ending = Task.Run(() =>
            {
                // This tab's forwards stop before the shared connection is released, all at once and before the shell:
                // a reconnect needs their ports, and on a dead line each close waits for the server.
                List<ForwardedPort> ports;
                lock (_forwardsGate)
                {
                    ports = [.. _forwardRuntimes.SelectMany(runtime => runtime.Ports)];
                    _forwardRuntimes.Clear();
                }

                StopPorts(client, ports);
                _ = Task.WaitAny([_takingForwards], CloseWait); // it stops what it started

                try
                {
                    shell?.Dispose();
                }
                catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
                {
                    // Shutdown best effort: the connection is going away anyway.
                }
            });

            // A server that takes nothing more holds these for ever: closing the connection ends them.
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
            // Longer than the wait inside it: closing the connection frees the ports a reconnect needs.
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

    /// <summary>Encrypts a secret for the tab to keep (PLAN.md 7); null for none.</summary>
    private static ProtectedSecret? Protect(string? secret) =>
        string.IsNullOrEmpty(secret) ? null : new ProtectedSecret(secret);

    /// <summary>A Duplicate's own copy: closing one tab must not empty another's.</summary>
    private static ProtectedSecret? CopyOf(ProtectedSecret? secret) =>
        secret is null ? null : new ProtectedSecret(secret.Reveal());

    /// <summary>
    /// Notices a killed server or a lost socket while no data flows: ShellStream then disposes itself without raising
    /// Closed.
    /// </summary>
    private async Task MonitorConnectionAsync(CancellationToken token)
    {
        long? received = null;
        bool told = false;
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

                bool gone;
                try
                {
                    GiveUpWhenSilent(client, ref received);
                    gone = !client.IsConnected &&
                        !(_shellFailedAtOnce && _shellExited.IsSet && HasShell) && // the reader ends that one
                        !(_shell is { DataAvailable: true } || _delivering); // the last output comes first, for the log and the modes it leaves (PLAN.md 5, 6)
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is not (OutOfMemoryException or OperationCanceledException))
                {
                    if (!told)
                    {
                        told = true;
                        _ = Faults.Report(ex);
                    }

                    continue; // nobody else would see a dead connection
                }

                if (gone)
                {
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

    /// <summary>How long an answer has been due with nothing from the server; any byte sets it back to zero.</summary>
    public TimeSpan NoAnswerFor => _silentLooks * MonitorEvery;

    /// <summary>
    /// Ends a connection whose server died behind a jump host or a proxy that keeps the line up: for three keepalives
    /// an answer was due and nothing came (PLAN.md 3.7). The tab asks for the answers (<see cref="MeasureRoundTrip"/>).
    /// Counted in the monitor's looks: the clock runs on while the PC sleeps. The first tab to see it ends it for all.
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

        // After an exit the server drops TCP at once, and SSH.NET reports the channel's close on another thread: wait a
        // moment before calling it a loss. Never called on the UI thread.
        ConnectionLost = _handlerFailed
            ? false
            : _writerFailed
                ? _client is not { IsConnected: true }
                : _shell is null || !_shellExited.Wait(TimeSpan.FromMilliseconds(500));
        Closed?.Invoke(reason);
    }

    /// <summary>
    /// SSH.NET's texts, since it has no error codes for these, for a proxy that refuses the user or the target, or
    /// cannot do what is asked. Trying again does not help; after any other answer it may (PLAN.md 3.8).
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
