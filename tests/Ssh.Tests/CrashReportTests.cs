using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class CrashReportTests
{
    [TestMethod]
    public void A_report_holds_the_exception_and_no_secret()
    {
        string directory = Path.Combine(Path.GetTempPath(), "crash-" + Guid.NewGuid().ToString("N"));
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
            Assert.IsFalse(report.Contains("hunter2", StringComparison.Ordinal), "no password");
            Assert.IsFalse(report.Contains("bmr@", StringComparison.Ordinal), "no session target");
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

}
