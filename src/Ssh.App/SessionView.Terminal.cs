using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

// The terminal control: making it, its size, font, colours, focus and history.
public partial class SessionView
{
    /// <summary>The session's scheme; empty or unknown means the settings'.</summary>
    private string _terminalColours = string.Empty;

    /// <summary>True also after the connection was lost.</summary>
    internal bool TerminalShowing => _terminal is not null;

    private void FocusTerminalOnUi()
    {
        if (IsClosed)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            FocusTerminalByItself();
            return;
        }

        InvokeUnlessClosing(FocusTerminalByItself);
    }

    /// <summary>False on the alternate screen: it has no history, and the scroll keys are the program's.</summary>
    internal bool CanScrollHistory => _terminal is not null && !_bridge.Modes.AlternateScreen;

    /// <summary>Moves the view a page up or down the history (PLAN.md 6).</summary>
    internal void ScrollPage(bool up)
    {
        if (CanScrollHistory)
        {
            TerminalNative.ScrollPage(_terminal!, up);
        }
    }

    /// <summary>Repairs a garbled screen and empties the scrollback, without telling the server.</summary>
    internal void ResetScreen()
    {
        if (_terminal is null)
        {
            return;
        }

        _bridge.Reset();
        SayInPassing("screen reset", OkBrush); // the status that was there comes back after
        FocusTerminal();
    }

    /// <summary>
    /// Terminal colours saved elsewhere (another tab, the drawer) show here at once, and in the form for the next
    /// connect. Unsaved ones chosen in this tab stay.
    /// </summary>
    private void FollowTerminalColours(string colours)
    {
        string before = _formFilled.TerminalColours;
        if (string.Equals(before, colours, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _formFilled = _formFilled with { TerminalColours = colours };
        if (_formSnapshot is { } snapshot)
        {
            _formSnapshot = snapshot with
            {
                Form = snapshot.Form.TerminalColours == before ? snapshot.Form with { TerminalColours = colours } : snapshot.Form,
                Filled = (snapshot.Filled.Form with { TerminalColours = colours }, snapshot.Filled.Login),
            };
        }

        if (FormTerminalColours() == before)
        {
            ShowTerminalColours(colours);
        }

        if (_terminalColours == before)
        {
            UseTerminalColours(colours);
        }
    }

    private void FillColours()
    {
        AddColour(string.Empty);
        foreach (string name in SessionColours.Names)
        {
            AddColour(name);
        }

        void AddColour(string name)
        {
            var item = new ComboBoxItem { Content = ColourItem(name), Tag = name };
            System.Windows.Automation.AutomationProperties.SetName(item, name.Length == 0 ? "none" : name);
            _ = FormColour.Items.Add(item);
        }

        static StackPanel ColourItem(string name)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = SessionColours.BrushFor(name),
                Visibility = name.Length == 0 ? Visibility.Hidden : Visibility.Visible,
            });
            row.Children.Add(new TextBlock { Text = name.Length == 0 ? "none" : name, VerticalAlignment = VerticalAlignment.Center });
            return row;
        }
    }

    /// <summary>Settings were saved: apply again only what changed.</summary>
    public void SettingsChanged(AppSettings before, AppSettings after)
    {
        if (before.ColorScheme != after.ColorScheme)
        {
            bool chosen = TerminalColoursCombo.SelectedIndex <= 0;
            TerminalColoursCombo.Items[0] = DefaultSchemeChoice();
            if (chosen)
            {
                TerminalColoursCombo.SelectedIndex = 0;
            }
        }

        if (before.Compression != after.Compression || before.KeepAliveSeconds != after.KeepAliveSeconds)
        {
            ShowDefaults();
        }

        if (!FontCombo.Items.Contains(AppSettings.Current.TerminalFont))
        {
            FontCombo.Items.Add(AppSettings.Current.TerminalFont);
        }

        if (_terminal is not null &&
            (before.WordDelimiters != after.WordDelimiters || before.ScrollToBottomOnInput != after.ScrollToBottomOnInput))
        {
            string delimiters = AppSettings.Current.WordDelimiters.Contains(' ')
                ? AppSettings.Current.WordDelimiters
                : AppSettings.Current.WordDelimiters + " ";
            _ = TerminalNative.SetWordDelimiters(_terminal, delimiters);
            _ = TerminalNative.SetSnapOnInput(_terminal, AppSettings.Current.ScrollToBottomOnInput);
        }

        if (_terminal is not null && KeywordHighlight.Spec(before, _appliedScheme) != KeywordHighlight.Spec(after, _appliedScheme))
        {
            TerminalNative.SetKeywords(_terminal, KeywordHighlight.Spec(after, _appliedScheme));
        }

        _bridge.ServerSetsClipboard = AppSettings.Current.ServerSetsClipboard;
        if (AppSettings.Current.ServerSetsClipboard && _clipboardBlocked)
        {
            _clipboardBlocked = false;
            UpdateConnectedStatus();
        }

        UpdateAgentForwardingState();
        if (IsConnected && before.AgentForwarding != after.AgentForwarding)
        {
            UpdateConnectedStatus();
        }

        if (IsLocal)
        {
            // A local tab uses the settings' local font (PLAN.md 3.15), so an edit shows at once.
            _font = AppSettings.Current.LocalFont;
            _fontSize = AppSettings.Current.LocalFontSize;
        }

        ApplyTerminalFont();
        if (_terminal is not null && (before.CursorShape != after.CursorShape || before.CursorBlink != after.CursorBlink))
        {
            // After the theme, which carries the shape: a running tab follows only the VT sequence (PLAN.md 5).
            ShowSettingsCursor();
        }

        if (before.TabTitle != after.TabTitle)
        {
            RefreshTitle();
            TakeTitle();
        }
    }

    /// <summary>The session's colours, else the settings' (PLAN.md 3.3).</summary>
    internal ColorScheme TerminalScheme => ColorSchemes.Named(_terminalColours) ?? AppSettings.Current.ColorScheme;

    private void UseTerminalColours(string colours)
    {
        if (_terminalColours == colours)
        {
            return;
        }

        _terminalColours = colours;
        if (_terminal is null)
        {
            TerminalSurface.Background = ThemeBackgroundBrush(TerminalScheme);
        }

        ApplyTerminalFont();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TerminalScheme)));
    }

    /// <summary>The session's font and colours, else the settings'. Called on connect and when the default changes.</summary>
    public void ApplyTerminalFont()
    {
        if (_terminal is null)
        {
            return;
        }

        (string Family, int Size) font = TerminalFont();
        ColorScheme scheme = TerminalScheme;
        if (font != _appliedFont || scheme != _appliedScheme)
        {
            if (scheme == _appliedScheme)
            {
                // Only the font: colours and cursor that a program has set stay.
                _terminal.SetFont(font.Family, (short)font.Size);
            }
            else
            {
                _bridge.ChangeTheme(() => _terminal.SetTheme(MakeTheme(scheme), font.Family, (short)font.Size, ThemeBackground(scheme)));
                TerminalNative.SetKeywords(_terminal, KeywordHighlight.Spec(AppSettings.Current, scheme));
                FollowFind(); // the scroll bar marks use the scheme's yellow
            }

            _cellPixelsKey = default; // a new font can leave the pixels, rows and columns the same
            TerminalSurface.Background = ThemeBackgroundBrush(scheme);
            _appliedFont = font;
            _appliedScheme = scheme;
        }
    }

    /// <summary>The session's font, else the settings', with the tab's zoom.</summary>
    private (string Family, int Size) TerminalFont()
    {
        int size = _fontSize > 0 ? _fontSize : AppSettings.Current.TerminalFontSize;
        return (_font.Length > 0 ? _font : AppSettings.Current.TerminalFont,
            Math.Clamp(size + _zoom, AppSettings.MinFontSize, AppSettings.MaxFontSize));
    }

    /// <summary>That many points bigger (above 0) or smaller (below), or back to the tab's size (0).</summary>
    internal void Zoom(int step)
    {
        int size = _fontSize > 0 ? _fontSize : AppSettings.Current.TerminalFontSize;
        _zoom = step == 0 ? 0 : Math.Clamp(_zoom + step, AppSettings.MinFontSize - size, AppSettings.MaxFontSize - size);
        ApplyTerminalFont();
    }

    /// <summary>
    /// Makes the tab's terminal, in the font it has now; a desktop only needs its view laid out once, or it cannot take
    /// the keyboard. Call while the tab is selected, so a background startup tab can load it. Null, or why the terminal
    /// could not start.
    /// </summary>
    internal async Task<string?> TryPrepareAsync(SessionProtocol protocol)
    {
        if (protocol == SessionProtocol.Rdp)
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            return null;
        }

        try
        {
            await PrepareTerminalAsync();
            ApplyTerminalFont();
            return null;
        }
        catch (Exception ex) when (IsTerminalFault(ex))
        {
            return $"terminal could not start: {ex.Message}";
        }
    }

    /// <summary>What making a terminal can throw, and is told as it is; anything else is a fault of the app.</summary>
    internal static bool IsTerminalFault(Exception ex) =>
        ex is InvalidOperationException or IOException or UnauthorizedAccessException or COMException or TimeoutException;

    /// <summary>For a caller with more to undo than <see cref="TryPrepareAsync"/> does; as there, while the tab is selected.</summary>
    internal async Task PrepareTerminalAsync()
    {
        ShowTerminalSurface();
        if (_terminal is not null)
        {
            return;
        }

        if (!TerminalNative.SetHistorySize(AppSettings.Current.ScrollbackLines))
        {
            throw new InvalidOperationException($"the terminal refused a history of {AppSettings.Current.ScrollbackLines} lines");
        }

        var terminal = new TerminalControl();
        AutomationProperties.SetAutomationId(terminal, "TerminalControl");
        AutomationProperties.SetName(terminal, "Terminal");
        TerminalHost.Content = terminal;
        TerminalHost.Visibility = Visibility.Visible;

        if (!terminal.IsLoaded)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs e) => loaded.TrySetResult();
            terminal.Loaded += OnLoaded;
            try
            {
                await loaded.Task.WaitAsync(TerminalLoadDeadline);
            }
            catch (TimeoutException) when (IsClosed)
            {
                // Closed before it was shown: it goes below.
            }
            catch (TimeoutException)
            {
                // The next connect makes a new one.
                FindHwndHost(terminal)?.Dispose();
                if (ReferenceEquals(TerminalHost.Content, terminal))
                {
                    TerminalHost.Content = null;
                }

                throw;
            }
            finally
            {
                terminal.Loaded -= OnLoaded;
            }

            if (DropIfClosed(terminal))
            {
                return;
            }
        }

        // SCREENS.md 2, 3: Cascadia Mono 13 px (10 pt) unless the session or settings say otherwise; the scheme's real
        // ANSI colours.
        _appliedFont = TerminalFont();
        _appliedScheme = TerminalScheme;
        terminal.SetTheme(MakeTheme(_appliedScheme), _appliedFont.Family, (short)_appliedFont.Size, ThemeBackground(_appliedScheme));
        TerminalSurface.Background = ThemeBackgroundBrush(_appliedScheme);
        terminal.Connection = _bridge;
        ShowSettingsCursor();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (DropIfClosed(terminal))
        {
            return;
        }

        _terminal = terminal;
        if (!TerminalNative.SetSnapOnInput(terminal, AppSettings.Current.ScrollToBottomOnInput))
        {
            throw new InvalidOperationException("the terminal refused the snap-on-input setting");
        }

        _scrollChangedSubscription = TerminalNative.ScrollChanged(
            terminal,
            () =>
            {
                ClearHover();
                if (_scrollHelpQueued)
                {
                    // The queued update reads the current position, so one per burst of scroll changes is enough.
                    return;
                }

                _scrollHelpQueued = true;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    _scrollHelpQueued = false;
                    UpdateScrollHelp();
                });
            });
        string delimiters = AppSettings.Current.WordDelimiters.Contains(' ')
            ? AppSettings.Current.WordDelimiters
            : AppSettings.Current.WordDelimiters + " ";
        if (!TerminalNative.SetWordDelimiters(terminal, delimiters))
        {
            throw new InvalidOperationException("the terminal refused the word delimiters");
        }

        TerminalNative.SetUrlDetection(terminal, true);
        TerminalNative.SetKeywords(terminal, KeywordHighlight.Spec(AppSettings.Current, _appliedScheme));

        _terminalHost = FindHwndHost(terminal);
        _terminalHwnd = _terminalHost?.Handle ?? IntPtr.Zero;
        if (_terminalHost is not null)
        {
            StartupTrace.Mark("first-terminal");
            _terminalHost.MessageHook += TerminalMessageHook;
        }

        _columns = (uint)Math.Max(terminal.Columns, 1);
        _rows = (uint)Math.Max(terminal.Rows, 1);
        if (_terminalHwnd != IntPtr.Zero)
        {
            _mouseFilter = FilterTerminalMessage;
            ComponentDispatcher.ThreadFilterMessage += _mouseFilter;
        }
    }

    /// <summary>The tab was closed while its terminal was being made: DisposeSession found none, so it goes here.</summary>
    private bool DropIfClosed(TerminalControl terminal)
    {
        if (IsClosed)
        {
            FindHwndHost(terminal)?.Dispose();
            TerminalHost.Content = null;
        }

        return IsClosed;
    }

    /// <summary>The scheme's colours, not design tokens (PLAN.md 6).</summary>
    internal static TerminalTheme MakeTheme(ColorScheme scheme)
    {
        (int background, int foreground, int selection, int[] colors) = ColorSchemes.Palette(scheme);
        return new TerminalTheme
        {
            DefaultBackground = Rgb(background),
            DefaultForeground = Rgb(foreground),
            DefaultSelectionBackground = Rgb(selection),
            // Reduced motion: no blinking cursor when Windows animations are off.
            CursorStyle = CursorStyles.ThemeStyle(
                AppSettings.Current.CursorShape,
                AppSettings.Current.CursorBlink,
                SystemParameters.ClientAreaAnimation),
            ColorTable = [.. colors.Select(Rgb)],
        };
    }

    /// <summary>The scheme's background as a WPF colour, for <c>SetTheme</c>'s backdrop.</summary>
    internal static Color ThemeBackground(ColorScheme scheme) => ToColor(ColorSchemes.Palette(scheme).Background);

    /// <summary>For the padding around a terminal: any other colour there looks like a frame (PLAN.md 6).</summary>
    internal static Brush ThemeBackgroundBrush(ColorScheme scheme)
    {
        var brush = new SolidColorBrush(ThemeBackground(scheme));
        brush.Freeze();
        return brush;
    }

    /// <summary>0xRRGGBB as a WPF colour.</summary>
    private static Color ToColor(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>
    /// DECSCUSR for the settings' cursor; steady when Windows animations are off. Sent as well as the theme, since the
    /// control blinks whatever the theme says. A program may still change it.
    /// </summary>
    internal static string CursorStyleSequence => CursorStyles.CursorSequence(
        AppSettings.Current.CursorShape,
        AppSettings.Current.CursorBlink,
        SystemParameters.ClientAreaAnimation);

    /// <summary>Shows the settings' cursor and makes it the one a server's cursor reset brings back (PLAN.md 5).</summary>
    private void ShowSettingsCursor()
    {
        _bridge.SettingsCursor = CursorStyleSequence;
        _bridge.Show(CursorStyleSequence);
    }

    private static readonly TimeSpan TerminalLoadDeadline = TimeSpan.FromSeconds(15);

    /// <summary>0xRRGGBB as a Win32 COLORREF (0x00BBGGRR).</summary>
    private static uint Rgb(int rgb) => (uint)(((rgb >> 16) & 0xFF) | (rgb & 0xFF00) | ((rgb & 0xFF) << 16));

    internal static HwndHost? FindHwndHost(DependencyObject root)
    {
        if (root is HwndHost host)
        {
            return host;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindHwndHost(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The window may have got another size while the tab logged in: only now is there a shell to tell.</summary>
    private void SendSize(Session session)
    {
        if (session.Columns != _columns || session.Rows != _rows)
        {
            session.Resize(_columns, _rows);
        }
    }

    private void OnTerminalResized(uint columns, uint rows)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnTerminalResized(columns, rows));
            return;
        }

        // A dragged edge reports every pixel, mostly with the same grid.
        (columns, rows) = (Math.Max(columns, 1), Math.Max(rows, 1));
        if (columns == _columns && rows == _rows)
        {
            return;
        }

        _columns = columns;
        _rows = rows;
        FollowFind(); // the text is wrapped anew
        _session?.Resize(_columns, _rows);
        _local?.Resize(_columns, _rows);
        if (IsConnected)
        {
            UpdateConnectedStatus();
        }
    }

    /// <summary>For a connection, which arrives when it does: not from the find bar, the drawer, a card, a menu, a question or a dialog (PLAN.md 3.7).</summary>
    private void FocusTerminalByItself()
    {
        if (!FindBar.IsKeyboardFocusWithin && Window.GetWindow(this) is not MainWindow { TabMayTakeKeyboard: false })
        {
            FocusTerminal();
        }
    }

    private void FocusTerminal([CallerMemberName] string caller = "")
    {
        if (KeyTracePath is not null)
        {
            bool card = Window.GetWindow(this) is MainWindow window && window.QuestionCardOpen;
            AppendKeyTrace(string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.Now:O} focus terminal caller={caller} active={IsActive} card={card} front={AppWindows.NumberOf(AppWindows.InFront())} own={AppWindows.NumberOf(Window.GetWindow(this) as MainWindow)}"));
        }

        if (_terminal is null || !IsActive)
        {
            return;
        }

        if (Window.GetWindow(this) is MainWindow own && (own.TabsCovered || AppWindows.AnotherInFront(own)))
        {
            // Another app window is in front (Windows' view: WPF's IsActive lags). Any focus here, WPF's too, would
            // activate this window and take the front.
            return;
        }

        _terminal.Focus();
        if (_terminalHwnd != IntPtr.Zero)
        {
            _ = SetFocus(_terminalHwnd);
        }
    }

    /// <summary>Pastes bypass the control's own snap, so jump before sending.</summary>
    private void ScrollToBottomIfNeeded()
    {
        if (!AppSettings.Current.ScrollToBottomOnInput || _terminal is null)
        {
            return;
        }

        if (TerminalNative.ScrolledBack(_terminal) > 0)
        {
            TerminalNative.ScrollToBottom(_terminal);
        }

        UpdateScrollHelp();
    }

    private void UpdateScrollHelp()
    {
        if (_terminal is null)
        {
            return;
        }

        int back = TerminalNative.ScrolledBack(_terminal);
        string text = back > 0 ? $"terminal · scrolled back {back}" : "terminal";
        ScrollSeam.Text = text;
        AutomationProperties.SetHelpText(ScrollSeam, text);
    }

    private int ScrolledBack() => _terminal is null ? 0 : TerminalNative.ScrolledBack(_terminal);

    /// <summary>
    /// A program cut off by a lost connection never undoes what it switched on, so reset it all for the next shell
    /// (PLAN.md 6): what the control's HardResetWithoutErase undoes, sent as sequences so that <see cref="VtModes"/>
    /// follows. Text, scrollback and cursor place stay: new output goes below the old.
    /// </summary>
    private void ResetTerminalModes()
    {
        _bridge.Show(
            // Leave VT52 mode first, where the rest would be text. The ESC also ends a cut-off sequence that would
            // swallow what follows.
            "\u001b<" +
            // The normal screen, always: the control can be on the other one without our parser knowing (8-bit
            // controls, a macro). It restores the cursor saved on entering, so save it first.
            "\u001b7\u001b[?1049l" +
            // The first page, and show the page written to.
            "\u001b[1 P\u001b[?64h" +
            // UTF-8, with C1 controls neither read nor sent.
            "\u001b%G\u001b F" +
            // DECSTR: cursor shown; insert, origin and application modes, margins, wrapping, character sets and text
            // attributes reset. The cursor stays.
            "\u001b[!p" +
            // Off: reverse screen (5), X10 mouse (9, ours), allow 132 columns (40), Backspace code (67), sixel
            // placement (80), erase colour (117), mouse (1000-1003, 1005, 1006), focus (1004), bracketed paste (2004),
            // held drawing (2026), Win32 keys (9001). On: key repeat (8), wheel as arrows (1007). Off: LF mode (20).
            "\u001b[?5;9;40;67;80;117;1000;1002;1003;1004;1005;1006;2004;2026;9001l\u001b[?8;1007h\u001b[20l" +
            // The whole kitty keyboard stack (it holds eight), tab stops, DECSACE, macros, an open link.
            "\u001b[<8u\u001b[?5W\u001b[*x\u001bP0;1!z\u001b\\\u001b]8;;\u001b\\" +
            TerminalBridge.OwnColours +
            // Single-width lines again, from the cursor down; those above keep their look.
            "\u001b7" + string.Concat(Enumerable.Repeat("\u001b#5\u001b[B", (int)_rows)) + "\u001b8" +
            CursorStyleSequence);
    }

    /// <summary>
    /// 1 zoom in, -1 out, 0 reset; null for another key. Zoom in also works with Shift added (a US "+"), reset's 0 also
    /// on the numpad.
    /// </summary>
    private static int? ZoomStep(KeyMap keys, KeyEventArgs e)
    {
        KeyChord zoomIn = keys[KeyCommand.ZoomIn];
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (keys.Matches(KeyCommand.ZoomIn, e) || keys.Matches(KeyCommand.ZoomInNumpad, e) ||
            (!zoomIn.IsNone && key == zoomIn.Key && (Keyboard.Modifiers & KeyChord.Used) == (zoomIn.Modifiers | ModifierKeys.Shift)))
        {
            return 1;
        }

        if (keys.Matches(KeyCommand.ZoomOut, e) || keys.Matches(KeyCommand.ZoomOutNumpad, e))
        {
            return -1;
        }

        KeyChord reset = keys[KeyCommand.ZoomReset];
        return keys.Matches(KeyCommand.ZoomReset, e) ||
            (reset.Key == Key.D0 && key == Key.NumPad0 && (Keyboard.Modifiers & KeyChord.Used) == reset.Modifiers)
            ? 0
            : null;
    }
}
