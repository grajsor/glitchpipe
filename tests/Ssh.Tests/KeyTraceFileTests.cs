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
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the writer thread finished");
        }

        // The writer stays open between appends, so every read shares its write
        // and delete access, as the app's drivers do while the app runs.
        string[] lines = ReadShared(path);
        Assert.AreEqual(8000, lines.Length, "every line of four concurrent writers is in the file");
        Assert.AreEqual(8000, lines.Distinct().Count(), "no line is written twice");

        // The writer stays open between appends (one open per file, not one per
        // line), so a reader must share its write and delete access: the
        // drivers read the trace while the app is still writing it.
        string[] whileOpen = ReadShared(path);
        Assert.AreEqual(8000, whileOpen.Length, "the file reads while its writer is still open");
        CollectionAssert.AreEquivalent(lines, whileOpen, "the open writer has every line on disk");

        // A trace file deleted between appends is recreated by the next append,
        // not written into the deleted file's stale handle.
        File.Delete(path);
        KeyTraceFile.Append(path, "after-delete");
        string[] recreated = ReadShared(path);
        Assert.AreEqual(1, recreated.Length, "one append after a delete leaves one line");
        Assert.AreEqual("after-delete", recreated[0], "the deleted trace file is written again");
        KeyTraceFile.Close(path); // the writer cache never evicts (vetting M-24)
    }

    private static string[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    }
}
