using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class WaitTraceTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-wait-trace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>
    /// A driver wait writes one line naming the test, the wait and its time; a
    /// wait that times out still writes its line, marked so.
    /// </summary>
    [TestMethod]
    public async Task A_wait_writes_one_line_and_a_timeout_says_so()
    {
        string path = Path.Combine(_directory, "driver-waits.txt");
        string? pathBefore = WaitTrace.Path;
        string testBefore = WaitTrace.Test;
        try
        {
            WaitTrace.Path = path;
            WaitTrace.Test = "unit";

            await AppDriver.WaitAsync(() => true, TimeSpan.FromSeconds(1), "ready");
            await Assert.ThrowsExactlyAsync<TimeoutException>(
                () => AppDriver.WaitAsync(() => false, TimeSpan.FromMilliseconds(200), "never"));

            string[] lines = File.Exists(path)
                ? [.. File.ReadAllLines(path).Where(line => line.Length > 0)]
                : [];
            Assert.AreEqual(2, lines.Length, "one line per wait: " + string.Join(" | ", lines));
            StringAssert.Matches(lines[0], new Regex(@" unit wait \d+ ready$"));
            StringAssert.Matches(lines[1], new Regex(@" unit wait \d+ never \(timed out\)$"));
        }
        finally
        {
            WaitTrace.Path = pathBefore;
            WaitTrace.Test = testBefore;
        }
    }
}
