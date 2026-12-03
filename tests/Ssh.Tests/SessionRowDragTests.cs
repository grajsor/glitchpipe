using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// How a drag held near the drawer's list edge scrolls it (PLAN.md 4.2): a
/// row at a time, faster the deeper into the 40 DIP zone, nothing outside it.
/// </summary>
[TestClass]
public sealed class SessionRowDragTests
{
    private const double Height = 300;

    [TestMethod]
    [DataRow(41.0)]
    [DataRow(150.0)]
    [DataRow(259.0)]
    public void Outside_the_zones_nothing_scrolls(double y) =>
        Assert.AreEqual(0, SessionRowDrag.AutoScroll(y, Height).Direction);

    [TestMethod]
    [DataRow(-5.0)]
    [DataRow(305.0)]
    public void Off_the_list_nothing_scrolls(double y) =>
        Assert.AreEqual(0, SessionRowDrag.AutoScroll(y, Height).Direction, "the no-folder bar above, the footer below");

    [TestMethod]
    public void Near_the_top_it_scrolls_up_and_near_the_bottom_down()
    {
        Assert.AreEqual(-1, SessionRowDrag.AutoScroll(10, Height).Direction);
        Assert.AreEqual(1, SessionRowDrag.AutoScroll(290, Height).Direction);
    }

    [TestMethod]
    public void Deeper_into_the_zone_is_faster()
    {
        Assert.AreEqual(150, SessionRowDrag.AutoScroll(40, Height).Interval.TotalMilliseconds, 0.5, "at the zone's inner edge, slowest");
        Assert.AreEqual(95, SessionRowDrag.AutoScroll(20, Height).Interval.TotalMilliseconds, 0.5, "half way");
        Assert.AreEqual(40, SessionRowDrag.AutoScroll(0, Height).Interval.TotalMilliseconds, 0.5, "against the edge, fastest");
        Assert.AreEqual(95, SessionRowDrag.AutoScroll(280, Height).Interval.TotalMilliseconds, 0.5, "the bottom zone the same");
    }

    [TestMethod]
    public void The_drop_line_stays_in_the_list()
    {
        // The list is 100 to 400.
        Assert.AreEqual(149, SessionRowDrag.LineTop(150, 150, true, 100, 400), "on the edge between two rows");
        Assert.AreEqual(249, SessionRowDrag.LineTop(null, 250, false, 100, 400), "below the last row");
        Assert.AreEqual(100, SessionRowDrag.LineTop(60, null, true, 100, 400), "the edge is above the list");
        Assert.AreEqual(398, SessionRowDrag.LineTop(null, 500, false, 100, 400), "the edge is below the list");
        Assert.AreEqual(100, SessionRowDrag.LineTop(null, null, true, 100, 400), "no row there, above the pointer");
        Assert.AreEqual(398, SessionRowDrag.LineTop(null, null, false, 100, 400), "no row there, below the pointer");
    }
}
