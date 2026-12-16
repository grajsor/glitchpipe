using System.IO;
using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class WindowPlacementTests
{
    private static readonly Rect Screen = new(0, 0, 1920, 1080);
    private static readonly Rect Work = new(0, 0, 1920, 1040);

    [TestMethod]
    public void A_placement_round_trips()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-window-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var placement = new WindowPlacement(120, 80, 1000, 600, false) { RdpStripPinned = true };
            WindowPlacement.Save(placement, path);
            Assert.AreEqual(placement, WindowPlacement.Load(path));
            string without = File.ReadAllText(path).Replace(",\"RdpStripPinned\":true", string.Empty, StringComparison.Ordinal);
            File.WriteAllText(path, without);
            Assert.IsFalse(WindowPlacement.Load(path)!.RdpStripPinned, "a file without the property loads unpinned");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void An_off_screen_rectangle_centres_the_default()
    {
        WindowPlacement placement = WindowPlacement.Clamp(new WindowPlacement(9000, 9000, 1000, 600, false), Screen, Work);
        Assert.AreEqual(WindowPlacement.DefaultWidth, placement.Width);
        Assert.AreEqual(WindowPlacement.DefaultHeight, placement.Height);
        Assert.AreEqual(320, placement.Left, 0.1);
        Assert.AreEqual(100, placement.Top, 0.1);
    }

    [TestMethod]
    public void A_rectangle_bigger_than_its_work_area_is_fitted_into_it()
    {
        // 1920 x 1200 at 150%: a 1280 x 752 work area above the taskbar (2026-12-16).
        var small = new Rect(0, 0, 1280, 752);
        var second = new Rect(1280, 0, 2560, 1400);
        var both = new Rect(0, 0, 3840, 1440);

        WindowPlacement fitted = WindowPlacement.Clamp(new WindowPlacement(0, 30, 1280, 840, false), both, small, [small, second]);
        Assert.AreEqual((0.0, 0.0, 1280.0, 752.0), (fitted.Left, fitted.Top, fitted.Width, fitted.Height), "shrunk to the work area and kept inside it");

        WindowPlacement centred = WindowPlacement.Centered(small);
        Assert.AreEqual((1280.0, 752.0), (centred.Width, centred.Height), "the default shrinks on a small work area");
        Assert.AreEqual((WindowPlacement.DefaultWidth, WindowPlacement.DefaultHeight), (WindowPlacement.Centered(Work).Width, WindowPlacement.Centered(Work).Height), "and stays whole on a big one");

        WindowPlacement wide = WindowPlacement.Clamp(new WindowPlacement(1400, 100, 2000, 1200, false), both, small, [small, second]);
        Assert.AreEqual((1400.0, 100.0, 2000.0, 1200.0), (wide.Left, wide.Top, wide.Width, wide.Height), "a window on a bigger second monitor keeps its size there");

        WindowPlacement floor = WindowPlacement.Clamp(new WindowPlacement(0, 0, 1280, 840, false), new Rect(0, 0, 800, 480), new Rect(0, 0, 800, 480));
        Assert.AreEqual((WindowPlacement.MinWidth, WindowPlacement.MinHeight), (floor.Width, floor.Height), "never below the minimum");
    }

    [TestMethod]
    public void A_tiny_rectangle_is_raised_to_the_minimum()
    {
        WindowPlacement placement = WindowPlacement.Clamp(new WindowPlacement(100, 100, 400, 200, false), Screen, Work);
        Assert.AreEqual(WindowPlacement.MinWidth, placement.Width);
        Assert.AreEqual(WindowPlacement.MinHeight, placement.Height);
    }

    [TestMethod]
    public void A_bad_file_means_the_default()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-window-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "not json");
            Assert.IsNull(WindowPlacement.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
