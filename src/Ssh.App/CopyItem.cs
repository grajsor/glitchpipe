namespace Ssh.App;

public enum CopyDirection
{
    ToHere,
    ToServer,
    OnServer,
    OnThisPc,
}

public enum FileWork
{
    Copy,
    Move,
    Delete,
}

public enum ExistingAnswer
{
    Overwrite,
    Skip,
    OverwriteAll,
    SkipAll,
    OverwriteOlder,
    Stop,
}

/// <summary>One file that is already in the way, for the overwrite question.</summary>
public sealed record ExistingFile(string Name, string Folder, long SizeThere, DateTime ChangedThere, long Size, DateTime Changed);

/// <summary>One entry to copy: from a folder, to another, in one direction.</summary>
/// <param name="ToName">The name to give it there; null keeps the entry's name (typed copies).</param>
/// <param name="Overwrite">Replace what is there instead of skipping it (typed copies).</param>
/// <param name="Ask">Ask before replacing a file that is there (F5, F6 and drags).</param>
public sealed record CopyItem(CopyDirection Direction, string FromFolder, FileEntry Entry, string ToFolder,
    string? ToName = null, bool Overwrite = false, FileWork Work = FileWork.Copy, bool Ask = false,
    (long Size, DateTime Changed)? Expected = null, bool ByCopy = false)
{
    /// <summary>A synchronise's item: it is done only while the place is as the list showed it, else it fails. Null for all other work.</summary>
    internal SeenThere? Seen { get; init; }

    /// <summary>A dropped file that was not there any more when it was looked at: it fails with those words.</summary>
    internal bool Gone { get; init; }

    /// <summary>A dropped file that the program it was in did not give, or that no file here can be called: it fails, or is skipped, with these words.</summary>
    internal (string Reason, bool Skipped)? NotRead { get; init; }

    /// <summary>From a folder's list that was read for this copy: its size and time are not old, as a pane's list may be.</summary>
    internal bool JustListed { get; init; }

    /// <summary>
    /// The folder on the server that it goes into was made by this very copy, so nothing can be there yet. Only for an
    /// OpenSSH server, whose plain rename and "make a folder" surely refuse a name that is there all the same.
    /// </summary>
    internal bool InNewFolder { get; init; }

    /// <summary>
    /// A save's folder on the server as it was when the file was opened, with every link followed: the save goes only
    /// there, and only over a file. Null for all other work.
    /// </summary>
    internal string? ExpectedFolder { get; init; }

    /// <summary>The folders from the marked one down to this item, as its side writes them (<c>site/a/</c>); empty for a marked item.</summary>
    internal string Within { get; init; } = string.Empty;

    /// <summary><see cref="Within"/> for what is in this one.</summary>
    internal string Inside => Within + Entry.Name + (Direction is CopyDirection.ToHere or CopyDirection.OnServer ? '/' : '\\');

    /// <summary>For a save whose file is gone from the server: the permissions it had (<c>rw-r-----</c>), which the new one gets. Null for all other work.</summary>
    internal string? Permissions { get; init; }

    /// <summary>From a folder that goes when the copy ends (files dropped from a mail or a zip folder): Try Again would find nothing.</summary>
    internal bool Passing { get; init; }

    /// <summary>For Try Again: what is known of it from the last time. Null for all other work.</summary>
    internal LastTime? Last { get; init; }
}

/// <summary>What is known of an item that did not come, for the next time (PLAN.md 7.1, Try Again).</summary>
/// <param name="Looked">What is at its place was seen; false for one whose turn did not come, or that failed before.</param>
/// <param name="There">Size and time of the file it was to go over; null when none was seen there.</param>
/// <param name="Made">Of a folder: it was not there, and its copy made it, or asked the server for it.</param>
/// <param name="Inside">Of a folder that was gone into: what in it did not come. Null: all that is in it.</param>
internal sealed record LastTime(bool Looked, (long Size, DateTime Changed)? There, bool Made, IReadOnlyList<CopyItem>? Inside);

/// <summary>What did not come of one copy or move, and the choices it was made with.</summary>
internal sealed record CopyAgain(IReadOnlyList<CopyItem> Items, CopyOptions Options);
