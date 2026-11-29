using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class ForwardedChannelBudgetTests
{
    [TestMethod]
    public void Eight_open_the_ninth_is_refused_and_a_double_dispose_frees_once()
    {
        var budget = new ForwardedChannelBudget(8);
        var opened = new List<Stream>();
        for (int i = 0; i < 8; i++)
        {
            Assert.IsTrue(budget.TryOpen(() => new MemoryStream(), out Stream stream), $"channel {i + 1}");
            opened.Add(stream);
        }

        Assert.AreEqual(8, budget.Open);
        Assert.IsFalse(
            budget.TryOpen(() => throw new InvalidOperationException("must not open"), out Stream refused),
            "the ninth channel is refused");
        Assert.AreSame(Stream.Null, refused, "a refused channel is an empty stream");
        Assert.AreEqual(0, refused.Read(new byte[1], 0, 1), "the server reads the end at once");

        opened[0].Dispose();
        opened[0].Dispose();
        Assert.AreEqual(7, budget.Open, "a double dispose frees only once");
        Assert.IsTrue(budget.TryOpen(() => new MemoryStream(), out Stream again), "a freed slot is reused");
        Assert.AreEqual(8, budget.Open);
        again.Dispose();
        foreach (Stream stream in opened)
        {
            stream.Dispose();
        }

        Assert.AreEqual(0, budget.Open);
    }

    [TestMethod]
    public void A_factory_that_throws_frees_its_slot()
    {
        var budget = new ForwardedChannelBudget(1);

        Assert.ThrowsExactly<InvalidOperationException>(
            () => budget.TryOpen(() => throw new InvalidOperationException("the agent is away"), out _));
        Assert.AreEqual(0, budget.Open, "a channel that never opened does not hold a slot");
        Assert.IsTrue(budget.TryOpen(() => new MemoryStream(), out Stream stream), "the next channel opens");
        stream.Dispose();
    }
}
