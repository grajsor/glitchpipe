using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SafeFileTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-safe-file-" + Guid.NewGuid().ToString("N"));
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
    /// Another instance that hangs while holding a file's lock must not freeze
    /// this one: the wait gives up with a one-line IOException the callers
    /// already show.
    /// </summary>
    [TestMethod]
    public void A_lock_held_elsewhere_times_out_with_a_message()
    {
        string path = Path.Combine(_directory, "sessions.json");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using (SafeFile.Lock(path))
            {
                held.Set();
                release.Wait();
            }
        });
        holder.Start();
        held.Wait();
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            IOException error = Assert.ThrowsExactly<IOException>(() => SafeFile.Lock(path, TimeSpan.FromMilliseconds(200)).Dispose());
            Assert.IsTrue(watch.ElapsedMilliseconds < 2000, "it gave up, it did not wait forever");
            StringAssert.Contains(error.Message, "another window is saving sessions.json");
        }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    /// <summary>A lock whose owner died without releasing it is taken over, not a failure.</summary>
    [TestMethod]
    public void An_abandoned_lock_is_taken_over()
    {
        string path = Path.Combine(_directory, "settings.json");
        var owner = new Thread(() => _ = SafeFile.Lock(path)); // never disposed: the thread ends owning it
        owner.Start();
        owner.Join();

        using (SafeFile.Lock(path, TimeSpan.FromSeconds(2)))
        {
        }

        SafeFile.WriteAllText(path, "{}");
        Assert.AreEqual("{}", File.ReadAllText(path));
    }

    [TestMethod]
    public void A_failed_write_leaves_the_old_file_and_no_temp()
    {
        string path = Path.Combine(_directory, "sessions.json");
        File.WriteAllText(path, "old");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            try
            {
                SafeFile.WriteAllText(path, "new");
                Assert.Fail("a read-only target must fail the write");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Expected.
            }

            File.SetAttributes(path, FileAttributes.Normal);
            Assert.AreEqual("old", File.ReadAllText(path));
            Assert.AreEqual(0, Directory.GetFiles(_directory, "*.tmp").Length, "a failed write must not leave a temp");
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        // Another program reading the file for a moment (a virus scanner, a
        // sync tool, a test's poll) must not fail the save: Windows refuses
        // the replace while the file is open, so the write waits it out.
        using (var release = new ManualResetEventSlim())
        {
            var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Task holder = Task.Run(() =>
            {
                Thread.Sleep(300);
                // The release first: the write cannot finish before it, whatever
                // order the dispose and the signal take (vetting M-17).
                release.Set();
                reader.Dispose();
            });
            SafeFile.WriteAllText(path, "after the reader");
            Assert.IsTrue(release.IsSet, "the write waited for the reader to let go");
            holder.Wait();
            Assert.AreEqual("after the reader", File.ReadAllText(path));
        }

        // A file that stays held still fails, after about a second, and leaves
        // the old text and no temp.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                SafeFile.WriteAllText(path, "never");
                Assert.Fail("a file held open must fail the write in the end");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Assert.IsTrue(watch.Elapsed >= TimeSpan.FromMilliseconds(800), $"it waited before giving up: {watch.ElapsedMilliseconds} ms");
                Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(5), $"it did not wait long: {watch.ElapsedMilliseconds} ms");
            }
        }

        Assert.AreEqual("after the reader", File.ReadAllText(path));
        Assert.AreEqual(0, Directory.GetFiles(_directory, "*.tmp").Length, "a held file leaves no temp");
    }

    [TestMethod]
    public async Task Two_writers_on_one_path_leave_one_complete_text()
    {
        string path = Path.Combine(_directory, "sessions.json");
        string first = new('a', 128 * 1024);
        string second = new('b', 128 * 1024);

        await Task.WhenAll(
            Task.Run(() => SafeFile.WriteAllText(path, first)),
            Task.Run(() => SafeFile.WriteAllText(path, second)));

        string written = File.ReadAllText(path);
        Assert.IsTrue(written == first || written == second, "one complete text, never a mix");
        Assert.AreEqual(0, Directory.GetFiles(_directory, "*.tmp").Length);
    }
}
