using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class TabReorderTests
{
    private static readonly double[] Widths = [100, 80, 120];

    [TestMethod]
    public void Not_moved_stays() => Assert.AreEqual(0, TabReorder.TargetIndex(Widths, 0, 0));

    [TestMethod]
    public void Right_edge_on_the_centre_does_not_pass() => Assert.AreEqual(0, TabReorder.TargetIndex(Widths, 0, 40));

    [TestMethod]
    public void Right_edge_past_the_centre_passes() => Assert.AreEqual(1, TabReorder.TargetIndex(Widths, 0, 41));

    [TestMethod]
    public void Past_two_centres_passes_both() => Assert.AreEqual(2, TabReorder.TargetIndex(Widths, 0, 141));

    [TestMethod]
    public void Left_edge_past_the_centre_passes()
    {
        Assert.AreEqual(1, TabReorder.TargetIndex(Widths, 2, -41));
        Assert.AreEqual(2, TabReorder.TargetIndex(Widths, 2, -40));
        Assert.AreEqual(0, TabReorder.TargetIndex(Widths, 2, -131));
    }

    [TestMethod]
    public void Beyond_the_ends_clamps()
    {
        Assert.AreEqual(2, TabReorder.TargetIndex(Widths, 0, 500));
        Assert.AreEqual(0, TabReorder.TargetIndex(Widths, 2, -500));
        Assert.AreEqual(0, TabReorder.TargetIndex(Widths, 1, -500));
    }

    [TestMethod]
    public void One_pill_never_moves() => Assert.AreEqual(0, TabReorder.TargetIndex([100], 0, 300));

    [TestMethod]
    public void Neighbours_slide_into_the_gap()
    {
        Assert.AreEqual(0d, TabReorder.Shift(Widths, 0, 2, 0));
        Assert.AreEqual(-100d, TabReorder.Shift(Widths, 0, 2, 1));
        Assert.AreEqual(-100d, TabReorder.Shift(Widths, 0, 2, 2));
        Assert.AreEqual(120d, TabReorder.Shift(Widths, 2, 0, 0));
        Assert.AreEqual(120d, TabReorder.Shift(Widths, 2, 0, 1));
        Assert.AreEqual(0d, TabReorder.Shift(Widths, 2, 0, 2));
    }

    [TestMethod]
    public void Nothing_slides_without_a_move()
    {
        Assert.AreEqual(0d, TabReorder.Shift(Widths, 1, 1, 0));
        Assert.AreEqual(0d, TabReorder.Shift(Widths, 1, 1, 2));
    }

    [TestMethod]
    public void The_pill_settles_in_its_slot()
    {
        Assert.AreEqual(200d, TabReorder.SlotOffset(Widths, 0, 2));
        Assert.AreEqual(-180d, TabReorder.SlotOffset(Widths, 2, 0));
        Assert.AreEqual(0d, TabReorder.SlotOffset(Widths, 1, 1));
    }
}
