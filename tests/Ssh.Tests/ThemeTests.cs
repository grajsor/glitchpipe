using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;
using Color = System.Windows.Media.Color;

namespace Ssh.Tests;

[TestClass]
public sealed class ThemeTests
{
    [TestMethod]
    public void FieldLine_meets_3_to_1()
    {
        foreach (WindowColours colours in Enum.GetValues<WindowColours>())
        {
            IReadOnlyDictionary<string, Color> dark = Palette.Colours(ThemeKind.Dark, colours);
            Assert.IsTrue(Contrast(Luminance(dark["FieldLine"]), Luminance(dark["Input"])) >= 3.0, $"FieldLine on Input, {colours}");
            Assert.IsTrue(Contrast(Luminance(dark["FieldLine"]), Luminance(dark["Panel"])) >= 3.0, $"FieldLine on Panel, {colours}");
        }
    }

    private static double Luminance(Color colour)
    {
        double Channel(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(colour.R)) + (0.7152 * Channel(colour.G)) + (0.0722 * Channel(colour.B));
    }

    private static double Contrast(double a, double b) =>
        ((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05));

    [TestMethod]
    public void Theme_defines_implicit_menu_styles() => OnSta(() =>
    {
        ResourceDictionary theme = LoadTheme();
        Assert.IsTrue(theme.Contains(typeof(ContextMenu)), "ContextMenu style");
        Assert.IsTrue(theme.Contains(typeof(MenuItem)), "MenuItem style");

        // A menu gives its separators MenuItem.SeparatorStyleKey, not the implicit Separator style.
        var separator = new Separator();
        var menu = new ContextMenu { Resources = theme, Items = { separator } };
        menu.Measure(new Size(300, 300));
        menu.Arrange(new Rect(0, 0, 300, 300));
        menu.UpdateLayout();
        Assert.AreEqual(Ssh.App.Palette.Current["Line"], (separator.Background as System.Windows.Media.SolidColorBrush)?.Color, "a menu's separator is Line");
        Assert.AreEqual(new Thickness(0, 4, 0, 4), separator.Margin, "a menu's separator spans the menu");
    });

    /// <summary>Every brush and gradient stop in Theme.xaml takes its colour from the palette, and every theme has every key it binds.</summary>
    [TestMethod]
    public void Every_colour_comes_from_the_palette()
    {
        string text = File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "src", "Ssh.App", "Theme.xaml"));
        Assert.IsFalse(Regex.IsMatch(text, "#[0-9A-Fa-f]{6}"), "Theme.xaml has no colour literal");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var theme = XDocument.Parse(text);
        var bound = new HashSet<string>(StringComparer.Ordinal);
        foreach (XElement element in theme.Descendants().Where(e => e.Attribute("Color") is not null))
        {
            Match match = Regex.Match((string)element.Attribute("Color")!, @"^\{Binding \[(\w+)\], Source=\{x:Static local:Palette\.Current\}\}$");
            Assert.IsTrue(match.Success, $"{element.Name.LocalName} {(string?)element.Attribute(x + "Key")}'s colour is bound to the palette");
            if (element.Name.LocalName == "SolidColorBrush")
            {
                Assert.AreEqual((string)element.Attribute(x + "Key")!, match.Groups[1].Value, "a brush binds to its own token");
            }

            _ = bound.Add(match.Groups[1].Value);
        }

        foreach (ThemeKind kind in Enum.GetValues<ThemeKind>())
        {
            foreach (WindowColours shade in Enum.GetValues<WindowColours>())
            {
                IReadOnlyDictionary<string, Color> colours = Palette.Colours(kind, shade);
                Assert.AreEqual(string.Empty, string.Join(' ', bound.Where(key => !colours.ContainsKey(key)).Order(StringComparer.Ordinal)), $"keys with no {kind} {shade} value");
            }
        }
    }

    private static readonly (string Text, string Back, double Least)[] LightPairs =
    [
        ("Fg", "Bg", 4.5), ("Fg", "Panel", 4.5), ("Fg", "Input", 4.5), ("Fg", "RowSel", 4.5), ("Fg", "TextSel", 4.5),
        ("Dim", "Bg", 4.5), ("Dim", "Panel", 4.5), ("Dim", "Input", 4.5), ("Dim", "RowSel", 4.5),
        ("Acc", "Bg", 4.5), ("Acc", "Panel", 4.5), ("Acc", "Input", 4.5), ("Acc", "RowSel", 4.5), ("Acc", "HotBg", 4.5),
        ("Ok", "Bg", 4.5), ("Ok", "Panel", 4.5), ("Warn", "Bg", 4.5), ("Warn", "Panel", 4.5),
        ("Bad", "Bg", 4.5), ("Bad", "Panel", 4.5), ("Violet", "Bg", 4.5), ("Violet", "Panel", 4.5),
        ("Bright", "BtnBg", 4.5), ("Bright", "Panel", 4.5), ("SelFg", "RowSel", 4.5), ("SelFg", "HotBg", 4.5),
        ("OnFill", "Acc", 4.5), ("OnFill", "CloseHover", 4.5),
        ("FieldLine", "Input", 3.0), ("FieldLine", "Panel", 3.0), ("FieldLine", "Bg", 3.0),
        ("Thumb", "Bg", 3.0), ("Thumb", "Panel", 3.0),
    ];

    [TestMethod]
    public void Light_text_pairs_pass_AA()
    {
        IReadOnlyDictionary<string, Color> light = Palette.Colours(ThemeKind.Light, WindowColours.BlueGrey);
        foreach ((string text, string back, double least) in LightPairs)
        {
            double ratio = Contrast(Luminance(light[text]), Luminance(light[back]));
            Assert.IsTrue(ratio >= least, $"{text} on {back}, light: {ratio:F2}");
        }
    }

    [TestMethod]
    public void The_theme_setting_reads_writes_and_resolves()
    {
        Assert.AreEqual(AppTheme.Dark, new AppSettings().Theme, "dark is the default");
        string path = Path.Combine(Path.GetTempPath(), "ssh-settings-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            AppSettings.Save(new AppSettings { Theme = AppTheme.Windows });
            StringAssert.Contains(File.ReadAllText(path), "\"theme\": \"windows\"", "written as a word");
            Assert.AreEqual(AppTheme.Windows, AppSettings.Load().Theme);
            File.WriteAllText(path, """{ "theme": "sepia", "cursorBlink": false }""");
            AppSettings loaded = AppSettings.Load();
            Assert.AreEqual(AppTheme.Dark, loaded.Theme, "an unknown theme reads as dark");
            Assert.IsFalse(loaded.CursorBlink, "the rest of the file is kept");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            AppSettings.ResetForTests();
        }

        Assert.AreEqual(ThemeKind.Light, Palette.Resolve(AppTheme.Windows, new WindowsLook(Light: true, HighContrast: false)), "as Windows, Windows light");
        Assert.AreEqual(ThemeKind.Dark, Palette.Resolve(AppTheme.Windows, new WindowsLook(Light: false, HighContrast: false)), "as Windows, Windows dark");
        Assert.AreEqual(ThemeKind.Dark, Palette.Resolve(AppTheme.Dark, new WindowsLook(Light: true, HighContrast: false)), "dark stays dark under a light Windows");
        Assert.AreEqual(ThemeKind.Light, Palette.Resolve(AppTheme.Light, new WindowsLook(Light: false, HighContrast: false)), "light stays light under a dark Windows");
        Assert.AreEqual(new WindowsLook(true, false), WindowsLook.Parse("light"));
        Assert.AreEqual(new WindowsLook(false, false), WindowsLook.Parse("dark"));
        Assert.AreEqual(new WindowsLook(false, true), WindowsLook.Parse("highContrast"));
        Assert.IsNull(WindowsLook.Parse("Light"), "the seam's words are exact");
        Assert.IsNull(WindowsLook.Parse(null), "nothing is no look");
        Assert.AreEqual(ThemeKind.HighContrast, Palette.Resolve(AppTheme.Light, new WindowsLook(Light: true, HighContrast: true)), "high contrast wins over light");
        Assert.AreEqual(ThemeKind.HighContrast, Palette.Resolve(AppTheme.Dark, new WindowsLook(Light: false, HighContrast: true)), "high contrast wins over dark");
        Assert.AreEqual(ThemeKind.HighContrast, Palette.Resolve(AppTheme.Windows, new WindowsLook(Light: true, HighContrast: true)), "high contrast wins over as Windows");
    }

    private static readonly string[] HighContrastOrder =
        ["Bg", "Panel", "Bar", "Input", "BtnBg", "BtnHover", "BtnDown", "RowHover", "OnFill",
         "Line", "Fg", "Dim", "Bright", "BtnLine", "FieldLine", "Thumb", "Ok", "Warn", "Bad", "Violet",
         "Acc", "AccCore", "ThumbHover", "CloseHover", "CloseDown", "RowSel", "HotBg", "TextSel", "SelFg"];

    [TestMethod]
    public void High_contrast_maps_every_token_to_a_system_colour()
    {
        Color window = Color.FromRgb(1, 1, 1), text = Color.FromRgb(2, 2, 2), highlight = Color.FromRgb(3, 3, 3),
            highlightText = Color.FromRgb(4, 4, 4), hotTrack = Color.FromRgb(5, 5, 5);
        IReadOnlyDictionary<string, Color> map = Palette.HighContrast(window, text, highlight, highlightText, hotTrack);
        string Name(Color colour) => colour == window ? "W" : colour == text ? "T" : colour == highlight ? "H" : colour == highlightText ? "HT" : colour == hotTrack ? "K" : "?";
        Assert.AreEqual(
            "Bg=W Panel=W Bar=W Input=W BtnBg=W BtnHover=W BtnDown=W RowHover=W OnFill=W Line=T Fg=T Dim=T Bright=T BtnLine=T FieldLine=T Thumb=T Ok=T Warn=T Bad=T Violet=T Acc=K AccCore=K ThumbHover=K CloseHover=K CloseDown=K RowSel=H HotBg=H TextSel=H SelFg=HT",
            string.Join(' ', HighContrastOrder.Select(key => $"{key}={Name(map[key])}")),
            "each token's system colour");
        CollectionAssert.AreEquivalent(Palette.Colours(ThemeKind.Dark, WindowColours.BlueGrey).Keys.ToArray(), map.Keys.ToArray(), "high contrast has every key");
    }

    private static readonly string[] Choices = ["in the tab group", "under the +"];

    /// <summary>
    /// A press anywhere on a closed list opens it, as in other Windows apps; an
    /// editable one keeps its text for typing and opens from the chevron. Hit-tested
    /// on the template: WPF ignores a posted press, so no acceptance test can show it.
    /// </summary>
    [TestMethod]
    public void A_press_anywhere_on_a_closed_list_opens_it() => OnSta(() =>
    {
        ResourceDictionary theme = LoadTheme();
        var combo = new ComboBox { Resources = theme, Width = 300, Height = 30, ItemsSource = Choices, SelectedIndex = 0 };
        string? At(double x)
        {
            combo.Measure(new Size(300, 30));
            combo.Arrange(new Rect(0, 0, 300, 30));
            combo.UpdateLayout();
            DependencyObject? hit = System.Windows.Media.VisualTreeHelper.HitTest(combo, new Point(x, 15))?.VisualHit;
            while (hit is not null && hit is not System.Windows.Controls.Primitives.ToggleButton && hit is not TextBox)
            {
                hit = System.Windows.Media.VisualTreeHelper.GetParent(hit);
            }

            return hit?.GetType().Name;
        }

        Assert.AreEqual("ToggleButton", At(20), "a press on the value opens the list");
        Assert.AreEqual("ToggleButton", At(290), "a press on the chevron opens the list");
        combo.IsEditable = true;
        Assert.AreEqual("TextBox", At(20), "an editable list's text takes the press");
        Assert.AreEqual("ToggleButton", At(290), "an editable list opens from its chevron");
    });

    [TestMethod]
    public void A_focused_checked_box_looks_different_from_a_checked_one() => OnSta(() =>
    {
        ResourceDictionary theme = LoadTheme();
        var template = (ControlTemplate)((Style)theme[typeof(CheckBox)]).Setters.OfType<Setter>()
            .Single(setter => setter.Property == Control.TemplateProperty).Value;
        Assert.AreNotEqual(Look(template, isChecked: true, focused: false), Look(template, isChecked: true, focused: true),
            "a focused checked box looks different from a checked one");
        Assert.AreNotEqual(Look(template, isChecked: false, focused: false), Look(template, isChecked: false, focused: true),
            "a focused unchecked box looks different from an unchecked one");
    });

    /// <summary>The template triggers' setters in effect for one state of an enabled box, as sorted "Target.Property=Value".</summary>
    private static string Look(ControlTemplate template, bool isChecked, bool focused)
    {
        bool Holds(DependencyProperty property, object? value) =>
            (property == System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty && Equals(value, isChecked))
            || (property == UIElement.IsKeyboardFocusedProperty && Equals(value, focused))
            || (property == UIElement.IsEnabledProperty && Equals(value, true));
        var look = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (TriggerBase trigger in template.Triggers)
        {
            (bool holds, SetterBaseCollection setters) = trigger switch
            {
                Trigger single => (Holds(single.Property, single.Value), single.Setters),
                MultiTrigger multi => (multi.Conditions.All(condition => Holds(condition.Property, condition.Value)), multi.Setters),
                _ => (false, new SetterBaseCollection()),
            };
            if (!holds)
            {
                continue;
            }

            foreach (Setter setter in setters.OfType<Setter>())
            {
                look[$"{setter.TargetName}.{setter.Property.Name}"] = Convert.ToString(setter.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        return string.Join(';', look.Select(entry => $"{entry.Key}={entry.Value}"));
    }

    /// <summary>Theme.xaml parsed loose, outside the app: its local: types (the palette its brushes bind to) need their assembly named.</summary>
    private static ResourceDictionary LoadTheme()
    {
        string path = Path.Combine(FixtureHost.RepoRoot, "src", "Ssh.App", "Theme.xaml");
        string xaml = File.ReadAllText(path).Replace(
            "xmlns:local=\"clr-namespace:Ssh.App\"", "xmlns:local=\"clr-namespace:Ssh.App;assembly=Ssh.App\"", StringComparison.Ordinal);
        StringAssert.Contains(xaml, "assembly=Ssh.App", "the theme declares xmlns:local as this test expects");
        return (ResourceDictionary)XamlReader.Parse(xaml);
    }

    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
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
