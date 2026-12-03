using System.IO;
using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class RealInputTests
{
    [TestMethod]
    public void ToAbsolute_maps_the_virtual_screen_corners_and_a_point_inside()
    {
        // A monitor left of the primary: the virtual screen starts at -1920.
        var screen = new Rect(-1920, 0, 4480, 1440);

        Assert.AreEqual((0, 0), RealInput.ToAbsolute(-1920, 0, screen), "the top left corner");
        Assert.AreEqual((65535, 65535), RealInput.ToAbsolute(2560, 1440, screen), "the bottom right corner");
        (int x, int y) = RealInput.ToAbsolute(320, 720, screen);
        Assert.AreEqual(32768, x, 1, "the middle column");
        Assert.AreEqual(32768, y, 1, "the middle row");
    }

    [TestMethod]
    public void Available_is_false_with_a_reason_when_there_is_no_marker()
    {
        if (Environment.GetEnvironmentVariable("SSH_REAL_INPUT") == "1" || File.Exists(RealInput.MarkerPath))
        {
            Assert.Inconclusive("real input is allowed here (the build VM); the gate is checked on a machine without it");
        }

        Assert.IsFalse(RealInput.Available);
        StringAssert.Contains(RealInput.Unavailable, "real-input.enabled");
    }
}
