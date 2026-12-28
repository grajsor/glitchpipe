using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>A tab as a remote desktop: its connect, its end and what it says meanwhile (PLAN.md 3.13).</summary>
public partial class SessionView
{
    private RdpPendingSave? _rdpPendingSave;

    /// <summary>What a remote desktop asks in dialogs: its login, and its jump host's key and logins.</summary>
    private readonly RdpQuestions _rdpQuestions;
    private bool _rdpLoginSave;
    private RdpGatewayLogin? _rdpGatewayLogin;
    private RdpView? _rdpView;

    /// <summary>The way through the jump host; null for a computer that is reached without one.</summary>
    private RdpTunnel? _rdpTunnel;
    private bool _rdpCertificatePinned;
    private bool _rdpClipboard;
    private SavedSession? _rdpSession;

    /// <summary>What the tab last connected as, or tried to; null before that. The form may say the other protocol by now.</summary>
    private bool? _ranRdp;
    private bool? _ranRdpBeforeForm; // as Edit Session… opened the form: a Connect in it may have tried the other one

    /// <summary>This view's connection is in the taskbar's Recent list: one connection counts once.</summary>
    private bool _rdpRecorded;

    /// <summary>The ended RDP attempt's own message, for the card's text (not the status line's).</summary>
    private string _rdpEndReason = string.Empty;
    private bool _rdpEndFromControl;

    /// <summary>Takes the open certificate question away, unanswered: the attempt it belongs to has ended, or is cancelled.</summary>
    private Action? _dropRdpCertificateQuestion;

    /// <summary>The ended card's port check, cancelled by Reconnect, Edit Session…, a new connect and disposal.</summary>
    private CancellationTokenSource? _rdpCauseCheck;
    private string _rdpConnectedStatus = string.Empty;
    private Brush _rdpConnectedBrush = Brushes.Gray;
    private (int Milliseconds, DateTime At)? _rdpReported;

    // The RDP password waiting for the server to confirm the logon before it
    // is written to Credential Manager (PLAN.md 3.13).
    private sealed record RdpPendingSave(string Target, ProtectedSecret Password);

    /// <summary>
    /// The gateway's password typed in the dialog (PLAN.md 3.13): it waits there while the computer's is asked, and goes
    /// once the desktop is there or the attempt has ended.
    /// </summary>
    private sealed record RdpGatewayLogin(string Target, ProtectedSecret Password, bool Save);

    /// <summary>
    /// The card's text as runs: plain text in the card's own colour, and in Windows' text each
    /// list item's digits in white and its <c>)</c> in the accent (PLAN.md 3.13).
    /// </summary>
    private void ShowRdpEndedText(string text, bool fromControl)
    {
        RdpEndedText.Inlines.Clear();
        foreach ((string run, ReasonPart part) in fromControl ? ReasonText.Parts(ReasonText.ForCard(text)) : [(text, ReasonPart.Plain)])
        {
            if (part != ReasonPart.Plain)
            {
                RdpEndedText.Inlines.Add(new Run(run)
                {
                    Foreground = (Brush)FindResource(part == ReasonPart.Number ? "Bright" : "Acc"),
                });
                continue;
            }

            string[] lines = run.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    RdpEndedText.Inlines.Add(new LineBreak());
                }

                string line = lines[i].TrimEnd('\r');
                if (line.Length > 0)
                {
                    RdpEndedText.Inlines.Add(new Run(line));
                }
            }
        }
    }

    /// <summary>
    /// The direct RDP tab's port check after a failed end: its result is the
    /// card's cause line. A late result never lands on another attempt's card.
    /// </summary>
    private async void StartRdpCauseCheck(string host, int port)
    {
        CancelRdpCauseCheck();
        var check = new CancellationTokenSource();
        _rdpCauseCheck = check;
        string? cause = await Session.ProbeAsync(host, port, Session.ProbeTimeout, check.Token);
        if (cause is null || !ReferenceEquals(_rdpCauseCheck, check) || _life.Phase != TabPhase.Ended)
        {
            return;
        }

        RdpEndedCause.Text = cause;
        RdpEndedCause.Visibility = Visibility.Visible;
    }

    private void CancelRdpCauseCheck()
    {
        _rdpCauseCheck?.Cancel();
        _rdpCauseCheck?.Dispose();
        _rdpCauseCheck = null;
        RdpEndedCause.Text = string.Empty;
        RdpEndedCause.Visibility = Visibility.Collapsed;
    }

    /// <summary>Escape leaves the card; the status line's buttons stay (PLAN.md 3.13).</summary>
    private void RdpEndedCard_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        RdpEndedCard.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void ShowRdpSurface(RdpView view)
    {
        if (_dialog is null)
        {
            ConnectScreen.Visibility = Visibility.Collapsed;
        }

        TerminalCard.Visibility = Visibility.Collapsed;
        RdpHost.Content = view;
        RdpCard.Visibility = Visibility.Visible;
        RdpCard.UpdateLayout();
    }

    /// <summary>An RDP connect cancelled before its control started: the tab ends, and its tunnel with it.</summary>
    private bool EndCancelledRdp()
    {
        if (!IsClosed)
        {
            _life.Ended();
            ClearBadge();
            ShowMessage("connect cancelled", "Dim");
            SetStatus("not connected", DimBrush);
            ShowConnectScreen();
            DisposeRdpTunnel();
        }

        return false;
    }

    /// <summary>
    /// Asks for an RDP user and password in the modal dialog, or waits for the
    /// tab to be shown when it is in the background (PLAN.md 3.13, goal 10).
    /// </summary>
    private void AskRdpLogin(SavedSession session, string? message, bool save = false, bool gateway = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (IsClosed)
        {
            return;
        }

        _rdpSession = session;
        _rdpQuestions.AskLogin(new RdpLoginRequest(session, message, save, gateway));
    }

    /// <summary>The user whose password the login page can keep; looked up as it is shown, after a rename that came while it waited.</summary>
    internal string? RdpLoginSavedFor(RdpLoginRequest request) =>
        request.Gateway ? SavedGatewayUser(request.Session)
            : SavedRdpPasswordUser(request.Session with { Jump = _rdpSession?.Jump ?? request.Session.Jump });

    /// <summary>The login page was answered: connect with it.</summary>
    internal void RdpLoginAnswered(RdpLoginRequest request, string user, string password, bool save)
    {
        SavedSession session = request.Session;
        _life.Paused(); // after a refused password it was ended, with its buttons and the card
        ShowPhase();
        if (request.Gateway)
        {
            SavedSession through = session with { Rdp = session.Rdp with { GatewayUser = user } };
            ForgetRdpGatewayLogin();
            _rdpGatewayLogin = new RdpGatewayLogin(through.GatewayCredentialTarget, new ProtectedSecret(password), save);
            _ = ConnectRdpAsync(through);
            return;
        }

        _rdpLoginSave = save;
        // A login that waited through a rename still held the old jump host.
        _ = ConnectRdpAsync(session with { User = user, Jump = _rdpSession?.Jump ?? session.Jump }, password);
    }

    /// <summary>The window came forward: what waited for that opens.</summary>
    internal void ShowWaitingPages() => _rdpQuestions.ShowWaiting();

    /// <summary>Activates an open RDP login dialog instead of the disabled window under it.</summary>
    internal bool ActivateRdpLogin() => _rdpQuestions.ActivateLogin();

    /// <summary>The user whose password at <paramref name="session"/>'s gateway the linked session can keep; null when it can keep none.</summary>
    private string? SavedGatewayUser(SavedSession session) =>
        _linkedSession is { Name.Length: > 0, Rdp.GatewayUser.Length: > 0 } linked &&
        string.Equals(linked.Rdp.GatewayAddress, session.Rdp.GatewayAddress, StringComparison.OrdinalIgnoreCase) ? linked.Rdp.GatewayUser : null;

    /// <summary>The name of the password that <paramref name="session"/>'s gateway gets: its own user's, else the computer's.</summary>
    private string GatewayLoginTarget(SavedSession session) =>
        session.GatewayCredentialTarget is { Length: > 0 } own ? own : CredentialTargetOf(session);

    private void ForgetRdpGatewayLogin()
    {
        _rdpGatewayLogin?.Password.Dispose();
        _rdpGatewayLogin = null;
    }

    /// <summary>
    /// The desktop is there, so the gateway took its login: a ticked password is saved, unless it was another login that
    /// it took, from Windows' own window. What the connected line says when it was not saved; empty when it was or there
    /// was nothing to save.
    /// </summary>
    private string SaveRdpGatewayPassword()
    {
        try
        {
            bool refused = _rdpView is { GatewayRefusedLogin: true };
            if (_rdpSession is { } session)
            {
                // The computer's own login, when the gateway gets that one, may still be right for the computer.
                if (refused && session.GatewayCredentialTarget.Length > 0)
                {
                    _refusedSaved[session.GatewayCredentialTarget] = SavedPasswords.Writes;
                }
                else
                {
                    _ = _refusedSaved.TryRemove(GatewayLoginTarget(session), out _);
                }
            }

            if (_rdpGatewayLogin is not { Save: true } login)
            {
                return string.Empty;
            }

            if (refused)
            {
                return " · gateway password not saved: the gateway refused it";
            }

            SavedSessionLoadResult now = _savedStore.Read(); // one that cannot be read just now says nothing against it
            if (now.Error is null && !now.Sessions.Any(item => string.Equals(item.GatewayCredentialTarget, login.Target, StringComparison.OrdinalIgnoreCase)))
            {
                return " · gateway password not saved: the saved session was changed meanwhile";
            }

            SavedPasswords.Write(login.Target, login.Password.Reveal());
            return string.Empty;
        }
        catch (Win32Exception ex)
        {
            return $" · gateway password not saved: {ex.Message}";
        }
        finally
        {
            ForgetRdpGatewayLogin();
        }
    }

    /// <summary>
    /// An RDP connect that threw must not leave the tab "connecting" for good:
    /// the guard inside refuses every later attempt then, with no way out but
    /// closing the tab (vetting A-8).
    /// </summary>
    private async Task<bool> ConnectRdpAsync(SavedSession session, string? typedPassword = null)
    {
        try
        {
            return await ConnectRdpAsyncCore(session, typedPassword).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ReportFault(ex);
            if (IsConnected)
            {
                return false;
            }

            // End it as a failed connect does: status line, tunnel and badge,
            // and "connecting" cleared; nothing is rethrown (T-10).
            OnRdpEnded(new RdpEnd(ex.Message.ReplaceLineEndings(" "), Failed: true));
            return false;
        }
    }

    /// <summary>
    /// Opens an rdp session in this tab. It uses the session's saved password;
    /// the form's user/password asking is added with the rdp form fields.
    /// </summary>
    private async Task<bool> ConnectRdpAsyncCore(SavedSession session, string? typedPassword)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (IsConnecting || IsConnected)
        {
            return false;
        }

        // Every connect decides this for itself: the same tab may be handed a
        // direct session after a pinned one through a jump host, and level 0
        // must never carry over to a connection the app did not check.
        _rdpCertificatePinned = false;
        _rdpSession = session;
        _ranRdp = true;
        (string user, string domain) = RdpDisplay.SplitUser(session.User);
        if (user.Length == 0 && _connectFromForm)
        {
            // No save choice from a dialog is carried into a later connect under a
            // different user.
            _rdpLoginSave = false;
            ShowMessage("login as: enter the user name", "Warn");
            ShowConnectScreen();
            AskIn(UserField);
            DisposeRdpTunnel();
            return false;
        }

        // The jump host's address is in the name of the saved password (PLAN.md 3.13):
        // both from the same reading of the file.
        if (session.Jump.Length > 0)
        {
            LoadSavedSessions();
        }

        // A login that the gateway refused is asked for, not sent again: its own, or the computer's when it gets that one.
        string gatewayTarget = session.GatewayCredentialTarget;
        bool gatewayRefused = session.Rdp.Gateway.Length > 0 &&
            _refusedSaved.TryGetValue(GatewayLoginTarget(session), out int writes) && writes == SavedPasswords.Writes;
        bool sameRefused = gatewayRefused && gatewayTarget.Length == 0;

        // A typed password wins; otherwise only a linked saved session's
        // password is used, and only while the form has its target.
        string? credentialTarget = SavedRdpPasswordTarget(session);
        string password = PasswordField.Password.Length > 0
            ? PasswordField.Password
            : typedPassword ?? string.Empty;
        if (password.Length == 0 && credentialTarget is not null && !sameRefused)
        {
            password = SavedPasswords.Read(credentialTarget) ?? string.Empty;
        }

        // A saved session without a user asks in the login dialog, never fails
        // (PLAN.md 3.13, review F043): no password means the dialog comes.
        if (user.Length == 0)
        {
            password = string.Empty;
        }

        // The form's own password question comes before anything is opened.
        if (password.Length == 0 && _connectFromForm)
        {
            ShowMessage("enter password", "Warn");
            ShowConnectScreen();
            AskIn(PasswordField);
            DisposeRdpTunnel();
            return false;
        }

        // A gateway with a user of its own needs that one's password: typed, else the saved one, as a proxy does.
        string gatewayPassword = string.Empty;
        if (gatewayTarget.Length > 0)
        {
            gatewayPassword = GatewayPasswordField.Password.Length > 0 ? GatewayPasswordField.Password
                : _rdpGatewayLogin is { } typed && string.Equals(typed.Target, gatewayTarget, StringComparison.OrdinalIgnoreCase) ? typed.Password.Reveal()
                : gatewayRefused ? string.Empty
                : SavedPasswords.Read(gatewayTarget) ?? string.Empty;
            if (gatewayPassword.Length == 0 && _connectFromForm)
            {
                ShowAdvanced(true);
                ShowMessage($"enter the password for gateway {session.Rdp.Gateway}", "Warn");
                ShowConnectScreen();
                AskIn(GatewayPasswordField);
                DisposeRdpTunnel();
                return false;
            }
        }

        bool savePassword = _rdpLoginSave && session.Name.Length > 0 && user.Length > 0;
        _rdpLoginSave = false;

        // The attempt begins: an end it comes to is shown with its own reason, not
        // the last one's. Its token is a fresh one: Cancel in the tab, and Escape,
        // end it wherever it is (V13).
        _rdpEndReason = string.Empty;
        _connectCancel?.Dispose();
        _connectCancel = new CancellationTokenSource();
        CancellationToken cancel = _connectCancel.Token;

        // The jump host is looked up before the tab says it is connecting: a
        // missing or non-ssh jump is an answer, not a connection attempt.
        JumpHost? jump = null;
        var logins = new List<SavedLogin>(); // the jump hosts', nearest first
        if (session.Jump.Length > 0)
        {
            if (_savedSessions.FirstOrDefault(item => string.Equals(item.Name, session.Jump, StringComparison.OrdinalIgnoreCase)) is not { } jumpSession)
            {
                ShowMessage($"jump host {session.Jump} is not a saved session", "Bad");
                ShowConnectScreen();
                DisposeRdpTunnel();
                return false;
            }

            if (!session.TryAsJump(_savedSessions, out jump, out string jumpError) || jump is null)
            {
                ShowMessage(jumpError, "Bad");
                ShowConnectScreen();
                DisposeRdpTunnel();
                return false;
            }

            if (!await KeyPathsAllowedAsync(null, jump))
            {
                _life.Ended();
                ShowConnectScreen();
                DisposeRdpTunnel();
                return false;
            }

            // Every hop of a chain asks in this dialog, nearest first (D16):
            // the jump host has no form and no terminal, so its password, an
            // encrypted key's passphrase and what its server asks besides (a
            // code) are asked in this tab's dialog, before the target's own
            // (PLAN.md 3.9, spec goal 2).
            for (JumpHost? next = jump; next is not null; next = next.Via)
            {
                JumpHost hop = next;
                var login = new SavedLogin(hop.Target, hop);
                logins.Insert(0, login);
                string? refused = null;
                hop.Auth.AskPassword = _ => AskServersQuestion(null);
                hop.Auth.AskPasswordPrompt = text => AskServersQuestion(text);
                hop.Auth.AskPassphrase = (name, attempt) => _rdpQuestions.AskJumpLogin(done => new(hop, attempt, done) { Key = name }, cancel);
                hop.Auth.AskKeyboardPrompt = text => AskServersQuestion(text);
                hop.Auth.AskEchoedPrompt = text => AskServersQuestion(text, echoed: true);
                hop.Auth.LoggedIn = () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, _rdpQuestions.EndObsoleteJumpLogin);
                hop.Auth.TryRefused = what => refused = SavedPasswordRefused(login) ? "the server refused the saved password" : $"the server refused {what}";
                hop.Auth.MaySendPassword = key =>
                {
                    bool held = NewHostKeys.Holds(key);
                    if (held)
                    {
                        (_, string host, int port) = Session.ParseTarget(hop.Target);
                        refused = $"the host key of {Session.DisplayHost(host, port)} is new · the saved password is not sent by itself";
                    }

                    return !held; // then the page asks for it: there is no terminal for a y/n question
                };
                KeepSavedPasswordRules(login, hop.Auth);

                // The first page after a refusal, or after a password that is held back, says it.
                string? AskServersQuestion(string? question, bool echoed = false)
                {
                    string? said = refused;
                    refused = null;
                    return _rdpQuestions.AskJumpLogin(done => new(hop, 0, done) { Refused = said, Question = question, Echoed = echoed }, cancel);
                }
            }
        }

        // A sleeping direct host is woken before its login is asked (PLAN.md 3.14).
        if (session.IsDirect && session.WakeMac.Length > 0)
        {
            ShowConnecting(); // the look whether it is awake takes seconds
            string? awake;
            try
            {
                awake = await WakeIfAsleepAsync(session, session.Host, session.Port, cancel);
                cancel.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                return EndCancelledRdp();
            }

            if (awake is not null)
            {
                OnRdpEnded(new RdpEnd(awake, Failed: true));
                return false;
            }
        }

        // The gateway comes first on the way, so its login is asked first.
        if (gatewayTarget.Length > 0 && gatewayPassword.Length == 0)
        {
            _life.Paused();
            ShowPhase();
            ClearBadge();
            DisposeRdpTunnel();
            AskRdpLogin(session, gatewayRefused ? RdpLifecycle.GatewayRefused : null, gateway: true);
            return false;
        }

        // Without a jump host and without a password there is nothing to
        // contact: ask the target's login before the tab says it is connecting.
        if (jump is null && password.Length == 0)
        {
            _life.Paused(); // the wake step had begun the connect
            ShowPhase();
            ClearBadge();
            DisposeRdpTunnel();
            AskRdpLogin(session, sameRefused ? RdpLifecycle.GatewayRefused : null);
            return false;
        }

        // The user and jump checks passed. The tunnel can take seconds, so the
        // tab shows the attempt now: a second click cannot start a second
        // tunnel, and a closed tab is caught after the await.
        ShowConnecting();
        void ShowConnecting()
        {
            BeginConnect();
            _askedField = null;
            SetBadge("connecting", AccBrush);
            ShowMessage(string.Empty, "Dim");
            SetStatus(
                jump is not null ? $"connecting to {session.Host} via {session.Jump}"
                    : session.Rdp.Gateway.Length > 0 ? $"connecting to {session.Host} via gateway {session.Rdp.Gateway}"
                    : $"connecting to {session.Host}",
                DimBrush);
        }

        string connectHost = session.Host;
        int connectPort = session.Port;
        RdpTunnel? tunnel = null;
        if (jump is not null)
        {
            RdpTunnelFor wanted = RdpTunnelFor.Of(session, jump);
            if (_rdpTunnel is { IsConnected: true } kept && kept.LeadsTo == wanted)
            {
                // The target's login was answered after the tunnel opened: keep it.
                tunnel = kept;
                connectHost = "127.0.0.1";
                connectPort = kept.Port;
            }
            else
            {
                DisposeRdpTunnel();
                var opening = new Session { IsOnScreen = () => _isShown, LoginWaits = LoginTurnLine(cancel) };
                try
                {
                    // Off the UI thread: the passphrase page waits for an answer, and
                    // a blocked UI thread could never open it (Review Focus 1).
                    _rdpQuestions.JumpMayAsk();
                    try
                    {
                        connectPort = await Task.Run(() => opening.OpenTunnelAsync(
                            jump,
                            session.Host,
                            session.Port,
                            KnownHostsPath,
                            question => _rdpQuestions.AskHostKey(question, cancel),
                            new ConnectOptions { KeepAlive = session.OptionsWith(AppSettings.Current).KeepAlive },
                            cancel));
                    }
                    finally
                    {
                        _rdpQuestions.JumpDone(); // a question that is still open ends with its connection
                    }

                    connectHost = "127.0.0.1";
                    tunnel = new RdpTunnel(opening, wanted, connectPort, $"{jump.Name} (:{connectPort})");
                    _ = JudgeSavedPasswords(logins, null);
                }
                catch (OperationCanceledException)
                {
                    await DisposeSessionAsync(opening);
                    if (IsClosed)
                    {
                        return false; // the tab was closed meanwhile: nothing of it is shown or opened again
                    }

                    _life.Ended();
                    ClearBadge();
                    ShowMessage("connect cancelled", "Dim");
                    SetStatus("not connected", DimBrush);
                    ShowConnectScreen();
                    return false;
                }
                catch (SshConnectException ex)
                {
                    await DisposeSessionAsync(opening);
                    if (IsClosed)
                    {
                        return false;
                    }

                    _life.Ended();
                    ClearBadge();
                    _ = JudgeSavedPasswords(logins, ex);
                    if (ex.Cancelled)
                    {
                        // Cancel/Escape at the jump host's password page ends the
                        // tab as any cancelled login (PLAN.md 3.9).
                        CancelLogin();
                        return false;
                    }

                    if (cancel.IsCancellationRequested && ex.InnerException is OperationCanceledException)
                    {
                        // The connect was cancelled underneath an exception that
                        // wrapped it: same answer as the direct case.
                        ShowMessage("connect cancelled", "Dim");
                        SetStatus("not connected", DimBrush);
                        ShowConnectScreen();
                        return false;
                    }

                    SetStatus("not connected", DimBrush);
                    ShowMessage(ex.Message, "Bad");
                    ShowConnectScreen();
                    return false;
                }
                catch (Exception)
                {
                    // Anything else (a bug's NullReferenceException, an
                    // ObjectDisposedException) still closes the half-built
                    // tunnel and its jump connections; ConnectRdpAsync then
                    // ends the attempt (F345-2).
                    await DisposeSessionAsync(opening);
                    throw;
                }
            }
        }
        else
        {
            DisposeRdpTunnel();
        }

        if (IsClosed)
        {
            // The tab closed while the jump host connected: the tunnel is
            // stored nowhere, so it is disposed and the dead tab's UI is left alone.
            if (tunnel is not null)
            {
                await DisposeSessionAsync(tunnel.Session);
            }

            return false;
        }

        if (tunnel is not null && !ReferenceEquals(tunnel, _rdpTunnel))
        {
            _rdpTunnel = tunnel;
            tunnel.Watch(OnRdpTunnelLost);
        }

        if (cancel.IsCancellationRequested)
        {
            return EndCancelledRdp(); // just as the tunnel was there
        }

        if (password.Length == 0)
        {
            // The target's login waits with the tab free and its tunnel kept.
            _life.Paused();
            ShowPhase();
            ClearBadge();
            AskRdpLogin(session, message: null);
            return false;
        }

        _rdpClipboard = session.Rdp.Clipboard;
        bool credSsp = false;

        if (jump is not null)
        {
            // The control would check 127.0.0.1, so the tab checks the real
            // target itself through the tunnel while the control is not
            // connected (PLAN.md 3.13).
            RdpProbeResult read = await RdpProbe.ReadAsync(connectPort, session.Host, cancel);
            credSsp = read.CredSsp;

            // With its tunnel gone the attempt has ended, and the tab may be in its next one.
            if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
            {
                return false;
            }

            if (cancel.IsCancellationRequested)
            {
                return EndCancelledRdp();
            }

            RdpPinResult pin = await RdpPinCheck.RunAsync(
                read,
                session,
                jump,
                new RdpPins(RdpPins.DefaultPath),
                (question, action) => AskRdpCertificateAsync($"{TabTitle}: {question}", action),
                () => !IsClosed && ReferenceEquals(tunnel, _rdpTunnel),
                cancel);
            if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
            {
                return false; // as above
            }

            if (cancel.IsCancellationRequested)
            {
                return EndCancelledRdp();
            }

            if (pin.Answer == RdpPinAnswer.Ended)
            {
                OnRdpEnded(new RdpEnd(pin.Reason, Failed: true));
                return false;
            }

            if (pin.Answer == RdpPinAnswer.Stopped)
            {
                return false;
            }

            _rdpCertificatePinned = pin.Answer == RdpPinAnswer.Pinned;

            // The probe and the question wait: the jump may have dropped
            // meanwhile, and its loopback port gone to anything. The password
            // never goes to it (review F014).
            if (tunnel is not { IsConnected: true })
            {
                OnRdpEnded(new RdpEnd("the jump host's connection closed", Failed: true));
                return false;
            }
        }

        (string gatewayUser, string gatewayDomain) = gatewayTarget.Length > 0 ? RdpDisplay.SplitUser(session.Rdp.GatewayUser) : (user, domain);
        var connection = new RdpConnection(connectHost, connectPort, user, domain, password, session.Rdp, default)
        {
            CertificateVerified = _rdpCertificatePinned,
            CredSspOnly = credSsp,
            GatewayUser = gatewayUser,
            GatewayDomain = gatewayDomain,
            GatewayPassword = gatewayTarget.Length > 0 ? gatewayPassword : password,
        };
        if (RdpControl.RdpServerProblem() is { } controlProblem)
        {
            _life.Ended();
            ClearBadge();
            ShowMessage(controlProblem, "Bad");
            ShowConnectScreen();
            DisposeRdpTunnel();
            return false;
        }

        _rdpSession = session;
        RecordChanged?.Invoke(); // with the user its login asked for
        var view = new RdpView();
        view.StatusChanged += OnRdpStatus;
        view.RoundTripMeasured += OnRdpRoundTrip;
        view.Ended += OnRdpControlEnded;
        view.LoggedOn += OnRdpLoggedOn;
        view.LogonAssumed += OnRdpLogonAssumed;
        view.DesktopShown += GiveDesktopKeyboard;
        view.DesktopLeft += HoldDesktopKeyboard;
        RdpView? previous = _rdpView;
        _rdpView = view;
        _rdpRecorded = false;
        view.FullScreenRequested += on => FullScreenRequested?.Invoke(on);
        view.LeaveRequested += side => LeaveRequested?.Invoke(side);
        ShowRdpSurface(view);
        previous?.Dispose();
        if (!FormStays)
        {
            PasswordField.Clear();
            GatewayPasswordField.Clear();
        }

        SetTitleParts(user, session.Host, session.Port);

        // Made only now, so no earlier end of this attempt can leave it for a
        // later logon to save (D2).
        ForgetRdpPendingSave();
        if (savePassword)
        {
            _rdpPendingSave = new RdpPendingSave(credentialTarget ?? string.Empty, new ProtectedSecret(password));
        }

        try
        {
            await view.ConnectAsync(connection);
            if (!ReferenceEquals(view, _rdpView))
            {
                return false; // cancelled while it started: the end has run
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or Win32Exception)
        {
            ForgetRdpPendingSave();
            _life.Ended();
            SetBadge("failed", BadBrush);
            ShowMessage($"rdp could not start: {ex.Message}", "Bad");
            ShowConnectScreen();
            DisposeRdpTunnel();
            DisposeRdpView();
            return false;
        }

        if (session.IsDirect)
        {
            _ = CheckRdpRefusalAsync(view, connectHost, connectPort);
        }

        return true;
    }

    /// <summary>
    /// A direct RDP connect whose control has no connection to the port 2 s
    /// after the start checks the port (5 s): a refusal, an unreachable
    /// network or an unknown host ends the tab at once with that line, where
    /// the control retried a refused port by itself for about 17 s (PLAN.md
    /// 3.13; the 2026-12-14 slow-test findings, E1). A server that answers is
    /// never checked, so it sees no extra connection; a check that times out
    /// leaves the end to the control.
    /// </summary>
    private async Task CheckRdpRefusalAsync(RdpView view, string host, int port)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        if (IsClosed || !ReferenceEquals(_rdpView, view) || IsConnected)
        {
            return;
        }

        if (await Task.Run(async () =>
            {
                System.Net.IPAddress[] addresses;
                try
                {
                    addresses = System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? literal) ? [literal] : await System.Net.Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                }
                catch (System.Net.Sockets.SocketException)
                {
                    addresses = [];
                }

                return LoopbackOwner.HasEstablishedTo(port, addresses);
            }).ConfigureAwait(true))
        {
            return;
        }

        string? cause = await Session.ProbeAsync(host, port, Session.ProbeTimeout, CancellationToken.None).ConfigureAwait(true);
        if (cause is null || cause.StartsWith(Session.TimedOutConnecting, StringComparison.Ordinal) ||
            IsClosed || !ReferenceEquals(_rdpView, view) || IsConnected)
        {
            return;
        }

        // The end the control would have reached after its retries: Windows'
        // text, and the card's cause check puts the refusal on its first line.
        OnRdpControlEnded(new RdpEnd(view.CouldNotConnectText(), Failed: true));
    }

    private void OnRdpStatus(string text)
    {
        if (IsClosed)
        {
            return;
        }

        if (text.StartsWith("connected · rdp", StringComparison.Ordinal))
        {
            bool resumed = IsConnected; // the control says it again after a resize or its own reconnect
            _life.Connected();
            HasConnected = true;
            if (!resumed)
            {
                CloseConnectedForm();
            }

            ResetActivity();
            RefreshActivityMark();
            ShowPhase();
            StopBusy();
            ClearBadge();
            string status = text;
            if (_rdpClipboard)
            {
                status += " · clipboard shared";
            }

            if (_rdpView is { SharesDrives: true })
            {
                status += " · drives shared";
            }

            if (_rdpTunnel is not null && !_rdpCertificatePinned)
            {
                status += " · certificate not verified";
            }

            string older = _rdpTunnel?.Session.OlderWarning ?? string.Empty; // the jump hosts', the desktop itself has none
            status += older;
            string gateway = _rdpSession?.Rdp.Gateway ?? string.Empty;
            string notSaved = resumed ? string.Empty : SaveRdpGatewayPassword();
            _rdpConnectedStatus = (_rdpTunnel is { } way ? $"{status} · via {way.Via}" : gateway.Length > 0 ? $"{status} · via gateway {gateway}" : status) + notSaved;
            _rdpConnectedBrush = older.Length > 0 || (_rdpTunnel is not null && !_rdpCertificatePinned) || notSaved.Length > 0 ? WarnBrush : DimBrush;
            ShowRdpConnected();
            if (_latencyTimer is not { IsEnabled: true })
            {
                StartLatencyTimer();
            }

            if (_rdpClipboard && Window.GetWindow(this) is MainWindow window)
            {
                window.NoticeRdpClipboard(TargetField.Text.Trim(), this);
            }

            return;
        }

        if (text.StartsWith("reconnecting", StringComparison.Ordinal))
        {
            SetBadge("reconnecting", AccBrush);
            SetStatus(text, WarnBrush);
            StopLatencyTimer();
            return;
        }

        SetStatus(text, WarnBrush);
    }

    /// <summary>
    /// The desktop is there, at the connect or again after a reconnect: it gets the keyboard, unless that is somewhere
    /// else. The control would take it wherever the user is typing (PLAN.md 3.13). A surface that held it gives it back,
    /// also beside an open question card.
    /// </summary>
    private void GiveDesktopKeyboard()
    {
        if (!IsClosed && (_rdpView is { IsKeyboardFocused: true } || Window.GetWindow(this) is MainWindow { TabMayTakeKeyboard: true }))
        {
            RefreshFocus();
        }
    }

    /// <summary>
    /// The desktop had the keyboard and reconnects: its surface holds it meanwhile, a question card open or not. Typing on
    /// does nothing there, the app's own keys work (PLAN.md 3.13).
    /// </summary>
    private void HoldDesktopKeyboard()
    {
        if (IsActive && Window.GetWindow(this) is MainWindow { TabsCovered: false })
        {
            _rdpView?.HoldKeyboard();
        }
    }

    /// <summary>The control's own measurement, shown when nothing better answers.</summary>
    private void OnRdpRoundTrip(int milliseconds) => _rdpReported = (milliseconds, DateTime.Now);

    /// <summary>
    /// Saves the RDP password the login page was told to keep; the reason when it
    /// could not be saved, null when it was or there was nothing to save (V20).
    /// </summary>
    private string? SaveRdpPasswordIfConfirmed()
    {
        if (_rdpPendingSave is not { } pending)
        {
            return null;
        }

        _rdpPendingSave = null;
        try
        {
            if (!IsStillSavedAs(pending.Target))
            {
                return "the saved session was changed meanwhile"; // or deleted, in another tab or window, while the login was asked
            }

            string password = pending.Password.Reveal();
            if (password.Length > 0)
            {
                SavedPasswords.Write(pending.Target, password);
            }

            return null;
        }
        catch (Win32Exception ex)
        {
            // A password over Credential Manager's limit, or a policy that
            // refuses saving: the logon itself goes on.
            return ex.Message;
        }
        finally
        {
            pending.Password.Dispose();
        }
    }

    private void ForgetRdpPendingSave()
    {
        _rdpPendingSave?.Password.Dispose();
        _rdpPendingSave = null;
    }

    private void OnRdpLoggedOn()
    {
        if (IsClosed)
        {
            return;
        }

        RecordRdpConnected();
        if (SaveRdpPasswordIfConfirmed() is { } notSaved)
        {
            // The logon worked; only the password was not kept.
            SetStatus($"password not saved: {notSaved}", WarnBrush);
            return;
        }

        if (_rdpConnectedStatus.Length > 0)
        {
            ShowRdpConnected();
        }
    }

    /// <summary>
    /// The connected line. Once the logon is only assumed, a password that still
    /// waits for the server's confirmation is named at its end, for as long as it waits.
    /// </summary>
    private void ShowRdpConnected()
    {
        bool waits = _rdpRecorded && _rdpPendingSave is not null;
        string line = waits ? $"{_rdpConnectedStatus} · password not saved yet: the server has not confirmed the logon" : _rdpConnectedStatus;
        Brush brush = waits ? WarnBrush : _rdpConnectedBrush;
        string full = line + _rdpTunnel?.Session.OlderDetails;
        if (_underPassingWord is not null)
        {
            _underPassingWord = (line, brush, full); // the word has its few seconds, also when full screen ended with it and the size changes
            return;
        }

        SetStatus(line, brush, full);
    }

    private void OnRdpLogonAssumed()
    {
        if (IsClosed)
        {
            return;
        }

        RecordRdpConnected();
        if (_rdpPendingSave is not null)
        {
            ShowRdpConnected();
        }
    }

    /// <summary>
    /// The desktop is there: the server confirmed the logon, or (xrdp, which never
    /// does) nothing refused it in the logon wait. Not at the control's
    /// "connected", which comes before the logon. A confirmation after the wait, or
    /// the logon of the control's own reconnect, is the same connection.
    /// </summary>
    private void RecordRdpConnected()
    {
        if (!_rdpRecorded)
        {
            _rdpRecorded = true;
            RecordSavedSessionConnected();
        }
    }

    private void OnRdpControlEnded(RdpEnd end) => OnRdpEnded(end with { FromControl = true });

    private void OnRdpEnded(RdpEnd end)
    {
        if (IsClosed)
        {
            return;
        }

        bool fromForm = IsConnecting && _connectFromForm;
        bool refused = end.Failed && string.Equals(end.Message, RdpLifecycle.LoginRefused, StringComparison.Ordinal);
        bool saveRefused = _rdpPendingSave is not null;
        SavedSession? refusedSession = _rdpSession;
        ForgetRdpPendingSave();
        // The tab asks for the password again only when the server refused it
        // and nothing else will ask first. That is the one end that keeps the
        // jump host's tunnel: the login goes back to the same host.
        // Any refused password asks again, a save ticked or not; the save
        // choice goes on with it (review F061).
        bool askAgain = refused && refusedSession is not null && !_connectFromForm;
        if (!askAgain)
        {
            ForgetRdpGatewayLogin(); // else only the computer's is asked again
        }

        if (end.Failed && end.Message == RdpLifecycle.GatewayRefused && refusedSession is not null)
        {
            _refusedSaved[GatewayLoginTarget(refusedSession)] = SavedPasswords.Writes;
        }

        // The tunnel is the tab's only way to the host. When the control ends
        // the tab because the local tunnel died, its generic network message
        // blames the remote computer; the jump host is what went away. Only a
        // failed end is the tunnel's: a normal end (log-off, stopped
        // reconnecting) keeps its own wording.
        if (end.Failed && _rdpTunnel is { IsConnected: false } dead)
        {
            end = new RdpEnd($"jump host {dead.JumpName}: {dead.Session.TunnelLostReason}", Failed: true);
        }
        else if (end.Failed && _rdpTunnel is { } refusing &&
                 refusing.Session.TunnelRefusal is { Length: > 0 } refusal && _rdpSession is { } through)
        {
            // The jump host is up but would not open the way on (forwarding
            // off, the target unreachable from it): say so, not the control's
            // "can't connect to the remote computer" (2026-12-03, a Synology
            // jump host with AllowTcpForwarding off).
            end = new RdpEnd(
                $"jump host {refusing.JumpName} refused the tunnel to {Session.DisplayHost(through.Host, through.Port)}: {refusal}",
                Failed: true);
        }

        bool wasConnected = IsConnected;
        _life.Ended();
        ResetActivity();
        RefreshActivityMark();
        StopBusy();
        if (end.Failed)
        {
            SetBadge("failed", BadBrush);
            ShowMessage(end.Message, "Bad");
        }
        else
        {
            SetBadge("closed", DimBrush);
            ShowMessage(end.Message, "Dim");
        }

        _rdpEndReason = end.Message;
        _rdpEndFromControl = end.FromControl;
        SetStatus($"disconnected · {end.Message}", end.Failed ? BadBrush : DimBrush);
        _endSaid = true;
        ShowPhase();
        if (end.Failed && !wasConnected && _rdpTunnel is null && _rdpSession is { } ended && ended.Proxy.Length == 0)
        {
            // Behind a gateway that one is looked for: the computer need not be reached from here.
            (string host, int port) = RdpSettings.TryParseGateway(ended.Rdp.Gateway, out string gateway, out int gatewayPort)
                ? (gateway, gatewayPort) : (ended.Host, ended.Port);
            StartRdpCauseCheck(host, port);
        }

        if (!askAgain || _rdpTunnel is not { IsConnected: true })
        {
            DisposeRdpTunnel();
        }

        DisposeRdpView();
        if (askAgain && refusedSession is { } session)
        {
            AskRdpLogin(session, "the server refused the password", save: saveRefused);
            return;
        }

        if (fromForm && IsFormShown)
        {
            AfterFailure();
        }
    }

    /// <summary>
    /// The jump connection under this tab's tunnel died. Raised on a
    /// thread-pool thread, so the tab work is dispatched to the UI thread; the
    /// event names the tunnel it belongs to, and a tab whose tunnel has been
    /// replaced or disposed ignores it. Ending goes through
    /// <see cref="OnRdpEnded"/>, which disposes the surface and the tunnel and
    /// closes the local port.
    /// </summary>
    private void OnRdpTunnelLost(RdpTunnel tunnel, string reason)
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
            {
                return;
            }

            OnRdpEnded(new RdpEnd($"jump host {tunnel.JumpName}: {reason}", Failed: true));
        });
    }

    /// <summary>The tunnel lives exactly as long as the tab's rdp connection.</summary>
    private void DisposeRdpTunnel()
    {
        RdpTunnel? tunnel = _rdpTunnel;
        _rdpTunnel = null;
        _dropRdpCertificateQuestion?.Invoke(); // what it asks about can no longer be reached
        if (tunnel is not null)
        {
            tunnel.StopWatching();
            _ = DisposeSessionAsync(tunnel.Session);
        }
    }

    /// <summary>The tab hears nothing more of this surface: a late logon would count for an attempt that has ended.</summary>
    private void LeaveRdpView(RdpView view)
    {
        view.StatusChanged -= OnRdpStatus;
        view.RoundTripMeasured -= OnRdpRoundTrip;
        view.Ended -= OnRdpControlEnded;
        view.LoggedOn -= OnRdpLoggedOn;
        view.LogonAssumed -= OnRdpLogonAssumed;
        view.DesktopShown -= GiveDesktopKeyboard;
        view.DesktopLeft -= HoldDesktopKeyboard;
    }

    /// <summary>Detaches and disposes the tab's RDP surface; safe to call from its own event.</summary>
    private void DisposeRdpView()
    {
        RdpView? view = _rdpView;
        _rdpView = null;
        if (view is null)
        {
            return;
        }

        LeaveRdpView(view);
        StopLatencyTimer();
        RdpHost.Content = null;
        // Only this event-path deferral stays: disposing inline would re-enter
        // the RDP control from inside its own event.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => view.Dispose());
    }

    /// <summary>
    /// The tunnel certificate question in the tab's card: true for Trust,
    /// Replace or Connect, false for Cancel, Escape, a closed tab or no window, and when
    /// the tab's own Cancel or a lost tunnel takes it away.
    /// </summary>
    private async Task<bool> AskRdpCertificateAsync(string question, string action)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return false;
        }

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(bool accepted)
        {
            _dropRdpCertificateQuestion = null;

            // A connect started from this tab's form keeps the form modal (and
            // the window disabled) until it ends; step it aside so the card
            // can open, and give it back once the question is answered.
            ResumeDialogAfterPrompt();
            answer.TrySetResult(accepted);
        }

        var asked = new Question
        {
            Text = question,
            Action = action,
            OnYes = () => Done(true),
            OnCancel = () => Done(false),
            Tab = this,
            Source = QuestionSource.App,
        };
        _dropRdpCertificateQuestion = () =>
        {
            // Its window now: a tab that moves takes its question along.
            (Window.GetWindow(this) as MainWindow)?.RemoveQuestion(asked, keepsKeyboard: true);
            Done(false);
        };
        SuspendDialogForPrompt();
        if (!window.Ask(asked))
        {
            Done(false);
        }

        return await answer.Task;
    }

    /// <summary>
    /// The RDP control reports a round trip only when it likes, so a direct
    /// connection's host is pinged; one that never answers leaves the control's.
    /// </summary>
    private async Task PingRdpAsync(RdpView view, string host)
    {
        if (_pingSentAt != 0)
        {
            return;
        }

        long sentAt = Stopwatch.GetTimestamp();
        _pingSentAt = sentAt;
        TimeSpan? took = null;
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            System.Net.NetworkInformation.PingReply reply = await ping.SendPingAsync(host, PingTimeoutMilliseconds).ConfigureAwait(true);
            if (reply.Status == System.Net.NetworkInformation.IPStatus.Success)
            {
                took = TimeSpan.FromMilliseconds(reply.RoundtripTime);
            }
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.PingException or ArgumentException or InvalidOperationException)
        {
            // An unknown name, or no way there: no answer.
        }

        if (IsClosed || _pingSentAt != sentAt || !ReferenceEquals(_rdpView, view))
        {
            return; // the connection it was for has ended
        }

        _pingSentAt = 0;
        _pingLost = took is null;
        if (took is { } answered)
        {
            _pingLowest = _pingLast is null || answered < _pingLowest ? answered : _pingLowest;
            _pingLast = answered;
        }
    }

    internal bool RdpKeysFullScreen => _rdpView is { Keys: RdpKeys.FullScreen };

    internal bool RdpDesktopConnected => _rdpView is { DesktopConnected: true };

    /// <summary>A remote desktop's tab without its desktop, before the connect through a jump host too: no desktop takes the keyboard.</summary>
    internal bool RdpDesktopAway => IsRdp && !RdpDesktopConnected;

    internal bool RdpControlHasKeyboard(IntPtr mainWindow) => _rdpView?.HasKeyboardFocus(mainWindow) == true;

    internal bool SendRdpKeys(IReadOnlyList<(ushort ScanCode, bool Extended, bool Up)> keys) =>
        _rdpView?.SendKeys(keys) == true;
}
