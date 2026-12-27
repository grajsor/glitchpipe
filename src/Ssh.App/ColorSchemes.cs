using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The terminal's ANSI colour scheme (PLAN.md 5, 6).</summary>
public enum ColorScheme
{
    Xterm,
    Campbell,
    OneHalfDark,
    SolarizedDark,
    Tango,
    Light,
}

/// <summary>
/// The palettes: background, foreground, selection and ANSI colours 0–15, as
/// 0xRRGGBB (PLAN.md 6). The dark ones share one selection colour.
/// </summary>
public static class ColorSchemes
{
    public static string DisplayName(ColorScheme scheme) => scheme switch
    {
        ColorScheme.Campbell => "Campbell",
        ColorScheme.OneHalfDark => "One Half Dark",
        ColorScheme.SolarizedDark => "Solarized Dark",
        ColorScheme.Tango => "Tango",
        ColorScheme.Light => "Light",
        _ => "xterm",
    };

    /// <summary>The scheme's word in settings.json and sessions.json.</summary>
    public static string Word(ColorScheme scheme) => scheme switch
    {
        ColorScheme.Campbell => "campbell",
        ColorScheme.OneHalfDark => "oneHalfDark",
        ColorScheme.SolarizedDark => "solarizedDark",
        ColorScheme.Tango => "tango",
        ColorScheme.Light => "light",
        _ => "xterm",
    };

    /// <summary>The scheme a word names, in any case; null for a word this build does not know, and for none.</summary>
    public static ColorScheme? Named(string? word) =>
        Enum.TryParse(word, ignoreCase: true, out ColorScheme scheme) && Enum.IsDefined(scheme) ? scheme : null;

    /// <summary>The colour of the file tab's prompt: a pale blue that a white background would swallow, there the scheme's own.</summary>
    public static int Prompt(ColorScheme scheme) => scheme == ColorScheme.Light ? Palette(scheme).Colors[4] : 0x6EA8FE;

    private const int DarkSelection = 0x264F78;

    public static (int Background, int Foreground, int Selection, int[] Colors) Palette(ColorScheme scheme) => scheme switch
    {
        ColorScheme.Campbell => (0x0C0C0C, 0xCCCCCC, DarkSelection, new[]
        {
            0x0C0C0C, 0xC50F1F, 0x13A10E, 0xC19C00, 0x0037DA, 0x881798, 0x3A96DD, 0xCCCCCC,
            0x767676, 0xE74856, 0x16C60C, 0xF9F1A5, 0x3B78FF, 0xB4009E, 0x61D6D6, 0xF2F2F2,
        }),
        ColorScheme.OneHalfDark => (0x282C34, 0xDCDFE4, DarkSelection, new[]
        {
            0x282C34, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xDCDFE4,
            0x5A6374, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xDCDFE4,
        }),
        ColorScheme.SolarizedDark => (0x002B36, 0x839496, DarkSelection, new[]
        {
            0x002B36, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0xEEE8D5,
            0x073642, 0xCB4B16, 0x586E75, 0x657B83, 0x839496, 0x6C71C4, 0x93A1A1, 0xFDF6E3,
        }),
        ColorScheme.Tango => (0x000000, 0xD3D7CF, DarkSelection, new[]
        {
            0x000000, 0xCC0000, 0x4E9A06, 0xC4A000, 0x3465A4, 0x75507B, 0x06989A, 0xD3D7CF,
            0x555753, 0xEF2929, 0x8AE234, 0xFCE94F, 0x729FCF, 0xAD7FA8, 0x34E2E2, 0xEEEEEC,
        }),
        ColorScheme.Light => (0xFFFFFF, 0x14171C, 0xCFE0FC, new[]
        {
            0x000000, 0xDC2D39, 0x138635, 0x8F7000, 0x0C6BE8, 0xB53FC7, 0x078093, 0x6C757F,
            0x55606C, 0xAE0E1E, 0x086426, 0xA86400, 0x054EC4, 0x8D22A2, 0x025F72, 0x0B0D11,
        }),
        _ => (0x000000, 0xE5E5E5, DarkSelection, new[]
        {
            0x000000, 0xCD0000, 0x00CD00, 0xCDCD00, 0x0000EE, 0xCD00CD, 0x00CDCD, 0xE5E5E5,
            0x7F7F7F, 0xFF0000, 0x00FF00, 0xFFFF00, 0x5C5CFF, 0xFF00FF, 0x00FFFF, 0xFFFFFF,
        }),
    };
}

/// <summary>An entry of a list of schemes: its name, its background and its six colours (Theme.xaml, <c>SchemeCombo</c>).</summary>
public sealed class SchemeChoice(ColorScheme scheme, string? name = null)
{
    public string Name { get; } = name ?? ColorSchemes.DisplayName(scheme);

    public Brush Background { get; } = Brush(ColorSchemes.Palette(scheme).Background);

    /// <summary>Red, green, yellow, blue, magenta and cyan.</summary>
    public IReadOnlyList<Brush> Colours { get; } = [.. ColorSchemes.Palette(scheme).Colors[1..7].Select(Brush)];

    /// <summary>What a screen reader says.</summary>
    public override string ToString() => Name;

    private static Brush Brush(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }
}

/// <summary>Reads an unknown or wrong-typed scheme as xterm, keeping the rest of the file.</summary>
public sealed class ColorSchemeConverter : JsonConverter<ColorScheme>
{
    public override ColorScheme Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return ColorSchemes.Named(reader.GetString()) ?? ColorScheme.Xterm;
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number) &&
                 Enum.IsDefined(typeof(ColorScheme), number))
        {
            return (ColorScheme)number;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return ColorScheme.Xterm;
    }

    public override void Write(Utf8JsonWriter writer, ColorScheme value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(ColorSchemes.Word(value));
    }
}
