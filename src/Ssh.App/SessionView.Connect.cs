using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

// An ssh connect, from the form's target to the shell.
public partial class SessionView
{
    /// <summary>The tab is this session's from now on, also when its terminal cannot start. A session without a name is a typed one.</summary>
    internal void Become(SavedSession session)
    {
        ApplySavedSession(session);
        if (session.Name.Length == 0)
        {
            SetLinkedSession(null);
            RecordChanged?.Invoke();
        }

        SetRdpSession(session.Protocol == SessionProtocol.Rdp ? session : null);
        _logWanted = session.Log;
    }

    /// <summary>A named session also links the tab to it.</summary>
    public async Task OpenSavedSessionAsync(SavedSession session, LoginReuse? reuse = null)
    {
        _connectFromForm = false;
        _pendingReuse?.Dispose();
        _pendingReuse = reuse?.Copy();
        Become(session);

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
        _tabForwards = OwnForwards(); // the saved ones, less those a Duplicate leaves to the first tab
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
        if (!_formIsEdit)
        {
            _ = SplitTargetField(); // Enter in the host field has not split it yet
            TakeForm();
        }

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
        _connectCancel?.CancelByUser();
        _dropRdpCertificateQuestion?.Invoke(); // the attempt waits for the answer, not the token
        _dropKeyQuestion?.Invoke();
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
    private bool TryReadConnect(SavedSession wanted, out string target, out SavedSession advanced, out ProxySetting? proxy, out JumpHost? jump)
    {
        advanced = new SavedSession();
        proxy = null;
        jump = null;
        if (!TryTarget(wanted, out target, out string targetError))
        {
            ShowMessage(targetError, "Bad");
            TargetField.Focus();
            return false;
        }

        int fontSize = wanted.FontSize;
        if (fontSize != 0 && fontSize is < AppSettings.MinFontSize or > AppSettings.MaxFontSize)
        {
            ShowMessage($"font size must be {AppSettings.MinFontSize}–{AppSettings.MaxFontSize}", "Bad");
            FontSizeField.Focus();
            return false;
        }

        advanced = wanted with
        {
            ForwardAgent = AppSettings.Current.AgentForwarding && wanted.ForwardAgent,
            ForwardAllAgentKeys = AppSettings.Current.AgentForwarding && wanted.ForwardAgent && wanted.ForwardAllAgentKeys,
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

        return TryReadJump(advanced.Jump, out jump);
    }

    /// <summary>A jump host that cannot be used is named, like a wrong field.</summary>
    private bool TryReadJump(string jumpName, out JumpHost? jump)
    {
        jump = null;
        if (jumpName is { Length: > 0 })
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
        if (!TryFormSettings(out SavedSession wanted))
        {
            return false;
        }

        if (wanted.Protocol == SessionProtocol.Rdp)
        {
            return TryReadRdp(wanted, out _) && TryReadJump(wanted.Jump, out _);
        }

        return TryReadConnect(wanted, out _, out _, out _, out _);
    }

    /// <summary>The settings as a named, checked remote desktop session. If not, the form says why.</summary>
    private bool TryReadRdp(SavedSession wanted, out SavedSession session)
    {
        session = wanted with { Name = wanted.Name.Length > 0 ? wanted.Name : "tab" };
        if (!TryTarget(session, out _, out string error) || !SavedSession.TryValidate(session, _savedSessions.ToList(), out error))
        {
            ShowMessage(error, "Bad");
            return false;
        }

        return true;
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

            // An open question ends with it. Dropped, so the fault is told also when the user had cancelled before it.
            _connectCancel?.End();
            _connectCancel = null;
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

        SavedSession wanted = _own.Form;
        if (_connectFromForm && IsFormShown && !TryFormSettings(out wanted))
        {
            return RefuseConnect();
        }

        if (wanted.Protocol == SessionProtocol.Rdp)
        {
            return TryReadRdp(wanted, out SavedSession rdpSession) ? await ConnectRdpAsync(rdpSession) : RefuseConnect();
        }

        DisposeRdpTunnel();
        _ranRdp = false;

        if (!TryReadConnect(wanted, out string target, out SavedSession advanced, out ProxySetting? proxy, out JumpHost? jump))
        {
            if (!retrying && !IsFormShown)
            {
                StopReconnect(); // the tab ends; with the form open, its reconnect goes on
            }

            return RefuseConnect();
        }

        _font = wanted.Font;
        _fontSize = wanted.FontSize;
        UseTerminalColours(wanted.TerminalColours);
        bool logWanted = retrying ? _logWanted : wanted.Log;

        // AFTER LOGIN lines still waiting on the old shell are dropped.
        _loginCommandsRun?.Cancel();
        _loginCommands = advanced.LoginCommands;

        if (!TryReadProxyPassword(proxy, out string? proxyPassword, out bool typedProxyPassword))
        {
            return false;
        }

        ConnectOptions options = TakeOptions(wanted, advanced, jump, retrying, out List<PortForward> forwards);

        if (!TryMakeLogin(wanted, target, out AuthRequest? auth, out bool usedSavedPassword))
        {
            return false;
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

        _connectCancel?.End();
        ConnectCancel cancel = new();
        _connectCancel = cancel;
        string hostForLogin = wanted.Host;
        string loginUser = target.StartsWith('@') ? string.Empty : target[..target.IndexOf('@')];
        var attempt = new SshAttempt(target, loginUser, LoginLines(hostForLogin, loginUser), cancel)
        {
            UsedSavedPassword = usedSavedPassword,
            Wanted = wanted,
            Auth = auth,
            Jump = jump,
            Proxy = proxy,
            Retrying = retrying,
        };
        CancellationToken cancellationToken = attempt.Cancel.Token;

        ShowSshConnecting(attempt);

        if (await TryPrepareAsync(SessionProtocol.Ssh) is { } problem)
        {
            _life.Ended();
            StopBusy();
            SetBadge("failed", BadBrush);
            SetStatus("not connected", DimBrush);
            ShowMessage(problem, "Bad");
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

        FocusTerminalByItself();

        // Only now, as the session may have been renamed while the terminal was prepared.
        attempt.SavedTarget = SavedPasswordTarget(wanted);

        if (!await WakeFirstAsync(attempt, pendingReuse))
        {
            return false;
        }

        if (proxy is { User.Length: > 0 } && string.IsNullOrEmpty(proxyPassword))
        {
            proxyPassword = await Task.Run(
                () => AskLogin($"Password for proxy {proxy!.User}@{proxy.Host}: ", hidden: true, cancellationToken));
            if (proxyPassword is null)
            {
                return CancelLogin();
            }

            typedProxyPassword = true;
        }

        if (!await AskUserNameAsync(attempt, pendingReuse))
        {
            return false;
        }

        bool reusedPassword = pendingReuse?.GiveTo(attempt.Target, auth, jump) == true;
        if (reusedPassword)
        {
            attempt.UsedSavedPassword = false;
        }

        SetQuestions(attempt, reusedPassword);

        SetJumpQuestions(attempt);

        auth.ProxyPassword = proxyPassword;
        _delegationAsked = auth is { Kind: AuthKind.Kerberos, DelegateKerberos: true };
        var session = MakeSession(attempt, logWanted);

        try
        {
            await session.ConnectAsync(
                attempt.Target,
                auth,
                _columns,
                _rows,
                KnownHostsPath,
                question => AskHostKeyInTerminal(question, cancellationToken),
                terminal: wanted.Terminal,
                options: options,
                cancellationToken: cancellationToken);
            _login.End(); // one that was still printing when the login finished

            // No await from this look to _life.Connected() in TakeSession: a tab closed in between would leave its
            // connection behind.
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
            return EndCancelledConnect();
        }
        catch (SshConnectException ex)
        {
            return await ConnectFailedAsync(attempt, ex, session, pendingReuse);
        }
        catch (Exception ex)
        {
            return await ConnectBrokeAsync(attempt, ex, session);
        }

        TakeSession(session, attempt, forwards, logWanted);

        RememberSecrets(session, attempt, proxyPassword, typedProxyPassword);

        // Not when it was the connection before this one that ended late.
        if (_closedInConnect is { } ended && session.HasClosed)
        {
            _closedInConnect = null;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => OnSessionClosed(session, ended)); // after what is waiting for this connect has run
        }

        return true;
    }

    /// <summary>False when the form asks for it first.</summary>
    private bool TryReadProxyPassword(ProxySetting? proxy, out string? proxyPassword, out bool typedProxyPassword)
    {
        // The typed password wins over the saved one.
        proxyPassword = null;
        typedProxyPassword = false;
        if (proxy is { User.Length: > 0 })
        {
            typedProxyPassword = ProxyPasswordField.Password.Length > 0;
            proxyPassword = typedProxyPassword ? ProxyPasswordField.Password : SavedPasswords.Read(proxy.CredentialTarget);
            if (string.IsNullOrEmpty(proxyPassword) && _connectFromForm)
            {
                ShowAdvanced(true);
                ShowMessage($"enter the password for proxy {proxy.Display}", "Warn");
                AskIn(ProxyPasswordField);
                return false;
            }
        }

        return true;
    }

    private ConnectOptions TakeOptions(SavedSession wanted, SavedSession advanced, JumpHost? jump, bool retrying,
        out List<PortForward> forwards)
    {
        _agentWanted = wanted.ForwardAgent;
        ConnectOptions options = advanced.OptionsWith(AppSettings.Current) with { Jump = jump };
        TakeSavedForwards();
        forwards = [.. options.Forwards];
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
        return options;
    }

    /// <summary>False when the form asks for something first.</summary>
    private bool TryMakeLogin(SavedSession wanted, string target, [NotNullWhen(true)] out AuthRequest? auth,
        out bool usedSavedPassword)
    {
        auth = null;
        usedSavedPassword = false;
        if (target.StartsWith('@') && _connectFromForm)
        {
            // This is PuTTY's "login as:" in the form: Enter then connects with the name.
            ShowMessage("login as: enter the user name", "Warn");
            AskIn(UserField);
            return false;
        }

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
        else if (wanted.Auth == SavedSessionAuth.Kerberos)
        {
            auth = new AuthRequest { Kind = AuthKind.Kerberos, DelegateKerberos = wanted.DelegateKerberos };
        }
        else if (wanted.Auth == SavedSessionAuth.Agent)
        {
            auth = new AuthRequest { Kind = AuthKind.Agent };
        }
        else if (wanted.Auth == SavedSessionAuth.Password)
        {
            // A typed password wins over the linked session's saved one (PLAN.md 2.4). A connect from the form reads
            // the saved one here and asks if there is none. Other connects read it when the server asks.
            string password = PasswordField.Password;
            if (password.Length == 0 && _connectFromForm && SavedPasswordTarget(wanted) is { } saved &&
                SavedPasswords.Read(saved) is { } stored)
            {
                password = stored;
                usedSavedPassword = true;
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
            string keyPath = wanted.KeyPath;
            _keyPath = keyPath;
            auth = new AuthRequest
            {
                Kind = AuthKind.Key,
                KeyPath = keyPath,
                PasswordAfterKeyOnly = _connectFromForm,
            };
        }

        return true;
    }

    private void ShowSshConnecting(SshAttempt attempt)
    {
        ShowTerminalSurface();
        BeginConnect();
        _askedField = null;
        _olderRefusal = string.Empty;
        SetBadge("connecting", AccBrush);
        ShowMessage(string.Empty, "Dim");
        SetStatus($"connecting to {(attempt.Target.StartsWith('@') ? attempt.Target[1..] : attempt.Target)}", DimBrush);
        StartBusy();
    }

    /// <summary>False when the connect has ended.</summary>
    private async Task<bool> WakeFirstAsync(SshAttempt attempt, LoginReuse? pendingReuse)
    {
        CancellationToken cancellationToken = attempt.Cancel.Token;

        // A sleeping host is woken before anything is asked (PLAN.md 3.14).
        string? awake = null;
        try
        {
            (_, string wakeHost, int wakePort) = Session.ParseTarget("probe" + attempt.Target);
            awake = await WakeIfAsleepAsync(attempt.Wanted, wakeHost, wakePort, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return EndCancelledConnect();
        }

        if (awake is not null)
        {
            return await ConnectFailedAsync(attempt, new SshConnectException(awake) { Retryable = true }, null, pendingReuse);
        }

        return true;
    }

    private bool EndCancelledConnect()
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

    private async Task<bool> ConnectFailedAsync(SshAttempt attempt, SshConnectException ex, Session? session,
        LoginReuse? pendingReuse)
    {
        // A question that is still open ends with its connection. Else it takes the next key, and the next connect
        // cannot ask.
        attempt.Cancel.End();
        if (session is not null)
        {
            await session.DisposeAsync();
        }

        if (ex.Retryable && !attempt.PasswordAsked && !IsClosed)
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

        if (!attempt.Retrying) // else RetryAsync decides what comes next
        {
            _life.Ended();
        }

        StopBusy();
        ForgetRdpPendingSave();
        _olderRefusal = ex.OlderWouldHelp ? ex.Message : string.Empty;

        if (JudgeSavedPasswords(attempt.Logins, ex) is { StepAsked: false } failed &&
            ex.Failure is ConnectFailure.Refused or ConnectFailure.PasswordRefused or ConnectFailure.StepRefused or
                ConnectFailure.NotOffered or ConnectFailure.ClosedOverLogin)
        {
            _bridge.Show($"{(failed.Hop is { } hop ? $"jump host {hop.Name}: " : string.Empty)}the server refused the saved password\r\n");
        }

        // A changed key ends the tab, and then asks. The form never stays in the tab. On a retry, RetryAsync does
        // the asking (PLAN.md 2.1). An RDP tab's jump host never gets here.
        if (ex.ChangedHostKey is { } changed)
        {
            EndWithChangedKey(ex, changed, attempt.Retrying);
            return false;
        }

        if (attempt.Retrying)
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
            (attempt.Auth.Kind == AuthKind.Password || attempt.PasswordAsked || ex.Hop is not null) &&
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

        AskAgainInForm(attempt, ex);
        return false;
    }

    private void EndWithChangedKey(SshConnectException ex, ChangedHostKey changed, bool retrying)
    {
        _askedField = null;
        _retryFailure = ex;
        if (FormStays && _formIsEdit)
        {
            // Replace connects with what the tab had, so the form's edits are dropped.
            _rdpSession = _own.Rdp;
            PasswordField.Clear();
            ProxyPasswordField.Clear();
            GatewayPasswordField.Clear();
        }
        else if (IsFormShown)
        {
            TakeForm(); // Replace connects with what was just tried
        }

        HideForm();
        RecordChanged?.Invoke();
        if (!retrying)
        {
            EndWithoutDialog(ex.Message);
            AskReplaceChangedHostKey(changed);
        }
    }

    private void AskAgainInForm(SshAttempt attempt, SshConnectException ex)
    {
        // The connect screen comes first, as a hidden field cannot take the focus.
        ShowConnectScreen();

        if (attempt.Auth.Kind == AuthKind.Key && ex.PasswordAllowed)
        {
            // The key was refused, so the form asks for the password, like ssh(1).
            AuthCombo.SelectedIndex = 1;
            _formFilled = _formFilled with { Auth = SavedSessionAuth.Password, KeyPath = string.Empty };
            SetBadge("failed", BadBrush);
            ShowMessage($"{ex.Message} · enter the password", "Warn");
            SetStatus("not connected", DimBrush);
            AskIn(PasswordField);
        }
        else if (attempt.Auth.Kind == AuthKind.Key && ex.KeyPath is { Length: > 0 } barKey)
        {
            _keyPath = barKey;
            EnterPassphraseMode();
            ShowMessage(ex.Message, "Warn");
            SetBadge("failed", BadBrush);
            SetStatus("not connected", DimBrush);
        }
        else
        {
            SetBadge("failed", BadBrush);
            ShowMessage(
                attempt.UsedSavedPassword && ex is { Failure: ConnectFailure.PasswordRefused, Hop: null }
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
            else if (_passphraseMode || attempt.Auth.Kind == AuthKind.Password)
            {
                // A refused password or a wrong passphrase is typed again right away.
                PasswordField.SelectAll();
                AskIn(PasswordField);
            }

            SetStatus("not connected", DimBrush);
        }

        AfterFailure();
    }

    /// <summary>False when the connect has ended.</summary>
    private async Task<bool> AskUserNameAsync(SshAttempt attempt, LoginReuse? pendingReuse)
    {
        CancellationToken cancellationToken = attempt.Cancel.Token;
        JumpHost? jump = attempt.Jump;
        ProxySetting? proxy = attempt.Proxy;
        string hostForLogin = attempt.Wanted.Host;

        // The user name is asked for before the connection opens, so a plain TCP connect first settles whether the port
        // answers.
        if (!_connectFromForm && attempt.User.Length == 0 && jump is null && proxy is null)
        {
            var (_, probeHost, probePort) = Session.ParseTarget("probe" + attempt.Target);
            string? unreachable = await Session.ProbeAsync(probeHost, probePort, Session.ProbeTimeout, cancellationToken);
            if (unreachable is not null)
            {
                return await ConnectFailedAsync(attempt, new SshConnectException(unreachable) { Retryable = true }, null, pendingReuse);
            }
        }

        if (!_connectFromForm && attempt.User.Length == 0)
        {
            _bridge.Show(LoginLines(hostForLogin, string.Empty));
            do
            {
                string? asked = await Task.Run(() => AskLogin("Username: ", hidden: false, cancellationToken));
                if (asked is null)
                {
                    return CancelLogin();
                }

                string name = asked.Trim();
                if (name.Length == 0)
                {
                    continue;
                }

                attempt.Named(name, LoginLines(hostForLogin, name));
            }
            while (attempt.User.Length == 0);

            _own = _own with { Form = _own.Form with { User = attempt.User }, Filled = _own.Filled with { User = attempt.User } };

            _login.Named(attempt.Own.Lines);
        }

        return true;
    }

    private void SetQuestions(SshAttempt attempt, bool reusedPassword)
    {
        AuthRequest auth = attempt.Auth;
        CancellationToken cancellationToken = attempt.Cancel.Token;

        // The server's keyboard-interactive prompts are asked in this tab's terminal, also when the form started the
        // connect.
        auth.AskKeyboardPrompt = text => AskTimed(text, hidden: true, cancellationToken);
        auth.AskEchoedPrompt = text => AskTimed(text, hidden: false, cancellationToken);

        auth.ShowLoginText = ShowServerText;
        auth.LoggedIn = _login.End;

        // The password was typed in the form before a Replace, so the terminal says when it is sent.
        bool typedBefore = !_connectFromForm && auth.Kind == AuthKind.Password &&
            !string.IsNullOrEmpty(auth.Password) && !reusedPassword;
        auth.MaySendPassword = key =>
        {
            bool? may = MaySendPassword(key, attempt.Target, attempt.Own.Lines, cancellationToken);
            if (may == true && typedBefore)
            {
                _login.Say("Password: \r\n", attempt.Own.Lines);
            }
            else if (may == false && auth.AskPassword is null)
            {
                // The form's password is held back, so the terminal asks for one, as for any other login.
                attempt.UsedSavedPassword = false;
                auth.AskPassword = _ => AskThePassword("Password: ");
                auth.AskPasswordPrompt = text => AskThePassword(TerminalQuestion(text), serversWords: true);
            }

            return may;
        };

        string? AskThePassword(string question, bool serversWords = false)
        {
            attempt.PasswordAsked = true;
            SuspendDialogForPrompt();
            if (_dialogSuspendedForPrompt)
            {
                FocusTerminalOnUi();
            }

            try
            {
                return AskLogin(question, hidden: true, cancellationToken, attempt.Own.Lines, serversWords);
            }
            finally
            {
                ResumeDialogAfterPrompt();
            }
        }

        if (!_connectFromForm)
        {
            auth.AskPassphrase = (name, tries) => AskLogin(
                tries == 0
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
            auth.SavedPassword = attempt.SavedPassword;
            KeepSavedPasswordRules(attempt.Own, auth, () =>
            {
                attempt.UsedSavedPassword = true;
                _login.Say((auth.WhySavedPassword is { Length: > 0 } why ? why : "Password: ") + "\r\n", attempt.Own.Lines);
            });
        }
    }

    private void SetJumpQuestions(SshAttempt attempt)
    {
        CancellationToken cancellationToken = attempt.Cancel.Token;
        JumpHost? jump = attempt.Jump;

        // Every hop of a chain asks its own login, nearest first (PLAN.md 3.9).
        for (JumpHost? hop = jump; hop is not null; hop = hop.Via)
        {
            // The jump host's login asks in this terminal first, also on a form connect, as it has no form (PLAN.md
            // 3.9). A saved password is used without asking.
            (string jumpLoginUser, string jumpLoginHost, _) = Session.ParseTarget(hop.Target);
            var login = new SavedLogin(hop.Target, hop) { Lines = LoginLines(jumpLoginHost, jumpLoginUser) };
            attempt.AddHop(login);

            hop.Auth.AskPassphrase = (name, tries) =>
            {
                attempt.JumpTypedPassphrase = true;
                SuspendDialogForPrompt();
                FocusTerminalOnUi();
                try
                {
                    return AskLogin(
                        tries == 0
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
                attempt.JumpTypedPassword = true;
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
    }

    private Session MakeSession(SshAttempt attempt, bool logWanted)
    {
        CancellationToken cancellationToken = attempt.Cancel.Token;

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

        return session;
    }

    private async Task<bool> ConnectBrokeAsync(SshAttempt attempt, Exception ex, Session session)
    {
        // An unexpected error ends this tab, not the app with all its other tabs.
        bool expected = ex is InvalidOperationException or IOException or System.Net.Sockets.SocketException;
        if (!expected)
        {
            _ = Faults.Report(ex);
        }

        attempt.Cancel.End();
        await session.DisposeAsync();
        StopBusy();
        ForgetRdpPendingSave();
        if (!IsFormShown)
        {
            // Not kept for a later r to send, as in ConnectFailedAsync.
            PasswordField.Clear();
            ProxyPasswordField.Clear();
        }

        if (attempt.Retrying)
        {
            _retryFailure = new SshConnectException(ex.Message, ex) { Retryable = expected };
            return false;
        }

        _life.Ended();
        SetBadge("failed", BadBrush);
        SetStatus("not connected", DimBrush);
        ShowMessage(ex.Message, "Bad");
        ShowConnectScreen();
        AfterFailure();
        return false;
    }

    private void TakeSession(Session session, SshAttempt attempt, List<PortForward> forwards, bool logWanted)
    {
        bool retrying = attempt.Retrying;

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
            _formIsEdit = false;
            if (IsFormShown)
            {
                TakeForm(); // the tab is connected with what the form holds, so Cancel has nothing to put back
            }
        }

        SetTitleParts(session.User, session.Host, session.Port);
        RecordChanged?.Invoke();
        ClearBadge();
        ShowMessage(string.Empty, "Dim");
        AddRecent(attempt.Target);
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
    }

    private void RememberSecrets(Session session, SshAttempt attempt, string? proxyPassword, bool typedProxyPassword)
    {
        ProxySetting? proxy = attempt.Proxy;
        JumpHost? jump = attempt.Jump;

        // For a retry after a lost connection (PLAN.md 3.7). A password typed and saved in the same connect counts as
        // saved.
        bool passwordSaved = session.PasswordUsed is { } used && (attempt.PasswordAsked || !attempt.UsedSavedPassword) &&
            string.Equals(attempt.SavedPassword(), used.Reveal(), StringComparison.Ordinal);
        bool proxyPasswordSaved = typedProxyPassword &&
            string.Equals(SavedPasswords.Read(proxy!.CredentialTarget), proxyPassword, StringComparison.Ordinal);
        _typedOnceSaved = session.PassphraseUsed is not null || attempt.JumpTypedPassphrase ? TypedSecretKind.Passphrase
            : attempt.JumpTypedPassword ? TypedSecretKind.Password
            : typedProxyPassword && !proxyPasswordSaved ? TypedSecretKind.ProxyPassword : TypedSecretKind.None;
        _typedSecret = session.PassphraseUsed is null && session.PasswordUsed is not null &&
                       (attempt.PasswordAsked || !attempt.UsedSavedPassword) && !passwordSaved
            ? TypedSecretKind.Password
            : _typedOnceSaved;
        _ = JudgeSavedPasswords(attempt.Logins, null);
        if (!attempt.PasswordAsked || passwordSaved)
        {
            _ = _refusedSaved.TryRemove(attempt.Target, out _);
        }

        ShowSaveOfferIfNeeded(session, attempt.PasswordAsked && !passwordSaved);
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
    }

    private static string KnownHostsPath =>
        Environment.GetEnvironmentVariable("SSH_KNOWN_HOSTS") is { Length: > 0 } path
            ? path
            : Session.DefaultKnownHostsPath;
}
