using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

// What is typed in the tab: relaying it to other tabs, saved commands, the session log, and the tab's keys.
public partial class SessionView
{
    /// <summary>Which log start is current; a stale one closes what it opened.</summary>
    private int _logGeneration;

    /// <summary>The generation of the log being opened off the window's thread; 0 when none.</summary>
    private int _logOpening;

    /// <summary>Whether this tab is writing a log now (PLAN.md 5).</summary>
    public bool IsLogging => _log is not null;

    /// <summary>Typed keys, a saved command or a paste (its raw text), for relay to the other tabs.</summary>
    public event Action<string, InputKind>? UserTyped;

    public bool LeftOut
    {
        get => _leftOut;
        set => LeaveOut(value, byApp: false);
    }

    /// <summary>The tab came while input went to all tabs: it starts left out (PLAN.md 7), unless the user left it out already.</summary>
    public void LeaveOutOnArrival()
    {
        if (!_leftOut)
        {
            LeaveOut(true, byApp: true);
        }
    }

    /// <summary>Sending was switched: a tab that only the app left out is in again.</summary>
    public void TakeInAfterArrival()
    {
        if (_leftOutByApp)
        {
            LeaveOut(false, byApp: false);
        }
    }

    private void LeaveOut(bool leftOut, bool byApp)
    {
        _leftOutByApp = byApp;
        if (Set(ref _leftOut, leftOut, nameof(LeftOut)))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsLeftOutMark)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InputToggleTip)));
            UpdateConnectedStatus();
        }
    }

    /// <summary>Whether this tab receives the input sent to all tabs (the pill's mark).</summary>
    public bool ReceivesInput
    {
        get => _receivesInput;
        set => Set(ref _receivesInput, value);
    }

    /// <summary>
    /// While sending is on and this tab can take part, the pill's mark is a button to leave it out or back in (PLAN.md
    /// 5).
    /// </summary>
    public bool ShowsInputToggle
    {
        get => _showsInputToggle;
        set
        {
            if (Set(ref _showsInputToggle, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsLeftOutMark)));
                UpdateConnectedStatus();
            }
        }
    }

    public bool ShowsLeftOutMark => _showsInputToggle && _leftOut;

    public string InputToggleTip => _leftOutByApp
        ? "came while input went to all tabs · click to take it in"
        : _leftOut ? "left out of the input sent to all tabs · click to take it back"
        : "receives the input sent to all tabs · click to leave it out";

    /// <summary>How many tabs receive the typed input, this one included; 0 when sending is off.</summary>
    public void SetInputToTabs(int count)
    {
        if (_inputToTabs != count)
        {
            _inputToTabs = count;
            UpdateConnectedStatus();
        }
    }

    public IReadOnlyList<SavedCommand> SavedCommandList =>
        SavedCommands.TryParse(_linkedSession?.Commands ?? string.Empty, out IReadOnlyList<SavedCommand> commands, out _)
            ? commands
            : [];

    /// <summary>Sends a saved command as typed input, then Enter; the relay carries it when on.</summary>
    public void SendSavedCommand(string text)
    {
        if (!HasShell || text.Length == 0)
        {
            return;
        }

        ScrollToBottomIfNeeded();
        string line = text + "\r";
        _bridge.Send(line);
        UserTyped?.Invoke(line, InputKind.Text);
    }

    internal const string NoShell = "the terminal is not connected";

    /// <summary>
    /// Puts text on this tab's line as a paste of it would, for the user to send. This tab alone gets it, whatever goes
    /// to all tabs. Returns why it did not: a full-screen program takes letters for commands.
    /// </summary>
    internal string? TypeForUser(string text)
    {
        if (!HasShell)
        {
            return NoShell;
        }

        if (_bridge.Modes.AlternateScreen)
        {
            return "a program fills the terminal";
        }

        EndMarking();
        ScrollToBottomIfNeeded();
        _bridge.Send(PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste));
        return null;
    }

    /// <summary>
    /// Input from another tab. A paste goes through this tab's own filter, and Windows key records go only to a shell
    /// that asked for them.
    /// </summary>
    public void ReceiveOtherInput(string text, InputKind kind)
    {
        if (text.Length == 0 || !HasShell || (kind == InputKind.KeyRecords && !_bridge.Modes.Win32Keys))
        {
            return;
        }

        ScrollToBottomIfNeeded();
        _bridge.Send(kind == InputKind.Paste ? PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste) : text);
    }

    private void OnUserInput(string text)
    {
        if (!_relayingPaste)
        {
            UserTyped?.Invoke(text, _bridge.Modes.Win32Keys ? InputKind.KeyRecords : InputKind.Text);
        }
    }

    /// <summary>
    /// The typed tab's entry for tabs.json, marked if it is a shared shell. Null for a saved session or a form that
    /// cannot connect. During Edit Session… it is what it was before.
    /// </summary>
    public LastTab? RecordTyped
    {
        get
        {
            if (RecordSessionName.Length > 0)
            {
                return null;
            }

            // An RDP tab reconnects with what it connected with last, the user
            // its login dialog asked for included, not with the form.
            (SavedSession tab, SavedSession? last) = _formSnapshot is { } before
                ? (before.Form, before.Rdp)
                : (FormAsItStands(string.Empty), _rdpSession);
            LastTab? typed = LastTab.OfTyped(tab.Protocol == SessionProtocol.Rdp && last is not null ? last : tab);
            return typed is null ? null : typed with { Duplicate = IsSharedShell };
        }
    }

    public void ToggleLog()
    {
        if (LogOpening)
        {
            // The first click's log is still being opened: a second click does not start another.
            return;
        }

        if (_log is not null)
        {
            _logWanted = false;
            StopLog();
            return;
        }

        _logWanted = true;
        _logFailure = string.Empty;
        StartLog();
    }

    private void StartLogIfWanted()
    {
        if (_logWanted)
        {
            StartLog();
        }
    }

    /// <summary>A log is being opened for this tab, and no stop came since.</summary>
    private bool LogOpening => _logOpening != 0 && _logOpening == _logGeneration;

    private void StartLog() =>
        WatchAction(StartLogAsync(), "the log");

    private async Task StartLogAsync()
    {
        if (_log is not null || LogOpening || IsRdp)
        {
            return;
        }

        Session? session = _session;
        LocalShell? local = _local;
        if (!HasShell)
        {
            return;
        }

        string name = _titleName.Length > 0 && !IsOneOff ? _titleName : _titleHost;
        if (name.Length == 0)
        {
            name = local?.ProgramName ?? session?.Host ?? string.Empty;
        }

        string header = local is { } localShell
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"== local · {localShell.CommandLine} · in {localShell.Folder} · started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"== {session!.User}@{session.Host}:{session.Port} · started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==");
        int generation = ++_logGeneration;
        _logOpening = generation;
        try
        {
            _ = LogSweep.SweepAsync(AppSettings.Current.EffectiveLogFolder, AppSettings.Current.LogKeepDays);
            string folder = AppSettings.Current.EffectiveLogFolder;
            bool timestamps = AppSettings.Current.LogTimestamps;

            // Opening a log makes and reads its folder; on an unreachable share that waits out the SMB timeout, so it
            // is done off the window's thread.
            SessionLog log = await Task.Run(() => SessionLog.Start(folder, name, header, timestamps)).ConfigureAwait(true);
            if (generation != _logGeneration || _log is not null || IsRdp || !HasShell)
            {
                // The tab stopped wanting a log meanwhile: close what it made.
                log.Close();
                return;
            }

            log.Failed += reason => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                if (!ReferenceEquals(_log, log))
                {
                    return;
                }

                _bridge.Log = null;
                _log = null;
                _logFailure = reason;
                UpdateConnectedStatus();
            });
            _log = log;
            _logFailure = string.Empty;
            _bridge.Log = log;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            bool expected = ex is IOException or UnauthorizedAccessException or ArgumentException;
            string reason = expected ? ex.Message : Faults.Words(Faults.Report(ex));
            if (generation == _logGeneration)
            {
                _logFailure = $"log not written: {reason}";
                _bridge.HoldForLog(false); // a log turned on later starts there
            }
        }
        finally
        {
            if (_logOpening == generation)
            {
                _logOpening = 0;
            }
        }

        UpdateConnectedStatus();
    }

    /// <summary>Stops the log; its own thread writes its last text and the stopped line.</summary>
    private void StopLog(bool update = true)
    {
        // A start still in flight must not attach to a tab that stopped wanting a log.
        _logGeneration++;
        _bridge.Log = null; // with what is held for a log that is not open yet
        _log?.Close();
        _log = null;
        if (update)
        {
            UpdateConnectedStatus();
        }
    }

    private void SessionView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int before = KeyTracePath is null ? 0 : ScrolledBack();

        // Typing in the find bar or paste box, buttons included, is not for the terminal.
        TextBox? field = FindBar.IsKeyboardFocusWithin ? FindField : PasteBox.Child is { IsKeyboardFocusWithin: true } ? PasteBoxText : null;
        if (IsConnecting && e.Key == Key.Escape && !_login.IsAsking && field is null)
        {
            e.Handled = true;
            CancelConnect();
            TraceWpfKey(e, "handled-cancel", before, ScrolledBack());
            return;
        }

        // WPF sees keys first; copy and paste are ours (keys on the Keyboard page, PLAN.md 5).
        KeyMap keys = AppSettings.Current.KeyMap;
        bool copy = keys.Matches(KeyCommand.Copy, e);
        if (field is not null)
        {
            if (copy || keys.Matches(KeyCommand.Paste, e) || keys.Matches(KeyCommand.PasteAlso, e))
            {
                e.Handled = true;
                if (copy)
                {
                    field.Copy();
                }
                else
                {
                    field.Paste();
                }

                TraceWpfKey(e, "field", before, ScrolledBack());
                return;
            }
        }
        else if ((copy && _terminal is not null && !IsRdp) ||
            ((IsConnected || _login.IsAsking) && (keys.Matches(KeyCommand.Paste, e) || keys.Matches(KeyCommand.PasteAlso, e))))
        {
            e.Handled = true;
            if (copy)
            {
                CopySelection("copy-key");
            }
            else
            {
                Paste();
            }

            TraceWpfKey(e, copy ? "handled-copy" : "handled-paste", before, ScrolledBack());
            return;
        }

        // In the terminal itself FilterTerminalMessage has the scroll keys.
        if (FindBar.IsKeyboardFocusWithin && CanScrollHistory &&
            (keys.Matches(KeyCommand.ScrollPageUp, e) || keys.Matches(KeyCommand.ScrollPageDown, e)))
        {
            e.Handled = true;
            ScrollPage(keys.Matches(KeyCommand.ScrollPageUp, e));
            TraceWpfKey(e, "handled-scroll", before, ScrolledBack());
            return;
        }

        // Font zoom as in Windows Terminal: Ctrl with plus, minus or 0 by default; Shift allowed for a US "+". Works
        // after the connection ended too.
        if (_terminal is not null && ZoomStep(keys, e) is int step)
        {
            e.Handled = true;
            Zoom(step);
            TraceWpfKey(e, "handled-zoom", before, ScrolledBack());
            return;
        }

        TraceWpfKey(e, "pass", before, ScrolledBack());
    }
}
