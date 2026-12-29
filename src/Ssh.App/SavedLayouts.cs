using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>A layout's name and what the restore reads, as <c>layouts.json</c> keeps it.</summary>
public sealed record SavedLayout(string Name, LastTabsFile Tabs)
{
    /// <summary>Every window; null for a layout from before layouts had them. Tabs is then the only window's.</summary>
    public LastWindowsFile? Windows { get; init; }

    /// <summary>The tabs of every window, in reading order.</summary>
    public IEnumerable<LastTab> AllTabs =>
        Windows is { } windows ? windows.Windows.SelectMany(window => window.Tabs.Tabs) : Tabs.Tabs;

    /// <summary>Tabs is the first window's copy, for older versions.</summary>
    public static SavedLayout OfWindows(string name, LastWindowsFile windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        LastTabsFile first = windows.Windows.Count > 0 ? windows.Windows[0].Tabs : LastTabsFile.Empty;
        return new SavedLayout(name, first) { Windows = windows };
    }

    /// <summary>As a profile holds it: places are about this PC's screens (PLAN.md 4.4).</summary>
    public SavedLayout WithoutPlaces() =>
        Windows is { } windows
            ? this with
            {
                Windows = windows with
                {
                    Windows = [.. windows.Windows.Select(window => window with { Placement = null })],
                },
            }
            : this;

    /// <summary>Every tab's session and jump host, in every window, by its new name.</summary>
    public SavedLayout WithNames(Func<string, string> follow)
    {
        ArgumentNullException.ThrowIfNull(follow);
        return Windows is { } windows
            ? this with
            {
                Tabs = Followed(Tabs),
                Windows = windows with
                {
                    Windows = [.. windows.Windows.Select(window => window with { Tabs = Followed(window.Tabs) })],
                },
            }
            : this with { Tabs = Followed(Tabs) };

        LastTabsFile Followed(LastTabsFile tabs) => tabs with
        {
            Tabs = [.. tabs.Tabs.Select(tab => tab with
            {
                Session = follow(tab.Session),
                Jump = follow(tab.Jump),
            })],
        };
    }

    /// <summary>The windows as the restore takes them, or null (PLAN.md 4.5).</summary>
    public LastWindowsFile? ToOpen()
    {
        if (Windows is not { } windows)
        {
            return null;
        }

        List<LastWindow> opened = [];
        foreach (LastWindow window in windows.Windows)
        {
            List<LastTab> tabs = [];
            foreach (LastTab tab in window.Tabs.Tabs)
            {
                bool orphan = tab.Duplicate && tab.Session.Length > 0 &&
                    !windows.Windows.Any(other => other.Tabs.Tabs.Any(original => !original.Duplicate && original.NamesSame(tab)));
                tabs.Add(orphan ? LastTab.Missing : tab);
            }

            opened.Add(window with { Tabs = window.Tabs with { Tabs = tabs } });
        }

        return windows with { Windows = opened };
    }
}

/// <summary>What a profile import adds, replaces and skips, and whether the file would be too large.</summary>
public sealed record LayoutImportPlan(IReadOnlyList<string> Added, IReadOnlyList<string> Replaced, IReadOnlyList<string> Skipped, bool TooLarge);

/// <summary>
/// <c>layouts.json</c> beside settings.json; each layout copies <c>tabs.json</c>'s shape. A missing, unreadable or too
/// large file reads as empty. A bad one is kept as <c>layouts.json.bad</c> before a save replaces it.
/// </summary>
public sealed class SavedLayouts
{
    /// <summary>The longest name, after trimming.</summary>
    public const int MaxName = 40;

    public const int MaxLayouts = 50;

    public const string NameRule = "a layout name is 1 to 40 characters, no control characters";

    public const string FullMessage = "at most 50 layouts: delete one first";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly AppFile _file;

    /// <summary>Null: <c>layouts.json</c> beside <c>settings.json</c>.</summary>
    public SavedLayouts(string? path = null)
    {
        _file = path is null ? AppFile.Layouts : AppFile.Layouts.At(path);
    }

    /// <summary>By name, ignoring case; empty for a bad file. For lists on screen, so never waits.</summary>
    public IReadOnlyList<SavedLayout> Read() => TryRead(TimeSpan.Zero) ?? [];

    /// <summary>Ignores case.</summary>
    public bool Contains(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return TryRead()?.Any(layout => Same(layout.Name, name)) == true;
    }

    /// <summary>The lowest free <c>layout &lt;n&gt;</c>. Only a proposal, so never waits.</summary>
    public string NextName()
    {
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);
        foreach (SavedLayout layout in Read())
        {
            taken.Add(layout.Name);
        }

        for (int n = 1; ; n++)
        {
            string name = $"layout {n}";
            if (!taken.Contains(name))
            {
                return name;
            }
        }
    }

    /// <summary>What is wrong with a name, or null; the name is trimmed first.</summary>
    public static string? NameError(string name)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxName || trimmed.Any(char.IsControl))
        {
            return NameRule;
        }

        return null;
    }

    /// <summary>
    /// Replaces a layout of the same name, ignoring case; a failed write throws. False, writing nothing, when one
    /// exists and <paramref name="replace"/> is false, as a held file may have prevented asking.
    /// </summary>
    public bool Save(SavedLayout layout, bool replace = true)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (NameError(layout.Name) is { } error)
        {
            throw new ArgumentException(error);
        }

        // Read and write in one step against other windows.
        using IDisposable held = _file.Lock();
        List<SavedLayout> layouts = Load() ?? KeepBadFileAside();
        string name = layout.Name.Trim();
        int existing = layouts.FindIndex(saved => Same(saved.Name, name));
        if (existing >= 0)
        {
            if (!replace)
            {
                return false;
            }

            layouts[existing] = layout with { Name = name };
        }
        else
        {
            if (layouts.Count >= MaxLayouts)
            {
                throw new InvalidOperationException(FullMessage);
            }

            layouts.Add(layout with { Name = name });
        }

        Write(layouts);
        return true;
    }

    /// <summary>Refuses another layout's name.</summary>
    public void Rename(string from, string to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (NameError(to) is { } error)
        {
            throw new ArgumentException(error);
        }

        using IDisposable held = _file.Lock();
        List<SavedLayout> layouts = Load() ?? KeepBadFileAside();
        int existing = layouts.FindIndex(saved => Same(saved.Name, from));
        if (existing < 0)
        {
            return;
        }

        string name = to.Trim();
        if (layouts.Any(saved => !Same(saved.Name, from) && Same(saved.Name, name)))
        {
            throw new ArgumentException($"a layout named {name} exists");
        }

        layouts[existing] = layouts[existing] with { Name = name };
        Write(layouts);
    }

    /// <summary>
    /// Follows a saved session's rename in every tab's session and jump host, ignoring case. Writes only changes; a bad
    /// file is left, with no bad copy.
    /// </summary>
    public void SessionRenamed(string from, string to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        from = from.Trim();
        to = to.Trim();
        if (from.Length == 0 || to.Length == 0)
        {
            return;
        }

        using IDisposable held = _file.Lock();
        List<SavedLayout>? layouts = Load();
        if (layouts is null)
        {
            return;
        }

        bool changed = false;
        List<SavedLayout> updated = [];
        foreach (SavedLayout layout in layouts)
        {
            SavedLayout followed = layout.WithNames(Follow);
            bool layoutChanged = !string.Equals(ToText([layout]), ToText([followed]), StringComparison.Ordinal);
            changed |= layoutChanged;
            updated.Add(layoutChanged ? followed : layout);
        }

        if (changed)
        {
            Write(updated);
        }

        string Follow(string name) => string.Equals(name, from, StringComparison.OrdinalIgnoreCase) ? to : name;
    }

    /// <summary>Ignores case.</summary>
    public void Delete(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        using IDisposable held = _file.Lock();
        List<SavedLayout> layouts = Load() ?? [];
        int count = layouts.RemoveAll(saved => Same(saved.Name, name));
        if (count > 0)
        {
            Write(layouts);
        }
    }

    private static bool Same(string one, string other) => string.Equals(one.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static string ToText(IReadOnlyList<SavedLayout> layouts)
    {
        ArgumentNullException.ThrowIfNull(layouts);
        var file = new LayoutFile
        {
            Layouts =
            [
                .. layouts.Select(layout => new LayoutEntry
                {
                    Name = layout.Name,
                    Tabs = LastTabs.ToEntries(layout.Tabs.Tabs),
                    Layout = layout.Tabs.Layout,
                    Keyboard = layout.Tabs.Keyboard,
                    Windows = layout.Windows is { } windows ? LastTabs.ToWindowEntries(windows.Windows) : null,
                    Active = layout.Windows?.Active,
                }),
            ],
        };
        return JsonSerializer.Serialize(file, Options);
    }

    internal static List<SavedLayout>? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            if (JsonSerializer.Deserialize<LayoutFile>(text, Options) is not { } file)
            {
                return [];
            }

            List<SavedLayout> layouts = [];
            foreach (LayoutEntry? entry in file.Layouts ?? [])
            {
                string name = entry?.Name?.Trim() ?? string.Empty;
                if (entry is null || name.Length == 0)
                {
                    continue;
                }

                SavedLayout layout = new(name, LastTabs.FromEntries(entry.Tabs, entry.Layout, entry.Keyboard));
                List<LastWindow> windows = LastTabs.FromWindowEntries(entry.Windows ?? []);
                if (windows.Count > 0)
                {
                    int active = entry.Active is int index && index >= 0 && index < windows.Count ? index : 0;
                    layout = layout with { Windows = new LastWindowsFile(windows, active) };
                }

                layouts.Add(layout);
            }

            return layouts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The saved layouts in name order, or null when the file is held, too big or not layouts.</summary>
    internal List<SavedLayout>? TryRead(TimeSpan? wait = null)
    {
        try
        {
            return Load(wait);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public LayoutImportPlan PlanImport(IReadOnlyList<SavedLayout> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        return Plan(incoming, TryRead() ?? [], out _);
    }

    public LayoutImportPlan Import(IReadOnlyList<SavedLayout> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        using IDisposable held = _file.Lock();
        List<SavedLayout>? existing = Load();
        bool unreadable = existing is null;
        LayoutImportPlan plan = Plan(incoming, existing ?? [], out List<SavedLayout> merged);
        if (plan.TooLarge)
        {
            throw new InvalidOperationException("the layouts would be larger than layouts.json can be");
        }

        if (unreadable)
        {
            _ = KeepBadFileAside();
        }

        Write(merged);
        return plan;
    }

    private LayoutImportPlan Plan(IReadOnlyList<SavedLayout> incoming, List<SavedLayout> existing, out List<SavedLayout> merged)
    {
        List<SavedLayout> layouts = [.. existing];
        List<string> added = [];
        List<string> replaced = [];
        List<string> skipped = [];
        foreach (SavedLayout layout in incoming)
        {
            SavedLayout candidate = layout with { Name = layout.Name.Trim() };
            string name = candidate.Name;
            int found = layouts.FindIndex(saved => Same(saved.Name, name));
            if (found >= 0)
            {
                if (!string.Equals(ToText([candidate.WithoutPlaces()]), ToText([layouts[found].WithoutPlaces()]), StringComparison.Ordinal))
                {
                    layouts[found] = candidate;
                    replaced.Add(name);
                }
            }
            else if (layouts.Count < MaxLayouts)
            {
                layouts.Add(candidate);
                added.Add(name);
            }
            else
            {
                skipped.Add(name);
            }
        }

        bool tooLarge = !_file.Fits(ToText(layouts));
        merged = layouts;
        return new LayoutImportPlan(added, replaced, skipped, tooLarge);
    }

    /// <summary>
    /// Null when too large or not layouts. A held file throws: writes build on this read, and a backup tool's moment
    /// must not wipe all layouts.
    /// </summary>
    private List<SavedLayout>? Load(TimeSpan? wait = null)
    {
        FileRead read = _file.Read(wait);
        List<SavedLayout>? layouts = read.TooLarge ? null : read.Text is { } text ? Parse(text) : [];
        layouts?.Sort((one, other) => StringComparer.OrdinalIgnoreCase.Compare(one.Name, other.Name));
        return layouts;
    }

    /// <summary>Losing this copy never blocks a save.</summary>
    private List<SavedLayout> KeepBadFileAside()
    {
        _ = _file.KeepBad();
        return [];
    }

    /// <summary>Throws on failure: a requested save must never falsely say "saved".</summary>
    private void Write(List<SavedLayout> layouts)
    {
        string text = ToText(layouts);

        // Checked at every save, not only imports.
        if (!_file.Fits(text))
        {
            throw new InvalidOperationException("the layouts would be larger than layouts.json can be");
        }

        _file.Write(text);
    }

    private sealed class LayoutFile
    {
        public int Version { get; init; } = 1;

        public List<LayoutEntry>? Layouts { get; init; }
    }

    private sealed class LayoutEntry
    {
        public string? Name { get; init; }

        public List<LastTabs.TabEntry>? Tabs { get; init; }

        public LayoutRecord? Layout { get; init; }

        public int? Keyboard { get; init; }

        public List<LastTabs.WindowFile>? Windows { get; init; }

        public int? Active { get; init; }
    }
}
