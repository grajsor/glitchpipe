using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class KeyTraceFileTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-key-trace-" + Guid.NewGuid().ToString("N"));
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
    /// Four threads appending at once must not lose each other's lines: the key
    /// trace has one writer with one lock, not one <c>File.AppendAllText</c> per
    /// caller (found in the ui-load vet: a <c>ui-load</c> tick on the timer thread
    /// could make the driver's <c>chord-marker</c> line vanish).
    /// </summary>
    [TestMethod]
    public void Writers_on_four_threads_lose_no_line()
    {
        string path = Path.Combine(_directory, "key-trace.txt");
        using var barrier = new Barrier(4);
        var threads = new Thread[4];
        for (int at = 0; at < threads.Length; at++)
        {
            int id = at;
            threads[at] = new Thread(() =>
            {
                barrier.SignalAndWait();
                for (int n = 0; n < 2000; n++)
                {
                    KeyTraceFile.Append(path, $"t{id}-{n}");
                }
            });
            threads[at].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        string[] lines = [.. File.ReadAllLines(path).Where(line => line.Length > 0)];
        Assert.AreEqual(8000, lines.Length, "every line of four concurrent writers is in the file");
        Assert.AreEqual(8000, lines.Distinct().Count(), "no line is written twice");
    }
}
