using System.Globalization;
using System.Windows.Data;

namespace Ssh.App;

/// <summary>Active tab state maps to the guide's data-driven <c>Tag="on"</c>.</summary>
public sealed class BoolToOnOffConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? "on" : "off";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value as string == "on";
}

/// <summary>Boolean to Visibility for badge presence.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is System.Windows.Visibility.Visible;
}
