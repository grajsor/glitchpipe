using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>The file tab's command line (PLAN.md 7.1), in the app's own terminal control.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The tab calls Close, which cancels the running command.")]
public partial class FileConsole : UserControl
{
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmChar = 0x0102;
    private const int WmSetFocus = 0x0007;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int MkLButton = 0x1;
    private const int VkDown = 0x28;

    private TerminalControl? _terminal;
    private HwndHost? _host;
    private IntPtr _hwnd;
    private TerminalBridge? _bridge;
    private LineEditor? _editor;
    private FileCommands? _commands;
    private Action? _stopCopies;
    private Func<ColorScheme>? _scheme;
    private ColorScheme _appliedScheme;
    private CancellationTokenSource? _running;

    /// <summary>A Tab that waits for its answer; null too once it was given up.</summary>
    private CancellationTokenSource? _completing;
    private bool _rightPressTookSelection;
    private IntPtr _pressed; // where the left button went down
    private bool _dragged; // and whether the pointer has left that place since
    private bool _closed;

    public FileConsole()
    {
        InitializeComponent();
        Loaded += async (_, _) => await PrepareAsync().ConfigureAwait(true);
    }

    /// <summary>The terminal took the keyboard.</summary>
    public event Action? Focused;

    /// <summary>Ctrl+Up asks for the pane last used.</summary>
    public event Action? PaneRequested;

    /// <summary>F2, F5, F6, F7 and F8 from the command line.</summary>
    public event Action<KeyCommand>? PaneKey;

    /// <summary>Another program holds the clipboard: what was not done, for the tab's status line; null once a copy or a paste has worked.</summary>
    public event Action<string?>? ClipboardHeld;

    public string Prompt
    {
        get => _editor?.Prompt ?? string.Empty;
        set
        {
            if (_editor is not null && !_closed)
            {
                GiveUpTab(); // it was asked for the folder shown before
                _editor.Prompt = value;
            }
        }
    }

    /// <summary><paramref name="scheme"/> is the terminal colours of the session the tab belongs to.</summary>
    public void Init(IFileDesk desk, Action stopCopies, Func<ColorScheme> scheme)
    {
        ArgumentNullException.ThrowIfNull(desk);
        _scheme = scheme;
        _stopCopies = stopCopies;
        _bridge = new TerminalBridge();
        _bridge.Resized += (columns, _) => _editor!.Columns = (int)Math.Max(columns, 1);
        _editor = new LineEditor(text => _bridge.Show(text)) { Prompt = ">" };
        _bridge.InputWithoutSession += text =>
        {
            GiveUpTab();
            _editor.Feed(text);
        };
        _editor.Entered += line => _ = RunAsync(line);
        _editor.TabPressed += () => _ = CompleteAsync();
        _editor.Interrupted += OnInterrupted;
        _commands = new FileCommands(desk);
    }

    public void Print(string text) => Dispatcher.InvokeAsync(() =>
    {
        if (!_closed)
        {
            _editor?.Print(text);
        }
    });

    public void Clear() => Dispatcher.InvokeAsync(() =>
    {
        if (!_closed)
        {
            _editor?.Clear();
        }
    });

    /// <summary>Quoted names at the line's caret; the keyboard stays where it is.</summary>
    public void InsertNames(IReadOnlyCollection<string> quoted)
    {
        if (!_closed)
        {
            GiveUpTab();
            _editor?.InsertNames(quoted);
        }
    }

    public void FocusConsole()
    {
        if (Window.GetWindow(this) is { } own && AppWindows.AnotherInFront(own))
        {
            return; // Windows' own focus would bring this window forward (PLAN.md 7.2)
        }

        if (_terminal is not null)
        {
            _ = _terminal.Focus();
        }

        if (_hwnd != IntPtr.Zero)
        {
            _ = SetFocus(_hwnd);
        }
    }

    public void SettingsChanged(AppSettings before, AppSettings after)
    {
        if (_terminal is null || _bridge is null)
        {
            return;
        }

        // Only what changed is re-applied: an Apply that touched another page
        // must not rebuild this terminal's theme or reset its cursor (J-4).
        if (!string.Equals(before.TerminalFont, after.TerminalFont, StringComparison.Ordinal) ||
            before.TerminalFontSize != after.TerminalFontSize ||
            _appliedScheme != _scheme!())
        {
            ApplyTheme(_terminal);
        }

        if (before.WordDelimiters != after.WordDelimiters)
        {
            SetWordDelimiters(_terminal);
        }

        if (before.CursorShape != after.CursorShape || before.CursorBlink != after.CursorBlink)
        {
            _bridge.Show(SessionView.CursorStyleSequence);
        }
    }

    /// <summary>The session's terminal colours changed.</summary>
    public void SchemeChanged()
    {
        if (_terminal is not null && _appliedScheme != _scheme!())
        {
            ApplyTheme(_terminal);
        }
    }

    private void ApplyTheme(Microsoft.Terminal.Wpf.TerminalControl terminal)
    {
        (string family, int size) = Font();
        _appliedScheme = _scheme!();
        terminal.SetTheme(SessionView.MakeTheme(_appliedScheme), family, (short)size, SessionView.ThemeBackground(_appliedScheme));
        Surface.Background = SessionView.ThemeBackgroundBrush(_appliedScheme);
        _editor!.PromptColour = ColorSchemes.Prompt(_appliedScheme);
    }

    private static void SetWordDelimiters(Microsoft.Terminal.Wpf.TerminalControl terminal)
    {
        string delimiters = AppSettings.Current.WordDelimiters.Contains(' ')
            ? AppSettings.Current.WordDelimiters
            : AppSettings.Current.WordDelimiters + " ";
        _ = TerminalNative.SetWordDelimiters(terminal, delimiters);
    }

    public void Close()
    {
        _closed = true;
        ComponentDispatcher.ThreadFilterMessage -= Filter;

        // Not Cancel: the command would go on, and close its channel, on this thread.
        _ = _running?.CancelAsync();
        GiveUpTab();
        _commands?.Close();
        if (_host is not null)
        {
            _host.MessageHook -= HostHook;
        }

        if (_terminal is not null)
        {
            HwndHost? host = _host;
            _terminal = null;
            _host = null;
            _hwnd = IntPtr.Zero;
            ConsoleHost.Content = null;
            host?.Dispose();
        }
    }

    private async Task PrepareAsync()
    {
        if (_terminal is not null || _closed || _bridge is null || _editor is null)
        {
            return;
        }

        TerminalNative.SetHistorySize(AppSettings.Current.ScrollbackLines);
        var terminal = new TerminalControl();
        AutomationProperties.SetAutomationId(terminal, "FilesTerminal");
        AutomationProperties.SetName(terminal, "File terminal");
        ConsoleHost.Content = terminal;

        if (!terminal.IsLoaded)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs e) => loaded.TrySetResult();
            terminal.Loaded += OnLoaded;
            try
            {
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
                ConsoleHost.Content = null;
                return;
            }
            finally
            {
                terminal.Loaded -= OnLoaded;
            }

            if (_closed)
            {
                SessionView.FindHwndHost(terminal)?.Dispose();
                ConsoleHost.Content = null;
                return;
            }
        }

        ApplyTheme(terminal);
        terminal.Connection = _bridge;
        _bridge.Show(SessionView.CursorStyleSequence);
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        if (_closed)
        {
            SessionView.FindHwndHost(terminal)?.Dispose();
            ConsoleHost.Content = null;
            return;
        }

        _terminal = terminal;
        SchemeChanged(); // meanwhile, perhaps
        TerminalNative.SetSnapOnInput(terminal, true);
        SetWordDelimiters(terminal);

        _editor.Columns = (int)Math.Max(terminal.Columns, 1);

        _host = SessionView.FindHwndHost(terminal);
        _hwnd = _host?.Handle ?? IntPtr.Zero;
        if (_hwnd != IntPtr.Zero)
        {
            ComponentDispatcher.ThreadFilterMessage += Filter;
            _host!.MessageHook += HostHook;
        }

    }

    /// <summary>WM_SETFOCUS is sent, not posted: the thread filter never sees it.</summary>
    private IntPtr HostHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmSetFocus)
        {
            Focused?.Invoke();
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// The terminal window's keys, before its own procedure: the command line
    /// has no shell behind it, so the text feeds the editor. The control's
    /// posted keys never reach its connection when there is no session, so the
    /// messages are read here.
    /// </summary>
    private void Filter(ref MSG msg, ref bool handled)
    {
        if (handled || _closed || msg.hwnd != _hwnd || _editor is null)
        {
            return;
        }

        if (msg.message == WmChar)
        {
            GiveUpTab();
            _editor.Feed(((char)(long)msg.wParam).ToString());
            handled = true;
            return;
        }

        if (msg.message is not (WmKeyDown or WmSysKeyDown))
        {
            // As in a terminal tab: a click marks nothing, and a move this short is one.
            if (msg.message == WmLButtonDown)
            {
                (_pressed, _dragged) = (msg.lParam, false);
            }
            else if (msg.message == WmMouseMove && ((long)msg.wParam & MkLButton) != 0)
            {
                _dragged |= SessionView.Distance(msg.lParam, _pressed) > AppSettings.Current.ClickDriftPixels;
                handled = !_dragged;
            }

            if (msg.message == WmLButtonUp)
            {
                CopySelection();
                return;
            }

            if (msg.message == WmRButtonDown)
            {
                handled = true;
                FocusConsole();
                _rightPressTookSelection = ConfirmSelectionCopy();
            }
            else if (msg.message == WmRButtonUp)
            {
                handled = true;
                bool paste = !_rightPressTookSelection &&
                    ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 || AppSettings.Current.RightClickPastes);
                _rightPressTookSelection = false;
                if (paste)
                {
                    Paste();
                }
            }

            return;
        }

        int key = (int)(long)msg.wParam;
        bool repeated = ((long)msg.lParam & (1L << 30)) != 0;
        if (AppSettings.Current.KeyMap.Matches(KeyCommand.FileView, key, Keyboard.Modifiers))
        {
            // The console keeps the OS focus while the tab is open, so View
            // must reach the tab from here too (PLAN.md 7.1).
            handled = true;
            GiveUpTab();
            if (!repeated)
            {
                PaneKey?.Invoke(KeyCommand.FileView);
            }

            return;
        }

        (ConsoleAction action, KeyCommand? command) = ConsoleKeys.For(key, Keyboard.Modifiers, AppSettings.Current.KeyMap);
        if (action == ConsoleAction.None)
        {
            return;
        }

        handled = true;
        if (action != ConsoleAction.Complete)
        {
            GiveUpTab();
        }

        switch (action)
        {
            case ConsoleAction.Complete:
                _ = CompleteAsync();
                return;
            case ConsoleAction.Enter:
                // Once per press: an Enter that closed a dialog, still held, must not run the line.
                if (!repeated)
                {
                    _editor.Feed("\r");
                }

                return;
            case ConsoleAction.Panes:
                PaneRequested?.Invoke();
                return;
            case ConsoleAction.Console:
                FocusConsole();
                return;
            case ConsoleAction.PaneKey:
                if (!(repeated && FileView.OncePerPress(command!.Value)))
                {
                    PaneKey?.Invoke(command!.Value);
                }

                return;
            case ConsoleAction.Paste:
                Paste();
                return;
            case ConsoleAction.Edit:
                string? feed = key switch
                {
                    0x25 => "\u001b[D",
                    0x27 => "\u001b[C",
                    0x24 => "\u001b[H",
                    0x23 => "\u001b[F",
                    0x2E => "\u001b[3~",
                    0x26 => "\u001b[A",
                    0x28 => "\u001b[B",
                    0x55 => "\u0015",
                    _ => null,
                };
                if (feed is not null)
                {
                    _editor.Feed(feed);
                }

                return;
            default:
                return;
        }
    }

    private async Task RunAsync(string line)
    {
        if (_running is not null || _commands is null || _editor is null)
        {
            return;
        }

        _running = new CancellationTokenSource();
        int columns = _editor.Columns;
        _editor.Busy = true;
        try
        {
            await Task.Run(() => _commands.RunAsync(line, columns, _running.Token)).ConfigureAwait(true);
        }
        finally
        {
            _running.Dispose();
            _running = null;
            if (!_closed)
            {
                _editor.Busy = false;
            }
        }
    }

    /// <summary>
    /// A key, a paste or another folder came while Tab still waits: nothing of it goes into the line any more.
    /// Not Cancel, as above.
    /// </summary>
    private void GiveUpTab()
    {
        _ = _completing?.CancelAsync();
        _completing = null;
    }

    private async Task CompleteAsync()
    {
        // Another Tab meanwhile asks the same: it waits with the first.
        if (_commands is null || _editor is null || _running is not null || _completing is not null || _closed)
        {
            return;
        }

        string line = _editor.Line;
        int cursor = _editor.Cursor;
        Completion? completion = null;
        using var completing = new CancellationTokenSource();
        _completing = completing;
        try
        {
            completion = await Task.Run(() => _commands.CompleteAsync(line, cursor, completing.Token)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nobody waits for this task. A folder that cannot be read has nothing to complete, whatever the reason.
        }

        if (completing.IsCancellationRequested)
        {
            return;
        }

        _completing = null;
        if (completion is null || _editor.Line != line || _editor.Cursor != cursor)
        {
            return;
        }

        if (completion.Choices.Count > 0)
        {
            _editor.Print(FileCommands.InColumns([.. completion.Choices.Select(FileWords.Visible)], _editor.Columns));
            return;
        }

        _editor.Replace(completion.Start, completion.Length, completion.Text, completion.After);
    }

    private void OnInterrupted(bool dropped)
    {
        if (_running is { } running)
        {
            _ = running.CancelAsync();
            return;
        }

        if (!dropped)
        {
            _stopCopies?.Invoke();
        }
    }

    /// <summary>As in a terminal tab (PLAN.md 6). True when the press was spent on the marked text and must not paste.</summary>
    private bool ConfirmSelectionCopy()
    {
        if (_terminal is null)
        {
            return false;
        }

        bool marked = !string.IsNullOrEmpty(TerminalNative.GetSelection(_terminal));
        if (!marked || CopySelection())
        {
            _ = TerminalNative.TakeSelection(_terminal);
        }

        return marked;
    }

    /// <summary>False when another program holds the clipboard.</summary>
    private bool CopySelection()
    {
        string? selection = _terminal is null ? null : TerminalNative.GetSelection(_terminal);
        if (string.IsNullOrEmpty(selection))
        {
            return true;
        }

        if (!ClipboardWatch.TryCopy(selection))
        {
            ClipboardHeld?.Invoke("nothing was copied");
            return false;
        }

        ClipboardHeld?.Invoke(null);
        return true;
    }

    private void Paste()
    {
        if (_editor is null)
        {
            return;
        }

        if (!ClipboardWatch.TryRead(out string text))
        {
            ClipboardHeld?.Invoke("nothing was pasted");
            return;
        }

        ClipboardHeld?.Invoke(null);
        if (text.Length > 0)
        {
            GiveUpTab();
            _editor.Paste(text);
        }
    }

    private static (string Family, int Size) Font() =>
        (AppSettings.Current.TerminalFont, AppSettings.Current.TerminalFontSize);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);
}
