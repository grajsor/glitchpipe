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

/// <summary>The drawer's row kind as its automation id: `DrawerFolder` or `DrawerSession`.</summary>
public sealed class SessionRowAutomationIdConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is SessionTreeRow { Kind: SessionTreeRowKind.Folder } ? "DrawerFolder" : "DrawerSession";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>The drawer's row as its accessible name: a folder's name or a session's name.</summary>
public sealed class SessionRowAutomationNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is SessionTreeRow { Kind: SessionTreeRowKind.Folder } folder
            ? folder.Folder
            : value is SessionTreeRow { Session: { } session } ? session.Name : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}


/// <summary>A session row's inset: 16 px further in when it is in a folder (DESIGNGUIDE 16.3).</summary>
public sealed class SessionRowIndentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string { Length: > 0 } ? new System.Windows.Thickness(26, 0, 8, 0) : new System.Windows.Thickness(10, 0, 8, 0);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}