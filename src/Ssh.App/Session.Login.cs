using System.Globalization;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;

namespace Ssh.App;

// The connection to one server up to the end of its login.
public sealed partial class Session
{
    /// <summary>
    /// <paramref name="host"/> and <paramref name="port"/> say who the server is (for known_hosts, Kerberos and
    /// messages). <paramref name="connectHost"/> and <paramref name="connectPort"/> say where to dial, which may be a
    /// jump tunnel. <paramref name="older"/> is this server's own session's choice.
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
        // Each connection is traced before it is made, so failed ones count too. The acceptance tests count connections
        // here, not in the sshd log that other tests share. It names host and port, never connectHost and connectPort
        // (a jump host's tunnel).
        if (KeyTrace is { } tracePath)
        {
            KeyTraceFile.Append(
                tracePath,
                string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} ssh-connect {user}@{host}:{port}"));
        }

        // Agent forwarding lends only the key that logged in the target (PLAN.md 3.10). Forget an earlier hop's key;
        // the target connects last.
        AuthenticatedKeyBlob = null;

        // The login methods keep this request, which points at the tab. DisposeAsync makes it forget its questions.
        lock (_logins)
        {
            _logins.Add(auth);
        }

        var login = new ServerLogin(this, user, host, auth, cancellationToken);
        List<PrivateKeyFile> keyFiles = [];
        IGssapiContext? kerberos = null;
        string? passphraseUsed = null; // never in the login, which lives as long as the connection
        if (auth.Kind is AuthKind.Key or AuthKind.Agent)
        {
            (keyFiles, passphraseUsed) = await login.LoadKeysAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        else if (auth.Kind == AuthKind.Kerberos)
        {
            kerberos = auth.KerberosContext?.Invoke(host) ?? new SspiKerberosContext(host, auth.DelegateKerberos);
            login.OfferKerberos(kerberos);
        }
        else if (string.IsNullOrEmpty(auth.Password) && auth.AskPassword is null)
        {
            throw new SshConnectException("no password entered");
        }

        login.OfferPassword();

        ConnectionInfo connectionInfo = MakeConnectionInfo(login, user, connectHost, connectPort, proxy, proxyPassword, older);
        // known_hosts is read off the UI thread. A cancel here must dispose what was loaded.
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

        SshClient client = MakeClient(connectionInfo, login, host, port, knownHosts, askHostKey);

        // Unlike Connect(), ConnectAsync lets a cancel close the socket while connecting, during key exchange and
        // during login. The place at the server is held until the connect really ends (PLAN.md 3.6).
        Task connect = Task.Run(() => ConnectInTurnAsync(client, host, port, cancellationToken), CancellationToken.None);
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
                    // The connect may still succeed after the cancel, so dispose again, or the socket (and a tunnel)
                    // stays open.
                    _ = task.Exception;
                    DisposeQuietly(client);
                    auth.ForgetSecrets();
                    _ = login.TakePassword();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
        catch (Exception ex)
        {
            auth.ForgetSecrets();
            bool passwordSent = login.TakePassword() is not null;
            (kerberos as IDisposable)?.Dispose();
            SshConnectException failure = login.Failure(ex, passwordSent, port, proxy);
            DisposeKeys(keyFiles);
            DisposeQuietly(client);
            throw failure;
        }

        (kerberos as IDisposable)?.Dispose();
        auth.ForgetSecrets();
        return (client, connectionInfo, keyFiles, passphraseUsed, login.TakePassword());
    }

    private ConnectionInfo MakeConnectionInfo(
        ServerLogin login, string user, string connectHost, int connectPort, ProxySetting? proxy, string? proxyPassword, bool older)
    {
        var connectionInfo = new ConnectionInfo(
            connectHost,
            connectPort,
            user,
            proxy?.Kind ?? ProxyTypes.None,
            proxy?.Host,
            proxy?.Port ?? 0,
            proxy is { User.Length: > 0 } ? proxy.User : null,
            proxy is { User.Length: > 0 } ? proxyPassword : null,
            login.Methods)
        {
            Timeout = _options.Timeout,
            ChannelCloseTimeout = TimeSpan.FromSeconds(5),
            MaxSessions = 100,
            RetryAttempts = 1, // a refused channel is not asked for again
        };
        AllowList.Apply(connectionInfo, _options.Compression, older);
        return connectionInfo;
    }

    /// <summary>The client with its host-key check, its reason for a loss and its banner. It is not connected yet.</summary>
    private SshClient MakeClient(
        ConnectionInfo connectionInfo, ServerLogin login, string host, int port, string knownHosts, Func<HostKeyQuestion, bool> askHostKey)
    {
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
            // The line limit is shared by all banners.
            if (bannerLines > 0)
            {
                bannerLines -= login.ShowServerText(e.BannerMessage, bannerLines);
            }
        };
        return client;
    }

    private async Task ConnectInTurnAsync(SshClient client, string host, int port, CancellationToken cancellationToken)
    {
        using IDisposable place = await LoginTurns.TakeAsync(
            string.Create(CultureInfo.InvariantCulture, $"{host}:{port}"),
            _order,
            IsOnScreen,
            waits => LoginWaits?.Invoke(waits ? host : null),
            cancellationToken).ConfigureAwait(false);
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The methods the server takes when the login has none of them, otherwise null.</summary>
    private static string[]? MethodsTaken(Exception ex) =>
        ex is SshAuthenticationException && NoMethodPattern().Match(ex.Message) is { Success: true } match
            ? match.Groups["methods"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;

    [GeneratedRegex(@"^No (?:suitable authentication method found.*?\((?<methods>.*)\)|authentication methods defined)", RegexOptions.Singleline)]
    private static partial Regex NoMethodPattern();

    /// <summary>Records the public key that signed the login.</summary>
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

    /// <summary>Remembers a partial success: the key was accepted, and another step follows.</summary>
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
    /// Sends a request only when <paramref name="starts"/> allows it (0 is the first of a turn). A refused one is asked
    /// again while the server still takes the method.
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
    /// The step after a key login. It hides its method name until the key is accepted, so a server that takes only this
    /// method gets no try, and the login reports what the server does take.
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
