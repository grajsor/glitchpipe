using System.Runtime.CompilerServices;
using System.Windows;

namespace Ssh.App;

/// <summary>When each tab was last the active one, in any window: the order of Go to Tab… (PLAN.md 7). UI thread only.</summary>
internal static class TabUse
{
    private static readonly ConditionalWeakTable<IAppTab, StrongBox<long>> Last = [];
    private static long s_count;
    private static (IAppTab Tab, long Before, long At)? s_raised;

    public static void Now(IAppTab tab)
    {
        if (s_raised is { } raised && !ReferenceEquals(raised.Tab, tab) && Environment.TickCount64 - raised.At < 500)
        {
            Last.GetOrCreateValue(raised.Tab).Value = raised.Before;
        }

        s_raised = null;
        Last.GetOrCreateValue(tab).Value = ++s_count;
    }

    /// <summary>
    /// The tab's window came to the front. It does not count when another of its tabs is chosen right after, as by a
    /// click on a pill of a window behind.
    /// </summary>
    public static void Raised(IAppTab tab)
    {
        long before = Of(tab);
        Now(tab);
        s_raised = (tab, before, Environment.TickCount64);
    }

    /// <summary>The higher, the later; 0 for a tab that never was in front.</summary>
    public static long Of(IAppTab tab) => Last.TryGetValue(tab, out StrongBox<long>? at) ? at.Value : 0;
}

// Go to Tab… (PLAN.md 7): every open tab, the one used last first.
public partial class MainWindow
{
    private void TabMenuGoToTab_Click(object sender, RoutedEventArgs e) => OpenTabList();

    private void OpenTabList()
    {
        List<CommandRow> rows = TabRows();
        if (rows.Exists(row => !row.Below))
        {
            OpenList(() => new CommandList(rows, $"go to tab · {rows.Count} open"), KeyCommand.TabList);
        }
    }

    private List<CommandRow> TabRows()
    {
        bool windows = AppWindows.All.Count > 1;
        return [.. AppWindows.All
            .SelectMany(window => window.Tabs.Select(tab => (Window: window, Tab: tab)))
            .OrderByDescending(open => TabUse.Of(open.Tab))
            .Select(open => new CommandRow(open.Tab.PillTitle, open.Tab.TabAddress, string.Empty, null, () => GoTo(open.Tab))
            {
                View = open.Tab,
                Place = PlaceOf(open.Window, open.Tab, windows),
                State = ReferenceEquals(open.Tab, _active) ? "this tab" : StateOf(open.Tab),
                Below = ReferenceEquals(open.Tab, _active),
            })];
    }

    private static string PlaceOf(MainWindow window, IAppTab tab, bool windows)
    {
        string group = window.Layout.Groups.Count > 1 && window.TryGroupOf(tab) is { } own ? $"group {window.Layout.Groups.ToList().IndexOf(own) + 1}" : string.Empty;
        string name = windows ? $"window {AppWindows.All.ToList().IndexOf(window) + 1}" : string.Empty; // of those open now, so without a gap
        return name.Length > 0 && group.Length > 0 ? $"{name} · {group}" : name + group;
    }

    /// <summary>The pill's status without its first word, which says only whether the tab is in front.</summary>
    private static string StateOf(IAppTab tab)
    {
        string status = tab.PillStatus;
        int at = status.IndexOf(" · ", StringComparison.Ordinal);
        return at >= 0 ? status[(at + 3)..] : tab.ShowsQuestionMark ? "asks" : string.Empty;
    }
}
