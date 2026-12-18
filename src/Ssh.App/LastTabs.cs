using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>One tab as <c>tabs.json</c> records it: a saved session's name, or a typed target.</summary>
public sealed record LastTab(string Session, string Target, string Protocol)
{
    /// <summary>
    /// A Duplicate's second shell (PLAN.md 3.6): it reopens on the nearest
    /// earlier tab of the same session, sharing its connection. Written only
    /// when true, so an old or plain entry stays short.
    /// </summary>
    public bool Duplicate { get; init; }

    public static LastTab OfSession(string name) => new(name, string.Empty, "ssh");

    public static LastTab OfTarget(string target, bool rdp) => new(string.Empty, target, rdp ? "rdp" : "ssh");

    /// <summary>The built-in local tab (PLAN.md 3.15): its program comes from settings, so it records nothing else.</summary>
    public static LastTab OfLocal() => new(string.Empty, string.Empty, "local");

    /// <summary>
    /// An entry that names nothing: it keeps its place so the layout's indexes
    /// still name the tabs they were written for (vetting C-4).
    /// </summary>
    public static LastTab Missing { get; } = new(string.Empty, string.Empty, string.Empty);
}

/// <summary>
/// One window's tabs in <c>tabs.json</c>: every terminal tab in reading order,
/// its layout and the tab that had the keyboard (PLAN.md 3.6).
/// </summary>
public sealed record LastTabsFile(IReadOnlyList<LastTab> Tabs, LayoutRecord? Layout, int? Keyboard)
{
    public static LastTabsFile Empty { get; } = new([], null, null);
}

/// <summary>One recorded window (PLAN.md 7.2): its tabs and its own placement, when it has one.</summary>
public sealed record LastWindow(LastTabsFile Tabs, WindowPlacement? Placement);

/// <summary>
/// <c>tabs.json</c> version 3 (PLAN.md 3.6, 7.2): every window in open order,
/// with its placement and last-active index. The top-level tabs/layout/keyboard
/// are the first window's copy for older builds.
/// </summary>
public sealed record LastWindowsFile(IReadOnlyList<LastWindow> Windows, int Active)
{
    public static LastWindowsFile Empty { get; } = new([], 0);
}

/// <summary>
/// The windows, their tabs, layout and keyboard tab in <c>tabs.json</c> beside
/// settings.json (PLAN.md 3.6, 7.2). A file tab is not recorded.
/// </summary>
public static class LastTabs
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly object PendingLock = new();
    private static LastWindowsFile? _pending;
    private static Task? _writer;

    public static string FilePath =>
        Path.Combine(Path.GetDirectoryName(AppSettings.FilePath) ?? AppContext.BaseDirectory, "tabs.json");

    /// <summary>The recorded windows; a missing or unreadable file is nothing.</summary>
    public static LastWindowsFile ReadAll()
    {
        try
        {
            if (!File.Exists(FilePath) || new FileInfo(FilePath).Length > 64 * 1024)
            {
                return LastWindowsFile.Empty;
            }

            return Parse(File.ReadAllText(FilePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return LastWindowsFile.Empty;
        }
    }

    /// <summary>The entries as a record, dropping ones with no session or target (shared with layouts.json).</summary>
    internal static LastTabsFile FromEntries(IReadOnlyList<TabEntry>? entries, LayoutRecord? layout, int? keyboard)
    {
        List<LastTab> tabs = [];
        foreach (TabEntry? entry in entries ?? [])
        {
            if (entry is null)
            {
                tabs.Add(LastTab.Missing);
                continue;
            }

            string? session = entry.Session?.Trim();
            string? target = entry.Target?.Trim();
            if (session is { Length: > 0 })
            {
                tabs.Add(LastTab.OfSession(session) with { Duplicate = entry.Duplicate == true });
            }
            else if (string.Equals(entry.Protocol, "local", StringComparison.OrdinalIgnoreCase))
            {
                // An older entry may carry a command line; the program now comes from settings.
                tabs.Add(LastTab.OfLocal() with { Duplicate = entry.Duplicate == true });
            }
            else if (target is { Length: > 0 })
            {
                tabs.Add(LastTab.OfTarget(target, string.Equals(entry.Protocol, "rdp", StringComparison.OrdinalIgnoreCase))
                    with { Duplicate = entry.Duplicate == true });
            }
            else
            {
                // Its place is kept: dropping it would shift every later index
                // the layout names (vetting C-4).
                tabs.Add(LastTab.Missing);
            }
        }

        return new LastTabsFile(tabs, layout, keyboard);
    }

    /// <summary>The record's tabs as entries, each session or target once (shared with layouts.json).</summary>
    internal static List<TabEntry> ToEntries(IReadOnlyList<LastTab> tabs)
    {
        return
        [
            .. tabs.Select(tab => tab.Session.Length > 0
                ? new TabEntry { Session = tab.Session, Duplicate = tab.Duplicate ? true : null }
                : new TabEntry
                {
                    // A local tab is { "protocol": "local" } only.
                    Target = tab.Protocol == "local" && tab.Target.Length == 0 ? null : tab.Target,
                    Protocol = tab.Protocol,
                    Duplicate = tab.Duplicate ? true : null,
                }),
        ];
    }

    /// <summary>The JSON text: version 3, every window, the first window copied to the version 2 fields.</summary>
    internal static string Serialize(LastWindowsFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        LastTabsFile first = file.Windows.Count > 0 ? file.Windows[0].Tabs : LastTabsFile.Empty;
        var written = new WindowsFile
        {
            Version = 3,
            Tabs = ToEntries(first.Tabs),
            Layout = first.Layout,
            Keyboard = first.Keyboard,
            Windows =
            [
                .. file.Windows.Select(window => new WindowFile
                {
                    Left = window.Placement?.Left,
                    Top = window.Placement?.Top,
                    Width = window.Placement?.Width,
                    Height = window.Placement?.Height,
                    Maximized = window.Placement?.Maximized,
                    Tabs = ToEntries(window.Tabs.Tabs),
                    Layout = window.Tabs.Layout,
                    Keyboard = window.Tabs.Keyboard,
                }),
            ],
            Active = file.Active,
        };
        return JsonSerializer.Serialize(written, Options);
    }

    /// <summary>The file's windows; bad JSON and missing files are nothing (PLAN.md 7.2).</summary>
    internal static LastWindowsFile Parse(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<WindowsFile>(json, Options) is not { } file)
            {
                return LastWindowsFile.Empty;
            }

            if (file.Version >= 3 && file.Windows is { Count: > 0 })
            {
                List<LastWindow> windows = [];
                foreach (WindowFile? window in file.Windows)
                {
                    // A null window is skipped, not a start that ends the app (review F075).
                    if (window is null)
                    {
                        continue;
                    }

                    LastTabsFile tabs = FromEntries(window.Tabs, window.Layout, window.Keyboard);
                    WindowPlacement? placement = window.Left is double left &&
                        window.Top is double top &&
                        window.Width is double width &&
                        window.Height is double height &&
                        width > 0 &&
                        height > 0
                        ? new WindowPlacement(left, top, width, height, window.Maximized ?? false)
                        : null;
                    windows.Add(new LastWindow(tabs, placement));
                }

                if (windows.Count == 0)
                {
                    return LastWindowsFile.Empty;
                }

                int active = file.Active >= 0 && file.Active < windows.Count ? file.Active : 0;
                return new LastWindowsFile(windows, active);
            }

            // Version 1 had no layout: one strip, the last tab in front.
            LastTabsFile old = file.Version >= 2
                ? FromEntries(file.Tabs, file.Layout, file.Keyboard)
                : FromEntries(file.Tabs, null, null);
            return new LastWindowsFile([new LastWindow(old, null)], 0);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return LastWindowsFile.Empty;
        }
    }

    /// <summary>Writes every window's record; a write failure never breaks the app.</summary>
    public static void Write(LastWindowsFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        try
        {
            SafeFile.WriteAllText(FilePath, Serialize(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Writes the tabs on a background task, latest list wins: a list replaced
    /// before its write began is never written. The UI thread does not wait
    /// (about 15 ms per tab change, 2026-12-10); exit and a crash flush with
    /// <see cref="Flush"/>.
    /// </summary>
    public static void WriteLater(LastWindowsFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        lock (PendingLock)
        {
            _pending = file;
            _writer ??= Task.Run(WritePending);
        }
    }

    /// <summary>
    /// Waits for the writer, then writes any list still pending, on the calling
    /// thread: the window's close and a crash must not lose the last tabs.
    /// </summary>
    public static void Flush()
    {
        // The newest list is taken first, so the running write (an older list)
        // finishes before it and the newest is always written last.
        Task? writer;
        LastWindowsFile? pending;
        lock (PendingLock)
        {
            writer = _writer;
            pending = _pending;
            _pending = null;
        }

        if (writer is not null)
        {
            try
            {
                writer.Wait();
            }
            catch (AggregateException)
            {
                // A failed write never breaks the app; the newest list is written below.
            }
        }

        if (pending is not null)
        {
            Write(pending);
        }
    }

    private static void WritePending()
    {
        while (true)
        {
            LastWindowsFile? next;
            lock (PendingLock)
            {
                next = _pending;
                _pending = null;
                if (next is null)
                {
                    _writer = null;
                    return;
                }
            }

            Write(next);
        }
    }

    internal sealed class WindowsFile
    {
        public int Version { get; init; } = 3;

        public List<TabEntry>? Tabs { get; init; }

        public LayoutRecord? Layout { get; init; }

        public int? Keyboard { get; init; }

        public List<WindowFile>? Windows { get; init; }

        public int Active { get; init; }
    }

    internal sealed class WindowFile
    {
        public double? Left { get; init; }

        public double? Top { get; init; }

        public double? Width { get; init; }

        public double? Height { get; init; }

        public bool? Maximized { get; init; }

        public List<TabEntry>? Tabs { get; init; }

        public LayoutRecord? Layout { get; init; }

        public int? Keyboard { get; init; }
    }

    internal sealed class TabEntry
    {
        public string? Session { get; init; }

        public string? Target { get; init; }

        public string? Protocol { get; init; }

        public bool? Duplicate { get; init; }
    }
}
