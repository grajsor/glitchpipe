using System.ComponentModel;
using System.Windows.Threading;

namespace Ssh.App;

// A second shell on one connection (Duplicate), the file tab beside it, and a server that gives no shell.
public partial class SessionView
{
    /// <summary>A connected SSH tab can give Duplicate a second shell on its connection; a shared tab falls back.</summary>
    // A shared tab shares too: every tab on the connection can open one more
    // shell, so a copy of a copy never logs in again (login-prompts goal 11).
    internal bool CanShareShell => !IsRdp && IsConnected && _session is { IsConnected: true };

    internal async Task<(Session? Shared, string? Refusal)> TryShareShellAsync()
    {
        if (!CanShareShell || _session is not { } session)
        {
            return (null, "not connected");
        }

        // Only the channel work runs off the UI thread (A-10/D-2): the members
        // above are read here, on the UI thread.
        uint columns = _columns;
        uint rows = _rows;
        return await Task.Run(() =>
        {
            Session? shared = session.OpenSharedShell(columns, rows, out string? refusal);
            return (shared, refusal);
        }).ConfigureAwait(true);
    }

    /// <summary>A Duplicate on the shared connection: its own terminal, no login.</summary>
    internal void AdoptSharedShell(Session shared, string firstTitle, LoginReuse? reuse, SavedSession? settings, TypedSecretKind typedSecret)
    {
        ArgumentNullException.ThrowIfNull(shared);
        _sharedWith = firstTitle;
        // The window's record marks a Duplicate: it now shares a connection.
        RecordChanged?.Invoke();
        // The copy's form holds the original's settings, as a Duplicate's
        // does: its own Duplicate, Reconnect and Edit Session need them.
        if (settings is not null)
        {
            ApplySavedSession(settings);
            _rdpSession = settings.Protocol == SessionProtocol.Rdp ? settings : null; // saved as rdp since: Reconnect connects that
            if (settings.Name.Length == 0)
            {
                SetLinkedSession(null);
                RecordChanged?.Invoke();
            }

            if (s_copied.TryGetValue(settings, out CopiedTab? from))
            {
                _forwardsGroup = from.Group;
                _groupForwards = [.. _formForwards];
                _tabForwards = [.. _formForwards];
            }
        }

        // The copy keeps what logged its connection on, in memory, so its own
        // Duplicate never asks even when it must fall back to a new connection.
        _loginReuse?.Dispose();
        _loginReuse = reuse?.Copy();
        _session = shared;
        _ranRdp = false;
        // The copy's sign question is registered on the connection: the one
        // agent handler asks the newest live tab, not the first one forever
        // (A-9).
        shared.AgentSignQuestion = question => AskAgentSign(shared, question);
        // A copy takes the original's own typed-secret rule, not the shared
        // session's stored password (T-1): a saved-password original retries
        // alone; a typed jump/proxy secret keeps asking.
        _typedSecret = typedSecret;
        shared.AgentSignatureUsed += OnAgentSignatureUsed;
        shared.ChannelRefused += OnChannelRefused;
        shared.SharedLeft += OnSharedLeft;
        _loginCommands = settings?.LoginCommands ?? string.Empty;

        // What a connect takes from the form, the copy takes too: its font, its
        // colours, its log and the X11 line on its status (review F102).
        _font = FormFont();
        _fontSize = FormFontSize();
        UseTerminalColours(FormTerminalColours());
        _logWanted = LogCheck.IsChecked == true;
        _x11Asked = (settings ?? new SavedSession()).OptionsWith(AppSettings.Current).X11;
        _agentWanted = ForwardAgentCheck.IsChecked == true;
        ApplyTerminalFont();
        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(_logWanted);
        shared.DataReceived += _bridge.Output;
        shared.DataReceived += NoteShellFirstOutput;
        shared.Closed += reason => OnSessionClosed(shared, reason);
        shared.ShellEndedAtOnce += OnShellEndedAtOnce;
        shared.Backlog.Full += OnBacklogFull;
        _bridge.Shell = shared;
        // The shell has waited for these subscriptions: start its reader now (A-11).
        shared.StartSharedShell();
        SendSize(shared);
        _life.Paused(); // a connect from the copy's own form may have failed while the shell was on its way
        _life.Connected();
        HasConnected = true;
        StartLatencyTimer();
        ShowPhase();
        ClearBadge();
        ShowMessage(string.Empty, "Dim");
        SetTitleParts(shared.User, shared.Host, shared.Port);
        _clipboardBlocked = false;
        StartLogIfWanted();
        UpdateConnectedStatus();
        NoteMissingShell(shared);
        StartLoginCommands(shared, _loginCommands);
        // The view was added and selected a moment ago; showing the terminal
        // before its first layout leaves the native control hidden.
        UpdateLayout();
        HideForm();
        FocusTerminal();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (IsClosed)
            {
                return;
            }

            UpdateLayout();
            HideForm();
            FocusTerminal();
        });
    }

    /// <summary>The server refused another shell: the copy connected anew, and says so.</summary>
    internal void ShowSharedFallback(string reason)
    {
        if (IsConnected) // else the line says why that one failed
        {
            SetStatus($"new connection: {reason}", WarnBrush);
        }
    }

    /// <summary>A diagnostic line when a shared copy cannot adopt its shell.</summary>
    internal void ShowSharedFailure(string message) => ShowMessage($"shared copy failed: {message}", "Bad");

    /// <summary>An account without a shell (PLAN.md 3.16): the terminal, which has at most what the shell printed as it ended, says why.</summary>
    private void NoteMissingShell(Session session)
    {
        if (!session.HasShell && !session.MissingShellNoted)
        {
            session.MissingShellNoted = true;
            if (session.ShellFailedAtOnce)
            {
                ResetTerminalModes(); // it may have printed some
            }

            ShowNotice(session.ShellFailedAtOnce
                ? "\r\n[the server ended the shell at once · the tab's menu has Files (SFTP) and Reconnect]\r\n"
                : "[the server gives this account no shell · Files (SFTP) in the tab's menu may work]\r\n");
        }
    }

    /// <summary>
    /// The server ended the shell at once and the connection goes on: the tab is one whose account has no shell
    /// (PLAN.md 3.16). A tab that is still connecting sees that itself when it takes its session.
    /// </summary>
    private void OnShellEndedAtOnce() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (IsClosed || IsConnecting || _session is not { HasShell: false } session)
        {
            return;
        }

        _loginCommandsRun?.Cancel();
        StopLog(update: false);
        NoteMissingShell(session);
        UpdateConnectedStatus();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasShell))); // the window's input to all tabs
    });

    /// <summary>The first tab's status counts its shared copies again.</summary>
    internal void RefreshSharedStatus() => UpdateConnectedStatus();

    /// <summary>Another tab on the connection closed: this one no longer says it is shared with it.</summary>
    private void OnSharedLeft() => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (!IsClosed && IsConnected)
        {
            UpdateConnectedStatus(keepPassingWord: true);
        }
    });

    /// <summary>Whether the live connection is to the server a file tab's files are of.</summary>
    internal bool IsOnServerOf(RemoteFiles files) => files.IsServerOf(_session);

    /// <summary>The same server, and the command the session has for its files is the one they were opened with.</summary>
    internal bool OpensFilesOf(RemoteFiles files) => IsOnServerOf(files) && _session?.FilesCommand == files.Command;

    /// <summary>The server's files on this tab's connection, for the file tab (PLAN.md 7.1).</summary>
    internal RemoteFiles? OpenFiles(out string? refusal) => OpenFiles(_session?.FilesCommand ?? string.Empty, out refusal);

    /// <summary>The same with a given command, for a file tab that opens its files again.</summary>
    internal RemoteFiles? OpenFiles(string command, out string? refusal)
    {
        if (_session is not { } session)
        {
            refusal = "the connection is gone";
            return null;
        }

        return session.OpenFiles(command, out refusal);
    }
}
