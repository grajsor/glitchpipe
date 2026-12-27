using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

// Closing a tab, the window and the whole app, with the questions about what is unsaved.
public partial class MainWindow
{
    /// <summary>
    /// An exception from a close that awaited a save goes the way a click's
    /// goes: App's dispatcher handler flushes the tabs, writes the crash report
    /// and exits (T67-22, F6-6).
    /// </summary>
    private void CrashOnDispatcher(Exception exception)
    {
        ExceptionDispatchInfo captured = ExceptionDispatchInfo.Capture(exception);
        _ = Dispatcher.BeginInvoke(() => captured.Throw());
    }

    /// <summary>Saves every file tab's unsent edits; false when one tab stays open, shown.</summary>
    private async Task<bool> SaveFileEditsAsync()
    {
        foreach (FileView files in OpenFileViews().Where(view => view.HasUnsentEdits).ToArray())
        {
            SelectTab(files);
            files.StopWork();
            if (!await files.SaveEditsBeforeCloseAsync())
            {
                SelectTab(files);
                return false;
            }
        }

        return true;
    }

    /// <summary>The file tab's command line asks to close its own tab.</summary>
    internal void CloseTabFromView(IAppTab view) => CloseTab(view);

    /// <summary>
    /// Closes a tab, asking first when it asks. The last tab is replaced by a
    /// fresh one (<see cref="RemoveTab"/>): only the window's own close quits
    /// the app, as in SecureCRT.
    /// </summary>
    private void CloseTab(IAppTab view)
    {
        bool saveEdits = view is FileView { HasUnsentEdits: true };
        if (view.CloseQuestion is { } question)
        {
            Ask(new Question
            {
                Text = question,
                Action = saveEdits ? "Save and Close" : "Close",
                // Read when answered: an edit saved meanwhile is saved too (review F081).
                OnYes = () => _ = AppWindows.Holding(view)?.CloseTabAsync(view, view is FileView { HasUnsentEdits: true }),
                Tab = view,
                Source = QuestionSource.User,
                ActionIsDefault = view is SessionView,
                CancelOnClickAway = view is SessionView,
                // An edit whose save already failed may never upload (a file
                // the user may not write, a server that is gone): the tab
                // must still be closable (F6-1).
                More = saveEdits && view is FileView { OffersCloseWithoutSaving: true }
                    ? [new QuestionChoice("Close Without Saving", () => AppWindows.Holding(view)?.CloseTabWithoutSaving(view))]
                    : [],
            });
            return;
        }

        if (saveEdits)
        {
            _ = CloseTabAsync(view, saveEdits: true);
        }
        else
        {
            // No save to await: a synchronous close, as before (T67-22).
            RemoveTab(view, closesEmptyWindow: true);
        }
    }

    /// <summary>Save and Close uploads the file tab's unsent edits; a failure keeps the tab open (F-7/T67-6).</summary>
    private async Task CloseTabAsync(IAppTab view, bool saveEdits)
    {
        if (!_closingTabs.Add(view))
        {
            return;
        }

        try
        {
            if (saveEdits && view is FileView files)
            {
                // The conflict question is shown on the tab that asks it (T67-16).
                SelectTab(view);
                // A running copy would otherwise hold the queue ahead of the save (T67-5).
                files.StopWork();
                if (!await files.SaveEditsBeforeCloseAsync())
                {
                    SelectTab(view);
                    TraceSaveAndClose("kept");
                    return;
                }
            }

            if (Tabs.Contains(view))
            {
                RemoveTab(view, closesEmptyWindow: true);
            }

            if (saveEdits)
            {
                TraceSaveAndClose("closed");
            }
        }
        catch (Exception ex)
        {
            // A close that used to be synchronous must still reach the crash
            // path, all of it (T67-22, F6-6).
            CrashOnDispatcher(ex);
        }
        finally
        {
            _ = _closingTabs.Remove(view);
        }
    }

    /// <summary>
    /// Close Without Saving: the edits stay as copies, are listed for the next
    /// start as logoff lists them, and the tab closes (F6-1).
    /// </summary>
    private void CloseTabWithoutSaving(IAppTab view)
    {
        if (_closingTabs.Contains(view) || !Tabs.Contains(view))
        {
            return;
        }

        if (view is FileView files)
        {
            UnsentEditStore.Add(files.UnsentEdits);
        }

        RemoveTab(view, closesEmptyWindow: true);
    }

    /// <summary>The key trace's <c>save-and-close</c> line: how a tab's Save and Close ended, for the tests (F6-2).</summary>
    private static void TraceSaveAndClose(string outcome)
    {
        if (FocusTracePath is { } path)
        {
            AppendKeyTrace(path, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} save-and-close {outcome}"));
        }
    }

    private void RemoveTab(IAppTab view, bool closesEmptyWindow = false)
    {
        (view as SessionView)?.LeaveAgentQuestions();
        foreach (Question removed in _questions.RemoveTab(view))
        {
            removed.OnCancel?.Invoke();
        }

        CloseDrawer();
        if (!Tabs.Contains(view))
        {
            return;
        }

        if (ReferenceEquals(view, _ownTab))
        {
            RememberOwnPlacement();
        }

        TabPlace place = DetachTab(view);
        view.DisposeSession();
        if (view is SessionView terminal)
        {
            TellFilesTerminalClosed(terminal);
        }

        AfterTabLeft(place, closesEmptyWindow);
    }

    /// <summary>
    /// Takes a tab out of this window's collections, layout and panel, and
    /// drops what the window subscribed to it; what it was before, for AfterTabLeft.
    /// </summary>
    private TabPlace DetachTab(IAppTab view)
    {
        bool hadKeyboard = ReferenceEquals(view, _active);
        TabGroup<IAppTab>? group = TryGroupOf(view);
        int groupIndex = group is null ? 0 : GroupNumber(group) - 1;
        int index = Tabs.IndexOf(view);
        DropHooks(view);
        Tabs.Remove(view);
        if (ReferenceEquals(view, _ownTab))
        {
            _ownTab = null;
        }

        if (ReferenceEquals(_active, view))
        {
            // No key may act on the disposed tab after the last one closes
            // (vetting B-3).
            _active = null;
            view.IsActive = false;
        }

        TabInfo? info = _infos.TryGetValue(view, out TabInfo? known) ? known : null;
        if (info is not null)
        {
            TabInfos.Remove(info);
            foreach (GroupStrip strip in _strips.Values)
            {
                strip.Infos.Remove(info);
            }
        }

        _infos.Remove(view);
        TabHostsGrid.Children.Remove(view.Element);
        Layout.Remove(view);
        TabGroupsPanel.SetBounds(view.Element, null);
        return new TabPlace(hadKeyboard, group, groupIndex, index);
    }

    /// <summary>Strip layout, record, input marks, the empty state and the keyboard after a tab left.</summary>
    private void AfterTabLeft(TabPlace place, bool closesEmptyWindow = false)
    {
        RequestStripLayout();
        RecordTabs();
        RecomputeInputTargets();

        if (Tabs.Count == 0)
        {
            // A window with a question still open (an app notice) stays until it is answered (M-9).
            if (closesEmptyWindow && AppWindows.All.Count > 1 && _questions.Current is null)
            {
                _closeConfirmed = true;
                _ = Dispatcher.BeginInvoke(() => Close());
                return;
            }

            EndOwnWindow();
            ShowEmptyState();
            if (place.HadKeyboard && TabMayTakeKeyboard)
            {
                _ = Focus(); // the terminal took it along, and without it the app's own keys are dead
            }

            return;
        }

        if (_ownTab is null)
        {
            EndOwnWindow();
        }

        // The keyboard goes to the closed tab's group's next front tab, or, the
        // group gone, to the front tab of the group that took its place (PLAN.md 7).
        if (place.HadKeyboard)
        {
            IAppTab? next = place.Group is { Front: { } front }
                ? front
                : Layout.Groups[Math.Min(place.GroupIndex, Layout.Groups.Count - 1)].Front;
            SelectTab(next ?? Tabs[Math.Min(place.Index, Tabs.Count - 1)]);
            return;
        }

        // A tab that did not have the keyboard, in this group or another,
        // closes without moving it (PLAN.md 7).
        SelectTab(_active is { } active && Tabs.Contains(active) ? active : Tabs[Math.Min(place.Index, Tabs.Count - 1)]);
    }

    /// <summary>The window's Save and Close: file edits first; one left keeps the window open (T67-7).</summary>
    private async Task ConfirmWindowCloseAsync()
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            if (!await SaveFileEditsAsync())
            {
                return;
            }

            CloseConfirmed();
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    /// <summary>The window's close question was answered: the whole close runs.</summary>
    private void CloseConfirmed()
    {
        _closeConfirmed = true;
        Close();
    }

    /// <summary>
    /// The window's Close Without Saving: the unsent edits stay as copies and
    /// are listed for the next start, as logoff lists them (F6-1).
    /// </summary>
    private void CloseWindowWithoutSaving()
    {
        if (_savingForWindow)
        {
            return;
        }

        UnsentEditStore.Add(OpenFileViews().SelectMany(view => view.UnsentEdits));
        CloseConfirmed();
    }

    private void SaveUnsentEdits() => UnsentEditStore.Add(OpenFileViews().SelectMany(view => view.UnsentEdits));

    private void ExitMenu_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindows.All.Count == 1)
        {
            Close();
            return;
        }

        int connected = AppWindows.All.Sum(window => window.Tabs.OfType<SessionView>().Count(tab => tab.CloseQuestion is not null));
        int copies = AppWindows.All.Sum(window => window.OpenFileViews().Count(view => view.IsCopying));
        int edits = AppWindows.All.Sum(window => window.OpenFileViews().Sum(view => view.UnsentEditCount));
        int editing = AppWindows.All.Sum(window => window.OpenFileViews().Sum(view => view.OpenEditCount));
        if (CloseQuestions.ForExit(connected, copies, edits, AppWindows.All.Count, editing) is { } question)
        {
            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                OnYes = () =>
                {
                    if (AppWindows.All.Any(window => window.OpenFileViews().Any(view => view.UnsentEditCount > 0)))
                    {
                        _ = ConfirmExitWithSaveAsync();
                    }
                    else
                    {
                        QuitAll(false);
                    }
                },
                Source = QuestionSource.User,
                More = edits > 0 && AppWindows.All.Any(window => window.OpenFileViews().Any(view => view.OffersCloseWithoutSaving))
                    ? [new QuestionChoice("Exit Without Saving", ExitWithoutSaving)]
                    : [],
            });
            return;
        }

        QuitAll(false);
    }

    /// <summary>Save and Exit: every window's file edits first; a failure keeps the app (PLAN.md 7.2).</summary>
    private async Task ConfirmExitWithSaveAsync()
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            // A copy: a window opened or closed while an upload or its question
            // waits must not end the loop, or the app (review F025).
            foreach (MainWindow window in AppWindows.All.ToList())
            {
                if (!AppWindows.All.Contains(window))
                {
                    continue;
                }

                if (!await window.SaveFileEditsAsync())
                {
                    return;
                }
            }

            QuitAll(false);
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    private void ExitWithoutSaving()
    {
        if (_savingForWindow)
        {
            return;
        }

        foreach (MainWindow window in AppWindows.All)
        {
            window.SaveUnsentEdits();
        }

        QuitAll(false);
    }

    /// <summary>A terminal tab closed (its × or its window's): its file tabs in every window hear it.</summary>
    private static void TellFilesTerminalClosed(SessionView terminal)
    {
        foreach (FileView files in AppWindows.All
            .SelectMany(window => window.TabInfos.Select(info => info.View).OfType<FileView>())
            .Where(item => ReferenceEquals(item.Terminal, terminal))
            .ToList())
        {
            files.TerminalClosed();
        }
    }

    /// <summary>
    /// Exit, logoff and Restart Now: record and save the app once, then close
    /// every window without a question (PLAN.md 7.2). Only the first call does it.
    /// </summary>
    internal static void QuitAll(bool sessionEnd)
    {
        if (AppWindows.Quitting)
        {
            return;
        }

        AppWindows.Quitting = true;
        foreach (MainWindow window in AppWindows.All)
        {
            // The recorded place is the window's, not full screen's.
            window.LeaveFullScreen();
        }

        if (sessionEnd)
        {
            _updating = false; // Windows does not wait for an update: the tabs close as at any logoff
            foreach (MainWindow window in AppWindows.All)
            {
                window.SaveUnsentEdits();
            }
        }

        RecordAll(force: true);
        LastTabs.Flush();
        JumpListBuilder.FlushPending();
        if (AppWindows.All.Count > 0)
        {
            MainWindow first = AppWindows.All.FirstOrDefault(window => !window.OnSessionPlace) ?? AppWindows.All[0];
            SaveWindowFile(first);
        }

        foreach (MainWindow window in AppWindows.All.ToList())
        {
            window._closeConfirmed = true;
            window.Close();
        }
    }

    /// <summary>Once a close is certain, never before its question: Cancel leaves Settings and a half filled form as they were.</summary>
    private void CloseOpenDialogs()
    {
        CloseDrawer();
        if (_settingsDialog is { } settings)
        {
            CloseSettings(settings);
        }

        if (_aboutDialog is { } about)
        {
            CloseAbout(about);
        }

        if (_localProgramDialog is { } localProgram)
        {
            CloseLocalProgram(localProgram);
        }

        _forwardsCard?.Close();
        _commandList?.Close();
        _updateCard?.Close();
        _pendingView?.HideForm();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_updating)
        {
            // This window stays: a quit that reached it did not happen, so Exit and × work again. The card says why.
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(() => OpenUpdateCard(focus: false));
            AppWindows.Quitting = false;
            _closeConfirmed = false;
            return;
        }

        bool quitting = AppWindows.Quitting;
        bool last = AppWindows.All.Count == 1;

        int connected = Tabs.OfType<SessionView>().Count(tab => tab.CloseQuestion is not null);
        int copies = OpenFileViews().Count(view => view.IsCopying);
        int edits = OpenFileViews().Sum(view => view.UnsentEditCount);
        (string Text, string Action)? close = CloseQuestions.ForWindow(connected, copies, edits, OpenFileViews().Sum(view => view.OpenEditCount));
        if (close is { } question && !_closeConfirmed)
        {
            e.Cancel = true;
            if (WindowState == WindowState.Minimized)
            {
                BringForward(); // closed from the taskbar: the question hides with the window
            }

            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                // Only edits need an awaited save; any other close runs at
                // once, so its exceptions reach the crash handler (F6-5).
                OnYes = () =>
                {
                    if (OpenFileViews().Any(view => view.UnsentEditCount > 0))
                    {
                        // A save may ask, and its question does not show under a dialog.
                        CloseOpenDialogs();
                        _ = ConfirmWindowCloseAsync();
                    }
                    else
                    {
                        CloseConfirmed();
                    }
                },
                Source = QuestionSource.User,
                AllowOverModal = true, // the taskbar's Close and Alt+F4 reach a window under its dialog
                More = edits > 0 && OpenFileViews().Any(view => view.OffersCloseWithoutSaving)
                    ? [new QuestionChoice("Close Without Saving", CloseWindowWithoutSaving)]
                    : [],
            });
            return;
        }

        CloseOpenDialogs();

        // The close really happens: the hidden Settings window must not outlive
        // its owner, or the app would never exit.
        if (_settingsCache is { } cache && ReferenceEquals(cache.Owner, this))
        {
            cache.CloseForm();
            _settingsCache = null;
            _settingsCachePage = null;
        }
        LeaveFullScreen();
        RememberOwnPlacement();
        if (!quitting && !last && !OnSessionPlace &&
            AppWindows.All.All(window => ReferenceEquals(window, this) || window.OnSessionPlace))
        {
            SaveWindowFile(this);
        }

        _rdpKeyHook?.Close();
        _rdpKeyHook = null;
        if (!quitting && last)
        {
            RecordAll(force: true);
            LastTabs.Flush();
            JumpListBuilder.FlushPending();
            SaveWindowFile(this);
        }

        foreach (IAppTab tab in Tabs.ToArray())
        {
            tab.DisposeSession();
            if (tab is SessionView terminal)
            {
                TellFilesTerminalClosed(terminal);
            }
        }

        if (!quitting && !last)
        {
            // Its own start may still wait for the crash notice, which goes with it: nobody else turns the recording on.
            s_startGone |= !_secondary && !_startupBegun.Task.IsCompleted;
            RecordAll(closing: this);
        }

        AppWindows.Unregister(this, _hwnd);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _tabsBuild++;
        AppWindows.Unregister(this, _hwnd);
    }
}
