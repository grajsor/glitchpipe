using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// PLAN.md 7: two tasks, favourites in drawer order and the five latest others. A session the user removes stays away
/// until connected or marked again, and a removed favourite loses its mark.
/// </summary>
public static class JumpListBuilder
{
    /// <summary>The list set earlier in this update; a removal forces the next refresh to write as before.</summary>
    private sealed class UpdateInCall
    {
        public JumpTask[]? Items { get; set; }

        public bool Removed { get; set; }
    }

    private static readonly object PendingLock = new();
    private static readonly List<string> Pending = [];
    private static bool _updateQueued;
    private static bool _refreshRequested;
    private static bool _refreshingRemoved;

    /// <summary>The running app's taskbar ID.</summary>
    public static string AppId => AppIdFor(
        Environment.GetEnvironmentVariable(SingleInstance.NameVariable),
        Environment.ProcessPath ?? "ssh");

    /// <summary>
    /// Every start rewrites the list of its taskbar ID, so each exe file has its own and a test build never takes the
    /// stable one's. Test instances share one, or each run would leave a list file in the profile.
    /// </summary>
    public static string AppIdFor(string? instanceName, string exePath) =>
        string.IsNullOrWhiteSpace(instanceName)
            ? "shh.ssh." + SingleInstance.NameForExe(exePath)
            : "shh.ssh.test";
    public const string FavoritesCategory = "Favourites";
    public const string RecentCategory = "Recent";

    public static JumpList Build(
        RecentSessions recent,
        IReadOnlyList<SavedSession> all,
        IReadOnlyList<string> folders,
        string applicationPath) =>
        Build(recent, all, folders, applicationPath, update: null);

    private static JumpList Build(
        RecentSessions recent,
        IReadOnlyList<SavedSession> all,
        IReadOnlyList<string> folders,
        string applicationPath,
        UpdateInCall? update)
    {
        ArgumentNullException.ThrowIfNull(recent);
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(folders);
        var list = new JumpList { ShowRecentCategory = false, ShowFrequentCategory = false };
        list.JumpItems.Add(new JumpTask
        {
            Title = "Saved Sessions…",
            Description = "the saved sessions drawer",
            Arguments = "--drawer",
            ApplicationPath = applicationPath,
        });
        list.JumpItems.Add(new JumpTask
        {
            Title = "Quick Connect…",
            Description = "the connection dialog",
            Arguments = "--new",
            ApplicationPath = applicationPath,
        });

        // WPF reverses the categories: the last one added is on top.
        foreach (SavedSession session in recent.Visible(all).Where(session => !session.Favorite).Take(RecentSessions.Shown))
        {
            list.JumpItems.Add(new JumpTask
            {
                Title = session.Name,
                Description = $"connect to {session.Name}",
                Arguments = "-- " + Quote(session.Name),
                ApplicationPath = applicationPath,
                CustomCategory = RecentCategory,
            });
        }

        IReadOnlyList<SavedSession> favorites =
        [
            .. SessionTree.Build(all, folders, string.Empty, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                .Where(row => row.Session is { Favorite: true } session && !recent.IsRemoved(session.Name))
                .Select(row => row.Session!),
        ];
        foreach (SavedSession session in favorites)
        {
            list.JumpItems.Add(new JumpTask
            {
                Title = session.Protocol == SessionProtocol.Rdp ? $"{session.Name} (rdp)" : session.Name,
                Description = $"connect to {session.Name}",
                Arguments = "-- " + Quote(session.Name),
                ApplicationPath = applicationPath,
                CustomCategory = FavoritesCategory,
            });
        }

        list.JumpItemsRemovedByUser += (_, e) =>
        {
            recent.Removed(RemovedNames(e.RemovedItems));
            if (update is not null)
            {
                update.Removed = true;
            }

            if (_refreshingRemoved)
            {
                return;
            }

            _refreshingRemoved = true;
            try
            {
                Refresh();
            }
            finally
            {
                _refreshingRemoved = false;
            }
        };
        return list;
    }

    /// <summary>Tasks are not sessions.</summary>
    public static IReadOnlyList<string> RemovedNames(IEnumerable<JumpItem> removed)
    {
        ArgumentNullException.ThrowIfNull(removed);
        var names = new List<string>();
        foreach (JumpItem item in removed)
        {
            if (item is JumpTask { Arguments: { } arguments } && arguments.StartsWith("-- ", StringComparison.Ordinal))
            {
                names.Add(Unquote(arguments[3..]));
            }
        }

        return names;
    }

    /// <summary>The sessions with removed favorites unmarked, or null when none changes.</summary>
    public static IReadOnlyList<SavedSession>? WithoutRemoved(IReadOnlyList<SavedSession> all, RecentSessions recent)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(recent);
        var updated = new List<SavedSession>(all.Count);
        bool changed = false;
        foreach (SavedSession session in all)
        {
            if (session.Favorite && recent.IsRemoved(session.Name))
            {
                updated.Add(session with { Favorite = false });
                changed = true;
            }
            else
            {
                updated.Add(session);
            }
        }

        return changed ? updated : null;
    }

    /// <summary>False when another program has the recent file: Windows then keeps its list.</summary>
    public static bool Refresh() => Refresh(update: null);

    private static bool Refresh(UpdateInCall? update)
    {
        if (Application.Current is null)
        {
            return true;
        }

        RecentSessions recent = RecentSessions.Load();
        if (recent.Unread)
        {
            return false;
        }

        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        if (loaded.Error is null &&
            !AppWindows.All.Any(window => window.DrawerIsOpen) &&
            WithoutRemoved(loaded.Sessions, recent) is not null)
        {
            // A store of its own takes the two locks in the usual order; Shared would take them in reverse.
            var store = new SavedSessionStore();
            SavedSessionLoadResult current = store.Load();
            if (current.Error is null && WithoutRemoved(current.Sessions, recent) is { } cleaned)
            {
                try
                {
                    store.Save(cleaned);
                    Apply(recent, cleaned, store.Folders, update);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Build still leaves it out, and a later refresh retries the save.
                }
            }
        }

        Apply(recent, loaded.Sessions, loaded.Folders, update);
        return true;
    }

    /// <summary>
    /// Updates the recent and jump lists once idle, so the tab paints first. Connections until then make one update, in
    /// order. Without an application (unit tests) it runs at once.
    /// </summary>
    public static void RecordConnected(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        lock (PendingLock)
        {
            Pending.Add(name);
            if (_updateQueued)
            {
                return;
            }

            _updateQueued = true;
        }

        if (Application.Current is not { } app)
        {
            ApplyPending();
            return;
        }

        app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(ApplyPending));
    }

    /// <summary>After any saved-sessions write the list is rebuilt once idle, so renamed or deleted sessions leave it.</summary>
    public static void RequestRefresh()
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        lock (PendingLock)
        {
            _refreshRequested = true;
            if (_updateQueued)
            {
                return;
            }

            _updateQueued = true;
        }

        app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(ApplyPending));
    }

    /// <summary>Called by the window's close.</summary>
    public static void FlushPending() => ApplyPending();

    private static void ApplyPending()
    {
        string[] names;
        bool refresh;
        lock (PendingLock)
        {
            names = [.. Pending];
            Pending.Clear();
            refresh = _refreshRequested;
            _refreshRequested = false;
            _updateQueued = false;
        }

        if (names.Length == 0 && !refresh)
        {
            return;
        }

        // Windows reports removals only at the next write, so collect them before recording. Each read of a held file
        // blocks the window's thread: one failure is enough.
        var update = new UpdateInCall();
        if (names.Length > 0 && !Refresh(update))
        {
            return;
        }

        var recent = new RecentSessions();
        if (recent.Unread)
        {
            return;
        }

        foreach (string name in names)
        {
            recent.Connected(name);
        }

        // When connects were recorded, the leading refresh set the list; write again only if the connects changed it.
        Refresh(update);
    }

    /// <summary>
    /// By <c>CommandLineToArgvW</c>'s rules: in quotes, quotes escaped, backslashes doubled only before a quote, the
    /// closing one too.
    /// </summary>
    public static string Quote(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var quoted = new StringBuilder(name.Length + 2);
        _ = quoted.Append('"');
        int backslashes = 0;
        foreach (char c in name)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                // 2n+1 backslashes and a quote mean n backslashes and a quote.
                _ = quoted.Append('\\', (2 * backslashes) + 1).Append('"');
            }
            else
            {
                _ = quoted.Append('\\', backslashes).Append(c);
            }

            backslashes = 0;
        }

        // Doubled, so they stay literal before the closing quote.
        return quoted.Append('\\', 2 * backslashes).Append('"').ToString();
    }

    /// <summary>Reverses <see cref="Quote"/>.</summary>
    public static string Unquote(string? argument)
    {
        if (string.IsNullOrEmpty(argument))
        {
            return string.Empty;
        }

        var text = new StringBuilder(argument.Length);
        int index = 0;
        while (index < argument.Length)
        {
            char c = argument[index];
            if (c == '\\')
            {
                int backslashes = 0;
                while (index < argument.Length && argument[index] == '\\')
                {
                    backslashes++;
                    index++;
                }

                if (index < argument.Length && argument[index] == '"')
                {
                    // 2n backslashes and a quote: n backslashes, and the quote
                    // still toggles; 2n+1: n backslashes and a literal quote.
                    _ = text.Append('\\', backslashes / 2);
                    if (backslashes % 2 == 1)
                    {
                        _ = text.Append('"');
                        index++;
                    }

                    continue;
                }

                _ = text.Append('\\', backslashes);
                continue;
            }

            if (c == '"')
            {
                index++; // quote mode toggles; Quote escapes every quote it keeps
                continue;
            }

            _ = text.Append(c);
            index++;
        }

        return text.ToString();
    }

    private static void Apply(
        RecentSessions recent,
        IReadOnlyList<SavedSession> all,
        IReadOnlyList<string> folders,
        UpdateInCall? update)
    {
        if (Application.Current is null)
        {
            return;
        }

        JumpList list = Build(recent, all, folders, Environment.ProcessPath ?? string.Empty, update);
        JumpTask[] items = [.. list.JumpItems.OfType<JumpTask>()];
        if (update is { Removed: false, Items: { } previous } && SameItems(items, previous))
        {
            return;
        }

        JumpList.SetJumpList(Application.Current, list);
        if (update is not null)
        {
            update.Items = items;
        }
    }

    private static bool SameItems(JumpTask[] items, JumpTask[] previous)
    {
        if (items.Length != previous.Length)
        {
            return false;
        }

        for (int i = 0; i < items.Length; i++)
        {
            if (!SameItem(items[i], previous[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameItem(JumpTask task, JumpTask other) =>
        string.Equals(task.CustomCategory, other.CustomCategory, StringComparison.Ordinal) &&
        string.Equals(task.Title, other.Title, StringComparison.Ordinal) &&
        string.Equals(task.Arguments, other.Arguments, StringComparison.Ordinal) &&
        string.Equals(task.Description, other.Description, StringComparison.Ordinal) &&
        string.Equals(task.ApplicationPath, other.ApplicationPath, StringComparison.Ordinal);
}
