using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

// Closing a tab, the window and the whole app, with the questions about what is unsaved.
public partial class MainWindow
{
    /// <summary>
    /// Rethrows on the dispatcher an exception from a close that awaited a save, so that App's handler flushes the
    /// tabs, writes the crash report and exits, as for a click.
    /// </summary>
    private void CrashOnDispatcher(Exception exception)
    {
        ExceptionDispatchInfo captured = ExceptionDispatchInfo.Capture(exception);
        _ = Dispatcher.BeginInvoke(() => captured.Throw());
    }

    /// <summary>False when a file tab stays open, shown, because its edits could not be saved.</summary>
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

    /// <summary>For a file tab's command line, which closes its own tab.</summary>
    internal void CloseTabFromView(IAppTab view) => CloseTab(view);

    /// <summary>
    /// Closes a tab, asking first when the tab has a question. The last tab's close never quits the app
    /// (<see cref="RemoveTab"/>): only the window's own close does, as in SecureCRT.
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
                // Read when answered, so an edit saved meanwhile is saved too.
                OnYes = () => _ = AppWindows.Holding(view)?.CloseTabAsync(view, view is FileView { HasUnsentEdits: true }),
                Tab = view,
                Source = QuestionSource.User,
                ActionIsDefault = view is SessionView,
                CancelOnClickAway = view is SessionView,
                // A failed save may never succeed (no write access, server gone), and the tab must still close.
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
            // Nothing to await, so close synchronously.
            RemoveTab(view, closesEmptyWindow: true);
        }
    }

    /// <summary>A failed upload of the unsent edits keeps the tab open.</summary>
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
                // A conflict question shows on its own tab.
                SelectTab(view);
                // Else a running copy holds the queue ahead of the save.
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
            // An exception here must still reach the whole crash path.
            CrashOnDispatcher(ex);
        }
        finally
        {
            _ = _closingTabs.Remove(view);
        }
    }

    /// <summary>The unsent edits are kept as copies and listed for the next start, as at logoff.</summary>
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

    /// <summary>Writes the key trace's <c>save-and-close</c> line for the tests.</summary>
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

        if (closesEmptyWindow)
        {
            RememberClosedTab(view); // only the user's own closes come with it
        }

        TabPlace place = DetachTab(view);
        view.DisposeSession();
        if (view is SessionView terminal)
        {
            TellFilesTerminalClosed(terminal);
        }

        AfterTabLeft(place, closesEmptyWindow);
    }

    /// <summary>Removes the tab and what the window subscribed to it. Returns where it was, for AfterTabLeft.</summary>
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
            // No key may act on the disposed tab once the last one closes.
            _active = null;
            ShowWindowTitle();
            view.IsActive = false;
        }

        if (view is SessionView leaving)
        {
            leaving.ShowsInputToggle = false; // to a window it goes to it is new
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

    private void AfterTabLeft(TabPlace place, bool closesEmptyWindow = false)
    {
        RequestStripLayout();
        RecordTabs();
        RecomputeInputTargets();

        if (Tabs.Count == 0)
        {
            // A window with an open question (an app notice) stays until it is answered.
            if (closesEmptyWindow && GoesWithLastTab)
            {
                _closeConfirmed = true;
                _ = Dispatcher.BeginInvoke(() => Close());
                return;
            }

            EndOwnWindow();
            ShowEmptyState();
            if (place.HadKeyboard && TabMayTakeKeyboard)
            {
                _ = Focus(); // the terminal took the keyboard with it, and without this the app's own keys are dead
            }

            return;
        }

        if (_ownTab is null)
        {
            EndOwnWindow();
        }

        // The keyboard goes to the next front tab of the closed tab's group or, that group gone, to the front tab of
        // the group now in its place (PLAN.md 7).
        if (place.HadKeyboard)
        {
            IAppTab? next = place.Group is { Front: { } front }
                ? front
                : Layout.Groups[Math.Min(place.GroupIndex, Layout.Groups.Count - 1)].Front;
            SelectTab(next ?? Tabs[Math.Min(place.Index, Tabs.Count - 1)]);
            return;
        }

        // A tab without the keyboard, in any group, closes without moving it (PLAN.md 7).
        SelectTab(_active is { } active && Tabs.Contains(active) ? active : Tabs[Math.Min(place.Index, Tabs.Count - 1)]);
    }

    /// <summary>File edits are saved first; one left unsaved keeps the window open.</summary>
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

    /// <summary>Closes the window without asking again.</summary>
    private void CloseConfirmed()
    {
        _closeConfirmed = true;
        Close();
    }

    /// <summary>The unsent edits are kept as copies and listed for the next start, as at logoff.</summary>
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

        AskExit();
    }

    /// <summary>Exit's question, counting every window; overModal shows it over this window's dialog.</summary>
    private void AskExit(bool overModal = false)
    {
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
                ActionIsDefault = true,
                OnYes = () =>
                {
                    if (AppWindows.All.Any(window => window.OpenFileViews().Any(view => view.UnsentEditCount > 0)))
                    {
                        if (overModal)
                        {
                            CloseOpenDialogs();
                        }

                        _ = ConfirmExitWithSaveAsync();
                    }
                    else
                    {
                        QuitAll(false);
                    }
                },
                Source = QuestionSource.User,
                AllowOverModal = overModal,
                More = edits > 0 && AppWindows.All.Any(window => window.OpenFileViews().Any(view => view.OffersCloseWithoutSaving))
                    ? [new QuestionChoice("Exit Without Saving", ExitWithoutSaving)]
                    : [],
            });
            return;
        }

        QuitAll(false);
    }

    /// <summary>A failed save of any window's file edits keeps the app open (PLAN.md 7.2).</summary>
    private async Task ConfirmExitWithSaveAsync()
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            // A copy: a window opened or closed while an upload or its question waits must not end the loop, or the
            // app.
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

    /// <summary>Tells the terminal tab's file tabs, in every window, that it closed.</summary>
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
    /// For Exit, logoff and Restart Now: records and saves once, then closes every window without a question (PLAN.md
    /// 7.2). Only the first call does it.
    /// </summary>
    /// <param name="restarts">For Restart Now, whose next start opens all that is on record.</param>
    internal static void QuitAll(bool sessionEnd, bool restarts = false)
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
            _updating = false; // at logoff Windows does not wait for an update, so the tabs close as usual
            foreach (MainWindow window in AppWindows.All)
            {
                window.SaveUnsentEdits();
            }
        }

        RecordAll(force: true, atEnd: !restarts);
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

    /// <summary>Only once a close is certain: Cancel leaves Settings and a half-filled form as they were.</summary>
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

    /// <summary>Closes this window, saving its edits first; a save may ask.</summary>
    private void CloseThisWindow()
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
    }

    /// <summary>Close All from a window's question; an unsent edit here, or a copy, open file or unsent edit elsewhere, still needs Exit's question (PLAN.md 7.2).</summary>
    private void CloseAllWindows()
    {
        if (AppWindows.All.Count == 1)
        {
            CloseThisWindow();
            return;
        }

        bool editsHere = OpenFileViews().Any(view => view.UnsentEditCount > 0);
        bool busyElsewhere = AppWindows.All.Any(window => !ReferenceEquals(window, this) &&
            (window.OpenFileViews().Any(view => view.IsCopying)
             || window.OpenFileViews().Any(view => view.OpenEditCount > 0)
             || window.OpenFileViews().Any(view => view.UnsentEditCount > 0)));
        if (editsHere || busyElsewhere)
        {
            AskExit(overModal: true);
            return;
        }

        QuitAll(false);
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_updating)
        {
            // The window stays during an update, so a quit is called off and Exit and × work again. The card says why.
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
        int windows = AppWindows.All.Count;
        (string Text, string Action)? close = CloseQuestions.ForWindow(connected, copies, edits, OpenFileViews().Sum(view => view.OpenEditCount), windows);
        if (close is { } question && !_closeConfirmed)
        {
            e.Cancel = true;
            if (WindowState == WindowState.Minimized)
            {
                BringForward(); // closed from the taskbar: the question hides with the window
            }

            var more = new List<QuestionChoice>();
            if (edits > 0 && OpenFileViews().Any(view => view.OffersCloseWithoutSaving))
            {
                more.Add(new QuestionChoice("Close Without Saving", CloseWindowWithoutSaving));
            }

            if (windows > 1)
            {
                more.Add(new QuestionChoice($"Close All {windows} Windows", CloseAllWindows));
            }

            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                ActionIsDefault = true,
                OnYes = CloseThisWindow,
                Source = QuestionSource.User,
                AllowOverModal = true, // the taskbar's Close and Alt+F4 reach a window under its dialog
                More = more,
            });
            return;
        }

        CloseOpenDialogs();

        // The hidden Settings window must not outlive its owner, or the app would never exit.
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
            RecordAll(force: true, atEnd: true);
            LastTabs.Flush();
            JumpListBuilder.FlushPending();
            SaveWindowFile(this);
        }

        if (!quitting && !last)
        {
            RememberClosedWindow();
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
            // This window's start may still wait for the crash notice, which closes with it; nobody else would turn
            // recording on.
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
