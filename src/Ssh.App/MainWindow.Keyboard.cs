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
    /// <c>SSH_KEY_TRACE=&lt;file&gt;</c> logs the UI thread's key-downs, so a failing chord test can tell whether its
    /// key arrived. The driver's marker message is logged too: a chord ends once the app has drained what was posted.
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

            // Hidden login answers and passwords are secret, so their keys are not traced.
            if (LoginPrompt.HiddenOpen > 0 || Keyboard.FocusedElement is PasswordBox)
            {
                return;
            }

            AppendKeyTrace(path, $"key=0x{(long)msg.wParam:X2} hwnd=0x{msg.hwnd:X} time={msg.time}");
        };
    }

    /// <summary>The driver's no-op message: its trace line proves the keys posted before it were drained.</summary>
    private const uint ChordMarkerMessage = 0x8001;

    private static void AppendKeyTrace(string path, string line) => KeyTraceFile.Append(path, line);

    /// <summary>The tooltips name each command's key, or none (PLAN.md 4.2).</summary>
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

    internal static string WithKey(string what, string key) => key.Length > 0 ? $"{what} · {key}" : what;

    /// <summary>
    /// A remote desktop's tab without its desktop takes no keyboard. It would stay in the hidden terminal, whose shell
    /// would run what is typed.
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
    /// Makes the tab's group the keyboard group, if the tab is its front tab. Unlike SelectTab, it does not move focus,
    /// change a front tab, close the drawer or a card, or refresh focus.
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
        ShowWindowTitle();
        TabUse.Now(tab);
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
    /// Arrows in a remote desktop with <c>leaveKeys</c> always leave it (PLAN.md 3.13): to the neighbouring group, else
    /// left or right to the next tab, else to its own pill, where the app's keys work and Enter goes back in.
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

            // The pill shows nothing, so the status line says it until the keyboard is back.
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
            KeyboardToPill(shown); // a connecting tab has nothing to take it, so it would stay in the hidden desktop
        }
    }

    private void KeyboardToPill(IAppTab tab) => _ = PillOf(tab)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    /// <summary>True when the key was the app's.</summary>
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
    /// False while a dialog, question, drawer, card, menu or sheet (each a window of its own to WPF) or another of the
    /// app's windows has the keyboard.
    /// </summary>
    internal bool TabMayTakeKeyboard =>
        !TabsCovered && !QuestionCardOpen &&
        _commandList is not { IsOpen: true } && // its field gets WPF's focus a moment after it opens
        (Keyboard.FocusedElement is not DependencyObject focused ||
            PresentationSource.FromDependencyObject(focused) is not { } source ||
            ReferenceEquals(source, PresentationSource.FromVisual(this))) &&
        (AppWindows.InFront() is not { } front || ReferenceEquals(front, this));

    /// <summary>While this is true, no terminal takes the keyboard, even when asked.</summary>
    internal bool TabsCovered => !IsEnabled || OpenSheet is not null;

    /// <summary>Null when no import or export sheet is open.</summary>
    private Overlay? OpenSheet => _importSheet is { IsOpen: true } ? _importSheet : _exportSheet is { IsOpen: true } ? _exportSheet : null;

    /// <summary>
    /// Acts when nothing in this window uses the keyboard. The menu's button does not count, as it only keeps the focus
    /// the menu left, unless a press is still held.
    /// </summary>
    private void GiveTabKeyboard()
    {
        // A native window's host or a remote desktop's surface counts as nobody: the window inside may not have the
        // keyboard.
        if (Keyboard.FocusedElement is null or MainWindow or HwndHost or RdpView || (!TabMenuButton.IsPressed && ReferenceEquals(Keyboard.FocusedElement, TabMenuButton)))
        {
            KeyboardBackToTab();
        }
    }

    /// <summary>After a header press that selected no tab, its button has the keyboard, where nobody types.</summary>
    private void KeyboardBackToTab()
    {
        if (TabMayTakeKeyboard)
        {
            _active?.RefreshFocus();
        }
    }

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
    /// The app's keys (PLAN.md 6, 7); false when the key is for whatever has the focus. The drawer's popup calls this
    /// too.
    /// </summary>
    private bool HandleAppKey(KeyEventArgs e) => HandleAppKey(e, inForm: false);

    /// <summary>
    /// For a sheet, a card or the question card. Left out are the drawer's key, as Shift+Tab (its default) goes back a
    /// field there, and the commands of the menus.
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

        // The keys below are the Keyboard page's (PLAN.md 5); the terminal handles copy, paste, zoom and scrolling.
        KeyMap keys = AppSettings.Current.KeyMap;

        // Kept even without such a tab, so they never reach the server as Esc+digit (as SecureCRT).
        if (keys.GoToTabIndex(e) is int index)
        {
            if (_active is not null && TryGroupOf(_active) is { } group && index < group.Tabs.Count)
            {
                SelectTab(group.Tabs[index]);
            }

            e.Handled = true;
            return true;
        }

        // A held key toggles once. In a form or the file tab's row buttons, Shift+Tab moves back.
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

        // A held key makes one copy. A file tab has no Duplicate.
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
            if (_active is SessionView { IsRdp: false } terminal) // an RDP tab can still have the terminal it had as an SSH tab
            {
                terminal.OpenFind();
            }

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

        // Ctrl+Alt(+Shift) with an arrow (PLAN.md 7): modifiers alone, like Go to tab's.
        if (HandleGroupKey(e))
        {
            e.Handled = true;
            return true;
        }

        // The tab menu's commands, no key by default (PLAN.md 5); not in a form. Once per press; a matched key never
        // reaches the shell, even when the command cannot run.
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
