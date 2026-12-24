namespace Ssh.App;

/// <summary>What comparing the panes says of one row (PLAN.md 7.1).</summary>
public enum PaneSign
{
    /// <summary>Nothing to say: <c>..</c>, or a folder on both sides, which is not opened.</summary>
    None,
    OnlyHere,
    Newer,

    /// <summary>The other one is newer. It has no sign, but it is not the same.</summary>
    Older,

    /// <summary>The same time, and not the same content.</summary>
    Differs,
    Same,
}

/// <summary>How many of each there are; a pair counts once, <paramref name="OneSide"/> adds up both sides.</summary>
public readonly record struct FolderCounts(int OneSide, int Newer, int Differs, int Same)
{
    public bool AllSame => OneSide + Newer + Differs == 0;
}

/// <summary>Two folders compared by name, size and changed time, without opening the folders in them (PLAN.md 7.1).</summary>
public static class FolderCompare
{
    /// <summary>A sign for every entry of both lists, in their order.</summary>
    public static (PaneSign[] Left, PaneSign[] Right, FolderCounts Counts) Compare(
        IReadOnlyList<FileEntry> left, IReadOnlyList<FileEntry> right, bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        // What finds no partner keeps this.
        var leftSigns = new PaneSign[left.Count];
        var rightSigns = new PaneSign[right.Count];
        Array.Fill(leftSigns, PaneSign.OnlyHere);
        Array.Fill(rightSigns, PaneSign.OnlyHere);
        int newer = 0, differs = 0, same = 0, pairs = 0;
        foreach ((int l, int r) in Pairs(left, right, ignoreCase))
        {
            pairs++;
            (leftSigns[l], rightSigns[r]) = Signs(left[l], right[r]);
            switch (leftSigns[l])
            {
                case PaneSign.Newer or PaneSign.Older:
                    newer++;
                    break;
                case PaneSign.Differs:
                    differs++;
                    break;
                case PaneSign.Same:
                    same++;
                    break;
            }
        }

        return (leftSigns, rightSigns, new FolderCounts(left.Count + right.Count - (2 * pairs), newer, differs, same));
    }

    internal static (PaneSign Left, PaneSign Right) Signs(FileEntry left, FileEntry right)
    {
        if (left.Kind == FileKind.Folder)
        {
            return (PaneSign.None, PaneSign.None);
        }

        if (CopyQueue.IsNewer(left.Changed, right.Changed))
        {
            return (PaneSign.Newer, PaneSign.Older);
        }

        if (CopyQueue.IsNewer(right.Changed, left.Changed))
        {
            return (PaneSign.Older, PaneSign.Newer);
        }

        PaneSign sign = SameContent(left, right) ? PaneSign.Same : PaneSign.Differs;
        return (sign, sign);
    }

    /// <summary>
    /// Only a file has a size that says something. Two links are the same when both
    /// targets are known (this PC's are) and equal; anything else could differ, so it does.
    /// </summary>
    private static bool SameContent(FileEntry left, FileEntry right) =>
        left.Kind == right.Kind && left.Kind switch
        {
            FileKind.File => left.Size == right.Size,
            FileKind.Link => left.LinkTarget is { } target && target == right.LinkTarget,
            _ => false,
        };

    /// <summary>
    /// The places of what belongs together, each at most once. A server can have
    /// <c>a</c> and <c>A</c>: the name spelled alike comes first, then the first one
    /// by its letters, so that the order of the rows changes nothing.
    /// </summary>
    internal static List<(int Left, int Right)> Pairs(IReadOnlyList<FileEntry> left, IReadOnlyList<FileEntry> right, bool ignoreCase)
    {
        var pairs = new List<(int, int)>();
        var alike = new Dictionary<string, int>(right.Count, StringComparer.Ordinal);
        for (int r = 0; r < right.Count; r++)
        {
            alike.TryAdd(Key(right[r]), r);
        }

        var over = new List<int>();
        for (int l = 0; l < left.Count; l++)
        {
            if (alike.Remove(Key(left[l]), out int r))
            {
                pairs.Add((l, r));
            }
            else
            {
                over.Add(l);
            }
        }

        if (!ignoreCase || over.Count == 0 || alike.Count == 0)
        {
            return pairs;
        }

        var nearly = new Dictionary<string, List<int>>(alike.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string key, int r) in alike)
        {
            if (!nearly.TryGetValue(key, out List<int>? places))
            {
                nearly[key] = places = [];
            }

            places.Add(r);
        }

        foreach (int l in over.Where(l => nearly.ContainsKey(Key(left[l]))).OrderBy(l => left[l].Name, StringComparer.Ordinal))
        {
            List<int> places = nearly[Key(left[l])];
            if (places.Count > 0)
            {
                int r = places.MinBy(place => right[place].Name, StringComparer.Ordinal);
                places.Remove(r);
                pairs.Add((l, r));
            }
        }

        return pairs;
    }

    /// <summary>
    /// Both lists with every file of this PC that has a partner asked itself (<see cref="LocalFiles.Asked"/>).
    /// A folder is null for a side that is a server. It can take a while: never on the window's thread.
    /// </summary>
    internal static (IReadOnlyList<FileEntry> Left, IReadOnlyList<FileEntry> Right) Asked(
        List<(int Left, int Right)> pairs,
        IReadOnlyList<FileEntry> left,
        string? leftFolder,
        IReadOnlyList<FileEntry> right,
        string? rightFolder,
        CancellationToken stop)
    {
        FileEntry[] leftNow = [.. left];
        FileEntry[] rightNow = [.. right];
        foreach ((int l, int r) in pairs)
        {
            stop.ThrowIfCancellationRequested();
            if (left[l].Kind != FileKind.File || right[r].Kind != FileKind.File)
            {
                continue;
            }

            if (leftFolder is not null)
            {
                leftNow[l] = LocalFiles.Asked(leftFolder, left[l]);
            }

            if (rightFolder is not null)
            {
                rightNow[r] = LocalFiles.Asked(rightFolder, right[r]);
            }
        }

        return (leftNow, rightNow);
    }

    /// <summary>A folder and a file of one name are two things, each only on its side. No name has a slash.</summary>
    private static string Key(FileEntry entry) => entry.Kind == FileKind.Folder ? "/" + entry.Name : entry.Name;
}
