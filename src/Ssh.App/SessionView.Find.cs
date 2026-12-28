using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

// The find bar.
public partial class SessionView
{
    internal void OpenFind()
    {
        if (_terminal is null)
        {
            return;
        }

        // Marked text on one line is what to find, as in Windows Terminal. Read before the marking ends, which takes it away.
        string marked = (TerminalNative.GetSelection(_terminal) ?? string.Empty).TrimEnd();
        EndMarking();
        if (marked.Length > 0 && !marked.Contains('\n'))
        {
            FindField.Text = marked;
        }

        _findOpen = true;
        ShowFindDirection();
        StatusText.Visibility = Visibility.Collapsed;
        FindBar.Visibility = Visibility.Visible;
        FitStatusLinks();
        _ = FindField.Focus();
        FindField.SelectAll();
        if (FindField.Text.Trim().Length > 0)
        {
            RunFind(step: false, forward: false);
        }
        else
        {
            ClearFind();
        }
    }

    /// <summary>The arrow of the direction looks switched on, and has the key that goes on that way.</summary>
    private void ShowFindDirection()
    {
        KeyMap keys = AppSettings.Current.KeyMap;
        (string onward, string back) = (keys.Text(KeyCommand.FindNext), keys.Text(KeyCommand.FindPrevious));
        FindPrev.ToolTip = MainWindow.WithKey("older match", _findForward ? back : onward); // up the scrollback
        FindNext.ToolTip = MainWindow.WithKey("newer match", _findForward ? onward : back);
        FindPrev.Style = (Style)FindResource(_findForward ? "Button.Bar" : "Button.BarOn");
        FindNext.Style = (Style)FindResource(_findForward ? "Button.BarOn" : "Button.Bar");
    }

    private void CloseFind()
    {
        if (!_findOpen)
        {
            return;
        }

        _findOpen = false;
        ClearFind();
        FindBar.Visibility = Visibility.Collapsed;
        FitStatusLinks();
        StatusText.Visibility = Visibility.Visible;
        FocusTerminal();
    }

    /// <summary>No word to find: no highlight, no count, no marks, and nothing follows the output.</summary>
    private void ClearFind()
    {
        _findTimer.Stop();
        _findFollowTimer.Stop();
        _bridge.WatchShown = false;
        if (_terminal is not null)
        {
            _ = TerminalCall(() => TerminalNative.ClearFind(_terminal));
        }

        FindResult.Text = string.Empty;
        FindMarks.Clear();
    }

    /// <summary>
    /// Runs one of the terminal's own find or select-all calls. They turn the
    /// control's HRESULT into an exception, which used to reach the dispatcher
    /// and end the app; a failure is reported in the bar or ignored (V21).
    /// </summary>
    private static bool TerminalCall(Action call)
    {
        try
        {
            call();
            return true;
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private void RunFind(bool step, bool forward, bool scroll = true)
    {
        if (!_findOpen || _terminal is null)
        {
            return;
        }

        string text = FindField.Text;
        if (text.Length == 0)
        {
            ClearFind();
            return;
        }

        // One press is one search, as in the viewer's bar: what was just typed, or else the next match of it.
        if (_findTimer.IsEnabled)
        {
            _findTimer.Stop();
            step = forward = false;
        }

        _bridge.WatchShown = true; // before the search: what is printed after it is told
        (int total, int current, FindAnswer answer) = (0, 0, FindAnswer.Found);
        int[] rows = [];
        bool searched = TerminalCall(() =>
        {
            (total, current, answer) = TerminalNative.Find(
                _terminal, text, forward, caseSensitive: FindCaseToggle.IsChecked == true, pattern: FindPatternToggle.IsChecked == true, step, scroll);
            rows = total > 0 ? TerminalNative.FindRows(_terminal) : [];
        });
        string? problem = !searched ? "find failed"
            : answer == FindAnswer.Invalid ? "invalid"
            : answer == FindAnswer.TooSlow ? "too slow"
            : total == 0 ? "no match"
            : null;
        FindResult.Foreground = (Brush)FindResource(problem is null ? "Dim" : "Bad");
        FindResult.Text = problem ?? $"{total - current} of {total}"; // from the newest, whichever way the step went
        FindMarks.Show(rows, TerminalNative.ScrollRows(_terminal), TerminalScheme);
    }

    /// <summary>
    /// The text the matches stand in changed (output, a reset, the alternate
    /// screen, a new size), or the tab is on screen again: search again soon.
    /// </summary>
    private void FollowFind()
    {
        if (_findOpen && FindField.Text.Length > 0)
        {
            _findTextChanged = true;
            _findFollowTimer.Start(); // a running one goes on: its next tick looks
        }
    }

    /// <summary>
    /// Searches again, without moving the view, once nothing was printed for
    /// 100 ms, or once a second while output does not pause. The search holds the
    /// terminal's lock, so output and this thread wait for it (up to 30 ms with
    /// 10,000 lines, 90 with 32,000): the next one comes at the soonest after
    /// twenty times as long.
    /// </summary>
    private void FollowFindTick()
    {
        if (!IsShown)
        {
            _findFollowTimer.Stop(); // nobody sees it; IsShown starts it again
            return;
        }

        bool printing = _findTextChanged;
        _findTextChanged = false;
        TimeSpan since = Stopwatch.GetElapsedTime(_findFollowed);
        if (_findTimer.IsEnabled || since < 20 * _findFollowCost || (printing && since < TimeSpan.FromSeconds(1)))
        {
            _bridge.WatchShown = true;
            return;
        }

        _findFollowTimer.Stop();
        long from = Stopwatch.GetTimestamp();
        RunFind(step: false, forward: false, scroll: false);
        _findFollowed = Stopwatch.GetTimestamp();
        _findFollowCost = Stopwatch.GetElapsedTime(from, _findFollowed);
    }

    private void FindField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_findOpen)
        {
            return;
        }

        if (FindField.Text.Length == 0)
        {
            ClearFind();
            return;
        }

        _findTimer.Stop();
        _findTimer.Start();
    }

    private void FindBar_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseFind();
            return;
        }

        // Alt+C toggles the case option and Alt+R the pattern while the bar has the
        // keyboard (PLAN.md 5); WPF reports an Alt chord's key as Key.System.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.C or Key.R && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            ToggleButton toggle = key == Key.C ? FindCaseToggle : FindPatternToggle;
            toggle.IsChecked = toggle.IsChecked != true;
            return;
        }

        // Find next goes on the last arrow's way, up the scrollback at first; find previous the other.
        // Only from the field: Enter on a focused bar button still presses it (D31).
        if (!FindField.IsKeyboardFocusWithin)
        {
            return;
        }

        KeyMap keys = AppSettings.Current.KeyMap;
        if (keys.Matches(KeyCommand.FindNext, e) || keys.Matches(KeyCommand.FindPrevious, e))
        {
            e.Handled = true;
            RunFind(step: true, forward: keys.Matches(KeyCommand.FindNext, e) == _findForward);
        }
    }

    /// <summary>The case and pattern toggles re-run the current search, as typing does (PLAN.md 5).</summary>
    private void FindToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_findOpen || FindField.Text.Length == 0)
        {
            return;
        }

        _findTimer.Stop();
        RunFind(step: false, forward: false);
    }

    // The arrows go the way they point, and Enter goes on that way.
    private void FindPrev_Click(object sender, RoutedEventArgs e) => FindArrow(forward: false);

    private void FindNext_Click(object sender, RoutedEventArgs e) => FindArrow(forward: true);

    private void FindArrow(bool forward)
    {
        _findForward = forward;
        ShowFindDirection();
        RunFind(step: true, forward);
    }

    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFind();
}
