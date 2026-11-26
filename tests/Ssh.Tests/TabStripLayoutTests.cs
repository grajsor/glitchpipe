using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class TabStripLayoutTests
{
    private static readonly double[] FivePills = [60, 60, 60, 60, 60];

    private static readonly double[] NoPills = [];

    [TestMethod]
    public void Titles_stop_at_the_maximum()
    {
        Assert.AreEqual(120, TabStripLayout.TitleWidth(1000, FivePills));
    }

    [TestMethod]
    public void At_the_minimum_the_strip_does_not_scroll_yet()
    {
        double available = 500;

        Assert.AreEqual(40, TabStripLayout.TitleWidth(available, FivePills));
        Assert.IsFalse(TabStripLayout.Overflows(available, FivePills));
    }

    [TestMethod]
    public void Below_the_minimum_the_strip_scrolls()
    {
        double available = 450;

        Assert.AreEqual(40, TabStripLayout.TitleWidth(available, FivePills));
        Assert.IsTrue(TabStripLayout.Overflows(available, FivePills));
    }

    [TestMethod]
    public void No_pills_ask_for_the_widest_title()
    {
        Assert.AreEqual(120, TabStripLayout.TitleWidth(1000, NoPills));
        Assert.IsFalse(TabStripLayout.Overflows(1000, NoPills));
    }

    [TestMethod]
    public void The_space_left_is_shared_evenly()
    {
        Assert.AreEqual(64, TabStripLayout.TitleWidth(620, FivePills));
    }
}
