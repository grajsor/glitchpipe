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

public sealed record ExistingFile(string Name, string Folder, long SizeThere, DateTime ChangedThere, long Size, DateTime Changed);

/// <summary>One entry to copy from one folder to another, in one direction.</summary>
/// <param name="ToName">The name to give it there; null keeps the entry's name. Typed copies set it.</param>
/// <param name="Overwrite">Replace what is there instead of skipping it (typed copies).</param>
/// <param name="Ask">Ask before replacing a file that is there (F5, F6 and drags).</param>
public sealed record CopyItem(CopyDirection Direction, string FromFolder, FileEntry Entry, string ToFolder,
    string? ToName = null, bool Overwrite = false, FileWork Work = FileWork.Copy, bool Ask = false,
    (long Size, DateTime Changed)? Expected = null, bool ByCopy = false)
{
    /// <summary>Set for Synchronise only: the item fails unless the place is still as the list showed it.</summary>
    internal SeenThere? Seen { get; init; }

    /// <summary>A dropped file that was gone when looked at: it fails.</summary>
    internal bool Gone { get; init; }

    /// <summary>
    /// A dropped file that its program did not give, or that no file here can be called. It fails, or is skipped, with
    /// this reason.
    /// </summary>
    internal (string Reason, bool Skipped)? NotRead { get; init; }

    /// <summary>It comes from a list read for this copy, so its size and time are fresh. A pane's list may be old.</summary>
    internal bool JustListed { get; init; }

    /// <summary>
    /// This copy made the target folder, so nothing can be there yet. Set only for OpenSSH, whose plain rename and
    /// "make a folder" surely refuse an existing name anyway.
    /// </summary>
    internal bool InNewFolder { get; init; }

    /// <summary>
    /// For a save: the file's folder on the server when it was opened, with all links followed. The save goes only
    /// there, and only over a file.
    /// </summary>
    internal string? ExpectedFolder { get; init; }

    /// <summary>Folders from the marked one down to here, as this side writes them (<c>site/a/</c>); empty for a marked item.</summary>
    internal string Within { get; init; } = string.Empty;

    /// <summary><see cref="Within"/> for what is in this one.</summary>
    internal string Inside => Within + Entry.Name + (Direction is CopyDirection.ToHere or CopyDirection.OnServer ? '/' : '\\');

    /// <summary>For a save whose file is gone from the server: the old permissions (<c>rw-r-----</c>), which the new file gets.</summary>
    internal string? Permissions { get; init; }

    /// <summary>
    /// It comes from a folder that goes when the copy ends (a drop from a mail or a zip folder), so Try Again would
    /// find nothing.
    /// </summary>
    internal bool Passing { get; init; }

    /// <summary>What is known from last time, when the item is tried again.</summary>
    internal LastTime? Last { get; init; }
}

/// <summary>What is known of an item that did not come, for Try Again (PLAN.md 7.1).</summary>
/// <param name="Looked">What is at its place was seen; false for one whose turn did not come, or that failed before.</param>
/// <param name="There">Size and time of the file it was to go over; null when none was seen there.</param>
/// <param name="Made">Of a folder: it was not there, and its copy made it, or asked the server for it.</param>
/// <param name="Inside">Of a folder that was gone into: what in it did not come. Null: all that is in it.</param>
internal sealed record LastTime(bool Looked, (long Size, DateTime Changed)? There, bool Made, IReadOnlyList<CopyItem>? Inside);

/// <summary>What did not come of one copy or move, and the choices it was made with.</summary>
internal sealed record CopyAgain(IReadOnlyList<CopyItem> Items, CopyOptions Options);
