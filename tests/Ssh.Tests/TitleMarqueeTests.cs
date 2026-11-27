using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class TitleMarqueeTests
{
    [TestMethod]
    public void The_title_scrolls_out_pauses_and_back()
    {
        // 120 DIP at 60 DIP/s is 2 s each way, so the period is 6 s.
        (double Seconds, double Offset)[] steps =
        [
            (0, 0),
            (1, 60),
            (2, 120),
            (2.5, 120),
            (3, 120),
            (4, 60),
            (5, 0),
            (5.5, 0),
            (6, 0),
            (7, 60),
        ];
        foreach ((double seconds, double offset) in steps)
        {
            Assert.AreEqual(
                offset,
                TitleMarquee.OffsetAt(TimeSpan.FromSeconds(seconds), overflow: 120),
                0.001,
                $"{seconds} s");
        }
    }

    [TestMethod]
    public void A_title_that_fits_never_moves()
    {
        foreach (double overflow in new[] { 0, -5 })
        {
            foreach (int seconds in new[] { 0, 1, 3 })
            {
                Assert.AreEqual(
                    0,
                    TitleMarquee.OffsetAt(TimeSpan.FromSeconds(seconds), overflow),
                    0.001,
                    $"overflow {overflow} at {seconds} s");
            }
        }
    }
}
