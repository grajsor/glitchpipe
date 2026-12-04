namespace Ssh.App;

/// <summary>What a row in a file pane is (PLAN.md 7.1). <c>Other</c> is a device, pipe or socket.</summary>
public enum FileKind
{
    Folder,
    File,
    Link,
    Other,
}

/// <summary>The column a pane sorts by.</summary>
public enum FileSort
{
    Name,
    Size,
    Changed,
}

/// <summary>One row in a file pane, on either side.</summary>
public sealed record FileEntry(string Name, FileKind Kind, long Size, DateTime Changed, bool Hidden)
{
    /// <summary>The server's <c>rwxr-xr-x 1000 1000</c>; empty here.</summary>
    public string Details { get; init; } = string.Empty;

    /// <summary>Folders first, always; then the column, ties by name ignoring case.</summary>
    public static IReadOnlyList<FileEntry> Sorted(IEnumerable<FileEntry> entries, FileSort by, bool descending)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = new List<FileEntry>(entries);
        list.Sort((left, right) =>
        {
            int folder = (left.Kind == FileKind.Folder ? 0 : 1).CompareTo(right.Kind == FileKind.Folder ? 0 : 1);
            if (folder != 0)
            {
                return folder;
            }

            int order = by switch
            {
                FileSort.Size => left.Size.CompareTo(right.Size),
                FileSort.Changed => left.Changed.CompareTo(right.Changed),
                _ => 0,
            };
            if (order != 0)
            {
                return descending ? -order : order;
            }

            int name = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            return descending ? -name : name;
        });
        return list;
    }
}
