using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary><c>Gateway</c>: this asks for the RD Gateway's login, not the computer's.</summary>
internal sealed record RdpLoginRequest(SavedSession Session, string? Message, bool Save, bool Gateway);

/// <summary>One question of a jump host's login; the connect's thread waits on <c>Done</c>.</summary>
internal sealed record RdpJumpLoginRequest(JumpHost Jump, int Attempt, ManualResetEventSlim Done)
{
    public string? Key { get; init; }

    /// <summary>The server's keyboard-interactive question; null when the password method or a key asks.</summary>
    public string? Question { get; init; }
    public bool Echoed { get; init; }

    /// <summary>What the server refused before this question, in words; null when nothing was.</summary>
    public string? Refused { get; init; }

    public string Instruction { get; } = Jump.Auth.Instruction;

    public string? Answer { get; set; }
}

/// <summary>
/// What a remote desktop's tab asks in dialogs of its own, having no terminal (PLAN.md 3.9, 3.13): its login, and its
/// jump host's unknown key, passwords, passphrases and codes. A question waits, with <c>asks</c> on the pill, until its
/// tab may ask and no other dialog holds the window. The connect's thread waits for the jump host's answers; it always
/// gets one, the first: from the page, from <see cref="JumpDone"/> as the connect ends, from <see cref="Close"/>, or at
/// once when the question comes too late or the tab has no window; a login also when its server went on without it or
/// asks the next thing. All but <see cref="AskHostKey"/> and <see cref="AskJumpLogin"/> runs on the window's thread.
/// </summary>
internal sealed class RdpQuestions
{
    private readonly SessionView _tab;
    private readonly OwnerWait _loginWait;
    private readonly JumpPrompt<HostKeyRequest, bool> _hostKeyPrompt;
    private readonly JumpPrompt<RdpJumpLoginRequest, string?> _jumpLoginPrompt;
    private RdpLoginPage? _loginPage;
    private ModalDialog? _loginDialog;
    private RdpLoginRequest? _pendingLogin;

    /// <summary>The login page that is open, kept so it can wait again (PLAN.md 7, tab groups).</summary>
    private RdpLoginRequest? _shownLogin;
    private bool _jumpMayAsk;

    public RdpQuestions(SessionView tab)
    {
        _tab = tab;
        _loginWait = new OwnerWait(ShowPendingLogin);
        _hostKeyPrompt = new JumpPrompt<HostKeyRequest, bool>(
            this,
            request => request.Done,
            request => request.Question.Accept,
            (request, accepted) => request.Question.Accept = accepted,
            declined: false,
            buildDialog: ShowHostKey);
        _jumpLoginPrompt = new JumpPrompt<RdpJumpLoginRequest, string?>(
            this,
            request => request.Done,
            request => request.Answer,
            (request, answer) => request.Answer = answer,
            declined: null,
            buildDialog: ShowJumpLogin,
            onArrival: () =>
            {
                _tab.NoteAsked();
                EndObsoleteJumpLogin();
            },
            onDeclined: () =>
            {
                _jumpMayAsk = false; // a cancel ends the login: its server may have more to ask
            });
    }

    private sealed record HostKeyRequest(HostKeyQuestion Question, ManualResetEventSlim Done);

    /// <summary>The login page is open, or waits to be.</summary>
    public bool AsksLogin => _loginDialog is not null || _pendingLogin is not null;

    private Window? Owner => _tab.OwnerWindow ?? Window.GetWindow(_tab);

    /// <summary>Opens what was waiting, once the tab may ask or its window came forward.</summary>
    public void ShowWaiting()
    {
        ShowPendingLogin();
        _hostKeyPrompt.ShowPending();
        _jumpLoginPrompt.ShowPending();
    }

    /// <summary>A connect through a jump host begins: its questions are asked from here on.</summary>
    public void JumpMayAsk() => _jumpMayAsk = true;

    /// <summary>That connect is over, however it went: open questions end with it.</summary>
    public void JumpDone()
    {
        _jumpMayAsk = false;
        AnswerWhatIsOpen();
    }

    /// <summary>The tab was closed: nothing is asked any more, and a waiting connect thread goes on.</summary>
    public void Close()
    {
        _pendingLogin = null;
        AnswerWhatIsOpen();
        _loginWait.Stop();
        _hostKeyPrompt.StopWaiting();
        _jumpLoginPrompt.StopWaiting();
        CloseLogin();
    }

    private void AnswerWhatIsOpen()
    {
        _jumpLoginPrompt.DeclineCurrent();
        _hostKeyPrompt.DeclineCurrent();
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

        // Another modal (Settings, the connection form) owns the window: open this one when it closes, rather than
        // stack a second ModalDialog and re-enable the owner early.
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

        // Escape, the caption × and the page's Cancel all end the tab the same way; Edit Session… on the status line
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
    /// The tab lost the keyboard: the page waits again, so no dialog takes the keyboard from the group being typed in
    /// (PLAN.md 7).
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
    /// An RDP tab's jump host asks its unknown key in the tab's own dialog, as an SSH tab asks in its terminal (PLAN.md
    /// 3.13). Runs on the connect thread, which waits for the answer: the page opens on the UI thread once the tab is
    /// shown and no other modal is up. Closing the tab declines and releases it.
    /// </summary>
    public bool AskHostKey(HostKeyQuestion question, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (_tab.IsClosed)
        {
            return false;
        }

        using var done = new ManualResetEventSlim(false);
        return _hostKeyPrompt.Ask(new HostKeyRequest(question, done), cancel);
    }

    private ModalDialog ShowHostKey(Window owner, HostKeyRequest request, Action<bool> answer)
    {
        // The SSH tab's terminal words; Cancel is the default (PLAN.md 3.13).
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

        // Accept, Cancel, Escape and the caption × all close the page; only Accept trusts the key.
        dialog.Cancelled += () => answer(false);
        page.Chosen += choice => answer(ReferenceEquals(choice, accept));
        return dialog;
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
        return _jumpLoginPrompt.Ask(ask(done), cancel);
    }

    private ModalDialog ShowJumpLogin(Window owner, RdpJumpLoginRequest request, Action<string?> answer)
    {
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

        dialog.Cancelled += () => answer(null);
        dialog.Closed += (_, _) => page.ClearSecret(); // half typed, when the connection took the question with it
        page.Answered += answered =>
        {
            string? password = answered ? page.Password : null;
            page.ClearSecret();
            answer(password);
        };
        return dialog;
    }

    /// <summary>The login went on without the open page's answer: it ends, as a terminal's question does.</summary>
    public void EndObsoleteJumpLogin()
    {
        if (_jumpLoginPrompt.DeclineCurrent())
        {
            _jumpMayAsk = true;
            _tab.SetBadgeOnUi("connecting", _tab.AccBrush);
        }
    }

    /// <summary>
    /// One jump host's question in the tab's dialog: holds the request, waits for the tab and for the window, shows the
    /// page once, takes the first answer only, closes the dialog, sets the badge and releases the connect's thread.
    /// </summary>
    private sealed class JumpPrompt<TRequest, TAnswer>
        where TRequest : class
    {
        private readonly RdpQuestions _questions;
        private readonly Func<TRequest, ManualResetEventSlim> _done;
        private readonly Func<TRequest, TAnswer> _readAnswer;
        private readonly Action<TRequest, TAnswer> _writeAnswer;
        private readonly TAnswer _declined;
        private readonly Func<Window, TRequest, Action<TAnswer>, ModalDialog> _buildDialog;
        private readonly Action? _onArrival;
        private readonly Action? _onDeclined;
        private readonly OwnerWait _wait;
        private TRequest? _current;
        private ModalDialog? _dialog;

        public JumpPrompt(
            RdpQuestions questions,
            Func<TRequest, ManualResetEventSlim> done,
            Func<TRequest, TAnswer> readAnswer,
            Action<TRequest, TAnswer> writeAnswer,
            TAnswer declined,
            Func<Window, TRequest, Action<TAnswer>, ModalDialog> buildDialog,
            Action? onArrival = null,
            Action? onDeclined = null)
        {
            _questions = questions;
            _done = done;
            _readAnswer = readAnswer;
            _writeAnswer = writeAnswer;
            _declined = declined;
            _buildDialog = buildDialog;
            _onArrival = onArrival;
            _onDeclined = onDeclined;
            _wait = new OwnerWait(ShowPending);
        }

        private SessionView Tab => _questions._tab;

        public TAnswer Ask(TRequest request, CancellationToken cancel)
        {
            _ = Tab.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => WhenReady(request, cancel));
            _done(request).Wait(CancellationToken.None); // a cancel answers it too
            return Tab.IsClosed ? _declined : _readAnswer(request);
        }

        public void ShowPending()
        {
            if (Tab.IsClosed || !Tab.MayAsk || _current is not { } request || _dialog is not null)
            {
                return;
            }

            Show(request);
        }

        public void StopWaiting() => _wait.Stop();

        public bool DeclineCurrent()
        {
            if (_current is not { } current)
            {
                return false;
            }

            Answer(current, _declined);
            return true;
        }

        private void WhenReady(TRequest request, CancellationToken cancel)
        {
            // A cancelled connect may still reach its question, even after the next one started.
            if (Tab.IsClosed || !_questions._jumpMayAsk || cancel.IsCancellationRequested)
            {
                Answer(request, _declined);
                return;
            }

            _onArrival?.Invoke();
            _current = request;
            if (!Tab.MayAsk)
            {
                Tab.StepOwnFormAsideFor(_questions.Owner!); // it holds the window, which could not come forward to ask
                Tab.SetBadge("asks", Tab.WarnBrush);
                return;
            }

            Show(request);
        }

        private void Show(TRequest request)
        {
            if (Tab.IsClosed || _dialog is not null)
            {
                return;
            }

            Window? owner = _questions.Owner;
            if (owner is null)
            {
                Answer(request, _declined);
                return;
            }

            // This tab's own connection form steps aside, as for a terminal question. Another modal (Settings) owns the
            // window: open the page when it closes, rather than stack a second ModalDialog and re-enable the owner early.
            Tab.StepOwnFormAsideFor(owner);
            if (!owner.IsEnabled)
            {
                Tab.SetBadge("asks", Tab.WarnBrush);
                _wait.For(owner);
                return;
            }

            _wait.Stop();
            ModalDialog dialog = _buildDialog(owner, request, answer => Answer(request, answer));
            _dialog = dialog;
            Tab.SetBadge("asks", Tab.WarnBrush);
            dialog.ShowOver();
        }

        private void Answer(TRequest request, TAnswer answer)
        {
            // A page event can arrive after the tab closed and declined: the first answer is the only one.
            if (_done(request).IsSet && !ReferenceEquals(_current, request))
            {
                return;
            }

            _writeAnswer(request, answer);
            if (ReferenceEquals(_current, request))
            {
                bool declined = EqualityComparer<TAnswer>.Default.Equals(answer, _declined);
                if (declined)
                {
                    _onDeclined?.Invoke();
                }

                _current = default;
                _wait.Stop();
                ModalDialog? dialog = _dialog;
                _dialog = null;
                dialog?.CloseForm();
                Tab.ResumeDialogAfterPrompt();
                if (!declined && !Tab.IsClosed)
                {
                    Tab.SetBadge("connecting", Tab.AccBrush);
                }
            }

            _done(request).Set();
        }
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
