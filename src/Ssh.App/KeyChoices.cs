using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The connection form's key list (PLAN.md 3.1): <c>default</c>, the
/// <c>~/.ssh/id_*</c> files, then every other key a saved session uses and every
/// file picked since the app started, A–Z, each once.
/// </summary>
public static class KeyChoices
{
    public const string Default = "default";

    /// <summary>The list's last entry, under a line: it opens the new key box (PLAN.md 2.3).</summary>
    public const string NewKey = "New key…";

    private static readonly List<string> PickedFiles = [];

    /// <summary>The files picked with Browse… since the app started, shared by every tab.</summary>
    public static IReadOnlyList<string> Picked => PickedFiles;

    /// <summary>Remembers a picked file for every tab's list.</summary>
    public static void Remember(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string display = Session.DisplayKey(path.Trim());
        if (!PickedFiles.Contains(display, StringComparer.OrdinalIgnoreCase))
        {
            PickedFiles.Add(display);
        }
    }

    /// <summary>
    /// Brings <paramref name="items"/> to the list for these saved sessions,
    /// <see cref="NewKey"/> last; an item the combo shows stays, so a selection
    /// never jumps.
    /// </summary>
    public static void Refresh(ObservableCollection<string> items, string? selected, IEnumerable<SavedSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(sessions);
        IReadOnlyList<string> sshKeys;
        try
        {
            string folder = Session.KeyDirectory;
            sshKeys = Directory.Exists(folder)
                ? [.. Directory.EnumerateFiles(folder, "id_*")
                    .Where(file => !file.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
                    .Select(file => $"~/.ssh/{Path.GetFileName(file)}")]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sshKeys = [];
        }

        IReadOnlyList<string> wanted = Build(sshKeys, sessions, Picked);
        for (int at = items.Count - 1; at >= 0; at--)
        {
            string item = items[at];
            if (item == NewKey ||
                (!string.Equals(item, selected, StringComparison.OrdinalIgnoreCase) && !wanted.Contains(item, StringComparer.OrdinalIgnoreCase)))
            {
                items.RemoveAt(at);
            }
        }

        for (int at = 0; at < wanted.Count; at++)
        {
            if (!items.Contains(wanted[at], StringComparer.OrdinalIgnoreCase))
            {
                items.Insert(Math.Min(at, items.Count), wanted[at]);
            }
        }

        items.Add(NewKey);
    }

    /// <summary>
    /// Picking <see cref="NewKey"/> in <paramref name="combo"/> puts the key that
    /// was picked back and asks for the new key box.
    /// </summary>
    public static void WatchNewKey(ComboBox combo, Action open)
    {
        ArgumentNullException.ThrowIfNull(combo);
        ArgumentNullException.ThrowIfNull(open);
        combo.SelectionChanged += (_, e) =>
        {
            if (combo.SelectedItem as string != NewKey)
            {
                return;
            }

            object? before = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : Default;
            combo.SelectedItem = before;
            combo.Dispatcher.BeginInvoke(DispatcherPriority.Input, open);
        };
    }

    /// <summary>The list: default, the ~/.ssh keys in order, then the rest A–Z.</summary>
    public static IReadOnlyList<string> Build(
        IEnumerable<string> sshFolder, IEnumerable<SavedSession> sessions, IEnumerable<string> picked)
    {
        ArgumentNullException.ThrowIfNull(sshFolder);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(picked);
        var result = new List<string> { Default };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Default };
        foreach (string path in sshFolder)
        {
            Add(result, path);
        }

        var others = new List<string>();
        foreach (SavedSession session in sessions)
        {
            Add(others, session.KeyPath);
        }

        foreach (string path in picked)
        {
            Add(others, path);
        }

        others.Sort(StringComparer.OrdinalIgnoreCase);
        result.AddRange(others);
        return result;

        void Add(List<string> list, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            string display = Session.DisplayKey(path.Trim());
            if (display.Length > 0 && seen.Add(display))
            {
                list.Add(display);
            }
        }
    }
}
