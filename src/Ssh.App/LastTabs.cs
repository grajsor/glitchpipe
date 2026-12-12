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

    /// <summary>An unsaved local tab's start folder; written only when not empty (PLAN.md 3.15).</summary>
    public string StartIn { get; init; } = string.Empty;

    public static LastTab OfSession(string name) => new(name, string.Empty, "ssh");

    public static LastTab OfTarget(string target, bool rdp) => new(string.Empty, target, rdp ? "rdp" : "ssh");

    /// <summary>An unsaved local tab: its command line (may be empty) and start folder.</summary>
    public static LastTab OfLocal(string commandLine, string startIn) =>
        new(string.Empty, commandLine, "local") { StartIn = startIn };

    /// <summary>
    /// An entry that names nothing: it keeps its place so the layout's indexes
    /// still name the tabs they were written for (vetting C-4).
    /// </summary>
    public static LastTab Missing { get; } = new(string.Empty, string.Empty, string.Empty);
}

/// <summary>
/// <c>tabs.json</c>: every terminal tab in reading order, the layout and the
/// tab that had the keyboard (PLAN.md 3.6). Version 1 had tabs only, and reads
/// as one strip.
/// </summary>
public sealed record LastTabsFile(IReadOnlyList<LastTab> Tabs, LayoutRecord? Layout, int? Keyboard)
{
    public static LastTabsFile Empty { get; } = new([], null, null);
}

/// <summary>
/// The window's tabs, in reading order, in <c>tabs.json</c> beside
/// settings.json (PLAN.md 3.6): every terminal tab, the same session more than
/// once and a Duplicate included, with the layout and the keyboard's tab. A
/// file tab is not recorded.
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
    private static LastTabsFile? _pending;
    private static Task? _writer;

    public static string FilePath =>
        Path.Combine(Path.GetDirectoryName(AppSettings.FilePath) ?? AppContext.BaseDirectory, "tabs.json");

    /// <summary>The recorded tabs, layout and keyboard tab; a missing or unreadable file is nothing.</summary>
    public static LastTabsFile Read()
    {
        try
        {
            if (!File.Exists(FilePath) || new FileInfo(FilePath).Length > 64 * 1024)
            {
                return LastTabsFile.Empty;
            }

            if (JsonSerializer.Deserialize<TabFile>(File.ReadAllText(FilePath), Options) is not { } file)
            {
                return LastTabsFile.Empty;
            }

            // Version 1 had no layout: one strip, the last tab in front.
            return file.Version >= 2
                ? FromEntries(file.Tabs, file.Layout, file.Keyboard)
                : FromEntries(file.Tabs, null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return LastTabsFile.Empty;
        }
    }

    /// <summary>The entries as a record, dropping ones with no session or target (shared with layouts.json).</summary>
    internal static LastTabsFile FromEntries(IReadOnlyList<TabEntry>? entries, LayoutRecord? layout, int? keyboard)
    {
        List<LastTab> tabs = [];
        foreach (TabEntry entry in entries ?? [])
        {
            string? session = entry.Session?.Trim();
            string? target = entry.Target?.Trim();
            if (session is { Length: > 0 })
            {
                tabs.Add(LastTab.OfSession(session) with { Duplicate = entry.Duplicate == true });
            }
            else if (string.Equals(entry.Protocol, "local", StringComparison.OrdinalIgnoreCase))
            {
                tabs.Add(LastTab.OfLocal(target ?? string.Empty, entry.StartIn ?? string.Empty)
                    with { Duplicate = entry.Duplicate == true });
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
                    Target = tab.Target,
                    Protocol = tab.Protocol,
                    StartIn = tab.StartIn.Length > 0 ? tab.StartIn : null,
                    Duplicate = tab.Duplicate ? true : null,
                }),
        ];
    }

    /// <summary>Writes the tabs, the layout and the keyboard tab; a write failure never breaks the app.</summary>
    public static void Write(LastTabsFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var written = new TabFile
        {
            Version = 2,
            Layout = file.Layout,
            Keyboard = file.Keyboard,
            Tabs = ToEntries(file.Tabs),
        };
        try
        {
            SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(written, Options));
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
    public static void WriteLater(LastTabsFile file)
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
        LastTabsFile? pending;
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
            LastTabsFile? next;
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

    internal sealed class TabFile
    {
        public int Version { get; init; } = 2;

        public List<TabEntry>? Tabs { get; init; }

        public LayoutRecord? Layout { get; init; }

        public int? Keyboard { get; init; }
    }

    internal sealed class TabEntry
    {
        public string? Session { get; init; }

        public string? Target { get; init; }

        public string? Protocol { get; init; }

        public string? StartIn { get; init; }

        public bool? Duplicate { get; init; }
    }
}
