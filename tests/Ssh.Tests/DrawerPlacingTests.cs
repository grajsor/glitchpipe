using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// Where the session drawer opens relative to the keyboard tab group
/// (PLAN.md 7, drawerPlacement): the pure geometry the overlay places it by.
/// </summary>
[TestClass]
public sealed class DrawerPlacingTests
{
    private const double Delta = 0.001;

    private static void AssertRect(Rect expected, Rect actual, string what)
    {
        Assert.AreEqual(expected.X, actual.X, Delta, what + ".X");
        Assert.AreEqual(expected.Y, actual.Y, Delta, what + ".Y");
        Assert.AreEqual(expected.Width, actual.Width, Delta, what + ".Width");
        Assert.AreEqual(expected.Height, actual.Height, Delta, what + ".Height");
    }

    [TestMethod]
    public void The_drawer_goes_where_its_setting_says()
    {
        var area = new Rect(0, 0, 1280, 800);
        var lowerGroup = new Rect(0, 406, 1280, 394);

        AssertRect(
            new Rect(0, 406, 300, 394),
            DrawerPlacing.Bounds(DrawerPlacement.Group, area, lowerGroup, plusLeft: 0, desiredHeight: 600),
            "inside the lower group");
        AssertRect(
            new Rect(646, 0, 300, 800),
            DrawerPlacing.Bounds(DrawerPlacement.Group, area, new Rect(646, 0, 634, 800), plusLeft: 0, desiredHeight: 600),
            "inside the right column group");
        AssertRect(
            new Rect(980, 0, 300, 800),
            DrawerPlacing.Bounds(DrawerPlacement.Group, area, new Rect(1100, 0, 180, 800), plusLeft: 0, desiredHeight: 600),
            "never past the area's right edge");

        AssertRect(
            new Rect(900, 406, 300, 394),
            DrawerPlacing.Bounds(DrawerPlacement.Plus, area, lowerGroup, plusLeft: 900, desiredHeight: 600),
            "at most to the window's bottom (the lower group's is the same)");
        AssertRect(
            new Rect(900, 406, 300, 250),
            DrawerPlacing.Bounds(DrawerPlacement.Plus, area, lowerGroup, plusLeft: 900, desiredHeight: 250),
            "as tall as the drawer wants");
        AssertRect(
            new Rect(980, 406, 300, 394),
            DrawerPlacing.Bounds(DrawerPlacement.Plus, area, lowerGroup, plusLeft: 1200, desiredHeight: 600),
            "under the plus, never past the area's right edge");

        var upperGroup = new Rect(0, 0, 1280, 400);
        AssertRect(
            new Rect(900, 0, 300, 600),
            DrawerPlacing.Bounds(DrawerPlacement.Plus, area, upperGroup, plusLeft: 900, desiredHeight: 600),
            "under the upper +, it hangs over the group below");
        AssertRect(
            new Rect(900, 0, 300, 800),
            DrawerPlacing.Bounds(DrawerPlacement.Plus, area, upperGroup, plusLeft: 900, desiredHeight: double.PositiveInfinity),
            "a long list stops at the window's bottom");

        AssertRect(
            new Rect(0, 0, 300, 800),
            DrawerPlacing.Bounds(DrawerPlacement.Window, area, lowerGroup, plusLeft: 900, desiredHeight: 600),
            "full height as before");
    }
}
