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

    /// <summary>The notice after <paramref name="runs"/> runs that ended without a report (<see cref="RunMark"/>).</summary>
    public static string WithoutReport(int runs, int tabs) =>
        $"the last {(runs == 1 ? "session" : $"{runs} sessions")} ended without closing · {tabs} {(tabs == 1 ? "tab was" : "tabs were")} open";

    public static string ReopenLabel(int tabs) => $"Reopen {tabs} {(tabs == 1 ? "Tab" : "Tabs")}";
}

/// <summary>
/// Exists while the app runs (PLAN.md, When the app fails). Left by a gone process, it means no report could be
/// written: a native crash or power cut.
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
            // Without the file the next start cannot tell, and what an old file says could never be answered.
            Ended = 0;
            s_told = true;
        }
    }

    /// <summary>The user has answered, or there is nothing to say.</summary>
    public static void Told() => s_told = true;

    /// <summary>The app fails and cannot write its report: the mark stays for the next start.</summary>
    public static void Leave() => s_path = null;

    /// <summary>The app ends properly; what the user was not told yet stays for the next start.</summary>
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
                return; // the file is another copy's by now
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
            // The next start says that this run did not close.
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

/// <summary>Holds the exception only: no session, environment or window data.</summary>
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

    /// <summary>The name says which copy of the app failed, as only that copy has its tabs (PLAN.md, When the app fails).</summary>
    public static string Write(Exception exception) => WriteCore(exception, "crash", $"-{SingleInstance.ThisExe}");

    /// <summary>Whether the report's name says which copy failed; older versions' names do not.</summary>
    internal static bool NamesExe(string name) => name.Contains("-exe-", StringComparison.Ordinal);

    /// <summary>For an unobserved task's fault. It is not a crash: the crash notice reads <c>crash-*.txt</c> only.</summary>
    public static string WriteFault(Exception exception) => WriteCore(exception, "fault", string.Empty);

    /// <summary>The files the start clears: crash and fault reports, and the marks of programs that are gone.</summary>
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
    /// Moves another folder's reports here (PLAN.md 4.7): this copy's, unnamed ones, and those so old the start clears
    /// them. The rest wait for their copy. Never throws.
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
                    // Open in another program: try again at the next start.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder is gone or out of reach.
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

    /// <summary>The fault reports, oldest first: their names sort by time.</summary>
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
    /// Recycles reports older than <paramref name="age"/> (PLAN.md 7), except <paramref name="told"/>, named by the
    /// start's notice. A failure waits for the next start. Never throws; runs off the caller's thread.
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
                        // Left for the next start.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
        }
    }
}
