using System.Globalization;
using System.IO;
using System.Windows;

namespace Ssh.App;

// The record of the open windows and tabs, and building them again from it.
public partial class MainWindow
{
    /// <summary>Nothing of the last run waits any more; a crash whose tabs these were is told.</summary>
    private static void Reopened()
    {
        s_toReopen = null;
        s_crashTold?.Invoke();
        s_crashTold = null;
    }

    /// <summary>The tab in front in the window used last, or in another one when that has none.</summary>
    private static IAppTab? FrontTab() =>
        AppWindows.Last?._active ?? AppWindows.All.Select(window => window._active).FirstOrDefault(tab => tab is not null);

    /// <summary>The tabs that are open now, as the record names them.</summary>
    private static IEnumerable<LastTab> OpenRecords() => AppWindows.All.SelectMany(window => window.CurrentRecord().Tabs);

    /// <summary>The crash notice's openable rule plus the local tab: a session that still exists, a typed target, or local.</summary>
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
        // Local tabs alone open the launcher, as before windows; beside a remote tab they come back too.
        recorded.Windows.Any(window => window.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: false)));

    /// <summary>
    /// Restores every recorded window (PLAN.md 7.2): window 0 into this one
    /// (startup sessions join it), each later one with at least one openable
    /// entry into an open window of its own, builds in reading order and all
    /// connects together; the window active last is brought forward at the end.
    /// </summary>
    /// <param name="front">The tab that keeps the keyboard, whatever the record says.</param>
    /// <param name="built">Done once every tab is there, before the connects.</param>
    private async Task RestoreWindowsAsync(
        LastWindowsFile recorded,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        IAppTab? front = null,
        TaskCompletionSource? built = null)
    {
        var reopened = new List<(LastTab Record, SessionView View)>();
        var starts = new Dictionary<SessionView, Task>();
        var openings = new List<Task>();
        var byRecord = new Dictionary<int, MainWindow>();
        IAppTab? inFront = front is null ? null : _active; // stays so here when the keyboard is for another window
        WindowPlacement firstBounds = WindowPlacement.FromWindow(this);
        // An unused first window in the record (no openable entry) does not take the first window.
        // Nor is a later one taken for it when it has tabs already.
        int first = Tabs.Count > 0 ? 0 : Math.Max(0, recorded.Windows.ToList().FindIndex(window => window.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true))));
        LastWindow firstRecord = recorded.Windows.Count > 0
            ? recorded.Windows[first]
            : new LastWindow(LastTabsFile.Empty, null);
        if (firstRecord.Placement is { } firstPlacement)
        {
            WindowPlacement.Put(this, WindowPlacement.OnScreens(firstPlacement));
        }

        bool firstRecordOpensNothing = !firstRecord.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true));
        static bool Records(LastWindow window, SavedSession session) => window.Tabs.Tabs.Any(tab =>
            string.Equals(tab.Session, session.Name, StringComparison.OrdinalIgnoreCase));
        List<SavedSession> unrecorded = [.. startup.Where(session => !recorded.Windows.Any(window => Records(window, session)))];
        List<SavedSession> ownStartup = [.. unrecorded.Where(session => session.OwnWindow)];
        // The ones it records itself too: the marked one gets the keyboard when the record names no tab.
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
            openedOwnWindows |= MarkOwnRestoredWindow(this, sessions);

            for (int index = first + 1; index < recorded.Windows.Count; index++)
            {
                LastWindow windowRecord = recorded.Windows[index];
                if (!windowRecord.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true)))
                {
                    continue;
                }

                WindowPlacement place = firstBounds.Beside(index);
                if (windowRecord.Placement is { } kept)
                {
                    // Those of a monitor that is gone would all open centred, one exactly over the other.
                    place = WindowPlacement.IsOnScreens(kept) ? kept : place with { Maximized = kept.Maximized };
                }

                MainWindow window = OpenWindow(WindowPlacement.OnScreens(place), launcher: false);
                RestoreShare share = new(reopened, starts) { Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Go = go.Task };
                Task opening = window.OpenRecordedTabsAsync(windowRecord.Tabs, sessions, [], share: share);
                openings.Add(opening);
                await share.Built.Task;
                if (window.Tabs.Count == 0)
                {
                    window._closeConfirmed = true;
                    window.Close();
                }
                else
                {
                    byRecord[index] = window;
                    openedOwnWindows |= MarkOwnRestoredWindow(window, sessions);
                }
            }

            for (int offset = 0; offset < ownStartup.Count; offset++)
            {
                SavedSession session = ownStartup[offset];
                int index = AppWindows.All.Count;
                MainWindow window = OpenWindow(WindowPlacement.OnScreens(SessionWindows.Find(session.Name) ?? firstBounds.Beside(index)), launcher: false);
                RestoreShare share = new(reopened, starts) { Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Go = go.Task };
                openings.Add(window.OpenRecordedTabsAsync(LastTabsFile.Empty, sessions, [session], share: share));
                await share.Built.Task;
                if (window.Tabs.Count == 0)
                {
                    window._closeConfirmed = true;
                    window.Close();
                }
                else
                {
                    openedOwnWindows |= MarkOwnRestoredWindow(window, sessions);
                }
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

            // Activate, not BringForward: its Focus() would take the keyboard from
            // the terminal a startup connect has just focused (gate 759).
            if (!ReferenceEquals(active, this) || openedOwnWindows)
            {
                _ = active.Activate();
            }
        }
        finally
        {
            StartupTrace.Mark("restore-built");
            go.TrySetResult();

            // Every restored tab exists now: recording starts here, not after
            // every connect and its questions, which may wait for good (review F026).
            // A second start's tab in the middle would keep a terminal from loading.
            Reopened();
            s_tabsRecordable = true;
            _startupBegun.TrySetResult();
            restoring.TrySetResult();
            built?.TrySetResult();
        }

        await Task.WhenAll(openings);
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

    /// <summary>Connects one prepared startup tab; a failure is reported by the tab itself.</summary>
    private static async Task StartupTabAsync(SessionView view, SavedSession session)
    {
        StartupTrace.Mark("restore-connects");
        try
        {
            await view.OpenSavedSessionAsync(session);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // The tab's own connect path reports the failure; one bad startup
            // session must not become an observed task.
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
    /// Builds the window's tabs in the record's order (PLAN.md 3.6): every
    /// recorded terminal tab where it was, a connect-at-startup session that is
    /// in the record in its recorded place and one that is not at the end of the
    /// keyboard group, then the recorded layout, then the keyboard's tab, and
    /// only then the connects, together. A layout's record (<paramref name="fromLayout"/>)
    /// adds no startup tabs and opens no launcher; the answer is how many tabs
    /// it made.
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
                // A damaged entry's place: nothing opens, and the layout's
                // later indexes stay theirs (vetting C-4).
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
        // The sessions met so far, by name: a Duplicate shares the nearest
        // earlier one's connection, and the tab has not adopted its session yet.
        // This window's entries feed the active-startup lookup; the shared list
        // spans every restored window.
        List<(string Name, SessionView View)> ownReopened = [];
        int created = Tabs.Count;
        foreach ((LastTab record, SavedSession? session) in opens)
        {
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
                            // While it is selected: a terminal made in the background never loads.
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

                if (fromLayout && record.Session.Length > 0)
                {
                    tabsByIndex.Add(null); // a layout keeps today's "no tab" for a saved session's lone Duplicate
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

        // The recorded keyboard tab, else the marked startup session's, else the
        // last one: it has the keyboard, and a tab on its left that is asking
        // waits until it is shown (PLAN.md 3.6).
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

        // The recorded groups, when the record's tabs are the whole window (a
        // command line's tabs opened first keep the one strip they are in; a
        // layout closes what was open first). Every tab of this start is placed,
        // those the record never named at the end of the keyboard's group.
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
        // The tabs on the screen first: at one server only eight log in at a time, and one more on the screen (PLAN.md 3.6).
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

        // A duplicate comes after its own original is connected, and shares the
        // connection when it allows it (PLAN.md 3.6). It waits for that tab
        // only: another tab still asking must not hold it (2026-12-11).
        List<Task> copies = [.. duplicates.Select(pair => FillAfterAsync(pair.Copy, pair.Original, starts.GetValueOrDefault(pair.Original)))];
        await Task.WhenAll(ownStarts.Concat(copies));

        return Tabs.Count - created;
    }

    /// <summary>A recorded Duplicate, once its own original's connect (<paramref name="start"/>) is done.</summary>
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

    /// <summary>Writes the window's tabs, left to right, for the next start (PLAN.md 3.6).</summary>
    private void RecordTabs() => RecordAll();

    /// <summary>
    /// The app's tabs.json write (PLAN.md 7.2): every registered window except
    /// <paramref name="closing"/>, in open order, with its placement and the
    /// index of the window activated last among them. Gated on the first
    /// window's start having turned recording on.
    /// </summary>
    internal static void RecordAll(bool force = false, MainWindow? closing = null)
    {
        if (AppWindows.Quitting && !force)
        {
            return;
        }

        List<MainWindow> included = [.. AppWindows.All.Where(window => !ReferenceEquals(window, closing))];

        // The start waits for the crash notice, or went with it unanswered: a tab is recorded, before what the last run left; an empty window is not.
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

        LastTabs.WriteLater(new LastWindowsFile(windows, active));
    }

    /// <summary>
    /// The window's tabs as the restart record would hold them now, whether or
    /// not recording is on: what a saved layout is (design 2026-12-11).
    /// </summary>
    private LastTabsFile CurrentRecord()
    {
        // The layout names tabs by their place in the record, so only a tab
        // that is recorded has one: a file tab, or a form with nothing typed,
        // is left out, and a leaf left with nothing is dropped on reading.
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

        static LastTab? RecordOf(SessionView view)
        {
            string name = view.RecordSessionName;
            if (name.Length > 0)
            {
                return LastTab.OfSession(name);
            }

            // A Duplicate's second shell is recorded, marked, right where it
            // sits: it comes back sharing its original's connection.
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
    }

    /// <summary>The app's window.json write: the first window's placement and the app-wide flags (PLAN.md 7.2).</summary>
    private static void SaveWindowFile(MainWindow first)
    {
        try
        {
            WindowPlacement.Change(current =>
            {
                WindowPlacement place = first.OnSessionPlace
                    ? current ?? WindowPlacement.Centered(SystemParameters.WorkArea)
                    : first.NormalPlacement;

                // All else the file holds stays: another build's window may have written it meanwhile.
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
            // A window position is a convenience; closing must not fail on it.
            // The key trace says why, for a test that missed the save (nightly 703).
            if (FocusTracePath is not null)
            {
                AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} window-save-failed {ex.GetType().Name}: {ex.Message}"));
            }
        }
    }
}
