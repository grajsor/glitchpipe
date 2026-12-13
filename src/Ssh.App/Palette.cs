using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The app's own background shades (PLAN.md 5, <c>windowColours</c>).</summary>
public enum WindowColours
{
    Grey,
    BlueGrey,
    DarkBlue,
}

/// <summary>
/// The colours Theme.xaml's <c>Bg</c>, <c>Panel</c>, <c>Line</c> and <c>Bar</c>
/// brushes bind to. A brush with a bound colour is never frozen, so a change
/// here repaints every user of it at once. UI thread only.
/// </summary>
public sealed class Palette : INotifyPropertyChanged
{
    private Palette() => Set(WindowColours.BlueGrey);

    public static Palette Current { get; } = new();

    public Color Bg { get; private set; }

    public Color Panel { get; private set; }

    public Color Line { get; private set; }

    public Color Bar { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static (int Bg, int Panel, int Line, int Bar) Of(WindowColours colours) => colours switch
    {
        WindowColours.Grey => (0x14161A, 0x1B1E24, 0x2B303A, 0x252A34),
        WindowColours.DarkBlue => (0x0A0E14, 0x0D1219, 0x222A38, 0x1A2230),
        _ => (0x0F131A, 0x141922, 0x262D3A, 0x202836),
    };

    public static string DisplayName(WindowColours colours) => colours switch
    {
        WindowColours.Grey => "grey",
        WindowColours.DarkBlue => "dark blue",
        _ => "blue-grey",
    };

    /// <summary>Switches the shade; every bound brush follows.</summary>
    public void Apply(WindowColours colours)
    {
        Set(colours);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); // empty: every property
    }

    private void Set(WindowColours colours)
    {
        (int bg, int panel, int line, int bar) = Of(colours);
        Bg = Rgb(bg);
        Panel = Rgb(panel);
        Line = Rgb(line);
        Bar = Rgb(bar);
    }

    private static Color Rgb(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}

/// <summary>Reads <c>grey</c>, <c>blueGrey</c>, <c>darkBlue</c> in any case; anything else is blue-grey, and the file is kept.</summary>
public sealed class WindowColoursConverter : JsonConverter<WindowColours>
{
    public override WindowColours Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? text = reader.GetString();
            if (Enum.TryParse(text, ignoreCase: true, out WindowColours colours) && Enum.IsDefined(colours))
            {
                return colours;
            }
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number) &&
                 Enum.IsDefined(typeof(WindowColours), number))
        {
            return (WindowColours)number;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return WindowColours.BlueGrey;
    }

    public override void Write(Utf8JsonWriter writer, WindowColours value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch
        {
            WindowColours.Grey => "grey",
            WindowColours.DarkBlue => "darkBlue",
            _ => "blueGrey",
        });
}
