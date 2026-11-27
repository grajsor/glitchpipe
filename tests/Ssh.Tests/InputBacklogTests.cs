using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class InputBacklogTests
{
    [TestMethod]
    public void A_full_backlog_refuses_once_and_recovers_below_half()
    {
        const int limit = 8 * 1024 * 1024;
        var backlog = new InputBacklog(limit);
        int raised = 0;
        backlog.Full += () => raised++;

        Assert.IsTrue(backlog.TryReserve(limit), "the whole budget fits");
        Assert.IsFalse(backlog.TryReserve(1), "one byte over is refused");
        Assert.AreEqual(1, raised, "the refusal is raised once");
        Assert.IsFalse(backlog.TryReserve(1));
        Assert.AreEqual(1, raised, "not again while still full");

        backlog.Release(5 * 1024 * 1024);
        Assert.AreEqual(3 * 1024 * 1024, backlog.Bytes);
        Assert.IsTrue(backlog.TryReserve(1), "below half accepts again");
        Assert.IsFalse(backlog.TryReserve(6 * 1024 * 1024));
        Assert.AreEqual(2, raised, "a new overflow after draining raises again");
    }
}
