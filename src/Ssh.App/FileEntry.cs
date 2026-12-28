namespace Ssh.App;

/// <summary><c>Other</c> is a device, pipe or socket (PLAN.md 7.1).</summary>
public enum FileKind
{
    Folder,
    File,
    Link,
    Other,
}

public enum FileSort
{
    Name,
    Size,
    Changed,
    Permissions,
    Owner,
    Group,
}

/// <summary>A row in either file pane.</summary>
public sealed record FileEntry(string Name, FileKind Kind, long Size, DateTime Changed, bool Hidden)
{
    /// <summary>
    /// The sum stops at <see cref="long.MaxValue"/>: the sizes are the server's, and LINQ's Sum would throw on two 7
    /// EiB files.
    /// </summary>
    public static long TotalSize(IEnumerable<FileEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        long total = 0;
        foreach (FileEntry entry in entries)
        {
            long size = Math.Max(entry.Size, 0);
            total = size > long.MaxValue - total ? long.MaxValue : total + size;
        }

        return total;
    }

    /// <summary>Like <c>rwxr-xr-x 1000 1000</c>; empty on this PC.</summary>
    public string Details { get; init; } = string.Empty;

    /// <summary>Like <c>rwxr-xr-x</c>; empty on this PC.</summary>
    public string Permissions { get; init; } = string.Empty;

    /// <summary>Empty on this PC.</summary>
    public string Owner { get; init; } = string.Empty;

    /// <summary>Empty on this PC.</summary>
    public string Group { get; init; } = string.Empty;

    /// <summary>The target of a link on this PC, read with the listing; else null.</summary>
    public string? LinkTarget { get; init; }

    /// <summary>
    /// Set for a name on this PC that looks like an empty file but is not one, such as WSL's links and sockets. It is
    /// moved and deleted as a file, but synchronise, which could never copy it, leaves it out.
    /// </summary>
    public FileKind? NotAFile { get; init; }

    /// <summary>The entry as synchronise sees it (<see cref="NotAFile"/>).</summary>
    public FileEntry AsItIs => NotAFile is { } kind ? this with { Kind = kind } : this;

    /// <summary>True for a file that is only in the cloud: reading it downloads it.</summary>
    public bool OnlyInCloud { get; init; }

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
                FileSort.Permissions => string.CompareOrdinal(left.Permissions, right.Permissions),
                FileSort.Owner => string.CompareOrdinal(left.Owner, right.Owner),
                FileSort.Group => string.CompareOrdinal(left.Group, right.Group),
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
