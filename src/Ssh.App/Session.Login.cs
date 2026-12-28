using System.Globalization;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;

namespace Ssh.App;

// The connection to one server up to the end of its login: the keys, the agent,
// the password, the prompts and Kerberos, and SSH.NET's login methods as this app uses them.
public sealed partial class Session
{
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
            ConnectFailure failure = ConnectFailure.Other;
            string message = cancelled
                ? "login cancelled"
                : expired
                    ? "the password has expired · the server wants a new one · change it there first"
                    : ex is SshAuthenticationException && auth.Kind != AuthKind.Kerberos
                        ? DescribeRefusedLogin(taken, passwordSent, out failure)
                        : DescribeConnectError(ex, auth, host, port, proxy, out failure);
            // After a refused key the server lists the methods that can still
            // succeed; ssh(1) goes on to ask for a password when one is there.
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

        // The prompt is keyboard-interactive's; the password method has none.
        string? AnswerPassword(int attempt, string? prompt)
        {
            ForgetRefusedKey();
            passwordTried = true;
            auth.WhySavedPassword = WhySavedPassword();

            // One that nobody was asked for answers once, and once more when the server took it by
            // keyboard-interactive and then wants it by the password method too.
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
                loginCancelled = false; // set by a question that ended because the server had gone on to this one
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

        // What the server said no to, which is not always what the login began with.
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
                // What to do about it, and a password only when the server takes one. After a key file the login
                // goes on to that: the dialog by asking for it, a tab by the password method alone.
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

    /// <summary>The methods the server takes, when the login has none of them; null for any other failure.</summary>
    private static string[]? MethodsTaken(Exception ex) =>
        ex is SshAuthenticationException && NoMethodPattern().Match(ex.Message) is { Success: true } match
            ? match.Groups["methods"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;

    [GeneratedRegex(@"^No (?:suitable authentication method found.*?\((?<methods>.*)\)|authentication methods defined)", RegexOptions.Singleline)]
    private static partial Regex NoMethodPattern();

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
