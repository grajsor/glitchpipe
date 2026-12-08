using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>One tab as <c>tabs.json</c> records it: a saved session's name, or a typed target.</summary>
public sealed record LastTab(string Session, string Target, string Protocol)
{
    public static LastTab OfSession(string name) => new(name, string.Empty, "ssh");

    public static LastTab OfTarget(string target, bool rdp) => new(string.Empty, target, rdp ? "rdp" : "ssh");
}

/// <summary>
/// The window's tabs, left to right, in <c>tabs.json</c> beside settings.json
/// (PLAN.md 3.6). A file tab and a Duplicate's second shell are not recorded,
/// and each session or target appears once.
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

    public static string FilePath =>
        Path.Combine(Path.GetDirectoryName(AppSettings.FilePath) ?? AppContext.BaseDirectory, "tabs.json");

    /// <summary>The recorded tabs; a missing or unreadable file is no tabs.</summary>
    public static IReadOnlyList<LastTab> Read()
    {
        List<LastTab> tabs = [];
        try
        {
            if (!File.Exists(FilePath) || new FileInfo(FilePath).Length > 64 * 1024)
            {
                return tabs;
            }

            if (JsonSerializer.Deserialize<TabFile>(File.ReadAllText(FilePath), Options) is not { } file)
            {
                return tabs;
            }

            foreach (TabEntry entry in file.Tabs ?? [])
            {
                string? session = entry.Session?.Trim();
                string? target = entry.Target?.Trim();
                if (session is { Length: > 0 })
                {
                    Add(tabs, LastTab.OfSession(session));
                }
                else if (target is { Length: > 0 })
                {
                    Add(tabs, LastTab.OfTarget(target, string.Equals(entry.Protocol, "rdp", StringComparison.OrdinalIgnoreCase)));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }

        return tabs;
    }

    /// <summary>Writes the tabs, each session or target once; a write failure never breaks the app.</summary>
    public static void Write(IEnumerable<LastTab> tabs)
    {
        List<LastTab> unique = [];
        foreach (LastTab tab in tabs)
        {
            Add(unique, tab);
        }

        var file = new TabFile
        {
            Tabs = [.. unique.Select(tab => tab.Session.Length > 0
                ? new TabEntry { Session = tab.Session }
                : new TabEntry { Target = tab.Target, Protocol = tab.Protocol })],
        };
        try
        {
            SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(file, Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Add(List<LastTab> tabs, LastTab tab)
    {
        bool duplicate = tab.Session.Length > 0
            ? tabs.Any(existing => string.Equals(existing.Session, tab.Session, StringComparison.OrdinalIgnoreCase))
            : tabs.Any(existing => string.Equals(existing.Target, tab.Target, StringComparison.OrdinalIgnoreCase));
        if (!duplicate)
        {
            tabs.Add(tab);
        }
    }

    private sealed class TabFile
    {
        public int Version { get; init; } = 1;

        public List<TabEntry>? Tabs { get; init; }
    }

    private sealed class TabEntry
    {
        public string? Session { get; init; }

        public string? Target { get; init; }

        public string? Protocol { get; init; }
    }
}
