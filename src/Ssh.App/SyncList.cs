using System.Globalization;

namespace Ssh.App;

/// <summary>What the lines add up to, in files (PLAN.md 7.1, synchronise).</summary>
internal readonly record struct SyncCounts(int ToRight, int ToLeft, int DeleteLeft, int DeleteRight, int Unsure)
{
    /// <summary>Of <see cref="ToRight"/>, those that go over a newer file.</summary>
    public int OlderToRight { get; init; }

    /// <summary>Of <see cref="ToLeft"/>, those that go over a newer file.</summary>
    public int OlderToLeft { get; init; }

    public int Copies => ToRight + ToLeft;

    public int Older => OlderToRight + OlderToLeft;

    public int Deletes => DeleteLeft + DeleteRight;

    /// <summary>True when a file is deleted or a newer one is replaced by an older one: Start asks first.</summary>
    public bool LosesFiles => Deletes + Older > 0;
}

/// <summary>What differs between two folders and what to do about it (PLAN.md 7.1).</summary>
internal sealed class SyncList(
    SyncSide left, SyncSide right, IReadOnlyList<SyncLine> lines, int same, int links, int others, int skipped, int unread, FileFilter skip)
{
    public SyncSide Left => left;

    public SyncSide Right => right;

    public IReadOnlyList<SyncLine> Lines => lines;

    /// <summary>Files that are alike.</summary>
    public int Same => same;

    public int Links => links;

    /// <summary>Devices, pipes and sockets.</summary>
    public int Others => others;

    /// <summary>How many <see cref="Skip"/> names; a folder counts as one.</summary>
    public int Skipped => skipped;

    /// <summary>What the list was read without: the copies leave it out too, in whole folders.</summary>
    public FileFilter Skip => skip;

    /// <summary>Folders that could not be read.</summary>
    public int Unread => unread;

    public void Follow(SyncWay way)
    {
        foreach (SyncLine line in lines)
        {
            line.Follow(way);
        }
    }

    public SyncCounts Count()
    {
        int Of(SyncChoice choice) => lines.Where(line => line.Choice == choice).Sum(line => line.Files);
        return new SyncCounts(
            Of(SyncChoice.ToRight), Of(SyncChoice.ToLeft), Of(SyncChoice.DeleteLeft), Of(SyncChoice.DeleteRight), Of(SyncChoice.Unsure))
        {
            OlderToRight = lines.Count(line => line.ReplacesNewer && line.Choice == SyncChoice.ToRight),
            OlderToLeft = lines.Count(line => line.ReplacesNewer && line.Choice == SyncChoice.ToLeft),
        };
    }

    /// <summary>
    /// The work for the copy queue: the copies, then the deletes, which the queue holds back when a copy did not go
    /// well. Each item knows what the list showed where it writes or deletes.
    /// </summary>
    public List<CopyItem> Items()
    {
        var copies = new List<CopyItem>();
        var deletes = new List<CopyItem>();
        foreach (SyncLine line in lines)
        {
            switch (line.Choice)
            {
                case SyncChoice.ToRight:
                    copies.Add(Copy(line.Left, line.Right, line.Inside));
                    break;
                case SyncChoice.ToLeft:
                    copies.Add(Copy(line.Right, line.Left, line.Inside));
                    break;
                case SyncChoice.DeleteLeft:
                    deletes.Add(Delete(line.Left, line.Inside));
                    break;
                case SyncChoice.DeleteRight:
                    deletes.Add(Delete(line.Right, line.Inside));
                    break;
            }
        }

        return [.. copies, .. deletes];
    }

    /// <summary>The question before anything is deleted or a newer file replaced. Its numbers add up to those of the counts line.</summary>
    public string Question(SyncCounts counts)
    {
        SyncSide side = counts.DeleteLeft > 0 ? left : right;
        int others = counts.Copies - counts.Older;
        var parts = new List<string>();
        if (others > 0)
        {
            parts.Add($"copy {Number(others)}");
        }

        if (counts.Older > 0)
        {
            parts.Add(counts.Older == 1 ? "replace 1 newer file with an older one" : $"replace {Number(counts.Older)} newer files with older ones");
        }

        if (counts.Deletes > 0)
        {
            parts.Add(side.Local ? $"move {Number(counts.Deletes)} to the Recycle Bin" : $"delete {Number(counts.Deletes)} on {side.Name}{side.As}");
        }

        string all = parts.Count > 1 ? $"{string.Join(", ", parts[..^1])} and {parts[^1]}" : string.Concat(parts);
        return counts.Older > 0 || (counts.Deletes > 0 && !side.Local) ? $"{all}? it cannot be undone" : $"{all}?";

        static string Number(int count) => count.ToString("N0", CultureInfo.InvariantCulture);
    }

    /// <summary>Copies under the name the other side already has, which can differ only in case.</summary>
    private static CopyItem Copy(SyncPart from, SyncPart to, SeenFolder? inside)
    {
        FileEntry entry = from.Entry!;
        CopyDirection direction = from.Side.Local
            ? (to.Side.Local ? CopyDirection.OnThisPc : CopyDirection.ToServer)
            : (to.Side.Local ? CopyDirection.ToHere : CopyDirection.OnServer);
        string? name = to.Entry is { } there && there.Name != entry.Name ? there.Name : null;
        return new CopyItem(direction, from.Folder, entry, to.Folder, name, Overwrite: to.Entry is not null)
        {
            Seen = new SeenThere(to.Entry, inside),
            Within = Within(from),
        };
    }

    /// <summary>A delete's direction says where the item is (<see cref="CopyQueue"/>).</summary>
    private static CopyItem Delete(SyncPart part, SeenFolder? inside) =>
        new(part.Side.Local ? CopyDirection.ToServer : CopyDirection.ToHere, part.Folder, part.Entry!, string.Empty, Work: FileWork.Delete)
        {
            Seen = new SeenThere(part.Entry, inside),
            Within = Within(part),
        };

    /// <summary>The folders before the name, as the line shows them.</summary>
    private static string Within(SyncPart part)
    {
        char separator = part.Side.Local ? '\\' : '/';
        return part.Shown[..(part.Shown.TrimEnd(separator).LastIndexOf(separator) + 1)];
    }
}
