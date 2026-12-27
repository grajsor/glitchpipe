using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>The crash notice's words, with how many tabs were open (PLAN.md 7).</summary>
public static class CrashNotice
{
    public static string Text(string report, int tabs) => tabs <= 0
        ? $"the last session ended with an error · report in {report}"
        : $"the last session ended with an error · {tabs} {(tabs == 1 ? "tab was" : "tabs were")} open · report in {report}";

    /// <summary>After <paramref name="runs"/> runs that ended without a report (<see cref="RunMark"/>).</summary>
    public static string WithoutReport(int runs, int tabs) =>
        $"the last {(runs == 1 ? "session" : $"{runs} sessions")} ended without closing · {tabs} {(tabs == 1 ? "tab was" : "tabs were")} open";

    public static string ReopenLabel(int tabs) => $"Reopen {tabs} {(tabs == 1 ? "Tab" : "Tabs")}";
}

/// <summary>
/// A file that stands while the app runs (PLAN.md, When the app fails): one whose process is gone tells of an end that could
/// write no report, a crash in native code or a power cut.
/// </summary>
public static class RunMark
{
    private static string? s_path;
    private static bool s_told;

    /// <summary>How many runs in a row ended like that before this one.</summary>
    public static int Ended { get; private set; }

    public static void Begin(string instance)
    {
        string path = Path.Combine(CrashReport.DirectoryPath, $"running-{instance}.txt");
        try
        {
            Ended = File.Exists(path) ? EndedBefore(File.ReadAllText(path)) : 0;
            s_told = Ended == 0;
            Directory.CreateDirectory(CrashReport.DirectoryPath);
            Write(path, Environment.ProcessId, StartOf(Process.GetCurrentProcess()));
            s_path = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Without the file the next start cannot tell, as before there was one. What an old one says could never be answered.
            Ended = 0;
            s_told = true;
        }
    }

    /// <summary>The user has answered, or there is nothing to say.</summary>
    public static void Told() => s_told = true;

    /// <summary>The app fails and cannot write its report: the mark stays, and the next start says so.</summary>
    public static void Leave() => s_path = null;

    /// <summary>The app ends properly. What the user was not told yet stays for the next start.</summary>
    public static void End()
    {
        if (Interlocked.Exchange(ref s_path, null) is not { } path)
        {
            return;
        }

        try
        {
            if (!File.ReadAllText(path).StartsWith($"{Environment.ProcessId} ", StringComparison.Ordinal))
            {
                return; // another copy's by now
            }

            if (s_told)
            {
                File.Delete(path);
            }
            else
            {
                Write(path, 0, 0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start says that this one did not close.
        }
    }

    private static void Write(string path, int process, long started) =>
        File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"{process} {started} {Ended}"));

    private static int EndedBefore(string mark) =>
        Read(mark) is not { } read ? 1 // half written: that run ended at once
        : read.Process == 0 ? read.Ended
        : IsRunning(read.Process, read.Started) ? 0
        : read.Ended + 1;

    /// <summary>Whether the program that a mark stands for still runs.</summary>
    internal static bool IsOfRunning(string path) => Read(File.ReadAllText(path)) is { } read && IsRunning(read.Process, read.Started);

    private static (int Process, long Started, int Ended)? Read(string mark) =>
        mark.Split(' ') is [var id, var started, var ended] &&
        int.TryParse(id, CultureInfo.InvariantCulture, out int process) &&
        long.TryParse(started, CultureInfo.InvariantCulture, out long start) &&
        int.TryParse(ended, CultureInfo.InvariantCulture, out int before) && before is >= 0 and <= 1000
            ? (process, start, before)
            : null;

    private static bool IsRunning(int id, long start)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return StartOf(process) == start;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static long StartOf(Process process) => process.StartTime.ToUniversalTime().Ticks;
}

/// <summary>A crash report with the exception only: no session, environment or window data.</summary>
public static class CrashReport
{
    public static string DirectoryPath
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("SSH_CRASH_DIR");
            return string.IsNullOrWhiteSpace(overridden) ? AppFolders.Local : overridden;
        }
    }

    /// <summary>The report's name says which copy of the app failed: only that one has its tabs (PLAN.md, When the app fails).</summary>
    public static string Write(Exception exception) => WriteCore(exception, "crash", $"-{SingleInstance.ThisExe}");

    /// <summary>Whether a report's name says which copy failed; an older version's does not.</summary>
    internal static bool NamesExe(string name) => name.Contains("-exe-", StringComparison.Ordinal);

    /// <summary>
    /// An unobserved task's fault is reported, but it is not a crash: the
    /// notice reads <c>crash-*.txt</c> only (vetting B-7).
    /// </summary>
    public static string WriteFault(Exception exception) => WriteCore(exception, "fault", string.Empty);

    /// <summary>The files the start clears: crash and fault reports alike, and the marks of programs that are gone.</summary>
    private static readonly string[] ReportPatterns = ["crash-*.txt", "fault-*.txt", "running-*.txt"];

    private static string WriteCore(Exception exception, string prefix, string exe)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Directory.CreateDirectory(DirectoryPath);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string path = Path.Combine(DirectoryPath, $"{prefix}-{stamp}{exe}.txt");
        for (int copy = 2; File.Exists(path); copy++)
        {
            path = Path.Combine(DirectoryPath, $"{prefix}-{stamp}{exe}-{copy}.txt");
        }

        string text =
            $"version: {AppVersion.Current()}\n" +
            $"os: {RuntimeInformation.OSDescription}\n" +
            $"utc: {DateTime.UtcNow:O}\n" +
            $"exception: {exception}\n";
        SafeFile.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// Another folder's reports come here (PLAN.md 4.7): this copy's own, those that name no copy, and marks and reports so
    /// old that the start clears them. The others wait for the copy they are of. Never throws.
    /// </summary>
    internal static void TakeFrom(string folder)
    {
        try
        {
            foreach (string path in ReportPatterns.SelectMany(pattern => Directory.GetFiles(folder, pattern)))
            {
                try
                {
                    string name = Path.GetFileName(path);
                    bool mark = name.StartsWith("running-", StringComparison.Ordinal);
                    if ((name.Contains(SingleInstance.ThisExe, StringComparison.Ordinal) || (!mark && !NamesExe(name)) ||
                            File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - TimeSpan.FromDays(30)) &&
                        !(mark && RunMark.IsOfRunning(path)))
                    {
                        Directory.CreateDirectory(DirectoryPath);
                        File.Move(path, Path.Combine(DirectoryPath, name), overwrite: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Open in another program: the next start.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is gone, or away.
        }
    }

    /// <summary>The newest crash report that is not another copy's.</summary>
    public static string? Newest()
    {
        try
        {
            return Directory.Exists(DirectoryPath)
                ? Directory.EnumerateFiles(DirectoryPath, "crash-*.txt")
                    .Where(path => Path.GetFileName(path) is var name && (!NamesExe(name) || name.Contains(SingleInstance.ThisExe, StringComparison.Ordinal)))
                    .OrderByDescending(path => path, StringComparer.Ordinal)
                    .FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The fault reports, oldest first: their names begin with the time.</summary>
    public static string[] Faults()
    {
        try
        {
            string[] reports = Directory.Exists(DirectoryPath) ? Directory.GetFiles(DirectoryPath, "fault-*.txt") : [];
            Array.Sort(reports, StringComparer.Ordinal);
            return reports;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Moves every report older than <paramref name="age"/> to the Recycle Bin
    /// (PLAN.md 7), but not <paramref name="told"/>, which the start's notice
    /// names; one that cannot be moved is left for the next start. Never
    /// throws: the start schedules it off the caller's thread.
    /// </summary>
    public static void RemoveOld(TimeSpan age, string? told = null)
    {
        if (age <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            if (!Directory.Exists(DirectoryPath))
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow - age;
            foreach (string pattern in ReportPatterns)
            {
                foreach (string path in Directory.EnumerateFiles(DirectoryPath, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (path != told && File.GetLastWriteTimeUtc(path) < cutoff && !RunMark.IsOfRunning(path))
                        {
                            RecycleBin.SendAsync(path, IntPtr.Zero).GetAwaiter().GetResult();
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        // A report that cannot be moved is left; the next start tries again.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
        }
    }
}
