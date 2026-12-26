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
/// App-wide settings (PLAN.md 5) in <c>%APPDATA%\ssh\settings.json</c>;
/// <c>SSH_SETTINGS</c> replaces the path for tests.
/// </summary>
public sealed record AppSettings
{
    public const string DefaultFont = "Cascadia Mono";

    /// <summary>The tab font's default: Windows Terminal's tab font, installed on every Windows 10/11.</summary>
    public const string DefaultTabFont = "Segoe UI";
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
    /// <summary>The bell tone's pitch in hertz.</summary>
    public const int DefaultBellToneHertz = 800;
    public const int MinBellToneHertz = 200;
    public const int MaxBellToneHertz = 4000;

    /// <summary>The bell tone's length in milliseconds.</summary>
    public const int DefaultBellToneMilliseconds = 120;
    public const int MinBellToneMilliseconds = 20;
    public const int MaxBellToneMilliseconds = 1000;
    public const int MaxLogKeepDays = 3650;

    /// <summary>SecureCRT's: every printable ASCII character but letters, digits and <c>_</c>.</summary>
    public const string DefaultWordDelimiters = " !\"#$%&'()*+,-./:;<=>?@[\\]^`{|}~";
    public const int MaxWordDelimiters = 100;

    /// <summary>The local program's longest command line.</summary>
    public const int MaxLocalProgram = 1024;

    internal const int MaxFileBytes = 256 * 1024;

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
    /// A list nobody filled in: <c>commands</c>, <c>keys</c> or <c>renames</c> with nothing in it. An export
    /// leaves it out and an import does not take it, or it would clear the one here (PLAN.md 4.3).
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
    /// <paramref name="current"/> with a profile's settings of these <paramref name="names"/>: each replaces the
    /// one here, but the saved commands are merged by name (PLAN.md 4.3).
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
            resultJson["updateInterval"] = null; // from before it was a setting: UpdatesEvery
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
    /// <paramref name="now"/> with what the user changed in a form: the values of <paramref name="form"/> that are
    /// others than those it was <paramref name="filled"/> with. An import may have changed the rest meanwhile.
    /// </summary>
    internal static AppSettings WithForm(AppSettings now, AppSettings filled, AppSettings form)
    {
        JsonObject result = now.ToJsonObject();
        JsonObject was = filled.ToJsonObject();
        foreach ((string name, JsonNode? value) in form.ToJsonObject())
        {
            // One never chosen (updateInterval) is chosen by the first save.
            if (result[name] is null || !JsonNode.DeepEquals(was[name], value))
            {
                result[name] = value?.DeepClone();
            }
        }

        return result.Deserialize<AppSettings>(JsonOptions)!;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The interface's monospace family (DESIGNGUIDE 3, SCREENS.md 3).</summary>
    public string InterfaceFont { get; init; } = DefaultFont;

    /// <summary>The terminal font of every session that has none of its own.</summary>
    public string TerminalFont { get; init; } = DefaultFont;

    /// <summary>Points, as the terminal control takes them.</summary>
    public int TerminalFontSize { get; init; } = DefaultFontSize;

    /// <summary>Seconds between keepalives for sessions that say default; 0 is off.</summary>
    public int KeepAliveSeconds { get; init; } = DefaultKeepAlive;

    /// <summary>Compression for sessions that say default (PLAN.md 5: off).</summary>
    public bool Compression { get; init; }

    /// <summary>Retry a lost SSH connection on its own (PLAN.md 3.7); on by default.</summary>
    public bool ReconnectAutomatically { get; init; } = true;

    /// <summary>The retry delays in seconds, in order; the last repeats (PLAN.md 3.7).</summary>
    public DelayList ReconnectDelaysSeconds { get; init; } = new(ReconnectSchedule.DefaultDelays);

    /// <summary>Minutes before a lost connection gives up retrying; 0 is never (PLAN.md 3.7).</summary>
    public int ReconnectGiveUpMinutes { get; init; } = ReconnectSchedule.DefaultGiveUpMinutes;

    /// <summary>A program that wakes a host (PLAN.md 3.14); empty sends the packet on this network.</summary>
    public string WakeProgram { get; init; } = string.Empty;

    /// <summary>The command line the built-in local entry runs (PLAN.md 3.15); empty is the default shell.</summary>
    public string LocalProgram { get; init; } = string.Empty;

    /// <summary>A local tab's terminal font (PLAN.md 3.15); empty is <see cref="TerminalFont"/>.</summary>
    public string LocalFont { get; init; } = string.Empty;

    /// <summary>A local tab's font size in points (PLAN.md 3.15); 0 is <see cref="TerminalFontSize"/>.</summary>
    public int LocalFontSize { get; init; }

    /// <summary>The program a server file opens in with F4; empty is Windows' app for its type (PLAN.md 5, 7.1).</summary>
    public string Editor { get; init; } = string.Empty;

    /// <summary>The program a file opens in with F3 View; empty is the app’s own viewer.</summary>
    public string Viewer { get; init; } = string.Empty;

    /// <summary>History lines for terminals created after a change; open tabs keep theirs.</summary>
    public int ScrollbackLines { get; init; } = DefaultScrollbackLines;

    /// <summary>What ends a word for double-click and Shift+click (whitespace always does).</summary>
    public string WordDelimiters { get; init; } = DefaultWordDelimiters;

    /// <summary>Colour the words of the four highlight lines in terminal output; off by default (PLAN.md 6).</summary>
    public bool HighlightKeywords { get; init; }

    /// <summary>The red highlight line: words split by whitespace, or /regex/ (PLAN.md 6).</summary>
    public string HighlightRed { get; init; } = "error failed fatal";

    /// <summary>The yellow highlight line, as <see cref="HighlightRed"/>.</summary>
    public string HighlightYellow { get; init; } = "warning timeout";

    /// <summary>The green highlight line, as <see cref="HighlightRed"/>.</summary>
    public string HighlightGreen { get; init; } = string.Empty;

    /// <summary>The cyan highlight line, as <see cref="HighlightRed"/>.</summary>
    public string HighlightCyan { get; init; } = string.Empty;

    /// <summary>
    /// Pixels the pointer may move between a press and its release (or a
    /// double-click's two presses) and still count as a click, not a drag.
    /// </summary>
    public int ClickDriftPixels { get; init; } = DefaultClickDrift;

    /// <summary>A typed key or a paste jumps back to the bottom of the buffer.</summary>
    public bool ScrollToBottomOnInput { get; init; } = true;

    /// <summary>The master switch for agent forwarding; off by default.</summary>
    public bool AgentForwarding { get; init; }

    /// <summary>Ask before each signature the forwarded agent is asked for; off by default.</summary>
    public bool AskBeforeAgentSigns { get; init; }

    /// <summary>A plain right-click pastes; off means only Shift+right-click does.</summary>
    public bool RightClickPastes { get; init; } = true;

    /// <summary>
    /// Credential targets whose save offer was dismissed with Never. Read
    /// leniently: a missing, null or wrong-typed value is an empty list and
    /// the rest of the file still loads (PLAN.md 2.4).
    /// </summary>
    [JsonConverter(typeof(NeverOfferSaveConverter))]
    public NeverOfferList NeverOfferSave { get; init; } = NeverOfferList.CreateEmpty();

    /// <summary>A paste with a line break opens the paste box to edit it first.</summary>
    public bool EditMultiLinePaste { get; init; } = true;

    /// <summary>A program on the server may set the clipboard (OSC 52), as in Windows Terminal; on by default (PLAN.md 6).</summary>
    public bool ServerSetsClipboard { get; init; } = true;

    /// <summary>What a tab pill says: the saved session's name by default (<see cref="TabTitles"/>).</summary>
    [JsonConverter(typeof(TabTitleConverter))]
    public TabTitleMode TabTitle { get; init; } = TabTitleMode.Name;

    /// <summary>Where the session drawer opens: inside the keyboard tab group by default (PLAN.md 7).</summary>
    [JsonConverter(typeof(DrawerPlacementConverter))]
    public DrawerPlacement DrawerPlacement { get; init; } = DrawerPlacement.Group;

    /// <summary>
    /// The tab pills' title font: any installed family, not only monospace
    /// (SCREENS.md 3), so a narrow one fits more of each title.
    /// </summary>
    public string TabFont { get; init; } = DefaultTabFont;

    /// <summary>The tab font's width, where the family has it (Bahnschrift does).</summary>
    [JsonConverter(typeof(TabFontWidthConverter))]
    public TabFontWidth TabFontWidth { get; init; } = TabFontWidth.Normal;

    /// <summary>The terminal cursor's shape; a bad value reads as the default (PLAN.md 5).</summary>
    [JsonConverter(typeof(CursorShapeConverter))]
    public CursorShape CursorShape { get; init; } = CursorShape.Block;

    /// <summary>Whether the cursor blinks; reduced motion always means steady.</summary>
    public bool CursorBlink { get; init; } = true;

    /// <summary>The terminal's ANSI palette; a bad value reads as xterm (PLAN.md 5).</summary>
    [JsonConverter(typeof(ColorSchemeConverter))]
    public ColorScheme ColorScheme { get; init; } = ColorScheme.Xterm;

    /// <summary>The app's own colours (PLAN.md 5): dark or light, or as Windows' app mode is; high contrast wins over it.</summary>
    [JsonConverter(typeof(AppThemeConverter))]
    public AppTheme Theme { get; init; } = AppTheme.Dark;

    /// <summary>The app's own background shade (PLAN.md 5); the terminal's colours are <see cref="ColorScheme"/>.</summary>
    [JsonConverter(typeof(WindowColoursConverter))]
    public WindowColours WindowColours { get; init; } = WindowColours.BlueGrey;

    /// <summary>What a bell from the remote does; a bad value reads as flash (PLAN.md 5).</summary>
    [JsonConverter(typeof(BellConverter))]
    public Bell Bell { get; init; } = Bell.Flash;

    /// <summary>The bell tone's pitch in hertz.</summary>
    public int BellToneHertz { get; init; } = DefaultBellToneHertz;

    /// <summary>The bell tone's length in milliseconds.</summary>
    public int BellToneMilliseconds { get; init; } = DefaultBellToneMilliseconds;

    /// <summary>The session logs' folder; empty means <see cref="DefaultLogFolder"/> (PLAN.md 5).</summary>
    [JsonConverter(typeof(LogFolderConverter))]
    public string LogFolder { get; init; } = string.Empty;

    /// <summary>The app's saved commands, one <c>name = text</c> a line (PLAN.md 5); empty is none.</summary>
    public string Commands { get; init; } = string.Empty;

    /// <summary>What the rename window keeps under a name (PLAN.md 7.1).</summary>
    [JsonConverter(typeof(SavedRenamesConverter))]
    public SavedRenames Renames { get; init; } = [];

    /// <summary>Whether each log line starts with the time its first character arrived.</summary>
    public bool LogTimestamps { get; init; }

    /// <summary>Days after which old logs go to the Recycle Bin; 0 keeps them all (PLAN.md 5).</summary>
    public int LogKeepDays { get; init; }

    /// <summary>Where logs go when the setting is empty.</summary>
    public static string DefaultLogFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GlitchPipe logs");

    /// <summary>The folder a log is written in, with <c>~</c> and <c>%…%</c> filled in.</summary>
    [JsonIgnore]
    public string EffectiveLogFolder => Session.ExpandPath(LogFolder) is { Length: > 0 } folder ? folder : DefaultLogFolder;

    /// <summary>Reopen the tabs recorded in tabs.json at startup (PLAN.md 3.6); off by default.</summary>
    public bool ReopenTabs { get; init; }

    /// <summary>Check for a newer signed release when the app starts (PLAN.md Updates); on by default.</summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>How often to check while the app runs; null until it is chosen: <see cref="UpdatesEvery"/>.</summary>
    public CheckEvery? UpdateInterval { get; init; }

    /// <summary>
    /// The interval in use. A file from before it was a setting has only <see cref="CheckForUpdates"/>, and off
    /// meant no check at all.
    /// </summary>
    public CheckEvery UpdatesEvery() => UpdateInterval ?? (CheckForUpdates ? CheckEvery.Day : CheckEvery.Never);

    /// <summary>
    /// The commands whose key was changed on the Keyboard page, name → key
    /// (PLAN.md 5); empty means every default. A wrong-typed value reads as
    /// empty and the rest of the file still loads.
    /// </summary>
    [JsonConverter(typeof(KeyListConverter))]
    public KeyList Keys { get; init; } = new();

    /// <summary>Every command's key, from <see cref="Keys"/>; read once per <see cref="Keys"/>.</summary>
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
    /// Puts the in-memory settings back to the defaults without touching disk:
    /// a test's cleanup must not read — or write a .bad copy of — the user's
    /// real %APPDATA%\ssh\settings.json (vetting M-15). It also clears the
    /// unreadable-file flag a test may leave, so a later Save is not refused,
    /// and does so under the write lock Save and Update take.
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

    public static string FilePath =>
        Environment.GetEnvironmentVariable("SSH_SETTINGS") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "settings.json");

    /// <summary>The connect screen's recent-target list (PLAN.md 3.1); <c>SSH_RECENT</c> replaces the path for tests.</summary>
    public static string RecentPath =>
        Environment.GetEnvironmentVariable("SSH_RECENT") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "recent.json");

    /// <summary>
    /// What the last <see cref="Load"/> could not read, as the start's notice
    /// says it; null when the file was read whole (or there is none).
    /// </summary>
    public static string? LoadNotice { get; private set; }

    /// <summary>Where a file that was not read whole is kept, beside it.</summary>
    public static string BadFilePath => FilePath + ".bad";

    /// <summary>
    /// Reads settings.json. A value that cannot be read or breaks its rule
    /// becomes its default and the rest of the file stays; a file that is not
    /// JSON at all means the defaults. Either way <see cref="LoadNotice"/>
    /// says what was not read, and the file is copied to
    /// <see cref="BadFilePath"/> before any save can replace it (PLAN.md 5).
    /// </summary>
    public static AppSettings Load()
    {
        LoadNotice = null;
        _readFailed = false;
        var settings = new AppSettings();
        var notRead = new List<string>();
        bool unreadable = false;
        int attempts = 0;
        while (true)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    AppSettings? read = new FileInfo(FilePath).Length <= MaxFileBytes
                        ? Read(File.ReadAllText(FilePath), notRead)
                        : null;
                    unreadable = read is null;
                    settings = read ?? settings;
                }

                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another program may hold the file at logon: try for a moment
                // before falling back to the defaults, and remember not to
                // write over the file that could not be read (vetting J-8).
                if (++attempts >= 20)
                {
                    unreadable = true;
                    _readFailed = File.Exists(FilePath);
                    break;
                }

                Thread.Sleep(50);
            }
            catch (Exception)
            {
                // Whatever else is in the file: nothing in it is worth not starting for.
                unreadable = true;
                break;
            }
        }

        if (unreadable || notRead.Count > 0)
        {
            bool kept = KeepBadFile();
            _readFailed |= !kept && File.Exists(FilePath); // the only copy of what was not read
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

    /// <summary>True when this run fell back to defaults on a file that could not be opened, or not be kept as <see cref="BadFilePath"/>.</summary>
    private static bool _readFailed;

    /// <summary>The names the most recent <see cref="Load"/> could not read, as the file held them then.</summary>
    private static List<string> _lastNotRead = [];

    /// <summary>The file's settings with every bad value at its default and named in <paramref name="notRead"/>; null when it is not a settings object at all.</summary>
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

    /// <summary>A file with a value of the wrong kind: each property is tried alone, and the ones that cannot be read are left out.</summary>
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
            // Not JSON, a name given twice (JsonObject refuses it) or a name with
            // half a character: not a settings object to read value by value.
            return null;
        }
    }

    /// <summary>Each value that breaks its rule (<see cref="TryValidate"/>) at its default, named by its settings.json name.</summary>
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
            // Above the cap is the cap, as before: nothing to say.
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
        // An unknown command or an unreadable key drops that one entry, not every
        // changed key (review F083); the rest is settled rule by rule.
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

        // Every rule above is TryValidate's own; a rule added there and not
        // here still never lets a bad value through.
        if (!TryValidate(read, out string error))
        {
            notRead.Add(error);
            return defaults;
        }

        return read;
    }

    /// <summary>Copies the file aside before a save can replace it; false when it could not.</summary>
    private static bool KeepBadFile()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return false;
            }

            // The copy takes a read-only or hidden mark along, and with it no later one could replace it.
            if (File.Exists(BadFilePath))
            {
                File.SetAttributes(BadFilePath, FileAttributes.Normal);
            }

            File.Copy(FilePath, BadFilePath, overwrite: true);
            File.SetAttributes(BadFilePath, FileAttributes.Normal);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>One settings write at a time, its read of <see cref="Current"/> included (vetting R126-4).</summary>
    private static readonly object WriteGate = new();

    /// <summary>Writes the settings; false when this run's file could not be read, so nothing was written.</summary>
    public static bool Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (WriteGate)
        {
            if (_readFailed && File.Exists(FilePath))
            {
                // Writing the defaults over the file that could not be read would
                // lose it, with no copy if the copy failed too (vetting J-8). The
                // new settings still apply in memory until the app closes (T67-2).
                Current = settings;
                return false;
            }

            SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
            Current = settings;
            return true;
        }
    }

    /// <summary>
    /// Changes <see cref="Current"/> and writes it as one locked step, so two
    /// writers from any thread never drop each other's change (vetting R126-4).
    /// Only the settings this save changed go into the file as it is on disk
    /// (<see cref="TextOver"/>), so another build's values survive. The result
    /// is <see cref="Save"/>'s.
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
                // The file could not be opened at start: it is kept and the new
                // values apply in memory, as Save does (vetting J-8).
                Current = saved;
                return false;
            }

            using (SafeFile.Lock(FilePath))
            {
                SafeFile.WriteAllText(FilePath, TextOver(before, saved));
            }

            _lastNotRead = [];
            Current = saved;
            return true;
        }
    }

    /// <summary>
    /// The JSON a save writes: the file on disk with only the settings this
    /// save changed replaced. Unknown names stay, a setting missing from the
    /// file is added, and a value that was unreadable at <see cref="Load"/> and
    /// still is gets the value in use. A file that is not a settings object, or
    /// that gives a name twice, is written whole.
    /// </summary>
    private static string TextOver(AppSettings before, AppSettings after)
    {
        JsonObject whole = after.ToJsonObject();
        var notRead = new List<string>();
        if (ReadFileText() is { } text && Read(text, notRead) is not null && notRead.All(whole.ContainsKey))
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
            catch (ArgumentException)
            {
                // A name given twice: JsonObject refuses it at the first look-up.
            }
            catch (InvalidOperationException)
            {
                // Half a character in a value that stays as it is (a setting this
                // build does not know): it cannot be written again, so the file is
                // kept aside before it is written whole.
                if (!KeepBadFile())
                {
                    throw new IOException($"{Path.GetFileName(FilePath)} could not be kept as {Path.GetFileName(BadFilePath)}");
                }
            }
        }

        return whole.ToJsonString(JsonOptions);
    }

    /// <summary>The file's text with <see cref="Load"/>'s patience; null when there is none or it is too large.</summary>
    private static string? ReadFileText()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return File.Exists(FilePath) && new FileInfo(FilePath).Length <= MaxFileBytes ? File.ReadAllText(FilePath) : null;
            }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>True when this Credential Manager target's save offer is marked never (case-insensitive).</summary>
    public bool NeverOffers(string target) =>
        NeverOfferSave.Any(item => string.Equals(item, target, StringComparison.OrdinalIgnoreCase));

    /// <summary>This settings copy with <paramref name="target"/> added once or removed, ignoring case.</summary>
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

    /// <summary>What is wrong with <paramref name="keys"/>: a name or key that does not read, or a broken rule.</summary>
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

    /// <summary>True when the delays list is outside the retry field's rule (PLAN.md 3.7).</summary>
    private static bool BadReconnectDelays(DelayList delays) =>
        delays.Count is < 1 or > ReconnectSchedule.MaxDelays ||
        delays.Any(seconds => seconds is < 1 or > ReconnectSchedule.MaxDelaySeconds);

    /// <summary>A highlight line's validation message, or null when it is fine.</summary>
    private static string? HighlightProblem(string colour, string? line)
    {
        if (line is null)
        {
            return $"highlight {colour}: line is missing";
        }

        return KeywordHighlight.InvalidRegex(line) is { } problem ? $"highlight {colour}: {problem}" : null;
    }

    /// <summary>True when the local program is too long or holds a control character.</summary>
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

        // What Repaired would reset at the next start is refused now, not saved (review F028).
        if (settings.Commands is { } commands && !SavedCommands.TryParse(commands, out _, out string commandsError))
        {
            error = commandsError.StartsWith("commands", StringComparison.Ordinal) ? commandsError : "commands: " + commandsError;
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Null for no folder and for one a Windows path can take, with <c>~</c>
    /// and <c>%…%</c> filled in: a drive prefix (<c>X:\</c> or <c>X:/</c>) or
    /// UNC prefix (<c>\\</c>), then no <c>&lt; &gt; " | ? * :</c> and no control
    /// character. Else what is wrong: without the prefix the logs would go
    /// below whatever folder the app was started in.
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

    /// <summary>Puts the theme and shade into the palette the theme's brushes bind to. UI thread only.</summary>
    public void ApplyTheme()
    {
        if (Application.Current is not null)
        {
            Palette.Current.Apply(Palette.Resolve(Theme, WindowsLook.Read()), WindowColours);
        }
    }
}

/// <summary>
/// Reads any JSON value as the log folder string: a wrong type reads as the
/// default and the rest of the file still loads.
/// </summary>
/// <summary>
/// A choice setting read as the others are: an unknown word is the default,
/// with no notice (PLAN.md 5, review F086). Written camelCase, as before.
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
/// <see cref="AppSettings.NeverOfferSave"/> writes a string array and reads
/// only the strings from whatever is there: a number, null, an object or a
/// mixed array becomes an empty or partial list instead of failing the whole
/// settings file (the rest still loads).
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

/// <summary>
/// The "never offer" targets, with value equality so an <see cref="AppSettings"/>
/// round trip through the file compares equal to the settings that were saved.
/// </summary>
/// <summary>settings.json's <c>keys</c>: changed commands, name → key; equal when they hold the same pairs.</summary>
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
/// <see cref="AppSettings.Keys"/> writes an object of strings and reads only the
/// string pairs from whatever is there: a number, null or an array becomes no
/// change instead of failing the whole settings file.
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

/// <summary>
/// The auto-reconnect delays, in seconds, with value equality so an
/// <see cref="AppSettings"/> round trip through the file compares equal to the
/// settings that were saved (an <c>int[]</c> would compare by reference).
/// </summary>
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
