using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// The questions a login asks in the terminal, and the lines typed after login.
public partial class SessionView
{
    internal void NoteAsked() => _attemptAsked = true;

    /// <summary>The original's reconnect rule, which a Duplicate gets.</summary>
    internal TypedSecretKind TypedSecret => _typedSecret;

    /// <summary>
    /// Asks a keyboard-interactive question in this tab's terminal. When the question's timer runs out it throws
    /// <see cref="TimeoutException"/>. Cancel or Escape returns null.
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
    /// Types the lines once per shell (PLAN.md 3.4), after its first output, or after 2 s for a slow login banner. They
    /// go one at a time, 200 ms apart, queued like typed keys. The first one waits 200 ms too, so a server with no
    /// shell has ended it by then (3.16).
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

    /// <summary>The shell has printed, so AFTER LOGIN need not wait the full 2 s.</summary>
    private void NoteShellFirstOutput(ReadOnlySpan<byte> data) => _firstOutput?.TrySetResult();

    /// <summary>
    /// Cancel is the default. Replace forgets the host's stored key of that type, saves the new one and connects again
    /// (PLAN.md 2.1). For a new type there is none to forget, and the action is Add.
    /// </summary>
    private void AskReplaceChangedHostKey(ChangedHostKey changed)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        string display = Session.DisplayHost(changed.Host, changed.Port);
        string type = changed.TypeName;
        bool newType = changed.OtherKnownTypes.Count > 0;
        string putty = changed.KnownToPutty switch
        {
            true => " · PuTTY on this PC already trusts this key",
            false => $" · PuTTY on this PC has a different {type} key",
            null => string.Empty,
        };
        string what = newType
            ? $"known_hosts has {string.Join(", ", changed.OtherKnownTypes)} for {display}, but the server sent a new {type} key {changed.Offered}{putty}"
            : $"the host key of {display} changed · stored {changed.Stored}, now {type} {changed.Offered}";
        window.Ask(
            $"{TabTitle}: {what} · expected only if the server's keys were changed on purpose, else someone may be in between · {(newType ? "trust the new key too?" : "replace the stored key?")}",
            newType ? "Add" : "Replace",
            () => ReplaceChangedHostKey(changed),
            onCancel: () =>
            {
                if (!IsFormShown)
                {
                    // The passwords were kept only for Replace.
                    PasswordField.Clear();
                    ProxyPasswordField.Clear();
                }
            },
            near: this,
            source: QuestionSource.App);
    }

    private void ReplaceChangedHostKey(ChangedHostKey changed) =>
        WatchAction(ReplaceChangedHostKeyAsync(changed), "saving the host key");

    private async Task ReplaceChangedHostKeyAsync(ChangedHostKey changed)
    {
        string path = KnownHostsPath;
        NewHostKeys.Note(Session.HostKeyIdOf(changed.Host, changed.Port, changed.Offered)); // noted before the file has it, as another tab may connect at once
        try
        {
            // Off the UI thread, as the write may wait for a program that has the file open.
            await Task.Run(() =>
            {
                KnownHosts hosts = KnownHosts.For(path);
                if (changed.OtherKnownTypes.Count > 0)
                {
                    // Not Replace: another tab or ssh may have saved one of this type since, and the card did not say so.
                    hosts.Append(changed.Host, changed.Port, changed.KeyType, changed.KeyBlob);
                }
                else
                {
                    hosts.Replace(changed.Host, changed.Port, changed.KeyType, changed.KeyBlob);
                }
            });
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
                EndWithoutDialog(failed); // the form is closed, so its message line is not shown
            }

            return;
        }

        if (IsClosed || IsConnecting || IsConnected || IsFormShown)
        {
            return; // the tab went on meanwhile
        }

        // This connects again as Reconnect on the status line does.
        _life.Paused();
        ShowPhase();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    /// <summary>
    /// The status line says that the login waits for its turn at a server (PLAN.md 3.6). When the turn comes, the
    /// earlier status is put back.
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

    /// <summary>The lines above a password question, which say whose login asks.</summary>
    private static string LoginLines(string host, string user) =>
        $"Please enter login information for {host}.\r\n" + (user.Length > 0 ? $"Username: {user}\r\n" : string.Empty);

    /// <summary>A question in the server's words, as the terminal prints it.</summary>
    private static string TerminalQuestion(string text) =>
        (text.EndsWith(' ') ? text : text + " ").Replace("\n", "\r\n", StringComparison.Ordinal);

    private void ShowServerText(string text) =>
        _login.ShowServerText(text.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n");

    /// <summary>The terminal stays, and the tab ends as after any cancel.</summary>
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
            // Save & Connect may have typed the computer's password before the gateway's was asked.
            PasswordField.Clear();
            GatewayPasswordField.Clear();
            ForgetRdpGatewayLogin();
        }

        ShowEnded("login cancelled", "failed", BadBrush);
        return false;
    }

    /// <summary>The tab's pill says <c>asks</c> while the connect thread waits for the answer.</summary>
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
            if (!_login.IsAsking) // if the next question ended this one, the badge stays with that one
            {
                SetBadgeOnUi("connecting", AccBrush);
            }
        }
    }

    /// <summary>
    /// As in OpenSSH: <c>y</c>/<c>yes</c> accepts, <c>n</c>/<c>no</c> or Escape/Ctrl+C declines, anything else asks
    /// again. There is no timer, as the server's grace time applies.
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
            _bridge.Show($"The authenticity of host '{display}' can't be established.\r\n");
            _bridge.Show($"{question.KeyType} key fingerprint is {question.Fingerprint}.\r\n");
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
    /// Whether a password that nobody is typing now may go to the server with the host key <paramref name="key"/>
    /// (PLAN.md 2.4). If that key is held, this tab's terminal asks. Null means the question got no answer.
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
    /// Prints <paramref name="introduce"/> and asks until the answer is y or n. Returns null on Escape, Ctrl+C, a
    /// cancelled connect or a closed tab.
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
