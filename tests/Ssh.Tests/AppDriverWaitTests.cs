using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
[TestCategory("Acceptance")]
public sealed class AppDriverWaitTests
{
    public TestContext TestContext { get; set; } = null!;

    [AssemblyCleanup]
    public static void WriteCounters()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_UIA_FILE") is { Length: > 0 } path)
        {
            File.WriteAllText(path, AppDriver.UiaCounters);
        }

        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_TIME_FILE") is { Length: > 0 } timing)
        {
            File.WriteAllText(timing, AppDriver.TimeCounters);
        }
    }

    [TestMethod]
    public async Task A_marker_that_scrolled_off_is_still_found()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE") != "1")
        {
            Assert.Inconclusive("set SSH_ACCEPTANCE=1 to run acceptance tests");
        }

        string directory = Path.Combine(Path.GetTempPath(), "shh-wait-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string[] host = File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "out", "host_ed25519.pub")).Split(' ');
            File.WriteAllText(
                Path.Combine(directory, "known_hosts"),
                $"[{FixtureHost.Address}]:2222 {host[0]} {host[1]}\n");
            string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
                ? published
                : Path.Combine(FixtureHost.RepoRoot, "Ssh.App.exe");
            await using AppDriver app = await AppDriver.StartAsync(exe, directory);
            _ = await app.ConnectAsync(
                $"sshtest@{FixtureHost.Address}:2222",
                keyPath: Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "out", "client_ed25519"));
            Term term = await app.ActiveTerminalAsync();
            await term.RunAsync("echo mark-$((6*7))");
            await term.WaitForAsync("mark-42");
            await term.RunAsync("seq 1 3000");
            await term.WaitForAsync("3000");
            Assert.IsFalse(
                term.VisibleText().Contains("mark-42", StringComparison.Ordinal),
                "the marker has left the visible rows");
            TestContext.WriteLine($"visible={term.VisibleText().Length} full={term.Text().Length}");

            var watch = Stopwatch.StartNew();
            await term.WaitForAsync("mark-42");
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(15), "the full read found the marker");
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
