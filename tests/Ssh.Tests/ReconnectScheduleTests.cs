using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The auto-reconnect schedule (design 2026-12-11): the stepped delays, the
/// give-up time and the delays field's text. No clock and no UI.
/// </summary>
[TestClass]
public sealed class ReconnectScheduleTests
{
    [TestMethod]
    public void Delays_step_then_repeat_and_parse()
    {
        int[] steps = [5, 15, 30, 60];
        Assert.AreEqual(TimeSpan.FromSeconds(5), ReconnectSchedule.DelayFor(1, steps), "the first try comes quickly");
        Assert.AreEqual(TimeSpan.FromSeconds(15), ReconnectSchedule.DelayFor(2, steps));
        Assert.AreEqual(TimeSpan.FromSeconds(30), ReconnectSchedule.DelayFor(3, steps));
        Assert.AreEqual(TimeSpan.FromSeconds(60), ReconnectSchedule.DelayFor(4, steps));
        Assert.AreEqual(TimeSpan.FromSeconds(60), ReconnectSchedule.DelayFor(9, steps), "the last delay repeats");
        Assert.IsTrue(ReconnectSchedule.TryParseDelays("5,15, 30 ,60", out int[] parsed), "spaces are ignored");
        CollectionAssert.AreEqual(steps, parsed);
        Assert.AreEqual("5, 15, 30, 60", ReconnectSchedule.Format(parsed));
        foreach (string bad in new[] { "", "0", "5;15", "5,,15", "3601", "1,2,3,4,5,6,7,8,9,10,11", "-5", "5.5" })
        {
            Assert.IsFalse(ReconnectSchedule.TryParseDelays(bad, out _), $"refused: '{bad}'");
        }

        Assert.IsFalse(ReconnectSchedule.GiveUpReached(TimeSpan.FromHours(5), TimeSpan.Zero), "0 is never");
        Assert.IsFalse(ReconnectSchedule.GiveUpReached(TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10)));
        Assert.IsTrue(ReconnectSchedule.GiveUpReached(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10)), "at the give-up time it gives up");
    }
}
