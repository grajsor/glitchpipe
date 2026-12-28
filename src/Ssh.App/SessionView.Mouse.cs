using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Ssh.App;

// The terminal window's own messages: mouse gestures, the wheel, mouse reports to programs, and links.
public partial class SessionView
{
    // Mouse state for the terminal window (UI thread only).
    private int _buttonsDown; // the program saw these go down
    private int _ownButtons; // these went down for the app or the control
    private int _wheelTurned; // what the wheel has turned of its next whole notch, up above 0
    private int _wheelTurnedSideways; // the same of a turn sideways, right above 0
    private bool _rightPressShift;
    private (int Column, int Row) _lastMotionCell = (-1, -1);
    private bool _selectionGesture;
    private bool _rightPressTookSelection;
    private (int Width, int Height)? _cellPixels;

    private async Task OpenLinkAsync(string link)
    {
        if (!await LinkOpener.OpenAsync(link).ConfigureAwait(true) && !IsClosed)
        {
            SayInPassing("cannot open the link", BadBrush);
        }
    }

    /// <summary>The hovered cell and link are gone: no underline, no hand, no OSC 8 tip.</summary>
    private void ClearHover()
    {
        if (_hoverCell is not null && _terminal is not null)
        {
            TerminalNative.ClearHoveredCell(_terminal);
        }

        _hoverCell = null;
        _hoverLink = HoveredLink.None;
        _hoverOpenable = false;
        HideLinkTip();
    }

    private void HideLinkTip()
    {
        DetachLinkTipWindow();
        _linkTipTimer.Stop();
        LinkTip.IsOpen = false;
    }

    private void DetachLinkTipWindow()
    {
        if (_linkTipWindow is { } window)
        {
            window.Deactivated -= HideLinkTipOnDeactivated;
            _linkTipWindow = null;
        }
    }

    private void HideLinkTipOnDeactivated(object? sender, EventArgs e) => HideLinkTip();

    private void ShowLinkTip()
    {
        _linkTipTimer.Stop();
        if (_hoverLink != HoveredLink.Osc8 || !_hoverOpenable ||
            _hoverCell is not { } cell || _terminal is null)
        {
            return;
        }

        string? address = TerminalNative.HyperlinkAt(_terminal, cell.Column, cell.Row);
        if (address is null || !LinkOpener.IsOpenable(address))
        {
            return;
        }

        // What the tip says, not what the cell held when the pointer came onto
        // it: a program may have written another link there since.
        _hoverTipAddress = address;
        string text = $"{LinkOpener.Shown(address)} · Ctrl+click to open";
        LinkTipText.Text = text;
        AutomationProperties.SetName(LinkTipText, text);
        LinkTipText.Measure(new Size(560, double.PositiveInfinity));
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double pointerX = (short)((long)_hoverPoint & 0xFFFF) / scale;
        double pointerY = (short)(((long)_hoverPoint >> 16) & 0xFFFF) / scale;
        double width = Math.Min(560, LinkTipText.DesiredSize.Width) + 16 + 2;
        double height = LinkTipText.DesiredSize.Height + 16 + 2;
        double left = Math.Clamp(pointerX, 0, Math.Max(0, TerminalHost.ActualWidth - width));

        // Never over the link's own row: the pointer moves along it, and the
        // tip is a window of its own that would take the mouse. 2 clear of it,
        // since the tip's size is rounded up to whole pixels.
        double below = pointerY + 20;
        double above = pointerY - 8;
        if (_cellPixels is { } size)
        {
            below = Math.Max(below, ((cell.Row + 1) * size.Height / scale) + 2);
            above = Math.Min(above, (cell.Row * size.Height / scale) - 2);
        }

        double top = below + height > TerminalHost.ActualHeight ? above - height : below;
        LinkTip.HorizontalOffset = left;
        LinkTip.VerticalOffset = Math.Max(0, top);
        LinkTip.IsOpen = true;
        DetachLinkTipWindow();
        _linkTipWindow = Window.GetWindow(this);
        if (_linkTipWindow is { } window)
        {
            window.Deactivated -= HideLinkTipOnDeactivated;
            window.Deactivated += HideLinkTipOnDeactivated;
        }
    }

    private static bool IsModifierKey(int virtualKey) =>
        virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);

    /// <summary>
    /// What must be seen in every message loop, and the terminal host's
    /// WM_SETCURSOR: a hand over a link, the control's own cursor everywhere else. The trace is how a posted-message test sees the
    /// choice; no real pointer is involved.
    /// </summary>
    private IntPtr TerminalMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // The mouse went to another window in the middle of a gesture (Alt+Tab, a menu): its release may never come.
        // Sent, not posted, so the filter below does not see it.
        if (msg == WmCaptureChanged && lParam != _terminalHwnd)
        {
            _selectionGesture = false;
            _ownButtons &= ~1; // the right one never has the mouse
            ReleaseProgramsButtons();
        }

        // The control puts what a program set (OSC 52) on the clipboard when this message reaches it, right after this
        // hook, and does not say whether it could.
        if (msg == WmFkshhCopy && !IsLocal)
        {
            uint before = ClipboardWatch.Changes;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
            {
                if (!IsClosed && ClipboardWatch.Changes != before && ClipboardWatch.IsFrom(hwnd))
                {
                    SayInPassing("clipboard set by the server");
                }
            });
        }

        // The control's own right press pastes the clipboard as it is. The filter below takes every one, but it hangs on
        // WPF's message loop, and an open Windows file dialog has a loop of its own.
        if (msg == WmRButtonDown)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != WmSetCursor || ((long)lParam & 0xFFFF) != HtClient)
        {
            return IntPtr.Zero;
        }

        if (_hoverLink != HoveredLink.None && _hoverOpenable)
        {
            _ = SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)IdcHand));
            TraceHover("cursor hand");
            handled = true;
            return new IntPtr(1);
        }

        TraceHover("cursor default");
        return IntPtr.Zero;
    }

    /// <summary>
    /// Sees every input message for the terminal window before the native
    /// control does (it runs in WPF's message loop). The control renders and
    /// selects but neither reports the mouse to programs nor brackets pastes,
    /// so those are done here:
    /// <list type="bullet">
    /// <item>a program that enabled mouse reporting gets the events (Shift
    /// bypasses it to select, as in xterm);</item>
    /// <item>Shift+right-click (or a plain one, by the settings) and the native
    /// paste shortcuts paste through <see cref="Paste"/> instead of the
    /// control's unfiltered paste; a right press while the marked text is on
    /// screen copies it once more and clears the marker instead, so the press
    /// confirms the copy rather than pasting (<see cref="ConfirmSelectionCopy"/>);</item>
    /// <item>Tab and Shift+Tab go to the server, never to WPF's focus
    /// navigation;</item>
    /// <item>so do the arrow keys, Home, End, Page Up and Page Down, handed
    /// straight to the control so its own encoding is kept; Shift with a Page
    /// key scrolls the history instead, but not on the alternate screen;</item>
    /// <item>double-click and Shift+click copy the word at the settings' word
    /// delimiters; a drag (Shift+drag in a program that takes the mouse) copies
    /// a fresh selection, never an extension of an earlier one.</item>
    /// </list>
    /// </summary>
    private void FilterTerminalMessage(ref MSG msg, ref bool handled)
    {
        bool keyMessage = msg.message is WmKeyDown or WmKeyUp or WmChar or WmSysKeyDown or WmSysKeyUp or WmSysChar;
        int before = keyMessage && KeyTracePath is not null ? ScrolledBack() : 0;
        if (handled || msg.hwnd != _terminalHwnd)
        {
            if (keyMessage)
            {
                TraceTerminalKey("filter", msg, handled ? "handled-elsewhere" : "other-window", before, before);
            }

            return;
        }

        // WPF's focus is in a popup of the app (the drawer, a card, a menu)
        // while Windows' keyboard is still with the terminal: Shift+Tab opened
        // the drawer from here, and WPF moves only its own focus. The keys are
        // that popup's, so they go to the popup's own window, where WPF gives
        // them to what is focused in it (sent to the main window, WPF hands
        // them to the terminal's element; run 382). Escape closes the drawer,
        // its filter takes the text, and the shell gets neither.
        if (keyMessage && Keyboard.FocusedElement is DependencyObject focused &&
            PresentationSource.FromVisual(this) is HwndSource own &&
            PresentationSource.FromDependencyObject(focused) is HwndSource other && !ReferenceEquals(other, own))
        {
            handled = true;
            _ = PostMessage(other.Handle, msg.message, msg.wParam, msg.lParam);
            TraceTerminalKey("filter", msg, "to-popup", before, before);
            return;
        }

        // The pointer left the terminal: the underline and the OSC 8 tip go
        // with it. A leave message is outside the mouse range below.
        if (msg.message == WmMouseLeave)
        {
            ClearHover();
            return;
        }

        if (msg.message == WmPaste)
        {
            handled = true;
            Paste();
            return;
        }

        if (msg.message is WmKeyDown or WmSysKeyDown)
        {
            // The Enter or Escape that ended the marking, still held, is not for the shell either.
            if ((int)(long)msg.wParam != _markingEndedBy || ((long)msg.lParam & KeyRepeated) == 0)
            {
                _markingEndedBy = 0;
            }

            if (_markingEndedBy != 0 || (_marking && MarkingKey(msg)))
            {
                handled = true;
                TraceTerminalKey("filter", msg, "handled-marking", before, ScrolledBack());
                return;
            }

            // A key other than a modifier takes the hover away: the user is
            // typing, not pointing. Ctrl must keep it for a Ctrl+click.
            if (!IsModifierKey((int)(long)msg.wParam))
            {
                ClearHover();
            }

            KeyMap map = AppSettings.Current.KeyMap;
            int virtualKey = (int)(long)msg.wParam;
            bool scrollUp = map.Matches(KeyCommand.ScrollPageUp, virtualKey, Keyboard.Modifiers);
            bool scrolls = scrollUp || map.Matches(KeyCommand.ScrollPageDown, virtualKey, Keyboard.Modifiers);

            // The native control also handles Shift+Insert and Ctrl+Shift+V;
            // send paste's keys (the Keyboard page's) through the filtered app
            // paste instead.
            if (IsConnected && (map.Matches(KeyCommand.Paste, virtualKey, Keyboard.Modifiers) ||
                map.Matches(KeyCommand.PasteAlso, virtualKey, Keyboard.Modifiers)))
            {
                handled = true;
                Paste();
                TraceTerminalKey("filter", msg, "handled-paste", before, ScrolledBack());
            }

            // The history a page up or down. On the alternate screen the key is
            // the program's, as any other below.
            else if (scrolls && CanScrollHistory)
            {
                handled = true;
                ScrollPage(scrollUp);
                TraceTerminalKey("filter", msg, "handled-scroll", before, ScrolledBack());
            }

            // The window's keys (the Keyboard page's, PLAN.md 5) are the app's:
            // left unhandled, WPF gives them to the window, never the shell.
            // Before Tab and the arrows, which a changed key may use.
            else if (!scrolls && map.IsEverywhere(virtualKey, Keyboard.Modifiers))
            {
                TraceTerminalKey("filter", msg, "pass-app-key", before, ScrolledBack());
            }

            // Tab is the shell's (completion). Left to WPF, it is focus
            // navigation and moves the focus to the next control in the window,
            // so send it here as a terminal does: HT, and CSI Z with Shift.
            // Ctrl+Tab stays with the window (switch tabs). Ctrl+I is the same
            // character, and the control drops it, taking it for a Tab it has sent.
            else if (IsConnected && msg.message == WmKeyDown &&
                ((virtualKey == VkTab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None) ||
                    (virtualKey == VkI && Keyboard.Modifiers == ModifierKeys.Control)))
            {
                handled = true;
                ScrollToBottomIfNeeded(); // the control's own jump never sees this key
                _bridge.SendUserText(Keyboard.Modifiers == ModifierKeys.Shift ? "\u001b[Z" : "\t");
                TraceTerminalKey("filter", msg, "handled-tab", before, ScrolledBack());
            }

            // The arrows and the navigation cluster are the shell's too. Left
            // to WPF, they are directional focus navigation (Up went to the
            // header's Settings) and never reach the control. Dispatched here,
            // the control encodes them itself (ESC O A in application cursor
            // mode, the modifiers). Not only while connected: the terminal has
            // the focus only while it is shown, and an arrow never moves it.
            else if (msg.message == WmKeyDown && (int)(long)msg.wParam is >= VkPrior and <= VkDown)
            {
                handled = true;
                _ = TranslateMessage(ref msg);
                _ = DispatchMessage(ref msg);
                TraceTerminalKey("filter", msg, "handled-arrow", before, ScrolledBack());
            }

            else
            {
                TraceTerminalKey("filter", msg, "pass", before, ScrolledBack());
            }

            return;
        }

        if (msg.message == WmKeyUp && _markingEndedBy != 0 && (int)(long)msg.wParam == _markingEndedBy)
        {
            _markingEndedBy = 0;
            handled = true;
            return;
        }

        if (_marking && msg.message is WmChar or WmSysChar)
        {
            handled = true; // a character that came without its key
            return;
        }

        // The control keeps an Escape that takes away marked text for itself, and a copy leaves its text marked:
        // with the mark gone first, the program gets the Escape as any other key.
        if (msg.message == WmChar && (long)msg.wParam == '\u001b' && _terminal is not null && TerminalNative.IsSelectionActive(_terminal))
        {
            _ = TerminalNative.TakeSelection(_terminal);
        }

        if (keyMessage)
        {
            TraceTerminalKey("filter", msg, "pass", before, ScrolledBack());
        }

        if (msg.message == WmMouseHWheel)
        {
            DispatchWheel(ref msg, ref handled);
            return;
        }

        if (msg.message < WmMouseMove || msg.message > WmMouseWheel)
        {
            return;
        }

        // Hovering is passive: it never handles the move, so a selection drag
        // or a program that tracks the mouse still gets it.
        if (msg.message == WmMouseMove && _terminal is not null)
        {
            (int column, int row) = CellAt(msg, out bool inGrid);
            _hoverPoint = msg.lParam;
            if (!inGrid)
            {
                ClearHover();
            }
            else if (_hoverCell != (column, row))
            {
                bool sameRow = _hoverCell?.Row == row;
                _hoverCell = (column, row);
                _hoverLink = TerminalNative.SetHoveredCell(_terminal, column, row);
                string? address = _hoverLink == HoveredLink.None ? null : TerminalNative.HyperlinkAt(_terminal, column, row);
                _hoverOpenable = LinkOpener.IsOpenable(address);

                // The tip is the link's, not the cell's: open or on its way, it
                // stays while the pointer is on the same link in the same row.
                // On the link's next row it would lie over what is pointed at.
                // With a button held the pointer selects: no tip then.
                string? tip = _hoverLink == HoveredLink.Osc8 && _hoverOpenable ? address : null;
                if (tip is null || !sameRow || tip != _hoverTipAddress || !(LinkTip.IsOpen || _linkTipTimer.IsEnabled))
                {
                    HideLinkTip();
                    if (tip is not null && ((long)msg.wParam & MkAnyButton) == 0)
                    {
                        _linkTipTimer.Start();
                    }
                }

                _hoverTipAddress = tip;
                if (_hoverLink != HoveredLink.None && PointerOverTerminal())
                {
                    var track = new TrackMouseEventStruct
                    {
                        Size = Marshal.SizeOf<TrackMouseEventStruct>(),
                        Flags = TmeLeave,
                        Track = _terminalHwnd,
                    };
                    _ = TrackMouseEvent(ref track);
                }
            }
        }

        bool picked = _pickMessages.TryPeek(out var pick) &&
            msg.message == pick.Message && msg.wParam == pick.WParam && msg.lParam == pick.LParam;
        if (!picked)
        {
            PostedMouse.Clear(); // a real press must never match our own posted pick
        }

        TracePress(msg, picked);
        if (picked)
        {
            _ = _pickMessages.Dequeue();
            return; // a generated click pair, let through
        }

        // A press in a shown tab of another group gives that group the keyboard
        // before FocusTerminal below, which needs the tab active.
        if ((msg.message is WmLButtonDown or WmLButtonDblClk or WmMButtonDown or WmMButtonDblClk or WmRButtonDown or WmRButtonDblClk) &&
            IsShown && !IsActive)
        {
            KeyboardWanted?.Invoke();
        }

        // The paste box stays open until Paste, Cancel, Escape, a click in the
        // terminal, another tab, or the window losing focus.
        if (PasteBox.IsOpen && msg.message is WmLButtonDown or WmRButtonDown or WmMButtonDown)
        {
            PasteBox.IsOpen = false;
        }

        if (msg.message is WmLButtonDown or WmRButtonDown or WmMButtonDown)
        {
            HideLinkTip();
        }

        if (_findOpen && msg.message is WmLButtonDown or WmRButtonDown or WmMButtonDown)
        {
            CloseFind();
        }

        // A press begins something else; a right one takes the marked text along (ConfirmSelectionCopy), also from
        // a program that has the mouse.
        bool confirms = _marking && msg.message is WmRButtonDown or WmRButtonDblClk;
        if (msg.message is WmLButtonDown or WmLButtonDblClk or WmMButtonDown or WmMButtonDblClk)
        {
            EndMarking();
        }

        // A new press ends what an earlier one left open: its release went elsewhere.
        if (msg.message is WmLButtonDown or WmLButtonDblClk)
        {
            _selectionGesture = false;
            _linkPressSwallowed = false;
        }

        if (_linkPressSwallowed && msg.message == WmLButtonUp)
        {
            _linkPressSwallowed = false;
            handled = true;
            return;
        }

        int keys = (int)((long)msg.wParam & 0xFFFF);
        bool shift = (keys & MkShift) != 0;
        MouseTracking tracking = _bridge.Modes.Mouse;

        // Ctrl+click on a link opens it even while a program tracks the mouse:
        // it is the one click such a program never sees. Anywhere else the
        // click is the program's, as before.
        if (msg.message == WmLButtonDown && (keys & MkControl) != 0 && !shift && _terminal is not null)
        {
            (int column, int row) = CellAt(msg, out bool inGrid);
            string? link = inGrid ? TerminalNative.HyperlinkAt(_terminal, column, row) : null;
            if (LinkOpener.IsOpenable(link))
            {
                handled = true;
                _linkPressSwallowed = true;
                _ = OpenLinkAsync(link!);
                return;
            }
        }

        // Whoever got a button's press gets its release, whatever Shift and the
        // program's modes are by then; a move is theirs whose button is down.
        int button = msg.message is >= WmLButtonDown and <= WmMButtonDblClk ? 1 << ButtonOf(msg.message) : 0;
        bool release = msg.message is WmLButtonUp or WmMButtonUp or WmRButtonUp;
        bool pressedHere = release && (_ownButtons & button) != 0;
        // Shift makes the wheel fast (PLAN.md 6). Not in a selection, whose Shift it is, and not where a
        // program takes the mouse beside the history: there Shift is what scrolls the history.
        int turns = msg.message == WmMouseWheel && shift && (keys & MkControl) == 0 &&
            !_selectionGesture && (_ownButtons & 1) == 0 &&
            (tracking == MouseTracking.None || _bridge.Modes.AlternateScreen)
            ? FastWheelTurns
            : 1;
        bool programs = (!shift || turns > 1) && !_selectionGesture && !confirms;
        if (release)
        {
            _ownButtons &= ~button;
            programs = (_buttonsDown & button) != 0;
            if (programs && (tracking == MouseTracking.None || !HasShell))
            {
                // The program takes the mouse no more (review F106): nobody's.
                _buttonsDown &= ~button;
                if (_buttonsDown == 0)
                {
                    _ = ReleaseCapture();
                }

                handled = true;
                return;
            }
        }
        else if (msg.message == WmMouseMove)
        {
            if (_buttonsDown != 0 && (keys & MkAnyButton) == 0)
            {
                // The move says that no button is down: the release never came here.
                ReleaseProgramsButtons();
                _ = ReleaseCapture();
            }

            programs = !_selectionGesture && (_ownButtons & 1) == 0 && (!shift || _buttonsDown != 0);
        }

        if (tracking != MouseTracking.None && HasShell && programs)
        {
            if (button != 0 && !release)
            {
                _ownButtons &= ~button;
                _singleShiftClick?.Stop(); // its pick would take the mouse in the middle of this press
            }

            handled = true;
            int reports = msg.message == WmMouseWheel ? Math.Abs(WheelNotches(msg)) * turns : 1;
            for (int sent = 0; sent < reports; sent++)
            {
                ReportMouse(msg, keys, tracking);
            }

            return;
        }

        if (button != 0 && !release)
        {
            _ownButtons |= button;
            _buttonsDown &= ~button; // an earlier press whose release went elsewhere
        }

        bool doubleClick = msg.message == WmLButtonDblClk;
        if (doubleClick)
        {
            // The control counts its own clicks on WM_LBUTTONDOWN, not on the
            // WM_LBUTTONDBLCLK the system would send.
            msg.message = WmLButtonDown;
        }

        switch (msg.message)
        {
            // After mouse reporting, as Windows Terminal: a program that asked gets Ctrl+wheel.
            case WmMouseWheel when (keys & MkControl) != 0:
                handled = true;
                if (WheelNotches(msg) is int points and not 0)
                {
                    Zoom(points);
                }

                return;

            case WmMouseWheel:
                if (_selectionGesture)
                {
                    GestureShift(ref msg, tracking);
                }

                DispatchWheel(ref msg, ref handled, turns);
                return;

            case WmRButtonDown or WmRButtonDblClk:
                handled = true;
                FocusTerminal();
                // A right press on the marked text confirms its copy by
                // clearing the marker; it does not paste as well. Its release
                // is spent with it, and the next right press pastes.
                _rightPressTookSelection = ConfirmSelectionCopy();
                _rightPressShift = shift;
                return;

            case WmRButtonUp:
                // Shift+right-click pastes; a plain one only if the settings
                // say so (PLAN.md 6), and never the press that just cleared a
                // selection.
                handled = true;
                bool paste = pressedHere && !_rightPressTookSelection &&
                    (shift || _rightPressShift || AppSettings.Current.RightClickPastes);
                _rightPressTookSelection = false;
                if (paste)
                {
                    Paste(msg.lParam);
                }

                return;

            case WmMButtonDown or WmMButtonDblClk or WmMButtonUp:
                // Nothing here is done with it, and the control would end a drag at its release.
                handled = true;
                return;

            case WmLButtonDown:
                FocusTerminal();
                _singleShiftClick?.Stop(); // a second click: not a single Shift+click after all
                _gestureClicks = CountClicks(msg, doubleClick);
                _gestureStart = msg.lParam;
                _gestureDragged = false;
                if (_gestureClicks >= 2)
                {
                    // The control selects the word and its drag snaps word by
                    // word; let both presses through. It counts presses on one
                    // pixel only, so each gets the first one's place.
                    msg.lParam = _firstDownPoint;
                    _selectionGesture = true;
                    GestureShift(ref msg, tracking);
                    return;
                }

                if (shift)
                {
                    _selectionGesture = true;
                    GestureShift(ref msg, tracking);
                }

                return;

            case WmMouseMove:
                if (_selectionGesture || (_ownButtons & 1) != 0)
                {
                    GestureShift(ref msg, tracking);

                    // A click marks nothing: the control would mark the letter from a quarter of its width on.
                    _gestureDragged |= Distance(msg.lParam, _gestureStart) > AppSettings.Current.ClickDriftPixels;
                    handled = _gestureClicks == 1 && !_gestureDragged;
                }

                return;

            case WmLButtonUp:
                if (!pressedHere)
                {
                    // Pressed somewhere else: no mark of an earlier gesture is
                    // copied, and the control does not report it either.
                    handled = tracking != MouseTracking.None;
                    return;
                }

                bool shiftGesture = _selectionGesture;
                GestureShift(ref msg, tracking);
                _selectionGesture = false;

                IntPtr point = msg.lParam;
                int drift = AppSettings.Current.ClickDriftPixels;
                bool copy = _gestureClicks >= 2 || Distance(point, _gestureStart) > drift;
                if (copy)
                {
                    string why = $"mouse-up copy=True clicks={_gestureClicks} drift={drift} distance={Distance(point, _gestureStart)}";
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => CopySelection(why));
                }
                else if (_gestureDragged && _terminal is not null)
                {
                    _ = TerminalNative.TakeSelection(_terminal); // dragged out and back: a click after all
                }

                TraceGesture(
                    $"mouse-up copy={copy} clicks={_gestureClicks} drift={drift} " +
                    $"distance={Distance(point, _gestureStart)} shift={shiftGesture}");

                if (shiftGesture && _gestureClicks == 1 && Distance(point, _gestureStart) <= drift)
                {
                    // A single Shift+click picks the word, once it is clear no
                    // second click (a Shift+double-click) follows. A double-click
                    // has already picked its word; a second pick would mark the
                    // text again later and copy over the clipboard.
                    _singleShiftClick?.Stop();
                    _singleShiftClick = new DispatcherTimer(
                        // past the control's own double-click window, so our pick starts fresh
                        TimeSpan.FromMilliseconds(GetDoubleClickTime() + 100),
                        DispatcherPriority.Input,
                        (timer, _) =>
                        {
                            ((DispatcherTimer)timer!).Stop();
                            DoubleClickAt(point);
                        },
                        Dispatcher);
                }

                _lastGestureWasClick = Distance(point, _gestureStart) <= drift;
                return;
        }
    }

    /// <summary>
    /// A selection's message for the control. With mouse reporting on, Shift is
    /// what makes the control select at all, so the whole gesture has it, also
    /// when the key was let go first. Without, it is a plain one: a fresh
    /// selection at the pointer.
    /// </summary>
    private static void GestureShift(ref MSG msg, MouseTracking tracking) =>
        msg.wParam = tracking == MouseTracking.None ? msg.wParam & ~MkShift : msg.wParam | MkShift;

    /// <summary>How far a wheel message turns, in 120ths of a notch: up (or right) above 0, down (or left) below.</summary>
    private static int WheelTurn(MSG msg) => (short)(((long)msg.wParam >> 16) & 0xFFFF);

    /// <summary>
    /// The whole notches the wheel has turned with this message, down below 0. A
    /// touchpad and a fine wheel send a notch in many small steps: what is not a
    /// whole one yet waits for the next, and a turn the other way starts over.
    /// </summary>
    private int WheelNotches(MSG msg)
    {
        int turn = WheelTurn(msg);
        ref int turned = ref (msg.message == WmMouseHWheel ? ref _wheelTurnedSideways : ref _wheelTurned);
        if (Math.Sign(turn) == -Math.Sign(turned))
        {
            turned = 0;
        }

        (int notches, turned) = Math.DivRem(turned + turn, WheelNotch);
        return notches;
    }

    /// <summary>
    /// Hands the control a turn of the wheel. In a program that has the whole
    /// screen it makes arrow keys of it (PLAN.md 6), which nobody typed: they
    /// are this tab's only. The control makes one key (or sideways report) of a
    /// message, however far it turns, so it gets a message for each notch.
    /// </summary>
    private void DispatchWheel(ref MSG msg, ref bool handled, int turns = 1)
    {
        handled = true;
        MSG wheel = msg;

        // The control drops what is over a notch at each key or report it makes, so for those it gets whole ones only.
        // For the history it collects the small steps itself.
        int whole = msg.message == WmMouseHWheel || _bridge.Modes is { AlternateScreen: true, Mouse: MouseTracking.None }
            ? WheelNotches(msg) * WheelNotch
            : WheelTurn(msg);
        void Turn()
        {
            for (int left = whole; left != 0;)
            {
                int step = Math.Clamp(left, -WheelNotch, WheelNotch);
                left -= step;
                wheel.wParam = (step << 16) | (int)((long)wheel.wParam & 0xFFFF);
                _ = DispatchMessage(ref wheel);
            }
        }

        if (turns == 1)
        {
            TerminalBridge.NotTyped(Turn);
            return;
        }

        // The control makes no arrow key while Shift is held: it looks at this
        // thread's keys, so they say no for a moment.
        wheel.wParam &= ~MkShift;
        byte[] held = new byte[256];
        if (!GetKeyboardState(held))
        {
            TerminalBridge.NotTyped(Turn); // what was not read cannot be put back
            return;
        }

        byte[] plain = [.. held];
        plain[VkShift] = 0;
        _ = SetKeyboardState(plain);
        try
        {
            TerminalBridge.NotTyped(() =>
            {
                for (int turn = 0; turn < turns; turn++)
                {
                    Turn();
                }
            });
        }
        finally
        {
            _ = SetKeyboardState(held);
        }
    }

    private int CountClicks(MSG msg, bool doubleClick)
    {
        // A double-click needs a previous click, not just a second press within
        // the interval: a drag may end where it began and must not turn the
        // next press into a double-click (it would copy at the new drift).
        int clicks = doubleClick ||
            (_lastGestureWasClick &&
             unchecked(msg.time - _lastDownTime) <= GetDoubleClickTime() &&
             Distance(msg.lParam, _lastDownPoint) <= AppSettings.Current.ClickDriftPixels)
            ? _gestureClicks + 1
            : 1;
        _lastDownTime = msg.time;
        _lastDownPoint = msg.lParam;
        if (clicks == 1)
        {
            _firstDownPoint = msg.lParam;
        }

        return clicks;
    }

    private void ReportMouse(MSG msg, int keys, MouseTracking tracking)
    {
        bool control = (keys & MkControl) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        (int column, int row) = CellAt(msg, out _);
        bool sgr = _bridge.Modes.SgrMouse;
        string? report = null;

        switch (msg.message)
        {
            case WmLButtonDown or WmLButtonDblClk or WmMButtonDown or WmMButtonDblClk or WmRButtonDown or WmRButtonDblClk:
                int pressed = ButtonOf(msg.message);
                _buttonsDown |= 1 << pressed;
                _ = SetCapture(_terminalHwnd);
                FocusTerminal();
                report = MouseReport.Encode(pressed, false, false, column, row, alt && tracking != MouseTracking.X10, control && tracking != MouseTracking.X10, sgr);
                break;

            case WmLButtonUp or WmMButtonUp or WmRButtonUp:
                int released = ButtonOf(msg.message);
                _buttonsDown &= ~(1 << released);
                if (_buttonsDown == 0)
                {
                    _ = ReleaseCapture();
                }

                if (tracking != MouseTracking.X10)
                {
                    report = MouseReport.Encode(released, true, false, column, row, alt, control, sgr);
                }

                break;

            case WmMouseMove:
                bool held = _buttonsDown != 0;
                if ((tracking == MouseTracking.AnyEvent || (tracking == MouseTracking.ButtonEvent && held)) &&
                    (column, row) != _lastMotionCell)
                {
                    int button = (_buttonsDown & 1) != 0 ? MouseReport.Left : (_buttonsDown & 2) != 0 ? MouseReport.Middle : held ? MouseReport.Right : -1;
                    report = MouseReport.Encode(button, false, true, column, row, alt, control, sgr);
                }

                break;

            case WmMouseWheel:
                if (tracking != MouseTracking.X10)
                {
                    int wheel = WheelTurn(msg) > 0 ? MouseReport.WheelUp : MouseReport.WheelDown;
                    report = MouseReport.Encode(wheel, false, false, column, row, alt, control, sgr);
                }

                break;
        }

        _lastMotionCell = (column, row);
        SendMouseReport(report, column, row, sgr);
    }

    private void SendMouseReport(string? report, int column, int row, bool sgr)
    {
        // ConPTY reads UTF-8: a legacy report past its column/row limit
        // would become two bytes and type stray keys, so it is not sent.
        if (report is not null && !(IsLocal && !sgr && (column > 94 || row > 94)))
        {
            _bridge.SendMouse(report);
        }
    }

    /// <summary>
    /// Another window took the mouse with a button down that the program saw
    /// pressed: its release may never come here, so the program hears it now.
    /// </summary>
    private void ReleaseProgramsButtons()
    {
        int buttons = _buttonsDown;
        _buttonsDown = 0;
        if (buttons == 0 || !HasShell || _bridge.Modes.Mouse is MouseTracking.None or MouseTracking.X10)
        {
            return;
        }

        (int column, int row) = _lastMotionCell;
        bool sgr = _bridge.Modes.SgrMouse;
        for (int button = MouseReport.Left; button <= MouseReport.Right; button++)
        {
            if ((buttons & (1 << button)) != 0)
            {
                SendMouseReport(MouseReport.Encode(button, true, false, column, row, false, false, sgr), column, row, sgr);
            }
        }
    }

    private static int ButtonOf(int message) => message switch
    {
        WmLButtonDown or WmLButtonUp or WmLButtonDblClk => MouseReport.Left,
        WmMButtonDown or WmMButtonUp or WmMButtonDblClk => MouseReport.Middle,
        _ => MouseReport.Right,
    };

    /// <summary>
    /// The zero-based cell under the pointer, clamped to the grid;
    /// <paramref name="inGrid"/> is false when the pointer is beside the grid.
    /// </summary>
    private (int Column, int Row) CellAt(MSG msg, out bool inGrid)
    {
        var point = new NativePoint { X = (short)((long)msg.lParam & 0xFFFF), Y = (short)(((long)msg.lParam >> 16) & 0xFFFF) };
        if (msg.message == WmMouseWheel)
        {
            // Wheel messages carry screen coordinates.
            _ = ScreenToClient(_terminalHwnd, ref point);
        }

        _ = GetClientRect(_terminalHwnd, out NativeRect client);
        int width = Math.Max(client.Right - client.Left, 1);
        int height = Math.Max(client.Bottom - client.Top, 1);
        int columns = (int)Math.Max(_columns, 1);
        int rows = (int)Math.Max(_rows, 1);

        // The renderer's own cell (PLAN.md, Links): the strip under the
        // last row holds no whole cell and is not spread over the rows.
        (int column, int row) = CellPixels(width, height) is { } cell
            ? (point.X / cell.Width, point.Y / cell.Height)
            : (point.X * columns / width, point.Y * rows / height);
        inGrid = point.X >= 0 && point.Y >= 0 && column < columns && row < rows;
        return (Math.Clamp(column, 0, columns - 1), Math.Clamp(row, 0, rows - 1));
    }

    /// <summary>
    /// The renderer's cell in pixels, asked again only when the terminal's
    /// pixel size or its rows and columns change (a font, zoom or DPI change
    /// changes those); null when the control cannot say.
    /// </summary>
    private (int Width, int Height)? CellPixels(int width, int height)
    {
        var key = (width, height, _columns, _rows);
        if (_cellPixelsKey != key && _terminal is not null)
        {
            _cellPixelsKey = key;
            try
            {
                _cellPixels = TerminalNative.CellSize(_terminal) is { Width: > 0, Height: > 0 } size ? size : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
            {
                _cellPixels = null;
            }
        }

        return _cellPixels;
    }

    /// <summary>
    /// Whether the real pointer is over the terminal. A move posted by a test
    /// (or any message without the real pointer) must not ask for a leave: the
    /// real pointer is elsewhere, so Windows would answer the request at once.
    /// </summary>
    private bool PointerOverTerminal()
    {
        if (!GetCursorPos(out NativePoint point))
        {
            return false;
        }

        _ = ScreenToClient(_terminalHwnd, ref point);
        _ = GetClientRect(_terminalHwnd, out NativeRect client);
        return point.X >= client.Left && point.X < client.Right &&
               point.Y >= client.Top && point.Y < client.Bottom;
    }

    /// <summary>How far apart two mouse messages' points are, in pixels.</summary>
    internal static int Distance(IntPtr a, IntPtr b)
    {
        int ax = (short)((long)a & 0xFFFF), ay = (short)(((long)a >> 16) & 0xFFFF);
        int bx = (short)((long)b & 0xFFFF), by = (short)(((long)b >> 16) & 0xFFFF);
        return Math.Abs(ax - bx) + Math.Abs(ay - by);
    }
}
