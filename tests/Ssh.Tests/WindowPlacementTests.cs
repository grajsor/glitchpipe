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
