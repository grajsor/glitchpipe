using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>The crash notice's words, with how many tabs were open (PLAN.md 7).</summary>
public static class CrashNotice
{
    public static string Text(string report, int tabs) => tabs <= 0
        ? $"the last session ended with an error · report in {report}"
        : $"the last session ended with an error · {tabs} {(tabs == 1 ? "tab was" : "tabs were")} open · report in {report}";

    public static string ReopenLabel(int tabs) => $"Reopen {tabs} {(tabs == 1 ? "Tab" : "Tabs")}";
}

/// <summary>A crash report with the exception only: no session, environment or window data.</summary>
public static class CrashReport
{
    public static string DirectoryPath
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("SSH_CRASH_DIR");
            return string.IsNullOrWhiteSpace(overridden)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ssh")
                : overridden;
        }
    }

    public static string Write(Exception exception) => WriteCore(exception, "crash");

    /// <summary>
    /// An unobserved task's fault is reported, but it is not a crash: the
    /// notice reads <c>crash-*.txt</c> only (vetting B-7).
    /// </summary>
    public static string WriteFault(Exception exception) => WriteCore(exception, "fault");

    /// <summary>The report patterns the start clears, crash and fault alike.</summary>
    private static readonly string[] ReportPatterns = ["crash-*.txt", "fault-*.txt"];

    private static string WriteCore(Exception exception, string prefix)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Directory.CreateDirectory(DirectoryPath);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string path = Path.Combine(DirectoryPath, $"{prefix}-{stamp}.txt");
        for (int copy = 2; File.Exists(path); copy++)
        {
            path = Path.Combine(DirectoryPath, $"{prefix}-{stamp}-{copy}.txt");
        }

        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        string text =
            $"version: {version}\n" +
            $"os: {RuntimeInformation.OSDescription}\n" +
            $"utc: {DateTime.UtcNow:O}\n" +
            $"exception: {Describe(exception)}\n";
        SafeFile.WriteAllText(path, text);
        return path;
    }

    public static string? Newest()
    {
        try
        {
            return Directory.Exists(DirectoryPath)
                ? Directory.EnumerateFiles(DirectoryPath, "crash-*.txt")
                    .OrderByDescending(path => path, StringComparer.Ordinal)
                    .FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves every report older than <paramref name="age"/> to the Recycle Bin
    /// (PLAN.md 7); one that cannot be moved is left for the next start. Never
    /// throws: the start schedules it off the caller's thread.
    /// </summary>
    public static void RemoveOld(TimeSpan age)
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
                        if (File.GetLastWriteTimeUtc(path) < cutoff)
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

    private static string Describe(Exception exception)
    {
        var text = new System.Text.StringBuilder();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            _ = text.Append(current.GetType().FullName).Append(": ").AppendLine(current.Message);
            _ = text.AppendLine(current.StackTrace);
            if (current.InnerException is not null)
            {
                _ = text.AppendLine("--- inner ---");
            }
        }

        return text.ToString();
    }
}
