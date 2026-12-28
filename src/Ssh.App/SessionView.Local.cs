using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Ssh.App;

// A tab that runs a program on this PC (PLAN.md 3.15).
public partial class SessionView
{
    /// <summary>Used by the local entry, a Duplicate and a reopened tab (PLAN.md 3.15). False when the program did not start.</summary>
    public Task<bool> StartLocalTabAsync()
    {
        MakeLocal();
        return StartLocalAsync();
    }

    /// <summary>Done before the program starts, so tabs.json records the tab as local even if it waits or fails.</summary>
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
    /// Starts the local program under a pseudo console, in the user's profile folder (PLAN.md 3.15). The setting is
    /// read at each start, so r and Restart use an edited one. <c>%VAR%</c> is expanded. Empty means pwsh.exe, else
    /// powershell.exe, else cmd.exe.
    /// </summary>
    private async Task<bool> StartLocalAsync()
    {
        try
        {
            return await StartLocalCoreAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The tab ends as after an exit, and not the app (PLAN.md, When the app fails).
            string reason = $"the program did not start, because of {Faults.Words(Faults.Report(ex))}";
            if (_local is { } shell)
            {
                LetGoOfLocal(shell);
            }

            if (IsClosed)
            {
                return false;
            }

            StopBusy();
            ShowNotice($"\r\n[{reason} · press r to restart]\r\n");
            ShowEnded(reason, "failed", BadBrush);
            return false;
        }
    }

    private async Task<bool> StartLocalCoreAsync()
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
            // The tab closed while its terminal was being made, so nothing is started.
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

            // A local tab has no form to go back to. It ends as after an exit, with the reason in the terminal, and
            // Edit Session… opens the program's box (PLAN.md 3.15).
            StopBusy();
            ShowNotice($"\r\n[{ex.Message} · press r to restart]\r\n");
            ShowEnded(ex.Message, "failed", BadBrush);
            return false;
        }

        if (IsClosed)
        {
            // The tab closed while the program started. DisposeSession found no shell, so this one is closed here, or
            // it would keep running.
            _ = shell.DisposeAsync().AsTask();
            return false;
        }

        _local = shell; // from here on the tab closes it
        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(_logWanted);
        shell.DataReceived += _bridge.Output;
        shell.DataReceived += NoteShellFirstOutput;
        shell.Exited += code => OnLocalExited(shell, code);
        shell.Backlog.Full += OnBacklogFull;
        _bridge.Shell = shell;
        if (columns != _columns || rows != _rows)
        {
            shell.Resize(_columns, _rows); // the window was resized during the start
        }

        _life.Connected();
        HasConnected = true;
        ShowPhase();
        StopBusy();
        shell.StartReading();

        // The program's name is the title, whatever the title mode.
        _titleUser = string.Empty;
        _titleHost = shell.ProgramName;
        _titleName = string.Empty;
        RefreshTitle();

        // A start keeps the tab's own Log to File choice.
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

    private void LetGoOfLocal(LocalShell shell)
    {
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
    }

    /// <summary>The terminal keeps its text, and r or Restart starts the program again (PLAN.md 3.15).</summary>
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

        LetGoOfLocal(shell);
        string name = shell.ProgramName;
        string text = LocalShell.ExitCodeText(code);
        ShowNotice($"\r\n[{name} exited with code {text} · press r to restart]\r\n");
        ShowEnded($"{name} exited with code {text}", "closed", code == 0 ? DimBrush : BadBrush);
    }
}
