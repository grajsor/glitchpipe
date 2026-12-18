using System.Text;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The taskbar jump list (PLAN.md 7): the two tasks and the five latest saved
/// sessions, newest first, under a <c>Recent</c> category. A session the user
/// removes stays away until it is connected again.
/// </summary>
public static class JumpListBuilder
{
    private static readonly object PendingLock = new();
    private static readonly List<string> Pending = [];
    private static bool _updateQueued;
    private static bool _refreshRequested;

    /// <summary>The running app's taskbar ID.</summary>
    public static string AppId => AppIdFor(
        Environment.GetEnvironmentVariable(SingleInstance.NameVariable),
        Environment.ProcessPath ?? "ssh");

    /// <summary>
    /// Windows keeps one jump list per taskbar ID, and every start rewrites
    /// it. Each exe file has its own ID, so a test build never takes over the
    /// stable build's list. Named instances (tests) share one ID: a list file
    /// per test run would pile up in the user's profile.
    /// </summary>
    public static string AppIdFor(string? instanceName, string exePath) =>
        string.IsNullOrWhiteSpace(instanceName)
            ? "shh.ssh." + SingleInstance.NameForExe(exePath)
            : "shh.ssh.test";
    public const string RecentCategory = "Recent";

    public static JumpList Build(RecentSessions recent, IReadOnlyList<SavedSession> all, string applicationPath)
    {
        ArgumentNullException.ThrowIfNull(recent);
        ArgumentNullException.ThrowIfNull(all);
        var list = new JumpList { ShowRecentCategory = false, ShowFrequentCategory = false };
        list.JumpItems.Add(new JumpTask
        {
            Title = "Saved Sessions",
            Description = "the saved sessions drawer",
            Arguments = "--drawer",
            ApplicationPath = applicationPath,
        });
        list.JumpItems.Add(new JumpTask
        {
            Title = "Quick Connect",
            Description = "the connection dialog",
            Arguments = "--new",
            ApplicationPath = applicationPath,
        });
        foreach (SavedSession session in recent.Visible(all).Take(RecentSessions.Max))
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

        list.JumpItemsRemovedByUser += (_, e) =>
        {
            recent.Removed(e.RemovedItems.OfType<JumpTask>()
                .Where(task => task.CustomCategory == RecentCategory)
                .Select(task => Unquote(task.Arguments)));
            Apply(recent, all);
        };
        return list;
    }

    /// <summary>Rebuilds the list from the store and the recent file, on the running app.</summary>
    public static void Refresh()
    {
        if (Application.Current is null)
        {
            return;
        }

        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        Apply(RecentSessions.Load(), loaded.Sessions);
    }

    /// <summary>
    /// Takes a connected saved session for the recent lists and the jump list,
    /// updated once the app is idle: the tab has its first frame before either
    /// write runs (2026-12-10). Several connections before then make one update,
    /// in order. With no application (unit tests) it runs at once, as before.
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

    /// <summary>
    /// A saved-sessions write (rename, delete, import, Undo, a backup used): the list is built again once the app is idle, so a renamed or deleted session leaves it.
    /// </summary>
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

    /// <summary>Applies a connection still waiting for the idle update; the window's close calls it.</summary>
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

        var recent = new RecentSessions();
        foreach (string name in names)
        {
            recent.Connected(name);
        }

        Refresh();
    }

    /// <summary>
    /// <paramref name="name"/> as one Windows command-line argument, by the rules
    /// <c>CommandLineToArgvW</c> parses: wrapped in quotes, a run of backslashes
    /// doubled only where a quote (or the closing quote) follows it, and each
    /// quote escaped.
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
                // 2n+1 backslashes then the quote: n literal backslashes and a quote.
                _ = quoted.Append('\\', (2 * backslashes) + 1).Append('"');
            }
            else
            {
                _ = quoted.Append('\\', backslashes).Append(c);
            }

            backslashes = 0;
        }

        // The run before the closing quote is doubled too, so it stays literal.
        return quoted.Append('\\', 2 * backslashes).Append('"').ToString();
    }

    /// <summary>The inverse of <see cref="Quote"/>: one Windows argument read back.</summary>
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

    private static void Apply(RecentSessions recent, IReadOnlyList<SavedSession> all)
    {
        if (Application.Current is null)
        {
            return;
        }

        JumpList.SetJumpList(Application.Current, Build(recent, all, Environment.ProcessPath ?? string.Empty));
    }
}
