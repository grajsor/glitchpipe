using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>The tab as a remote desktop (PLAN.md 3.13).</summary>
public partial class SessionView
{
    private RdpPendingSave? _rdpPendingSave;

    private readonly RdpQuestions _rdpQuestions;
    private bool _rdpLoginSave;
    private RdpGatewayLogin? _rdpGatewayLogin;
    private RdpView? _rdpView;

    /// <summary>Null without a jump host.</summary>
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

    /// <summary>Removes the open certificate question unanswered, when its attempt has ended or is cancelled.</summary>
    private Action? _dropRdpCertificateQuestion;

    /// <summary>The ended card's port check, cancelled by Reconnect, Edit Session…, a new connect and disposal.</summary>
    private CancellationTokenSource? _rdpCauseCheck;
    private string _rdpConnectedStatus = string.Empty;
    private Brush _rdpConnectedBrush = Brushes.Gray;
    private (int Milliseconds, DateTime At)? _rdpReported;

    // The password is written to Credential Manager only once the server confirms the logon (PLAN.md 3.13).
    private sealed record RdpPendingSave(string Target, ProtectedSecret Password);

    /// <summary>
    /// The gateway's password typed in the dialog (PLAN.md 3.13): it waits there while the computer's is asked, and goes
    /// once the desktop is there or the attempt has ended.
    /// </summary>
    private sealed record RdpGatewayLogin(string Target, ProtectedSecret Password, bool Save);

    /// <summary>
    /// Shows the card's text. In Windows' own text the digits of a list item are white and its <c>)</c> is in the
    /// accent colour (PLAN.md 3.13).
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
    /// Checks the port after a direct RDP connect failed, to fill the card's cause line. A late result never lands on
    /// another attempt's card.
    /// </summary>
    private void StartRdpCauseCheck(string host, int port) =>
        Faults.Quiet(StartRdpCauseCheckAsync(host, port), "the check of a remote desktop's port");

    private async Task StartRdpCauseCheckAsync(string host, int port)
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

    /// <summary>The connect was cancelled before the control started, so the tab and its tunnel end.</summary>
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

    /// <summary>Nothing connects while the login is asked for.</summary>
    private void PauseForRdpLogin()
    {
        _life.Paused();
        SetStatus("not connected", DimBrush);
        ShowPhase();
        ClearBadge();
    }

    /// <summary>Asks for the RDP user and password in a modal dialog. A background tab asks once it is shown (PLAN.md 3.13).</summary>
    private void AskRdpLogin(SavedSession session, string? message, bool save = false, bool gateway = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (IsClosed)
        {
            return;
        }

        SetRdpSession(session);
        _rdpQuestions.AskLogin(new RdpLoginRequest(session, message, save, gateway));
    }

    /// <summary>The user whose password the login page can keep; looked up as it is shown, after a rename that came while it waited.</summary>
    internal string? RdpLoginSavedFor(RdpLoginRequest request) =>
        request.Gateway ? SavedGatewayUser(request.Session)
            : SavedRdpPasswordUser(request.Session with { Jump = _rdpSession?.Jump ?? request.Session.Jump });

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

    /// <summary>The gateway user whose password the linked session can keep; null when it can keep none.</summary>
    private string? SavedGatewayUser(SavedSession session) =>
        _linkedSession is { Name.Length: > 0, Rdp.GatewayUser.Length: > 0 } linked &&
        string.Equals(linked.Rdp.GatewayAddress, session.Rdp.GatewayAddress, StringComparison.OrdinalIgnoreCase) ? linked.Rdp.GatewayUser : null;

    /// <summary>The name of the saved password for the gateway: its own user's, else the computer's.</summary>
    private string GatewayLoginTarget(SavedSession session) =>
        session.GatewayCredentialTarget is { Length: > 0 } own ? own : CredentialTargetOf(session);

    private void ForgetRdpGatewayLogin()
    {
        _rdpGatewayLogin?.Password.Dispose();
        _rdpGatewayLogin = null;
    }

    /// <summary>
    /// The desktop is there, so the gateway took a login. A ticked password is saved, unless the gateway took another
    /// one from Windows' own window. Returns the note for the connected line when the password was not saved, else an
    /// empty string.
    /// </summary>
    private string SaveRdpGatewayPassword()
    {
        try
        {
            bool refused = _rdpView is { GatewayRefusedLogin: true };
            if (_rdpSession is { } session)
            {
                // When the gateway gets the computer's login, that login may still be right for the computer.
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
    /// A connect that threw must not leave the tab "connecting", or every later attempt would be refused until the tab
    /// is closed.
    /// </summary>
    private async Task<bool> ConnectRdpAsync(SavedSession session, string? typedPassword = null)
    {
        try
        {
            return await ConnectRdpAsyncCore(session, typedPassword).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _ = Faults.Report(ex);
            if (IsConnected)
            {
                return false;
            }

            // End it as a failed connect does (status line, tunnel, badge, no longer "connecting"). Nothing is
            // rethrown.
            OnRdpEnded(new RdpEnd(ex.Message.ReplaceLineEndings(" "), Failed: true));
            return false;
        }
    }

    private async Task<bool> ConnectRdpAsyncCore(SavedSession session, string? typedPassword)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (IsConnecting || IsConnected)
        {
            return false;
        }

        // Every connect decides this again: level 0 from a pinned session through a jump host must never carry over to
        // a connection the app did not check.
        _rdpCertificatePinned = false;
        SetRdpSession(session);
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

        if (!TryReadRdpPassword(session, user, typedPassword, sameRefused, out string? credentialTarget, out string password))
        {
            return false;
        }

        if (!TryReadGatewayPassword(session, gatewayTarget, gatewayRefused, out string gatewayPassword))
        {
            return false;
        }

        bool savePassword = _rdpLoginSave && session.Name.Length > 0 && user.Length > 0;
        _rdpLoginSave = false;

        // This attempt shows its own end reason, not the last one's. A fresh token lets Cancel and Escape end it
        // wherever it is.
        _rdpEndReason = string.Empty;
        _connectCancel = new ConnectCancel();
        CancellationToken cancel = _connectCancel.Token;

        // The jump host is looked up before the tab says "connecting": a missing or non-ssh jump host is no connection
        // attempt.
        if (!TryFindRdpJump(session, out JumpHost? jump))
        {
            return false;
        }

        var logins = new List<SavedLogin>(); // the jump hosts', nearest first
        if (jump is not null)
        {
            if (!await KeyPathsAllowedAsync(null, jump))
            {
                _life.Ended();
                ShowConnectScreen();
                DisposeRdpTunnel();
                return false;
            }

            SetRdpJumpQuestions(jump, logins, cancel);
        }

        // A sleeping direct host is woken before its login is asked (PLAN.md 3.14).
        if (session.IsDirect && session.WakeMac.Length > 0)
        {
            if (!await WakeRdpHostAsync(session, jump, cancel))
            {
                return false;
            }

            if (cancel.IsCancellationRequested)
            {
                return EndCancelledRdp(); // just as the host was awake
            }
        }

        // The gateway comes first on the way, so its login is asked for first.
        if (gatewayTarget.Length > 0 && gatewayPassword.Length == 0)
        {
            PauseForRdpLogin();
            DisposeRdpTunnel();
            AskRdpLogin(session, gatewayRefused ? RdpLifecycle.GatewayRefused : null, gateway: true);
            return false;
        }

        // Without a jump host and without a password there is nothing to
        // contact: ask the target's login before the tab says it is connecting.
        if (jump is null && password.Length == 0)
        {
            PauseForRdpLogin(); // the wake step had begun the connect
            DisposeRdpTunnel();
            AskRdpLogin(session, sameRefused ? RdpLifecycle.GatewayRefused : null);
            return false;
        }

        // The tunnel can take seconds, so the tab shows "connecting" now: a second click cannot start a second tunnel.
        // A tab closed meanwhile is caught after the await.
        ShowRdpConnecting(session, jump);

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
                if (await OpenRdpTunnelAsync(session, jump, wanted, logins, cancel) is not { } opened)
                {
                    return false;
                }

                tunnel = opened;
                connectHost = "127.0.0.1";
                connectPort = tunnel.Port;
            }
        }
        else
        {
            DisposeRdpTunnel();
        }

        if (IsClosed)
        {
            // The tab closed while the jump host connected. Nothing holds the tunnel, so dispose it and leave the
            // closed tab's UI alone.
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
            // The tunnel is kept while the tab waits for the login.
            PauseForRdpLogin();
            AskRdpLogin(session, message: null);
            return false;
        }

        _rdpClipboard = session.Rdp.Clipboard;
        bool credSsp = false;

        if (jump is not null && tunnel is not null)
        {
            RdpPinResult pin;
            (pin, credSsp) = await ReadRdpServerAsync(session, jump, tunnel, cancel);

            // No await from here until the control connects: the password goes out on what these looks have just seen.
            // They stay here, as awaiting a step lets other work run before its caller goes on.
            if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
            {
                return false; // with its tunnel gone the attempt has ended, and the tab may be in its next one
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

            // The jump connection may have dropped during the probe or the question, and anything may have its loopback
            // port by now. The password never goes there.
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
            SetStatus("not connected", DimBrush);
            ShowConnectScreen();
            DisposeRdpTunnel();
            return false;
        }

        SetRdpSession(session);
        RecordChanged?.Invoke(); // with the user its login asked for
        var view = TakeRdpView();
        if (!FormStays)
        {
            PasswordField.Clear();
            GatewayPasswordField.Clear();
        }

        SetTitleParts(user, session.Host, session.Port);

        // The pending save is made only now, so no earlier end of this attempt can leave it for a later logon to save.
        ForgetRdpPendingSave();
        if (savePassword)
        {
            _rdpPendingSave = new RdpPendingSave(credentialTarget ?? string.Empty, new ProtectedSecret(password));
        }

        if (!await StartRdpControlAsync(view, connection))
        {
            return false;
        }

        if (session.IsDirect)
        {
            _ = CheckRdpRefusalAsync(view, connectHost, connectPort);
        }

        return true;
    }

    /// <summary>False when the connect has ended.</summary>
    private bool TryReadRdpPassword(SavedSession session, string user, string? typedPassword, bool sameRefused,
        out string? credentialTarget, out string password)
    {
        // A typed password wins. Else the linked session's password is used, only while the form has its target.
        credentialTarget = SavedRdpPasswordTarget(session);
        password = PasswordField.Password.Length > 0
            ? PasswordField.Password
            : typedPassword ?? string.Empty;
        if (password.Length == 0 && credentialTarget is not null && !sameRefused)
        {
            password = SavedPasswords.Read(credentialTarget) ?? string.Empty;
        }

        // A saved session without a user never fails: with no password the login dialog opens (PLAN.md 3.13).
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

        return true;
    }

    /// <summary>False when the connect has ended.</summary>
    private bool TryReadGatewayPassword(SavedSession session, string gatewayTarget, bool gatewayRefused,
        out string gatewayPassword)
    {
        // A gateway with a user of its own needs that one's password: typed, else the saved one, as a proxy does.
        gatewayPassword = string.Empty;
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

        return true;
    }

    /// <summary>False when the connect has ended.</summary>
    private bool TryFindRdpJump(SavedSession session, out JumpHost? jump)
    {
        jump = null;
        if (session.Jump.Length == 0)
        {
            return true;
        }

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

        return true;
    }

    private void SetRdpJumpQuestions(JumpHost jump, List<SavedLogin> logins, CancellationToken cancel)
    {
        // Every hop of a chain asks in this dialog, nearest first and before the target, because a jump host has no
        // form or terminal. It asks for passwords, key passphrases and whatever else its server wants, such as a
        // code (PLAN.md 3.9).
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

            // The first page after a refusal, or after a password was held back, says so.
            string? AskServersQuestion(string? question, bool echoed = false)
            {
                string? said = refused;
                refused = null;
                return _rdpQuestions.AskJumpLogin(done => new(hop, 0, done) { Refused = said, Question = question, Echoed = echoed }, cancel);
            }
        }
    }

    private void ShowRdpConnecting(SavedSession session, JumpHost? jump)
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

    /// <summary>True when the host is awake; false when the connect has ended.</summary>
    private async Task<bool> WakeRdpHostAsync(SavedSession session, JumpHost? jump, CancellationToken cancel)
    {
        ShowRdpConnecting(session, jump); // the look whether it is awake takes seconds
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

        return true;
    }

    /// <summary>Null when the connect has ended.</summary>
    private async Task<RdpTunnel?> OpenRdpTunnelAsync(SavedSession session, JumpHost jump, RdpTunnelFor wanted,
        List<SavedLogin> logins, CancellationToken cancel)
    {
        int connectPort = session.Port;
        var opening = new Session { IsOnScreen = () => _isShown, LoginWaits = LoginTurnLine(cancel) };
        try
        {
            // Run off the UI thread: the passphrase page waits for an answer, and it could never open while the
            // UI thread is blocked.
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

            RdpTunnel tunnel = new RdpTunnel(opening, wanted, connectPort, $"{jump.Name} (:{connectPort})");
            _ = JudgeSavedPasswords(logins, null);
            return tunnel;
        }
        catch (OperationCanceledException)
        {
            await DisposeSessionAsync(opening);
            if (IsClosed)
            {
                return null; // the tab was closed meanwhile: nothing of it is shown or opened again
            }

            _life.Ended();
            ClearBadge();
            ShowMessage("connect cancelled", "Dim");
            SetStatus("not connected", DimBrush);
            ShowConnectScreen();
            return null;
        }
        catch (SshConnectException ex)
        {
            await DisposeSessionAsync(opening);
            if (IsClosed)
            {
                return null;
            }

            _life.Ended();
            ClearBadge();
            _ = JudgeSavedPasswords(logins, ex);
            if (ex.Cancelled)
            {
                // Cancel or Escape on the jump host's password page is a cancelled login (PLAN.md 3.9).
                CancelLogin();
                return null;
            }

            if (cancel.IsCancellationRequested && ex.InnerException is OperationCanceledException)
            {
                // The cancel arrived wrapped in another exception; answer it as in the direct case.
                ShowMessage("connect cancelled", "Dim");
                SetStatus("not connected", DimBrush);
                ShowConnectScreen();
                return null;
            }

            SetStatus("not connected", DimBrush);
            ShowMessage(ex.Message, "Bad");
            ShowConnectScreen();
            return null;
        }
        catch (Exception)
        {
            // Any other exception (a bug) must still close the half-built tunnel and jump connections.
            // ConnectRdpAsync then ends the attempt.
            await DisposeSessionAsync(opening);
            throw;
        }
    }

    /// <summary>Stopped when the connect has ended.</summary>
    private async Task<(RdpPinResult Pin, bool CredSsp)> ReadRdpServerAsync(SavedSession session, JumpHost jump,
        RdpTunnel tunnel, CancellationToken cancel)
    {
        // The control would only check 127.0.0.1, so the tab checks the real target through the tunnel before the
        // control connects (PLAN.md 3.13).
        RdpProbeResult read = await RdpProbe.ReadAsync(tunnel.Port, session.Host, cancel);
        bool credSsp = read.CredSsp;

        // With its tunnel gone the attempt has ended, and the tab may be in its next one.
        if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
        {
            return (new RdpPinResult(RdpPinAnswer.Stopped), false);
        }

        if (cancel.IsCancellationRequested)
        {
            EndCancelledRdp();
            return (new RdpPinResult(RdpPinAnswer.Stopped), false);
        }

        RdpPinResult pin = await RdpPinCheck.RunAsync(
            read,
            session,
            jump,
            new RdpPins(RdpPins.DefaultPath),
            (question, action) => AskRdpCertificateAsync($"{TabTitle}: {question}", action),
            () => !IsClosed && ReferenceEquals(tunnel, _rdpTunnel),
            cancel);
        return (pin, credSsp);
    }

    private RdpView TakeRdpView()
    {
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
        return view;
    }

    /// <summary>False when the connect has ended.</summary>
    private async Task<bool> StartRdpControlAsync(RdpView view, RdpConnection connection)
    {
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
            SetStatus("not connected", DimBrush);
            ShowConnectScreen();
            DisposeRdpTunnel();
            DisposeRdpView();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Direct connects only: if the control has no connection to the port 2 s after the start, check the port (for up
    /// to 5 s). A refused port, an unreachable network or an unknown host ends the tab at once; alone, the control
    /// retries a refused port for about 17 s (PLAN.md 3.13). A server that answers is never checked, so it sees no
    /// extra connection. If the check times out, the control decides the end.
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

        // End as the control would after its retries, with Windows' text. The card's cause check puts the refusal on
        // its first line.
        OnRdpControlEnded(new RdpEnd(view.CouldNotConnectText(), Failed: true));
    }

    private void OnRdpStatus(string text, RdpPhase phase)
    {
        if (IsClosed)
        {
            return;
        }

        if (phase == RdpPhase.Connected)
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
                window.NoticeRdpClipboard(_rdpSession?.Host ?? string.Empty, this);
            }

            return;
        }

        if (phase == RdpPhase.Reconnecting)
        {
            SetBadge("reconnecting", AccBrush);
            SetStatus(text, WarnBrush);
            StopLatencyTimer();
            return;
        }

        SetStatus(text, WarnBrush);
    }

    /// <summary>
    /// The desktop takes the keyboard at the connect and after a reconnect, unless the keyboard is somewhere else: the
    /// control would grab it from where the user is typing (PLAN.md 3.13). A surface that held the keyboard gives it
    /// back, even beside an open question card.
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
    /// Saves the password the login page was told to keep. Returns why it could not, or null when it was saved or there
    /// was nothing to save.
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
            // The password is over Credential Manager's limit, or a policy forbids saving. The logon goes on.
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
    /// Records the connection once the server confirms the logon, or nothing refused it during the logon wait (xrdp
    /// never confirms). The control's "connected" comes before the logon and does not count. A late confirmation, or
    /// the control's own reconnect, is the same connection.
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
        // Ask for the password again only when the server refused it and nothing else will ask first. Only then is the
        // jump host's tunnel kept, as the login goes to the same host. The save choice carries over.
        bool askAgain = refused && refusedSession is not null && !_connectFromForm;
        if (!askAgain)
        {
            ForgetRdpGatewayLogin(); // else only the computer's is asked again
        }

        if (end.Failed && end.Message == RdpLifecycle.GatewayRefused && refusedSession is not null)
        {
            _refusedSaved[GatewayLoginTarget(refusedSession)] = SavedPasswords.Writes;
        }

        // When the local tunnel dies, the control blames the remote computer, but it is the jump host that went away.
        // This applies to failed ends only: a log-off or a stopped reconnect keeps its own wording.
        if (end.Failed && _rdpTunnel is { IsConnected: false } dead)
        {
            end = new RdpEnd($"jump host {dead.JumpName}: {dead.Session.TunnelLostReason}", Failed: true);
        }
        else if (end.Failed && _rdpTunnel is { } refusing &&
                 refusing.Session.TunnelRefusal is { Length: > 0 } refusal && _rdpSession is { } through)
        {
            // The jump host is up but refused to open the way on (forwarding off, or the target unreachable from it).
            // Say that, not the control's "can't connect to the remote computer".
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
            // Behind a gateway, check the gateway: the computer itself may not be reachable from here.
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
    /// The jump connection under this tab's tunnel died. This is raised on a thread-pool thread, so the work moves to
    /// the UI thread. A tab whose tunnel was replaced or disposed ignores it. <see cref="OnRdpEnded"/> disposes the
    /// surface and the tunnel and closes the local port.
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
        // Disposing inline would re-enter the RDP control from inside its own event.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => view.Dispose());
    }

    /// <summary>
    /// Asks on the tab's card. True for Trust, Replace or Connect. False for Cancel, Escape, a closed tab or no window,
    /// and when the tab's Cancel or a lost tunnel removes the question.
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

            // A connect from the form keeps the form modal and the window disabled. The form was stepped aside so the
            // card could open; give it back now.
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

    /// <summary>Also true before the connect through a jump host: no desktop takes the keyboard.</summary>
    internal bool RdpDesktopAway => IsRdp && !RdpDesktopConnected;

    internal bool RdpControlHasKeyboard(IntPtr mainWindow) => _rdpView?.HasKeyboardFocus(mainWindow) == true;

    internal bool SendRdpKeys(IReadOnlyList<(ushort ScanCode, bool Extended, bool Up)> keys) =>
        _rdpView?.SendKeys(keys) == true;
}
