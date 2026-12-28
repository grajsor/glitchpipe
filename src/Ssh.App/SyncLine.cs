using System.ComponentModel;
using System.Globalization;

namespace Ssh.App;

/// <summary>Which way the files go, in the order of the window's list (PLAN.md 7.1, synchronise).</summary>
internal enum SyncWay
{
    /// <summary>Both ways, the newest wins.</summary>
    Newest,
    ToRight,
    ToLeft,
    RightLikeLeft,
    LeftLikeRight,
}

/// <summary>What happens to one line's file.</summary>
internal enum SyncChoice
{
    /// <summary>The same time and another size: the user has to say which one is right.</summary>
    Unsure,
    ToRight,
    ToLeft,
    DeleteLeft,
    DeleteRight,
    Leave,
}

/// <summary>
/// One of the two folders. <paramref name="Name"/> is what its side is called: <c>this PC</c>, the host or <c>the left
/// side</c>. <paramref name="As"/> is what the question adds, <c> as root</c>.
/// </summary>
internal sealed record SyncSide(bool Local, string Folder, string Name, string As = "");

/// <summary>A line's half: what is there, or where it would go.</summary>
/// <param name="Folder">The folder it is in or is written to, as that side spells it.</param>
/// <param name="Shown">The name with the folders before it, as that side writes them.</param>
/// <param name="Entry">Null when the side has nothing there.</param>
/// <param name="Unread">A folder that could not be read.</param>
internal sealed record SyncPart(SyncSide Side, string Folder, string Shown, FileEntry? Entry, bool Unread = false);

/// <summary>One line of the synchronise window: a differing file, or a folder only one side has (PLAN.md 7.1).</summary>
/// <param name="sign">What comparing said of the left one.</param>
/// <param name="inside">What the folder holds that only one side has; null for a file.</param>
/// <param name="held">Why the line is always left alone; null when it is not.</param>
/// <param name="noCopy">Why the other side cannot take it; it can still be deleted.</param>
internal sealed class SyncLine(
    SyncPart left,
    SyncPart right,
    PaneSign sign,
    SeenFolder? inside = null,
    string? held = null,
    string? noCopy = null) : INotifyPropertyChanged
{
    /// <summary>Behind the time of a file that an older one is to replace.</summary>
    private const string Newer = " · newer";

    private SyncWay _way;
    private SyncChoice _choice = SyncChoice.Leave;

    public event PropertyChangedEventHandler? PropertyChanged;

    public SyncPart Left => left;

    public SyncPart Right => right;

    public SeenFolder? Inside => inside;

    /// <summary>How many files the line stands for: a folder with none counts as one.</summary>
    public int Files => Math.Max(1, inside?.FileCount ?? 1);

    public SyncChoice Choice
    {
        get => _choice;
        private set
        {
            if (_choice != value)
            {
                _choice = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
            }
        }
    }

    /// <summary>True shows the name in <c>Acc</c>, as in the panes.</summary>
    public bool IsFolder => (left.Entry ?? right.Entry)?.Kind == FileKind.Folder;

    /// <summary>A name in <c>Dim</c>: nothing can be done with it here.</summary>
    public bool Faint => held is not null;

    public bool CanTurn => held is null;

    /// <summary>An older file goes over a newer one.</summary>
    public bool ReplacesNewer => (_choice, sign) is (SyncChoice.ToRight, PaneSign.Older) or (SyncChoice.ToLeft, PaneSign.Newer);

    /// <summary>True when it is asked about first, because something is lost by it.</summary>
    public bool IsAsked => ReplacesNewer || _choice is SyncChoice.DeleteLeft or SyncChoice.DeleteRight;

    public string LeftName => NameOf(left);

    public string RightName => NameOf(right);

    public string LeftNote => NoteOf(left, Times.Left);

    public string RightNote => NoteOf(right, Times.Right);

    public string LeftNewer => ReplacesNewer && _choice == SyncChoice.ToLeft ? Newer : string.Empty;

    public string RightNewer => ReplacesNewer && _choice == SyncChoice.ToRight ? Newer : string.Empty;

    /// <summary>The longer of the two sizes and times, with the word that a turn of the arrow can put behind it.</summary>
    public string LongestNote
    {
        get
        {
            (string Left, string Right) times = Times;
            string one = NoteOf(left, times.Left) + (held is null && sign == PaneSign.Newer ? Newer : string.Empty);
            string other = NoteOf(right, times.Right) + (held is null && sign == PaneSign.Older ? Newer : string.Empty);
            return one.Length > other.Length ? one : other;
        }
    }

    public string? LeftChanged => ChangedOf(left);

    public string? RightChanged => ChangedOf(right);

    public string Arrow => _choice switch
    {
        SyncChoice.Unsure => "?",
        SyncChoice.ToRight => "→",
        SyncChoice.ToLeft => "←",
        SyncChoice.DeleteLeft or SyncChoice.DeleteRight => "×",
        _ => "–",
    };

    /// <summary>The line for a screen reader, and the arrow's tooltip: what differs and what will happen.</summary>
    public string Words => $"{NameOf(left.Entry is null ? right : left)}, {Difference}, {What}";

    /// <summary>Starts anew with what this way does; what the user changed is forgotten.</summary>
    public void Follow(SyncWay way)
    {
        _way = way;
        SyncChoice wanted = Wanted(way);
        Choice = wanted == SyncChoice.Unsure || Can(wanted) ? wanted : SyncChoice.Leave;
    }

    /// <summary>Moves to the next choice that is possible for this line.</summary>
    public void Turn()
    {
        for (int step = 1; step <= Turns.Length; step++)
        {
            // Unsure is not among the turns, so the first turn follows it.
            SyncChoice next = Turns[(Array.IndexOf(Turns, _choice) + step) % Turns.Length];
            if (Can(next))
            {
                Choice = next;
                return;
            }
        }
    }

    private static readonly SyncChoice[] Turns =
        [SyncChoice.ToRight, SyncChoice.ToLeft, SyncChoice.DeleteLeft, SyncChoice.DeleteRight, SyncChoice.Leave];

    private SyncChoice Wanted(SyncWay way)
    {
        if (held is not null)
        {
            return SyncChoice.Leave;
        }

        if (right.Entry is null)
        {
            return way switch
            {
                SyncWay.ToLeft => SyncChoice.Leave,
                SyncWay.LeftLikeRight => SyncChoice.DeleteLeft,
                _ => SyncChoice.ToRight,
            };
        }

        if (left.Entry is null)
        {
            return way switch
            {
                SyncWay.ToRight => SyncChoice.Leave,
                SyncWay.RightLikeLeft => SyncChoice.DeleteRight,
                _ => SyncChoice.ToLeft,
            };
        }

        return (way, sign) switch
        {
            (SyncWay.RightLikeLeft, _) => SyncChoice.ToRight,
            (SyncWay.LeftLikeRight, _) => SyncChoice.ToLeft,
            (not SyncWay.ToLeft, PaneSign.Newer) => SyncChoice.ToRight,
            (not SyncWay.ToRight, PaneSign.Older) => SyncChoice.ToLeft,
            (_, PaneSign.Differs) => SyncChoice.Unsure,
            _ => SyncChoice.Leave,
        };
    }

    /// <summary>A file is deleted only by the way that says so, and only on the side it names.</summary>
    private bool Can(SyncChoice choice) => choice switch
    {
        SyncChoice.Leave => true,
        _ when held is not null => false,
        SyncChoice.ToRight => left.Entry is not null && noCopy is null,
        SyncChoice.ToLeft => right.Entry is not null && noCopy is null,
        SyncChoice.DeleteLeft => _way == SyncWay.LeftLikeRight && right.Entry is null && MayGo,
        SyncChoice.DeleteRight => _way == SyncWay.RightLikeLeft && left.Entry is null && MayGo,
        _ => false,
    };

    /// <summary>A folder holding a link or anything unreadable is never deleted.</summary>
    private bool MayGo => inside is null || inside.Whole;

    private string Difference => held ?? (left.Entry, right.Entry, sign) switch
    {
        (not null, null, _) => $"only {At(left.Side)}",
        (null, not null, _) => $"only {At(right.Side)}",
        (_, _, PaneSign.Newer) => $"newer {At(left.Side)}",
        (_, _, PaneSign.Older) => $"newer {At(right.Side)}",
        _ => "the same time and another size",
    };

    private string What => _choice switch
    {
        SyncChoice.Unsure => "choose which way it goes",
        SyncChoice.ToRight => $"goes to {right.Side.Name}",
        SyncChoice.ToLeft => $"goes to {left.Side.Name}",
        SyncChoice.DeleteLeft => Gone(left.Side),
        SyncChoice.DeleteRight => Gone(right.Side),
        _ when held is null && noCopy is not null => $"left alone: {noCopy}",
        _ when held is null && !MayGo && Wanted(_way) is SyncChoice.DeleteLeft or SyncChoice.DeleteRight =>
            "left alone: something in it is left out or could not be read",
        _ => "left alone",
    };

    private static string Gone(SyncSide side) => side.Local ? "goes to the Recycle Bin" : $"is deleted {At(side)}";

    private static string At(SyncSide side) => side.Name == "this PC" ? "here" : $"on {side.Name}";

    private string NameOf(SyncPart part)
    {
        if (part.Entry is null)
        {
            return "–";
        }

        string files = inside switch
        {
            null => string.Empty,
            { FileCount: 0 } => " · no files",
            { FileCount: 1 } => " · 1 file",
            _ => string.Create(CultureInfo.InvariantCulture, $" · {inside.FileCount:N0} files"),
        };
        return FileWords.Visible(part.Shown) + files;
    }

    private static string NoteOf(SyncPart part, string time) => part.Unread ? "could not be read" : part.Entry is { Kind: FileKind.File } entry
        ? $"{FileText.Size(entry.Size)} · {time}"
        : string.Empty;

    /// <summary>
    /// The files' times as the panes show them. This line is about which is the newer one, so two that read the same
    /// are both written longer (PLAN.md 7.1). Seconds are added when only those tell them apart.
    /// </summary>
    private (string Left, string Right) Times
    {
        get
        {
            DateTime now = DateTime.Now;
            DateTime one = (left.Entry?.Changed ?? default).ToLocalTime();
            DateTime other = (right.Entry?.Changed ?? default).ToLocalTime();
            (string Left, string Right) times = (FileText.Changed(one, now), FileText.Changed(other, now));
            if (times.Left != times.Right || left.Entry?.Kind != FileKind.File || right.Entry?.Kind != FileKind.File)
            {
                return times;
            }

            // A time reads as an hour (today), a day (this half year) or a year, and both times read the same way.
            string[] longer = times.Left.Contains(':', StringComparison.Ordinal) ? ["HH:mm"]
                : times.Left.Contains(' ', StringComparison.Ordinal) ? ["d MMM HH:mm"]
                : ["yyyy-MM-dd", "yyyy-MM-dd HH:mm"];
            string[] seconds = sign is PaneSign.Newer or PaneSign.Older ? [longer[^1] + ":ss"] : [];
            foreach (string format in longer.Concat(seconds).TakeWhile(_ => times.Left == times.Right))
            {
                times = (In(one, format), In(other, format));
            }

            return times;

            static string In(DateTime time, string format) => time.ToString(format, CultureInfo.InvariantCulture).ToLowerInvariant();
        }
    }

    /// <summary>With the seconds: two files can differ by three.</summary>
    private static string? ChangedOf(SyncPart part) => part.Entry is { Kind: FileKind.File } entry
        ? entry.Changed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
        : null;
}
