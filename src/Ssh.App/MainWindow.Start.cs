using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

// The start: the startup tabs, the notices then, what the command line or a second start asks for, and ssh:// links.
public partial class MainWindow
{
    /// <summary>The start's notice offered the last tabs: only its answer brings them back.</summary>
    private bool _askedToReopen;

    /// <summary>The saved sessions could not be read: the start goes on once any window's drawer can.</summary>
    private static bool s_startWaitsForSessions;

    /// <summary>The start was asked for something of its own: no startup sessions (PLAN.md 7.2).</summary>
    private static bool s_skipsStartup;

    /// <summary>Cancel on the crash notice: no startup sessions either.</summary>
    private static bool s_opensNothing;

    /// <summary>
    /// Opens and connects the "connect at startup" sessions, in folder and name order. A tab that needs the user asks
    /// in place and the next one carries on (PLAN.md 3.6). Without any, one new tab opens.
    /// </summary>
    private async Task OpenStartupTabsAsync()
    {
        try
        {
            await OpenStartupTabsCoreAsync();
        }
        finally
        {
            // Recording turns on even after an exception, so a window without startup tabs writes tabs.json.
            s_tabsRecordable = true;
            _startupBegun.TrySetResult();
            RecordTabs();
        }
    }

    /// <summary>Started for a named session, a new connection, the drawer or a link: the startup sessions stay closed.</summary>
    private bool OpensSomethingElse =>
        _commandTargets.Count > 0 || StartupCommand is { NewConnection: true } or { OpenDrawer: true } or { Link: not null };

    private async Task OpenStartupTabsCoreAsync()
    {
        LastWindowsFile recorded = _reopenAfterCrash ??
            (AppSettings.Current.ReopenTabs && !_askedToReopen ? s_toReopen ?? LastTabs.ReadAll() : LastWindowsFile.Empty);
        if (_reopenAfterCrash is null && !_askedToReopen && !AppSettings.Current.ReopenTabs)
        {
            s_lastTime ??= LastTabs.ReadAll(); // before the first tab is written into it
        }

        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        bool waits = loaded.Error is not null && recorded.NamesSessions;
        s_toReopen = waits || AnyOpenable(recorded, loaded.Sessions) ? recorded : null;
        s_startWaitsForSessions = loaded.Error is not null;
        s_skipsStartup = OpensSomethingElse;
        if (s_skipsStartup)
        {
            await WaitForNoticesAsync();
            await s_restoring;

            // A notice may have stood for hours, so read the sessions again.
            loaded = SavedSessionStore.Shared.Read();
            s_startWaitsForSessions = loaded.Error is not null;
            waits = s_startWaitsForSessions && s_toReopen is { NamesSessions: true };
            if (!waits && !(s_toReopen is { } last && AnyOpenable(last, loaded.Sessions)))
            {
                Reopened();
            }

            _reopenAfterCrash = waits ? null : s_toReopen;
            bool connects = false;
            Task restored = Task.CompletedTask;
            if (_commandTargets.Count > 0)
            {
                await OpenCommandTargetsAsync(RestoreBesideAsync);
                if (s_startWaitsForSessions && !connects)
                {
                    OpenLauncherOrDialog(); // a session's name means nothing now: this says why
                }
            }
            else
            {
                await RestoreBesideAsync([]);
                if (StartupCommand is { Link: { } link })
                {
                    AskAboutLink(link);
                }
                else if (StartupCommand is { NewConnection: true })
                {
                    OpenNewConnection(null);
                }
                else
                {
                    OpenLauncherOrDialog();
                }
            }

            await restored;
            return;

            // Restores the last tabs up to where they connect; the user's request keeps the keyboard.
            async Task RestoreBesideAsync(IReadOnlyList<LastTab> asked)
            {
                connects = asked.Count > 0;
                if (_reopenAfterCrash is { } left)
                {
                    var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    restored = RestoreWindowsAsync(left.Without(OpenRecords().Concat(asked)), loaded.Sessions, [], front: FrontTab(), built: built);
                    _ = await Task.WhenAny(restored, built.Task);
                }
            }
        }

        List<SavedSession> startup = s_opensNothing ? [] : [.. SavedSessionStore.InStartupOrder(loaded.Sessions)];
        if (waits || (startup.Count == 0 && s_toReopen is null))
        {
            await WaitForNoticesAsync();
            await GoOnWithStartAsync(); // a notice may have stood for hours: perhaps they can be read by now
            if (Tabs.Count == 0)
            {
                OpenLauncherOrDialog();
            }

            return;
        }

        await s_restoring; // something closed while a notice was up may be coming back
        await RestoreWindowsAsync(recorded, loaded.Sessions, startup);
        if (s_startWaitsForSessions && Tabs.Count > 0)
        {
            OpenLauncherOrDialog(); // the typed targets are back; this says why the rest is not
        }
    }

    /// <summary>Opens what a start could not while the sessions were unreadable.</summary>
    private async Task GoOnWithStartAsync()
    {
        await s_restoring; // a tab that does not connect yet has no name in the record, and would come twice
        if (!s_startWaitsForSessions)
        {
            return;
        }

        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        if (loaded.Error is not null)
        {
            return; // unreadable again; the last tabs stay in the record
        }

        s_startWaitsForSessions = false;
        List<SavedSession> startup = s_skipsStartup || s_opensNothing ? [] : [.. SavedSessionStore.InStartupOrder(loaded.Sessions)];
        LastWindowsFile recorded = (s_toReopen ?? LastWindowsFile.Empty).Without(OpenRecords());
        if (startup.Count > 0 || AnyOpenable(recorded, loaded.Sessions))
        {
            bool drawer = _drawer.IsOpen;
            bool underPlus = _drawerPlacement != DrawerPlacement.Window;
            var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = await Task.WhenAny(RestoreWindowsAsync(recorded, loaded.Sessions, startup, front: FrontTab(), built: built), built.Task);
            if (drawer && IsEnabled && ReferenceEquals(AppWindows.Last, this))
            {
                ReopenDrawer(reload: false, underPlus); // the tabs closed the drawer the user was in
            }
        }
        else
        {
            Reopened();
            RecordTabs();
        }
    }

    /// <summary>One tab per command-line target, in order; startup sessions are skipped.</summary>
    /// <param name="beforeConnects">Builds what else must exist before any connects; gets those that will.</param>
    private async Task OpenCommandTargetsAsync(Func<IReadOnlyList<LastTab>, Task> beforeConnects)
    {
        IReadOnlyList<CommandTarget> targets = _commandTargets;
        if (_reopenAfterCrash is { } crash)
        {
            IReadOnlyList<SavedSession> sessions = SavedSessionStore.Shared.Read().Sessions;
            var remaining = new List<CommandTarget>();
            foreach (CommandTarget target in targets)
            {
                if (target.Session is { OwnWindow: true } own)
                {
                    int active = crash.Windows.ToList().FindIndex(window => window.Tabs.Tabs.Any(tab =>
                        IsOpenable(tab, sessions, includeLocal: false) &&
                        string.Equals(tab.Session, own.Name, StringComparison.OrdinalIgnoreCase)));
                    if (active >= 0)
                    {
                        crash = crash with { Active = active };
                        continue;
                    }
                }

                remaining.Add(target);
            }

            _reopenAfterCrash = crash;
            targets = remaining;
        }

        await OpenTargetsAsync(targets, beforeConnects);
    }

    /// <summary>Opens here what a second start handed over (PLAN.md 7).</summary>
    internal void Handoff(IReadOnlyList<string> args)
    {
        try
        {
            Task first = _startupBegun.Task.IsCompleted ? s_restoring : _startupBegun.Task;
            if (!first.IsCompleted)
            {
                // The window is drawn before its own tabs are made, and a second start's come after them.
                _ = first.ContinueWith(
                    _ => Dispatcher.BeginInvoke(() => AppWindows.Last?.Handoff(args)), // this window may have closed meanwhile
                    TaskScheduler.Default);
                return;
            }

            if (FocusTracePath is not null)
            {
                AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} handoff window={AppWindows.NumberOf(this)} of {AppWindows.All.Count}"));
            }

            ParsedCommandLine command = CommandLine.Parse(args, FindSavedSession);
            if (command.Link is { } link)
            {
                if (LinkAskedIn is { } asking)
                {
                    // The new link is dropped and the waiting card shown; a window in front keeps the keyboard.
                    if (asking.WindowState == WindowState.Minimized || !AppWindows.IsOf(asking, GetForegroundWindow()))
                    {
                        asking.BringForward();
                    }
                }
                else
                {
                    BringForward();
                    AskAboutLink(link);
                }

                return;
            }

            if (command.Targets.Count == 0 || TargetsOpenInThisWindow(command.Targets))
            {
                BringForward();
            }

            if (command.NewConnection)
            {
                // An open dialog comes forward instead: another modal must not be stacked on it.
                if (!CanOpenDialog())
                {
                    BringForwardConnectionForm();
                    return;
                }

                OpenNewConnection(null);
                return;
            }

            if (command.OpenDrawer)
            {
                // Never over a dialog, which has come forward: New Session there would empty a half filled form.
                if (IsEnabled && CanOpenDialog())
                {
                    OpenLauncherOrDialog();
                }

                return;
            }

            if (command.Targets.Count > 0)
            {
                _ = OpenTargetsAsync(command.Targets);
            }
        }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException or InvalidOperationException or IOException or ObjectDisposedException or InvalidCastException)
        {
            // A handoff the window cannot use is dropped, and the next one is listened for.
        }
    }

    /// <summary>The latest link card, in any window.</summary>
    private static Question? s_linkQuestion;

    /// <summary>Links that come while this window has a link's card are dropped (PLAN.md 3.17). Null when none has.</summary>
    private static MainWindow? LinkAskedIn => s_linkQuestion is not { } asked ? null :
        AppWindows.All.FirstOrDefault(window => ReferenceEquals(window._questions.Current, asked) || window._questions.Waiting.Contains(asked));

    /// <summary>
    /// Asks before a link opens anything; nothing is looked up or connected before the answer. The app's own question
    /// (<see cref="QuestionSource.App"/>), so that what is being typed does not answer it.
    /// </summary>
    private void AskAboutLink(SshLink link)
    {
        DropLinksQuestionIfUntrue(); // Windows may have been told at this very click: the link does not wait behind it
        SavedSession? session = link.Refusal is null ? link.SessionIn(SavedSessionStore.Shared.Read().Sessions) : null;
        s_linkQuestion = new Question
        {
            Text = link.Refusal ?? link.Question(session),
            Action = link.Refusal is null ? "Connect" : "OK",
            ShowCancel = link.Refusal is null,
            ButtonsBelow = true,
            AllowOverOverlay = true,
            Source = QuestionSource.App,
            OnYes = link.Refusal is null ? Open : null,
        };
        _ = Ask(s_linkQuestion);

        void Open()
        {
            // After hours, use the named session only if it still has that user, host and port.
            SavedSession? now = session is null ? null : link.SessionIn(SavedSessionStore.Shared.Read().Sessions);
            _ = OpenTargetsAsync([new CommandTarget(now?.Name == session?.Name ? now : null, (link.User, link.Host, link.Port), null)]);
        }
    }

    private void BringForward()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // Under a dialog this window is disabled, and the keyboard is the dialog's; under a sheet it is the sheet's.
        ModalDialog? dialog = IsEnabled ? null : OwnedWindows.OfType<ModalDialog>().LastOrDefault(open => open.IsVisible && open.IsEnabled);
        _ = (dialog ?? (Window)this).Activate();
        if (dialog is null)
        {
            OpenSheet?.ComeForward();
        }

        Topmost = true;
        Topmost = false;
    }

    private static SavedSession? FindSavedSession(string name)
    {
        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        return loaded.Sessions.FirstOrDefault(session =>
            string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private bool TargetsOpenInThisWindow(IReadOnlyList<CommandTarget> targets)
    {
        bool ownWindow = false;
        foreach (CommandTarget target in targets)
        {
            if (target.Session is not { } session)
            {
                return true;
            }

            SavedOpenDecision decision = DecideSavedOpen(session);
            if (decision.Kind == SavedOpenKind.NewTab)
            {
                return true;
            }

            if (decision.Kind is SavedOpenKind.OpenTab or SavedOpenKind.ReconnectTab &&
                ReferenceEquals(decision.Window, this))
            {
                return true;
            }

            ownWindow |= decision.Kind == SavedOpenKind.OwnWindow;
        }

        return ownWindow && CanTakeThisWindowForOwn();
    }

    private async Task OpenTargetsAsync(IReadOnlyList<CommandTarget> targets, Func<IReadOnlyList<LastTab>, Task>? beforeConnects = null)
    {
        var pending = new PendingOpens();
        var decisions = new SavedOpenDecision?[targets.Count];
        for (int index = 0; index < targets.Count; index++)
        {
            if (targets[index].Session is { } session)
            {
                decisions[index] = DecideSavedOpen(session);
            }
        }

        // First the tabs that stay here (rule 4, typed targets, errors), each terminal prepared while selected (PLAN.md
        // 7.2).
        int firstOpened = Tabs.Count;
        for (int index = 0; index < targets.Count; index++)
        {
            CommandTarget target = targets[index];
            if (target.Session is { } session)
            {
                if (decisions[index] is { Kind: SavedOpenKind.NewTab })
                {
                    await OpenSavedWhereItBelongsAsync(session, pending);
                }

                continue;
            }

            (SessionView? view, SavedSession? targetSession) = await AddTargetTabAsync(target);
            if (view is not null && targetSession is not null)
            {
                pending.Connects.Add((view, targetSession));
            }
        }

        if (Tabs.Count > firstOpened)
        {
            SelectTab(Tabs[firstOpened]);
        }

        // Then rules 1–3. Rule 2 connects at once, unawaited; the rest connect after all tabs exist.
        for (int index = 0; index < targets.Count; index++)
        {
            if (targets[index].Session is { } session &&
                decisions[index] is { } decision &&
                decision.Kind != SavedOpenKind.NewTab)
            {
                await OpenSavedWhereItBelongsAsync(session, pending);
            }
        }

        if (beforeConnects is not null)
        {
            // A tab has no name in the record before it connects.
            await beforeConnects([.. pending.Connects
                .Select(one => one.Session.Name.Length > 0 ? LastTab.OfSession(one.Session.Name) : LastTab.OfTyped(one.Session) ?? LastTab.Missing)]);
        }

        // The start's own targets are built, so a second start's may come. Their logins may wait for the user.
        _startupBegun.TrySetResult();
        var starts = new List<Task>();
        foreach ((SessionView view, SavedSession session) in pending.Connects)
        {
            starts.Add(StartupTabAsync(view, session));
        }

        starts.AddRange(pending.Started);
        await Task.WhenAll(starts);
    }

    /// <summary>Logoff could not ask, so the next start names the edits it left, once, with the copy folder (PLAN.md 7.1).</summary>
    private void ShowUnsentEditsNotice()
    {
        if (UnsentEditStore.DamagedList() is { } damaged)
        {
            AskNotice(
                "the list of edits that were not saved to the server is damaged · their copies are kept for a week",
                "Open Folder",
                () => ExplorerOpener.SelectFile(File.Exists(damaged) ? damaged : damaged + ".bad"),
                onShown: () => UnsentEditStore.DamagedListTold(damaged));
        }

        IReadOnlyList<UnsentEdit> edits = UnsentEditStore.ReadToTell();
        if (edits.Count == 0)
        {
            return;
        }

        // Told only once on screen: another notice may stand before it, and the app may end first.
        AskNotice(
            UnsentEditStore.NoticeText(edits),
            "Open Folder",
            () => ExplorerOpener.SelectFile(UnsentEditStore.FileToShow(edits)),
            onShown: () => UnsentEditStore.Told(edits));
    }

    /// <summary>Removes the passwords of deleted sessions that Windows refused to remove (PLAN.md 4.2).</summary>
    private void ForgetLeftAtStart()
    {
        WindowPlacement? placement = WindowPlacement.Load();
        if (placement?.PasswordsLeft is not { Count: > 0 } left || new SavedSessionStore().Load() is not { Error: null } stored)
        {
            return;
        }

        List<string> refused = SavedPasswords.ForgetAgain(left, stored.Sessions);
        try
        {
            WindowPlacement.Change(current => (current ?? placement).WithoutPasswordsLeft(left.Where(one => !refused.Contains(one.Key))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start looks at them again.
        }

        if (refused.Count > 0)
        {
            AskNotice($"the saved password for {string.Join(", ", refused)} could not be removed · the next start tries again", "OK", () => { });
        }
    }

    /// <summary>
    /// Catches the saved passwords up: a session deleted while its Undo was offered, and, once, jump hosts in remote
    /// desktops' names (PLAN.md 3.13, 4.1). Not while sessions.json cannot be read.
    /// </summary>
    private static void FollowSessionsAtStart(WindowPlacement? placement)
    {
        bool named = placement is { JumpHostsNamed: true };
        string forget = placement?.ForgetAtStart ?? string.Empty;
        if ((named && forget.Length == 0) || new SavedSessionStore().Load() is not { Error: null } stored)
        {
            return;
        }

        SavedSession? deleted = forget.Length > 0 ? SavedSessionStore.FromJson(forget) : null;
        if (deleted is not null && stored.Sessions.Any(session => string.Equals(session.Name, deleted.Name, StringComparison.OrdinalIgnoreCase)))
        {
            deleted = null;
        }

        Dictionary<string, long> left = [];
        try
        {
            // Or the deleted one's password could be taken for another's.
            List<SavedSession> before = deleted is null ? [.. stored.Sessions] : [.. stored.Sessions, deleted];
            if (!named)
            {
                SavedPasswords.NameJumpHosts(before);
            }

            if (deleted is not null)
            {
                SavedPasswords.FollowJumpHosts(before, stored.Sessions);
                left = SavedPasswords.ForgetDeleted(deleted, before, stored.Sessions);
            }

            if (placement is not null)
            {
                WindowPlacement.Change(current => (current ?? placement).WithPasswordsLeft(left) with { ForgetAtStart = null, JumpHostsNamed = true });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // The next start tries again.
        }
    }

    private void ShowCrashNotice()
    {
        // Read before any return: closing writes it back.
        WindowPlacement? placement = WindowPlacement.Load();
        _rdpClipboardNoticed = placement?.RdpClipboardNoticed ?? false;
        FollowSessionsAtStart(placement);

        string? report = CrashReport.Newest();
        string name = Path.GetFileName(report) ?? string.Empty;
        if (placement?.CrashTold(name) == true)
        {
            report = null;
        }

        // Tabs return by themselves (reopenTabs, or a failed update), unless the run that restored them also ended
        // without closing: they may be why.
        bool comeBack = _reopenAfterCrash is not null || (AppSettings.Current.ReopenTabs && RunMark.Ended < 2);
        if (report is null && (RunMark.Ended == 0 || comeBack))
        {
            RunMark.Told();
            return;
        }

        if (comeBack && (_reopenAfterCrash ?? LastTabs.ReadAll()) is { Windows.Count: > 0 } left)
        {
            s_toReopen = left; // they come after the answer, and stay in the record until then
        }

        LastWindowsFile recorded = comeBack ? LastWindowsFile.Empty : LastTabs.ReadAll();
        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        List<LastWindow> kept = [];
        int total = 0;
        int active = 0;
        for (int index = 0; index < recorded.Windows.Count; index++)
        {
            LastWindow window = recorded.Windows[index];
            // While the saved sessions cannot be read, nobody knows which of them are gone: Reopen waits for them.
            LastTab[] openable = [.. window.Tabs.Tabs.Where(tab =>
                IsOpenable(tab, loaded.Sessions, includeLocal: true) || (loaded.Error is not null && tab.Session.Length > 0))];
            if (openable.Length == 0)
            {
                continue;
            }

            if (index == recorded.Active)
            {
                active = kept.Count;
            }

            total += openable.Length;
            // Only openable tabs are kept, so the layout's indexes would not fit; the tabs come back as one strip.
            kept.Add(new LastWindow(new LastTabsFile(openable, null, null), window.Placement));
        }

        if (!kept.Exists(window => window.Tabs.Tabs.Any(tab => tab.Session.Length > 0 || tab.Target.Length > 0)))
        {
            s_lastTime = recorded; // what is opened while the notice is up is not from last time

            // Local tabs alone are not reopened (AnyOpenable).
            if (report is null)
            {
                RunMark.Told();
                return;
            }

            AskNotice(
                $"the last session ended with an error · report in {report}",
                "Open Folder",
                () => ExplorerOpener.SelectFile(report),
                onShown: Noticed);
            return;
        }

        s_toReopen = recorded;
        _askedToReopen = true;
        List<QuestionChoice> choices = [];
        if (loaded.Error is null && !OpensSomethingElse && SavedSessionStore.InStartupOrder(loaded.Sessions).Count > 0)
        {
            choices.Add(new QuestionChoice("Only Startup Tabs", GoOnWithoutThem));
        }

        if (report is not null)
        {
            choices.Add(new QuestionChoice("Open Folder", () => ExplorerOpener.SelectFile(report), Answers: false));
        }

        Ask(new Question
        {
            Text = report is null ? CrashNotice.WithoutReport(RunMark.Ended, total) : CrashNotice.Text(report, total),
            Action = CrashNotice.ReopenLabel(total),
            ShowCancel = false,
            No = "Cancel",
            Source = QuestionSource.App,
            More = choices,
            OnYes = () =>
            {
                _reopenAfterCrash = new LastWindowsFile(kept, active);
                if (SavedSessionStore.Shared.Read().Error is null)
                {
                    Noticed();
                }
                else
                {
                    s_crashTold = Noticed;
                }
            },
            OnCancel = () =>
            {
                s_opensNothing = true; // a startup session may be what ended the app
                GoOnWithoutThem();
            },
        });

        void GoOnWithoutThem()
        {
            s_lastTime = s_toReopen;
            s_toReopen = null;
            Noticed();
        }

        void Noticed()
        {
            RunMark.Told();
            if (report is null)
            {
                return;
            }

            _crashNoticed = name;
            try
            {
                WindowPlacement.Change(current => (current ?? placement ?? NormalPlacement).WithCrashTold(name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A notice is not worth failing the start for.
            }
        }
    }

    /// <summary>
    /// Offers once, with no sessions file, to import other programs' sessions (PLAN.md 4.3). Scanned off the UI thread;
    /// a source that throws counts as nothing.
    /// </summary>
    private void ShowImportOffer()
    {
        WindowPlacement? placement = WindowPlacement.Load();
        if (placement?.ImportOffered == true || SavedSessionStore.Shared.Read() is { FileExists: true } or { Error: not null })
        {
            return;
        }

        _ = Task.Run(SessionImport.Offers).ContinueWith(
            task =>
            {
                IReadOnlyList<ImportOffer> offers = task.Result;
                if (offers.Count == 0)
                {
                    return;
                }

                _ = Dispatcher.BeginInvoke(
                    new Action(() =>
                    {
                        if (File.Exists(new SavedSessionStore().FilePath) || _importSheet is not null)
                        {
                            return;
                        }

                        s_importOffers = offers;
                        ImportOffer first = offers[0];
                        string sessions = first.Count == 1 ? "session" : "sessions";
                        string others = string.Concat(offers.Skip(1).Select(offer => $" · {offer.Text}"));
                        string them = first.Count == 1 && offers.Count == 1 ? "it" : "them";
                        var notice = new Question
                        {
                            Text = $"{first.Count} {sessions} found in {SessionImport.SourceName(first.Source)}{others} · import {them}?",
                            Action = "Import…",
                            ShowCancel = false,
                            No = "Not Now",
                            OnYes = () => OpenImport(first.Source),
                            Source = QuestionSource.App,
                            AllowOverModal = true,
                            OnShown = () =>
                            {
                                try
                                {
                                    WindowPlacement.Change(current => (current ?? placement ?? NormalPlacement) with { ImportOffered = true });
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                {
                                    // The next start offers it again.
                                }
                            },
                        };
                        s_takeBackImportNotice = () => RemoveQuestion(notice);
                        _ = Ask(notice);
                    }),
                    System.Windows.Threading.DispatcherPriority.Background);
            },
            TaskScheduler.Default);
    }

    /// <summary>
    /// Says, once per folder, that the settings beside the exe are another user's (PLAN.md 4.7). After a Windows
    /// reinstall your own count as another's, and the sessions seem gone.
    /// </summary>
    private void ShowOtherSettingsNotice()
    {
        if (AppFolders.OfAnotherUser is not { } others || WindowPlacement.Load()?.OtherSettingsNoticed == others)
        {
            return;
        }

        AskNotice(
            $"the settings beside the exe are not used · {AppFolders.WhyNotBesideExe}",
            "Open Folder",
            () => ExplorerOpener.SelectFile(others),
            onShown: () =>
            {
                try
                {
                    WindowPlacement.Change(current => (current ?? NormalPlacement) with { OtherSettingsNoticed = others });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The next start says it again.
                }
            });
    }

    /// <summary>
    /// settings.json was not read whole (PLAN.md 5): one notice at every start
    /// until a save from Settings rewrites the file.
    /// </summary>
    private void ShowSettingsNotice()
    {
        if (AppSettings.LoadNotice is not { } notice)
        {
            return;
        }

        AskNotice(
            notice,
            "Open Folder",
            () => ExplorerOpener.SelectFile(File.Exists(AppSettings.BadFilePath) ? AppSettings.BadFilePath : AppSettings.FilePath));
    }

    /// <summary>
    /// The drawer, form or named session waits for the notices, which have the keyboard. What is opened meanwhile is
    /// recorded, as a notice may stand for hours. Not after Reopen or an update.
    /// </summary>
    private Task WaitForNoticesAsync()
    {
        // After an update there is always a record, and it may be empty.
        if (_reopenAfterCrash is { } tabs && AnyOpenable(tabs, SavedSessionStore.Shared.Read().Sessions))
        {
            return Task.CompletedTask;
        }

        s_tabsRecordable = true;
        if (_questions.Current is not null)
        {
            _startupBegun.TrySetResult();
        }

        return WaitForAsync(() => _questions.Current is not null);
    }

    private Task WaitForAsync(Func<bool> asks)
    {
        if (!asks())
        {
            return Task.CompletedTask;
        }

        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler()
        {
            if (!asks())
            {
                _questions.Changed -= Handler;
                answered.TrySetResult();
            }
        }

        _questions.Changed += Handler;
        return answered.Task;
    }
}
