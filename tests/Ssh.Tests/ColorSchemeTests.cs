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
            AppSettings.Save(new AppSettings { ColorScheme = ColorScheme.OneHalfDark });
            StringAssert.Contains(File.ReadAllText(path), "\"colorScheme\": \"oneHalfDark\"", "written as a word");
            Assert.AreEqual(ColorScheme.OneHalfDark, AppSettings.Load().ColorScheme);
            File.WriteAllText(path, """{ "colorScheme": "neon", "cursorBlink": false }""");
            AppSettings loaded = AppSettings.Load();
            Assert.AreEqual(ColorScheme.Xterm, loaded.ColorScheme, "an unknown scheme reads as xterm");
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
