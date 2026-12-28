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

        var keyFiles = new List<PrivateKeyFile>();
        var methods = new List<AuthenticationMethod>();
        IGssapiContext? kerberos = null;
        bool loginCancelled = false;
        bool passwordTried = false; // a password was sent or asked for
        bool passwordTyped = false; // the last one sent, by the user
        bool passwordInKeyboard = false; // it answered a keyboard-interactive prompt
        string? stepAsked = null; // what the server asked besides the password
        bool askedAgain = false; // a refused keyboard-interactive request was sent again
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
                // The key is encrypted. As ssh(1), sign with the agent's unlocked copy if it has one; only then is no
                // passphrase asked. Other agent keys are not offered.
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
            // The agent's pipe is I/O, so read it off the UI thread.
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
            // After the key, only a password may be tried before the key is accepted.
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
            RetryAttempts = 1, // a refused channel is not asked for again
        };
        AllowList.Apply(connectionInfo, _options.Compression, older);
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
                bannerLines -= ShowServerText(e.BannerMessage, bannerLines);
            }
        };

        // Unlike Connect(), ConnectAsync lets a cancel close the socket while connecting, during key exchange and
        // during login. The place at the server is held until the connect really ends (PLAN.md 3.6).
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
                    // The connect may still succeed after the cancel, so dispose again, or the socket (and a tunnel)
                    // stays open.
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
            // The password is asked on another thread, and a lost connection also ends the question with null. Only a
            // null that the login received is a cancel.
            bool cancelled = ex is SshConnectException { Cancelled: true } || (loginCancelled && passwordMethod?.Cancelled == true);
            string[]? taken = MethodsTaken(ex);
            DisconnectReason? goodbye = (ex as SshConnectionException)?.DisconnectReason;

            // SSH_MSG_USERAUTH_PASSWD_CHANGEREQ, the only message of this number that can answer a password.
            bool expired = passwordSent && !passwordInKeyboard && ex is SshException &&
                ex.Message.StartsWith("Message type 60 is not valid", StringComparison.Ordinal);
            ConnectFailure failure = ConnectFailure.Other;
            string message = cancelled
                ? "login cancelled"
                : expired
                    ? "the password has expired · the server wants a new one · change it there first"
                    : ex is SshAuthenticationException && auth.Kind != AuthKind.Kerberos
                        ? DescribeRefusedLogin(taken, passwordSent, out failure)
                        : DescribeConnectError(ex, auth, host, port, proxy, out failure);
            // After a refused key the server lists the methods that may still work. ssh(1) then asks for a password.
            bool passwordAllowed = auth.Kind == AuthKind.Key && ex is SshAuthenticationException && !FirstStepAccepted() &&
                (keyMethod?.AllowedAuthentications ?? taken) is { } allowed &&
                allowed.Any(method => method is "password" or "keyboard-interactive");
            DisposeKeys(keyFiles);
            DisposeQuietly(client);
            throw new SshConnectException(message, ex)
            {
                Failure = failure,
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

        (kerberos as IDisposable)?.Dispose();
        auth.ForgetSecrets();
        // The login closures keep this local for as long as the connection lives, so clear it.
        string? accepted = lastPassword;
        lastPassword = null;

        return (client, connectionInfo, keyFiles, passphraseUsed, accepted);

        // In a key login the server may have accepted the password that was the fallback.
        bool FirstStepAccepted() => keyMethod?.KeyAccepted == true || passwordMethod?.Accepted == true || keyboardMethod?.Accepted == true;

        // Agent forwarding keeps an accepted key, but not one that signed for a failed login.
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

        // The server took the last password as one step and wants another.
        bool PasswordTaken() => passwordInKeyboard ? keyboardMethod?.Accepted == true : passwordMethod?.Accepted == true;

        string Refused(bool passwordSent) => (passwordSent, stepAsked) switch
        {
            (true, null) => "the password",
            (true, _) => $"the password or {stepAsked}",
            (false, null) => "keyboard-interactive",
            _ => stepAsked,
        };

        // Say who asks, as ssh(1) does, or the server's words could pass for the app's or another host's.
        string AsServer(string text) => text.Insert(text.LastIndexOf('\n') + 1, $"({user}@{host}) ");

        RepeatedKeyboardInteractiveAuthenticationMethod MakeKeyboardInteractive()
        {
            // A prompt may name the host without its domain, or the user without theirs.
            string[] names = [user, user[(user.LastIndexOf('\\') + 1)..], host, host.Split('.')[0]];
            KeyboardInteractivePolicy? policy = null;
            bool answered = false;
            bool sayRefused = false;
            var keyboard = new RepeatedKeyboardInteractiveAuthenticationMethod(user, attempt =>
            {
                bool second = FirstStepAccepted();

                // A second step gets one request, but none if the server took the password and wants something else.
                // No request is sent once the password method has had its tries. A server that takes the password only
                // here answers once per request, so it gets as many requests as the password method has tries.
                if (attempt == 0
                    ? second ? passwordMethod is { Accepted: true, AllowedAuthentications: var next } && next?.Contains("keyboard-interactive") != true : passwordTried
                    : second || !answered || attempt >= PasswordTries())
                {
                    return false;
                }

                lastTried = keyboardMethod;
                answered = false;
                askedAgain = sayRefused = attempt > 0;

                // After an accepted step, every prompt goes to the terminal, never gets a stored secret, and nothing
                // typed is kept. The questions are read through the request, which DisposeAsync can clear, not held as
                // the tab's delegates.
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
                    // An exception here ends the login: nothing is sent and nothing more is asked.
                    string? answer;
                    try
                    {
                        answer = policy!.Answer(prompt);
                    }
                    catch (TimeoutException ex)
                    {
                        throw new SshConnectException($"authentication failed: no answer within {LoginPrompt.TimeoutSeconds} s", ex) { Failure = ConnectFailure.NoAnswer };
                    }

                    if (answer is null)
                    {
                        cancellationToken.ThrowIfCancellationRequested(); // the connect was cancelled, not the question
                        throw loginCancelled
                            ? new SshConnectException("login cancelled") { Cancelled = true }
                            : auth.AskKeyboardPrompt is null
                                ? new SshConnectException("keyboard-interactive needs an answer only the window can ask")
                                : new SshConnectException("authentication failed: keyboard-interactive was cancelled") { Failure = ConnectFailure.NoAnswer };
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

        // Only keyboard-interactive has a prompt.
        string? AnswerPassword(int attempt, string? prompt)
        {
            ForgetRefusedKey();
            passwordTried = true;
            auth.WhySavedPassword = WhySavedPassword();

            // A password nobody was asked for answers once. It answers again only if keyboard-interactive took it and
            // the password method now wants it.
            string? answer = null;
            if (lastPassword is not null)
            {
                answer = !passwordTyped && passwordInKeyboard && PasswordTaken() ? lastPassword : null;
            }
            else
            {
                bool saved = string.IsNullOrEmpty(auth.Password);
                answer = saved ? auth.SavedPassword?.Invoke() : auth.Password;
                if (!string.IsNullOrEmpty(answer))
                {
                    switch (auth.MaySendPassword is { } may ? may(HostKeyId) : true)
                    {
                        case null:
                            cancellationToken.ThrowIfCancellationRequested();
                            loginCancelled = true;
                            return null;
                        case false:
                            answer = null;
                            break;
                        default:
                            loginCancelled = false; // as below
                            if (saved)
                            {
                                auth.SavedPasswordSent?.Invoke();
                            }

                            break;
                    }
                }
            }

            if (string.IsNullOrEmpty(answer))
            {
                answer = prompt is not null && auth.AskPasswordPrompt is { } ask ? ask(prompt) : auth.AskPassword?.Invoke(attempt);
                if (answer is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    loginCancelled = true;
                    return null;
                }

                if (answer.Length > 0)
                {
                    NewHostKeys.Trust(HostKeyId);
                }

                passwordTyped = true;
                loginCancelled = false; // clears a cancel from a question the server had moved past
            }

            passwordInKeyboard = prompt is not null;
            lastPassword = answer;
            return answer;
        }

        // A server that never asked for the key has neither refused nor accepted it.
        string WhySavedPassword() => keyMethod switch
        {
            { KeyAccepted: true } => "the server also wants a password · using the saved one",
            { AllowedAuthentications: not null } => $"the server refused {OfferedKeys()} · using the saved password",
            _ => string.Empty,
        };

        string OfferedKeys() => auth.Kind == AuthKind.Agent
            ? "every key in the agent"
            : $"the {(auth.KeyPaths.Count == 1 ? "key" : "keys")} {string.Join(", ", auth.KeyPaths)}";

        string DescribeRefusedLogin(string[]? taken, bool passwordSent, out ConnectFailure failure)
        {
            string? accepted = keyMethod?.KeyAccepted == true ? (passwordMethod?.Accepted == true ? "the key and the password" : "the key")
                : passwordMethod?.Accepted == true ? "the password"
                : keyboardMethod?.Accepted == true ? (passwordInKeyboard ? "the password" : "the first step") : null;
            if (accepted is not null)
            {
                failure = ConnectFailure.StepRefused;
                string[] next = (lastTried ?? keyMethod)?.AllowedAuthentications ?? [];
                return next.Length == 0 || next.Any(name => methods.Any(method => method.Name == name))
                    ? $"authentication failed: the server accepted {accepted} and refused the next step"
                    : $"authentication failed: the server accepted {accepted} and also wants {Cut(OneLine(string.Join(", ", next)), MostRefusal)}";
            }

            if (taken is not null)
            {
                failure = ConnectFailure.NotOffered;
                string method = keyMethod is null ? "password" : "key";
                return $"{(noKey is null ? string.Empty : noKey + " · ")}the server does not offer {method} authentication" +
                    (taken.Length > 0 ? $" · it takes {Cut(OneLine(string.Join(", ", taken)), MostRefusal)}" : string.Empty) +
                    (noKey == NoDefaultKey && taken.Contains("publickey") ? " · to use your SSH agent's keys, set the session to agent" : string.Empty);
            }

            bool keyRefused = keyMethod is not null && (keyMethod.AllowedAuthentications is not null || !passwordSent);
            failure = passwordSent && stepAsked is null && !keyRefused ? ConnectFailure.PasswordRefused : ConnectFailure.Refused;
            string refused = Refused(passwordSent);
            string wayIn = string.Empty;
            if (keyRefused)
            {
                // Says how to fix it, and names a password only if the server takes one. After a key file the dialog
                // then asks for it, but a tab uses the password method only.
                string[] left = keyMethod?.AllowedAuthentications ?? [];
                bool takesPassword = left.Any(name => name is "password" or "keyboard-interactive");
                bool goesOn = auth.Kind != AuthKind.Agent && takesPassword && (auth.PasswordAfterKeyOnly || left.Contains("password"));
                wayIn = passwordSent || goesOn ? string.Empty
                    : " · add your public key to ~/.ssh/authorized_keys there" + (takesPassword ? ", or set the session to password" : string.Empty);
                refused = passwordSent ? $"{OfferedKeys()} and {refused}" : OfferedKeys();
            }

            return $"authentication failed: the server refused {refused}{wayIn}";
        }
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
