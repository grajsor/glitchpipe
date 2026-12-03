using System.Windows;
using System.Windows.Shell;

namespace Ssh.App;

/// <summary>
/// The taskbar jump list (PLAN.md 7): the two tasks and the five latest saved
/// sessions, newest first, under a <c>Recent</c> category. A session the user
/// removes stays away until it is connected again.
/// </summary>
public static class JumpListBuilder
{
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
                Arguments = Quote(session.Name),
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

        SavedSessionLoadResult loaded = new SavedSessionStore().Load();
        Apply(RecentSessions.Load(), loaded.Sessions);
    }

    public static string Quote(string name) =>
        "\"" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    public static string Unquote(string? argument)
    {
        if (string.IsNullOrEmpty(argument))
        {
            return string.Empty;
        }

        string text = argument.Length >= 2 && argument[0] == '"' && argument[^1] == '"'
            ? argument[1..^1]
            : argument;
        return text.Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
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
