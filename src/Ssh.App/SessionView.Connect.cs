using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

// An ssh connect, from the form's target to the shell.
public partial class SessionView
{
    /// <summary>A named session also links the tab to it.</summary>
    public async Task OpenSavedSessionAsync(SavedSession session, LoginReuse? reuse = null)
    {
        _connectFromForm = false;
        _pendingReuse?.Dispose();
        _pendingReuse = reuse?.Copy();
        ApplySavedSession(session);
        if (session.Name.Length == 0)
        {
            SetLinkedSession(null);
            RecordChanged?.Invoke();
        }

        if (session.Protocol == SessionProtocol.Rdp)
        {
            _ = await ConnectRdpAsync(session);
            return;
        }

        _ = await ConnectAsync();
    }

    /// <summary>Opens a disconnected tab again with the session as saved now, keeping its scrollback (PLAN.md 4.2, 7.2).</summary>
    internal async Task OpenAgainAsync(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _retryTimer?.Stop();
        _connectFromForm = false;
        _typedSecret = TypedSecretKind.None;
        _refusedSaved.Clear();
        _lostAtLogin.Clear();
        _loginReuse?.Dispose();
        _loginReuse = null;
        _pendingReuse?.Dispose();
        _pendingReuse = null;
        if (session.Protocol == SessionProtocol.Rdp)
        {
            _life.Paused();
            ShowPhase();
            _endSaid = true;
            await OpenSavedSessionAsync(session);
            return;
        }

        ApplySavedSession(session);
        _tabForwards = [.. _formForwards]; // the saved ones, less those a Duplicate leaves to the first tab
        _forwardsBaselineSet = false;
        _logWanted = session.Log;
        _bridge.Show("[reconnecting]\r\n");
        _life.Paused();
        ShowPhase();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    private void ShowTerminalSurface()
    {
        _rdpEndReason = string.Empty;
        if (_dialog is null)
        {
            ConnectScreen.Visibility = Visibility.Collapsed;
        }

        RdpCard.Visibility = Visibility.Collapsed;
        TerminalCard.Visibility = Visibility.Visible;
    }

    /// <summary>Wakes a direct session's sleeping host (PLAN.md 3.14). Returns why the attempt must end, else null.</summary>
    private async Task<string?> WakeIfAsleepAsync(SavedSession session, string host, int port, CancellationToken cancellationToken)
    {
        if (session.WakeMac.Length == 0 || !session.IsDirect)
        {
            return null;
        }

        string? firstProbe = await Session.ProbeAsync(host, port, Session.ProbeTimeout, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (firstProbe is null)
        {
            return null;
        }

        SetStatus($"waking {host}…", DimBrush);
        if (!IsRdp)
        {
            ShowNotice($"waking {host}…\r\n");
        }

        string? sent = await Wake.SendAsync(session.WakeMac, host, port, cancellationToken);
        if (sent is not null)
        {
            return sent;
        }

        // SSH tabs and the RDP card both show this status line (PLAN.md 3.14).
        int seconds = session.WakeWait ?? Wake.DefaultWaitSeconds;
        DateTime until = DateTime.UtcNow.AddSeconds(seconds);
        void ShowLeft()
        {
            int left = Math.Max(0, (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds));
            SetStatus($"waking {host} · {left} s left", DimBrush);
        }

        ShowLeft();
        var countdown = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        countdown.Tick += (_, _) => ShowLeft();
        countdown.Start();
        try
        {
            return await Wake.WaitForPortAsync(host, port, seconds, cancellationToken);
        }
        finally
        {
            countdown.Stop();
        }
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e) =>
        WatchAction(ConnectButton_ClickAsync(sender, e), "connecting");

    private async Task ConnectButton_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (IsPending)
        {
            if (!FormCanConnect())
            {
                return; // no tab for a form that cannot connect
            }

            _connectFromForm = true;
            ConnectRequested?.Invoke();
            return;
        }

        if (IsConnected)
        {
            // A live connection is replaced only if the form can connect and the user agrees.
            if (FormCanConnect())
            {
                AskReconnect();
            }

            return;
        }

        _connectFromForm = true;
        _ = await ConnectAsync();
    }

    /// <summary>The owner made this view a tab: connects now. While the dialog stays open, this counts as the form's Connect.</summary>
    internal Task StartConnectAsync()
    {
        // After Save & Connect the form is already closed, so this connects as Open does.
        _connectFromForm = IsFormShown;
        _editsSaved = false;
        RefreshFormButtons();
        return ConnectAsync();
    }

    private void CancelConnect_Click(object sender, RoutedEventArgs e)
    {
        if (IsConnecting)
        {
            CancelConnect();
        }
    }

    /// <summary>Cancel and Escape while connecting. An RDP control that is dialling ignores the token, so the tab ends it itself.</summary>
    private void CancelConnect()
    {
        // Cancel() would run the rest of the connect on this thread, including closing a jump host's connection.
        _ = _connectCancel?.CancelAsync();
        _dropRdpCertificateQuestion?.Invoke(); // the attempt waits for the answer, not the token
        if (IsRdp && _rdpView is not null)
        {
            OnRdpEnded(new RdpEnd("connect cancelled", Failed: false));
        }
    }

    /// <summary>Cancel replaces Connect.</summary>
    private void BeginConnect()
    {
        _life.ConnectStarted();
        ShowPhase();
    }

    /// <summary>A wrong field is named on the message line and gets the keyboard. The tab is not changed.</summary>
    private bool TryReadConnect(out string target, out SavedSession advanced, out ProxySetting? proxy, out JumpHost? jump)
    {
        advanced = new SavedSession();
        proxy = null;
        jump = null;
        if (!TryFormTarget(out target, out string targetError))
        {
            ShowMessage(targetError, "Bad");
            TargetField.Focus();
            return false;
        }

        int fontSize = FormFontSize();
        if (fontSize != 0 && fontSize is < AppSettings.MinFontSize or > AppSettings.MaxFontSize)
        {
            ShowMessage($"font size must be {AppSettings.MinFontSize}–{AppSettings.MaxFontSize}", "Bad");
            FontSizeField.Focus();
            return false;
        }

        advanced = new SavedSession
        {
            Jump = FormJump(),
            WakeMac = WakeMacField.Text.Trim(),
            WakeWait = FormWakeWait(),
            KeepAlive = FormKeepAlive(),
            Compression = FormCompression(),
            OlderAlgorithms = OlderAlgorithmsCheck.IsChecked == true,
            Environment = EnvironmentField.Text,
            LoginCommands = LoginCommandsField.Text,
            FilesCommand = FilesCommandField.Text.Trim(),
            Commands = SessionCommandsField.Text,
            Forwards = FormForwardsText,
            Proxy = ProxyField.Text,
            ForwardAgent = AppSettings.Current.AgentForwarding && ForwardAgentCheck.IsChecked == true,
            ForwardAllAgentKeys = AppSettings.Current.AgentForwarding && ForwardAgentCheck.IsChecked == true && AgentAllKeysCheck.IsChecked == true,
            X11 = X11Field.Text,
        };

        if (advanced.KeepAlive is < 0 or > AppSettings.MaxKeepAlive)
        {
            ShowAdvanced(true);
            ShowMessage($"keepalive must be 0–{AppSettings.MaxKeepAlive} seconds", "Bad");
            KeepAliveField.Focus();
            return false;
        }

        // The wake fields of a typed form are checked like those of a saved session (PLAN.md 3.14).
        if (advanced.WakeMac.Length > 0 && !Wake.TryParseMac(advanced.WakeMac, out _))
        {
            ShowAdvanced(true);
            ShowMessage("wake MAC is not a MAC address (aa:bb:cc:dd:ee:ff)", "Bad");
            WakeMacField.Focus();
            return false;
        }

        if (advanced.WakeWait is < 5 or > 600)
        {
            ShowAdvanced(true);
            ShowMessage("wake wait is 5 to 600 seconds", "Bad");
            WakeWaitField.Focus();
            return false;
        }

        if (!SavedSession.TryParseEnvironment(advanced.Environment, out _, out string environmentError))
        {
            ShowAdvanced(true);
            ShowMessage(environmentError, "Bad");
            EnvironmentField.Focus();
            return false;
        }

        if (!SavedSession.TryParseLoginCommands(advanced.LoginCommands, out _, out string loginCommandsError))
        {
            ShowAdvanced(true);
            ShowMessage(loginCommandsError, "Bad");
            LoginCommandsField.Focus();
            return false;
        }

        if (!FilesCommand.IsValid(advanced.FilesCommand))
        {
            ShowAdvanced(true);
            ShowMessage(FilesCommand.Rule, "Bad");
            FilesCommandField.Focus();
            return false;
        }

        if (!PortForward.TryParseAll(advanced.Forwards, out _, out string forwardError))
        {
            ShowAdvanced(true);
            ShowMessage(forwardError, "Bad");
            EditForwardsButton.Focus();
            return false;
        }

        if (!X11Display.TryParse(advanced.X11, out _, out string x11Error))
        {
            ShowAdvanced(true);
            ShowMessage(x11Error, "Bad");
            X11Field.Focus();
            return false;
        }

        if (!ProxySetting.TryParse(advanced.Proxy, out proxy, out string proxyError))
        {
            ShowAdvanced(true);
            ShowMessage(proxyError, "Bad");
            ProxyField.Focus();
            return false;
        }

        return TryReadJump(out jump);
    }

    /// <summary>A jump host that cannot be used is named, like a wrong field.</summary>
    private bool TryReadJump(out JumpHost? jump)
    {
        jump = null;
        if (FormJump() is { Length: > 0 } jumpName)
        {
            LoadSavedSessions();
            string jumpError;
            if (_savedSessions.FirstOrDefault(item => string.Equals(item.Name, jumpName, StringComparison.OrdinalIgnoreCase)) is not { } jumpSession)
            {
                jumpError = $"jump host {jumpName} is not a saved session";
            }
            else if (!new SavedSession { Name = _linkedSession?.Name ?? string.Empty, Jump = jumpName }.TryAsJump(_savedSessions, out jump, out jumpError))
            {
                jump = null;
            }

            if (jump is null)
            {
                ShowAdvanced(true);
                ShowMessage(jumpError, "Bad");
                JumpCombo.Focus();
                return false;
            }
        }

        return true;
    }

    /// <summary>If not, the form says why.</summary>
    private bool FormCanConnect()
    {
        if (!FormIsRdp)
        {
            return TryReadConnect(out _, out _, out _, out _);
        }

        if (TryReadForm(FormName.Text.Trim() is { Length: > 0 } typed ? typed : "tab", out _, out string error))
        {
            return TryReadJump(out _);
        }

        ShowMessage(error, "Bad");
        return false;
    }

    /// <summary>With no form open to show a refused field, the tab ends with the reason.</summary>
    private bool RefuseConnect()
    {
        if (!IsFormShown)
        {
            EndWithoutDialog();
        }

        return false;
    }

    /// <summary>
    /// A fault nobody foresaw ends this connect and its tab, not the app (PLAN.md, When the app fails): the tab must not
    /// stay "connecting", and a connection made before the fault goes with it.
    /// </summary>
    private async Task<bool> ConnectAsync(bool retrying = false)
    {
        try
        {
            return await ConnectCoreAsync(retrying);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string reason = $"connecting did not work, because of {Faults.Words(Faults.Report(ex))}";

            // Dropped first, so this does not look like the user's cancel. An open question ends with it.
            CancellationTokenSource? attempt = _connectCancel;
            _connectCancel = null;
            _ = attempt?.CancelAsync();
            if (_session is not null)
            {
                await DropLiveConnectionAsync();
            }

            if (IsClosed)
            {
                return false;
            }

            StopBusy();
            ForgetRdpPendingSave();
            if (!IsFormShown)
            {
                // Not kept for a later r to send, as after any failed connect.
                PasswordField.Clear();
                ProxyPasswordField.Clear();
            }

            if (retrying)
            {
                _retryFailure = new SshConnectException(reason, ex) { Retryable = false };
                return false;
            }

            StopReconnect();
            _life.Ended();
            SetStatus("not connected", DimBrush);
            SetBadge("failed", BadBrush);
            ShowMessage(reason, "Bad");
            ShowConnectScreen();
            AfterFailure();
            return false;
        }
    }

    private async Task<bool> ConnectCoreAsync(bool retrying)
    {
        if (IsConnecting)
        {
            return false;
        }

        using LoginReuse? pendingReuse = _pendingReuse;
        _pendingReuse = null;

        if (FormIsRdp)
        {
            string formName = FormName.Text.Trim() is { Length: > 0 } typed ? typed : "tab";
            if (!TryReadForm(formName, out SavedSession rdpSession, out string rdpError))
            {
                ShowMessage(rdpError, "Bad");
                return RefuseConnect();
            }

            return await ConnectRdpAsync(rdpSession);
        }

        DisposeRdpTunnel();
        _ranRdp = false;

        if (!TryReadConnect(out string target, out SavedSession advanced, out ProxySetting? proxy, out JumpHost? jump))
        {
            if (!retrying && !IsFormShown)
            {
                StopReconnect(); // the tab ends; with the form open, its reconnect goes on
            }

            return RefuseConnect();
        }

        _font = FormFont();
        _fontSize = FormFontSize();
        UseTerminalColours(FormTerminalColours());
        bool logWanted = retrying ? _logWanted : LogCheck.IsChecked == true;

        // AFTER LOGIN lines still waiting on the old shell are dropped.
        _loginCommandsRun?.Cancel();
        _loginCommands = advanced.LoginCommands;

        // The typed password wins over the saved one.
        string? proxyPassword = null;
        bool typedProxyPassword = false;
        bool askProxyInTerminal = false;
        if (proxy is { User.Length: > 0 })
        {
            typedProxyPassword = ProxyPasswordField.Password.Length > 0;
            proxyPassword = typedProxyPassword ? ProxyPasswordField.Password : SavedPasswords.Read(proxy.CredentialTarget);
            if (string.IsNullOrEmpty(proxyPassword))
            {
                if (!_connectFromForm)
                {
                    askProxyInTerminal = true;
                }
                else
                {
                    ShowAdvanced(true);
                    ShowMessage($"enter the password for proxy {proxy.Display}", "Warn");
                    AskIn(ProxyPasswordField);
                    return false;
                }
            }
        }

        _agentWanted = ForwardAgentCheck.IsChecked == true;
        ConnectOptions options = advanced.OptionsWith(AppSettings.Current) with { Jump = jump };
        TakeSavedForwards();
        List<PortForward> forwards = [.. options.Forwards];
        if (retrying && _tabForwards is { } tabForwards)
        {
            // An automatic retry has no form to ask. It restarts the tab's live forwards, except those a Duplicate
            // leaves to the first tab.
            forwards = tabForwards;
            options = options with
            {
                Forwards = [.. GroupForwardsAreElsewhere() ? tabForwards.Except(_groupForwards) : tabForwards],
            };
        }
        _x11Asked = options.X11;

        if (target.StartsWith('@') && _connectFromForm)
        {
            // This is PuTTY's "login as:" in the form: Enter then connects with the name.
            ShowMessage("login as: enter the user name", "Warn");
            AskIn(UserField);
            return false;
        }

        AuthRequest auth;
        _usedSavedPassword = false;
        if (_passphraseMode)
        {
            string passphrase = PasswordField.Password;
            if (passphrase.Length == 0)
            {
                ShowMessage("key is encrypted — enter passphrase", "Warn");
                AskIn(PasswordField);
                return false;
            }

            auth = new AuthRequest
            {
                Kind = AuthKind.Key,
                KeyPath = _keyPath,
                Passphrase = passphrase,
                PasswordAfterKeyOnly = _connectFromForm,
            };
        }
        else if (AuthCombo.SelectedIndex == (int)SavedSessionAuth.Kerberos)
        {
            auth = new AuthRequest { Kind = AuthKind.Kerberos, DelegateKerberos = DelegateKerberosCheck.IsChecked == true };
        }
        else if (AuthCombo.SelectedIndex == (int)SavedSessionAuth.Agent)
        {
            auth = new AuthRequest { Kind = AuthKind.Agent };
        }
        else if (AuthCombo.SelectedIndex == 1)
        {
            // A typed password wins over the linked session's saved one (PLAN.md 2.4). A connect from the form reads
            // the saved one here and asks if there is none. Other connects read it when the server asks.
            string password = PasswordField.Password;
            if (password.Length == 0 && _connectFromForm && SavedPasswordTarget() is { } saved &&
                SavedPasswords.Read(saved) is { } stored)
            {
                password = stored;
                _usedSavedPassword = true;
            }

            if (password.Length == 0 && _connectFromForm)
            {
                ShowMessage("password is empty", "Warn");
                AskIn(PasswordField);
                return false;
            }

            auth = new AuthRequest
            {
                Kind = AuthKind.Password,
                Password = password,
            };
        }
        else
        {
            string keyPath = ChosenKey(KeyPathField);
            _keyPath = keyPath;
            auth = new AuthRequest
            {
                Kind = AuthKind.Key,
                KeyPath = keyPath,
                PasswordAfterKeyOnly = _connectFromForm,
            };
        }

        // The reconnect stops only now, so it keeps running if the form asked for something above.
        if (!retrying)
        {
            StopReconnect();
        }

        HideSaveOffer();
        if (!await KeyPathsAllowedAsync(auth, jump))
        {
            _life.Ended();
            ShowConnectScreen();
            AfterFailure();
            return false;
        }

        _ = _connectCancel?.CancelAsync();
        var thisConnect = new CancellationTokenSource();
        _connectCancel = thisConnect;
        CancellationToken cancellationToken = thisConnect.Token;

        // The server's keyboard-interactive prompts are asked in this tab's terminal, also when the form started the
        // connect.
        auth.AskKeyboardPrompt = text => AskTimed(text, hidden: true, cancellationToken);
        auth.AskEchoedPrompt = text => AskTimed(text, hidden: false, cancellationToken);

        auth.ShowLoginText = ShowServerText;
        auth.LoggedIn = _login.End;

        ShowTerminalSurface();
        BeginConnect();
        _askedField = null;
        _olderRefusal = string.Empty;
        SetBadge("connecting", AccBrush);
        ShowMessage(string.Empty, "Dim");
        SetStatus($"connecting to {(target.StartsWith('@') ? target[1..] : target)}", DimBrush);
        StartBusy();

        try
        {
            await PrepareTerminalAsync();
            ApplyTerminalFont();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or COMException or TimeoutException)
        {
            _life.Ended();
            StopBusy();
            SetBadge("failed", BadBrush);
            ShowMessage($"terminal could not start: {ex.Message}", "Bad");
            ShowConnectScreen();
            AfterFailure();
            return false;
        }

        if (IsClosed || cancellationToken.IsCancellationRequested)
        {
            _life.Ended();
            StopBusy();
            if (!IsClosed)
            {
                ShowMessage("connect cancelled", "Dim");
                ShowConnectScreen();
            }

            return false;
        }

        string hostForLogin = TargetField.Text.Trim();
        string loginUser = target.StartsWith('@') ? string.Empty : target[..target.IndexOf('@')];
        bool passwordAsked = false;
        bool jumpTypedPassword = false;
        bool jumpTypedPassphrase = false;
        SavedLogin own = new(target) { Lines = LoginLines(hostForLogin, loginUser) };
        List<SavedLogin> logins = [own]; // in the order they are made, this tab's own last
        FocusTerminalByItself();

        // The saved password is the session's own, else one for exactly this user, host and port.
        string? savedTarget = SavedPasswordTarget();
        string? SavedPassword()
        {
            if (string.Equals(savedTarget, target, StringComparison.OrdinalIgnoreCase))
            {
                return SavedPasswords.Read(target);
            }

            (string user, string host, int port) = Session.ParseTarget(target);
            return SavedPasswords.ReadForLogin(user, host, port);
        }

        // A question that is still open ends with its connection. Else it takes the next key, and the next connect
        // cannot ask. _connectCancel is dropped first, so this does not look like the user's cancel.
        void EndQuestion()
        {
            if (!thisConnect.IsCancellationRequested && ReferenceEquals(_connectCancel, thisConnect))
            {
                _connectCancel = null;
            }

            _ = thisConnect.CancelAsync();
        }

        async Task<bool> ConnectFailedAsync(SshConnectException ex, Session? session)
        {
            EndQuestion();
            if (session is not null)
            {
                await session.DisposeAsync();
            }

            if (ex.Retryable && !passwordAsked && !IsClosed)
            {
                _pendingReuse = pendingReuse?.Copy(); // the reused secrets were not refused
            }

            // With no form open, a typed password is not kept for a later attempt to send. A changed host key is
            // different: Replace connects again with what was just typed.
            if (!IsFormShown && ex.ChangedHostKey is null)
            {
                PasswordField.Clear();
                ProxyPasswordField.Clear();
            }

            if (!retrying) // else RetryAsync decides what comes next
            {
                _life.Ended();
            }

            StopBusy();
            ForgetRdpPendingSave();
            _olderRefusal = ex.OlderWouldHelp ? ex.Message : string.Empty;

            if (JudgeSavedPasswords(logins, ex) is { StepAsked: false } failed &&
                ex.Failure is ConnectFailure.Refused or ConnectFailure.PasswordRefused or ConnectFailure.StepRefused or
                    ConnectFailure.NotOffered or ConnectFailure.ClosedOverLogin)
            {
                _bridge.Show($"{(failed.Hop is { } hop ? $"jump host {hop.Name}: " : string.Empty)}the server refused the saved password\r\n");
            }

            // A changed key ends the tab, and then asks. The form never stays in the tab. On a retry, RetryAsync does
            // the asking (PLAN.md 2.1). An RDP tab's jump host never gets here.
            if (ex.ChangedHostKey is { } changed)
            {
                _askedField = null;
                _retryFailure = ex;
                if (FormStays && _formSnapshot is { } opened)
                {
                    // Replace connects with the form's fields, so what was only being typed there is removed.
                    PutFormBack(opened.Form, opened.Filled, opened.Linked);
                    _rdpSession = opened.Rdp;
                    PasswordField.Clear();
                    ProxyPasswordField.Clear();
                }

                HideForm();
                RecordChanged?.Invoke();
                if (!retrying)
                {
                    EndWithoutDialog(ex.Message);
                    AskReplaceChangedHostKey(changed);
                }

                return false;
            }

            if (retrying)
            {
                _retryFailure = ex;
                return false;
            }

            if (ex.Cancelled)
            {
                ShowEnded("login cancelled", "failed", BadBrush);
                return false;
            }

            if (!_connectFromForm &&
                (auth.Kind == AuthKind.Password || passwordAsked || ex.Hop is not null) &&
                ex.Failure is ConnectFailure.Refused or ConnectFailure.PasswordRefused)
            {
                // Three refused passwords end the tab, also after a refused key or at a jump host, which is named. A
                // timeout, a cancel or a later login step keeps its own message.
                string reason = ex.Hop is null ? "login failed" : ex.Message;
                ShowNotice($"[{reason} · press r to retry]\r\n");
                ShowEnded(reason, "failed", BadBrush);
                return false;
            }

            if (!IsFormShown)
            {
                EndWithoutDialog(ex.Message);
                return false;
            }

            // The connect screen comes first, as a hidden field cannot take the focus.
            ShowConnectScreen();

            if (auth.Kind == AuthKind.Key && ex.PasswordAllowed)
            {
                // The key was refused, so the form asks for the password, like ssh(1).
                AuthCombo.SelectedIndex = 1;
                _formFilled = _formFilled with { Auth = SavedSessionAuth.Password, KeyPath = string.Empty };
                SetBadge("failed", BadBrush);
                ShowMessage($"{ex.Message} · enter the password", "Warn");
                SetStatus("not connected", DimBrush);
                AskIn(PasswordField);
            }
            else if (auth.Kind == AuthKind.Key && ex.KeyPath is { Length: > 0 } barKey)
            {
                _keyPath = barKey;
                EnterPassphraseMode();
                ShowMessage(ex.Message, "Warn");
                SetBadge("failed", BadBrush);
            }
            else
            {
                SetBadge("failed", BadBrush);
                ShowMessage(
                    _usedSavedPassword && ex is { Failure: ConnectFailure.PasswordRefused, Hop: null }
                        ? "authentication failed: the server refused the saved password"
                        : ex.Message,
                    "Bad");
                if (ex.OlderWouldHelp)
                {
                    // The box gets the focus, but only the user ticks it.
                    ShowAdvanced(true);
                    ConnectScreen.UpdateLayout(); // the box must be laid out before it can scroll into view
                    AskIn(OlderAlgorithmsCheck);
                }
                else if (_passphraseMode || auth.Kind == AuthKind.Password)
                {
                    // A refused password or a wrong passphrase is typed again right away.
                    PasswordField.SelectAll();
                    AskIn(PasswordField);
                }

                SetStatus("not connected", DimBrush);
            }

            AfterFailure();
            return false;
        }

        // A sleeping host is woken before anything is asked (PLAN.md 3.14).
        string? awake = null;
        try
        {
            (_, string wakeHost, int wakePort) = Session.ParseTarget("probe" + target);
            awake = await WakeIfAsleepAsync(advanced, wakeHost, wakePort, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _life.Ended();
            StopBusy();
            if (!IsClosed)
            {
                ClearBadge();
                SetStatus("not connected", DimBrush);
                ShowMessage("connect cancelled", "Dim");
                ShowConnectScreen();
                AfterFailure();
            }

            return false;
        }

        if (awake is not null)
        {
            return await ConnectFailedAsync(new SshConnectException(awake) { Retryable = true }, null);
        }

        if (askProxyInTerminal)
        {
            proxyPassword = await Task.Run(
                () => AskLogin($"Password for proxy {proxy!.User}@{proxy.Host}: ", hidden: true, cancellationToken));
            if (proxyPassword is null)
            {
                return CancelLogin();
            }

            typedProxyPassword = true;
        }

        // The user name is asked for before the connection opens, so a plain TCP connect first settles whether the port
        // answers.
        if (!_connectFromForm && loginUser.Length == 0 && jump is null && proxy is null)
        {
            var (_, probeHost, probePort) = Session.ParseTarget("probe" + target);
            string? unreachable = await Session.ProbeAsync(probeHost, probePort, Session.ProbeTimeout, cancellationToken);
            if (unreachable is not null)
            {
                return await ConnectFailedAsync(new SshConnectException(unreachable) { Retryable = true }, null);
            }
        }

        if (!_connectFromForm && loginUser.Length == 0)
        {
            _bridge.Show(LoginLines(hostForLogin, string.Empty));
            do
            {
                string? asked = await Task.Run(() => AskLogin("Username: ", hidden: false, cancellationToken));
                if (asked is null)
                {
                    return CancelLogin();
                }

                loginUser = asked.Trim();
            }
            while (loginUser.Length == 0);

            UserField.Text = loginUser;
            _formFilled = _formFilled with { User = loginUser };
            target = loginUser + target[target.IndexOf('@')..];
            logins[0] = own = new(target) { Lines = LoginLines(hostForLogin, loginUser) };
            _login.Named(own.Lines);
        }

        bool reusedPassword = false;
        if (pendingReuse is { } reuse && string.Equals(reuse.Target, target, StringComparison.OrdinalIgnoreCase))
        {
            if (reuse.Passphrase?.Reveal() is { Length: > 0 } passphrase && auth.Kind == AuthKind.Key &&
                string.IsNullOrEmpty(auth.Passphrase)) // one typed since wins
            {
                auth.Passphrase = passphrase;
            }

            if (reuse.Password?.Reveal() is { Length: > 0 } password && auth.Kind is AuthKind.Key or AuthKind.Password &&
                string.IsNullOrEmpty(auth.Password))
            {
                auth.Password = password;
                reusedPassword = true;
                _usedSavedPassword = false;
            }
        }

        if (pendingReuse is { } jumpReuse && jump is not null &&
            jumpReuse.JumpTarget is { Length: > 0 } reusedJumpTarget &&
            string.Equals(reusedJumpTarget, jump.Target, StringComparison.OrdinalIgnoreCase))
        {
            // A duplicate reuses the jump host's typed secret too.
            if (jumpReuse.JumpPassphrase?.Reveal() is { Length: > 0 } reusedJumpPassphrase && jump.Auth.Kind == AuthKind.Key)
            {
                jump.Auth.Passphrase = reusedJumpPassphrase;
            }

            if (jumpReuse.JumpPassword?.Reveal() is { Length: > 0 } reusedJumpPassword && jump.Auth.Kind == AuthKind.Password)
            {
                jump.Auth.Password = reusedJumpPassword;
            }
        }

        // The password was typed in the form before a Replace, so the terminal says when it is sent.
        bool typedBefore = !_connectFromForm && auth.Kind == AuthKind.Password &&
            !string.IsNullOrEmpty(auth.Password) && !reusedPassword;
        auth.MaySendPassword = key =>
        {
            bool? may = MaySendPassword(key, own.Target, own.Lines, cancellationToken);
            if (may == true && typedBefore)
            {
                _login.Say("Password: \r\n", own.Lines);
            }
            else if (may == false && auth.AskPassword is null)
            {
                // The form's password is held back, so the terminal asks for one, as for any other login.
                _usedSavedPassword = false;
                auth.AskPassword = _ => AskThePassword("Password: ");
                auth.AskPasswordPrompt = text => AskThePassword(TerminalQuestion(text), serversWords: true);
            }

            return may;
        };

        string? AskThePassword(string question, bool serversWords = false)
        {
            passwordAsked = true;
            SuspendDialogForPrompt();
            if (_dialogSuspendedForPrompt)
            {
                FocusTerminalOnUi();
            }

            try
            {
                return AskLogin(question, hidden: true, cancellationToken, own.Lines, serversWords);
            }
            finally
            {
                ResumeDialogAfterPrompt();
            }
        }

        if (!_connectFromForm)
        {
            auth.AskPassphrase = (name, attempt) => AskLogin(
                attempt == 0
                    ? $"Enter passphrase for {name}: "
                    : $"Bad passphrase, try again for {name}: ",
                hidden: true,
                cancellationToken);
        }

        // A server may want a password after it accepted the key, also on a form connect. The dialog then steps aside.
        if (!_connectFromForm || auth.Kind != AuthKind.Password)
        {
            // The password saved for this user, host and port answers first (PLAN.md 2.4).
            auth.AskPassword = _ => AskThePassword("Password: ");
            auth.AskPasswordPrompt = text => AskThePassword(TerminalQuestion(text), serversWords: true);
            auth.SavedPassword = SavedPassword;
            KeepSavedPasswordRules(own, auth, () =>
            {
                _usedSavedPassword = true;
                _login.Say((auth.WhySavedPassword is { Length: > 0 } why ? why : "Password: ") + "\r\n", own.Lines);
            });
        }

        // Every hop of a chain asks its own login, nearest first (PLAN.md 3.9).
        for (JumpHost? hop = jump; hop is not null; hop = hop.Via)
        {
            AskJumpInTerminal(hop);
        }

        void AskJumpInTerminal(JumpHost hop)
        {
            // The jump host's login asks in this terminal first, also on a form connect, as it has no form (PLAN.md
            // 3.9). A saved password is used without asking.
            (string jumpLoginUser, string jumpLoginHost, _) = Session.ParseTarget(hop.Target);
            var login = new SavedLogin(hop.Target, hop) { Lines = LoginLines(jumpLoginHost, jumpLoginUser) };
            logins.Insert(0, login);

            hop.Auth.AskPassphrase = (name, attempt) =>
            {
                jumpTypedPassphrase = true;
                SuspendDialogForPrompt();
                FocusTerminalOnUi();
                try
                {
                    return AskLogin(
                        attempt == 0
                            ? $"Enter passphrase for {name}: "
                            : $"Bad passphrase, try again for {name}: ",
                        hidden: true,
                        cancellationToken);
                }
                finally
                {
                    ResumeDialogAfterPrompt();
                }
            };
            hop.Auth.AskPassword = _ => AskThePassword("Password: ");
            hop.Auth.AskPasswordPrompt = text => AskThePassword(TerminalQuestion(text), serversWords: true);
            hop.Auth.AskKeyboardPrompt = text => AskTimed(text, hidden: true, cancellationToken);
            hop.Auth.AskEchoedPrompt = text => AskTimed(text, hidden: false, cancellationToken);
            hop.Auth.ShowLoginText = ShowServerText;
            hop.Auth.LoggedIn = _login.End;
            hop.Auth.MaySendPassword = key => MaySendPassword(key, login.Target, login.Lines, cancellationToken);
            KeepSavedPasswordRules(login, hop.Auth);

            string? AskThePassword(string question, bool serversWords = false)
            {
                jumpTypedPassword = true;
                SuspendDialogForPrompt();
                FocusTerminalOnUi();
                try
                {
                    return AskLogin(question, hidden: true, cancellationToken, login.Lines, serversWords);
                }
                finally
                {
                    ResumeDialogAfterPrompt();
                }
            }
        }

        auth.ProxyPassword = proxyPassword;
        _delegationAsked = auth is { Kind: AuthKind.Kerberos, DelegateKerberos: true };
        var session = new Session();
        session.AgentSignQuestion = question => AskAgentSign(session, question);
        session.AsksBeforeAgentSigns = () => AppSettings.Current.AskBeforeAgentSigns;
        session.MayForwardAgent = () => AppSettings.Current.AgentForwarding;
        session.IsOnScreen = () => _isShown;
        session.LoginWaits = LoginTurnLine(cancellationToken);
        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(logWanted);
        session.DataReceived += _bridge.Output;
        session.DataReceived += NoteShellFirstOutput;
        session.ShellStarting += () => _bridge.Shell = session;
        _closedInConnect = null;
        session.Closed += reason => OnSessionClosed(session, reason);
        session.ShellEndedAtOnce += OnShellEndedAtOnce;
        session.Backlog.Full += OnBacklogFull;

        try
        {
            await session.ConnectAsync(
                target,
                auth,
                _columns,
                _rows,
                KnownHostsPath,
                question => AskHostKeyInTerminal(question, cancellationToken),
                terminal: _terminalType,
                options: options,
                cancellationToken: cancellationToken);
            _login.End(); // one that was still printing when the login finished

            if (IsClosed || cancellationToken.IsCancellationRequested)
            {
                _bridge.Shell = null;
                await session.DisposeAsync();
                _life.Ended();
                StopBusy();
                if (!IsClosed)
                {
                    ShowMessage("connect cancelled", "Dim");
                    ShowConnectScreen();
                    AfterFailure();
                }

                return false;
            }
        }
        catch (OperationCanceledException)
        {
            await session.DisposeAsync();
            _life.Ended();
            StopBusy();
            if (IsClosed)
            {
                return false;
            }

            ClearBadge();
            SetStatus("not connected", DimBrush);
            ShowMessage("connect cancelled", "Dim");
            ShowConnectScreen();
            AfterFailure();
            return false;
        }
        catch (SshConnectException ex)
        {
            return await ConnectFailedAsync(ex, session);
        }
        catch (Exception ex)
        {
            // An unexpected error ends this tab, not the app with all its other tabs.
            bool expected = ex is InvalidOperationException or IOException or System.Net.Sockets.SocketException;
            if (!expected)
            {
                _ = Faults.Report(ex);
            }

            EndQuestion();
            await session.DisposeAsync();
            StopBusy();
            ForgetRdpPendingSave();
            if (!IsFormShown)
            {
                // Not kept for a later r to send, as in ConnectFailedAsync.
                PasswordField.Clear();
                ProxyPasswordField.Clear();
            }

            if (retrying)
            {
                _retryFailure = new SshConnectException(ex.Message, ex) { Retryable = expected };
                return false;
            }

            _life.Ended();
            SetBadge("failed", BadBrush);
            ShowMessage(ex.Message, "Bad");
            ShowConnectScreen();
            AfterFailure();
            return false;
        }

        _sharedWith = string.Empty;
        _session = session;
        session.AgentSignatureUsed += OnAgentSignatureUsed;
        session.ChannelRefused += OnChannelRefused;
        session.SharedLeft += OnSharedLeft;
        session.ForwardsChanged += OnForwardsChanged;
        _tabForwards = forwards;
        _connectedAt = Stopwatch.GetTimestamp();
        if (!retrying)
        {
            LeaveForwardsGroup();
            _retrySpent = TimeSpan.Zero;
            _retryAttempt = 0;
        }

        if (!_forwardsBaselineSet)
        {
            // A linked tab is compared with the saved session on disk. A Duplicate has a changed copy in memory, and
            // its live changes must still show as unsaved.
            string baselineText = _linkedSession is { Name.Length: > 0 } linked
                ? _savedSessions.FirstOrDefault(saved => string.Equals(saved.Name, linked.Name, StringComparison.OrdinalIgnoreCase))?.Forwards
                    ?? linked.Forwards
                : CurrentForwardsText;
            _forwardsBaseline = CanonicalForwards(baselineText);
            _forwardsBaselineSet = true;
        }

        SendSize(session);
        _life.Connected();
        HasConnected = true;
        StartLatencyTimer();
        ShowPhase();
        ResetActivity();
        RefreshActivityMark();
        StopBusy();
        NoteMissingShell(session);
        StartLoginCommands(session, _loginCommands);
        if (!FormStays)
        {
            PasswordField.Clear();
            _passphraseMode = false;
            ApplyAuthVisibility();
            _formSnapshot = null; // the tab is connected with what the form holds, so Cancel has nothing to put back
        }

        SetTitleParts(session.User, session.Host, session.Port);
        RecordChanged?.Invoke();
        ClearBadge();
        ShowMessage(string.Empty, "Dim");
        AddRecent(target);
        // A reconnect keeps the tab's own Log to File choice. Only a fresh connect takes the form's.
        if (!retrying)
        {
            _logWanted = logWanted;
        }
        _logFailure = string.Empty;
        _clipboardBlocked = false;
        StartLogIfWanted();
        UpdateConnectedStatus();
        TabForwardsChanged?.Invoke();
        CloseConnectedForm();
        if (!IsFormShown)
        {
            FocusTerminalByItself();
        }

        // For a retry after a lost connection (PLAN.md 3.7). A password typed and saved in the same connect counts as
        // saved.
        bool passwordSaved = session.PasswordUsed is { } used && (passwordAsked || !_usedSavedPassword) &&
            string.Equals(SavedPassword(), used.Reveal(), StringComparison.Ordinal);
        bool proxyPasswordSaved = typedProxyPassword &&
            string.Equals(SavedPasswords.Read(proxy!.CredentialTarget), proxyPassword, StringComparison.Ordinal);
        _typedOnceSaved = session.PassphraseUsed is not null || jumpTypedPassphrase ? TypedSecretKind.Passphrase
            : jumpTypedPassword ? TypedSecretKind.Password
            : typedProxyPassword && !proxyPasswordSaved ? TypedSecretKind.ProxyPassword : TypedSecretKind.None;
        _typedSecret = session.PassphraseUsed is null && session.PasswordUsed is not null &&
                       (passwordAsked || !_usedSavedPassword) && !passwordSaved
            ? TypedSecretKind.Password
            : _typedOnceSaved;
        _ = JudgeSavedPasswords(logins, null);
        if (!passwordAsked || passwordSaved)
        {
            _ = _refusedSaved.TryRemove(target, out _);
        }

        ShowSaveOfferIfNeeded(session, passwordAsked && !passwordSaved);
        _loginReuse?.Dispose();
        _loginReuse = session.PassphraseUsed is not null || session.PasswordUsed is not null ||
                      session.JumpPassphraseUsed is not null || session.JumpPasswordUsed is not null
            ? new LoginReuse(
                SavedSession.TargetOf(session.User, session.Host, session.Port),
                LoginReuse.CopyOf(session.PassphraseUsed),
                LoginReuse.CopyOf(session.PasswordUsed),
                jump?.Target,
                LoginReuse.CopyOf(session.JumpPassphraseUsed),
                LoginReuse.CopyOf(session.JumpPasswordUsed))
            : null;
        if (!IsFormShown)
        {
            ProxyPasswordField.Clear();
        }

        // Not when it was the connection before this one that ended late.
        if (_closedInConnect is { } ended && session.HasClosed)
        {
            _closedInConnect = null;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => OnSessionClosed(session, ended)); // after what is waiting for this connect has run
        }

        return true;
    }

    /// <summary>
    /// Makes a tab ready that connects later, maybe in the background. Call it while the tab is selected. A remote
    /// desktop needs its view laid out once, or it cannot take the keyboard.
    /// </summary>
    internal async Task PrepareAsync(SessionProtocol protocol)
    {
        if (protocol == SessionProtocol.Rdp)
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            return;
        }

        await PrepareTerminalAsync();
    }

    private static string KnownHostsPath =>
        Environment.GetEnvironmentVariable("SSH_KNOWN_HOSTS") is { Length: > 0 } path
            ? path
            : Session.DefaultKnownHostsPath;
}
