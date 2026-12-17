using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The app's own interface theme (PLAN.md 5, <c>theme</c>).</summary>
public enum ThemeKind
{
    Dark,
}

/// <summary>The app's own background shades (PLAN.md 5, <c>windowColours</c>).</summary>
public enum WindowColours
{
    Grey,
    BlueGrey,
    DarkBlue,
}

/// <summary>
/// The interface colours, one table per theme: the dark table's 25 non-shade
/// tokens plus the four shade surfaces, the light table, and Windows' high
/// contrast (DESIGNGUIDE 2). Every brush in Theme.xaml binds its colour to an
/// indexer of <see cref="Current"/>: a brush with a bound colour is never
/// frozen, so one <see cref="Apply"/> repaints every user of every token at
/// once. UI thread only.
/// </summary>
public sealed class Palette : INotifyPropertyChanged
{
    /// <summary>The dark theme's 25 non-shade tokens; <see cref="Of"/> supplies Bg, Panel, Line and Bar.</summary>
    private static readonly Dictionary<string, int> DarkTokens = new(StringComparer.Ordinal)
    {
        ["Fg"] = 0xD7DBE3,
        ["Dim"] = 0x8A93A3,
        ["Bright"] = 0xFFFFFF,
        ["Acc"] = 0x6EA8FE,
        ["AccCore"] = 0xCFE2FF,
        ["OnFill"] = 0xFFFFFF,
        ["Input"] = 0x0F1115,
        ["BtnBg"] = 0x2A3140,
        ["BtnHover"] = 0x323A4C,
        ["BtnDown"] = 0x242A37,
        ["BtnLine"] = 0x3B4457,
        ["FieldLine"] = 0x626B7D,
        ["RowHover"] = 0x1E2229,
        ["RowSel"] = 0x263043,
        ["HotBg"] = 0x2A3140,
        ["SelFg"] = 0xD7DBE3,
        ["TextSel"] = 0x264F78,
        ["Thumb"] = 0x3A414E,
        ["ThumbHover"] = 0x4D5667,
        ["Ok"] = 0x4CC38A,
        ["Warn"] = 0xE3B341,
        ["Bad"] = 0xEF6B73,
        ["Violet"] = 0xB58CFF,
        ["CloseHover"] = 0xC42B1C,
        ["CloseDown"] = 0x9F2318,
    };

    private IReadOnlyDictionary<string, Color> _current;

    private Palette() => _current = Colours(ThemeKind.Dark, WindowColours.BlueGrey);

    public static Palette Current { get; } = new();

    /// <summary>The current table's colour for one token; an unknown key throws <see cref="KeyNotFoundException"/> (a binding leaves the brush transparent).</summary>
    public Color this[string token] => _current[token];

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

    /// <summary>
    /// Every token of one theme: the dark shade's four surfaces, the theme's
    /// own tokens, and AccFade and AccHalf derived from its Acc; every kind
    /// returns the same key set.
    /// </summary>
    public static IReadOnlyDictionary<string, Color> Colours(ThemeKind kind, WindowColours shade)
    {
        var table = new Dictionary<string, Color>(StringComparer.Ordinal);
        if (kind == ThemeKind.Dark)
        {
            (int bg, int panel, int line, int bar) = Of(shade);
            table["Bg"] = Rgb(bg);
            table["Panel"] = Rgb(panel);
            table["Line"] = Rgb(line);
            table["Bar"] = Rgb(bar);
            foreach ((string key, int value) in DarkTokens)
            {
                table[key] = Rgb(value);
            }
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "no colour table for this theme");
        }

        Color acc = table["Acc"];
        table["AccFade"] = Color.FromArgb(0x00, acc.R, acc.G, acc.B);
        table["AccHalf"] = Color.FromArgb(0x66, acc.R, acc.G, acc.B);
        return table;
    }

    /// <summary>Switches the theme and shade; every bound brush follows, and a change that alters no colour raises nothing.</summary>
    public void Apply(ThemeKind kind, WindowColours shade)
    {
        IReadOnlyDictionary<string, Color> next = Colours(kind, shade);
        if (_current.Count == next.Count &&
            _current.All(pair => next.TryGetValue(pair.Key, out Color colour) && colour == pair.Value))
        {
            return;
        }

        _current = next;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); // empty: every property and indexer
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
