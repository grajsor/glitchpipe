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
        Assert.AreEqual(Ssh.App.Palette.Current.Line, (separator.Background as System.Windows.Media.SolidColorBrush)?.Color, "a menu's separator is Line");
        Assert.AreEqual(new Thickness(0, 4, 0, 4), separator.Margin, "a menu's separator spans the menu");
    });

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
