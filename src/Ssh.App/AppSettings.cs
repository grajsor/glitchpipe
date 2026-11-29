using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// App-wide settings (PLAN.md 5) in <c>%APPDATA%\ssh\settings.json</c>;
/// <c>SSH_SETTINGS</c> replaces the path for tests.
/// </summary>
public sealed record AppSettings
{
    public const string DefaultFont = "Cascadia Mono";

    /// <summary>The tab font's default: narrow (Condensed) and installed on every Windows 10/11.</summary>
    public const string DefaultTabFont = "Bahnschrift";
    public const int DefaultFontSize = 10;
    public const int MinFontSize = 6;
    public const int MaxFontSize = 36;
    public const int DefaultKeepAlive = 30;
    public const int MaxKeepAlive = 3600;
    public const int DefaultScrollbackLines = 10_000;
    public const int MinScrollbackLines = 1_000;
    public const int MaxScrollbackLines = TerminalNative.MaxHistory;

    /// <summary>How far the pointer may move and still be a click, not a drag.</summary>
    public const int DefaultClickDrift = 5;
    public const int MaxClickDrift = 50;

    /// <summary>SecureCRT's: every printable ASCII character but letters, digits and <c>_</c>.</summary>
    public const string DefaultWordDelimiters = " !\"#$%&'()*+,-./:;<=>?@[\\]^`{|}~";
    public const int MaxWordDelimiters = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The interface's monospace family (DESIGNGUIDE 4.1).</summary>
    public string InterfaceFont { get; init; } = DefaultFont;

    /// <summary>The terminal font of every session that has none of its own.</summary>
    public string TerminalFont { get; init; } = DefaultFont;

    /// <summary>Points, as the terminal control takes them.</summary>
    public int TerminalFontSize { get; init; } = DefaultFontSize;

    /// <summary>Seconds between keepalives for sessions that say default; 0 is off.</summary>
    public int KeepAliveSeconds { get; init; } = DefaultKeepAlive;

    /// <summary>Compression for sessions that say default (PLAN.md 5: off).</summary>
    public bool Compression { get; init; }

    /// <summary>History lines for terminals created after a change; open tabs keep theirs.</summary>
    public int ScrollbackLines { get; init; } = DefaultScrollbackLines;

    /// <summary>What ends a word for double-click and Shift+click (whitespace always does).</summary>
    public string WordDelimiters { get; init; } = DefaultWordDelimiters;

    /// <summary>
    /// Pixels the pointer may move between a press and its release (or a
    /// double-click's two presses) and still count as a click, not a drag.
    /// </summary>
    public int ClickDriftPixels { get; init; } = DefaultClickDrift;

    /// <summary>A typed key or a paste jumps back to the bottom of the buffer.</summary>
    public bool ScrollToBottomOnInput { get; init; } = true;

    /// <summary>The master switch for agent forwarding; off by default.</summary>
    public bool AgentForwarding { get; init; }

    /// <summary>A plain right-click pastes; off means only Shift+right-click does.</summary>
    public bool RightClickPastes { get; init; } = true;

    /// <summary>A paste with a line break opens the paste box to edit it first.</summary>
    public bool EditMultiLinePaste { get; init; } = true;

    /// <summary>What a tab pill says: the saved session's name by default (<see cref="TabTitles"/>).</summary>
    public TabTitleMode TabTitle { get; init; } = TabTitleMode.Name;

    /// <summary>
    /// The tab pills' title font: any installed family, not only monospace
    /// (DESIGNGUIDE 15), so a narrow one fits more of each title.
    /// </summary>
    public string TabFont { get; init; } = DefaultTabFont;

    /// <summary>The tab font's width, where the family has it (Bahnschrift does).</summary>
    public TabFontWidth TabFontWidth { get; init; } = TabFontWidth.Condensed;

    public static AppSettings Current { get; private set; } = new();

    public static string FilePath =>
        Environment.GetEnvironmentVariable("SSH_SETTINGS") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "settings.json");

    /// <summary>The connect screen's recent-target list (PLAN.md 3.1); <c>SSH_RECENT</c> replaces the path for tests.</summary>
    public static string RecentPath =>
        Environment.GetEnvironmentVariable("SSH_RECENT") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "recent.json");

    /// <summary>Reads the file into <see cref="Current"/>; a missing or bad file means the defaults.</summary>
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath) &&
                new FileInfo(FilePath).Length <= 256 * 1024 &&
                JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) is { } read)
            {
                if (read.ScrollbackLines > MaxScrollbackLines)
                {
                    read = read with { ScrollbackLines = MaxScrollbackLines };
                }

                if (TryValidate(read, out _))
                {
                    Current = read;
                    return read;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The defaults are the answer to an unreadable file.
        }

        Current = new AppSettings();
        return Current;
    }

    public static void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
        Current = settings;
    }

    public static bool TryValidate(AppSettings settings, out string error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsFontName(settings.InterfaceFont) || !IsFontName(settings.TerminalFont) || !IsFontName(settings.TabFont))
        {
            error = "font must be a font family name";
            return false;
        }

        if (settings.TerminalFontSize is < MinFontSize or > MaxFontSize)
        {
            error = $"font size must be {MinFontSize}–{MaxFontSize}";
            return false;
        }

        if (settings.KeepAliveSeconds is < 0 or > MaxKeepAlive)
        {
            error = $"keepalive must be 0–{MaxKeepAlive} seconds";
            return false;
        }

        if (settings.ScrollbackLines is < MinScrollbackLines or > MaxScrollbackLines)
        {
            error = $"scrollback must be {MinScrollbackLines.ToString("N0", CultureInfo.InvariantCulture)} to {MaxScrollbackLines.ToString("N0", CultureInfo.InvariantCulture)} lines";
            return false;
        }

        if (settings.WordDelimiters is null || settings.WordDelimiters.Length > MaxWordDelimiters || settings.WordDelimiters.Any(char.IsControl))
        {
            error = $"word delimiters must be at most {MaxWordDelimiters} printable characters";
            return false;
        }

        if (settings.ClickDriftPixels is < 0 or > MaxClickDrift)
        {
            error = $"click drift must be 0–{MaxClickDrift} pixels";
            return false;
        }

        if (!Enum.IsDefined(settings.TabTitle) || !Enum.IsDefined(settings.TabFontWidth))
        {
            error = "tab title and tab font width must be one of the listed choices";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool IsFontName(string name) =>
        name.Trim().Length is > 0 and <= 100 &&
        !name.Any(char.IsControl) &&
        !name.Contains(',', StringComparison.Ordinal) &&
        !name.Contains('\\', StringComparison.Ordinal) &&
        !name.Contains('/', StringComparison.Ordinal) &&
        !name.Contains(':', StringComparison.Ordinal);

    /// <summary>Puts <see cref="InterfaceFont"/> into the app's <c>Mono</c> resource, with Theme.xaml's fallbacks.</summary>
    public void ApplyInterfaceFont()
    {
        if (Application.Current is { } app)
        {
            app.Resources["Mono"] = new FontFamily($"{InterfaceFont}, Consolas, Courier New");
        }
    }

    /// <summary>Puts <see cref="TabFont"/> and <see cref="TabFontWidth"/> into the <c>TabFont</c> and <c>TabFontStretch</c> resources the pills use.</summary>
    public void ApplyTabFont()
    {
        if (Application.Current is { } app)
        {
            app.Resources["TabFont"] = new FontFamily($"{TabFont}, Segoe UI");
            app.Resources["TabFontStretch"] = TabFontWidth switch
            {
                TabFontWidth.Condensed => FontStretches.Condensed,
                TabFontWidth.SemiCondensed => FontStretches.SemiCondensed,
                _ => FontStretches.Normal,
            };
        }
    }
}

/// <summary>Every installed font family, for the tab font (any family, PLAN.md 5).</summary>
public static class InstalledFonts
{
    private static readonly Lazy<IReadOnlyList<string>> Installed = new(() => Fonts.SystemFontFamilies
        .Select(family => family.Source)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray());

    public static IReadOnlyList<string> All => Installed.Value;
}

/// <summary>The installed font families whose glyphs all have one width.</summary>
public static class MonospaceFonts
{
    private static readonly Lazy<IReadOnlyList<string>> Installed = new(() => Fonts.SystemFontFamilies
        .Where(IsMonospace)
        .Select(family => family.Source)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray());

    public static IReadOnlyList<string> All => Installed.Value;

    public static bool IsMonospace(FontFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);
        var typeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        if (!typeface.TryGetGlyphTypeface(out GlyphTypeface glyphs) || glyphs.Symbol)
        {
            return false;
        }

        double? width = null;
        foreach (char c in "iWm.0_")
        {
            if (!glyphs.CharacterToGlyphMap.TryGetValue(c, out ushort index))
            {
                return false;
            }

            double advance = glyphs.AdvanceWidths[index];
            if (width is { } first && Math.Abs(first - advance) > 0.001)
            {
                return false;
            }

            width = advance;
        }

        return true;
    }
}
