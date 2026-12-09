using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class FullScreenStripTests
{
    private static TimeSpan T(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    [TestMethod]
    public void The_strip_shows_and_hides_by_the_pointer()
    {
        var monitor = new Rect(0, 0, 1920, 1080);
        Assert.IsTrue(FullScreenStrip.InZone(new Point(960, 0), monitor));
        Assert.IsTrue(FullScreenStrip.InZone(new Point(960, 1), monitor));
        Assert.IsTrue(FullScreenStrip.InZone(new Point(640, 0), monitor));
        Assert.IsTrue(FullScreenStrip.InZone(new Point(1279, 0), monitor));
        Assert.IsFalse(FullScreenStrip.InZone(new Point(960, 2), monitor));
        Assert.IsFalse(FullScreenStrip.InZone(new Point(639, 0), monitor));
        Assert.IsFalse(FullScreenStrip.InZone(new Point(1280, 0), monitor));

        var second = new Rect(1920, 0, 2560, 1440);
        Assert.IsTrue(FullScreenStrip.InZone(new Point(3200, 0), second));
        Assert.IsFalse(FullScreenStrip.InZone(new Point(1930, 0), second));
        Assert.IsFalse(FullScreenStrip.InZone(new Point(960, 0), second));

        Assert.IsTrue(FullScreenStrip.Shown(false, true, T(60_000), null, null), "pinned");
        Assert.IsTrue(FullScreenStrip.Shown(false, false, T(2_999), null, null), "three seconds on entering");
        Assert.IsFalse(FullScreenStrip.Shown(false, false, T(3_000), null, null), "then hidden");
        Assert.IsTrue(FullScreenStrip.Shown(true, false, T(1_500), null, T(1_400)), "the linger does not hide it inside its first three seconds");
        Assert.IsFalse(FullScreenStrip.Shown(true, false, T(3_000), null, T(2_900)), "and it goes at three seconds with the pointer away");
        Assert.IsFalse(FullScreenStrip.Shown(false, false, T(9_000), T(299), null), "300 ms of rest");
        Assert.IsTrue(FullScreenStrip.Shown(false, false, T(9_000), T(300), null), "after the dwell");
        Assert.IsTrue(FullScreenStrip.Shown(true, false, T(9_000), T(10), null), "still on it");
        Assert.IsTrue(FullScreenStrip.Shown(true, false, T(9_000), null, T(999)), "one second of linger");
        Assert.IsFalse(FullScreenStrip.Shown(true, false, T(9_000), null, T(1_000)), "the linger ends");
        Assert.IsFalse(FullScreenStrip.Shown(false, false, T(9_000), null, T(10)), "never shown, so nothing to linger");
    }
}
