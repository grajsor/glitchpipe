using System.IO;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>An action's own unexpected fault ends the action, not the app (PLAN.md, When the app fails).</summary>
internal static class Faults
{
    private const int MostReports = 20;

    private static readonly HashSet<string> s_quiet = [];
    private static int s_reports;

    /// <summary>A card near <paramref name="tab"/> says that <paramref name="what"/> did not work.</summary>
    public static void Watch(Task work, string what, IAppTab tab) =>
        Watch(work, report => AppWindows.Holding(tab)?.ShowFault($"{tab.TabTitle}: {what}", report, tab));

    /// <summary>The same for an action of the window.</summary>
    public static void Watch(Task work, string what, MainWindow window) => Watch(work, report => window.ShowFault(what, report));

    /// <summary>For a page with a message line: <paramref name="say"/> gets the reason, and says what did not work.</summary>
    public static void WatchHere(Task work, Action<string> say) => Watch(work, report => say("because of " + Words(report)));

    /// <summary>For work nobody asked for: a report, once for each kind of error at <paramref name="place"/>.</summary>
    public static async void Quiet(Task work, string place)
    {
        try
        {
            await work;
        }
        catch (OperationCanceledException)
        {
            // Nothing failed.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (s_quiet.Add($"{place} {ex.GetType()}"))
            {
                _ = Report(ex);
            }
        }
    }

    /// <summary>The reason to show for a fault that was just reported.</summary>
    public static string Words(string? report) => report is null ? "a fault in the app" : "a fault in the app · a report was written";

    /// <summary>Writes the report and returns its path; null when it could not be written, or this run wrote enough. Never throws.</summary>
    public static string? Report(Exception fault)
    {
        if (Interlocked.Increment(ref s_reports) > MostReports)
        {
            return null;
        }

        try
        {
            return CrashReport.WriteFault(fault);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary><paramref name="say"/> gets the report's path, null without one.</summary>
    public static async void Watch(Task work, Action<string?> say)
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        try
        {
            await work;
        }
        catch (OperationCanceledException)
        {
            // Nothing failed.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string? report = Report(ex);

            // Posted: work that failed at once would speak inside the click that started it.
            _ = dispatcher.BeginInvoke(() =>
            {
                try
                {
                    say(report);
                }
                catch (Exception again) when (again is not OutOfMemoryException)
                {
                    _ = Report(again);
                }
            });
        }
    }
}
