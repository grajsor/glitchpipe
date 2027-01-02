using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

// Opening tabs: the connection form, saved sessions, a session's own window, duplicates, and file tabs.
public partial class MainWindow
{
    /// <summary>
    /// A recorded Duplicate takes the shell its original shares, or connects
    /// anew when the server refuses another (PLAN.md 3.6).
    /// </summary>
    private static async Task FillDuplicateAsync(SessionView copy, SessionView original)
    {
        (SavedSession? settings, LoginReuse? reuse) = original.DuplicateSettings();
        (Session? shared, _) = original.CanShareShell
            ? await original.TryShareShellAsync()
            : (null, "not connected");
        if (shared is not null)
        {
            await GiveShellAsync(shared, copy, original, reuse, settings);
            return;
        }

        if (settings is not null)
        {
            await copy.OpenSavedSessionAsync(settings, reuse);
        }
    }

    /// <summary>
    /// TryShareShellAsync counted this shell. Until the copy has it, nobody else releases it, and the connection would
    /// outlive every tab: any error on the way lets it go.
    /// </summary>
    private static async Task GiveShellAsync(Session shared, SessionView copy, SessionView original, LoginReuse? reuse, SavedSession? settings)
    {
        try
        {
            await copy.PrepareTerminalAsync();
            if (copy.IsClosed)
            {
                await shared.DisposeAsync();
            }
            else
            {
                copy.AdoptSharedShell(shared, original.TabTitle, reuse, settings, original.TypedSecret);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await copy.GiveBackSharedShellAsync(shared, SessionView.IsTerminalFault(ex) ? ex.Message : Faults.Words(Faults.Report(ex)), settings);
        }

        original.RefreshSharedStatus();
    }

    /// <summary>Tabs appear on Connect.</summary>
    private void PromotePending(SessionView view)
    {
        if (!ReferenceEquals(_pendingView, view))
        {
            return;
        }

        _pendingView = null;
        view.MakeTab();
        RegisterTab(view);
    }

    /// <summary>Shows the quiet empty state, with its two ways back in, while there are no tabs.</summary>
    private void ShowEmptyState()
    {
        EmptyState.Visibility = Tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int offered = Tabs.Count == 0 && s_lastTime is not null ? LastTimeCount(SavedSessionStore.Shared.Read()) : 0;
        EmptyReopen.Visibility = offered > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyReopen.Content = CrashNotice.ReopenLabel(offered);
    }

    /// <summary>
    /// Opens the drawer launcher when there are saved sessions, else the dialog, for a start without startup sessions
    /// or for a new tab. Only a new tab's launcher (<paramref name="newTab"/>) follows drawerPlacement.
    /// </summary>
    private void OpenLauncherOrDialog(bool newTab = false)
    {
        ShowEmptyState();
        _drawerContent.Reload();
        if (_drawerContent.HasSessionsOrReason)
        {
            LeaveFullScreen();
            OpenDrawer(newTab);
            SetDrawerOpen(true);
            _drawerContent.FocusFilter();
            return;
        }

        if (!CanOpenDialog())
        {
            BringForwardConnectionForm();
            return;
        }

        OpenNewConnection(null);
    }

    /// <summary>Brings the open form forward instead of stacking another modal.</summary>
    private void BringForwardConnectionForm()
    {
        SessionView? form = _pendingView is { IsFormShown: true } pending
            ? pending
            : Tabs.OfType<SessionView>().FirstOrDefault(tab => tab.IsFormShown);

        // Activating a form hidden for a question would take the keyboard from the question.
        if (form is null || form.IsFormSuspended)
        {
            return;
        }

        form.ShowForm();
    }

    /// <summary>At most one connection dialog in a window: it is modal to that window alone.</summary>
    internal bool CanOpenDialog(SessionView? view = null)
    {
        if (_pendingView is { IsFormShown: true } pending && !ReferenceEquals(pending, view))
        {
            return false;
        }

        return !Tabs.OfType<SessionView>().Any(tab => !ReferenceEquals(tab, view) && tab.IsFormShown);
    }

    /// <summary>The dialog opens empty, or filled in for the drawer's Edit.</summary>
    internal void OpenNewConnection(SavedSession? fill)
    {
        LeaveFullScreen();
        ShowEmptyState();
        _pendingView ??= NewPendingView();
        if (fill is null)
        {
            _pendingView.StartNewSession(string.Empty);
        }
        else
        {
            _pendingView.EditSavedSession(fill);
        }
    }

    private SessionView NewPendingView()
    {
        var view = new SessionView { OwnerWindow = this, IsPending = true };
        Attach(view, new TabHooks(AddTab: false, Form: true));
        Action connect = () => OnPendingConnect(view);
        view.ConnectRequested += connect;
        _detach[view].Removals.Add(() => view.ConnectRequested -= connect);
        Action saved = () =>
        {
            if (ReferenceEquals(_pendingView, view))
            {
                _pendingView = null;
                DropHooks(view);
            }

            ShowEmptyState();
        };
        view.SavedPending += saved;
        _detach[view].Removals.Add(() => view.SavedPending -= saved);
        return view;
    }

    /// <summary>A tab that this dialog added but never connected goes too; an ended one stays.</summary>
    private void OnFormCancelled(SessionView view)
    {
        if (!view.IsPending && !view.HasConnected && Tabs.Contains(view))
        {
            RemoveTab(view);
        }

        ShowEmptyState();

        // The dialog returns the keyboard to the button that opened it.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, KeyboardBackToTab);
    }

    private void OnPendingConnect(SessionView view) =>
        Faults.Watch(OnPendingConnectAsync(view), "connecting", this);

    private async Task OnPendingConnectAsync(SessionView view)
    {
        if (!ReferenceEquals(_pendingView, view))
        {
            return;
        }

        bool ownWindow = !view.IsFormShown && view.WantsOwnWindow;
        if (ownWindow && FindSavedSession(view.LinkedSessionName) is { } saved &&
            DecideSavedOpen(saved) is { Tab: { } open, Window: { } holder } && ReferenceEquals(holder._ownTab, open))
        {
            _pendingView = null;
            DropHooks(view);
            ShowEmptyState();
            await OpenSavedWhereItBelongsAsync(saved, pending: null);
            return;
        }

        PromotePending(view);
        if (ownWindow)
        {
            GiveOwnWindow(view);
        }

        await view.StartConnectAsync();
    }

    private void EmptyNewConnection_Click(object sender, RoutedEventArgs e) => OpenNewConnection(null);

    private void EmptySavedSessions_Click(object sender, RoutedEventArgs e)
    {
        _drawerContent.Reload();
        LeaveFullScreen();
        OpenDrawer();
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
    }

    /// <summary>Saves this window's place in session-windows.json, for the session it was opened for (PLAN.md 7.2).</summary>
    private void RememberOwnPlacement()
    {
        if (_ownTab is { RecordSessionName.Length: > 0 } tab)
        {
            SessionWindows.Remember(tab.RecordSessionName, NormalPlacement);
        }
    }

    /// <summary>This is an ordinary window again once its session's tab is gone (PLAN.md 7.2).</summary>
    private void EndOwnWindow()
    {
        if (_ownWindow)
        {
            _placeOfOwn = NormalPlacement;
            _ownWindow = false;
        }
    }

    /// <summary>The new tab opens in that strip's group, so the group takes the keyboard first (PLAN.md 7).</summary>
    private void NewTabIn(TabGroup<IAppTab> group)
    {
        if (group.Front is { } front && !ReferenceEquals(front, _active))
        {
            SelectTab(front);
        }

        OpenLauncherOrDialog(newTab: true);
    }

    private enum SavedOpenKind
    {
        OpenTab,
        ReconnectTab,
        OwnWindow,
        NewTab,
    }

    private readonly record struct SavedOpenDecision(SavedOpenKind Kind, MainWindow? Window = null, SessionView? Tab = null);

    private sealed class PendingOpens
    {
        public List<(SessionView View, SavedSession Session)> Connects { get; } = [];

        public List<Task> Started { get; } = [];
    }

    private static string SessionNameOf(SessionView tab) =>
        tab.RecordSessionName.Length > 0 ? tab.RecordSessionName : tab.OpeningSession;

    private static bool IsSessionTab(SessionView tab, SavedSession session) =>
        string.Equals(SessionNameOf(tab), session.Name, StringComparison.OrdinalIgnoreCase) &&
        (tab.OpeningSession.Length > 0 || !tab.CanReconnect ||
         tab.RecordRdp == (session.Protocol == SessionProtocol.Rdp));

    private static bool Rule2WouldTake(SessionView tab) =>
        tab.CanReconnect && !tab.AsksRdpLogin && !tab.IsFormShown;

    /// <summary>The session's tabs: a window's own tab first, then this window's front tab, its others, the other windows'.</summary>
    private List<(MainWindow Window, SessionView Tab)> OrderedSessionTabs(SavedSession session) =>
    [
        .. AppWindows.All
            .SelectMany(window => window.Tabs.OfType<SessionView>().Select(tab => (Window: window, Tab: tab)))
            .Where(item => IsSessionTab(item.Tab, session))
            .OrderBy(item => ReferenceEquals(item.Window._ownTab, item.Tab) ? 0 :
                !ReferenceEquals(item.Window, this) ? 3 :
                ReferenceEquals(_active, item.Tab) ? 1 : 2),
    ];

    private SavedOpenDecision DecideSavedOpen(SavedSession session)
    {
        List<(MainWindow Window, SessionView Tab)> tabs = OrderedSessionTabs(session);
        foreach ((MainWindow window, SessionView tab) in tabs)
        {
            if (!Rule2WouldTake(tab) && (session.OwnWindow || tab.AsksRdpLogin))
            {
                return new SavedOpenDecision(SavedOpenKind.OpenTab, window, tab);
            }
        }

        foreach ((MainWindow window, SessionView tab) in tabs)
        {
            if (Rule2WouldTake(tab))
            {
                return new SavedOpenDecision(SavedOpenKind.ReconnectTab, window, tab);
            }
        }

        return new SavedOpenDecision(session.OwnWindow ? SavedOpenKind.OwnWindow : SavedOpenKind.NewTab);
    }

    private static void ShowOpenTab(MainWindow window, SessionView tab)
    {
        bool alreadyActive = ReferenceEquals(window._active, tab);
        window.BringForward();
        if (!alreadyActive)
        {
            window.SelectTab(tab);
        }

        if (tab.IsFormShown)
        {
            window.BringForwardConnectionForm();
        }
        else if (!tab.ActivateRdpLogin() && alreadyActive)
        {
            tab.RefreshFocus();
        }
    }

    private bool CanTakeThisWindowForOwn() =>
        s_toReopen is null && // this window is for the last tabs
        Tabs.Count == 0 &&
        _pendingView is not { IsFormShown: true } &&
        _questions.Current is null &&
        !_closeConfirmed;

    /// <summary>Keeps the app's place in window.json, then moves to the session's, if it has one.</summary>
    private void MoveToOwnPlace(string session)
    {
        if (!OnSessionPlace && AppWindows.All.Count(window => !window.OnSessionPlace) == 1)
        {
            SaveWindowFile(this);
        }

        if (SessionWindows.Find(session) is { } place)
        {
            WindowPlacement.Put(this, WindowPlacement.OnScreens(place));
        }
    }

    /// <summary>
    /// Gives a live tab its own window (PLAN.md 7.2): alone, it stays and the window becomes its own; else it moves to
    /// a new one at the session's place.
    /// </summary>
    internal void GiveOwnWindow(SessionView tab)
    {
        if (ReferenceEquals(_ownTab, tab) || !Tabs.Contains(tab))
        {
            return;
        }

        MainWindow own = this;
        if (Tabs.Count == 1)
        {
            MoveToOwnPlace(tab.LinkedSessionName);
        }
        else
        {
            own = OpenWindow(WindowPlacement.OnScreens(SessionWindows.Find(tab.LinkedSessionName) ?? NewWindowPlacement()), launcher: false);
            if (!MoveTab(tab, this, own, (own.Layout.Groups[0], DropSide.Into, 0)))
            {
                own._closeConfirmed = true;
                own.Close();
                return;
            }
        }

        own._ownTab = tab;
        own._ownWindow = true;
    }

    private async Task<(SessionView? View, SavedSession? Session)> AddTargetTabAsync(
        CommandTarget target, Action<SessionView>? added = null)
    {
        if (AddTab(focusTarget: target.Error is not null) is not { } view)
        {
            return (null, null);
        }

        if (target.Error is { } error)
        {
            view.ShowStartupError(error);
            return (view, null);
        }

        SavedSession session = target.Session ?? new SavedSession
        {
            Host = target.Target!.Value.Host,
            Port = target.Target!.Value.Port,
            User = target.Target!.Value.User,
            AskUser = target.Target!.Value.User.Length == 0, // only a link can come without one
            Auth = SavedSessionAuth.Key,
            Terminal = TerminalTypes.Default,
        };
        if (target.Session is not null)
        {
            view.OpeningSession = session.Name;
        }

        added?.Invoke(view);
        if (await view.TryPrepareAsync(session.Protocol) is { } problem)
        {
            view.Become(session);
            view.ShowStartupError(problem);
            return (view, null);
        }

        return (view, session);
    }

    /// <summary>
    /// Opens the session in its open tab, disconnected tab, own window or a new tab (PLAN.md 4.2, 7.2). With
    /// <paramref name="pending"/> (several targets), the caller connects. Without it (the drawer), the tab connects at
    /// once and replaces an ended tab in front.
    /// </summary>
    private async Task OpenSavedWhereItBelongsAsync(SavedSession session, PendingOpens? pending)
    {
        SavedOpenDecision decision = DecideSavedOpen(session);
        if (decision.Kind == SavedOpenKind.OpenTab)
        {
            ShowOpenTab(decision.Window!, decision.Tab!);
            return;
        }

        if (decision.Kind == SavedOpenKind.ReconnectTab)
        {
            MainWindow window = decision.Window!;
            SessionView tab = decision.Tab!;
            window.BringForward();
            window.SelectTab(tab);
            Task again = tab.OpenAgainAsync(session);
            if (pending is null)
            {
                await again;
            }
            else
            {
                pending.Started.Add(again);
            }

            return;
        }

        if (decision.Kind == SavedOpenKind.OwnWindow)
        {
            MainWindow target;
            if (CanTakeThisWindowForOwn())
            {
                MoveToOwnPlace(session.Name);
                target = this;
            }
            else
            {
                WindowPlacement raw = SessionWindows.Find(session.Name) ?? NewWindowPlacement();
                target = OpenWindow(WindowPlacement.OnScreens(raw), launcher: false);
                target.BringForward();
            }

            if (pending is null)
            {
                if (target.AddTab() is { } own)
                {
                    target._ownTab = own;
                    target._ownWindow = true;
                    await own.OpenSavedSessionAsync(session);
                }

                return;
            }

            (SessionView? view, SavedSession? prepared) = await target.AddTargetTabAsync(
                new CommandTarget(session, null, null),
                added =>
                {
                    target._ownTab = added;
                    target._ownWindow = true;
                });
            if (view is not null && prepared is not null)
            {
                pending.Connects.Add((view, prepared));
            }

            return;
        }

        if (pending is not null)
        {
            (SessionView? view, SavedSession? prepared) = await AddTargetTabAsync(new CommandTarget(session, null, null));
            if (view is not null && prepared is not null)
            {
                pending.Connects.Add((view, prepared));
            }

            return;
        }

        SessionView? ended = _active is SessionView { IsEnded: true } active ? active : null;
        if (AddTab() is not { } added)
        {
            return;
        }

        if (ended is not null)
        {
            PlaceAfter(added, ended);
            RemoveTab(ended);
        }

        SelectTab(added);
        await added.OpenSavedSessionAsync(session);
    }

    private void OpenInNewTab(SavedSession session) =>
        Faults.Watch(OpenInNewTabAsync(session), $"opening {session.Name}", this);

    private async Task OpenInNewTabAsync(SavedSession session)
    {
        if (AddTab() is { } view)
        {
            await view.OpenSavedSessionAsync(session);
        }
    }

    private void TabMenuFiles_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } terminal)
        {
            OpenFiles(terminal);
        }
    }

    /// <summary>Opens Files for the menu item and its key (PLAN.md 5).</summary>
    private static void OpenFiles(SessionView terminal) =>
        Faults.Watch(OpenFilesAsync(terminal), "opening the files", terminal);

    /// <summary>
    /// Opens Files on the terminal's own connection, with no second login (PLAN.md 7.1). A refusal opens no tab and
    /// shows under the terminal's pill.
    /// </summary>
    private static async Task OpenFilesAsync(SessionView terminal)
    {
        foreach (MainWindow window in AppWindows.All)
        {
            if (window.TabInfos.Select(info => info.View).OfType<FileView>().FirstOrDefault(view => view.IsFilesOf(terminal)) is { } open)
            {
                window.BringForward();
                window.SelectTab(open);
                return;
            }
        }

        if (!s_filesOpening.Add(terminal))
        {
            return;
        }

        RemoteFiles? files = null;
        FileView? view = null;
        try
        {
            string? refusal = null;
            files = await Task.Run(() => terminal.OpenFiles(out refusal));
            if (AppWindows.Holding(terminal) is not { } holder) // it may be in another window by now
            {
                // The tab was closed while Files opened: no file tab for a gone terminal.
                if (files is not null)
                {
                    await files.DisposeAsync().ConfigureAwait(true);
                }

                return;
            }

            if (files is null && FilesCommand.IsRefusal(refusal))
            {
                // Never fall back to the server's own SFTP: it shows the user's files, not root's.
                _ = holder.Ask(
                    $"{terminal.TabTitle}: {refusal}",
                    "Edit Session…",
                    () =>
                    {
                        GoTo(terminal);
                        terminal.ShowFilesCommand();
                    },
                    near: terminal);
                return;
            }

            if (files is null)
            {
                holder.AskNotice($"{terminal.TabTitle}: {refusal}", "OK", () => { }, near: terminal);
                return;
            }

            view = new FileView(terminal, files);
            holder.RegisterTab(view);
            terminal.RefreshSharedStatus();
        }
        catch (Exception) when (files is not null && (view is null || AppWindows.Holding(view) is null))
        {
            await files.DisposeAsync().ConfigureAwait(true); // no tab has it to close it
            throw;
        }
        finally
        {
            _ = s_filesOpening.Remove(terminal);
        }
    }

    private void DuplicateTab(SessionView view) =>
        Faults.Watch(DuplicateTabAsync(view), "duplicating the tab", view);

    private async Task DuplicateTabAsync(SessionView view)
    {
        if (view.IsLocal)
        {
            // A local tab's copy is another local tab, with the program as it is saved now (PLAN.md 3.15).
            if (AddTab() is { } local)
            {
                PlaceDuplicate(local, view);
                _ = await local.StartLocalTabAsync();
            }

            return;
        }

        // Same target, auth, key and terminal type. A typed password or unlocked key is reused from memory (never
        // written); RDP asks again. A connected SSH tab shares its connection.
        (SavedSession? settings, LoginReuse? reuse) = view.DuplicateSettings();
        MainWindow? target = this;
        if (view.CanShareShell)
        {
            (Session? shared, string? refusal) = await view.TryShareShellAsync();
            // The original may have moved to another window meanwhile; the copy follows it there.
            target = AppWindows.Holding(view) ?? (AppWindows.All.Contains(this) ? this : null);
            if (shared is not null)
            {
                if (target is null)
                {
                    await shared.DisposeAsync();
                    return;
                }

                SessionView? copy = null;
                try
                {
                    copy = target.AddTab();
                    if (copy is not null)
                    {
                        target.PlaceDuplicate(copy, view);
                    }
                }
                catch (Exception)
                {
                    await shared.DisposeAsync(); // no tab has it yet
                    throw;
                }

                if (copy is not null)
                {
                    await GiveShellAsync(shared, copy, view, reuse, settings);
                    return;
                }

                await shared.DisposeAsync();
            }

            if (target is null)
            {
                return;
            }

            if (settings is not null && refusal is { Length: > 0 } && refusal != "not connected" && refusal != "the connection is gone")
            {
                if (target.AddTab(focusTarget: true) is { } fallback)
                {
                    target.PlaceDuplicate(fallback, view);
                    await fallback.OpenSavedSessionAsync(settings, reuse);
                    fallback.ShowSharedFallback(refusal);
                    return;
                }
            }
        }

        if (target.AddTab(focusTarget: settings is null) is { } fresh)
        {
            target.PlaceDuplicate(fresh, view);
            if (settings is not null)
            {
                await fresh.OpenSavedSessionAsync(settings, reuse);
            }
        }
    }

    /// <summary>A Duplicate opens right after its original, in its group (PLAN.md 7).</summary>
    private void PlaceDuplicate(IAppTab copy, IAppTab original)
    {
        if (!PlaceAfter(copy, original))
        {
            return;
        }

        SelectTab(copy);
        RequestStripLayout();
        RecordTabs();
    }

    private bool PlaceAfter(IAppTab tab, IAppTab after)
    {
        if (TryGroupOf(after) is not { } group || TryGroupOf(tab) is null)
        {
            return false;
        }

        int at = group.IndexOf(after) + 1;
        if (ReferenceEquals(TryGroupOf(tab), group) && group.IndexOf(tab) < at)
        {
            at--; // a reorder names the place the tab ends up in
        }

        Layout.Move(tab, group, at);
        SyncGroups();
        return true;
    }
}
