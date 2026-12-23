using System.Globalization;

namespace Ssh.App;

/// <summary>What the lines add up to, in files (PLAN.md 7.1, synchronise).</summary>
internal readonly record struct SyncCounts(int ToRight, int ToLeft, int DeleteLeft, int DeleteRight, int Unsure)
{
    public int Copies => ToRight + ToLeft;

    public int Deletes => DeleteLeft + DeleteRight;
}

/// <summary>What differs between two folders, and what is to be done about it (PLAN.md 7.1, synchronise).</summary>
internal sealed class SyncList(SyncSide left, SyncSide right, IReadOnlyList<SyncLine> lines, int same, int links, int others, int unread)
{
    public SyncSide Left => left;

    public SyncSide Right => right;

    public IReadOnlyList<SyncLine> Lines => lines;

    /// <summary>Files that are alike.</summary>
    public int Same => same;

    public int Links => links;

    /// <summary>Devices, pipes and sockets.</summary>
    public int Others => others;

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
            Of(SyncChoice.ToRight), Of(SyncChoice.ToLeft), Of(SyncChoice.DeleteLeft), Of(SyncChoice.DeleteRight), Of(SyncChoice.Unsure));
    }

    /// <summary>
    /// The work for the copy queue: the copies, then the deletes, which it holds back when a copy
    /// did not go well. Each item knows what the list showed at the place it writes to or deletes.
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

    /// <summary>The question before anything is deleted.</summary>
    public string Question(SyncCounts counts)
    {
        SyncSide side = counts.DeleteLeft > 0 ? left : right;
        string copies = counts.Copies > 0 ? string.Create(CultureInfo.InvariantCulture, $"copy {counts.Copies:N0} and ") : string.Empty;
        return copies + (side.Local
            ? string.Create(CultureInfo.InvariantCulture, $"move {counts.Deletes:N0} to the Recycle Bin?")
            : string.Create(CultureInfo.InvariantCulture, $"delete {counts.Deletes:N0} on {side.Name}? it cannot be undone"));
    }

    /// <summary>Under the name the other side already has: only its case can differ.</summary>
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
        };
    }

    /// <summary>A delete's direction says where the item is (<see cref="CopyQueue"/>).</summary>
    private static CopyItem Delete(SyncPart part, SeenFolder? inside) =>
        new(part.Side.Local ? CopyDirection.ToServer : CopyDirection.ToHere, part.Folder, part.Entry!, string.Empty, Work: FileWork.Delete)
        {
            Seen = new SeenThere(part.Entry, inside),
        };
}
