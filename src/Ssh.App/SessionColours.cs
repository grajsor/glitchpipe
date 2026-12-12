using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>A saved session's optional colour (PLAN.md 4.1): the names, their theme brushes and the rule.</summary>
public static class SessionColours
{
    public const string Rule = "colour must be one of red, amber, green, blue, violet";

    public static IReadOnlyList<string> Names { get; } = ["red", "amber", "green", "blue", "violet"];

    public static bool IsValid(string? name) => name is not null && (name.Length == 0 || Names.Contains(name, StringComparer.Ordinal));

    public static Brush? BrushFor(string name) => name switch
    {
        "red" => Application.Current?.TryFindResource("Bad") as Brush,
        "amber" => Application.Current?.TryFindResource("Warn") as Brush,
        "green" => Application.Current?.TryFindResource("Ok") as Brush,
        "blue" => Application.Current?.TryFindResource("Acc") as Brush,
        "violet" => Application.Current?.TryFindResource("Violet") as Brush,
        _ => null,
    };
}

/// <summary>A saved session's colour name to its brush, for the drawer's stripe.</summary>
public sealed class SessionColourBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string name ? SessionColours.BrushFor(name) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
