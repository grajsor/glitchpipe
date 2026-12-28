using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Ssh.App;

// Selecting, copying and pasting in the terminal, and the paste box.
public partial class SessionView
{
    /// <summary>The entry picked before, whose text is no longer in the box, can be picked again: the same one twice is no change.</summary>
    private static void ForgetPick(ComboBox box)
    {
        string text = box.Text;
        if (box.SelectedItem is string picked && picked != text)
        {
            box.SelectedIndex = -1;
            box.Text = text;
        }
    }

    /// <summary>The terminal has a selection the Copy item can take.</summary>
    internal bool TerminalHasSelection => _terminal is not null && TerminalNative.IsSelectionActive(_terminal);

    internal void CopySelectionFromMenu() => CopySelection("tab-menu");
    internal void PasteFromMenu() => Paste();

    /// <summary>Selects the whole buffer, history included, and gives the keyboard back.</summary>
    internal void SelectAllFromMenu()
    {
        if (_terminal is null)
        {
            return;
        }

        _ = TerminalCall(() => TerminalNative.SelectAll(_terminal));
        FocusTerminal();
    }

    /// <summary>Mark Text: the terminal's text is marked with the keyboard until Enter copies it or Escape ends it (PLAN.md 6); again, it ends too.</summary>
    internal void MarkText()
    {
        if (_marking)
        {
            EndMarking();
            return;
        }

        if (_terminal is null || !TerminalCall(() => TerminalNative.MarkText(_terminal, on: true)))
        {
            return;
        }

        CloseFind(); // after it: the marking starts at find's current match
        _marking = true;
        _markingEndedBy = 0;
        StatusText.Visibility = Visibility.Collapsed;
        MarkingText.Visibility = Visibility.Visible;
        Live.Announce(MarkingText);
        _markingTimer.Start();
        FocusTerminal();
    }

    private void EndMarking()
    {
        if (!_marking)
        {
            return;
        }

        _marking = false;
        _markingTimer.Stop();
        Live.Announce(MarkingText, routine: true);
        MarkingText.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Visible;
        if (_terminal is not null)
        {
            _ = TerminalCall(() => TerminalNative.MarkText(_terminal, on: false));
        }
    }

    private void FollowMarking()
    {
        if (_terminal is null || !TerminalNative.MarkKey(_terminal).Marking)
        {
            EndMarking();
        }
    }

    /// <summary>
    /// A key pressed in the terminal while marking. False for a modifier and the window's keys, which do what they
    /// always do; any other goes no further, also one that found the marking just ended by the program.
    /// </summary>
    private bool MarkingKey(MSG msg)
    {
        int key = (int)(long)msg.wParam;
        if (IsModifierKey(key))
        {
            return false;
        }

        if (key == VkEscape || (key == VkReturn && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.None))
        {
            string? text = key == VkReturn ? TerminalNative.GetSelection(_terminal!) : null;
            if (CopyText(text, "marking"))
            {
                EndMarking();
                _markingEndedBy = key;
                if (key == VkReturn && string.IsNullOrEmpty(text))
                {
                    SayInPassing("no text was marked · nothing was copied"); // the place is drawn like a marked letter
                }
            }

            return true;
        }

        (bool marking, bool taken) = TerminalNative.MarkKey(_terminal!, key);
        if (!marking)
        {
            EndMarking();
            return true;
        }

        // Alt with a key is no text here (the control drops it), but may be Windows' (Alt+F4).
        return taken || (msg.message == WmKeyDown && !AppSettings.Current.KeyMap.IsEverywhere(key, Keyboard.Modifiers));
    }

    /// <summary>
    /// A single Shift+click needs two presses: the control's first click starts
    /// a selection, the second expands it to the word. The posted messages are
    /// let through the filter untouched and then the selection is read without
    /// clearing it.
    /// </summary>
    private void DoubleClickAt(IntPtr point)
    {
        if (_terminalHwnd == IntPtr.Zero)
        {
            return;
        }

        int keys = MkLButton | (_bridge.Modes.Mouse != MouseTracking.None ? MkShift : 0);
        PostPick(WmLButtonDown, (IntPtr)keys, point);
        PostPick(WmLButtonUp, (IntPtr)(keys & ~MkLButton), point);
        PostPick(WmLButtonDown, (IntPtr)keys, point);
        PostPick(WmLButtonUp, (IntPtr)(keys & ~MkLButton), point);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => CopySelection("double-click-pick"));
    }

    private void PostPick(int message, IntPtr wParam, IntPtr lParam)
    {
        PostedMouse.Posted(_terminalHwnd, message, wParam, lParam);
        if (PostMessage(_terminalHwnd, message, wParam, lParam))
        {
            _pickMessages.Enqueue((message, wParam, lParam)); // one that never comes would hold up those after it
        }
    }

    /// <summary>Reads the on-screen selection without clearing it.</summary>
    private void CopySelection(string why)
    {
        if (_terminal is not null)
        {
            _ = CopyText(TerminalNative.GetSelection(_terminal), why);
        }
    }

    /// <summary>
    /// A right press with the marked text still on screen copies it once more
    /// and clears it: the marker's disappearance confirms the text is on the
    /// clipboard (PLAN.md 6), so it stays when the copy failed. True when the
    /// press was spent on that and must not paste.
    /// </summary>
    private bool ConfirmSelectionCopy()
    {
        if (_terminal is null || !TerminalNative.IsSelectionActive(_terminal))
        {
            return false;
        }

        if (CopyText(TerminalNative.GetSelection(_terminal), "right-press-selection"))
        {
            _ = TerminalNative.TakeSelection(_terminal);
            EndMarking();
        }

        return true;
    }

    /// <summary>False when another program holds the clipboard; the status line has said so then.</summary>
    private bool CopyText(string? text, string why)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        TraceClipboardWrite(text.Length, why);
        if (!ClipboardWatch.TryCopy(text))
        {
            SayInPassing("another program holds the clipboard · nothing was copied");
            return false;
        }

        TraceGesture($"copy-done why={why}");
        EndPassingWord();
        return true;
    }

    /// <summary>
    /// Pastes the clipboard as typed input, inside bracketed-paste markers when
    /// the program asked for them (the native control's own paste does not).
    /// Text with a line break, unless it is so long that it is only asked
    /// about, opens the paste box first, at
    /// <paramref name="point"/> (terminal client pixels) or the top left.
    /// </summary>
    private void Paste(IntPtr point = default)
    {
        bool asking = _login.IsAsking;
        if (!asking && !HasShell)
        {
            TracePaste("no-session", 0);
            return;
        }

        if (!ClipboardWatch.TryRead(out string text))
        {
            TracePaste("clipboard-locked", 0);
            SayInPassing("another program holds the clipboard · nothing was pasted");
            return;
        }

        EndPassingWord();
        if (text.Length == 0)
        {
            TracePaste("no-text", 0);
            return;
        }

        EndMarking();

        if (asking)
        {
            // A login question takes the clipboard as one line, filtered like
            // the server's paste: LF becomes CR, controls are dropped, and a
            // trailing newline submits the answer.
            string filteredLogin = PasteFilter.Filter(text);
            TracePaste("login", filteredLogin.Length);
            _ = _login.Feed(filteredLogin);
            return;
        }

        string filtered = PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste);
        TracePaste("text", filtered.Length);
        if (PasteFilter.NeedsConfirmation(filtered))
        {
            (double mib, int lines) = PasteFilter.SizeOf(filtered);
            double most = (_session?.Backlog ?? _local!.Backlog).Limit / (1024.0 * 1024.0);
            if (mib > most)
            {
                // It goes out as one piece, which the input's queue would refuse after the question.
                SayInPassing(string.Create(CultureInfo.InvariantCulture, $"too big to paste · {most:0} MiB at most"));
                return;
            }

            string question = string.Create(
                CultureInfo.InvariantCulture,
                $"paste {mib:0.0} MiB ({lines:N0} lines) into {TabTitle}?");
            if (Window.GetWindow(this) is MainWindow window)
            {
                // Answered later: the tab may have lost its shell or the program
                // its paste mode meanwhile (review F105).
                window.Ask(
                    question,
                    "Paste",
                    () =>
                    {
                        if (HasShell)
                        {
                            SendPasteNow(PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste), text);
                        }
                        else
                        {
                            SayInPassing(NotPasted);
                        }
                    },
                    near: this);
            }
            else
            {
                SendPasteNow(filtered, text);
            }

            return;
        }

        if (AppSettings.Current.EditMultiLinePaste && text.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            ShowPasteBox(text, point);
            return;
        }

        SendPaste(text);
    }

    private const string NotPasted = "not connected · nothing was pasted";

    /// <summary>
    /// Match Windows Terminal's paste filter: drop C0/C1 controls (which
    /// includes every escape character), fold LF to CR, then bracket the
    /// whole payload when the program asked for bracketed paste. With ESC
    /// gone, pasted text cannot forge an end-of-paste marker.
    /// </summary>
    private void SendPaste(string text)
    {
        SendPasteNow(PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste), text);
    }

    private void SendPasteNow(string filtered, string raw)
    {
        ScrollToBottomIfNeeded();
        _relayingPaste = true;
        try
        {
            _bridge.SendUserText(filtered);
        }
        finally
        {
            _relayingPaste = false;
        }

        UserTyped?.Invoke(raw, InputKind.Paste);
    }

    private void ShowPasteBox(string text, IntPtr point)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double x = (short)((long)point & 0xFFFF) / scale;
        double y = (short)(((long)point >> 16) & 0xFFFF) / scale;
        PasteBox.HorizontalOffset = Math.Max(0, Math.Min(x, TerminalHost.ActualWidth - 560));
        PasteBox.VerticalOffset = Math.Max(0, Math.Min(y + 12, TerminalHost.ActualHeight - 320));
        string normalized = text.ReplaceLineEndings("\n");
        int lines = normalized.TrimEnd('\n').Split('\n').Length;
        PasteBoxTitle.Text = $"paste {lines} line{(lines == 1 ? string.Empty : "s")} · Enter pastes · click the text to edit";
        PasteBoxText.IsUndoEnabled = false;
        PasteBoxText.Text = normalized.ReplaceLineEndings(Environment.NewLine);
        PasteBoxText.IsUndoEnabled = true; // from here on: Ctrl+Z takes back the user's edits only
        DetachPasteBoxWindow();
        _pasteBoxWindow = Window.GetWindow(this);
        if (_pasteBoxWindow is { } window)
        {
            window.Deactivated -= ClosePasteBox;
            window.Deactivated += ClosePasteBox;
        }

        PasteBox.IsOpen = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            // A popup is a window of its own: without the Win32 focus the
            // keyboard stays with the native terminal behind it. Taking that
            // focus deactivates the main window first, which is not a reason
            // to close the box; the popup's own deactivation is.
            if (PresentationSource.FromVisual(PasteBox.Child) is HwndSource source && source.Handle != IntPtr.Zero)
            {
                _pasteBoxSource?.RemoveHook(PasteBoxWindowMessage);
                source.AddHook(PasteBoxWindowMessage);
                _pasteBoxSource = source;
                _takingPasteBoxFocus = true;
                try
                {
                    _ = SetFocus(source.Handle);
                }
                finally
                {
                    _takingPasteBoxFocus = false;
                }
            }

            PasteBoxPaste.Focus();
            PasteBoxText.CaretIndex = PasteBoxText.Text.Length;
        });
    }

    private void PasteBoxPaste_Click(object sender, RoutedEventArgs e)
    {
        string text = PasteBoxText.Text;
        if (text.Length > 0 && !HasShell)
        {
            SayInPassing(NotPasted); // the box keeps the text and what was edited in it
            return;
        }

        PasteBox.IsOpen = false;
        if (text.Length > 0)
        {
            SendPaste(text);
        }
    }

    private void PasteBoxCancel_Click(object sender, RoutedEventArgs e) => PasteBox.IsOpen = false;

    private void ClosePasteBox(object? sender, EventArgs e)
    {
        if (_takingPasteBoxFocus || !PasteBox.IsOpen)
        {
            return;
        }

        PasteBox.IsOpen = false;
    }

    /// <summary>
    /// The popup is the app's foreground window while the box is open: when it
    /// goes inactive (another app, another window), the box closes as any
    /// losing window does.
    /// </summary>
    private IntPtr PasteBoxWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmActivate && ((long)wParam & 0xFFFF) == WaInactive && PasteBox.IsOpen)
        {
            PasteBox.IsOpen = false;
        }

        return IntPtr.Zero;
    }

    private void PasteBoxText_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (AppSettings.Current.KeyMap.Matches(KeyCommand.PasteBoxPaste, e))
        {
            e.Handled = true;
            PasteBoxPaste_Click(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            PasteBox.IsOpen = false;
        }
    }

    private void PasteBox_Closed(object? sender, EventArgs e)
    {
        DetachPasteBoxWindow();
        if (_pasteBoxSource is { } source)
        {
            source.RemoveHook(PasteBoxWindowMessage);
            _pasteBoxSource = null;
        }

        PasteBoxText.IsUndoEnabled = false; // clipboard text does not linger in the box, nor in its Ctrl+Z
        PasteBoxText.Clear();
        if (IsConnected && IsActive)
        {
            FocusTerminalByItself(); // a question or another box may have closed it
        }
    }

    private void DetachPasteBoxWindow()
    {
        if (_pasteBoxWindow is { } window)
        {
            window.Deactivated -= ClosePasteBox;
            _pasteBoxWindow = null;
        }
    }

    /// <summary>
    /// The session's reader thread says a chunk carried an OSC 52 that was
    /// cancelled: the status line says so once per connection (PLAN.md 6).
    /// </summary>
    private void OnClipboardBlocked()
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed || _clipboardBlocked)
            {
                return;
            }

            _clipboardBlocked = true;
            UpdateConnectedStatus();
        });
    }
}
