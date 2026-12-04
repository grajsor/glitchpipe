using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The upload's pace (PLAN.md 7.1): a refused write must not wait for ever.</summary>
[TestClass]
public sealed class PacedStreamTests
{
    [TestMethod]
    public async Task A_refused_write_lets_a_block_through()
    {
        using var source = new MemoryStream(new byte[1024 * 1024]);
        long confirmed = 0;
        bool stopped = false;
        using var signal = new SemaphoreSlim(0);
        using var paced = new PacedStream(source, () => 64 * 1024, () => confirmed, () => stopped, signal);
        byte[] buffer = new byte[32 * 1024];

        Assert.AreEqual(32 * 1024, await paced.ReadAsync(buffer), "under the limit");
        Assert.AreEqual(32 * 1024, await paced.ReadAsync(buffer), "still under the limit");

        var watch = Stopwatch.StartNew();
        Task<int> third = paced.ReadAsync(buffer).AsTask();
        Assert.AreEqual(32 * 1024, await third.WaitAsync(TimeSpan.FromSeconds(5)), "one block goes through after 2 s");
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(5), $"the third read answered in {watch.Elapsed.TotalSeconds:0.0} s");

        stopped = true;
        Assert.AreEqual(0, await paced.ReadAsync(buffer), "a stopped copy reads nothing more");
    }
}
