using System.Globalization;
using System.IO;
using System.Windows;

namespace Ssh.App;

// The record of the open windows and tabs, and building them again from it.
public partial class MainWindow
{
    /// <summary>Nothing of the last run waits any more. If these were a crashed run's tabs, the crash now counts as told.</summary>
    private static void Reopened()
    {
        s_toReopen = null;
        s_crashTold?.Invoke();
        s_crashTold = null;
    }

    /// <summary>The front tab of the window used last, or of another window when that one has none.</summary>
    private static IAppTab? FrontTab() =>
        AppWindows.Last?._active ?? AppWindows.All.Select(window => window._active).FirstOrDefault(tab => tab is not null);

    /// <summary>All open tabs, as the record names them.</summary>
    private static IEnumerable<LastTab> OpenRecords() => AppWindows.All.SelectMany(window => window.CurrentRecord().Tabs);

    /// <summary>
    /// A session that still exists or a typed target, as for the crash notice; with <paramref name="includeLocal"/>, a
    /// local tab too.
    /// </summary>
    internal static bool IsOpenable(LastTab tab, IReadOnlyList<SavedSession> sessions, bool includeLocal)
    {
        if (includeLocal &&
            string.Equals(tab.Protocol, "local", StringComparison.OrdinalIgnoreCase) &&
            tab.Session.Length == 0 &&
            tab.Target.Length == 0)
        {
            return true;
        }

        return tab.Session.Length > 0
            ? sessions.Any(session => string.Equals(session.Name, tab.Session, StringComparison.OrdinalIgnoreCase))
            : tab.Target.Length > 0;
    }

    private static bool AnyOpenable(LastWindowsFile recorded, IReadOnlyList<SavedSession> sessions) =>
        // Local tabs alone open the launcher; beside a remote tab they come back too.
        recorded.Windows.Any(window => window.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: false)));

    /// <summary>
    /// Restores every window (PLAN.md 7.2): the first into this one, joined by startup sessions, each later one with an
    /// openable entry into its own. All are built in order, then connect together; the one active last comes forward.
    /// </summary>
    /// <param name="front">The tab that keeps the keyboard, whatever the record says.</param>
    /// <param name="built">Done once every tab is there, before the connects.</param>
    /// <param name="offered">The user asked for last time's tabs in a running app: this window stays where and what it is.</param>
    private async Task RestoreWindowsAsync(
        LastWindowsFile recorded,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        IAppTab? front = null,
        TaskCompletionSource? built = null,
        bool offered = false,
        bool layout = false)
    {
        List<(LastTab Record, SessionView View)> reopened = offered ? OpenOriginals() : [];
        var starts = new Dictionary<SessionView, Task>();
        var openings = new List<Task>();
        var byRecord = new Dictionary<int, MainWindow>();
        IAppTab? inFront = front is null ? null : _active; // it stays in front here if the keyboard goes elsewhere
        WindowPlacement firstBounds = WindowPlacement.FromWindow(this);
        // A recorded window with nothing to open does not take this one; nor is a later one taken when this window has
        // tabs.
        int first = Tabs.Count > 0 && !offered ? 0 : Math.Max(0, recorded.Windows.ToList().FindIndex(window => window.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true))));
        LastWindow firstRecord = recorded.Windows.Count > 0
            ? recorded.Windows[first]
            : new LastWindow(LastTabsFile.Empty, null);
        SavedSession? firstOwn = layout ? OnlyOwnSession(firstRecord) : null;
        if (layout && firstOwn is not null)
        {
            if (!OnSessionPlace && AppWindows.All.Count(window => !window.OnSessionPlace) == 1)
            {
                SaveWindowFile(this);
            }

            if ((firstRecord.Placement ?? SessionWindows.Find(firstOwn.Name)) is { } firstPlace)
            {
                WindowPlacement.Put(this, WindowPlacement.OnScreens(firstPlace));
            }
        }
        else if (!offered && firstRecord.Placement is { } firstPlacement)
        {
            WindowPlacement.Put(this, WindowPlacement.OnScreens(firstPlacement));
        }

        bool firstRecordOpensNothing = !firstRecord.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true));
        static bool Records(LastWindow window, SavedSession session) => window.Tabs.Tabs.Any(tab =>
            string.Equals(tab.Session, session.Name, StringComparison.OrdinalIgnoreCase));

        SavedSession? OnlyOwnSession(LastWindow window)
        {
            LastTab? only = null;
            foreach (LastTab tab in window.Tabs.Tabs)
            {
                if (!IsOpenable(tab, sessions, includeLocal: true))
                {
                    continue;
                }

                if (only is not null)
                {
                    return null;
                }

                only = tab;
            }

            if (only is null || only.Session.Length == 0)
            {
                return null;
            }

            return sessions.FirstOrDefault(session => session.OwnWindow && string.Equals(session.Name, only.Session, StringComparison.OrdinalIgnoreCase));
        }

        List<SavedSession> unrecorded = [.. startup.Where(session => !recorded.Windows.Any(window => Records(window, session)))];
        List<SavedSession> ownStartup = [.. unrecorded.Where(session => session.OwnWindow)];
        // Includes those the record names: the marked one gets the keyboard when the record names no tab.
        List<SavedSession> startupForFirst = [.. startup.Where(session =>
            Records(firstRecord, session) || (!session.OwnWindow && unrecorded.Contains(session)))];
        if (firstRecordOpensNothing && startupForFirst.Count == 0 && ownStartup.Count > 0 && Tabs.Count == 0)
        {
            SavedSession own = ownStartup[0];
            startupForFirst.Add(own);
            ownStartup.RemoveAt(0);
            if (SessionWindows.Find(own.Name) is { } ownPlace)
            {
                SaveWindowFile(this);
                WindowPlacement.Put(this, WindowPlacement.OnScreens(ownPlace));
            }
        }

        bool openedOwnWindows = false;
        // Every window's connects wait until the last window is built (PLAN.md 7.2).
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s_restoring = restoring.Task;
        Closed += (_, _) => restoring.TrySetResult(); // nobody waits for the rest of a closed window
        try
        {
            RestoreShare firstShare = new(reopened, starts) { Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Go = go.Task };
            openings.Add(OpenRecordedTabsAsync(firstRecord.Tabs, sessions, startupForFirst, share: firstShare));
            byRecord[first] = this;
            await firstShare.Built.Task;
            openedOwnWindows |= !offered && MarkOwnRestoredWindow(this, sessions);

            for (int index = first + 1; index < recorded.Windows.Count; index++)
            {
                LastWindow windowRecord = recorded.Windows[index];
                if (!windowRecord.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true)))
                {
                    continue;
                }

                WindowPlacement place = layout && windowRecord.Placement is null &&
                    OnlyOwnSession(windowRecord) is { } laterOwn &&
                    SessionWindows.Find(laterOwn.Name) is { } ownPlace
                    ? ownPlace
                    : firstBounds.Beside(index);
                if (windowRecord.Placement is { } kept)
                {
                    // Windows of a gone monitor would all open centred, one on another.
                    place = WindowPlacement.IsOnScreens(kept) ? kept : place with { Maximized = kept.Maximized };
                }

                RestoreShare share = new(reopened, starts) { Go = go.Task };
                (MainWindow? window, Task opening) = await OpenRecordedWindowAsync(windowRecord.Tabs, place, sessions, [], share);
                openings.Add(opening);
                if (window is not null)
                {
                    byRecord[index] = window;
                    openedOwnWindows |= window._ownWindow;
                }
            }

            for (int offset = 0; offset < ownStartup.Count; offset++)
            {
                SavedSession session = ownStartup[offset];
                int index = AppWindows.All.Count;
                RestoreShare share = new(reopened, starts) { Go = go.Task };
                (MainWindow? window, Task opening) = await OpenRecordedWindowAsync(
                    LastTabsFile.Empty, SessionWindows.Find(session.Name) ?? firstBounds.Beside(index), sessions, [session], share);
                openings.Add(opening);
                openedOwnWindows |= window?._ownWindow == true;
            }

            MainWindow active = this;
            if (recorded.Windows.Count > 0 && byRecord.TryGetValue(recorded.Active, out MainWindow? recordedActive))
            {
                active = recordedActive;
            }
            else if (SavedSessionStore.ActiveStartup(startup) is { } activeStartup &&
                AppWindows.All.FirstOrDefault(window => window.Tabs.OfType<SessionView>().Any(tab =>
                    string.Equals(SessionNameOf(tab), activeStartup.Name, StringComparison.OrdinalIgnoreCase))) is { } startupWindow)
            {
                active = startupWindow;
            }

            if (inFront is not null && Tabs.Contains(inFront))
            {
                SelectTab(inFront);
            }

            if (front is not null && AppWindows.Holding(front) is { } holder)
            {
                holder.SelectTab(front);
                active = holder;
            }

            // Not BringForward: its Focus() would take the keyboard from the terminal a startup connect just focused.
            if (layout || !ReferenceEquals(active, this) || openedOwnWindows)
            {
                _ = active.Activate();
            }
        }
        finally
        {
            StartupTrace.Mark("restore-built");
            go.TrySetResult();

            // Recording starts now, not after the connects and their questions, which may wait for good. A second
            // start's tab in the middle would keep a terminal from loading.
            if (!layout)
            {
                Reopened();
                s_tabsRecordable = true;
                _startupBegun.TrySetResult();
            }

            restoring.TrySetResult();
            built?.TrySetResult();
        }

        await Task.WhenAll(openings);
    }

    /// <summary>
    /// Opens a recorded window and builds its tabs. No window when none of them could open. The task ends with the
    /// tabs' connects.
    /// </summary>
    private static async Task<(MainWindow? Window, Task Opening)> OpenRecordedWindowAsync(
        LastTabsFile tabs,
        WindowPlacement place,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        RestoreShare share)
    {
        MainWindow window = OpenWindow(WindowPlacement.OnScreens(place), launcher: false);
        share.Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task opening = window.OpenRecordedTabsAsync(tabs, sessions, startup, share: share);
        await share.Built.Task;
        if (window.Tabs.Count == 0)
        {
            window._closeConfirmed = true;
            window.Close();
            return (null, opening);
        }

        _ = MarkOwnRestoredWindow(window, sessions);
        return (window, opening);
    }

    private static bool MarkOwnRestoredWindow(MainWindow window, IReadOnlyList<SavedSession> sessions)
    {
        if (window.Tabs.Count != 1 || window.Tabs[0] is not SessionView tab)
        {
            return false;
        }

        string name = SessionNameOf(tab);
        if (name.Length == 0 || !sessions.Any(session =>
            session.OwnWindow && string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        window._ownTab = tab;
        window._ownWindow = true;
        return true;
    }

    /// <summary>Connects one prepared startup tab.</summary>
    private static async Task StartupTabAsync(SessionView view, SavedSession session)
    {
        StartupTrace.Mark("restore-connects");
        try
        {
            await view.OpenSavedSessionAsync(session);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // The tab's own connect path reports the failure. One bad session must not fail the whole restore.
        }
    }

    /// <summary>The connection starts and duplicate waits shared across the windows of one restore (PLAN.md 7.2).</summary>
    internal sealed class RestoreShare
    {
        public RestoreShare(
            List<(LastTab Record, SessionView View)>? reopened = null,
            Dictionary<SessionView, Task>? starts = null)
        {
            Reopened = reopened ?? [];
            Starts = starts ?? [];
        }

        public List<(LastTab Record, SessionView View)> Reopened { get; }

        public Dictionary<SessionView, Task> Starts { get; }

        public TaskCompletionSource? Built { get; set; }

        /// <summary>Done once every window of the restore is built: only then do the connects start.</summary>
        public Task Go { get; init; } = Task.CompletedTask;
    }

    /// <summary>
    /// Builds the tabs in the record's order, then its layout, then the keyboard's tab, then connects together (PLAN.md
    /// 3.6). An unrecorded connect-at-startup session goes at the end of the keyboard group. A layout's record
    /// (<paramref name="fromLayout"/>) adds no startup tabs and opens no launcher. Returns how many tabs it made.
    /// </summary>
    private async Task<int> OpenRecordedTabsAsync(
        LastTabsFile recorded,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        bool fromLayout = false,
        RestoreShare? share = null)
    {
        share ??= new RestoreShare();
        try
        {
            return await OpenRecordedTabsCoreAsync(recorded, sessions, startup, fromLayout, share);
        }
        finally
        {
            _ = share.Built?.TrySetResult();
        }
    }

    private async Task<int> OpenRecordedTabsCoreAsync(
        LastTabsFile recorded,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        bool fromLayout,
        RestoreShare share)
    {
        int build = _tabsBuild;
        List<(LastTab Record, SavedSession? Session)> opens = [];
        foreach (LastTab record in recorded.Tabs)
        {
            if (record.Session.Length == 0 && record.Target.Length == 0)
            {
                // A damaged entry keeps its place, so the layout's later indexes still match.
                opens.Add((record, null));
                continue;
            }

            SavedSession? session = record.Session.Length > 0
                ? sessions.FirstOrDefault(item => string.Equals(item.Name, record.Session, StringComparison.OrdinalIgnoreCase))
                : null;
            opens.Add((record, session));
        }

        // A connect-at-startup session that is not in the record joins at the end.
        if (!fromLayout)
        {
            foreach (SavedSession session in startup)
            {
                if (!opens.Exists(open => string.Equals(open.Record.Session, session.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    opens.Add((LastTab.OfSession(session.Name), session));
                }
            }
        }

        var pending = new List<(SessionView View, SavedSession Session)>();
        var locals = new List<SessionView>();
        var tabsByIndex = new List<IAppTab?>();
        var duplicates = new List<(SessionView Copy, SessionView Original)>();
        // By name, as tabs have not adopted their sessions yet. A Duplicate looks for the nearest earlier one in the
        // shared list, across all windows; this window's list finds the active startup session.
        List<(string Name, SessionView View)> ownReopened = [];
        int created = Tabs.Count;
        for (int index = 0; index < opens.Count; index++)
        {
            (LastTab record, SavedSession? session) = opens[index];
            if (build != _tabsBuild)
            {
                return 0;
            }

            if (record.Session.Length == 0 && string.Equals(record.Protocol, "local", StringComparison.Ordinal))
            {
                // A local tab comes back started: there is nothing to ask (PLAN.md 3.15).
                if (AddTab() is { } localView)
                {
                    localView.MakeLocal();
                    tabsByIndex.Add(localView);
                    try
                    {
                        await localView.PrepareTerminalAsync();
                        locals.Add(localView);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
                    {
                        localView.ShowStartupError($"terminal could not start: {ex.Message}");
                    }
                }
                else
                {
                    tabsByIndex.Add(null);
                }

                continue;
            }

            if (record.Session.Length == 0 && record.Target.Length == 0)
            {
                tabsByIndex.Add(null);
                continue;
            }

            if (record.Duplicate)
            {
                // A duplicate reopens after its original, once that tab is connected.
                SessionView? original = null;
                for (int i = share.Reopened.Count - 1; i >= 0; i--)
                {
                    if (share.Reopened[i].Record.NamesSame(record))
                    {
                        original = share.Reopened[i].View;
                        break;
                    }
                }

                if (original is not null)
                {
                    if (AddTab() is { } copy)
                    {
                        copy.WaitsAs = record;
                        tabsByIndex.Add(copy);
                        duplicates.Add((copy, original));
                        try
                        {
                            // A terminal made in the background never loads, so prepare it while selected.
                            await copy.PrepareAsync(session?.Protocol ?? (record.Protocol == "rdp" ? SessionProtocol.Rdp : SessionProtocol.Ssh));
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
                        {
                            // It is tried once more when the original is connected, and says so then.
                        }
                    }
                    else
                    {
                        tabsByIndex.Add(null);
                    }

                    continue;
                }

                // With its original on its right, the two change places.
                int later = opens.FindIndex(index + 1, open => !open.Record.Duplicate && open.Record.NamesSame(record));
                if (later >= 0)
                {
                    opens[later] = (opens[later].Record with { Duplicate = true }, opens[later].Session);
                }
                else if (fromLayout && record.Session.Length > 0)
                {
                    tabsByIndex.Add(null); // in a layout, a saved session's lone Duplicate gets no tab
                    continue;
                }

                // Any other lone Duplicate opens as a plain tab below.
            }

            if ((record.Session.Length > 0 && session is null) || AddTab() is not { } view)
            {
                tabsByIndex.Add(null); // a session that no longer exists leaves its place empty
                continue;
            }

            tabsByIndex.Add(view);
            SavedSession opening;
            if (session is not null)
            {
                opening = session;
                view.OpeningSession = record.Session;
                ownReopened.Add((record.Session, view));
                share.Reopened.Add((record, view));
            }
            else if (record.ToSession(sessions, out string refusal) is { } typed)
            {
                // A typed target connects as it was.
                opening = typed;
                share.Reopened.Add((record, view));
            }
            else
            {
                view.ShowStartupError($"cannot reopen {record.Target}: {refusal}");
                continue;
            }

            try
            {
                await view.PrepareAsync(opening.Protocol);
                pending.Add((view, opening));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
            {
                view.ShowStartupError($"terminal could not start: {ex.Message}");
            }
        }

        if (build != _tabsBuild)
        {
            return 0; // the tabs here now are the other layout's
        }

        if (tabsByIndex.Count == 0 && Tabs.Count == created)
        {
            if (!fromLayout && Tabs.Count == 0)
            {
                OpenLauncherOrDialog();
            }

            _ = share.Built?.TrySetResult();
            return Tabs.Count - created;
        }

        // A tab that closed while the start awaited a terminal is not placed.
        for (int i = 0; i < tabsByIndex.Count; i++)
        {
            if (tabsByIndex[i] is { } tab && !Tabs.Contains(tab))
            {
                tabsByIndex[i] = null;
            }
        }

        // The keyboard goes to the recorded tab, else the marked startup session's, else the last one. An asking tab on
        // its left waits until it is shown (PLAN.md 3.6).
        IAppTab? keyboard = recorded.Keyboard is int at && at >= 0 && at < tabsByIndex.Count ? tabsByIndex[at] : null;
        if (keyboard is null && !fromLayout && SavedSessionStore.ActiveStartup(startup) is { } activeStartup)
        {
            foreach ((string name, SessionView view) in ownReopened)
            {
                if (string.Equals(name, activeStartup.Name, StringComparison.OrdinalIgnoreCase))
                {
                    keyboard = view;
                    break;
                }
            }
        }

        // The recorded groups apply only when the record's tabs are the whole window: a command line's earlier tabs
        // keep their one strip, and a layout closes what was open. Every tab is placed, unrecorded ones at the end of
        // the keyboard's group.
        if (recorded.Layout is not null && created == 0)
        {
            Layout = TabLayout<IAppTab>.FromRecord(recorded.Layout, tabsByIndex);
            Layout.Reconcile([.. Tabs], keyboard);
            SyncGroups();
        }

        if (Tabs.Count > 0)
        {
            SelectTab(keyboard ?? Tabs[^1]);
        }

        _ = share.Built?.TrySetResult();
        await share.Go;
        Dictionary<SessionView, Task> starts = share.Starts;
        var ownStarts = new List<Task>();
        // A tab closed while the other windows were built does not connect; one moved to another window does.
        // On-screen tabs first: at one server only eight log in at a time, plus one on screen (PLAN.md 3.6).
        foreach ((SessionView view, SavedSession session) in pending.Where(pair => AppWindows.Holding(pair.View) is not null).OrderByDescending(pair => pair.View.IsShown))
        {
            Task start = StartupTabAsync(view, session);
            starts[view] = start;
            ownStarts.Add(start);
        }

        foreach (SessionView view in locals.Where(view => AppWindows.Holding(view) is not null))
        {
            Task start = view.StartLocalTabAsync();
            starts[view] = start;
            ownStarts.Add(start);
        }

        // A duplicate waits for its own original only, to share its connection (PLAN.md 3.6); another tab still asking
        // must not hold it.
        List<Task> copies = [.. duplicates.Select(pair => FillAfterAsync(pair.Copy, pair.Original, starts.GetValueOrDefault(pair.Original)))];
        await Task.WhenAll(ownStarts.Concat(copies));

        return Tabs.Count - created;
    }

    /// <summary>Fills the Duplicate once the original's connect (<paramref name="start"/>) is done.</summary>
    private static async Task FillAfterAsync(SessionView copy, SessionView original, Task? start)
    {
        if (start is not null)
        {
            await start;
        }

        if (copy.HasConnected || copy.IsConnecting || copy.IsFormShown || copy.RecordTyped is not null || copy.RecordSessionName.Length > 0)
        {
            return; // the user did not wait: this tab is theirs, connected or with what they typed
        }

        try
        {
            await FillDuplicateAsync(copy, original);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // One tab that cannot open must not end the start of the others.
            copy.ShowSharedFailure(ex.Message);
        }
    }

    /// <summary>Writes the tabs of all windows for the next start (PLAN.md 3.6).</summary>
    private void RecordTabs() => RecordAll();

    /// <summary>
    /// Writes tabs.json (PLAN.md 7.2): all windows but <paramref name="closing"/>, in open order, with placements and
    /// the one activated last. Nothing until the first window's start has turned recording on.
    /// </summary>
    /// <param name="atEnd">The app ends and its next start is a usual one: tabs that were offered and not used stay on record.</param>
    internal static void RecordAll(bool force = false, MainWindow? closing = null, bool atEnd = false)
    {
        if (AppWindows.Quitting && !force)
        {
            return;
        }

        List<MainWindow> included = [.. AppWindows.All.Where(window => !ReferenceEquals(window, closing))];

        // The start waits for the crash notice, or went with it: a tab is recorded before what the last run left; an
        // empty window is not.
        s_tabsRecordable |= (s_startGone || s_startHeld) && included.Any(window => window.Tabs.Count > 0);
        if (!s_tabsRecordable)
        {
            return;
        }

        if (included.Count == 0)
        {
            return;
        }

        MainWindow? last = AppWindows.LastAmong(included);
        int active = last is null ? 0 : Math.Max(0, included.IndexOf(last));
        List<LastWindow> windows = [.. included.Select(window => new LastWindow(window.CurrentRecord(), window.NormalPlacement))];
        if (s_toReopen is { } left)
        {
            if (windows.TrueForAll(window => window.Tabs.Tabs.Count == 0))
            {
                (windows, active) = ([.. left.Windows], left.Active);
            }
            else
            {
                windows.AddRange(left.Without(windows.SelectMany(window => window.Tabs.Tabs)).Windows
                    .Where(window => window.Tabs.Tabs.Any(tab => tab != LastTab.Missing)));
            }
        }

        if (atEnd && s_lastTime is { Windows.Count: > 0 } unused && !AppSettings.Current.ReopenTabs && windows.TrueForAll(window => window.Tabs.Tabs.Count == 0))
        {
            (windows, active) = ([.. unused.Windows], unused.Active);
        }

        LastTabs.WriteLater(new LastWindowsFile(windows, active));
        OfferLastTime();
    }

    /// <summary>What the restart record would hold now, whether or not recording is on. A saved layout is this.</summary>
    private LastTabsFile CurrentRecord()
    {
        // The layout names tabs by place in the record. A file tab or an empty form is left out, and an empty leaf is
        // dropped on reading.
        List<LastTab> records = [];
        Dictionary<IAppTab, int> recorded = [];
        foreach (TabGroup<IAppTab> group in Layout.Groups)
        {
            foreach (IAppTab tab in group.Tabs)
            {
                if (tab is SessionView view && RecordOf(view) is { } record)
                {
                    recorded[tab] = records.Count;
                    records.Add(record);
                }
            }
        }

        int? keyboard = _active is not null && recorded.TryGetValue(_active, out int at) ? at : null;
        return new LastTabsFile(
            records,
            Layout.ToRecord(tab => recorded.TryGetValue(tab, out int index) ? index : -1),
            keyboard);
    }

    /// <summary>Null for a tab with nothing to record, such as an empty form.</summary>
    private static LastTab? RecordOf(SessionView view)
    {
        string name = view.RecordSessionName;
        if (name.Length > 0)
        {
            return LastTab.OfSession(name);
        }

        // A Duplicate's second shell is marked, to share its original's connection again.
        if (view.IsSharedShell && view.LinkedSessionName is { Length: > 0 } shared)
        {
            return LastTab.OfSession(shared) with { Duplicate = true };
        }

        if (view.RecordLocal)
        {
            return LastTab.OfLocal();
        }

        return view.RecordTyped ?? (view.IsConnected ? null : view.WaitsAs);
    }

    /// <summary>Saves the first window's placement and the app-wide flags (PLAN.md 7.2).</summary>
    private static void SaveWindowFile(MainWindow first)
    {
        try
        {
            WindowPlacement.Change(current =>
            {
                WindowPlacement place = first.OnSessionPlace
                    ? current ?? WindowPlacement.Centered(SystemParameters.WorkArea)
                    : first.NormalPlacement;

                // The rest is kept: another build's window may have written it.
                return ((current ?? place) with
                {
                    Left = place.Left,
                    Top = place.Top,
                    Width = place.Width,
                    Height = place.Height,
                    Maximized = place.Maximized,
                    RdpClipboardNoticed = _rdpClipboardNoticed || current?.RdpClipboardNoticed == true,
                }).WithCrashTold(_crashNoticed);
            });
            if (FocusTracePath is not null)
            {
                AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} window-saved {WindowPlacement.FilePath}"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Closing must not fail on a window position. The trace says why, for a test that missed the save.
            if (FocusTracePath is not null)
            {
                AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} window-save-failed {ex.GetType().Name}: {ex.Message}"));
            }
        }
    }
}
