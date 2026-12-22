using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>
/// A saved layout (design 2026-12-11): a name and the record the window's
/// restore reads, as <c>layouts.json</c> keeps it.
/// </summary>
public sealed record SavedLayout(string Name, LastTabsFile Tabs);

/// <summary>What a profile import adds, replaces and skips, and whether the file would be too large.</summary>
public sealed record LayoutImportPlan(IReadOnlyList<string> Added, IReadOnlyList<string> Replaced, IReadOnlyList<string> Skipped, bool TooLarge);

/// <summary>
/// The named layouts, in <c>layouts.json</c> beside settings.json (design
/// 2026-12-11). A layout is a copy of what <c>tabs.json</c> holds, so the
/// restart's restore opens it. A missing, unreadable or over-size file reads as
/// no layouts; a bad file is kept aside as <c>layouts.json.bad</c> before the
/// next save replaces it, as <c>settings.json</c> does.
/// </summary>
public sealed class SavedLayouts
{
    /// <summary>The longest name, after trimming.</summary>
    public const int MaxName = 40;

    /// <summary>How many layouts the store keeps.</summary>
    public const int MaxLayouts = 50;

    /// <summary>What a bad name is told, word for word.</summary>
    public const string NameRule = "a layout name is 1 to 40 characters, no control characters";

    /// <summary>What a save at <see cref="MaxLayouts"/> is told, word for word.</summary>
    public const string FullMessage = "at most 50 layouts: delete one first";

    /// <summary>The biggest file read; anything larger is no layouts.</summary>
    private const long MaxBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;

    /// <summary>The store at <paramref name="path"/>, or at <see cref="FilePath"/> when null.</summary>
    public SavedLayouts(string? path = null)
    {
        _path = Path.GetFullPath(path ?? FilePath);
    }

    /// <summary><c>layouts.json</c> in <c>settings.json</c>'s folder.</summary>
    public static string FilePath =>
        Path.Combine(Path.GetDirectoryName(AppSettings.FilePath) ?? AppContext.BaseDirectory, "layouts.json");

    /// <summary>The saved layouts in name order, case ignored; a bad file is no layouts.</summary>
    public IReadOnlyList<SavedLayout> Read() => ReadOrNull() ?? [];

    /// <summary>True when a layout named <paramref name="name"/> is saved, case ignored.</summary>
    public bool Contains(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ReadOrNull()?.Any(layout => Same(layout.Name, name)) == true;
    }

    /// <summary>The lowest <c>layout &lt;n&gt;</c> (n ≥ 1) that is not taken, case ignored.</summary>
    public string NextName()
    {
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);
        foreach (SavedLayout layout in ReadOrNull() ?? [])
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

    /// <summary>Saves a layout, replacing a same-named one, case ignored; a failed write throws.</summary>
    public void Save(SavedLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (NameError(layout.Name) is { } error)
        {
            throw new ArgumentException(error);
        }

        // Read and write as one step against another window's (review F078).
        using IDisposable held = SafeFile.Lock(_path);
        List<SavedLayout> layouts = ReadOrNull(forWrite: true) ?? KeepBadFileAside();
        string name = layout.Name.Trim();
        int existing = layouts.FindIndex(saved => Same(saved.Name, name));
        if (existing >= 0)
        {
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
    }

    /// <summary>
    /// Gives a layout a new name under the save's rules; renaming onto another
    /// saved name is refused.
    /// </summary>
    public void Rename(string from, string to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (NameError(to) is { } error)
        {
            throw new ArgumentException(error);
        }

        using IDisposable held = SafeFile.Lock(_path);
        List<SavedLayout> layouts = ReadOrNull(forWrite: true) ?? KeepBadFileAside();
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
    /// Follows a renamed saved session: every tab in every layout that names
    /// <paramref name="from"/> as its session names <paramref name="to"/> instead,
    /// case ignored. Only a changed file is written; a file that is not layouts
    /// is left as it is, with no bad copy made.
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

        using IDisposable held = SafeFile.Lock(_path);
        List<SavedLayout>? layouts = ReadOrNull(forWrite: true);
        if (layouts is null)
        {
            return;
        }

        bool changed = false;
        List<SavedLayout> updated = [];
        foreach (SavedLayout layout in layouts)
        {
            bool layoutChanged = false;
            List<LastTab> tabs = [];
            foreach (LastTab tab in layout.Tabs.Tabs)
            {
                if (tab.Session.Length > 0 &&
                    string.Equals(tab.Session, from, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(tab.Session, to, StringComparison.Ordinal))
                {
                    tabs.Add(tab with { Session = to });
                    layoutChanged = true;
                }
                else
                {
                    tabs.Add(tab);
                }
            }

            changed |= layoutChanged;
            updated.Add(layoutChanged ? layout with { Tabs = layout.Tabs with { Tabs = tabs } } : layout);
        }

        if (changed)
        {
            Write(updated);
        }
    }

    /// <summary>Deletes the layout named <paramref name="name"/>, case ignored.</summary>
    public void Delete(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        using IDisposable held = SafeFile.Lock(_path);
        List<SavedLayout> layouts = ReadOrNull(forWrite: true) ?? [];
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

                layouts.Add(new SavedLayout(name, LastTabs.FromEntries(entry.Tabs, entry.Layout, entry.Keyboard)));
            }

            return layouts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal IReadOnlyList<SavedLayout>? TryRead() => ReadOrNull();

    public LayoutImportPlan PlanImport(IReadOnlyList<SavedLayout> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        return Plan(incoming, ReadOrNull() ?? [], out _);
    }

    public LayoutImportPlan Import(IReadOnlyList<SavedLayout> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        using IDisposable held = SafeFile.Lock(_path);
        List<SavedLayout>? existing = ReadOrNull(forWrite: true);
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

    private static LayoutImportPlan Plan(IReadOnlyList<SavedLayout> incoming, List<SavedLayout> existing, out List<SavedLayout> merged)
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
                if (!string.Equals(ToText([candidate]), ToText([layouts[found]]), StringComparison.Ordinal))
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

        bool tooLarge = Encoding.UTF8.GetByteCount(ToText(layouts)) > MaxBytes;
        merged = layouts;
        return new LayoutImportPlan(added, replaced, skipped, tooLarge);
    }

    /// <summary>The layouts, in name order; null when the file is too big or does not parse.</summary>
    /// <summary>
    /// The saved layouts, or null when the file is too big or not layouts.
    /// <paramref name="forWrite"/>: a read the next write builds on retries a
    /// locked file for about a second and then throws, so a backup tool's moment
    /// never counts as "unreadable" and replaces every layout (review F027).
    /// </summary>
    private List<SavedLayout>? ReadOrNull(bool forWrite = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return ReadOnce();
            }
            catch (Exception ex) when (forWrite && ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 9)
                {
                    throw;
                }

                Thread.Sleep(100);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private List<SavedLayout>? ReadOnce()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            if (new FileInfo(_path).Length > MaxBytes)
            {
                return null;
            }

            List<SavedLayout>? layouts = Parse(File.ReadAllText(_path));
            if (layouts is null)
            {
                return null;
            }

            layouts.Sort((one, other) => StringComparer.OrdinalIgnoreCase.Compare(one.Name, other.Name));
            return layouts;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The bad file is kept beside the new one; a fresh store has nothing to keep.</summary>
    private List<SavedLayout> KeepBadFileAside()
    {
        try
        {
            if (File.Exists(_path))
            {
                File.Copy(_path, _path + ".bad", overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing the bad copy never blocks a save.
        }

        return [];
    }

    /// <summary>
    /// Writes every layout. A failed write throws (<see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>): a save the user asked for
    /// must not say "saved" when nothing was written (2026-12-11).
    /// </summary>
    private void Write(List<SavedLayout> layouts)
    {
        string text = ToText(layouts);

        // Its own limit, for every save, not only an import (review F078).
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            throw new InvalidOperationException("the layouts would be larger than layouts.json can be");
        }

        SafeFile.WriteAllText(_path, text);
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
    }
}
