using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>Logs with an end: 100 MB continues in a new file, and old logs can go (PLAN.md 5).</summary>
[TestClass]
public sealed class SessionLogTests
{
    private const string Header = "== u@h:22 · started 2026-12-09 10:00:00 ==";

    [TestMethod]
    public void A_full_log_continues_in_a_new_file()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ssh-log-" + Guid.NewGuid().ToString("N"));
        try
        {
            SessionLog log = SessionLog.Start(folder, "web", Header, timestamps: false, maxBytes: 200);
            try
            {
                for (int line = 0; line < 30; line++)
                {
                    log.Write("0123456789\n");
                }
            }
            finally
            {
                log.Stop();
            }

            string[] files = [.. Directory.GetFiles(folder, "web-*.log").OrderBy(File.GetCreationTimeUtc).ThenBy(file => file.Length)];
            Assert.AreEqual(2, files.Length, "exactly two files");
            string[] first = File.ReadAllLines(files[0]);
            string[] second = File.ReadAllLines(files[1]);
            StringAssert.EndsWith(first[^1], $"== continued in {Path.GetFileName(files[1])} ==", "the first continues in the second");
            Assert.AreEqual(Header, second[0], "the second keeps the header");
            Assert.AreEqual($"== continued from {Path.GetFileName(files[0])} ==", second[1], "and says where it came from");
            StringAssert.StartsWith(second[^1], "== stopped ", "the last line is the stop");
            string[] lines = [.. first.Concat(second).Where(line => !line.StartsWith("== ", StringComparison.Ordinal))];
            CollectionAssert.AreEqual(Enumerable.Repeat("0123456789", 30).ToArray(), lines, "the output lines, in order");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void Only_this_apps_old_logs_are_removed()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ssh-logs-" + Guid.NewGuid().ToString("N"));
        string sub = Path.Combine(folder, "sub");
        Directory.CreateDirectory(sub);
        DateTime now = DateTime.UtcNow;
        DateTime tenDays = now.AddDays(-10);
        string oldApp = Path.Combine(folder, "old-app.log");
        string newApp = Path.Combine(folder, "new-app.log");
        string oldOther = Path.Combine(folder, "old-other.log");
        string oldTxt = Path.Combine(folder, "old-app.txt");
        string subLog = Path.Combine(sub, "old.log");
        try
        {
            File.WriteAllText(oldApp, Header + "\nold\n");
            File.WriteAllText(newApp, Header + "\nnew\n");
            File.WriteAllText(oldOther, "hello\n");
            File.WriteAllText(oldTxt, Header + "\nold\n");
            File.WriteAllText(subLog, Header + "\nsub\n");
            File.SetLastWriteTimeUtc(oldApp, tenDays);
            File.SetLastWriteTimeUtc(newApp, now);
            File.SetLastWriteTimeUtc(oldOther, tenDays);
            File.SetLastWriteTimeUtc(oldTxt, tenDays);
            File.SetLastWriteTimeUtc(subLog, tenDays);

            CollectionAssert.AreEqual(new[] { oldApp }, LogSweep.Old(folder, 7, now).ToArray(), "the app's old log only");
            CollectionAssert.AreEqual(Array.Empty<string>(), LogSweep.Old(folder, 0, now).ToArray(), "0 keeps them all");
            CollectionAssert.AreEqual(Array.Empty<string>(), LogSweep.Old(Path.Combine(folder, "missing"), 7, now).ToArray(), "a missing folder");
            Assert.IsTrue(LogSweep.IsHeader(Header), "the app's header");
            Assert.IsFalse(LogSweep.IsHeader("== stopped 2026-12-09 10:00:00 =="), "a stop line is not a header");
            Assert.IsTrue(LogSweep.CanRecycle(folder), "a temp folder is on a fixed disk");
            Assert.IsFalse(LogSweep.CanRecycle(@"\\server\share\logs"), "a UNC path has no Recycle Bin");
            CollectionAssert.AreEqual(Array.Empty<string>(), LogSweep.Old(@"\\server\share\logs", 7, now).ToArray(), "a UNC path is not read");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void A_long_local_header_is_still_this_apps_log()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ssh-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        DateTime now = DateTime.UtcNow;
        string local = Path.Combine(folder, "local.log");
        string huge = Path.Combine(folder, "huge.log");
        string header = "== local · " + new string('x', AppSettings.MaxLocalProgram) + @" · in C:\" + new string('d', 250) + " · started 2026-12-09 10:00:00 ==";
        try
        {
            File.WriteAllText(local, header + "\nold\n");
            File.WriteAllText(huge, "== local · " + new string('x', 9 * 1024) + " · started 2026-12-09 10:00:00 ==\nold\n");
            File.SetLastWriteTimeUtc(local, now.AddDays(-10));
            File.SetLastWriteTimeUtc(huge, now.AddDays(-10));
            Assert.IsTrue(LogSweep.IsHeader(header), "a local log's header");
            CollectionAssert.AreEqual(new[] { local }, LogSweep.Old(folder, 7, now).ToArray(), "a header over 512 bytes is read whole; one over 8 KiB is not taken for the app's");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
