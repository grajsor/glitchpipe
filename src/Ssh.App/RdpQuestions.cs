using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>What the login page asks. <c>Gateway</c>: the RD Gateway's login, not the computer's.</summary>
internal sealed record RdpLoginRequest(SavedSession Session, string? Message, bool Save, bool Gateway);

/// <summary>One question of a jump host's login; the connect's thread waits on <c>Done</c>.</summary>
internal sealed record RdpJumpLoginRequest(JumpHost Jump, int Attempt, ManualResetEventSlim Done)
{
    public string? Key { get; init; }

    /// <summary>The server's own words, for a keyboard-interactive question; null when the password method or a key asks.</summary>
    public string? Question { get; init; }
    public bool Echoed { get; init; }

    /// <summary>What the server refused before it asks this, in words; null when nothing was.</summary>
    public string? Refused { get; init; }

    /// <summary>What the server says above its question.</summary>
    public string Instruction { get; } = Jump.Auth.Instruction;

    public string? Answer { get; set; }
}

/// <summary>
/// What a remote desktop's tab asks in dialogs of its own, having no terminal to ask in (PLAN.md 3.9, 3.13): its login, and
/// its jump host's unknown key, passwords, passphrases and codes. A question waits, with <c>asks</c> on the pill, until its
/// tab may ask and no other dialog holds the window. The connect's thread waits for the jump host's answers; it always gets
/// one, the first: from the page, from <see cref="JumpDone"/> as the connect ends, from <see cref="Close"/>, or at once when
/// the question comes too late or the tab has no window; a login also when its server went on without it or asks the next thing.
/// Everything but <see cref="AskHostKey"/> and <see cref="AskJumpLogin"/> runs on the window's thread.
/// </summary>
internal sealed class RdpQuestions
{
    private readonly SessionView _tab;
    private readonly OwnerWait _loginWait;
    private readonly OwnerWait _hostKeyWait;
    private readonly OwnerWait _jumpLoginWait;
    private RdpLoginPage? _loginPage;
    private ModalDialog? _loginDialog;
    private RdpLoginRequest? _pendingLogin;

    /// <summary>The login page that is open, kept so it can wait again (PLAN.md 7, tab groups).</summary>
    private RdpLoginRequest? _shownLogin;
    private ModalDialog? _hostKeyDialog;
    private HostKeyRequest? _hostKey;
    private ModalDialog? _jumpLoginDialog;
    private RdpJumpLoginRequest? _jumpLogin;
    private bool _jumpMayAsk;

    public RdpQuestions(SessionView tab)
    {
        _tab = tab;
        _loginWait = new OwnerWait(ShowPendingLogin);
        _hostKeyWait = new OwnerWait(ShowPendingHostKey);
        _jumpLoginWait = new OwnerWait(ShowPendingJumpLogin);
    }

    private sealed record HostKeyRequest(HostKeyQuestion Question, ManualResetEventSlim Done);

    /// <summary>The login page is open, or waits to be.</summary>
    public bool AsksLogin => _loginDialog is not null || _pendingLogin is not null;

    private Window? Owner => _tab.OwnerWindow ?? Window.GetWindow(_tab);

    /// <summary>The tab may ask now, or its window came forward: what waited for that opens.</summary>
    public void ShowWaiting()
    {
        ShowPendingLogin();
        ShowPendingHostKey();
        ShowPendingJumpLogin();
    }

    /// <summary>A connect through a jump host begins: its questions are asked from here on.</summary>
    public void JumpMayAsk() => _jumpMayAsk = true;

    /// <summary>That connect is over, however it went: a question that is still open ends with it.</summary>
    public void JumpDone()
    {
        _jumpMayAsk = false;
        AnswerWhatIsOpen();
    }

    /// <summary>The tab was closed: nothing is asked any more, and a connect's thread that waits goes on.</summary>
    public void Close()
    {
        _pendingLogin = null;
        AnswerWhatIsOpen();
        _loginWait.Stop();
        _hostKeyWait.Stop();
        _jumpLoginWait.Stop();
        CloseLogin();
    }

    private void AnswerWhatIsOpen()
    {
        if (_jumpLogin is { } login)
        {
            AnswerJumpLogin(login, null);
        }

        if (_hostKey is { } key)
        {
            AnswerHostKey(key, accepted: false);
        }
    }

    public void AskLogin(RdpLoginRequest request)
    {
        if (!_tab.MayAsk)
        {
            _pendingLogin = request;
            _tab.SetBadge("asks", _tab.WarnBrush);
            return;
        }

        ShowLogin(request);
    }

    /// <summary>The tab was shown: open the question that waited for it.</summary>
    private void ShowPendingLogin()
    {
        if (_tab.IsClosed || !_tab.MayAsk || _pendingLogin is not { } pending)
        {
            return;
        }

        _pendingLogin = null;
        ShowLogin(pending);
    }

    private void ShowLogin(RdpLoginRequest request)
    {
        (SavedSession session, string? message, bool save, bool gateway) = request;
        if (_tab.IsClosed || _loginDialog is not null)
        {
            return;
        }

        Window? owner = Owner;
        if (owner is null)
        {
            _tab.CancelLogin();
            return;
        }

        // Another modal (Settings, the connection form) owns the window: keep
        // the request and open the dialog when that modal closes, rather than
        // stacking a second ModalDialog and re-enabling the owner early.
        if (!owner.IsEnabled)
        {
            _pendingLogin = request;
            _tab.SetBadge("asks", _tab.WarnBrush);
            _loginWait.For(owner);
            return;
        }

        _loginWait.Stop();
        _shownLogin = request;
        var page = gateway
            ? new RdpLoginPage($"gateway {session.Rdp.Gateway} · for {session.Host}", session.Rdp.GatewayUser, _tab.RdpLoginSavedFor(request), message, save)
            : new RdpLoginPage(
                SavedSession.TargetOf(session.User, session.Host, session.Port),
                session.User,
                _tab.RdpLoginSavedFor(request),
                message,
                save);
        var dialog = new ModalDialog(owner, page, "rdp login", "RdpLoginDialog");
        _loginPage = page;
        _loginDialog = dialog;
        _tab.SetBadge("asks", _tab.WarnBrush);

        // Escape, the caption × and the page's Cancel all end the tab the
        // same way (the user, 2026-12-02); Edit Session… on the status line
        // still opens the form.
        dialog.Cancelled += () =>
        {
            CloseLogin();
            if (!_tab.IsClosed)
            {
                _tab.CancelLogin();
            }
        };
        page.Answered += answered =>
        {
            string user = page.User;
            string password = page.Password;
            bool save = page.Save;
            CloseLogin();
            if (!answered || _tab.IsClosed)
            {
                _tab.CancelLogin();
                return;
            }

            _tab.RdpLoginAnswered(request, user, password, save);
        };
        dialog.ShowOver();
    }

    /// <summary>
    /// The tab lost the keyboard: its login page waits again, so a dialog never
    /// takes the keyboard from the group being typed in (PLAN.md 7).
    /// </summary>
    public void DeferLogin()
    {
        if (_loginDialog is null || _shownLogin is not { } request)
        {
            return;
        }

        _pendingLogin = request;
        CloseLogin();
        _tab.SetBadge("asks", _tab.WarnBrush);
    }

    private void CloseLogin()
    {
        ModalDialog? dialog = _loginDialog;
        _loginDialog = null;
        _loginPage?.ClearSecret();
        _loginPage = null;
        dialog?.CloseForm();
    }

    /// <summary>Activates an open RDP login dialog instead of the disabled window under it.</summary>
    public bool ActivateLogin()
    {
        if (_loginDialog is not { } dialog)
        {
            return false;
        }

        _ = dialog.Activate();
        return true;
    }

    /// <summary>
    /// An RDP tab's jump host asks its unknown key in the tab's own dialog, as
    /// an SSH tab asks in its terminal (PLAN.md 3.13). Runs on the connect
    /// thread: the page opens on the UI thread when the tab is shown and no
    /// other modal is up, and this thread waits for the answer. Closing the
    /// tab declines and releases it.
    /// </summary>
    public bool AskHostKey(HostKeyQuestion question, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (_tab.IsClosed)
        {
            return false;
        }

        using var done = new ManualResetEventSlim(false);
        var request = new HostKeyRequest(question, done);
        _ = _tab.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ShowHostKeyWhenReady(request, cancel));
        done.Wait(CancellationToken.None); // a cancel answers it too
        return !_tab.IsClosed && question.Accept;
    }

    /// <summary>The request reached the UI thread: wait for the tab, then open the page.</summary>
    private void ShowHostKeyWhenReady(HostKeyRequest request, CancellationToken cancel)
    {
        // A cancelled connect may still come to its question, also when the next one runs.
        if (_tab.IsClosed || !_jumpMayAsk || cancel.IsCancellationRequested)
        {
            AnswerHostKey(request, accepted: false);
            return;
        }

        _hostKey = request;
        if (!_tab.MayAsk)
        {
            _tab.StepOwnFormAsideFor(Owner!); // it holds the window, which could not come forward to ask
            _tab.SetBadge("asks", _tab.WarnBrush);
            return;
        }

        ShowHostKey(request);
    }

    /// <summary>The tab was shown: open the key page that waited for it.</summary>
    private void ShowPendingHostKey()
    {
        if (_tab.IsClosed || !_tab.MayAsk || _hostKey is not { } request || _hostKeyDialog is not null)
        {
            return;
        }

        ShowHostKey(request);
    }

    private void ShowHostKey(HostKeyRequest request)
    {
        if (_tab.IsClosed || _hostKeyDialog is not null)
        {
            return;
        }

        Window? owner = Owner;
        if (owner is null)
        {
            AnswerHostKey(request, accepted: false);
            return;
        }

        // This tab's own connection form steps aside, as it does for a
        // terminal question; another modal (Settings) owns the window: keep
        // the request and open the page when that modal closes, rather than
        // stacking a second ModalDialog and re-enabling the owner early.
        _tab.StepOwnFormAsideFor(owner);
        if (!owner.IsEnabled)
        {
            _tab.SetBadge("asks", _tab.WarnBrush);
            _hostKeyWait.For(owner);
            return;
        }

        _hostKeyWait.Stop();
        // The SSH tab's terminal words (stage 2); Cancel is the default, as the
        // native box's No was (PLAN.md 3.13).
        HostKeyQuestion question = request.Question;
        string display = Session.DisplayHost(question.Host, question.Port);
        string text = question.OtherKnownTypes.Count == 0
            ? $"The authenticity of host '{display}' can't be established.\r\n" +
              $"{question.KeyType} key fingerprint is {question.Fingerprint}."
            : $"known_hosts has {string.Join(", ", question.OtherKnownTypes)} for {display}, " +
              $"but the server sent a new {question.KeyType} key {question.Fingerprint}.\r\n" +
              "This is expected only if the server's keys were changed on purpose.";
        text += question.PuttyLine is { } putty ? "\r\n" + putty : string.Empty;
        text += question.NotSaved ? "\r\n" + SessionView.KeyNotSaved : string.Empty;
        var accept = new MessageButton(question.NotSaved ? "Accept" : "Accept and Save", "RdpHostKeyAccept");
        var page = new MessagePage("RdpHostKey", MessageIcon.None, string.Empty, text,
            [accept, new MessageButton("Cancel", "RdpHostKeyCancel", IsDefault: true, IsCancel: true)]);
        var dialog = new ModalDialog(owner, page, "rdp host key", "RdpHostKeyDialog");
        _hostKeyDialog = dialog;
        _tab.SetBadge("asks", _tab.WarnBrush);

        // Accept, Cancel, Escape and the caption × all close the page; only
        // Accept trusts the key. A declined key keeps the box's ending.
        dialog.Cancelled += () => AnswerHostKey(request, accepted: false);
        page.Chosen += choice => AnswerHostKey(request, ReferenceEquals(choice, accept));
        dialog.ShowOver();
    }

    private void AnswerHostKey(HostKeyRequest request, bool accepted)
    {
        // A page event can arrive after the tab closed and declined already:
        // the first answer is the only one.
        if (request.Done.IsSet && !ReferenceEquals(_hostKey, request))
        {
            return;
        }

        request.Question.Accept = accepted;
        if (ReferenceEquals(_hostKey, request))
        {
            _hostKey = null;
            _hostKeyWait.Stop();
            ModalDialog? dialog = _hostKeyDialog;
            _hostKeyDialog = null;
            dialog?.CloseForm();
            _tab.ResumeDialogAfterPrompt();
            if (accepted && !_tab.IsClosed)
            {
                _tab.SetBadge("connecting", _tab.AccBrush);
            }
        }

        request.Done.Set();
    }

    /// <summary>
    /// An RDP tab's jump host asks its password, a passphrase or what its server
    /// asks besides in the tab's dialog: there is
    /// no terminal, and the jump has no form. Runs on the connect thread and
    /// waits for the answer; the page waits for the tab to be shown and for
    /// another modal to close, as the host-key page does (PLAN.md 3.9).
    /// </summary>
    public string? AskJumpLogin(Func<ManualResetEventSlim, RdpJumpLoginRequest> ask, CancellationToken cancel)
    {
        if (_tab.IsClosed)
        {
            return null;
        }

        using var done = new ManualResetEventSlim(false);
        RdpJumpLoginRequest request = ask(done);
        _ = _tab.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ShowJumpLoginWhenReady(request, cancel));
        done.Wait(CancellationToken.None);
        return _tab.IsClosed ? null : request.Answer;
    }

    private void ShowJumpLoginWhenReady(RdpJumpLoginRequest request, CancellationToken cancel)
    {
        if (_tab.IsClosed || !_jumpMayAsk || cancel.IsCancellationRequested)
        {
            AnswerJumpLogin(request, null);
            return;
        }

        _tab.NoteAsked();
        EndObsoleteJumpLogin();
        _jumpLogin = request;
        if (!_tab.MayAsk)
        {
            _tab.StepOwnFormAsideFor(Owner!); // it holds the window, which could not come forward to ask
            _tab.SetBadge("asks", _tab.WarnBrush);
            return;
        }

        ShowJumpLogin(request);
    }

    private void ShowPendingJumpLogin()
    {
        if (_tab.IsClosed || !_tab.MayAsk || _jumpLogin is not { } request || _jumpLoginDialog is not null)
        {
            return;
        }

        ShowJumpLogin(request);
    }

    private void ShowJumpLogin(RdpJumpLoginRequest request)
    {
        if (_tab.IsClosed || _jumpLoginDialog is not null)
        {
            return;
        }

        Window? owner = Owner;
        if (owner is null)
        {
            AnswerJumpLogin(request, null);
            return;
        }

        _tab.StepOwnFormAsideFor(owner);
        if (!owner.IsEnabled)
        {
            _tab.SetBadge("asks", _tab.WarnBrush);
            _jumpLoginWait.For(owner);
            return;
        }

        _jumpLoginWait.Stop();
        (string jumpUser, _, _) = Session.ParseTarget(request.Jump.Target);
        string? message = request.Key is { } key
            ? (request.Attempt == 0 ? $"the key {key} is encrypted" : $"wrong passphrase for the key {key}")
            : request.Refused ?? "jump host";
        var page = new RdpLoginPage(
            $"jump host {request.Jump.Name} · {request.Jump.Target}",
            jumpUser,
            savedFor: null,
            message,
            save: false,
            lockUser: true,
            passphrase: request.Key is not null,
            question: request.Question,
            echoed: request.Echoed,
            instruction: request.Instruction);
        var dialog = new ModalDialog(owner, page, "rdp login", "RdpLoginDialog");
        _jumpLoginDialog = dialog;
        _tab.SetBadge("asks", _tab.WarnBrush);

        dialog.Cancelled += () => AnswerJumpLogin(request, null);
        dialog.Closed += (_, _) => page.ClearSecret(); // half typed, when the connection took the question with it
        page.Answered += answered =>
        {
            string? password = answered ? page.Password : null;
            page.ClearSecret();
            AnswerJumpLogin(request, password);
        };
        dialog.ShowOver();
    }

    /// <summary>The login went on without the answer to the page that is open, which ends as a terminal's question does.</summary>
    public void EndObsoleteJumpLogin()
    {
        if (_jumpLogin is { } obsolete)
        {
            AnswerJumpLogin(obsolete, null);
            _jumpMayAsk = true;
            _tab.SetBadgeOnUi("connecting", _tab.AccBrush);
        }
    }

    private void AnswerJumpLogin(RdpJumpLoginRequest request, string? answer)
    {
        if (request.Done.IsSet && !ReferenceEquals(_jumpLogin, request))
        {
            return;
        }

        request.Answer = answer;
        if (ReferenceEquals(_jumpLogin, request))
        {
            if (answer is null)
            {
                _jumpMayAsk = false; // a cancel ends the login: its server may have more to ask
            }

            _jumpLogin = null;
            _jumpLoginWait.Stop();
            ModalDialog? dialog = _jumpLoginDialog;
            _jumpLoginDialog = null;
            dialog?.CloseForm();
            _tab.ResumeDialogAfterPrompt();
            if (answer is not null && !_tab.IsClosed)
            {
                _tab.SetBadge("connecting", _tab.AccBrush);
            }
        }

        request.Done.Set();
    }

    /// <summary>Waits while another dialog holds the window (it is disabled), then shows what waits.</summary>
    private sealed class OwnerWait(Action show)
    {
        private Window? _owner;

        public void For(Window owner)
        {
            if (ReferenceEquals(_owner, owner))
            {
                return;
            }

            Stop();
            _owner = owner;
            owner.IsEnabledChanged += OnEnabled;
        }

        public void Stop()
        {
            if (_owner is { } owner)
            {
                owner.IsEnabledChanged -= OnEnabled;
                _owner = null;
            }
        }

        private void OnEnabled(object? sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true)
            {
                Stop();
                show();
            }
        }
    }
}
