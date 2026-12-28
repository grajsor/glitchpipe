using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The app's settings, in <c>settings.json</c> in the settings folder (PLAN.md 4.7, 5); <c>SSH_SETTINGS</c> replaces
/// the path for tests.
/// </summary>
public sealed record AppSettings
{
    public const string DefaultFont = "Cascadia Mono";

    /// <summary>Windows Terminal's tab font, which every Windows 10/11 has.</summary>
    public const string DefaultTabFont = "Segoe UI";
    public const int DefaultFontSize = 10;
    public const int MinFontSize = 6;
    public const int MaxFontSize = 36;
    public const int DefaultKeepAlive = 30;
    public const int MaxKeepAlive = 3600;
    public const int DefaultScrollbackLines = 10_000;
    public const int MinScrollbackLines = 1_000;
    public const int MaxScrollbackLines = TerminalNative.MaxHistory;

    public const int DefaultClickDrift = 5;
    public const int MaxClickDrift = 50;
    public const int DefaultBellToneHertz = 800;
    public const int MinBellToneHertz = 200;
    public const int MaxBellToneHertz = 4000;

    public const int DefaultBellToneMilliseconds = 120;
    public const int MinBellToneMilliseconds = 20;
    public const int MaxBellToneMilliseconds = 1000;
    public const int MaxLogKeepDays = 3650;

    /// <summary>SecureCRT's: every printable ASCII character but letters, digits and <c>_</c>.</summary>
    public const string DefaultWordDelimiters = " !\"#$%&'()*+,-./:;<=>?@[\\]^`{|}~";
    public const int MaxWordDelimiters = 100;

    /// <summary>The local program's longest command line.</summary>
    public const int MaxLocalProgram = 1024;

    internal static IReadOnlyList<string> ProfileSettingNames { get; } =
    [
        "interfaceFont",
        "terminalFont",
        "terminalFontSize",
        "tabTitle",
        "drawerPlacement",
        "tabFont",
        "tabFontWidth",
        "cursorShape",
        "cursorBlink",
        "windowColours",
        "theme",
        "colorScheme",
        "bell",
        "bellToneHertz",
        "bellToneMilliseconds",
        "logTimestamps",
        "logKeepDays",
        "reopenTabs",
        "checkForUpdates",
        "updateInterval",
        "keepAliveSeconds",
        "compression",
        "reconnectAutomatically",
        "reconnectDelaysSeconds",
        "reconnectGiveUpMinutes",
        "agentForwarding",
        "askBeforeAgentSigns",
        "localFont",
        "localFontSize",
        "wordDelimiters",
        "highlightKeywords",
        "highlightRed",
        "highlightYellow",
        "highlightGreen",
        "highlightCyan",
        "clickDriftPixels",
        "rightClickPastes",
        "editMultiLinePaste",
        "pasteBlocksDirectly",
        "serverSetsClipboard",
        "scrollbackLines",
        "scrollToBottomOnInput",
        "renames",
    ];

    internal static IReadOnlyList<string> ProfileLeftOut { get; } =
    [
        "localProgram",
        "editor",
        "viewer",
        "wakeProgram",
        "logFolder",
        "neverOfferSave",
    ];

    internal static IReadOnlyList<string> NamesOf(ProfilePart part) => part switch
    {
        ProfilePart.Settings => ProfileSettingNames,
        ProfilePart.Keys => ["keys"],
        ProfilePart.Commands => ["commands"],
        _ => [],
    };

    /// <summary>
    /// True for an empty <c>commands</c>, <c>keys</c> or <c>renames</c> list. An export leaves it out and an import
    /// skips it, or it would clear the list here (PLAN.md 4.3).
    /// </summary>
    internal static bool IsEmptyList(string name, JsonNode? value) =>
        name is "commands" or "keys" or "renames" && value switch
        {
            null => true,
            JsonObject pairs => pairs.Count == 0,
            JsonArray items => items.Count == 0,
            JsonValue text => text.TryGetValue(out string? line) && string.IsNullOrWhiteSpace(line),
            _ => false,
        };

    internal JsonObject ToJsonObject() => JsonSerializer.SerializeToNode(this, JsonOptions)!.AsObject();

    /// <summary>
    /// <paramref name="current"/> with the profile's values for <paramref name="names"/>. Each replaces the one here,
    /// but saved commands are merged by name (PLAN.md 4.3).
    /// </summary>
    internal static AppSettings WithProfile(
        AppSettings current,
        JsonObject incoming,
        IReadOnlyCollection<string> names,
        out IReadOnlyList<string> changed,
        out IReadOnlyList<string> notRead)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(names);
        List<string> considered = [.. names.Where(name => incoming.ContainsKey(name) && !IsEmptyList(name, incoming[name]))];
        changed = [];
        if (considered.Count == 0)
        {
            notRead = [];
            return current;
        }

        var filtered = new JsonObject();
        foreach (string name in considered)
        {
            filtered[name] = incoming[name]?.DeepClone();
        }

        var readNotRead = new List<string>();
        AppSettings? read = Read(filtered.ToJsonString(JsonOptions), readNotRead);
        if (read is null || readNotRead.Any(name => !considered.Contains(name)))
        {
            notRead = considered;
            return current;
        }

        JsonObject readJson = read.ToJsonObject();
        List<string> counted = [];
        foreach (string name in considered)
        {
            if (!readNotRead.Contains(name) && JsonNode.DeepEquals(readJson[name], incoming[name]))
            {
                counted.Add(name);
            }
        }

        JsonObject currentJson = current.ToJsonObject();
        var resultJson = new JsonObject();
        foreach ((string name, JsonNode? value) in currentJson)
        {
            resultJson[name] = value?.DeepClone();
        }

        foreach (string name in counted)
        {
            resultJson[name] = readJson[name]?.DeepClone();
        }

        if (counted.Contains("commands") &&
            SavedCommands.TryParse(current.Commands, out IReadOnlyList<SavedCommand> here, out _) &&
            SavedCommands.TryParse(read.Commands, out IReadOnlyList<SavedCommand> theirs, out _))
        {
            IReadOnlyList<SavedCommand> merged = SavedCommands.WithProfile(here, theirs);
            resultJson["commands"] = merged.SequenceEqual(here) ? current.Commands : SavedCommands.ToText(merged);
        }

        if (counted.Contains("checkForUpdates") && !incoming.ContainsKey("updateInterval"))
        {
            resultJson["updateInterval"] = null; // the profile is from before this setting: see UpdatesEvery
        }

        var resultNotRead = new List<string>();
        AppSettings? result = Read(resultJson.ToJsonString(JsonOptions), resultNotRead);
        if (result is null || resultNotRead.Count > 0)
        {
            notRead = considered;
            return current;
        }

        JsonObject resultObject = result.ToJsonObject();
        List<string> order = [.. ProfileSettingNames, "keys", "commands"];
        changed = [.. order.Where(name => !JsonNode.DeepEquals(currentJson[name], resultObject[name]))];
        notRead = [.. considered.Where(name => !counted.Contains(name))];
        return result;
    }

    /// <summary>
    /// <paramref name="now"/> with only what the user changed in a form: the values of <paramref name="form"/> that
    /// differ from <paramref name="filled"/>, which the form was filled with. An import may have changed other settings
    /// meanwhile.
    /// </summary>
    internal static AppSettings WithForm(AppSettings now, AppSettings filled, AppSettings form)
    {
        JsonObject result = now.ToJsonObject();
        JsonObject was = filled.ToJsonObject();
        foreach ((string name, JsonNode? value) in form.ToJsonObject())
        {
            // A setting that was never chosen (updateInterval) is chosen by the first save.
            if (result[name] is null || !JsonNode.DeepEquals(was[name], value))
            {
                result[name] = value?.DeepClone();
            }
        }

        return result.Deserialize<AppSettings>(JsonOptions)!;
    }

    /// <summary>At <see cref="App"/>'s start, gets the first read ready with a made-up text. No file is read and nothing is kept.</summary>
    internal static void Warm() => _ = JsonSerializer.Deserialize<AppSettings>(
        """{ "terminalFontSize": 12, "tabTitle": "name", "keys": {}, "renames": [], "neverOfferSave": [], "reconnectDelaysSeconds": [1] }""", JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The interface's monospace family (DESIGNGUIDE 3, SCREENS.md 3).</summary>
    public string InterfaceFont { get; init; } = DefaultFont;

    /// <summary>For every session that has no font of its own.</summary>
    public string TerminalFont { get; init; } = DefaultFont;

    /// <summary>Points, as the terminal control takes them.</summary>
    public int TerminalFontSize { get; init; } = DefaultFontSize;

    /// <summary>For sessions set to default; 0 is off.</summary>
    public int KeepAliveSeconds { get; init; } = DefaultKeepAlive;

    /// <summary>For sessions set to default; off by default (PLAN.md 5).</summary>
    public bool Compression { get; init; }

    /// <summary>For lost SSH connections (PLAN.md 3.7).</summary>
    public bool ReconnectAutomatically { get; init; } = true;

    /// <summary>In seconds, used in order; the last one repeats (PLAN.md 3.7).</summary>
    public DelayList ReconnectDelaysSeconds { get; init; } = new(ReconnectSchedule.DefaultDelays);

    /// <summary>A lost connection stops retrying after this many minutes; 0 is never (PLAN.md 3.7).</summary>
    public int ReconnectGiveUpMinutes { get; init; } = ReconnectSchedule.DefaultGiveUpMinutes;

    /// <summary>Wakes a host (PLAN.md 3.14); empty sends the packet on this network.</summary>
    public string WakeProgram { get; init; } = string.Empty;

    /// <summary>The built-in local entry's command line (PLAN.md 3.15); empty is the default shell.</summary>
    public string LocalProgram { get; init; } = string.Empty;

    /// <summary>A local tab's terminal font (PLAN.md 3.15); empty is <see cref="TerminalFont"/>.</summary>
    public string LocalFont { get; init; } = string.Empty;

    /// <summary>A local tab's font size in points (PLAN.md 3.15); 0 is <see cref="TerminalFontSize"/>.</summary>
    public int LocalFontSize { get; init; }

    /// <summary>Opens a server file on F4; empty is Windows' app for its type (PLAN.md 5, 7.1).</summary>
    public string Editor { get; init; } = string.Empty;

    /// <summary>Opens a file on F3 View; empty is the app's own viewer.</summary>
    public string Viewer { get; init; } = string.Empty;

    /// <summary>A change applies to new terminals; open tabs keep their number of history lines.</summary>
    public int ScrollbackLines { get; init; } = DefaultScrollbackLines;

    /// <summary>The characters that end a word for double-click and Shift+click. Whitespace always does.</summary>
    public string WordDelimiters { get; init; } = DefaultWordDelimiters;

    /// <summary>Colours the words of the four highlight lines in terminal output (PLAN.md 6).</summary>
    public bool HighlightKeywords { get; init; }

    /// <summary>Words split by whitespace, or a /regex/ (PLAN.md 6).</summary>
    public string HighlightRed { get; init; } = "error failed fatal";

    public string HighlightYellow { get; init; } = "warning timeout";

    public string HighlightGreen { get; init; } = string.Empty;

    public string HighlightCyan { get; init; } = string.Empty;

    /// <summary>
    /// Pointer movement in pixels, between press and release or a double-click's presses, that is still a click, not a
    /// drag.
    /// </summary>
    public int ClickDriftPixels { get; init; } = DefaultClickDrift;

    /// <summary>Input means a typed key or a paste.</summary>
    public bool ScrollToBottomOnInput { get; init; } = true;

    /// <summary>The master switch for agent forwarding.</summary>
    public bool AgentForwarding { get; init; }

    /// <summary>Ask before every signature the forwarded agent is asked for.</summary>
    public bool AskBeforeAgentSigns { get; init; }

    /// <summary>A plain right-click pastes; off means only Shift+right-click does.</summary>
    public bool RightClickPastes { get; init; } = true;

    /// <summary>
    /// Credential targets answered Never to saving. A missing, null or wrong-typed value is an empty list; the rest of
    /// the file loads (PLAN.md 2.4).
    /// </summary>
    [JsonConverter(typeof(NeverOfferSaveConverter))]
    public NeverOfferList NeverOfferSave { get; init; } = NeverOfferList.CreateEmpty();

    /// <summary>A paste with a line break opens the paste box to edit it first.</summary>
    public bool EditMultiLinePaste { get; init; } = true;

    /// <summary>No paste box where the program takes a paste as one block (PLAN.md 6): no line of it runs by itself.</summary>
    public bool PasteBlocksDirectly { get; init; }

    /// <summary>A program on the server may set the clipboard (OSC 52), as in Windows Terminal (PLAN.md 6).</summary>
    public bool ServerSetsClipboard { get; init; } = true;

    /// <summary>What a tab pill says (<see cref="TabTitles"/>).</summary>
    [JsonConverter(typeof(TabTitleConverter))]
    public TabTitleMode TabTitle { get; init; } = TabTitleMode.Name;

    /// <summary>Where the session drawer opens. Group is inside the keyboard tab group (PLAN.md 7).</summary>
    [JsonConverter(typeof(DrawerPlacementConverter))]
    public DrawerPlacement DrawerPlacement { get; init; } = DrawerPlacement.Group;

    /// <summary>Tab title font: any installed family, so a narrow one fits more (SCREENS.md 3).</summary>
    public string TabFont { get; init; } = DefaultTabFont;

    /// <summary>Only for a family that has widths, as Bahnschrift does.</summary>
    [JsonConverter(typeof(TabFontWidthConverter))]
    public TabFontWidth TabFontWidth { get; init; } = TabFontWidth.Normal;

    /// <summary>A bad value reads as the default (PLAN.md 5).</summary>
    [JsonConverter(typeof(CursorShapeConverter))]
    public CursorShape CursorShape { get; init; } = CursorShape.Block;

    /// <summary>With reduced motion the cursor is always steady.</summary>
    public bool CursorBlink { get; init; } = true;

    /// <summary>The terminal's ANSI palette; a bad value reads as xterm (PLAN.md 5).</summary>
    [JsonConverter(typeof(ColorSchemeConverter))]
    public ColorScheme ColorScheme { get; init; } = ColorScheme.Xterm;

    /// <summary>The app's own colours: dark, light or as Windows' app mode is. High contrast wins over this (PLAN.md 5).</summary>
    [JsonConverter(typeof(AppThemeConverter))]
    public AppTheme Theme { get; init; } = AppTheme.Dark;

    /// <summary>The app's background shade (PLAN.md 5), not the terminal's <see cref="ColorScheme"/>.</summary>
    [JsonConverter(typeof(WindowColoursConverter))]
    public WindowColours WindowColours { get; init; } = WindowColours.BlueGrey;

    /// <summary>For a bell from the remote; a bad value reads as flash (PLAN.md 5).</summary>
    [JsonConverter(typeof(BellConverter))]
    public Bell Bell { get; init; } = Bell.Flash;

    public int BellToneHertz { get; init; } = DefaultBellToneHertz;

    public int BellToneMilliseconds { get; init; } = DefaultBellToneMilliseconds;

    /// <summary>Empty means <see cref="DefaultLogFolder"/> (PLAN.md 5).</summary>
    [JsonConverter(typeof(LogFolderConverter))]
    public string LogFolder { get; init; } = string.Empty;

    /// <summary>One <c>name = text</c> per line (PLAN.md 5).</summary>
    public string Commands { get; init; } = string.Empty;

    /// <summary>What the rename window keeps under a name (PLAN.md 7.1).</summary>
    [JsonConverter(typeof(SavedRenamesConverter))]
    public SavedRenames Renames { get; init; } = [];

    /// <summary>Whether each log line starts with the time its first character arrived.</summary>
    public bool LogTimestamps { get; init; }

    /// <summary>Older logs go to the Recycle Bin; 0 keeps them all (PLAN.md 5).</summary>
    public int LogKeepDays { get; init; }

    public static string DefaultLogFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GlitchPipe logs");

    /// <summary>The log folder with <c>~</c> and <c>%…%</c> filled in.</summary>
    [JsonIgnore]
    public string EffectiveLogFolder => Session.ExpandPath(LogFolder) is { Length: > 0 } folder ? folder : DefaultLogFolder;

    /// <summary>Reopen the tabs recorded in tabs.json at startup (PLAN.md 3.6).</summary>
    public bool ReopenTabs { get; init; }

    /// <summary>Check for a newer signed release when the app starts (PLAN.md Updates).</summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>How often to check while the app runs. Null until it is chosen; UpdatesEvery() gives the interval then.</summary>
    public CheckEvery? UpdateInterval { get; init; }

    /// <summary>The interval in use. Older files have only <see cref="CheckForUpdates"/>, where off meant no check at all.</summary>
    public CheckEvery UpdatesEvery() => UpdateInterval ?? (CheckForUpdates ? CheckEvery.Day : CheckEvery.Never);

    /// <summary>
    /// Changed keys, command name → key (PLAN.md 5); empty means all defaults. A wrong-typed value reads as empty; the
    /// rest of the file loads.
    /// </summary>
    [JsonConverter(typeof(KeyListConverter))]
    public KeyList Keys { get; init; } = new();

    /// <summary>Every command's key, read again only when <see cref="Keys"/> is another object.</summary>
    [JsonIgnore]
    public KeyMap KeyMap
    {
        get
        {
            (KeyList Keys, KeyMap Map)? last = _lastKeyMap;
            if (last is { } known && ReferenceEquals(known.Keys, Keys))
            {
                return known.Map;
            }

            KeyMap map = KeyMap.Read(Keys);
            _lastKeyMap = (Keys, map);
            return map;
        }
    }

    private static (KeyList Keys, KeyMap Map)? _lastKeyMap;

    public static AppSettings Current { get; private set; } = new();

    /// <summary>
    /// Resets the settings in memory without touching disk: a test's cleanup must not read the user's settings.json or
    /// write a .bad copy of it. Also clears the unreadable-file flag, so a later Save is not refused. Takes Save's
    /// write lock.
    /// </summary>
    internal static void ResetForTests()
    {
        lock (WriteGate)
        {
            _readFailed = false;
            _lastNotRead = [];
            Current = new AppSettings();
            LoadNotice = null;
        }
    }

    public static string FilePath => AppFile.Settings.FilePath;

    /// <summary>Recent targets (PLAN.md 3.1); <c>SSH_RECENT</c> replaces the path for tests.</summary>
    public static string RecentPath => AppFile.Recent.FilePath;

    /// <summary>What the last <see cref="Load"/> could not read, as the start's notice says it; null if nothing.</summary>
    public static string? LoadNotice { get; private set; }

    /// <summary>The copy of a file that was not read whole, beside that file.</summary>
    public static string BadFilePath => AppFile.Settings.BadPath;

    /// <summary>
    /// Reads settings.json. An unreadable or rule-breaking value gets its default, the rest stays; a file that is not
    /// JSON gives all defaults. <see cref="LoadNotice"/> says what was not read, and the file is copied to
    /// <see cref="BadFilePath"/> before any save can replace it (PLAN.md 5).
    /// </summary>
    public static AppSettings Load()
    {
        LoadNotice = null;
        _readFailed = false;
        var settings = new AppSettings();
        var notRead = new List<string>();
        bool unreadable = false;
        try
        {
            FileRead file = AppFile.Settings.Read();
            AppSettings? read = file.Text is { } text ? Read(text, notRead) : null;
            unreadable = read is null && (file.TooLarge || file.Text is not null);
            settings = read ?? settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is held or out of reach: use the defaults and never write over it.
            unreadable = true;
            _readFailed = true;
        }
        catch (Exception)
        {
            // Nothing in the file is worth failing to start for.
            unreadable = true;
        }

        if (unreadable || notRead.Count > 0)
        {
            bool kept = AppFile.Settings.KeepBad();
            _readFailed |= !kept && File.Exists(FilePath); // never overwrite the only copy of what was not read
            string what = (unreadable
                ? $"{Path.GetFileName(FilePath)} could not be read · the defaults are in use"
                : $"{Path.GetFileName(FilePath)}: {string.Join(", ", notRead)} not read · {(notRead.Count == 1 ? "its default is" : "their defaults are")} in use") +
                (_readFailed ? " and the file is not overwritten this run" : string.Empty);
            LoadNotice = kept ? $"{what} · the file is kept as {Path.GetFileName(BadFilePath)}" : what;
        }

        _lastNotRead = [.. notRead];
        Current = settings;
        return settings;
    }

    /// <summary>
    /// True when the file must not be overwritten this run: it could not be opened, or not be copied to
    /// <see cref="BadFilePath"/>.
    /// </summary>
    private static bool _readFailed;

    /// <summary>The names the last <see cref="Load"/> could not read, as the file held them then.</summary>
    private static List<string> _lastNotRead = [];

    /// <summary>
    /// Bad values get their defaults and are named in <paramref name="notRead"/>. Null when the text is not a settings
    /// object at all.
    /// </summary>
    private static AppSettings? Read(string text, List<string> notRead)
    {
        AppSettings? read;
        try
        {
            read = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
        }
        catch (JsonException)
        {
            read = ReadValueByValue(text, notRead);
        }

        return read is null ? null : Repaired(read, notRead);
    }

    /// <summary>For a file with a value of the wrong kind: tries each property alone and leaves out those that cannot be read.</summary>
    private static AppSettings? ReadValueByValue(string text, List<string> notRead)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(text) is not System.Text.Json.Nodes.JsonObject file)
            {
                return null;
            }

            foreach (string name in file.Select(property => property.Key).ToList())
            {
                var alone = new System.Text.Json.Nodes.JsonObject { [name] = file[name]?.DeepClone() };
                try
                {
                    _ = JsonSerializer.Deserialize<AppSettings>(alone.ToJsonString(), JsonOptions);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // InvalidOperationException: half a character (\ud83d alone) in the value.
                    notRead.Add(name);
                    _ = file.Remove(name);
                }
            }

            return JsonSerializer.Deserialize<AppSettings>(file.ToJsonString(), JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Not JSON, a name given twice (JsonObject refuses it) or half a character in a name: cannot be read value
            // by value.
            return null;
        }
    }

    /// <summary>
    /// Gives each value that breaks its rule (<see cref="TryValidate"/>) its default and adds its settings.json name to
    /// <paramref name="notRead"/>.
    /// </summary>
    private static AppSettings Repaired(AppSettings read, List<string> notRead)
    {
        var defaults = new AppSettings();
        AppSettings Fix(bool bad, string name, Func<AppSettings, AppSettings> reset)
        {
            if (!bad)
            {
                return read;
            }

            notRead.Add(name);
            return reset(read);
        }

        if (read.ScrollbackLines > MaxScrollbackLines)
        {
            // A value above the cap is cut to the cap, with no notice.
            read = read with { ScrollbackLines = MaxScrollbackLines };
        }

        read = Fix(read.InterfaceFont is null || !IsFontName(read.InterfaceFont), "interfaceFont", s => s with { InterfaceFont = defaults.InterfaceFont });
        read = Fix(read.TerminalFont is null || !IsFontName(read.TerminalFont), "terminalFont", s => s with { TerminalFont = defaults.TerminalFont });
        read = Fix(read.TabFont is null || !IsFontName(read.TabFont), "tabFont", s => s with { TabFont = defaults.TabFont });
        read = Fix(read.TerminalFontSize is < MinFontSize or > MaxFontSize, "terminalFontSize", s => s with { TerminalFontSize = defaults.TerminalFontSize });
        read = Fix(read.KeepAliveSeconds is < 0 or > MaxKeepAlive, "keepAliveSeconds", s => s with { KeepAliveSeconds = defaults.KeepAliveSeconds });
        read = Fix(
            read.ReconnectDelaysSeconds is null || BadReconnectDelays(read.ReconnectDelaysSeconds),
            "reconnectDelaysSeconds",
            s => s with { ReconnectDelaysSeconds = new DelayList(ReconnectSchedule.DefaultDelays) });
        read = Fix(
            read.ReconnectGiveUpMinutes is < 0 or > ReconnectSchedule.MaxGiveUpMinutes,
            "reconnectGiveUpMinutes",
            s => s with { ReconnectGiveUpMinutes = defaults.ReconnectGiveUpMinutes });
        read = Fix(read.ScrollbackLines < MinScrollbackLines, "scrollbackLines", s => s with { ScrollbackLines = defaults.ScrollbackLines });
        read = Fix(
            read.WordDelimiters is null || read.WordDelimiters.Length > MaxWordDelimiters || read.WordDelimiters.Any(char.IsControl),
            "wordDelimiters",
            s => s with { WordDelimiters = defaults.WordDelimiters });
        read = Fix(
            read.HighlightRed is null || KeywordHighlight.InvalidRegex(read.HighlightRed) is not null,
            "highlightRed",
            s => s with { HighlightRed = defaults.HighlightRed });
        read = Fix(
            read.HighlightYellow is null || KeywordHighlight.InvalidRegex(read.HighlightYellow) is not null,
            "highlightYellow",
            s => s with { HighlightYellow = defaults.HighlightYellow });
        read = Fix(
            read.HighlightGreen is null || KeywordHighlight.InvalidRegex(read.HighlightGreen) is not null,
            "highlightGreen",
            s => s with { HighlightGreen = defaults.HighlightGreen });
        read = Fix(
            read.HighlightCyan is null || KeywordHighlight.InvalidRegex(read.HighlightCyan) is not null,
            "highlightCyan",
            s => s with { HighlightCyan = defaults.HighlightCyan });
        read = Fix(read.ClickDriftPixels is < 0 or > MaxClickDrift, "clickDriftPixels", s => s with { ClickDriftPixels = defaults.ClickDriftPixels });
        read = Fix(read.BellToneHertz is < MinBellToneHertz or > MaxBellToneHertz, "bellToneHertz", s => s with { BellToneHertz = defaults.BellToneHertz });
        read = Fix(
            read.BellToneMilliseconds is < MinBellToneMilliseconds or > MaxBellToneMilliseconds,
            "bellToneMilliseconds",
            s => s with { BellToneMilliseconds = defaults.BellToneMilliseconds });
        read = Fix(!Enum.IsDefined(read.TabTitle), "tabTitle", s => s with { TabTitle = defaults.TabTitle });
        read = Fix(!Enum.IsDefined(read.DrawerPlacement), "drawerPlacement", s => s with { DrawerPlacement = defaults.DrawerPlacement });
        read = Fix(read.UpdateInterval is { } every && !Enum.IsDefined(every), "updateInterval", s => s with { UpdateInterval = defaults.UpdateInterval });
        read = Fix(!Enum.IsDefined(read.TabFontWidth), "tabFontWidth", s => s with { TabFontWidth = defaults.TabFontWidth });
        read = Fix(read.LogFolder is null || LogFolderProblem(read.LogFolder) is not null, "logFolder", s => s with { LogFolder = defaults.LogFolder });
        read = Fix(read.Commands is null || !SavedCommands.TryParse(read.Commands, out _, out _), "commands", s => s with { Commands = defaults.Commands });
        read = Fix(read.LogKeepDays is < 0 or > MaxLogKeepDays, "logKeepDays", s => s with { LogKeepDays = defaults.LogKeepDays });
        // An unknown command or unreadable key drops only its entry. The rest is settled rule by rule.
        if (read.Keys is { } keys)
        {
            KeyList readable = ReadableKeys(keys);
            if (readable.Count != keys.Count)
            {
                read = Fix(true, "keys", s => s with { Keys = readable });
            }

            if (KeyProblem(read.Keys) is not null)
            {
                var changed = new Dictionary<KeyCommand, KeyChord>();
                foreach ((string name, string text) in read.Keys)
                {
                    if (KeyCommands.All.FirstOrDefault(info => string.Equals(info.Name, name, StringComparison.OrdinalIgnoreCase)) is { } info &&
                        KeyChord.TryParse(text, out KeyChord chord))
                    {
                        changed[info.Command] = chord;
                    }
                }

                IReadOnlyDictionary<KeyCommand, KeyChord> settled = KeyMap.Settled(changed, out bool dropped);
                read = read with { Keys = new KeyList(new KeyMap(settled).Write()) };
                if (dropped && !notRead.Contains("keys"))
                {
                    notRead.Add("keys");
                }
            }
        }
        else
        {
            read = Fix(true, "keys", s => s with { Keys = new KeyList() });
        }

        read = Fix(read.WakeProgram is null, "wakeProgram", s => s with { WakeProgram = defaults.WakeProgram });
        read = Fix(BadLocalProgram(read.LocalProgram), "localProgram", s => s with { LocalProgram = defaults.LocalProgram });
        read = Fix(read.LocalFont is null || (read.LocalFont.Length > 0 && !IsFontName(read.LocalFont)), "localFont", s => s with { LocalFont = defaults.LocalFont });
        read = Fix(read.LocalFontSize != 0 && read.LocalFontSize is < MinFontSize or > MaxFontSize, "localFontSize", s => s with { LocalFontSize = defaults.LocalFontSize });
        read = Fix(read.Editor is null, "editor", s => s with { Editor = defaults.Editor });
        read = Fix(read.Viewer is null, "viewer", s => s with { Viewer = defaults.Viewer });

        // The rules above are TryValidate's own. A rule added only there still lets no bad value through: all settings
        // get their defaults.
        if (!TryValidate(read, out string error))
        {
            notRead.Add(error);
            return defaults;
        }

        return read;
    }

    /// <summary>Allows one settings write at a time; its read of <see cref="Current"/> is inside the lock too.</summary>
    private static readonly object WriteGate = new();

    /// <summary>
    /// Changes and writes <see cref="Current"/> under one lock, so no writer drops another's change. Only what this
    /// save changed is replaced on disk (<see cref="TextOver"/>), so another build's values survive. False, writing
    /// nothing, if this run could not read the file. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when the write fails.
    /// </summary>
    public static bool Update(Func<AppSettings, AppSettings> change, out AppSettings saved)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (WriteGate)
        {
            AppSettings before = Current;
            saved = change(before);
            if (_readFailed && File.Exists(FilePath))
            {
                // Never write over an unreadable file: it may have no copy. The new settings still apply until the app
                // closes.
                Current = saved;
                return false;
            }

            using (AppFile.Settings.Lock())
            {
                string text = TextOver(before, saved);
                if (!AppFile.Settings.Fits(text))
                {
                    throw new IOException("the settings would be larger than settings.json can be"); // the next start would read none of them
                }

                AppFile.Settings.Write(text);
            }

            _lastNotRead = [];
            Current = saved;
            return true;
        }
    }

    /// <summary>
    /// The JSON a save writes: the file on disk with only this save's changes. Unknown names stay, missing settings are
    /// added, and a value still unreadable since <see cref="Load"/> gets the one in use. A file that is no settings
    /// object, or gives a name twice, is kept as <see cref="BadFilePath"/> and written whole.
    /// </summary>
    private static string TextOver(AppSettings before, AppSettings after)
    {
        JsonObject whole = after.ToJsonObject();
        var notRead = new List<string>();
        FileRead onDisk = AppFile.Settings.Read();
        if (onDisk.Text is { } text && Read(text, notRead) is not null && notRead.All(whole.ContainsKey))
        {
            try
            {
                if (JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is JsonObject file)
                {
                    JsonObject old = before.ToJsonObject();
                    foreach ((string name, JsonNode? value) in whole)
                    {
                        if (!file.ContainsKey(name) ||
                            !JsonNode.DeepEquals(old[name], value) ||
                            (notRead.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                                _lastNotRead.Contains(name, StringComparer.OrdinalIgnoreCase)))
                        {
                            file[name] = value?.DeepClone();
                        }
                    }

                    return file.ToJsonString(JsonOptions);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // A name given twice (JsonObject refuses it at the first look-up), or half a character in a kept value
                // (a setting unknown to this build), which cannot be written again.
            }
        }

        if ((onDisk.TooLarge || onDisk.Text is not null) && !AppFile.Settings.KeepBad())
        {
            throw new IOException($"{Path.GetFileName(FilePath)} could not be kept as {Path.GetFileName(BadFilePath)}");
        }

        return whole.ToJsonString(JsonOptions);
    }

    /// <summary>True when the user answered Never to saving a password for this Credential Manager target. Ignores case.</summary>
    public bool NeverOffers(string target) =>
        NeverOfferSave.Any(item => string.Equals(item, target, StringComparison.OrdinalIgnoreCase));

    /// <summary>A copy with <paramref name="target"/> added once or removed, ignoring case.</summary>
    public AppSettings WithNeverOffer(string target, bool never)
    {
        ArgumentNullException.ThrowIfNull(target);
        List<string> targets =
            [.. NeverOfferSave.Where(item => !string.Equals(item, target, StringComparison.OrdinalIgnoreCase))];
        if (never)
        {
            targets.Add(target);
        }

        return this with { NeverOfferSave = new NeverOfferList(targets) };
    }

    /// <summary>The entries that name a command and a key this build can read.</summary>
    private static KeyList ReadableKeys(KeyList keys)
    {
        var readable = new KeyList();
        foreach ((string name, string text) in keys)
        {
            if (KeyCommands.All.Any(info => string.Equals(info.Name, name, StringComparison.OrdinalIgnoreCase)) &&
                KeyChord.TryParse(text, out _))
            {
                readable[name] = text;
            }
        }

        return readable;
    }

    private static string? KeyProblem(KeyList keys)
    {
        var changed = new Dictionary<KeyCommand, KeyChord>();
        foreach ((string name, string text) in keys)
        {
            if (KeyCommands.All.FirstOrDefault(info => string.Equals(info.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } info)
            {
                return $"{name} is not a command";
            }

            if (!KeyChord.TryParse(text, out KeyChord chord))
            {
                return $"{info.Label}: {text} is not a key";
            }

            changed[info.Command] = chord;
        }

        return KeyMap.Problem(changed);
    }

    /// <summary>True when the delays break the retry field's rule (PLAN.md 3.7).</summary>
    private static bool BadReconnectDelays(DelayList delays) =>
        delays.Count is < 1 or > ReconnectSchedule.MaxDelays ||
        delays.Any(seconds => seconds is < 1 or > ReconnectSchedule.MaxDelaySeconds);

    private static string? HighlightProblem(string colour, string? line)
    {
        if (line is null)
        {
            return $"highlight {colour}: line is missing";
        }

        return KeywordHighlight.InvalidRegex(line) is { } problem ? $"highlight {colour}: {problem}" : null;
    }

    private static bool BadLocalProgram(string? program) =>
        program is null || program.Length > MaxLocalProgram || program.Any(char.IsControl);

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

        if (settings.ReconnectDelaysSeconds is null || BadReconnectDelays(settings.ReconnectDelaysSeconds))
        {
            error = ReconnectSchedule.DelaysRule;
            return false;
        }

        if (settings.ReconnectGiveUpMinutes is < 0 or > ReconnectSchedule.MaxGiveUpMinutes)
        {
            error = ReconnectSchedule.GiveUpRule;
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

        if (HighlightProblem("red", settings.HighlightRed) is { } redProblem)
        {
            error = redProblem;
            return false;
        }

        if (HighlightProblem("yellow", settings.HighlightYellow) is { } yellowProblem)
        {
            error = yellowProblem;
            return false;
        }

        if (HighlightProblem("green", settings.HighlightGreen) is { } greenProblem)
        {
            error = greenProblem;
            return false;
        }

        if (HighlightProblem("cyan", settings.HighlightCyan) is { } cyanProblem)
        {
            error = cyanProblem;
            return false;
        }

        if (settings.ClickDriftPixels is < 0 or > MaxClickDrift)
        {
            error = $"click drift must be 0–{MaxClickDrift} pixels";
            return false;
        }

        if (settings.BellToneHertz is < MinBellToneHertz or > MaxBellToneHertz)
        {
            error = $"bell tone must be {MinBellToneHertz}–{MaxBellToneHertz} Hz";
            return false;
        }

        if (settings.BellToneMilliseconds is < MinBellToneMilliseconds or > MaxBellToneMilliseconds)
        {
            error = $"bell length must be {MinBellToneMilliseconds}–{MaxBellToneMilliseconds} ms";
            return false;
        }

        if (!Enum.IsDefined(settings.TabTitle) || !Enum.IsDefined(settings.TabFontWidth))
        {
            error = "tab title and tab font width must be one of the listed choices";
            return false;
        }

        if (!Enum.IsDefined(settings.DrawerPlacement))
        {
            error = "drawer placement must be one of the listed choices";
            return false;
        }

        if (LogFolderProblem(settings.LogFolder) is { } folderProblem)
        {
            error = $"log folder: {folderProblem}";
            return false;
        }

        if (settings.LogKeepDays is < 0 or > MaxLogKeepDays)
        {
            error = $"keep logs: 0 to {MaxLogKeepDays} days";
            return false;
        }

        if (KeyProblem(settings.Keys) is { } keyProblem)
        {
            error = $"keys: {keyProblem}";
            return false;
        }

        if (BadLocalProgram(settings.LocalProgram))
        {
            error = $"local program must be 0–{MaxLocalProgram} characters and contain no control characters";
            return false;
        }

        if (settings.LocalFont.Length > 0 && !IsFontName(settings.LocalFont))
        {
            error = "font must be a font family name";
            return false;
        }

        if (settings.LocalFontSize != 0 && settings.LocalFontSize is < MinFontSize or > MaxFontSize)
        {
            error = $"font size must be {MinFontSize}–{MaxFontSize}";
            return false;
        }

        // Refuse now, not save, what Repaired would reset at the next start.
        if (settings.Commands is { } commands && !SavedCommands.TryParse(commands, out _, out string commandsError))
        {
            error = commandsError.StartsWith("commands", StringComparison.Ordinal) ? commandsError : "commands: " + commandsError;
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Null for no folder or a usable Windows path once <c>~</c> and <c>%…%</c> are filled in: <c>X:\</c>, <c>X:/</c>
    /// or <c>\\</c>, then no <c>&lt; &gt; " | ? * :</c> or control character. Else what is wrong; without the prefix
    /// logs would go below the app's starting folder.
    /// </summary>
    private static string? LogFolderProblem(string folder)
    {
        folder = Session.ExpandPath(folder);
        string rest = folder;
        if (rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] is '\\' or '/')
        {
            rest = rest[3..];
        }
        else if (rest.StartsWith(@"\\", StringComparison.Ordinal))
        {
            rest = rest[2..];
        }

        return rest.Any(character => char.IsControl(character) || "<>\"|?*:".Contains(character))
            ? "contains a character Windows cannot use"
            : folder.Length > 0 && !Path.IsPathFullyQualified(folder)
                ? @"give the whole path, such as D:\logs"
                : null;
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

    /// <summary>Puts the tab font into the resources the pills use.</summary>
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

    /// <summary>Puts theme and shade into the palette the brushes bind to. UI thread only.</summary>
    public void ApplyTheme()
    {
        if (Application.Current is not null)
        {
            Palette.Current.Apply(Palette.Resolve(Theme, WindowsLook.Read()), WindowColours);
        }
    }
}

/// <summary>
/// A choice setting, read like the others: an unknown word is the default, with no notice (PLAN.md 5). Written in
/// camelCase.
/// </summary>
internal abstract class LenientEnumConverter<T>(T fallback) : JsonConverter<T>
    where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            Enum.TryParse(reader.GetString(), ignoreCase: true, out T parsed) && Enum.IsDefined(parsed) &&
            !char.IsAsciiDigit(reader.GetString()![0]))
        {
            return parsed;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return fallback;
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));
    }
}

internal sealed class TabTitleConverter() : LenientEnumConverter<TabTitleMode>(TabTitleMode.Name);

internal sealed class DrawerPlacementConverter() : LenientEnumConverter<DrawerPlacement>(DrawerPlacement.Group);

internal sealed class TabFontWidthConverter() : LenientEnumConverter<TabFontWidth>(TabFontWidth.Normal);

/// <summary>Reads any JSON value as the log folder: a wrong type is the default and the rest of the file still loads.</summary>
internal sealed class LogFolderConverter : JsonConverter<string>
{
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString() ?? string.Empty;
        }

        reader.Skip();
        return string.Empty;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

/// <summary>
/// Writes a string array; reads only the strings from whatever is there, so a bad value never fails the whole settings
/// file.
/// </summary>
internal sealed class NeverOfferSaveConverter : JsonConverter<NeverOfferList>
{
    public override bool HandleNull => true;

    public override NeverOfferList Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return NeverOfferList.CreateEmpty();
        }

        List<string> targets = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                if (reader.GetString() is { Length: > 0 } target)
                {
                    targets.Add(target);
                }
            }
            else
            {
                reader.Skip();
            }
        }

        return new NeverOfferList(targets);
    }

    public override void Write(Utf8JsonWriter writer, NeverOfferList value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (string target in value)
        {
            writer.WriteStringValue(target);
        }

        writer.WriteEndArray();
    }
}

/// <summary>settings.json's <c>keys</c>: the changed commands, name → key; equal when they hold the same pairs.</summary>
public sealed class KeyList : Dictionary<string, string>, IEquatable<KeyList>
{
    public KeyList()
        : base(StringComparer.Ordinal)
    {
    }

    public KeyList(IEnumerable<KeyValuePair<string, string>> keys)
        : base(keys, StringComparer.Ordinal)
    {
    }

    public bool Equals(KeyList? other) =>
        other is not null && Count == other.Count &&
        this.All(entry => other.TryGetValue(entry.Key, out string? value) && string.Equals(value, entry.Value, StringComparison.Ordinal));

    public override bool Equals(object? obj) => obj is KeyList other && Equals(other);

    public override int GetHashCode()
    {
        int hash = 0;
        foreach ((string name, string key) in this)
        {
            hash ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(name), StringComparer.Ordinal.GetHashCode(key));
        }

        return hash;
    }
}

/// <summary>
/// Writes an object of strings; reads only the string pairs from whatever is there, so a bad value never fails the
/// whole settings file.
/// </summary>
internal sealed class KeyListConverter : JsonConverter<KeyList>
{
    public override bool HandleNull => true;

    public override KeyList Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var keys = new KeyList();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return keys;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string name = reader.GetString() ?? string.Empty;
            _ = reader.Read();
            if (reader.TokenType == JsonTokenType.String)
            {
                keys[name] = reader.GetString() ?? string.Empty;
            }
            else
            {
                reader.Skip();
            }
        }

        return keys;
    }

    public override void Write(Utf8JsonWriter writer, KeyList value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartObject();
        foreach ((string name, string key) in value.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WriteString(name, key);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// The "never offer" targets, equal by value, so an <see cref="AppSettings"/> read back from the file equals the one saved.
/// </summary>
public sealed class NeverOfferList : List<string>, IEquatable<NeverOfferList>
{
    public static NeverOfferList CreateEmpty() => new();

    public NeverOfferList()
    {
    }

    public NeverOfferList(IEnumerable<string> targets)
        : base(targets)
    {
    }

    public bool Equals(NeverOfferList? other) =>
        other is not null && Count == other.Count && this.SequenceEqual(other, StringComparer.Ordinal);

    public override bool Equals(object? obj) => obj is NeverOfferList other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (string target in this)
        {
            hash.Add(target, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }
}

/// <summary>Reconnect delays in seconds, equal by value so settings read back equal those saved.</summary>
public sealed class DelayList : List<int>, IEquatable<DelayList>
{
    public DelayList()
    {
    }

    public DelayList(IEnumerable<int> seconds)
        : base(seconds)
    {
    }

    public bool Equals(DelayList? other) => other is not null && Count == other.Count && this.SequenceEqual(other);

    public override bool Equals(object? obj) => obj is DelayList other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (int seconds in this)
        {
            hash.Add(seconds);
        }

        return hash.ToHashCode();
    }
}

/// <summary>For the tab font, which may be any family (PLAN.md 5).</summary>
public static class InstalledFonts
{
    private static readonly Lazy<IReadOnlyList<string>> Installed = new(() => Fonts.SystemFontFamilies
        .Select(family => family.Source)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray());

    public static IReadOnlyList<string> All => Installed.Value;
}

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
