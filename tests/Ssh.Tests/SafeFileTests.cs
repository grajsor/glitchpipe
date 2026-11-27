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
