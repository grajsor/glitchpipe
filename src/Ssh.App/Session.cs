using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

public enum AuthKind
{
    Key,
    Password,
}

/// <summary>What the user typed into the connect row.</summary>
public sealed class AuthRequest
{
    public AuthKind Kind { get; init; }

    public string KeyPath { get; init; } = string.Empty;

    public string? Passphrase { get; set; }

    public string? Password { get; set; }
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

    public bool Accept { get; set; }
}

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
}

/// <summary>
/// One SSH connection and interactive shell, with no UI dependency. The
/// allow-list is applied, the host key is checked against
/// <c>known_hosts</c>, and raw shell bytes are raised through
/// <see cref="DataReceived"/>.
/// </summary>
public sealed partial class Session : IAsyncDisposable
{
    private const string TerminalName = "xterm-256color";
    private const int ShellBufferSize = 64 * 1024;

    /// <summary>
    /// Bytes ShellStream may hold unread before SSH.NET's receive thread is
    /// paused. SSH.NET adjusts the channel window on receipt whatever the
    /// reader does, so pausing that thread (and with it TCP) is the only
    /// backpressure there is.
    /// </summary>
    private const int MaxUnreadBytes = 1024 * 1024;

    private static readonly System.Buffers.SearchValues<char> NotInHost =
        System.Buffers.SearchValues.Create(" \t,*?!#|[]\"'\\/@");
    private const uint CellPixelWidth = 8;
    private const uint CellPixelHeight = 17;

    private readonly Lock _gate = new();
    private SshClient? _client;
    private ShellStream? _shell;
    private PrivateKeyFile? _keyFile;
    private bool _disposing;
    private bool _disposed;
    private string? _hostKeyReject;
    private string? _lastError;
    private CancellationTokenSource? _monitor;
    private int _closedRaised;
    private readonly System.Threading.Channels.Channel<byte[]> _outgoing =
        System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });

    /// <summary>
    /// Raised on the session's reader thread, in order. A slow handler slows
    /// the remote down instead of buffering without limit.
    /// </summary>
    public event Action<byte[]>? DataReceived;

    public event Action<string>? Closed;

    public string Host { get; private set; } = string.Empty;

    public int Port { get; private set; } = 22;

    public string User { get; private set; } = string.Empty;

    public uint Columns { get; private set; } = 120;

    public uint Rows { get; private set; } = 40;

    public bool IsConnected
    {
        get
        {
            ShellStream? shell = _shell;
            SshClient? client = _client;
            return shell is not null && client is { IsConnected: true };
        }
    }

    public string KeyExchangeAlgorithm { get; private set; } = string.Empty;

    public string CipherAlgorithm { get; private set; } = string.Empty;

    public string MacAlgorithm { get; private set; } = string.Empty;

    public string HostKeyAlgorithm { get; private set; } = string.Empty;

    public string HostKeyFingerprint { get; private set; } = string.Empty;

    public string ServerVersion { get; private set; } = string.Empty;

    /// <summary>True when the server accepted <c>COLORTERM=truecolor</c>.</summary>
    public bool ColorTermAdvertised { get; private set; }

    /// <summary>Display form used in messages: <c>host:22</c> or <c>[host]:2222</c>.</summary>
    public static string DisplayHost(string host, int port) => port == 22 ? $"{host}:{port}" : $"[{host}]:{port}";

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

    public async Task ConnectAsync(
        string target,
        AuthRequest auth,
        uint columns,
        uint rows,
        string knownHostsPath,
        Func<HostKeyQuestion, bool> askHostKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(askHostKey);
        ObjectDisposedException.ThrowIf(_disposed, this);

        (string user, string host, int port) = ParseTarget(target);
        Columns = Math.Max(columns, 1);
        Rows = Math.Max(rows, 1);
        _hostKeyReject = null;
        _lastError = null;
        ColorTermAdvertised = false;

        PrivateKeyFile? keyFile = null;
        var methods = new List<AuthenticationMethod>();
        if (auth.Kind == AuthKind.Key)
        {
            string keyPath = ExpandPath(auth.KeyPath);
            if (keyPath.Length == 0)
            {
                throw new SshConnectException("no key file selected");
            }

            try
            {
                keyFile = new PrivateKeyFile(keyPath, auth.Passphrase);
            }
            catch (SshPassPhraseNullOrEmptyException ex)
            {
                throw new SshConnectException("key is encrypted — enter passphrase", ex);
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
                string message = ex is SshException && ex.Message.Contains("random check bytes", StringComparison.OrdinalIgnoreCase)
                    ? "wrong passphrase for the key"
                    : OneLine(ex.Message);
                throw new SshConnectException(message, ex);
            }

            methods.Add(new PrivateKeyAuthenticationMethod(user, keyFile));
        }
        else
        {
            if (string.IsNullOrEmpty(auth.Password))
            {
                throw new SshConnectException("no password entered");
            }

            var password = new PasswordAuthenticationMethod(user, auth.Password);
            var keyboard = new KeyboardInteractiveAuthenticationMethod(user);
            keyboard.AuthenticationPrompt += (_, e) =>
            {
                foreach (AuthenticationPrompt prompt in e.Prompts)
                {
                    prompt.Response = prompt.IsEchoed ? string.Empty : auth.Password;
                }
            };
            methods.Add(password);
            methods.Add(keyboard);
        }

        string knownHosts = ExpandPath(knownHostsPath);
        if (knownHosts.Length == 0)
        {
            knownHosts = DefaultKnownHostsPath;
        }

        var connectionInfo = new ConnectionInfo(host, port, user, [.. methods])
        {
            Timeout = TimeSpan.FromSeconds(10),
            ChannelCloseTimeout = TimeSpan.FromSeconds(5),
        };
        AllowList.Apply(connectionInfo);
        PreferKnownHostKeyTypes(connectionInfo, host, port, knownHosts);

        var client = new SshClient(connectionInfo)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        };
        client.HostKeyReceived += (_, e) => VerifyHostKey(e, host, port, knownHosts, askHostKey);
        client.ErrorOccurred += (_, e) => _lastError = OneLine(e.Exception.Message);

        try
        {
            await Task.Run(client.Connect, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            string message = DescribeConnectError(ex, auth, host, port);
            keyFile?.Dispose();
            client.Dispose();
            throw new SshConnectException(message, ex);
        }

        ShellStream shell;
        try
        {
            shell = OpenShell(client);
        }
        catch (Exception ex)
        {
            string message = DescribeConnectError(ex, auth, host, port);
            keyFile?.Dispose();
            client.Dispose();
            throw new SshConnectException(message, ex);
        }

        _keyFile = keyFile;
        _client = client;
        _shell = shell;
        Host = host;
        Port = port;
        User = user;
        KeyExchangeAlgorithm = connectionInfo.CurrentKeyExchangeAlgorithm ?? string.Empty;
        CipherAlgorithm = connectionInfo.CurrentClientEncryption ?? string.Empty;
        MacAlgorithm = connectionInfo.CurrentClientHmacAlgorithm ?? string.Empty;
        HostKeyAlgorithm = connectionInfo.CurrentHostKeyAlgorithm ?? string.Empty;
        ServerVersion = connectionInfo.ServerVersion ?? string.Empty;

        // Runs on SSH.NET's receive thread after the bytes were buffered: while
        // the reader is behind, hold that thread so TCP pushes back on the server.
        shell.DataReceived += (_, _) =>
        {
            while (shell.Length > MaxUnreadBytes && !_disposing)
            {
                Thread.Sleep(5);
            }
        };
        shell.ErrorOccurred += (_, e) => _lastError = OneLine(e.Exception.Message);

        _ = Task.Factory.StartNew(() => ReadLoop(shell), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = Task.Run(() => WriteLoopAsync(shell), CancellationToken.None);

        _monitor = new CancellationTokenSource();
        _ = MonitorConnectionAsync(_monitor.Token);
    }

    /// <summary>
    /// Queues bytes for the remote. Never blocks: a large paste or a full
    /// remote window must not stall the caller (the UI thread).
    /// </summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (_shell is not null && !data.IsEmpty)
        {
            _ = _outgoing.Writer.TryWrite(data.ToArray());
        }
    }

    /// <summary>
    /// Drains ShellStream. ShellStream keeps every received byte until Read is
    /// called, so reading (not its DataReceived event) is what frees memory.
    /// Read returns 0 once the channel or session is gone and the buffer is empty.
    /// </summary>
    private void ReadLoop(ShellStream shell)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            int count;
            while ((count = shell.Read(buffer, 0, buffer.Length)) > 0)
            {
                DataReceived?.Invoke(buffer.AsSpan(0, count).ToArray());
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or SshException or IOException or SocketException)
        {
            _lastError ??= OneLine(ex.Message);
        }

        RaiseClosed(_lastError is { Length: > 0 } error ? error : "connection closed");
    }

    private async Task WriteLoopAsync(ShellStream shell)
    {
        try
        {
            await foreach (byte[] data in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                shell.Write(data, 0, data.Length);
                // Write only fills ShellStream's buffer; Flush sends it.
                shell.Flush();
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or SshException or IOException or SocketException)
        {
            // Input can no longer reach the remote: the session is over even if
            // reads still work. Say why instead of ignoring keystrokes.
            _lastError ??= $"cannot send to the server: {OneLine(ex.Message)}";
            RaiseClosed(_lastError);
        }
    }

    public void Resize(uint columns, uint rows)
    {
        Columns = Math.Max(columns, 1);
        Rows = Math.Max(rows, 1);

        try
        {
            _shell?.ChangeWindowSize(Columns, Rows, Columns * CellPixelWidth, Rows * CellPixelHeight);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or SshException or IOException or SocketException)
        {
            // The terminal may resize one last time while the session closes.
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _disposing = true;
        _monitor?.Cancel();
        _ = _outgoing.Writer.TryComplete();

        ShellStream? shell;
        SshClient? client;
        PrivateKeyFile? keyFile;
        lock (_gate)
        {
            shell = _shell;
            client = _client;
            keyFile = _keyFile;
            _shell = null;
            _client = null;
            _keyFile = null;
        }

        try
        {
            shell?.Dispose();
        }
        catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
        {
            // Shutdown best effort: the connection is going away anyway.
        }

        try
        {
            client?.Dispose();
        }
        catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
        {
            // Shutdown best effort.
        }

        _monitor?.Dispose();
        _monitor = null;
        keyFile?.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// ShellStream disposes itself when the session drops but does not raise
    /// Closed; poll the client so a killed server or lost socket reaches the
    /// UI even when no data was flowing.
    /// </summary>
    private async Task MonitorConnectionAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                SshClient? client = _client;
                if (client is null)
                {
                    return;
                }

                if (!client.IsConnected)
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

        KnownHosts hosts = new(knownHostsPath);
        KnownHostsResult result;
        try
        {
            result = hosts.Check(host, port, keyType, e.HostKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            e.CanTrust = false;
            _hostKeyReject = $"cannot read known_hosts: {OneLine(ex.Message)}";
            return;
        }

        string friendly = FriendlyKeyType(keyType);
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

        Closed?.Invoke(reason);
    }

    /// <summary>
    /// What ssh(1) does: when known_hosts already holds keys for this host,
    /// ask for those types first, so a server that still has them presents one
    /// we can verify instead of a new type that could only be trusted blindly.
    /// </summary>
    private static void PreferKnownHostKeyTypes(ConnectionInfo info, string host, int port, string knownHostsPath)
    {
        IReadOnlySet<string> known = KnownTypesOrEmpty(new KnownHosts(knownHostsPath), host, port);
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

    private static IReadOnlySet<string> KnownTypesOrEmpty(KnownHosts hosts, string host, int port)
    {
        try
        {
            return hosts.KnownTypes(host, port);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>();
        }
    }

    private static string FriendlyKeyType(string keyType) => keyType switch
    {
        "ssh-ed25519" => "ED25519",
        var t when t.StartsWith("ecdsa-", StringComparison.Ordinal) => "ECDSA",
        "ssh-rsa" or "rsa-sha2-256" or "rsa-sha2-512" => "RSA",
        _ => keyType.ToUpperInvariant(),
    };

    private string DescribeConnectError(Exception ex, AuthRequest auth, string host, int port)
    {
        if (_hostKeyReject is { Length: > 0 } hostKeyReject)
        {
            return hostKeyReject;
        }

        switch (ex)
        {
            case SshConnectException connect:
                return connect.Message;

            case SshPassPhraseNullOrEmptyException:
                return "key is encrypted — enter passphrase";

            case SshAuthenticationException:
                return auth.Kind == AuthKind.Password
                    ? "authentication failed: the server refused the password"
                    : auth.KeyPath.Length > 0
                        ? $"authentication failed: the server refused the key {OneLine(auth.KeyPath)}"
                        : "authentication failed: the server refused the key";

            case SshOperationTimeoutException:
                return $"timed out connecting to {DisplayHost(host, port)} after 10 s";

            case SocketException socket:
                return DescribeSocket(socket, host, port);

            case SshConnectionException connection when connection.InnerException is SocketException socket:
                return DescribeSocket(socket, host, port);

            case SshConnectionException connection:
                return DescribeConnection(connection, auth);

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

    private static string DescribeConnection(SshConnectionException ex, AuthRequest auth)
    {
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
            string offers = string.Join(',', match.Groups["offers"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(name => !name.StartsWith("ext-info-", StringComparison.Ordinal) &&
                               !name.StartsWith("kex-strict-", StringComparison.Ordinal)));
            return $"no common {kind}: server offers only {offers}";
        }

        if (message.Contains("No suitable authentication method", StringComparison.OrdinalIgnoreCase))
        {
            return auth.Kind == AuthKind.Password
                ? "the server does not offer password authentication"
                : "the server does not offer key authentication";
        }

        if (message.Contains("Host key validation failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Host key received", StringComparison.OrdinalIgnoreCase))
        {
            return "host key was not trusted";
        }

        return message;
    }

    private static string DescribeSocket(SocketException ex, string host, int port) => ex.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData => $"cannot resolve {host}",
        SocketError.ConnectionRefused => $"connection refused by {DisplayHost(host, port)}",
        SocketError.TimedOut => $"timed out connecting to {DisplayHost(host, port)}",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => $"network unreachable for {DisplayHost(host, port)}",
        _ => $"network error for {DisplayHost(host, port)}: {ex.SocketErrorCode}",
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

        return text.Length == 0 ? "connection failed" : text;
    }

    [GeneratedRegex(@"^No matching (?<kind>[a-zA-Z ]+?) algorithm \(server offers (?<offers>[^)]*)\)$")]
    private static partial Regex NegotiationPattern();

    private ShellStream OpenShell(SshClient client)
    {
        IDictionary<TerminalModes, uint> modes = new Dictionary<TerminalModes, uint>
        {
            [TerminalModes.IUTF8] = 1,
            [TerminalModes.VERASE] = 0x7F,
        };

        try
        {
            return OpenShellWithEnvironment(client, modes);
        }
        catch (MissingMemberException)
        {
            // SSH.NET 2026.0.1 has no public way to send an `env` channel
            // request. If the pinned internals ever move, fall back to the
            // public path: the shell still opens, only COLORTERM is missing.
            ColorTermAdvertised = false;
            return client.CreateShellStream(
                TerminalName,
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
    /// channel through the pinned internals: open, pty, env, shell.
    /// </summary>
    private ShellStream OpenShellWithEnvironment(SshClient client, IDictionary<TerminalModes, uint> modes)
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
        try
        {
            FieldInfo? channelField = typeof(ShellStream).GetField(
                "_channel",
                BindingFlags.Instance | BindingFlags.NonPublic);
            object? channel = channelField?.GetValue(shell);
            if (channel is null)
            {
                throw new MissingMemberException(typeof(ShellStream).FullName, "_channel");
            }

            Type channelType = channel.GetType();
            _ = InvokeChannel(channelType, channel, "Open");

            bool pseudoTerminal = (bool)InvokeChannel(
                channelType,
                channel,
                "SendPseudoTerminalRequest",
                TerminalName,
                Columns,
                Rows,
                Columns * CellPixelWidth,
                Rows * CellPixelHeight,
                modes)!;
            if (!pseudoTerminal)
            {
                throw new SshException(
                    "The pseudo-terminal request was not accepted by the server. Consult the server log for more information.");
            }

            object? environment = InvokeChannel(
                channelType,
                channel,
                "SendEnvironmentVariableRequest",
                "COLORTERM",
                "truecolor");
            ColorTermAdvertised = environment is true;

            bool started = (bool)InvokeChannel(channelType, channel, "SendShellRequest")!;
            if (!started)
            {
                throw new SshException(
                    "The request to start a shell was not accepted by the server. Consult the server log for more information.");
            }

            return shell;
        }
        catch
        {
            shell.Dispose();
            throw;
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
}
