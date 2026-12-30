using System.ComponentModel;
using System.Windows.Threading;

namespace Ssh.App;

public partial class SessionView
{
    /// <summary>Every tab on a connection can open one more shell, a shared one too, so a copy of a copy never logs in again.</summary>
    internal bool CanShareShell => !IsRdp && IsConnected && _session is { IsConnected: true };

    internal async Task<(Session? Shared, string? Refusal)> TryShareShellAsync()
    {
        if (!CanShareShell || _session is not { } session)
        {
            return (null, "not connected");
        }

        // Only the channel work runs off the UI thread. The members above are read here, on the UI thread.
        uint columns = _columns;
        uint rows = _rows;
        return await Task.Run(() =>
        {
            Session? shared = session.OpenSharedShell(columns, rows, out string? refusal);
            return (shared, refusal);
        }).ConfigureAwait(true);
    }

    /// <summary>A Duplicate gets its own terminal and no login.</summary>
    internal void AdoptSharedShell(Session shared, string firstTitle, LoginReuse? reuse, SavedSession? settings, TypedSecretKind typedSecret)
    {
        ArgumentNullException.ThrowIfNull(shared);
        _sharedWith = firstTitle;
        // tabs.json records that this Duplicate shares a connection.
        RecordChanged?.Invoke();
        // The copy's form holds the original's settings, which its own Duplicate, Reconnect and Edit Session need.
        if (settings is not null)
        {
            ApplySavedSession(settings);
            SetRdpSession(settings.Protocol == SessionProtocol.Rdp ? settings : null); // saved as RDP since, so Reconnect connects that
            if (settings.Name.Length == 0)
            {
                SetLinkedSession(null);
                RecordChanged?.Invoke();
            }

            if (s_copied.TryGetValue(settings, out CopiedTab? from))
            {
                _forwardsGroup = from.Group;
                _forwardsGroup.Copies.Add(this);
                _groupForwards = OwnForwards();
                _tabForwards = OwnForwards();
            }
        }

        // The copy keeps the login secrets in memory, so its own Duplicate never asks, even on a new connection.
        _loginReuse?.Dispose();
        _loginReuse = reuse?.Copy();
        _session = shared;
        _ranRdp = false;
        // The one agent handler on the connection then asks the newest live tab, not always the first.
        shared.AgentSignQuestion = question => AskAgentSign(shared, question);
        // The copy takes the original's typed-secret rule, not the shared session's password. So a saved-password
        // original retries by itself, and a typed jump host or proxy secret keeps asking.
        _typedSecret = typedSecret;
        shared.AgentSignatureUsed += OnAgentSignatureUsed;
        shared.ChannelRefused += OnChannelRefused;
        shared.SharedLeft += OnSharedLeft;
        shared.ForwardsChanged += OnForwardsChanged; // it may get the forwards of a closed tab
        _loginCommands = settings?.LoginCommands ?? string.Empty;

        // The copy takes from its record what a connect takes: font, colours, log, agent and X11.
        _font = _own.Form.Font;
        _fontSize = _own.Form.FontSize;
        UseTerminalColours(_own.Form.TerminalColours);
        _logWanted = _own.Form.Log;
        _x11Asked = (settings ?? new SavedSession()).OptionsWith(AppSettings.Current).X11;
        _agentWanted = _own.Form.ForwardAgent;
        ApplyTerminalFont();
        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(_logWanted);
        shared.DataReceived += _bridge.Output;
        shared.DataReceived += NoteShellFirstOutput;
        shared.Closed += reason => OnSessionClosed(shared, reason);
        shared.ShellEndedAtOnce += OnShellEndedAtOnce;
        shared.Backlog.Full += OnBacklogFull;
        _bridge.Shell = shared;
        // The shell's reader starts only after these subscriptions.
        shared.StartSharedShell();
        SendSize(shared);
        _life.Paused(); // a connect from the copy's own form may have failed meanwhile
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
        if (_forwardsGroup is { Owner: null } group)
        {
            WatchAction(HandForwardsOnAsync(group), "taking over the forwards"); // the original closed meanwhile
        }

        StartLoginCommands(shared, _loginCommands);
        // The view was just added. Showing the terminal before its first layout leaves the native control hidden.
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

    /// <summary>The server refused another shell, so the copy made a new connection and says so.</summary>
    internal void ShowSharedFallback(string reason)
    {
        if (IsConnected) // else the line says why the new one failed
        {
            SetStatus($"new connection: {reason}", WarnBrush);
        }
    }

    internal void ShowSharedFailure(string message) => ShowMessage($"shared copy failed: {message}", "Bad");

    /// <summary>The copy could not take the shell, or failed while taking it.</summary>
    internal async Task GiveBackSharedShellAsync(Session shared, string reason, SavedSession? settings)
    {
        bool taken = ReferenceEquals(_session, shared);
        if (taken)
        {
            await DropLiveConnectionAsync();
        }
        else
        {
            await shared.DisposeAsync();
        }

        if (IsClosed)
        {
            return;
        }

        // Its terminal may take seconds to fail: a copy that the user has given settings meanwhile stays as it is.
        bool becomes = !taken && settings is not null && !IsFormShown && _own.Form.Host.Length == 0;
        if (becomes)
        {
            Become(settings!);
        }

        ShowSharedFailure(reason);
        if (taken || becomes)
        {
            EndWithoutDialog();
        }
    }

    /// <summary>Says in the terminal why an account has no shell (PLAN.md 3.16).</summary>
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

    /// <summary>The connection goes on, so the account has no shell (PLAN.md 3.16). A connecting tab finds this out itself.</summary>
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

    /// <summary>The first tab counts its shared copies again.</summary>
    internal void RefreshSharedStatus() => UpdateConnectedStatus();

    /// <summary>Another tab on the connection closed, so this one may no longer say it is shared.</summary>
    private void OnSharedLeft() => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (!IsClosed && IsConnected)
        {
            UpdateConnectedStatus(keepPassingWord: true);
        }
    });

    /// <summary>Whether the live connection goes to the server of a file tab's files.</summary>
    internal bool IsOnServerOf(RemoteFiles files) => files.IsServerOf(_session);

    /// <summary>The same server, and the session's files command is the one the files were opened with.</summary>
    internal bool OpensFilesOf(RemoteFiles files) => IsOnServerOf(files) && _session?.FilesCommand == files.Command;

    /// <summary>Opens the server's files on this tab's connection, for the file tab (PLAN.md 7.1).</summary>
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
