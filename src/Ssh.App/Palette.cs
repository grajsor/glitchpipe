using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>The app's own interface theme (PLAN.md 5, <c>theme</c>).</summary>
public enum ThemeKind
{
    Dark,
    Light,
    HighContrast,
}

/// <summary>The <c>theme</c> setting's words (PLAN.md 5): the app's own colours, or as Windows' app mode is.</summary>
public enum AppTheme
{
    Dark,
    Light,
    Windows,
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

    /// <summary>The light table (DESIGNGUIDE 2): no shades; Bg, Panel, Line and Bar are its own.</summary>
    private static readonly Dictionary<string, int> LightTokens = new(StringComparer.Ordinal)
    {
        ["Bg"] = 0xF7F8FA,
        ["Panel"] = 0xECEFF3,
        ["Line"] = 0xC9D1DC,
        ["Bar"] = 0xE1E6ED,
        ["Fg"] = 0x1F2430,
        ["Dim"] = 0x525B6A,
        ["Bright"] = 0x0B0E14,
        ["Acc"] = 0x0A58CA,
        ["AccCore"] = 0x0A58CA,
        ["OnFill"] = 0xFFFFFF,
        ["Input"] = 0xFFFFFF,
        ["BtnBg"] = 0xE1E6ED,
        ["BtnHover"] = 0xD5DCE5,
        ["BtnDown"] = 0xC8D0DB,
        ["BtnLine"] = 0xA7B1BF,
        ["FieldLine"] = 0x7A8494,
        ["RowHover"] = 0xE5E9EF,
        ["RowSel"] = 0xD3E2F7,
        ["HotBg"] = 0xE1E6ED,
        ["SelFg"] = 0x1F2430,
        ["TextSel"] = 0xB9D3F5,
        ["Thumb"] = 0x7F8796,
        ["ThumbHover"] = 0x626B7A,
        ["Ok"] = 0x16733A,
        ["Warn"] = 0x8A5D00,
        ["Bad"] = 0xC9252D,
        ["Violet"] = 0x7C4DD6,
        ["CloseHover"] = 0xC42B1C,
        ["CloseDown"] = 0x9F2318,
    };

    private IReadOnlyDictionary<string, Color> _current;

    private Palette() => _current = Colours(ThemeKind.Dark, WindowColours.BlueGrey);

    public static Palette Current { get; } = new();

    /// <summary>True while the current table is Windows' high contrast; set with the table by <see cref="Apply"/>.</summary>
    public bool IsHighContrast { get; private set; }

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

    /// <summary>The theme the setting and Windows' look resolve to; high contrast wins over the setting.</summary>
    public static ThemeKind Resolve(AppTheme theme, WindowsLook windows)
    {
        if (windows.HighContrast)
        {
            return ThemeKind.HighContrast;
        }

        return theme switch
        {
            AppTheme.Light => ThemeKind.Light,
            AppTheme.Windows => windows.Light ? ThemeKind.Light : ThemeKind.Dark,
            _ => ThemeKind.Dark,
        };
    }

    /// <summary>
    /// The high-contrast table: Windows' five system colours (DESIGNGUIDE 2),
    /// with AccFade and AccHalf derived from its Acc; every kind's keys.
    /// </summary>
    public static IReadOnlyDictionary<string, Color> HighContrast(Color window, Color windowText, Color highlight, Color highlightText, Color hotTrack)
    {
        var table = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["Bg"] = window,
            ["Panel"] = window,
            ["Bar"] = window,
            ["Input"] = window,
            ["BtnBg"] = window,
            ["BtnHover"] = window,
            ["BtnDown"] = window,
            ["RowHover"] = window,
            ["OnFill"] = window,
            ["Line"] = windowText,
            ["Fg"] = windowText,
            ["Dim"] = windowText,
            ["Bright"] = windowText,
            ["BtnLine"] = windowText,
            ["FieldLine"] = windowText,
            ["Thumb"] = windowText,
            ["Ok"] = windowText,
            ["Warn"] = windowText,
            ["Bad"] = windowText,
            ["Violet"] = windowText,
            ["Acc"] = hotTrack,
            ["AccCore"] = hotTrack,
            ["ThumbHover"] = hotTrack,
            ["CloseHover"] = hotTrack,
            ["CloseDown"] = hotTrack,
            ["RowSel"] = highlight,
            ["HotBg"] = highlight,
            ["TextSel"] = highlight,
            ["SelFg"] = highlightText,
        };
        table["AccFade"] = Color.FromArgb(0x00, hotTrack.R, hotTrack.G, hotTrack.B);
        table["AccHalf"] = Color.FromArgb(0x66, hotTrack.R, hotTrack.G, hotTrack.B);
        return table;
    }

    /// <summary>
    /// Every token of one theme: the dark shade's four surfaces or light's
    /// own, the theme's own tokens, and AccFade and AccHalf derived from its
    /// Acc; every kind returns the same key set.
    /// </summary>
    public static IReadOnlyDictionary<string, Color> Colours(ThemeKind kind, WindowColours shade)
    {
        if (kind == ThemeKind.HighContrast)
        {
            return HighContrast(SysColour(5), SysColour(8), SysColour(13), SysColour(14), SysColour(26));
        }

        Dictionary<string, int> tokens;
        if (kind == ThemeKind.Dark)
        {
            (int bg, int panel, int line, int bar) = Of(shade);
            tokens = new Dictionary<string, int>(DarkTokens, StringComparer.Ordinal)
            {
                ["Bg"] = bg,
                ["Panel"] = panel,
                ["Line"] = line,
                ["Bar"] = bar,
            };
        }
        else if (kind == ThemeKind.Light)
        {
            tokens = LightTokens;
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "no colour table for this theme");
        }

        var table = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach ((string key, int value) in tokens)
        {
            table[key] = Rgb(value);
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
        bool high = kind == ThemeKind.HighContrast;
        if (IsHighContrast == high && _current.Count == next.Count &&
            _current.All(pair => next.TryGetValue(pair.Key, out Color colour) && colour == pair.Value))
        {
            return;
        }

        _current = next;
        IsHighContrast = high;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); // empty: every property and indexer
    }

    /// <summary>Windows' system colour (0x00BBGGRR) at a <c>COLOR_*</c> index.</summary>
    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);

    private static Color SysColour(int index)
    {
        uint value = GetSysColor(index);
        return Color.FromRgb((byte)(value & 0xFF), (byte)((value >> 8) & 0xFF), (byte)((value >> 16) & 0xFF));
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

/// <summary>Reads <c>dark</c>, <c>light</c> or <c>windows</c> in any case; anything else is dark, and the file is kept.</summary>
public sealed class AppThemeConverter : JsonConverter<AppTheme>
{
    public override AppTheme Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? text = reader.GetString();
            if (Enum.TryParse(text, ignoreCase: true, out AppTheme theme) && Enum.IsDefined(theme))
            {
                return theme;
            }
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number) &&
                 Enum.IsDefined(typeof(AppTheme), number))
        {
            return (AppTheme)number;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return AppTheme.Dark;
    }

    public override void Write(Utf8JsonWriter writer, AppTheme value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch
        {
            AppTheme.Light => "light",
            AppTheme.Windows => "windows",
            _ => "dark",
        });
}

/// <summary>
/// Windows' app mode and high contrast (PLAN.md 5, DESIGNGUIDE 2), read from
/// the registry and <c>SPI_GETHIGHCONTRAST</c>; with <see cref="Variable"/> set
/// the test seam reads one word from that file instead, <c>light</c>,
/// <c>dark</c> or <c>highContrast</c>, and nothing from Windows.
/// </summary>
public readonly record struct WindowsLook(bool Light, bool HighContrast)
{
    public const string Variable = "SSH_WINDOWS_THEME";

    private const uint SpiGetHighContrast = 0x0042;
    private const uint HcfHighContrastOn = 1;

    private static WindowsLook _last;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint size, ref HighContrastInfo info, uint winIni);

    /// <summary>The seam file's path when <see cref="Variable"/> is set, else null.</summary>
    public static string? SeamPath =>
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } path ? path : null;

    /// <summary>The seam file's write time at its last successful read; the live timer in App compares it.</summary>
    public static DateTime SeamWriteUtc { get; private set; }

    /// <summary>The seam's words, exact (ordinal, case-sensitive); anything else, null included, is no look.</summary>
    public static WindowsLook? Parse(string? word) => word switch
    {
        "light" => new WindowsLook(true, false),
        "dark" => new WindowsLook(false, false),
        "highContrast" => new WindowsLook(false, true),
        _ => null,
    };

    /// <summary>
    /// Windows' app mode and high contrast as Windows has them now, or the
    /// seam file's word; a failed read or an unknown word keeps the last look
    /// (initially dark, not high contrast).
    /// </summary>
    public static WindowsLook Read()
    {
        if (SeamPath is { } path)
        {
            try
            {
                string word = File.ReadAllText(path).Trim();
                DateTime written = File.GetLastWriteTimeUtc(path);
                if (Parse(word) is { } look)
                {
                    _last = look;
                }

                SeamWriteUtc = written;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A failed read (a missing file too) keeps the last look.
            }

            return _last;
        }

        bool light = true;
        try
        {
            using RegistryKey? personalize = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (personalize?.GetValue("AppsUseLightTheme") is int value)
            {
                light = value != 0;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // An unreadable key reads as Windows' default: light.
        }

        var info = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
        bool high = SystemParametersInfo(SpiGetHighContrast, info.Size, ref info, 0) &&
            (info.Flags & HcfHighContrastOn) != 0;
        _last = new WindowsLook(light, high);
        return _last;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr Scheme;
    }
}
