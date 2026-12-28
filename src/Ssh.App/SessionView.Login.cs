using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// What a login asks in the terminal: passwords, codes, host keys; and what is typed after it.
public partial class SessionView
{
    /// <summary>This attempt has asked the user something.</summary>
    internal void NoteAsked() => _attemptAsked = true;

    /// <summary>The original's reconnect rule, handed to a Duplicate (T-1).</summary>
    internal TypedSecretKind TypedSecret => _typedSecret;

    /// <summary>
    /// A keyboard-interactive question in this tab's terminal: the connection
    /// dialog steps aside, the terminal takes the keyboard when this tab is
    /// active, and the question's own timer ends it. A timer timeout is a
    /// <see cref="TimeoutException"/>; Cancel/Escape returns null.
    /// </summary>
    private string? AskTimed(string text, bool hidden, CancellationToken connectToken)
    {
        SuspendDialogForPrompt();
        FocusTerminalOnUi();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(connectToken);
        timer.CancelAfter(TimeSpan.FromSeconds(LoginPrompt.TimeoutSeconds));
        try
        {
            string? answer = AskLogin(TerminalQuestion(text), hidden, timer.Token, serversWords: true);
            if (answer is null && timer.IsCancellationRequested && !connectToken.IsCancellationRequested)
            {
                throw new TimeoutException();
            }

            return answer;
        }
        finally
        {
            ResumeDialogAfterPrompt();
        }
    }

    /// <summary>
    /// A shell of this tab started: its AFTER LOGIN lines are typed once the
    /// shell has printed something (or 2 s after it started, for a slow login
    /// banner), one at a time, 200 ms apart, queued like typed keys
    /// (PLAN.md 3.4). The first waits 200 ms too: a server that gives no shell
    /// prints that and has ended it by then (3.16). Once per shell.
    /// </summary>
    private void StartLoginCommands(Session session, string commands)
    {
        if (!session.HasShell || !SavedSession.TryParseLoginCommands(commands, out IReadOnlyList<string> lines, out _) || lines.Count == 0)
        {
            return;
        }

        _loginCommandsRun?.Cancel();
        var run = new CancellationTokenSource();
        _loginCommandsRun = run;
        Task firstOutput = _firstOutput?.Task ?? Task.CompletedTask;
        _ = Task.Run(async () =>
        {
            try
            {
                using var window = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                Task fallback = Task.Delay(TimeSpan.FromSeconds(2), window.Token);
                await Task.WhenAny(firstOutput, fallback).ConfigureAwait(false);
                window.Cancel();
                for (int i = 0; i < lines.Count && !run.Token.IsCancellationRequested; i++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), run.Token).ConfigureAwait(false);
                    session.Write(System.Text.Encoding.UTF8.GetBytes(lines[i] + "\r"), takeOwnership: true);
                }
            }
            catch (OperationCanceledException)
            {
                // The tab closed, or a new shell replaced this one.
            }
            catch (ObjectDisposedException)
            {
                // The session went away while the lines were waiting.
            }
        });
    }

    /// <summary>The shell printed: AFTER LOGIN need not wait out its 2 s window.</summary>
    private void NoteShellFirstOutput(ReadOnlySpan<byte> data) => _firstOutput?.TrySetResult();

    /// <summary>
    /// A changed host key, after its failure line: the stored and the new
    /// fingerprint, Replace or Cancel (the default, as every question). Replace
    /// forgets that host's stored key of that type, saves the new one and
    /// connects again (PLAN.md 2.1).
    /// </summary>
    private void AskReplaceChangedHostKey(ChangedHostKey changed)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        string display = Session.DisplayHost(changed.Host, changed.Port);
        window.Ask(
            $"{TabTitle}: the host key of {display} changed · stored {changed.Stored}, now {Session.FriendlyKeyType(changed.KeyType)} {changed.Offered} · expected only if the server's keys were changed on purpose, else someone may be in between · replace the stored key?",
            "Replace",
            () => ReplaceChangedHostKeyAsync(changed),
            onCancel: () =>
            {
                if (!IsFormShown)
                {
                    // Kept for Replace alone.
                    PasswordField.Clear();
                    ProxyPasswordField.Clear();
                }
            },
            near: this,
            source: QuestionSource.App);
    }

    /// <summary>Replace: the stored key of that type becomes the server's, then connect again.</summary>
    private async void ReplaceChangedHostKeyAsync(ChangedHostKey changed)
    {
        string path = KnownHostsPath;
        NewHostKeys.Note(Session.HostKeyIdOf(changed.Host, changed.Port, changed.Offered)); // before the file has it: another tab may connect at once
        try
        {
            // Off the window's thread: the write waits a moment for a program that has the file open.
            await Task.Run(() => KnownHosts.For(path).Replace(changed.Host, changed.Port, changed.KeyType, changed.KeyBlob));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string failed = $"known_hosts could not be written: {ex.Message}";
            if (IsClosed || IsConnecting || IsConnected || IsFormShown)
            {
                ShowMessage(failed, "Bad");
            }
            else
            {
                EndWithoutDialog(failed); // the form is closed: its message line is not on screen
            }

            return;
        }

        if (IsClosed || IsConnecting || IsConnected || IsFormShown)
        {
            return; // the tab went on meanwhile
        }

        // Connects again as Reconnect does from the status line.
        _life.Paused();
        ShowPhase();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    /// <summary>
    /// Says on the status line that the login waits for its turn at a server (PLAN.md 3.6), and
    /// once it has come what stands there now.
    /// </summary>
    private Action<string?> LoginTurnLine(CancellationToken connect)
    {
        (string text, Brush brush) = _underPassingWord is { } under ? (under.Text, under.Brush) : (StatusText.Text, StatusText.Foreground);
        return host => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed || !IsConnecting || connect.IsCancellationRequested)
            {
                return;
            }

            if (host is null)
            {
                SetStatus(text, brush);
            }
            else
            {
                SetStatus($"waiting · {LoginTurns.AtOnce} other tabs are logging in to {host}", DimBrush);
            }
        });
    }

    /// <summary>The lines above a question for a password: whose login asks.</summary>
    private static string LoginLines(string host, string user) =>
        $"Please enter login information for {host}.\r\n" + (user.Length > 0 ? $"Username: {user}\r\n" : string.Empty);

    /// <summary>A question in the server's words, as the terminal prints it.</summary>
    private static string TerminalQuestion(string text) =>
        (text.EndsWith(' ') ? text : text + " ").Replace("\n", "\r\n", StringComparison.Ordinal);

    private void ShowServerText(string text) =>
        _login.ShowServerText(text.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n");

    /// <summary>The login question was cancelled: the terminal stays, the tab ends as any cancel does.</summary>
    internal bool CancelLogin()
    {
        if (IsClosed)
        {
            return false;
        }

        StopBusy();
        DisposeRdpTunnel();
        if (IsRdp)
        {
            // Save & Connect may have typed the computer's before the gateway's was asked.
            PasswordField.Clear();
            GatewayPasswordField.Clear();
            ForgetRdpGatewayLogin();
        }

        ShowEnded("login cancelled", "failed", BadBrush);
        return false;
    }

    /// <summary>
    /// A question in the terminal: the tab's pill says <c>asks</c> while the
    /// connect thread waits, then it is connecting again.
    /// </summary>
    private string? AskLogin(string question, bool hidden, CancellationToken cancel, string? login = null, bool serversWords = false)
    {
        _attemptAsked = true;
        SetBadgeOnUi("asks", WarnBrush);
        try
        {
            return _login.Ask(question, hidden, cancel, login, serversWords);
        }
        finally
        {
            if (!_login.IsAsking) // one that the next question ended leaves the badge to it
            {
                SetBadgeOnUi("connecting", AccBrush);
            }
        }
    }

    /// <summary>
    /// An SSH tab asks its host-key question in its terminal, as OpenSSH does:
    /// the answer is echoed, <c>y</c>/<c>yes</c> accepts, <c>n</c>/<c>no</c>
    /// declines, anything else asks again, and Escape/Ctrl+C declines. There
    /// is no timer: the server's own grace time applies.
    /// </summary>
    private bool AskHostKeyInTerminal(HostKeyQuestion question, CancellationToken cancel)
    {
        if (IsClosed)
        {
            return false;
        }

        string display = Session.DisplayHost(question.Host, question.Port);
        question.Accept = AskYesNo(question.NotSaved ? "Accept? (y/n): " : "Accept and save? (y/n): ", Introduce, cancel) == true;
        return question.Accept;

        void Introduce()
        {
            if (question.OtherKnownTypes.Count == 0)
            {
                _bridge.Show($"The authenticity of host '{display}' can't be established.\r\n");
                _bridge.Show($"{question.KeyType} key fingerprint is {question.Fingerprint}.\r\n");
            }
            else
            {
                _bridge.Show(
                    $"known_hosts has {string.Join(", ", question.OtherKnownTypes)} for {display}, " +
                    $"but the server sent a new {question.KeyType} key {question.Fingerprint}.\r\n");
                _bridge.Show("This is expected only if the server's keys were changed on purpose.\r\n");
            }

            if (question.PuttyLine is { } putty)
            {
                _bridge.Show(putty + "\r\n");
            }

            if (question.NotSaved)
            {
                _bridge.Show(KeyNotSaved + "\r\n");
            }
        }
    }

    /// <summary>
    /// Whether a password that nobody is typing now may go to the server with the key <paramref name="key"/> (PLAN.md
    /// 2.4): asked while the key is held, in this tab's terminal. Null when the question ended without an answer.
    /// </summary>
    private bool? MaySendPassword(string key, string target, string lines, CancellationToken cancel)
    {
        if (!NewHostKeys.Holds(key))
        {
            return true;
        }

        (_, string host, int port) = Session.ParseTarget(target);
        bool? send = AskYesNo(
            "Send it? (y/n): ",
            () => _login.Say($"The host key of {Session.DisplayHost(host, port)} is new. The password is not sent by itself.\r\n", lines),
            cancel);
        if (send == true)
        {
            NewHostKeys.Trust(key);
        }

        return send;
    }

    /// <summary>
    /// A y/n question in the terminal below what <paramref name="introduce"/> prints; anything else asks again. Null
    /// when it ended without an answer: Escape, Ctrl+C, a cancelled connect, a closed tab.
    /// </summary>
    private bool? AskYesNo(string question, Action introduce, CancellationToken cancel)
    {
        SuspendDialogForPrompt();
        FocusTerminalOnUi();
        try
        {
            introduce();
            while (!IsClosed)
            {
                string? answer = AskLogin(question, hidden: false, cancel);
                if (answer is null)
                {
                    break;
                }

                string choice = answer.Trim();
                if (choice.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                    choice.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (choice.Equals("n", StringComparison.OrdinalIgnoreCase) ||
                    choice.Equals("no", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                _bridge.Show("Please type y or n: \r\n");
            }

            return null;
        }
        finally
        {
            ResumeDialogAfterPrompt();
        }
    }

    internal const string KeyNotSaved = "known_hosts is UTF-16, which ssh cannot read: the key is not saved until you save the file as UTF-8.";
}
