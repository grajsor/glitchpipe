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
    Permissions,
    Owner,
    Group,
}

/// <summary>One row in a file pane, on either side.</summary>
public sealed record FileEntry(string Name, FileKind Kind, long Size, DateTime Changed, bool Hidden)
{
    /// <summary>
    /// The sizes added up, stopping at <see cref="long.MaxValue"/>: they are the
    /// server's own 64-bit values, and LINQ's checked Sum threw on two 7 EiB files.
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

    /// <summary>The server's <c>rwxr-xr-x 1000 1000</c>; empty here.</summary>
    public string Details { get; init; } = string.Empty;

    /// <summary>The server's <c>rwxr-xr-x</c>; empty here.</summary>
    public string Permissions { get; init; } = string.Empty;

    /// <summary>The server's owner name; empty here.</summary>
    public string Owner { get; init; } = string.Empty;

    /// <summary>The server's group name; empty here.</summary>
    public string Group { get; init; } = string.Empty;

    /// <summary>Where a link on this PC points, read with the listing; null for anything else.</summary>
    public string? LinkTarget { get; init; }

    /// <summary>
    /// What a name on this PC is that looks like an empty file and is none, such as a link or a socket that WSL made; null
    /// for all others. It is moved and deleted as the file it looks like; synchronise, which could never copy it, leaves it out.
    /// </summary>
    public FileKind? NotAFile { get; init; }

    /// <summary>The entry as synchronise takes it (<see cref="NotAFile"/>).</summary>
    public FileEntry AsItIs => NotAFile is { } kind ? this with { Kind = kind } : this;

    /// <summary>A file of this PC whose content is only in the cloud: reading it would fetch it.</summary>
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
