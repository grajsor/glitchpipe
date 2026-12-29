using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ssh.App;

// Reopen Closed (PLAN.md 7): what the user closed, and the tabs from last time (3.6).
public partial class MainWindow
{
    /// <summary>A window goes with its last tab, but not the last window, nor one that still asks something.</summary>
    private bool GoesWithLastTab => AppWindows.All.Count > 1 && _questions.Current is null;

    /// <summary>Before the tab leaves. The last tab of a window that goes with it comes back as a window.</summary>
    private void RememberClosedTab(IAppTab tab)
    {
        if (tab is SessionView view && RecordOf(view) is { } record)
        {
            ClosedTabs.Add(new ClosedItem(
                ClosedTitle(view),
                new LastWindow(new LastTabsFile([record], null, 0), Tabs.Count == 1 && GoesWithLastTab ? NormalPlacement : null),
                DateTime.Now));
        }
    }

    /// <summary>Before the tabs are disposed. A window with nothing to record, as after its last tab, is not kept.</summary>
    private void RememberClosedWindow()
    {
        LastTabsFile record = CurrentRecord();
        if (record.Tabs.Count == 0)
        {
            return;
        }

        List<string> titles = [.. Layout.Groups.SelectMany(group => group.Tabs).OfType<SessionView>().Where(view => RecordOf(view) is not null).Select(ClosedTitle)];
        string title = titles.Count == 1
            ? titles[0]
            : $"window with {titles.Count} tabs · {string.Join(", ", titles.Take(3))}{(titles.Count > 3 ? "…" : string.Empty)}";
        ClosedTabs.Add(new ClosedItem(title, new LastWindow(record, NormalPlacement), DateTime.Now));
    }

    private static string ClosedTitle(SessionView view)
    {
        string title = view.TabTitle.Length > 40 ? view.TabTitle[..39] + "…" : view.TabTitle;
        return view.IsRdp ? title + " · rdp" : title;
    }

    /// <summary>Without those whose sessions are gone. While the sessions cannot be read, nobody knows which are.</summary>
    private static IEnumerable<ClosedItem> OpenableClosed(SavedSessionLoadResult saved) =>
        ClosedTabs.All.Where(item => saved.Error is not null ||
            item.Window.Tabs.Tabs.Any(tab => IsOpenable(tab, saved.Sessions, includeLocal: true)));

    /// <summary>Connected tabs, for a Duplicate that comes back to share its original's connection.</summary>
    private static List<(LastTab Record, SessionView View)> OpenOriginals() =>
        [.. AppWindows.All.SelectMany(window => window.Tabs).OfType<SessionView>()
            .Where(view => view.CanShareShell)
            .Select(view => (Record: RecordOf(view), View: view))
            .Where(pair => pair.Record is { Duplicate: false })
            .Select(pair => (pair.Record!, pair.View))];

    /// <summary>Brings back <paramref name="item"/>, or the latest: a tab here, a window at its place.</summary>
    // A fault here ends the app: going on half way could lose the rest of the tabs (PLAN.md, When the app fails).
    private async void ReopenClosed(ClosedItem? item)
    {
        while (!s_restoring.IsCompleted)
        {
            await s_restoring; // a second press, or a start that is not done
        }

        SavedSessionLoadResult saved = SavedSessionStore.Shared.Read();
        item ??= OpenableClosed(saved).FirstOrDefault();
        if (item is null || !AppWindows.All.Contains(this))
        {
            return;
        }

        if (saved.Error is not null && item.Window.Tabs.Tabs.Any(tab => tab.Session.Length > 0))
        {
            OpenLauncherOrDialog(); // the drawer says why
            return;
        }

        if (!ClosedTabs.Take(item))
        {
            return;
        }

        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s_restoring = building.Task;
        Closed += (_, _) => building.TrySetResult(); // nobody waits for the rest of a closed window
        Task opening;
        try
        {
            RestoreShare share = new(OpenOriginals());
            if (item.Window.Placement is { } place)
            {
                (MainWindow? window, opening) = await OpenRecordedWindowAsync(item.Window.Tabs, place, saved.Sessions, [], share);
                _ = window?.Activate();
            }
            else
            {
                share.Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                opening = OpenRecordedTabsAsync(item.Window.Tabs, saved.Sessions, [], share: share);
                await share.Built.Task;
            }
        }
        finally
        {
            building.TrySetResult();
        }

        await opening;
    }

    private void EmptyReopen_Click(object sender, RoutedEventArgs e) => ReopenLastTime();

    /// <summary>
    /// How many of last time's tabs can open and are not open already. None when only local programs are left, or while
    /// the sessions they need cannot be read.
    /// </summary>
    private static int LastTimeCount(SavedSessionLoadResult saved) =>
        s_lastTime?.Without(OpenRecords()) is { } left && AnyOpenable(left, saved.Sessions) && (saved.Error is null || !left.NamesSessions)
            ? left.Windows.Sum(window => window.Tabs.Tabs.Count(tab => IsOpenable(tab, saved.Sessions, includeLocal: true)))
            : 0;

    /// <summary>Every empty window's button says how many are left now.</summary>
    private static void OfferLastTime()
    {
        foreach (MainWindow window in AppWindows.All.Where(window => window.Tabs.Count == 0))
        {
            window.ShowEmptyState();
        }
    }

    // A fault here ends the app: going on half way could lose the rest of the tabs (PLAN.md, When the app fails).
    private async void ReopenLastTime()
    {
        while (!s_restoring.IsCompleted)
        {
            await s_restoring;
        }

        SavedSessionLoadResult saved = SavedSessionStore.Shared.Read();
        if (saved.Error is not null && s_lastTime is { NamesSessions: true })
        {
            OpenLauncherOrDialog(); // unreadable since the button was made: the drawer says why, and nothing is used up
            return;
        }

        if (LastTimeCount(saved) == 0 || !AppWindows.All.Contains(this))
        {
            return;
        }

        // On record as not opened yet until the tabs are there, so that nothing is lost if the app ends now.
        LastWindowsFile left = s_lastTime!.Without(OpenRecords());
        s_toReopen = left;
        s_lastTime = null;
        CloseDrawer();
        OfferLastTime();
        await RestoreWindowsAsync(left, saved.Sessions, [], offered: true);
    }

    /// <summary>Reopen Closed ▸ in the tab menu, made anew at every opening.</summary>
    private void FillReopenItems(ContextMenu menu)
    {
        if (TabItem(menu, "TabMenuReopenClosed") is not MenuItem reopen)
        {
            return;
        }

        reopen.Items.Clear();
        string key = AppSettings.Current.KeyMap.Text(KeyCommand.ReopenClosed);
        if (ClosedTabs.All.Count > 0 || s_lastTime is not null)
        {
            SavedSessionLoadResult saved = SavedSessionStore.Shared.Read();
            foreach (ClosedItem closed in OpenableClosed(saved))
            {
                bool top = reopen.Items.Count == 0 && key.Length > 0;
                string time = ClosedAt(closed.At);
                var item = new MenuItem
                {
                    Header = closed.Title.Replace("_", "__", StringComparison.Ordinal), // a name's underscore is no access key
                    InputGestureText = top ? key : time,
                    Tag = top ? null : ClosedTime,
                };
                AutomationProperties.SetHelpText(item, "closed " + time);
                if (!top)
                {
                    AutomationProperties.SetAcceleratorKey(item, string.Empty); // the time is no key
                }

                item.Click += (_, _) => ReopenClosed(closed);
                reopen.Items.Add(item);
            }

            if (LastTimeCount(saved) is > 0 and int count)
            {
                if (reopen.HasItems)
                {
                    reopen.Items.Add(new Separator());
                }

                var last = new MenuItem { Header = $"{count} {(count == 1 ? "tab" : "tabs")} from last time" };
                last.Click += (_, _) => ReopenLastTime();
                reopen.Items.Add(last);
            }
        }

        reopen.InputGestureText = reopen.HasItems ? string.Empty : key;
        SetTabItem(menu, "TabMenuReopenClosed", reopen.HasItems, "nothing was closed");
    }

    /// <summary>The tag of a line that shows a time where others show their key.</summary>
    private const string ClosedTime = "closed time";

    private static string ClosedAt(DateTime at) =>
        at.ToString(at.Date == DateTime.Today ? "HH:mm" : "d MMM HH:mm", CultureInfo.InvariantCulture);
}
