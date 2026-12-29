using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class CrashReportTests
{
    [TestMethod]
    public void A_report_holds_the_exception()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ssh-crash-" + Guid.NewGuid().ToString("N"));
        string? before = Environment.GetEnvironmentVariable("SSH_CRASH_DIR");
        Environment.SetEnvironmentVariable("SSH_CRASH_DIR", directory);
        try
        {
            Exception exception;
            try
            {
                throw new InvalidOperationException("the safe message", new IOException("an inner problem"));
            }
            catch (Exception ex)
            {
                exception = ex;
            }

            string path = CrashReport.Write(exception);
            string report = File.ReadAllText(path);

            StringAssert.Contains(report, "System.InvalidOperationException");
            StringAssert.Contains(report, "the safe message");
            StringAssert.Contains(report, "an inner problem");
            StringAssert.Contains(report, "at Ssh.Tests.CrashReportTests");
            Assert.AreEqual(path, CrashReport.Newest());

            // An unobserved task fault is not a crash: its report has its own
            // name, and the crash notice never shows it (vetting B-7).
            string fault = CrashReport.WriteFault(exception);
            StringAssert.StartsWith(Path.GetFileName(fault), "fault-", "a task fault is not a crash");
            StringAssert.Contains(File.ReadAllText(fault), "the safe message");
            Assert.AreEqual(path, CrashReport.Newest(), "the crash notice still finds the crash, not the task fault");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_CRASH_DIR", before);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>
    /// A fault in an async void method or handler ends the app with every tab. Faults watches an action's task instead
    /// (PLAN.md, When the app fails).
    /// </summary>
    [TestMethod]
    public void Only_what_must_end_the_app_is_async_void()
    {
        HashSet<string> allowed =
        [
            "Faults.cs Quiet", "Faults.cs Watch", "MainWindow.xaml.cs OnFirstContentRendered", "MainWindow.Updates.cs UpdateRestart_Click",
            "MainWindow.Reopen.cs ReopenClosed", "MainWindow.Reopen.cs ReopenLastTime",
            "MainWindow.Layouts.cs OpenEveryWindow", "MainWindow.Layouts.cs OpenEveryWindowWithSave",
            "MainWindow.Layouts.cs OpenEveryWindowWithoutSaving",
        ];
        string[] files = Directory.GetFiles(Path.Combine(FixtureHost.RepoRoot, "src", "Ssh.App"), "*.cs");
        string[] found =
        [
            .. files.SelectMany(file => System.Text.RegularExpressions.Regex
                .Matches(
                    string.Join('\n', File.ReadLines(file).Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))),
                    @"\basync void (\w+)\(|\+=\s*async\b")
                .Select(match => $"{Path.GetFileName(file)} {match.Groups[1].Value}")),
        ];
        CollectionAssert.AreEquivalent(allowed.ToArray(), found, string.Join(", ", found));
    }
}
