using System.Diagnostics.CodeAnalysis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Ssh.App;

public sealed partial class Session
{
    /// <summary>
    /// One login to one server: what it offers, what was asked and answered, and how a failure is told. The connection's
    /// login methods keep it alive, so it holds no passphrase, and its password only until <see cref="TakePassword"/>.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "The connection keeps the login methods for as long as it lives.")]
    private sealed class ServerLogin(Session session, string user, string host, AuthRequest auth, CancellationToken cancellationToken)
    {
        private readonly List<AuthenticationMethod> _methods = [];
        private bool _loginCancelled;
        private bool _passwordTried; // a password was sent or asked for
        private bool _passwordTyped; // the last one sent, by the user
        private bool _passwordInKeyboard; // it answered a keyboard-interactive prompt
        private string? _stepAsked; // what the server asked besides the password
        private bool _askedAgain; // a refused keyboard-interactive request was sent again
        private AuthenticationMethod? _lastTried;
        private string? _noKey; // why no default key is offered; the login goes on to the password
        private string? _lastPassword;
        private RecordingPrivateKeyAuthenticationMethod? _keyMethod;
        private PromptedPasswordAuthenticationMethod? _passwordMethod;
        private RepeatedKeyboardInteractiveAuthenticationMethod? _keyboardMethod;

        /// <summary>What the login offers, in the order it is tried.</summary>
        public AuthenticationMethod[] Methods => [.. _methods];

        /// <summary>Loads the key file, or finds the keys in the agent, and offers them. The caller disposes the keys.</summary>
        public async Task<(List<PrivateKeyFile> Keys, string? PassphraseUsed)> LoadKeysAsync()
        {
            var keyFiles = new List<PrivateKeyFile>();
            string? passphraseUsed = null;
            if (auth.Kind == AuthKind.Key)
            {
                try
                {
                    (List<PrivateKeyFile> loaded, string? passphrase) = await Task.Run(
                        () => string.IsNullOrWhiteSpace(auth.KeyPath) ? LoadDefaultKeys(auth) : LoadExplicitKey(auth),
                        cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    keyFiles.AddRange(loaded);
                    passphraseUsed = passphrase;
                    _keyMethod = new RecordingPrivateKeyAuthenticationMethod(
                        user,
                        keyFiles.Select(key => new RecordingKeySource(AllowList.OnlyAllowed(key), session)).ToArray());
                    _methods.Add(_keyMethod);
                }
                catch (SshConnectException ex) when (ex.PasswordAllowed && auth is { AskPassword: not null, PasswordAfterKeyOnly: false })
                {
                    _noKey = ex.Message;
                    if (_noKey != NoDefaultKey)
                    {
                        auth.ShowLoginText?.Invoke(_noKey);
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
                        _keyMethod = new RecordingPrivateKeyAuthenticationMethod(
                            user,
                            keyFiles.Select(key => new RecordingKeySource(AllowList.OnlyAllowed(key), session)).ToArray());
                        _methods.Add(_keyMethod);
                    }
                    else
                    {
                        auth.KeyPaths = [.. encrypted.Select(path => $"{DisplayKey(path)} (in the agent)")];
                        _keyMethod = new RecordingPrivateKeyAuthenticationMethod(user, new RecordingKeySource(agent, session));
                        _methods.Add(_keyMethod);
                    }
                }
            }
            else if (auth.Kind == AuthKind.Agent)
            {
                // The agent's pipe is I/O, so read it off the UI thread.
                IPrivateKeySource agent = await Task.Run(() => SshAgent.Keys(), cancellationToken).ConfigureAwait(false);
                _keyMethod = new RecordingPrivateKeyAuthenticationMethod(user, new RecordingKeySource(agent, session));
                _methods.Add(_keyMethod);
            }

            return (keyFiles, passphraseUsed);
        }

        public void OfferKerberos(IGssapiContext kerberos) => _methods.Add(new GssapiWithMicAuthenticationMethod(user, kerberos));

        /// <summary>Offers the password, or what may follow an accepted key. Call it after the keys are loaded.</summary>
        public void OfferPassword()
        {
            if (auth.Kind == AuthKind.Password || _noKey is not null)
            {
                _methods.Add(MakePasswordMethod());
                _methods.Add(MakeKeyboardInteractive());
            }
            else if (_keyMethod is not null)
            {
                // After the key, only a password may be tried before the key is accepted.
                _methods.Add(new SecondStepAuthenticationMethod(MakeKeyboardInteractive(), FirstStepAccepted));
                if (auth.AskPassword is not null)
                {
                    _methods.Add(auth.Kind == AuthKind.Agent || auth.PasswordAfterKeyOnly
                        ? new SecondStepAuthenticationMethod(MakePasswordMethod(), FirstStepAccepted)
                        : MakePasswordMethod());
                }
            }
        }

        /// <summary>
        /// The last password sent, which is then forgotten: the connection's login methods keep this object for as long as
        /// the connection lives.
        /// </summary>
        public string? TakePassword()
        {
            string? password = _lastPassword;
            _lastPassword = null;
            return password;
        }

        /// <summary>The error that tells why the login failed.</summary>
        public SshConnectException Failure(Exception ex, bool passwordSent, int port, ProxySetting? proxy)
        {
            // The password is asked on another thread, and a lost connection also ends the question with null. Only a
            // null that the login received is a cancel.
            bool cancelled = ex is SshConnectException { Cancelled: true } || (_loginCancelled && _passwordMethod?.Cancelled == true);
            string[]? taken = MethodsTaken(ex);
            DisconnectReason? goodbye = (ex as SshConnectionException)?.DisconnectReason;

            // SSH_MSG_USERAUTH_PASSWD_CHANGEREQ, the only message of this number that can answer a password.
            bool expired = passwordSent && !_passwordInKeyboard && ex is SshException &&
                ex.Message.StartsWith("Message type 60 is not valid", StringComparison.Ordinal);
            ConnectFailure failure = ConnectFailure.Other;
            string message = cancelled
                ? "login cancelled"
                : expired
                    ? "the password has expired · the server wants a new one · change it there first"
                    : ex is SshAuthenticationException && auth.Kind != AuthKind.Kerberos
                        ? DescribeRefusedLogin(taken, passwordSent, out failure)
                        : session.DescribeConnectError(ex, auth, host, port, proxy, out failure);
            // After a refused key the server lists the methods that may still work. ssh(1) then asks for a password.
            bool passwordAllowed = auth.Kind == AuthKind.Key && ex is SshAuthenticationException && !FirstStepAccepted() &&
                (_keyMethod?.AllowedAuthentications ?? taken) is { } allowed &&
                allowed.Any(method => method is "password" or "keyboard-interactive");
            return new SshConnectException(message, ex)
            {
                Failure = failure,
                Cancelled = cancelled,
                PasswordAllowed = passwordAllowed,
                LoginFailed = true,
                PasswordNotRefused = PasswordTaken() || expired || (ex is SshConnectException && !_askedAgain) ||
                    goodbye is DisconnectReason.TooManyConnections or DisconnectReason.ServiceNotAvailable,
                CutAfterKey = _keyMethod is { AllowedAuthentications: not null, KeyAccepted: false } && !_passwordTried &&
                    goodbye is DisconnectReason.ConnectionLost or DisconnectReason.None && ServerClosed(ex) is not null,
                Retryable = session.IsRetryable(ex),
                ChangedHostKey = session._changedHostKey,
                OlderWouldHelp = ex is SshConnectionException { ServerOffer: { } offer } &&
                    AllowList.MissingWithOlder(offer, session._options.Compression) is null,
            };
        }

        // In a key login the server may have accepted the password that was the fallback.
        private bool FirstStepAccepted() => _keyMethod?.KeyAccepted == true || _passwordMethod?.Accepted == true || _keyboardMethod?.Accepted == true;

        // Agent forwarding keeps an accepted key, but not one that signed for a failed login.
        private void ForgetRefusedKey()
        {
            if (_keyMethod?.KeyAccepted != true)
            {
                session.AuthenticatedKeyBlob = null;
            }
        }

        public int ShowServerText(string text, int maxLines)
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
        private bool PasswordTaken() => _passwordInKeyboard ? _keyboardMethod?.Accepted == true : _passwordMethod?.Accepted == true;

        private string Refused(bool passwordSent) => (passwordSent, _stepAsked) switch
        {
            (true, null) => "the password",
            (true, _) => $"the password or {_stepAsked}",
            (false, null) => "keyboard-interactive",
            _ => _stepAsked,
        };

        // Say who asks, as ssh(1) does, or the server's words could pass for the app's or another host's.
        private string AsServer(string text) => text.Insert(text.LastIndexOf('\n') + 1, $"({user}@{host}) ");

        private RepeatedKeyboardInteractiveAuthenticationMethod MakeKeyboardInteractive()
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
                    ? second ? _passwordMethod is { Accepted: true, AllowedAuthentications: var next } && next?.Contains("keyboard-interactive") != true : _passwordTried
                    : second || !answered || attempt >= PasswordTries())
                {
                    return false;
                }

                _lastTried = _keyboardMethod;
                answered = false;
                _askedAgain = sayRefused = attempt > 0;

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
                    if (_stepAsked != "the code")
                    {
                        _stepAsked = KeyboardInteractivePolicy.NamesCode(text, names) ? "the code" : "the answer";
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
                    auth.TryRefused?.Invoke(Refused(_lastPassword is not null));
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
                        throw _loginCancelled
                            ? new SshConnectException("login cancelled") { Cancelled = true }
                            : auth.AskKeyboardPrompt is null
                                ? new SshConnectException("keyboard-interactive needs an answer only the window can ask")
                                : new SshConnectException("authentication failed: keyboard-interactive was cancelled") { Failure = ConnectFailure.NoAnswer };
                    }

                    prompt.Response = answer;
                }

                answered |= e.Prompts.Count > 0; // a request may only say something
            };
            return _keyboardMethod = keyboard;
        }

        private PromptedPasswordAuthenticationMethod MakePasswordMethod() =>
            _passwordMethod = new PromptedPasswordAuthenticationMethod(
                user,
                attempt =>
                {
                    auth.Instruction = string.Empty;
                    _lastTried = _passwordMethod;
                    if (attempt > 0)
                    {
                        auth.TryRefused?.Invoke("the password");
                    }

                    return AnswerPassword(attempt, prompt: null);
                },
                PasswordTries());

        private int PasswordTries() => auth.AskPassword is null ? 1 : 3;

        // Only keyboard-interactive has a prompt.
        private string? AnswerPassword(int attempt, string? prompt)
        {
            ForgetRefusedKey();
            _passwordTried = true;
            auth.WhySavedPassword = WhySavedPassword();

            // A password nobody was asked for answers once. It answers again only if keyboard-interactive took it and
            // the password method now wants it.
            string? answer = null;
            if (_lastPassword is not null)
            {
                answer = !_passwordTyped && _passwordInKeyboard && PasswordTaken() ? _lastPassword : null;
            }
            else
            {
                bool saved = string.IsNullOrEmpty(auth.Password);
                answer = saved ? auth.SavedPassword?.Invoke() : auth.Password;
                if (!string.IsNullOrEmpty(answer))
                {
                    switch (auth.MaySendPassword is { } may ? may(session.HostKeyId) : true)
                    {
                        case null:
                            cancellationToken.ThrowIfCancellationRequested();
                            _loginCancelled = true;
                            return null;
                        case false:
                            answer = null;
                            break;
                        default:
                            _loginCancelled = false; // as below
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
                    _loginCancelled = true;
                    return null;
                }

                if (answer.Length > 0)
                {
                    NewHostKeys.Trust(session.HostKeyId);
                }

                _passwordTyped = true;
                _loginCancelled = false; // clears a cancel from a question the server had moved past
            }

            _passwordInKeyboard = prompt is not null;
            _lastPassword = answer;
            return answer;
        }

        // A server that never asked for the key has neither refused nor accepted it.
        private string WhySavedPassword() => _keyMethod switch
        {
            { KeyAccepted: true } => "the server also wants a password · using the saved one",
            { AllowedAuthentications: not null } => $"the server refused {OfferedKeys()} · using the saved password",
            _ => string.Empty,
        };

        private string OfferedKeys() => auth.Kind == AuthKind.Agent
            ? "every key in the agent"
            : $"the {(auth.KeyPaths.Count == 1 ? "key" : "keys")} {string.Join(", ", auth.KeyPaths)}";

        private string DescribeRefusedLogin(string[]? taken, bool passwordSent, out ConnectFailure failure)
        {
            string? accepted = _keyMethod?.KeyAccepted == true ? (_passwordMethod?.Accepted == true ? "the key and the password" : "the key")
                : _passwordMethod?.Accepted == true ? "the password"
                : _keyboardMethod?.Accepted == true ? (_passwordInKeyboard ? "the password" : "the first step") : null;
            if (accepted is not null)
            {
                failure = ConnectFailure.StepRefused;
                string[] next = (_lastTried ?? _keyMethod)?.AllowedAuthentications ?? [];
                return next.Length == 0 || next.Any(name => _methods.Any(method => method.Name == name))
                    ? $"authentication failed: the server accepted {accepted} and refused the next step"
                    : $"authentication failed: the server accepted {accepted} and also wants {Cut(OneLine(string.Join(", ", next)), MostRefusal)}";
            }

            if (taken is not null)
            {
                failure = ConnectFailure.NotOffered;
                string method = _keyMethod is null ? "password" : "key";
                return $"{(_noKey is null ? string.Empty : _noKey + " · ")}the server does not offer {method} authentication" +
                    (taken.Length > 0 ? $" · it takes {Cut(OneLine(string.Join(", ", taken)), MostRefusal)}" : string.Empty) +
                    (_noKey == NoDefaultKey && taken.Contains("publickey") ? " · to use your SSH agent's keys, set the session to agent" : string.Empty);
            }

            bool keyRefused = _keyMethod is not null && (_keyMethod.AllowedAuthentications is not null || !passwordSent);
            failure = passwordSent && _stepAsked is null && !keyRefused ? ConnectFailure.PasswordRefused : ConnectFailure.Refused;
            string refused = Refused(passwordSent);
            string wayIn = string.Empty;
            if (keyRefused)
            {
                // Says how to fix it, and names a password only if the server takes one. After a key file the dialog
                // then asks for it, but a tab uses the password method only.
                string[] left = _keyMethod?.AllowedAuthentications ?? [];
                bool takesPassword = left.Any(name => name is "password" or "keyboard-interactive");
                bool goesOn = auth.Kind != AuthKind.Agent && takesPassword && (auth.PasswordAfterKeyOnly || left.Contains("password"));
                wayIn = passwordSent || goesOn ? string.Empty
                    : " · add your public key to ~/.ssh/authorized_keys there" + (takesPassword ? ", or set the session to password" : string.Empty);
                refused = passwordSent ? $"{OfferedKeys()} and {refused}" : OfferedKeys();
            }

            return $"authentication failed: the server refused {refused}{wayIn}";
        }
    }
}
