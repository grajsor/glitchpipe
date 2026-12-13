using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class ColorSchemeTests
{
    [TestMethod]
    public void Each_scheme_gives_its_palette_and_xterm_is_the_default()
    {
        Assert.AreEqual(ColorScheme.Xterm, new AppSettings().ColorScheme, "today's colours stay the default");
        Assert.AreEqual(WindowColours.BlueGrey, new AppSettings().WindowColours, "blue-grey is the default window shade");
        Assert.AreEqual(0x1B1E24, Palette.Of(WindowColours.Grey).Panel, "grey is the old Panel");
        Assert.AreEqual(0x141922, Palette.Of(WindowColours.BlueGrey).Panel);
        Assert.AreEqual((0x0A0E14, 0x0D1219, 0x222A38, 0x1A2230), Palette.Of(WindowColours.DarkBlue));
        Assert.AreEqual("blue-grey", Palette.DisplayName(WindowColours.BlueGrey));
        Assert.AreEqual(0x0000EE, ColorSchemes.Palette(ColorScheme.Xterm).Colors[4], "xterm's blue is today's");
        Assert.AreEqual(0x61AFEF, ColorSchemes.Palette(ColorScheme.OneHalfDark).Colors[4], "One Half Dark's blue");
        Assert.AreEqual(0x282C34, ColorSchemes.Palette(ColorScheme.OneHalfDark).Background);
        foreach (ColorScheme scheme in Enum.GetValues<ColorScheme>())
        {
            Assert.AreEqual(16, ColorSchemes.Palette(scheme).Colors.Length, $"{scheme} has 16 colours");
        }

        Assert.AreEqual("One Half Dark", ColorSchemes.DisplayName(ColorScheme.OneHalfDark));
        string path = Path.Combine(Path.GetTempPath(), "ssh-settings-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            AppSettings.Save(new AppSettings { ColorScheme = ColorScheme.OneHalfDark, WindowColours = WindowColours.DarkBlue });
            StringAssert.Contains(File.ReadAllText(path), "\"colorScheme\": \"oneHalfDark\"", "written as a word");
            StringAssert.Contains(File.ReadAllText(path), "\"windowColours\": \"darkBlue\"", "the shade is written as a word");
            Assert.AreEqual(ColorScheme.OneHalfDark, AppSettings.Load().ColorScheme);
            Assert.AreEqual(WindowColours.DarkBlue, AppSettings.Load().WindowColours);
            File.WriteAllText(path, """{ "colorScheme": "neon", "windowColours": "pink", "cursorBlink": false }""");
            AppSettings loaded = AppSettings.Load();
            Assert.AreEqual(ColorScheme.Xterm, loaded.ColorScheme, "an unknown scheme reads as xterm");
            Assert.AreEqual(WindowColours.BlueGrey, loaded.WindowColours, "an unknown shade reads as blue-grey");
            Assert.IsFalse(loaded.CursorBlink, "the rest of the file is kept");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }
    }
}
