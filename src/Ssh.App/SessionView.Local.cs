using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Ssh.App;

// A tab with a program of this PC (PLAN.md 3.15).
public partial class SessionView
{
    /// <summary>
    /// Makes this tab the drawer's local entry and starts the local program in
    /// it (PLAN.md 3.15): the entry, a Duplicate of a local tab and a reopened
    /// one come here. False when the program did not start.
    /// </summary>
    public Task<bool> StartLocalTabAsync()
    {
        MakeLocal();
        return StartLocalAsync();
    }

    /// <summary>
    /// Marks this tab local before its program starts, so tabs.json records it
    /// as local even while it waits or if the program does not start.
    /// </summary>
    internal void MakeLocal()
    {
        _connectFromForm = false;
        if (!_localTab)
        {
            _localTab = true;
            RecordChanged?.Invoke();
        }
    }

    /// <summary>
    /// Starts the settings' local program under a pseudo console in this tab
    /// (PLAN.md 3.15), read again at every start so r and Restart use an
    /// edited one. <c>%VAR%</c> is expanded; empty is pwsh.exe, else
    /// powershell.exe, else cmd.exe. It starts in the user's profile folder.
    /// </summary>
    private async Task<bool> StartLocalAsync()
    {
        StopReconnect();
        HideSaveOffer();
        _loginCommandsRun?.Cancel();
        _loginCommands = string.Empty;
        _font = AppSettings.Current.LocalFont;
        _fontSize = AppSettings.Current.LocalFontSize;
        UseTerminalColours(string.Empty);

        string commandLine = LocalShell.Expand(AppSettings.Current.LocalProgram);
        if (commandLine.Length == 0)
        {
            commandLine = LocalShell.DefaultProgram(LocalShell.IsOnPath);
        }

        string folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _titleUser = string.Empty;
        _titleHost = LocalShell.ProgramNameOf(commandLine);
        _titleName = string.Empty;
        RefreshTitle();

        ShowTerminalSurface();
        BeginConnect();
        _askedField = null;
        SetBadge("connecting", AccBrush);
        ShowMessage(string.Empty, "Dim");
        SetStatus($"starting {LocalShell.ProgramNameOf(commandLine)}", DimBrush);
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
            return false;
        }

        if (IsClosed)
        {
            // The tab closed while its terminal was being made: start nothing.
            return false;
        }

        LocalShell shell;
        uint columns = _columns;
        uint rows = _rows;
        try
        {
            shell = await Task.Run(() => LocalShell.Open(commandLine, folder, [], columns, rows));
        }
        catch (LocalShellException ex)
        {
            if (IsClosed)
            {
                return false;
            }

            // A local tab has no form to go back to: it ends as an exit does,
            // with the reason in the terminal, Restart, r, and Edit Session…
            // for the program's box (PLAN.md 3.15).
            StopBusy();
            ShowNotice($"\r\n[{ex.Message} · press r to restart]\r\n");
            ShowEnded(ex.Message, "failed", BadBrush);
            return false;
        }

        if (IsClosed)
        {
            // The tab closed while the program started: DisposeSession found no
            // shell to close, so this one is closed here, or it would run on.
            _ = shell.DisposeAsync().AsTask();
            return false;
        }

        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(_logWanted);
        shell.DataReceived += _bridge.Output;
        shell.DataReceived += NoteShellFirstOutput;
        shell.Exited += code => OnLocalExited(shell, code);
        shell.Backlog.Full += OnBacklogFull;
        _local = shell;
        _bridge.Shell = shell;
        if (columns != _columns || rows != _rows)
        {
            shell.Resize(_columns, _rows); // the window changed while the program started
        }

        _life.Connected();
        HasConnected = true;
        ShowPhase();
        StopBusy();
        shell.StartReading();

        // The tab is titled by the program's name, whatever the title mode.
        _titleUser = string.Empty;
        _titleHost = shell.ProgramName;
        _titleName = string.Empty;
        RefreshTitle();

        // The log is the tab's own Log to File: a start keeps what this tab chose.
        _logFailure = string.Empty;
        _clipboardBlocked = false;
        StartLogIfWanted();
        ClearBadge();
        ResetActivity();
        RefreshActivityMark();
        UpdateConnectedStatus();
        RecordChanged?.Invoke();
        ShowMessage(string.Empty, "Dim");
        HideForm();
        FocusTerminal();
        return true;
    }

    /// <summary>
    /// The local program ended: the terminal keeps its text, the tab says how it
    /// ended, and r or Restart starts it again (PLAN.md 3.15).
    /// </summary>
    private void OnLocalExited(LocalShell shell, int code)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnLocalExited(shell, code));
            return;
        }

        if (IsClosed || !ReferenceEquals(_local, shell))
        {
            return;
        }

        StopLog(update: false);
        shell.DataReceived -= _bridge.Output;
        shell.Backlog.Full -= OnBacklogFull;
        shell.DataReceived -= NoteShellFirstOutput;
        _bridge.Shell = null;
        _local = null;
        _life.Ended();
        ResetActivity();
        RefreshActivityMark();
        _ = shell.DisposeAsync().AsTask();
        ResetTerminalModes();
        string name = shell.ProgramName;
        string text = LocalShell.ExitCodeText(code);
        ShowNotice($"\r\n[{name} exited with code {text} · press r to restart]\r\n");
        ShowEnded($"{name} exited with code {text}", "closed", code == 0 ? DimBrush : BadBrush);
    }
}
