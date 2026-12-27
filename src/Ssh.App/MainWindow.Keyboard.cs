using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Ssh.App;

// The app's keys, and which part of the window has the keyboard.
public partial class MainWindow
{
    /// <summary>
    /// <c>SSH_KEY_TRACE=&lt;file&gt;</c> logs every key-down the app's UI thread
    /// sees, so a chord test that does nothing can say whether its key reached
    /// the app at all (2026-11-28). The driver's marker message is logged too,
    /// so a chord can end after the app has drained everything it posted.
    /// </summary>
    private static bool s_keyTraceInstalled;

    private static void TraceKeys()
    {
        string? path = Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } given ? given : null;
        if (path is null || s_keyTraceInstalled)
        {
            return;
        }

        s_keyTraceInstalled = true;
        ComponentDispatcher.ThreadFilterMessage += (ref MSG msg, ref bool handled) =>
        {
            if (msg.message == ChordMarkerMessage)
            {
                AppendKeyTrace(path, $"chord-marker {(long)msg.wParam}");
                return;
            }

            if (msg.message is not (0x0100 or 0x0104)) // WM_KEYDOWN, WM_SYSKEYDOWN
            {
                return;
            }

            // Keys typed at a hidden login question or into a password box are
            // secret: the trace leaves them out.
            if (LoginPrompt.HiddenOpen > 0 || Keyboard.FocusedElement is PasswordBox)
            {
                return;
            }

            AppendKeyTrace(path, $"key=0x{(long)msg.wParam:X2} hwnd=0x{msg.hwnd:X} time={msg.time}");
        };
    }

    /// <summary>The driver's no-op message; its trace line proves the posted keys ahead of it were drained.</summary>
    private const uint ChordMarkerMessage = 0x8001;

    private static void AppendKeyTrace(string path, string line) => KeyTraceFile.Append(path, line);

    /// <summary>The drawer button's tooltip names its key, as Settings has it (PLAN.md 4.2).</summary>
    /// <summary>The header buttons' tooltips name their keys, as the Keyboard page has them; a command with no key names none.</summary>
    private void ShowKeys()
    {
        KeyMap keys = AppSettings.Current.KeyMap;
        DrawerButton.ToolTip = WithKey("saved sessions", keys.Text(KeyCommand.Sessions));
        foreach (GroupStrip strip in _strips.Values)
        {
            strip.Plus.ToolTip = NewTabTip();
        }
    }

    private static string NewTabTip() => WithKey("new tab", AppSettings.Current.KeyMap.Text(KeyCommand.NewTab));

    /// <summary><c>what · key</c>, or just <c>what</c> when the key is none.</summary>
    internal static string WithKey(string what, string key) => key.Length > 0 ? $"{what} · {key}" : what;

    /// <summary>
    /// A remote desktop's tab without its desktop has nothing that takes the keyboard, which would stay in the terminal
    /// that is now hidden: its shell would run what is typed.
    /// </summary>
    private void TakeKeyboardFromHidden(IAppTab view)
    {
        if (view is SessionView { RdpDesktopAway: true } && IsChild(_hwnd, GetFocus()))
        {
            KeyboardToPill(view);
        }
    }

    /// <summary>A press in another group's tab gives that group the keyboard.</summary>
    internal void KeyboardMovedTo(IAppTab tab) => KeyboardMovedTo(tab, "press");

    /// <summary>
    /// Makes <paramref name="tab"/>'s group the keyboard group when it is that
    /// group's front tab, as SelectTab's flags do, but without moving focus,
    /// changing a front tab, closing the drawer or a card, or refreshing focus.
    /// </summary>
    private void KeyboardMovedTo(IAppTab tab, string from)
    {
        if (ReferenceEquals(tab, _active) || TryGroupOf(tab) is not { } group || !ReferenceEquals(group.Front, tab))
        {
            return;
        }

        foreach (IAppTab other in Tabs)
        {
            TabGroup<IAppTab>? otherGroup = TryGroupOf(other);
            bool shown = otherGroup is not null && ReferenceEquals(otherGroup.Front, other);
            other.IsShown = shown;
            other.IsActive = shown && ReferenceEquals(otherGroup, group);
            other.Element.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }

        _active = tab;
        RequestStripLayout();
        if (FocusTracePath is not null)
        {
            AppendKeyTrace(FocusTracePath, string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.Now:O} keyboard-group {tab.TabTitle} from={from}"));
        }
    }

    private void Window_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (AppWindows.HoldFocus(this, e) || e.NewFocus is not DependencyObject focus)
        {
            return;
        }

        foreach (IAppTab tab in Tabs)
        {
            if (IsInsideElement(focus, tab.Element))
            {
                KeyboardMovedTo(tab, "focus");
                return;
            }
        }
    }

    private static bool IsInsideElement(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }

            DependencyObject? parent = null;
            if (node is Visual or Visual3D)
            {
                parent = VisualTreeHelper.GetParent(node);
            }

            node = parent ?? LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    private void CycleTab(int delta)
    {
        if (_active is null || TryGroupOf(_active) is not { } group || group.Tabs.Count < 2)
        {
            return;
        }

        int index = group.IndexOf(_active);
        int next = (index + delta + group.Tabs.Count) % group.Tabs.Count;
        SelectTab(group.Tabs[next]);
    }

    /// <summary>
    /// The same keys in a remote desktop whose session has <c>leaveKeys</c>. They always leave it (PLAN.md 3.13): without
    /// a neighbour to the tab beside it, or else to its own pill, where the app's keys work and Enter goes back in.
    /// </summary>
    private void LeaveRemoteDesktop(SessionView tab, DropSide side)
    {
        if (!ReferenceEquals(tab, _active) || TryGroupOf(tab) is not { } from)
        {
            return;
        }

        if (Layout.Neighbour(from, side, ContentSize)?.Front is { } front)
        {
            SelectTab(front);
        }
        else if (side is DropSide.Left or DropSide.Right && from.Tabs.Count > 1)
        {
            CycleTab(side == DropSide.Left ? -1 : 1);
        }
        else
        {
            LeaveFullScreen();
            KeyboardToPill(tab);

            // Nothing on the pill shows it, so the line says it: until the keyboard is back, by Enter, a click or full screen.
            const string word = "the keyboard left the remote desktop · Enter goes back";
            tab.SayInPassing(word);
            if (PillOf(tab) is { } pill)
            {
                pill.IsKeyboardFocusWithinChanged += Changed;
                void Changed(object sender, DependencyPropertyChangedEventArgs e)
                {
                    if (!pill.IsKeyboardFocusWithin)
                    {
                        pill.IsKeyboardFocusWithinChanged -= Changed;
                        tab.EndPassingWord(word);
                    }
                }
            }

            return;
        }

        if (_active is { } shown && tab.RdpControlHasKeyboard(new WindowInteropHelper(this).Handle))
        {
            KeyboardToPill(shown); // a tab still connecting has nothing that takes it: it would stay in the desktop now hidden
        }
    }

    private void KeyboardToPill(IAppTab tab) => _ = PillOf(tab)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    /// <summary>Handles Ctrl+Alt(+Shift) with an arrow; true when the key was the app's.</summary>
    private bool HandleGroupKey(KeyEventArgs e)
    {
        // With Alt held WPF reports Key.System and keeps the real key in SystemKey.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is not (Key.Left or Key.Right or Key.Up or Key.Down) ||
            ArrowSide(key) is not { } side)
        {
            return false;
        }

        KeyMap keys = AppSettings.Current.KeyMap;
        ModifierKeys modifiers = Keyboard.Modifiers & KeyChord.Used;
        KeyChord move = keys[KeyCommand.MoveTabToGroup];
        KeyChord focus = keys[KeyCommand.FocusGroup];
        if (!move.IsNone && modifiers == move.Modifiers && move.Key == Key.None)
        {
            if (!e.IsRepeat)
            {
                MoveTabToGroup(side);
            }

            return true;
        }

        if (!focus.IsNone && modifiers == focus.Modifiers && focus.Key == Key.None)
        {
            if (!e.IsRepeat)
            {
                FocusGroup(side);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// A tab may take the keyboard by itself: no dialog or question has it, no drawer, card, menu or sheet (to WPF
    /// each is a window of its own), nor another of the app's windows.
    /// </summary>
    internal bool TabMayTakeKeyboard =>
        !TabsCovered && !QuestionCardOpen &&
        _commandList is not { IsOpen: true } && // its field gets WPF's focus a moment after it opens
        (Keyboard.FocusedElement is not DependencyObject focused ||
            PresentationSource.FromDependencyObject(focused) is not { } source ||
            ReferenceEquals(source, PresentationSource.FromVisual(this))) &&
        (AppWindows.InFront() is not { } front || ReferenceEquals(front, this));

    /// <summary>A dialog has the window, or a sheet lies over the tabs: no terminal takes the keyboard, asked to or not.</summary>
    internal bool TabsCovered => !IsEnabled || OpenSheet is not null;

    /// <summary>The import or export sheet that covers the tabs.</summary>
    private Overlay? OpenSheet => _importSheet is { IsOpen: true } ? _importSheet : _exportSheet is { IsOpen: true } ? _exportSheet : null;

    /// <summary>
    /// The tab in front gets the keyboard when nothing in this window uses it. The menu's button does
    /// not: it only keeps the focus from the menu, or from a press that is still held.
    /// </summary>
    private void GiveTabKeyboard()
    {
        // A native window's host counts as nobody: the window in it may not have the keyboard that the host was given. Nor
        // does a remote desktop's surface, which holds it only until the desktop is back.
        if (Keyboard.FocusedElement is null or MainWindow or HwndHost or RdpView || (!TabMenuButton.IsPressed && ReferenceEquals(Keyboard.FocusedElement, TabMenuButton)))
        {
            KeyboardBackToTab();
        }
    }

    /// <summary>After a press on the header that selected no tab: its button has the keyboard, and nobody types there.</summary>
    private void KeyboardBackToTab()
    {
        if (TabMayTakeKeyboard)
        {
            _active?.RefreshFocus();
        }
    }

    // ------------------------------------------------------------- keyboard

    /// <summary>The question card's keys come by here first, and Shift+Tab is the card's own.</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool inCard = QuestionPopup.Child is { IsKeyboardFocusWithin: true };
        if (!inCard)
        {
            _cardAnswered = null; // pressed before the copy's next question was there: its Tab is not in that card
        }

        HandleAppKey(e, inForm: inCard);
    }

    /// <summary>
    /// The app's own keys (PLAN.md 6, 7); false when the key belongs to whatever
    /// has the focus. The drawer's popup calls this too, so the shortcuts keep
    /// working while it holds the keyboard.
    /// </summary>
    private bool HandleAppKey(KeyEventArgs e) => HandleAppKey(e, inForm: false);

    /// <summary>
    /// The app's keys in a sheet, a card or the question card: all but the
    /// drawer's, since Shift+Tab (its default) moves back a field there.
    /// </summary>
    private bool HandleFormKey(KeyEventArgs e) => HandleAppKey(e, inForm: true);

    private bool HandleAppKey(KeyEventArgs e, bool inForm)
    {
        if (e.Key == Key.Escape && _drags.Exists(drag => drag.IsDragging))
        {
            foreach (TabStripDrag drag in _drags)
            {
                drag.Cancel();
            }

            e.Handled = true;
            return true;
        }

        if (e.Key == Key.Escape && ArrangePopup.IsOpen)
        {
            CloseArrangePicker();
            e.Handled = true;
            return true;
        }

        if (e.Key == Key.Escape && _questions.Current is not null && QuestionPopup.IsOpen)
        {
            e.Handled = true;
            ConfirmCancel_Click(this, e);
            return true;
        }

        if (e.Key == Key.Escape && _updateCard?.IsOpen == true)
        {
            e.Handled = true;
            _updateCard.Close();
            return true;
        }

        // Every key below is the Keyboard page's (PLAN.md 5); copy, paste, zoom
        // and scrolling are the terminal's to act on (SessionView).
        KeyMap keys = AppSettings.Current.KeyMap;

        // Go to tab 1–9 (Alt by default), as SecureCRT; the keys are the app's
        // even without such a tab, so they never reach the remote as Esc+digit.
        if (keys.GoToTabIndex(e) is int index)
        {
            if (_active is not null && TryGroupOf(_active) is { } group && index < group.Tabs.Count)
            {
                SelectTab(group.Tabs[index]);
            }

            e.Handled = true;
            return true;
        }

        // The drawer's key (Shift+Tab by default); a held key toggles it once.
        // Not in a form, where Shift+Tab moves back a field, nor on a button of the file tab's rows, where it goes back too.
        if (!inForm && keys.Matches(KeyCommand.Sessions, e) &&
            !(e.Key == Key.Tab && _active is FileView { RowButtonHasKeyboard: true }))
        {
            if (!e.IsRepeat)
            {
                ToggleDrawer();
            }

            e.Handled = true;
            return true;
        }

        // Not in a form either: the list opens over the tabs, never over what is being asked.
        if (!inForm && keys.Matches(KeyCommand.SearchCommands, e))
        {
            if (!e.IsRepeat)
            {
                OpenCommandList();
            }

            e.Handled = true;
            return true;
        }

        if (keys.Matches(KeyCommand.NextTab, e) || keys.Matches(KeyCommand.PreviousTab, e))
        {
            CycleTab(keys.Matches(KeyCommand.NextTab, e) ? 1 : -1);
            e.Handled = true;
            return true;
        }

        if (keys.Matches(KeyCommand.NewTab, e))
        {
            OpenLauncherOrDialog(newTab: true);
            e.Handled = true;
            return true;
        }

        if (keys.Matches(KeyCommand.NewWindow, e))
        {
            if (!e.IsRepeat)
            {
                OpenNewWindow();
            }

            e.Handled = true;
            return true;
        }

        if (_active is not null && keys.Matches(KeyCommand.CloseTab, e))
        {
            if (!e.IsRepeat)
            {
                CloseTab(_active);
            }

            e.Handled = true;
            return true;
        }

        // A held key repeats; it still makes one copy. A file tab has no Duplicate.
        if (keys.Matches(KeyCommand.DuplicateTab, e))
        {
            if (!e.IsRepeat && _active is SessionView view)
            {
                DuplicateTab(view);
            }

            e.Handled = true;
            return true;
        }

        if (_active is not null && keys.Matches(KeyCommand.Find, e))
        {
            (_active as SessionView)?.OpenFind();
            (_active as FileView)?.OpenFind();
            e.Handled = true;
            return true;
        }

        if (_active is not null && (keys.Matches(KeyCommand.MoveTabLeft, e) || keys.Matches(KeyCommand.MoveTabRight, e)))
        {
            MoveActiveTab(keys.Matches(KeyCommand.MoveTabLeft, e) ? -1 : 1);
            e.Handled = true;
            return true;
        }

        // Ctrl+Alt(+Shift) with an arrow: the group's keyboard and the tab's
        // group (PLAN.md 7); the keys are modifiers alone, as Go to tab's are.
        if (HandleGroupKey(e))
        {
            e.Handled = true;
            return true;
        }

        // The tab menu's commands, no key by default (PLAN.md 5); not in a
        // form. Each acts once per press on the active tab, when its menu item
        // would; a matched key is the app's either way, so it never reaches
        // the shell.
        if (!inForm && MenuCommandOf(keys, e) is { } command)
        {
            if (!e.IsRepeat)
            {
                RunMenuCommand(command);
            }

            e.Handled = true;
            return true;
        }

        return false;
    }
}
