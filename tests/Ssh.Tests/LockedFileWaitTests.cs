using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class LockedFileWaitTests
{
    [TestMethod]
    public async Task A_wait_asks_again_while_the_file_is_locked()
    {
        string path = Path.GetTempFileName();
        try
        {
            var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            int reads = 0;
            await AppDriver.WaitAsync(
                () =>
                {
                    if (++reads == 2)
                    {
                        writer.Dispose();
                    }

                    return File.ReadAllText(path).Length == 0;
                },
                TimeSpan.FromSeconds(5),
                "the file to be readable");
            Assert.AreEqual(2, reads, "the first read met the lock");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
