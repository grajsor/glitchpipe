using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class ThemeTests
{
    [TestMethod]
    public void FieldLine_meets_3_to_1()
    {
        string path = Path.Combine(FixtureHost.RepoRoot, "src", "Ssh.App", "Theme.xaml");
        System.Xml.Linq.XDocument theme = System.Xml.Linq.XDocument.Load(path);
        string Color(string key) => theme.Descendants()
            .First(element => element.Attributes().Any(attribute =>
                attribute.Name.LocalName == "Key" && attribute.Value == key))
            .Attributes().First(attribute => attribute.Name.LocalName == "Color").Value;

        double field = Luminance(Color("FieldLine"));
        Assert.IsTrue(Contrast(field, Luminance(Color("Input"))) >= 3.0, "FieldLine on Input");

        // Panel is bound to the window colours palette (PLAN.md 5), so it has no
        // hex in the file: every shade is checked.
        foreach (Ssh.App.WindowColours colours in Enum.GetValues<Ssh.App.WindowColours>())
        {
            string panel = $"#{Ssh.App.Palette.Of(colours).Panel:X6}";
            Assert.IsTrue(Contrast(field, Luminance(panel)) >= 3.0, $"FieldLine on Panel, {colours}");
        }
    }

    private static double Luminance(string hex)
    {
        double Channel(int offset)
        {
            double value = int.Parse(hex.AsSpan(offset, 2), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture) / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }

    private static double Contrast(double a, double b) =>
        ((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05));

    [TestMethod]
    public void Theme_defines_implicit_menu_styles()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string path = Path.Combine(FixtureHost.RepoRoot, "src", "Ssh.App", "Theme.xaml");
                // Parsed loose, outside the app: the theme's local: types (the palette
                // its brushes bind to) need their assembly named to be found.
                string xaml = File.ReadAllText(path).Replace(
                    "xmlns:local=\"clr-namespace:Ssh.App\"", "xmlns:local=\"clr-namespace:Ssh.App;assembly=Ssh.App\"", StringComparison.Ordinal);
                StringAssert.Contains(xaml, "assembly=Ssh.App", "the theme declares xmlns:local as this test expects");
                var theme = (ResourceDictionary)XamlReader.Parse(xaml);
                Assert.IsTrue(theme.Contains(typeof(ContextMenu)), "ContextMenu style");
                Assert.IsTrue(theme.Contains(typeof(MenuItem)), "MenuItem style");
                Assert.IsTrue(theme.Contains(typeof(Separator)), "Separator style");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the theme test did not finish");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
