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
        Assert.AreEqual("blue-grey", Palette.DisplayName(WindowColours.BlueGrey));
        foreach (ColorScheme scheme in Enum.GetValues<ColorScheme>())
        {
            Assert.AreEqual(16, ColorSchemes.Palette(scheme).Colors.Length, $"{scheme} has 16 colours");
        }

        Assert.AreEqual("One Half Dark", ColorSchemes.DisplayName(ColorScheme.OneHalfDark));
    }
}
