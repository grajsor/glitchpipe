using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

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

public sealed record CopyProgress(
    string Name,
    string ToFolder,
    long Done,
    long Total,
    double BytesPerSecond,
    FileWork Work = FileWork.Copy,
    int FileNumber = 1,
    int? FileCount = null,
    long BatchDone = 0,
    long? BatchTotal = null,
    double BatchBytesPerSecond = 0,
    string? Route = null,
    bool ForEdit = false,
    string? Waits = null);

public sealed record CopyProblem(string Name, string Reason);

/// <summary>An upload that the connection cut: what tells its file and its part again, and where to go on.</summary>
/// <param name="ChangeTime">Windows' own time of the file's last change (<see cref="LocalCopy.ChangeTimeOf"/>); 0 on a drive that has none.</param>
/// <param name="From">All of the part before it has arrived: the next upload goes on here.</param>
/// <param name="Confirmed">The server has confirmed bytes up to here, so the part is no shorter.</param>
/// <param name="Sent">No byte after it was sent, so the part is no longer.</param>
/// <param name="Made">When the part was made, by the server's clock.</param>
/// <param name="MadeAt">Right before that, by this PC's (<see cref="Environment.TickCount64"/>).</param>
/// <param name="Written">When its last byte can have been written, by the server's clock: one written later is another copy's.</param>
/// <param name="Accessed">The part's access time, which a write leaves alone: that of when it was made, or of when this app last read it.</param>
/// <param name="Owner">The part's owner there.</param>
/// <param name="Replaces">It was made to replace a file, with that one's permissions.</param>
internal sealed record CutUpload(
    long Size, DateTime Changed, long ChangeTime, long From, long Confirmed, long Sent, DateTime Made, long MadeAt, DateTime Written, DateTime Accessed, int Owner, bool Replaces);

/// <summary>
/// The uploads that the connection cut and that left a part on the server, so that the next upload of
/// that file to that place continues it (PLAN.md 7.1, 2026-12-10). One list belongs to a file tab and
/// outlives its queues, which a reconnect replaces.
/// </summary>
public sealed class ContinuedUploads
{
    private readonly object _gate = new();

    /// <summary>By the place there.</summary>
    private readonly Dictionary<string, CutUpload> _cut = new(StringComparer.Ordinal);

    /// <summary>
    /// The tab whose cut part lies at a place, by the account and the place: a place has one part, and one that another
    /// tab makes there is not the one that was cut.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ContinuedUploads> s_left = new(StringComparer.Ordinal);

    internal void Remember(string account, string place, CutUpload upload)
    {
        lock (_gate)
        {
            _cut[place] = upload;
        }

        s_left[$"{account} {place}"] = this;
    }

    /// <summary>What lies at the place from now on is another part, or the same one written on: nobody goes on with what was cut.</summary>
    internal void Forget(string account, string place)
    {
        Remove(place);
        if (s_left.TryRemove($"{account} {place}", out ContinuedUploads? other))
        {
            other.Remove(place);
        }
    }

    private void Remove(string place)
    {
        lock (_gate)
        {
            _cut.Remove(place);
        }
    }

    /// <summary>The upload to that place, when it was cut and its part is still to be continued.</summary>
    internal bool TryGet(string place, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CutUpload? upload)
    {
        lock (_gate)
        {
            return _cut.TryGetValue(place, out upload);
        }
    }

    /// <summary>Server files a copy began to write in place and did not finish: newer than the whole ones, and not whole (PLAN.md 7.1).</summary>
    /// <remarks>
    /// By the folder with every link resolved, and in any case: a mark only keeps a file from being taken for whole, so
    /// one too many on a server that tells <c>A</c> from <c>a</c> costs nothing.
    /// </remarks>
    private readonly HashSet<string> _half = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False nearly always: then nobody has to ask the server where a folder's links lead.</summary>
    internal bool HasHalf
    {
        get
        {
            lock (_gate)
            {
                return _half.Count > 0;
            }
        }
    }

    internal void MarkHalf(string path)
    {
        lock (_gate)
        {
            _half.Add(path);
        }
    }

    /// <summary>A copy has written the file whole or never touched it, or it is gone, with all that was below it.</summary>
    internal void MarkWhole(string path)
    {
        lock (_gate)
        {
            _half.RemoveWhere(half => IsAtOrBelow(half, path));
        }
    }

    /// <summary>A server file was copied from this one: half a file is half there too.</summary>
    internal void MarkLike(string source, string path)
    {
        lock (_gate)
        {
            if (_half.Contains(source))
            {
                _half.Add(path);
            }
            else
            {
                _half.Remove(path);
            }
        }
    }

    /// <summary>
    /// A server file or folder was renamed: the marks at and below its old path go with it, and replace any that were
    /// left at the new one.
    /// </summary>
    internal void MoveMarks(string from, string to)
    {
        lock (_gate)
        {
            List<string> moving = [.. _half.Where(path => IsAtOrBelow(path, from))];
            _half.RemoveWhere(path => IsAtOrBelow(path, from) || IsAtOrBelow(path, to));
            _half.UnionWith(moving.Select(path => to + path[from.Length..]));
        }
    }

    private static bool IsAtOrBelow(string path, string top) =>
        path.StartsWith(top, StringComparison.OrdinalIgnoreCase) && (path.Length == top.Length || path[top.Length] == '/');

    internal bool IsHalf(string path)
    {
        lock (_gate)
        {
            return _half.Contains(path);
        }
    }
}


public sealed record CopyReport(int Copied, IReadOnlyList<CopyProblem> Skipped, IReadOnlyList<CopyProblem> Failed, bool Stopped)
{
    public int Moved { get; init; }

    public int Deleted { get; init; }

    /// <summary>Files that grew during their copy: the copy holds what each held at
    /// the start (PLAN.md 7.1, 2026-12-23).</summary>
    public IReadOnlyList<CopyProblem> Grew { get; init; } = [];

    public int LeftOut { get; init; }

    /// <summary>Folders that were made there and whose original stays; one that was there already is none.</summary>
    public int FoldersCopied { get; init; }

    /// <summary>Folders whose original has gone, the renamed ones too.</summary>
    public int FoldersMoved { get; init; }

    /// <summary>Folders that went by one rename: <see cref="Moved"/> counts each as one, whatever is in it.</summary>
    public int FoldersRenamed { get; init; }

    /// <summary>Nothing was copied, moved or deleted, no folder either.</summary>
    public bool DidNothing => Copied + Moved + Deleted + (SaysFoldersCopied ? FoldersCopied : 0) + FoldersMoved == 0;

    /// <summary>Not beside a file that did not arrive: the folder that was made for it is no copy then.</summary>
    private bool SaysFoldersCopied => Failed.Count == 0 && Skipped.Count == 0;

    /// <summary>The server's file as an edit's download found it at its start: that is what the copy holds.</summary>
    internal (long Size, DateTime Changed)? Fetched { get; init; }

    /// <summary>Its permissions as an edit's download saw them last: the list it was opened from can be older.</summary>
    internal string? FetchedPermissions { get; init; }

    /// <summary>The server refused the permissions of a file that was put back (<see cref="CopyItem.Permissions"/>): it has the server's own.</summary>
    internal bool PermissionsRefused { get; init; }

    /// <summary>It waited behind a copy that was stopped, and went with it.</summary>
    internal bool NeverBegan { get; init; }

    /// <summary>A synchronise's deletes were held back: a copy before them failed, was skipped or was stopped (PLAN.md 7.1).</summary>
    public bool NothingDeleted { get; init; }

    /// <summary>The server refused to set the changed time of something that was copied: it has the time of the copy.</summary>
    public bool TimeNotKept { get; init; }

    /// <summary>A download was stopped and its part stays for the next copy to go on with.</summary>
    public bool PartKept { get; init; }

    /// <summary>What Try Again copies or moves: each item of <see cref="Failed"/> that did not come, and what was left with it.</summary>
    internal IReadOnlyList<CopyAgain> NotCome { get; init; } = [];

    /// <summary>
    /// True on <see cref="CopyQueue.Finished"/> when every batch of the run was a
    /// server file's edit: there is no copy to tell the user of (PLAN.md 7.1).
    /// </summary>
    public bool Nothing { get; init; }

    /// <summary>What the progress line says when the queue is done (PLAN.md 7.1).</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Copied == 0 && Moved == FoldersRenamed)
            {
                // No file: then the folders are what was done.
                if (FoldersCopied > 0 && SaysFoldersCopied)
                {
                    parts.Add($"{Folders(FoldersCopied)} copied");
                }

                if (FoldersMoved > 0)
                {
                    parts.Add($"{Folders(FoldersMoved)} moved");
                }
            }
            else
            {
                if (Copied > 0)
                {
                    parts.Add($"{Copied} copied");
                }

                if (Moved > 0)
                {
                    parts.Add($"{Moved} moved");
                }
            }

            if (Deleted > 0)
            {
                parts.Add($"{Deleted} deleted");
            }

            if (TimeNotKept && !DidNothing)
            {
                parts.Add("the changed time could not be kept");
            }

            if (Grew.Count > 0)
            {
                parts.Add(Grew.Count == 1
                    ? $"{FileWords.Visible(Grew[0].Name)} grew during the copy"
                    : $"{Grew.Count} grew during the copy");
            }

            if (Skipped.Count > 0)
            {
                string? reason = Skipped[0].Reason;
                parts.Add(Skipped.All(problem => problem.Reason == reason)
                    ? $"{Skipped.Count} skipped ({FileWords.Visible(reason ?? string.Empty)})"
                    : $"{Skipped.Count} skipped");
            }

            if (LeftOut > 0)
            {
                parts.Add($"{LeftOut} left out");
            }

            if (Failed.Count > 0)
            {
                parts.Add($"{Failed.Count} failed: {FileWords.Visible(Failed[0].Name)}: {FileWords.Visible(Failed[0].Reason)}");
            }

            if (Stopped)
            {
                parts.Add("stopped");
            }

            if (PartKept)
            {
                parts.Add("the part is kept");
            }

            if (parts.Count == 0)
            {
                return "nothing copied";
            }

            return DidNothing && Skipped.Count == 0 && Failed.Count == 0 && !Stopped
                ? $"nothing copied · {string.Join(" · ", parts)}"
                : string.Join(" · ", parts);

            static string Folders(int count) => count == 1 ? "1 folder" : $"{count} folders";
        }
    }
}

/// <summary>
/// One queue per file tab, on a copy channel of its own: one file at a time,
/// except small files, which go several at once
/// (PLAN.md 7.1). A new file is written as <c>&lt;name&gt;.shh-part</c> and
/// renamed when whole; what exists is skipped and reported. F5 and typed copies
/// join the same queue; <see cref="Add"/>'s task is done when its own items are.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The plan and the panes call it a copy queue.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The queue lives as long as the tab; CloseAsync stops the copy and releases the channel.")]
public sealed partial class CopyQueue(LocalFiles here, RemoteFiles server, ContinuedUploads? continued = null)
{
    private readonly ContinuedUploads _continued = continued ?? new();
    private volatile RemoteFiles _server = server;
    private TaskCompletionSource _serverReady = CompletedGate();
    private Batch? _currentBatch;

    /// <summary>A test seam: false always copies through this PC.</summary>
    public bool CopyOnServer { get; init; } = true;

    private static TaskCompletionSource CompletedGate()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.SetResult();
        return done;
    }

    /// <summary>Work on this PC alone needs no connection: its copies and moves, and a delete here.</summary>
    private static bool ItemUsesServer(CopyItem item) =>
        item.Direction != CopyDirection.OnThisPc &&
        !(item.Work == FileWork.Delete && item.Direction == CopyDirection.ToServer);

    private static bool UsesServer(Batch batch) => batch.Items.Any(ItemUsesServer);
    /// <summary>The window a delete's Recycle Bin question belongs to.</summary>
    public IntPtr Owner { get; set; }

    /// <summary>Asks before a file that is there is replaced; null skips it as before.</summary>
    public Func<ExistingFile, CancellationToken, Task<ExistingAnswer>>? AskExisting { get; set; }

    /// <summary>
    /// True when <paramref name="changed"/> is more than 2 s newer than <paramref name="changedThere"/> (both compared in UTC).
    /// Than a time the server does not tell nothing is newer.
    /// </summary>
    public static bool IsNewer(DateTime changed, DateTime changedThere) =>
        changedThere != DateTime.MinValue &&
        changed.ToUniversalTime() - changedThere.ToUniversalTime() > TimeSpan.FromSeconds(2);

    /// <summary>
    /// Each request the queue makes on its copy channel: lstat, fstat, open, delete, an
    /// upload (one, however many packets, with its open and close), set attributes, rename, create folder.
    /// A test seam (<c>LiveTests.Files.A_typed_copy_replaces</c> counts a
    /// new file's; <c>LiveTests.Files.A_small_download_takes_its_start_from_the_listing</c>
    /// counts a small download's).
    /// </summary>
    public int ServerRequests => Volatile.Read(ref _serverRequests);

    /// <summary>
    /// The most files that were copying at the same time in this queue's life: a
    /// test seam (<c>LiveTests.Files.A_folder_copies_both_ways</c>), PLAN.md 7.1.
    /// </summary>
    public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

    /// <summary>A file this size or smaller copies beside others: its time is round trips, not bytes.</summary>
    public const long SmallFile = 1024 * 1024;

    /// <summary>
    /// A file this size or smaller that is moved within the server goes beside others too: that is a rename. Not a
    /// bigger one, as some servers copy the file for it, one after the other, and the last of six waits for them all.
    /// </summary>
    private const long SmallRename = 64 * SmallFile;

    /// <summary>How many small files copy at once (PLAN.md 7.1).</summary>
    public const int Lanes = 6;

    /// <summary>The size of one read from the server: 64 KiB, half the requests of SSH.NET's 32.</summary>
    public const int ReadBlock = 64 * 1024;

    /// <summary>At most one report per this much of a file's own time (PLAN.md 7.1).</summary>
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>A folder's listing stops here and the line keeps its so-far form (PLAN.md 7.1).</summary>
    private const int ListingCap = 200_000;

    /// <summary>Why a synchronise leaves something alone: it is not what its list showed.</summary>
    internal const string ChangedMeanwhile = "changed meanwhile";

    private const string SourceChanged = "changed during the copy";

    /// <summary>The server file that a download's part here is of, by the part's path: another one never goes on with it. Known until the app ends.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_partOf = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Why nothing was written: the file that was opened, or the name, is not what was seen there.</summary>
    internal const string ChangedOnServer = "it changed on the server";

    /// <summary>A save's file on the server is not the one the save was for any more: it is asked about, not overwritten.</summary>
    internal const string ChangedWhileSaving = "it changed on the server while the save was on its way";

    /// <summary>Why a save is not written: its name, or its folder, is not what was opened (PLAN.md 7.1).</summary>
    internal const string FolderElsewhere = "its folder leads somewhere else now";

    /// <inheritdoc cref="FolderElsewhere"/>
    internal static string NoFileNow(bool link) => link ? "it is a link now" : "it is not a file any more";

    /// <summary>Why <c>Overwrite Older</c> leaves a half file alone: its time says nothing.</summary>
    private const string HalfFile = "a copy over it was cut: check it and copy it again";

    /// <summary>A move that copied over a file nobody can tell from its original.</summary>
    private const string OriginalKept = "copied, but the original is kept: it could be the same file";

    /// <summary>The file here that is to be replaced, or the new one, is held by another program.</summary>
    private const string OpenElsewhere = "it is open in another program";

    /// <summary>Why a file is not taken whose stated size is not what it holds (<see cref="IsMadeUp"/>).</summary>
    internal const string NoTrueSize = "the server gives no true size for it";

    /// <summary>The most that is taken of a made-up file: some never end.</summary>
    private const long MostMadeUp = 16L * 1024 * 1024;

    /// <summary>
    /// Under <c>/proc</c> and <c>/sys</c> the server's kernel makes a file as it is read: the size it states is 0, a whole
    /// page or, for a device's settings, 256 bytes, whatever comes, and its time can be new at each look. By the place, since a size of 0 alone can also be a list
    /// that is behind. Any other size is a true one, of an ordinary file on a server that shows a folder of its own as
    /// <c>/</c>; but for <c>/proc/kcore</c>, which is as big as all memory could be.
    /// </summary>
    internal static bool IsMadeUp(string remotePath, long size) =>
        remotePath == "/proc/kcore" ||
        (size is 0 or 256 or 4096 or 16384 or 65536 && (remotePath.StartsWith("/proc/", StringComparison.Ordinal) || remotePath.StartsWith("/sys/", StringComparison.Ordinal)));

    /// <summary>The file is there, and who may open it can have changed (<see cref="LocalCopy.RulesOf"/>).</summary>
    private const string RulesNotKept = "the old file's access rules could not be kept · it has the folder's";

    /// <summary>The most local deletes one Recycle Bin call takes; Stop is checked between calls.</summary>
    private const int RecycleChunk = 100;

    // True on the tasks of a small file copying beside others: what it sends is
    // counted with theirs (_beside), a file that goes alone by itself (_confirmed).
    private static readonly AsyncLocal<bool> InLane = new();

    /// <summary>The item being copied, for what its failure means and says.</summary>
    private static readonly AsyncLocal<ItemState?> CurrentItem = new();

    private sealed class ItemState(CopyItem item, ItemState? folder)
    {
        private readonly List<CopyItem> _inside = [];

        public CopyItem Item => item;

        /// <summary>The copied folder it is in; null for a marked item.</summary>
        public ItemState? Folder => folder;

        /// <summary>It is among the failed, and did not come.</summary>
        public bool Failed { get; set; }

        /// <summary>A folder whose files have their turn, or had it.</summary>
        public bool Entered { get; set; }

        /// <summary>Size and time of the file there when it was decided what becomes of it.</summary>
        public (long Size, DateTime Changed)? There { get; set; }

        /// <summary>Its place was looked at, and no file was there.</summary>
        public bool NothingThere { get; set; }

        /// <inheritdoc cref="LastTime"/>
        public bool Made { get; set; }

        /// <summary>Something in this folder did not come; small files say so from several tasks at once.</summary>
        public void AddInside(CopyItem notCome)
        {
            lock (_inside)
            {
                _inside.Add(notCome);
            }
        }

        /// <summary>The item for the next time, when it or something in it did not come.</summary>
        public CopyItem? NotCome() => Failed || _inside.Count > 0
            ? item with
            {
                Last = new LastTime(
                    There is not null || NothingThere || item.Last is { Looked: true },
                    There ?? item.Last?.There,
                    Made || item.Last is { Made: true },
                    Entered ? _inside : item.Last?.Inside),
            }
            : null;

        /// <summary>A byte of it moved (<see cref="KeepsChannel"/>).</summary>
        public bool Moved { get; set; }

        /// <summary>The file there that it goes over, by its name there: a failure is told of that one, as the question was.</summary>
        public string? Over { get; set; }

        /// <summary>It is the file being copied that fails: told by its own name.</summary>
        public bool OfSource { get; set; }

        /// <summary>The channel it asked on last.</summary>
        public SftpClient? Channel { get; set; }

        /// <summary>What told it that the server does not answer (<see cref="LeaveIfSilent"/>).</summary>
        public Exception? Silence { get; set; }
    }

    /// <summary>From here on a failure is one of the file there with this name; null: of the item itself again.</summary>
    private static void FailsAs(string? there) => CurrentItem.Value?.Over = there;

    /// <summary>What fails now is the file that is read, whatever it goes over.</summary>
    private static void FailsOfSource() => CurrentItem.Value?.OfSource = true;

    /// <summary>For Try Again: once no file was at the item's place, one that is there later came meanwhile.</summary>
    private static void NoteThere(bool isThere)
    {
        if (!isThere)
        {
            CurrentItem.Value?.NothingThere = true;
        }
    }

    /// <summary>For Try Again, before the current folder is made: a server that is gone by the answer can have made it.</summary>
    private static void NoteMade() => CurrentItem.Value?.Made = true;

    private readonly Lock _channelGate = new();
    private readonly SemaphoreSlim _askOne = new(1, 1);
    private int _serverRequests;
    private int _mostAtOnce;
    private int _atOnce;

    /// <summary>What the small files under way ask for (<see cref="AsksFor"/>).</summary>
    private long _asked;
    private volatile bool _laneFailed;

    /// <summary>
    /// The batch's local deletes already sent to the Recycle Bin with an
    /// earlier item's chunk, and what each one's own turn does (vetting F-5, R3-1 to R3-4).
    /// </summary>
    private Dictionary<string, Recycled>? _recycled;

    /// <summary>Where the next chunk's search through the batch starts.</summary>
    private int _recycleScan;

    private readonly object _gate = new();
    private readonly Queue<Batch> _queue = new();
    private readonly SemaphoreSlim _confirmedSignal = new(0);
    private readonly CopyPace _pace = new();

    /// <summary>What the small files going up side by side have on the way.</summary>
    private readonly SharedPace _beside = new();
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _running;
    private volatile bool _stopped;

    /// <summary>When it was stopped (<see cref="StoppingFor"/>).</summary>
    private long _stoppedAt;
    private SftpClient? _copy;

    /// <summary>The channels the server stopped answering on; files that went beside the first to find out may still wait there.</summary>
    private readonly List<SftpClient> _silent = [];

    /// <summary>Why the server gave no channel. What goes on beside that one is told the same, and does not ask again.</summary>
    private ExceptionDispatchInfo? _noChannel;

    /// <summary>The server did not answer, or gave no channel: no file begins until those under way have ended (<see cref="EndSilence"/>).</summary>
    private volatile bool _unanswered;

    /// <summary>This channel's server refused to set the attributes of an open file and took them by name.</summary>
    private volatile bool _setsByName;

    /// <summary>This channel's server knows a new file only once it is closed (a cloud storage behind it).</summary>
    private volatile bool _knowsWhenClosed;

    /// <summary>The tab is closed: nothing keeps the PC awake any more, however long the end takes.</summary>
    private readonly CancellationTokenSource _closed = new();

    private Batch? _batch;
    private long _confirmed;

    /// <summary>When something last moved: a byte up or down, or an answer, which the next request shows (<see cref="IsQuiet"/>).</summary>
    private long _movedAt;

    /// <summary>When a byte of a file last moved.</summary>
    private long _byteAt;

    /// <summary>
    /// Whether no byte moved while an answer was waited for in vain, as it was when the silent channel was closed: after
    /// that nothing can move on it.
    /// </summary>
    private bool? _nothingMoved;

    /// <summary>How many files are being sent.</summary>
    private int _sending;

    /// <summary>The parts of files that had no answer (<see cref="RemovePartsLeftAsync"/>).</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _partsLeft = new();

    private DateTime _lastReport;
    private SynchronizationContext? _caller;
    private RunTotals _totals = new();
    private CancellationTokenSource? _asking;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    /// <summary>Done when nothing runs or waits any more: what was stopped has removed its parts by then.</summary>
    internal Task Idle
    {
        get
        {
            lock (_gate)
            {
                return _running ? _idle.Task : Task.CompletedTask;
            }
        }
    }

    /// <summary>A copy, move or delete runs or waits: what is added now, an edit too, comes after it.</summary>
    internal bool HoldsUpAnEdit
    {
        get
        {
            lock (_gate)
            {
                return _running && (_currentBatch is { ForEdit: false } || _queue.Any(batch => !batch.ForEdit));
            }
        }
    }

    /// <summary>For how long what was stopped has not ended yet; null when nothing is stopping.</summary>
    internal TimeSpan? StoppingFor
    {
        get
        {
            lock (_gate)
            {
                return _running && _stopped ? TimeSpan.FromMilliseconds(Environment.TickCount64 - _stoppedAt) : null;
            }
        }
    }

    /// <summary>At most five a second, on the caller's thread when there is one.</summary>
    public event Action<CopyProgress>? Progressed;

    /// <summary>
    /// Once, when the queue is empty: every batch since it was last empty but an
    /// edit's, which only <see cref="Add"/>'s caller hears of.
    /// </summary>
    public event Action<CopyReport>? Finished;

    /// <summary>Joins the queue; the task is done when these items are.</summary>
    public Task<CopyReport> Add(IReadOnlyList<CopyItem> items, CopyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var batch = new Batch(items, options ?? CopyOptions.None);
        Enqueue([batch]);
        return batch.Done.Task;
    }

    /// <summary>What did not come, once more: all of it in one run, which ends with one report.</summary>
    internal void AddAgain(IReadOnlyList<CopyAgain> again) => Enqueue([.. again.Select(copy => new Batch(copy.Items, copy.Options))]);

    private void Enqueue(Batch[] batches)
    {
        lock (_gate)
        {
            foreach (Batch batch in batches)
            {
                _queue.Enqueue(batch);
            }

            if (_running)
            {
                return;
            }

            _running = true;
            _stopped = false;
            _caller = SynchronizationContext.Current;
            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _ = Task.Run(RunAsync);
    }

    /// <summary>Every waiting batch ends with <c>Stopped</c>; the queue is emptied.</summary>
    public void Stop()
    {
        List<Batch> waiting;
        CancellationTokenSource? asking;
        Batch? running;
        lock (_gate)
        {
            MarkStopped();
            running = _currentBatch;
            asking = _asking;
            waiting = [.. _queue];
            _queue.Clear();
        }

        // Not Cancel: the copy would go on, and close its channel, on this thread.
        _ = asking?.CancelAsync();
        foreach (Batch batch in waiting)
        {
            batch.Stopped = true;
            Complete(batch);
        }

        if (running is not null && UsesServer(running))
        {
            _ = EndHeldAsync(running);
        }
    }

    /// <summary>Under <see cref="_gate"/>. A second Stop does not begin to count anew.</summary>
    private void MarkStopped()
    {
        if (!_stopped)
        {
            _stoppedAt = Environment.TickCount64;
        }

        _stopped = true;
    }

    /// <summary>
    /// A server that takes nothing more holds the copy's send for ever, and one that hangs its answers for a minute. A
    /// stopped copy that is not over in time, or that nothing moves in any more, loses its channel, which ends both; the
    /// clean-up opens another, and has as long.
    /// </summary>
    private async Task EndHeldAsync(Batch stopped)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                _ = await stopped.Done.Task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                if (clock.Elapsed > StopWait || (!_copiesThere && IsQuiet(StopQuiet)))
                {
                    HoldPlaces(stopped);
                    LeaveChannel();
                    CloseSilent();
                    Moved();
                    clock.Restart();
                }
            }
        }
    }

    /// <summary>Far longer than what is on the way takes (<see cref="CopyPace"/>); on a line slower still, the next copy goes on with the part.</summary>
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);

    /// <summary>A stopped copy in which nothing has moved for so long is held by the server: what was on the way has come, or does not come.</summary>
    private static readonly TimeSpan StopQuiet = TimeSpan.FromSeconds(5);

    /// <summary>Until when what was asked on a channel closed before its answers had their minute may still be done (<see cref="HoldPlaces"/>).</summary>
    private long _heldUntil;

    /// <summary>The server copies a block itself: it is silent until that is done, and well.</summary>
    private volatile bool _copiesThere;

    /// <summary>
    /// A server that only paused does later what was asked on a channel that is closed by then: a late rename would put the
    /// next copy's half file in place, a late delete take a new file away. So for the rest of the minute that an answer has,
    /// this queue writes nothing there, and no other tab writes where this one did.
    /// </summary>
    private void HoldPlaces(Batch? batch)
    {
        if (batch is null || !WritesThere(batch))
        {
            return;
        }

        long until = Interlocked.Read(ref _movedAt) + (long)RemoteFiles.AnswerWait.TotalMilliseconds;
        if (until > Interlocked.Read(ref _heldUntil))
        {
            Interlocked.Exchange(ref _heldUntil, until);
        }
    }

    private static bool WritesThere(Batch batch) =>
        batch.Items.Any(item => ItemUsesServer(item) && (item.Direction != CopyDirection.ToHere || item.Work != FileWork.Copy));

    private async Task WaitForPlacesAsync(Batch batch)
    {
        if (!WritesThere(batch))
        {
            return;
        }

        CopyItem first = batch.Items[0];
        var waited = Stopwatch.StartNew();
        while (!_stopped && _server.HasConnection && Environment.TickCount64 < Interlocked.Read(ref _heldUntil))
        {
            if ((int)waited.Elapsed.TotalSeconds is > 0 and int seconds)
            {
                Report(first.Entry.Name, first.ToFolder, 0, first.Entry.Size, first.Work, waited, waits: $"waiting for the server · {seconds} s");
            }

            await Task.Delay(250).ConfigureAwait(false);
            batch.BatchWatch.Restart(); // the wait is no part of its speed
        }
    }

    /// <summary>Stops, waits for the clean-up (at most 5 s), and closes the channel.</summary>
    public async Task CloseAsync()
    {
        _closed.Cancel();
        Stop();
        if (IsRunning)
        {
            try
            {
                await _idle.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The copy did not end in 5 s; closing the channel below ends it.
                HoldPlaces(_batch);
            }
        }

        try
        {
            await Task.Run(DropChannel).WaitAsync(Session.CloseWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A server that takes nothing holds the close too: it ends with the connection.
        }
    }

    /// <summary>
    /// The tab's connection was made again: server batches end stopped; this PC's batches go on.
    /// Only the panes' channel was opened again on a connection that is there: every batch goes on.
    /// </summary>
    public async Task ReattachAsync(RemoteFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var stopped = new List<Batch>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Batch? runningServer;
        lock (_gate)
        {
            if (ReferenceEquals(_server, files))
            {
                return;
            }

            if (_server.SharesConnection(files))
            {
                if (_currentBatch is { Server: not null } running)
                {
                    running.Server = files;
                }

                _server = files;
                return;
            }

            _serverReady = gate;
            runningServer = _currentBatch is { } current && UsesServer(current) ? current : null;
            if (runningServer is not null)
            {
                runningServer.Stopped = true;
                MarkStopped();
                _ = _asking?.CancelAsync();
            }

            int waiting = _queue.Count;
            for (int i = 0; i < waiting; i++)
            {
                Batch batch = _queue.Dequeue();
                if (UsesServer(batch))
                {
                    batch.Stopped = true;
                    stopped.Add(batch);
                }
                else
                {
                    _queue.Enqueue(batch);
                }
            }
        }

        foreach (Batch batch in stopped)
        {
            Complete(batch);
        }

        if (runningServer is not null)
        {
            try
            {
                await runningServer.Done.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The channel is dropped below, which ends the old server copy.
            }
        }

        // The close waits for the server: not on the window's thread, which may have called.
        await Task.Run(DropChannel).ConfigureAwait(false);
        lock (_gate)
        {
            _server = files;
            gate.TrySetResult();
        }
    }

    private async Task RunAsync()
    {
        using var paceStop = new CancellationTokenSource();
        try
        {
            _ = KeepAwakeAsync(paceStop.Token);
            RemoteFiles? measured = null;
            while (true)
            {
                Batch? batch;
                Task? gate = null;
                lock (_gate)
                {
                    if (_queue.Count == 0)
                    {
                        batch = null;
                    }
                    else if (UsesServer(_queue.Peek()) && !_serverReady.Task.IsCompleted)
                    {
                        batch = null;
                        gate = _serverReady.Task;
                    }
                    else
                    {
                        if (_stopped)
                        {
                            // These were added after Stop: they run.
                            _stopped = false;
                        }

                        batch = _queue.Dequeue();
                        if (UsesServer(batch))
                        {
                            batch.Server = _server;
                        }

                        batch.Began = true;
                        _currentBatch = batch;
                    }
                }

                if (gate is not null)
                {
                    await gate.ConfigureAwait(false);
                    continue;
                }

                if (batch is null)
                {
                    break;
                }

                Batch running = batch;
                try
                {
                    if (running.Server is { } files && files != measured && measured?.SharesConnection(files) != true)
                    {
                        // One round trip before the first byte: the copy starts at the
                        // connection's pace, not at the most, nor at the last run's or, after a
                        // reconnect, the old connection's.
                        _pace.Forget();
                        await PingAsync().ConfigureAwait(false);
                        if (measured is null)
                        {
                            _pace.Start(() => _server.PingAsync(), paceStop.Token);
                        }

                        measured = files;
                    }

                    if (!await RunBatchAsync(running).ConfigureAwait(false))
                    {
                        bool sameServer;
                        lock (_gate)
                        {
                            sameServer = ReferenceEquals(_server, running.Server);
                        }

                        if (sameServer)
                        {
                            var stopped = new List<Batch>();
                            lock (_gate)
                            {
                                int waiting = _queue.Count;
                                for (int i = 0; i < waiting; i++)
                                {
                                    Batch next = _queue.Dequeue();
                                    if (UsesServer(next))
                                    {
                                        next.Stopped = true;
                                        stopped.Add(next);
                                    }
                                    else
                                    {
                                        _queue.Enqueue(next);
                                    }
                                }
                            }

                            foreach (Batch next in stopped)
                            {
                                // An edit's caller sends it again itself.
                                if (!next.ForEdit)
                                {
                                    next.LeaveFrom(PathOf(next.Items[0]), WhyLeft(running));
                                    foreach (CopyItem item in next.Items)
                                    {
                                        AddLeft(item, next);
                                    }
                                }

                                Complete(next);
                            }
                        }
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_currentBatch, running))
                        {
                            _currentBatch = null;
                        }
                    }
                }
            }
        }
        finally
        {
            paceStop.Cancel();
            DropChannel();
            bool again;
            CopyReport report;
            lock (_gate)
            {
                again = _queue.Count > 0;
                report = _totals.ToReport();
                if (!again)
                {
                    _totals = new RunTotals();
                    _running = false;
                }
            }

            if (again)
            {
                // A batch was added while the clean-up ran: it runs now, on the fresh channel.
                _ = Task.Run(RunAsync);
            }
            else
            {
                _idle.TrySetResult();
                if (_caller is { } caller)
                {
                    // After every progress post, so the summary is the last word.
                    caller.Post(_ => Finished?.Invoke(report), null);
                }
                else
                {
                    Finished?.Invoke(report);
                }
            }
        }
    }

    /// <summary>
    /// Keeps the PC from going to sleep by itself while the copy gets on, and not for one that waits: for an answer to a
    /// question, for the connection, for a server that says nothing.
    /// </summary>
    private async Task KeepAwakeAsync(CancellationToken ended)
    {
        using var until = CancellationTokenSource.CreateLinkedTokenSource(ended, _closed.Token);
        using var awake = new AwakeRequest("copying files") { Stands = true };
        try
        {
            while (true)
            {
                await Task.Delay(AwakeLook, until.Token).ConfigureAwait(false);
                awake.Stands = !IsQuiet(AwakeQuiet);
            }
        }
        catch (OperationCanceledException)
        {
            // The copy is over, or its tab closed.
        }
    }

    private static readonly TimeSpan AwakeLook = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan AwakeQuiet = TimeSpan.FromMinutes(2);

    private async Task<bool> RunBatchAsync(Batch batch)
    {
        var asking = new CancellationTokenSource();
        lock (_gate)
        {
            _asking = asking;
        }

        try
        {
            // The deletes after a synchronise's copies are no part of what is copied.
            List<CopyItem> counted = batch.DeletesWait ? [.. batch.Items.Where(item => item.Work != FileWork.Delete)] : batch.Items;
            bool allFiles = counted.All(item => item.Entry.Kind == FileKind.File);
            if (allFiles)
            {
                batch.SetCount(counted.Count, FileEntry.TotalSize(counted.Select(item => item.Entry)));
            }
            else if (batch.Items.Any(item => item.Work != FileWork.Delete))
            {
                // The copy starts at once; the tree is counted alongside it
                // (PLAN.md 7.1), so the line can show a total once it is known.
                batch.Listing = Task.Run(() => ListBatchAsync(batch, batch.ListingStop.Token));
            }

            _batch = batch;
            _recycled = null;
            _recycleScan = 0;
            await WaitForPlacesAsync(batch).ConfigureAwait(false);
            _ = await CopyAllAsync(batch.Items, batch, asking.Token).ConfigureAwait(false);
            await RemovePartsLeftAsync(batch).ConfigureAwait(false);
            if (_stopped || batch.LeftSome)
            {
                batch.Stopped = true;
            }

            Complete(batch);
            return !batch.Gone;
        }
        finally
        {
            if (!batch.Done.Task.IsCompleted)
            {
                // Something nobody expected ended it: whoever waits for it must not wait for ever.
                batch.Stopped = true;
                Complete(batch);
            }

            batch.ListingStop.Cancel();
            _batch = null;
            lock (_gate)
            {
                if (ReferenceEquals(_asking, asking))
                {
                    _asking = null;
                }
            }
        }
    }

    /// <summary>
    /// Copies the items in order. A small file (<see cref="SmallFile"/>) goes on
    /// beside up to <see cref="Lanes"/> others on the copy channel, where a
    /// folder of small files spends its time on round trips; anything else
    /// waits for them first, so a folder, a link or a big file keeps its place
    /// (PLAN.md 7.1). False when the connection is gone, or the batch is given up:
    /// then the first one left is named.
    /// </summary>
    private async Task<bool> CopyAllAsync(IEnumerable<CopyItem> items, Batch batch, CancellationToken askToken)
    {
        CurrentItem.Value?.Entered = true;
        var lanes = new LaneSet();
        bool alive = true;
        bool left = false;
        int index = 0;
        foreach (CopyItem item in items)
        {
            if (left)
            {
                AddLeft(item, batch);
                continue;
            }

            if (_stopped)
            {
                break;
            }

            int at = index++;
            bool small = IsSmall(item);
            long asks = small ? AsksFor(item) : 0;
            if (asks > 0 && !HasRoomFor(asks) && StaysHere(item, batch))
            {
                asks = 0;
            }

            if (!small)
            {
                alive &= await SettleAsync(lanes, batch, askToken).ConfigureAwait(false);
            }
            else
            {
                while (alive && !_stopped && !_unanswered && lanes.Running.Count > 0 && (lanes.Running.Count >= Lanes || !HasRoomFor(asks)))
                {
                    // Room can come with the next bytes, before one of them ends.
                    bool full = lanes.Running.Count >= Lanes;
                    Task<Task<LaneEnd>> first = Task.WhenAny(lanes.Running);
                    await WaitForLanesAsync(first, full ? null : () => _stopped || _unanswered || HasRoomFor(asks)).ConfigureAwait(false);
                    if (!first.IsCompleted)
                    {
                        break;
                    }

                    Task<LaneEnd> done = await first.ConfigureAwait(false);
                    lanes.Running.Remove(done);
                    alive = lanes.Took(await done.ConfigureAwait(false));
                }
            }

            if (alive && _unanswered)
            {
                // Sent after one that is not answered, it would wait out its minute behind it.
                alive = await EndLanesAsync(lanes, batch).ConfigureAwait(false);
            }

            if (_stopped)
            {
                break;
            }

            if (batch.GivesUp)
            {
                // First those that still waited for their question.
                _ = await SettleAsync(lanes, batch, askToken).ConfigureAwait(false);
                batch.LeaveFrom(PathOf(item), WhyLeft(batch));
                AddLeft(item, batch);
                left = true;
                continue;
            }

            if (small)
            {
                Interlocked.Add(ref _asked, asks);
                lanes.Running.Add(Task.Run(() => CopyInLaneAsync(at, item, asks, batch, askToken)));
            }
            else
            {
                alive = await CopyEntryAsync(item, batch, askToken).ConfigureAwait(false);
            }
        }

        bool settled = await SettleAsync(lanes, batch, askToken).ConfigureAwait(false);
        return alive && settled && !batch.LeftSome;
    }

    /// <summary>Nobody tried it this time: Try Again does, with what is known of it from before.</summary>
    private static void AddLeft(CopyItem item, Batch batch) =>
        AddNotCome(item with { Last = item.Last ?? new LastTime(Looked: false, null, Made: false, null) }, CurrentItem.Value, batch);

    private static void AddNotCome(CopyItem item, ItemState? folder, Batch batch)
    {
        if (item.Work == FileWork.Delete || item.Passing)
        {
            return;
        }

        if (folder is null)
        {
            batch.AddNotCome(item);
        }
        else
        {
            folder.AddInside(item);
        }
    }

    /// <summary>Why nobody tries the rest of a batch.</summary>
    private string WhyLeft(Batch batch) => !batch.Gone ? "the server does not answer" : _server.HasConnection ? Session.FilesClosed : ConnectionLost;

    /// <summary>What a small file from the server has on the way at a time, at least.</summary>
    private static long AsksFor(CopyItem item) => item.Direction == CopyDirection.ToHere ? Math.Min(item.Entry.Size, ReadBlock) : 0;

    /// <summary>Whether it is here already and, by its time in the list, is not copied.</summary>
    private static bool StaysHere(CopyItem item, Batch batch)
    {
        // The server chose the name: one that is no plain file name here leads elsewhere.
        string name = item.ToName ?? item.Entry.Name;
        if ((!batch.SkipAll && !batch.OverwriteOlder) || FileNames.WindowsProblem(name) is not null)
        {
            return false;
        }

        string here = Path.Combine(item.ToFolder, name);
        try
        {
            return File.Exists(here) && (batch.SkipAll || !IsNewer(item.Entry.Changed, SeenHere(here).Changed));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // gone at this moment: what comes of it is that file's own
        }
    }

    /// <summary>
    /// Size and time of a file here that a copy may go over, for the question and <c>Overwrite Older</c>: of a link those
    /// of the file it leads to, or its own when that cannot be told.
    /// </summary>
    private static (long Size, DateTime Changed) SeenHere(string path)
    {
        var file = new FileInfo(path);
        try
        {
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true } target)
            {
                file = target;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return (file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// Whether a small file may go beside the others. It waits behind what they asked for: on a slow line that is longer
    /// than an answer is waited for, and all would fail, so there they go one or two at a time.
    /// </summary>
    private bool HasRoomFor(long asks) => Interlocked.Read(ref _asked) + asks <= Math.Max(2 * ReadBlock, 15 * _pace.PerSecond);

    /// <summary>Where an item comes from, in full.</summary>
    private string PathOf(CopyItem item) => item.Direction is CopyDirection.ToHere or CopyDirection.OnServer
        ? _server.Join(item.FromFolder, item.Entry.Name)
        : Path.Combine(item.FromFolder, item.Entry.Name);

    /// <summary>
    /// Waits for small files under way. An answer is waited for a minute, but a send that the server does not take waits
    /// for ever, and holds up all others on the channel: that is closed when nothing has moved for as long. Once one of
    /// them had no answer a short while is enough, as the others were asked at about the same time; a server that answers
    /// side by side goes on with them, however long they take.
    /// </summary>
    private async Task WaitForLanesAsync(Task lanes, Func<bool>? enough = null)
    {
        while (!lanes.IsCompleted && enough?.Invoke() != true)
        {
            try
            {
                await lanes.WaitAsync(TimeSpan.FromMilliseconds(enough is null ? 1000 : 100)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (!_unanswered && Volatile.Read(ref _sending) > 0 && IsQuiet(RemoteFiles.AnswerWait))
                {
                    LeaveChannel();
                }

                if (_unanswered && IsQuiet(StopWait))
                {
                    CloseSilent();
                }
            }
        }
    }

    /// <summary>Whether nothing has moved for so long.</summary>
    private bool IsQuiet(TimeSpan time) => Environment.TickCount64 - Interlocked.Read(ref _movedAt) > time.TotalMilliseconds;

    private void Moved() => Interlocked.Exchange(ref _movedAt, Environment.TickCount64);

    /// <summary>
    /// Waits for the small files in flight; a failed one's channel is dropped
    /// now that none uses it, and so are those the server stopped answering on.
    /// </summary>
    private async Task<bool> EndLanesAsync(LaneSet lanes, Batch batch)
    {
        bool alive = true;
        if (lanes.Running.Count > 0)
        {
            Task<LaneEnd[]> all = Task.WhenAll(lanes.Running);
            await WaitForLanesAsync(all).ConfigureAwait(false);
            foreach (LaneEnd end in await all.ConfigureAwait(false))
            {
                alive &= lanes.Took(end);
            }

            lanes.Running.Clear();
        }

        EndSilence(batch);
        if (_laneFailed)
        {
            _laneFailed = false;
            DropChannel();
        }

        return alive;
    }

    /// <summary>
    /// Waits for the small files in flight. Then the files that met one already there are
    /// copied one at a time, in their order, each asking as a lone file would, or named as left when the batch gives up.
    /// </summary>
    private async Task<bool> SettleAsync(LaneSet lanes, Batch batch, CancellationToken askToken)
    {
        bool alive = await EndLanesAsync(lanes, batch).ConfigureAwait(false);
        foreach ((int _, CopyItem item) in lanes.TakeAsideInOrder())
        {
            if (_stopped)
            {
                break;
            }

            if (batch.GivesUp)
            {
                batch.Leave(item.Within + item.Entry.Name, WhyLeft(batch));
                AddLeft(item, batch);
                continue;
            }

            alive = await CopyEntryAsync(item, batch, askToken).ConfigureAwait(false);
        }

        return alive;
    }

    private async Task<LaneEnd> CopyInLaneAsync(int at, CopyItem item, long asks, Batch batch, CancellationToken askToken)
    {
        InLane.Value = true;
        int now = Interlocked.Increment(ref _atOnce);
        int most;
        while ((most = Volatile.Read(ref _mostAtOnce)) < now && Interlocked.CompareExchange(ref _mostAtOnce, now, most) != most)
        {
        }

        try
        {
            return new LaneEnd(at, item, await CopyEntryAsync(item, batch, askToken).ConfigureAwait(false), Aside: false);
        }
        catch (AskInOrderException)
        {
            return new LaneEnd(at, item, Alive: true, Aside: true);
        }
        finally
        {
            Interlocked.Decrement(ref _atOnce);
            Interlocked.Add(ref _asked, -asks);
        }
    }

    /// <summary>How a small file's lane ended: alive or the connection gone, or stepped aside to be asked about in order.</summary>
    private sealed record LaneEnd(int At, CopyItem Item, bool Alive, bool Aside);

    /// <summary>The small files of one <see cref="CopyAllAsync"/>: in flight, and stepped aside.</summary>
    private sealed class LaneSet
    {
        private readonly List<(int At, CopyItem Item)> _aside = [];

        public List<Task<LaneEnd>> Running { get; } = [];

        /// <summary>Notes a lane's end; false when the connection is gone.</summary>
        public bool Took(LaneEnd end)
        {
            if (end.Aside)
            {
                _aside.Add((end.At, end.Item));
            }

            return end.Alive;
        }

        public List<(int At, CopyItem Item)> TakeAsideInOrder()
        {
            List<(int At, CopyItem Item)> aside = [.. _aside.OrderBy(entry => entry.At)];
            _aside.Clear();
            return aside;
        }
    }

    /// <summary>A small file in a lane met a file that is there: it is asked about in order instead.</summary>
    private sealed class AskInOrderException() : Exception("asked in order");

    /// <summary>
    /// The biggest file on the server whose rename took less than a second; 0 after one that took longer. Some servers copy
    /// a file for it: one more than four times as big goes alone, or each would wait behind the others for longer than an
    /// answer may take.
    /// </summary>
    private long _quickRename;

    private bool IsSmall(CopyItem item) =>
        item.Work is FileWork.Copy or FileWork.Move && item.Entry.Kind == FileKind.File &&
        item.Entry.Size <= (item is { Work: FileWork.Move, Direction: CopyDirection.OnServer, ByCopy: false }
            ? Math.Clamp(4 * Interlocked.Read(ref _quickRename), SmallFile, SmallRename)
            : SmallFile);

    /// <summary>
    /// A folder's entries as items, in order; a link, a pipe or a device inside a copied folder is skipped. In a synchronise's
    /// folder (<paramref name="seen"/>) what its list left out is not a problem again, and nothing may be
    /// there yet where the others go.
    /// </summary>
    private static IEnumerable<CopyItem> ChildItems(IReadOnlyList<FileEntry> children, Batch batch, SeenThere? seen, Func<FileEntry, CopyItem> item)
    {
        string within = CurrentItem.Value?.Item.Inside ?? string.Empty;
        foreach ((FileEntry listed, LastTime? last) in ToCopy(children))
        {
            FileEntry child = seen is null ? listed : listed.AsItIs;
            if (seen?.Inside?.LeavesOut(child) == true)
            {
                continue;
            }

            if (seen is not null && child.Kind != FileKind.Folder && IsPartName(child.Name))
            {
                // Said, but no reason to keep the deletes back. It was counted, so it is done with.
                batch.NextFile();
                batch.AddDone(child.Size);
                batch.AddLeftOut();
                continue;
            }

            if (!batch.Filter.Takes(child.Name, child.Kind == FileKind.Folder))
            {
                batch.AddLeftOut();
                continue;
            }

            if (child.Kind is FileKind.Link or FileKind.Other)
            {
                batch.Skipped.AddNamed(new CopyProblem(within + child.Name, child.Kind == FileKind.Link ? "a link" : "not a file"));
                continue;
            }

            yield return item(child) with
            {
                JustListed = true,
                Within = within,
                Seen = seen is null ? null : new SeenThere(null, seen.Inside?.Folders.GetValueOrDefault(child.Name)),
                Last = last,
            };
        }
    }

    /// <summary>
    /// What of the current folder's entries is to be copied: all of them, or, for Try Again, what did not come of a folder
    /// that was gone into. One that is gone since is as it was listed then, so that its own copy says so.
    /// </summary>
    private static IEnumerable<(FileEntry Entry, LastTime? Last)> ToCopy(IReadOnlyList<FileEntry> children)
    {
        if (CurrentItem.Value?.Item.Last?.Inside is not { } inside)
        {
            return children.Select(child => (child, (LastTime?)null));
        }

        var now = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        foreach (FileEntry child in children)
        {
            now[child.Name] = child;
        }

        return inside.Select(item => (now.GetValueOrDefault(item.Entry.Name, item.Entry), item.Last));
    }

    /// <summary>Why a file whose name ends as a part's is neither copied nor synchronised.</summary>
    internal const string PartOfCopy = "a part of a copy that is not whole";

    internal static bool IsPartName(string name) => name.EndsWith(".shh-part", StringComparison.OrdinalIgnoreCase);

    private void Complete(Batch batch)
    {
        CopyReport report = batch.Report();
        if (!batch.ForEdit)
        {
            lock (_gate)
            {
                _totals.Add(report);
            }
        }

        batch.Done.TrySetResult(report);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Every exception is one file's failure; the rest of its folder goes on (PLAN.md 7.1).")]
    private async Task<bool> CopyEntryAsync(CopyItem item, Batch batch, CancellationToken askToken)
    {
        // Every file of the batch, at any depth, counts once, whatever its outcome;
        // the progress line's "file N" and "so far" come from here (PLAN.md 7.1).
        bool file = item.Work != FileWork.Delete && item.Entry.Kind != FileKind.Folder;
        if (file)
        {
            batch.NextFile();
        }

        bool stepsAside = false;
        int silences = batch.Silences;
        var state = new ItemState(item, CurrentItem.Value);
        CurrentItem.Value = state;
        try
        {
            if (item.NotRead is { } notRead)
            {
                (notRead.Skipped ? batch.Skipped : batch.Failed).Add(new CopyProblem(item.Entry.Name, notRead.Reason));
                return true;
            }

            if ((item.Direction is CopyDirection.ToServer or CopyDirection.OnThisPc) && FileNames.WindowsProblem(item.Entry.Name) is { } problem)
            {
                batch.Skipped.Add(new CopyProblem(item.Entry.Name, problem));
                return true;
            }

            if (item.Gone && !File.Exists(PathOf(item)))
            {
                batch.Failed.Add(new CopyProblem(item.Entry.Name, "it is not there any more · 7-Zip, for one, takes a file away as soon as it is dropped"));
                return true;
            }

            if (item.Work == FileWork.Delete)
            {
                if (batch.MayDelete())
                {
                    await DeleteEntryAsync(item, batch, askToken).ConfigureAwait(false);
                }

                return true;
            }

            if (IsOwnPartName(item, batch))
            {
                return true;
            }

            if (item.Entry.Kind != FileKind.Folder && IsPartName(item.ToName ?? item.Entry.Name))
            {
                // The copy of its neighbour writes and removes that name itself, and a cut one goes on behind what is in it.
                batch.Skipped.Add(new CopyProblem(item.Entry.Name, IsPartName(item.Entry.Name) ? PartOfCopy : "a name that ends in .shh-part is the copy's own"));
                return true;
            }

            if (item.Direction == CopyDirection.OnServer && !await GuardOnServerAsync(item, batch).ConfigureAwait(false))
            {
                return true;
            }

            if (item.Direction == CopyDirection.OnThisPc && !GuardOnThisPc(item, batch))
            {
                return true;
            }

            if (item.Direction is CopyDirection.ToHere or CopyDirection.ToServer && !await GuardAcrossSidesAsync(item, batch).ConfigureAwait(false))
            {
                return true;
            }

            if (item.Work == FileWork.Move)
            {
                await MoveEntryAsync(item, batch, askToken).ConfigureAwait(false);
                return true;
            }

            // A folder that the last time made, or went into, is there by now: what is still to come looks for itself.
            if (item.Seen is not null && item.Last is null or { Made: false, Inside: null })
            {
                string toName = item.ToName ?? item.Entry.Name;
                if (item.Direction is CopyDirection.ToServer or CopyDirection.OnServer)
                {
                    await EnsureAsSeenAsync(item.Seen, remote: true, _server.Join(item.ToFolder, toName), askToken).ConfigureAwait(false);
                }
                else if (FileNames.WindowsProblem(toName) is null)
                {
                    await EnsureAsSeenAsync(item.Seen, remote: false, Path.Combine(item.ToFolder, toName), askToken).ConfigureAwait(false);
                }
            }

            if (item.Direction == CopyDirection.ToHere)
            {
                await CopyToHereAsync(item, batch, FileWork.Copy, item.Ask, askToken).ConfigureAwait(false);
            }
            else if (item.Direction == CopyDirection.ToServer)
            {
                await CopyToServerAsync(item, batch, FileWork.Copy, item.Ask, askToken).ConfigureAwait(false);
            }
            else if (item.Direction == CopyDirection.OnServer)
            {
                await CopyOnServerAsync(item, batch, askToken).ConfigureAwait(false);
            }
            else
            {
                await CopyOnThisPcAsync(item, batch, askToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (AskInOrderException)
        {
            // Nothing was written: the file is copied again, in order, after the
            // small files in flight, and counted then (CopyAllAsync).
            stepsAside = true;
            if (file)
            {
                batch.PreviousFile();
            }

            throw;
        }
        catch (OperationCanceledException) when (askToken.IsCancellationRequested && !state.Moved)
        {
            // Stopped before a byte of it moved, and not failed.
            return true;
        }
        catch (Exception ex)
        {
            string name = state.Over is { } there && (!state.OfSource || ex is IncompleteCopyException) ? there : item.Entry.Name;
            bool silent = IsSilence(ex);
            batch.Failed.Add(new CopyProblem(name, NameRefused(ex, item, state.Moved) ?? ReasonOf(ex)));
            if (silent)
            {
                LeaveIfSilent(ex);
            }
            else if (!KeepsChannel(ex, item) || state.Moved)
            {
                if (InLane.Value)
                {
                    // The other lanes are using the channel: it is dropped when they are done.
                    _laneFailed = true;
                }
                else
                {
                    DropChannel();
                }
            }

            if (!IsGone(ex, item))
            {
                return true;
            }

            batch.Gone = true;
            return false;
        }
        finally
        {
            if (file && !stepsAside)
            {
                batch.AddDone(item.Entry.Size);
            }

            if (!stepsAside && state.NotCome() is { } notCome)
            {
                AddNotCome(notCome, state.Folder, batch);
            }

            if (state is { Channel: not null, Silence: null } && batch.Silences == silences)
            {
                // Whatever became of it, or of what is in it: the server answered. After Stop nothing else may tell that.
                Moved();
                batch.Answered();
            }

            if (!InLane.Value)
            {
                EndSilence(batch);
            }
        }
    }

    private async Task MoveEntryAsync(CopyItem item, Batch batch, CancellationToken askToken)
    {
        if (item.Direction == CopyDirection.OnServer && !item.ByCopy)
        {
            await MoveOnServerAsync(item, batch, askToken).ConfigureAwait(false);
            return;
        }

        if (item.Direction == CopyDirection.OnServer && item.ByCopy)
        {
            await CopyOnServerAsync(item, batch, askToken).ConfigureAwait(false);
            return;
        }

        if (await FreshKindAsync(item).ConfigureAwait(false) == FileKind.Link)
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "a link"));
            return;
        }

        if (item.Direction == CopyDirection.ToHere)
        {
            await CopyToHereAsync(item, batch, FileWork.Move, item.Ask, askToken).ConfigureAwait(false);
        }
        else if (item.Direction == CopyDirection.ToServer)
        {
            await CopyToServerAsync(item, batch, FileWork.Move, item.Ask, askToken).ConfigureAwait(false);
        }
        else if (item.Direction == CopyDirection.OnThisPc)
        {
            await MoveOnThisPcAsync(item, batch, askToken).ConfigureAwait(false);
        }
        else
        {
            throw new NotSupportedException("unknown copy direction");
        }
    }

    /// <summary>The entry's kind now: the list that chose it can be old.</summary>
    private async Task<FileKind> FreshKindAsync(CopyItem item)
    {
        if (item.Direction == CopyDirection.ToHere)
        {
            SftpFileAttributes? attributes = await RemoteAttributesAsync(_server.Join(item.FromFolder, item.Entry.Name)).ConfigureAwait(false);
            return attributes is null
                ? item.Entry.Kind
                : attributes.IsSymbolicLink ? FileKind.Link : attributes.IsDirectory ? FileKind.Folder : FileKind.File;
        }

        if (item.Direction == CopyDirection.OnServer)
        {
            SftpFileAttributes? attributes = await RemoteAttributesAsync(_server.Join(item.FromFolder, item.Entry.Name)).ConfigureAwait(false);
            return attributes is null
                ? item.Entry.Kind
                : attributes.IsSymbolicLink ? FileKind.Link : attributes.IsDirectory ? FileKind.Folder : attributes.IsRegularFile ? FileKind.File : FileKind.Other;
        }

        return LocalFiles.Entry(Path.Combine(item.FromFolder, item.Entry.Name))?.Kind ?? item.Entry.Kind;
    }

    private async Task DeleteEntryAsync(CopyItem item, Batch batch, CancellationToken stop)
    {
        bool remote = item.Direction switch
        {
            CopyDirection.ToHere => true,
            CopyDirection.ToServer => false,
            _ => throw new NotSupportedException("a delete's direction names where the item is"),
        };
        string path = remote ? _server.Join(item.FromFolder, item.Entry.Name) : Path.Combine(item.FromFolder, item.Entry.Name);
        Recycled? earlier = !remote && _recycled is not null && _recycled.Remove(path, out Recycled found) ? found : null;
        if (earlier == Recycled.Counted)
        {
            // It went with an earlier item's chunk and was counted then.
            return;
        }

        Report(item.Entry.Name, string.Empty, 0, 0, FileWork.Delete, Stopwatch.StartNew());
        if (item.Seen is not null)
        {
            try
            {
                await EnsureAsSeenAsync(item.Seen, remote, path, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_stopped)
            {
                return;
            }
        }

        if (remote)
        {
            bool told = false;
            try
            {
                await RemoteDelete.RunAsync(
                    Channel(),
                    path,
                    item.Entry.Name,
                    item.Entry.Kind == FileKind.Folder,
                    ex => IsGone(ex) || IsSilence(ex), // else each name in it would wait out its minute
                    (name, ex) =>
                    {
                        told |= name == item.Entry.Name;
                        batch.Failed.Add(new CopyProblem(name, OneLine(RemoteFiles.WhyNot(name, ex))));
                    },
                    stop,
                    item.Seen?.Inside,
                    Moved).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The last ones asked for may still be under way, and a late one would take a new file away. A server that
                // answers in order, as OpenSSH does, has done them when it answers this; without an answer the places are held.
                try
                {
                    _ = await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
                }
                catch (SftpException)
                {
                }

                return;
            }

            if (_stopped)
            {
                return;
            }

            try
            {
                _ = await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException)
            {
                await MarkWholeAsync(path, batch).ConfigureAwait(false);
                if (!told)
                {
                    batch.AddDeleted();
                }

                return;
            }

            if (!told)
            {
                batch.Failed.Add(new CopyProblem(item.Entry.Name, "not deleted"));
            }

            return;
        }

        if (earlier == Recycled.Declined)
        {
            batch.Failed.Add(new CopyProblem(item.Entry.Name, RecycleBin.Declined));
            return;
        }

        if (LocalFiles.Entry(path) is { Kind: FileKind.Link })
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path);
                }
                else
                {
                    File.Delete(path);
                }

                batch.AddDeleted();
            }
            catch (Exception ex)
            {
                batch.Failed.Add(new CopyProblem(item.Entry.Name, OneLine(ex.Message)));
            }

            return;
        }

        if (earlier is null && await RecycleChunkAsync(item, path, batch).ConfigureAwait(false))
        {
            return;
        }

        // The item's own call, as before the chunks: an item gone before its
        // chunk, one a failed chunk left, or one alone.
        string? reason = await RecycleBin.SendAsync(path, Owner).ConfigureAwait(false);
        if (reason is null)
        {
            batch.AddDeleted();
        }
        else
        {
            batch.Failed.Add(new CopyProblem(item.Entry.Name, reason));
        }
    }

    /// <summary>
    /// Sends this item and up to <see cref="RecycleChunk"/> − 1 of the batch's
    /// next local deletes to the Recycle Bin in one shell operation (vetting
    /// F-5). Only items the per-item path would send go: a name Windows cannot
    /// hold is left out (the shell would take <c>foo.</c> for <c>foo</c>), and so
    /// is one that is a link now or is gone. Stop is checked between chunks, as
    /// it was between items. Each item is counted by whether it is gone after
    /// the call; one still there gets its own call on its turn, with its own
    /// reason and its own question. True when this item's result is recorded.
    /// </summary>
    private async Task<bool> RecycleChunkAsync(CopyItem item, string path, Batch batch)
    {
        int at = -1;
        for (int i = _recycleScan; i < batch.Items.Count; i++)
        {
            if (ReferenceEquals(batch.Items[i], item))
            {
                at = i;
                break;
            }
        }

        if (at < 0 || !Recyclable(item, path))
        {
            return false;
        }

        var chunk = new List<string> { path };
        var taken = new HashSet<string>(StringComparer.Ordinal) { path };
        int next = at + 1;
        for (; next < batch.Items.Count && chunk.Count < RecycleChunk; next++)
        {
            CopyItem other = batch.Items[next];
            if (other.Work != FileWork.Delete || other.Direction != CopyDirection.ToServer)
            {
                continue;
            }

            string otherPath = Path.Combine(other.FromFolder, other.Entry.Name);
            if (Recyclable(other, otherPath) && taken.Add(otherPath))
            {
                chunk.Add(otherPath);
            }
        }

        _recycleScan = next;
        if (chunk.Count == 1)
        {
            // Alone: the item's own call.
            return false;
        }

        string? reason = await RecycleBin.SendManyAsync(chunk, Owner).ConfigureAwait(false);
        _recycled ??= new(StringComparer.Ordinal);
        bool declinedOne = false;
        Recycled? mine = null;
        for (int i = 0; i < chunk.Count; i++)
        {
            string sent = chunk[i];
            Recycled outcome;
            if (RecycleBin.Went(sent, reason))
            {
                batch.AddDeleted();
                outcome = Recycled.Counted;
            }
            else if (reason == RecycleBin.Declined && !declinedOne)
            {
                // The shell asked and was told no: the first item still there is the
                // one asked about; the others ask again on their own turns.
                declinedOne = true;
                outcome = Recycled.Declined;
            }
            else
            {
                outcome = Recycled.OwnCall;
            }

            if (i == 0)
            {
                mine = outcome;
            }
            else
            {
                _recycled[sent] = outcome;
            }
        }

        if (mine == Recycled.Declined)
        {
            batch.Failed.Add(new CopyProblem(item.Entry.Name, RecycleBin.Declined));
        }

        return mine != Recycled.OwnCall;
    }

    /// <summary>
    /// Throws unless the place is as a synchronise's list showed it: the same file, a folder that holds
    /// the same at every depth, or nothing at all. Other work (<see langword="null"/>) is not looked at.
    /// </summary>
    private async Task EnsureAsSeenAsync(SeenThere? seen, bool remote, string path, CancellationToken stop)
    {
        if (seen is null)
        {
            return;
        }

        FileEntry? now = !remote ? LocalFiles.Entry(path)
            : await RemoteAttributesAsync(path).ConfigureAwait(false) is { } found ? SeenFolder.EntryOf(string.Empty, found)
            : null;
        bool same = seen.Entry switch
        {
            null => now is null,
            { Kind: FileKind.Folder } => now?.Kind == FileKind.Folder && seen.Inside is { } inside &&
                await inside.IsStillAsync(remote ? Channel() : null, path, stop).ConfigureAwait(false),
            { } was => SeenFolder.IsSameFile(was, now),
        };
        if (!same)
        {
            throw new IOException(ChangedMeanwhile);
        }
    }

    /// <summary>What the per-item path would send to the Recycle Bin (vetting R3-1).</summary>
    internal static bool Recyclable(CopyItem item, string path)
    {
        if (FileNames.WindowsProblem(item.Entry.Name) is not null)
        {
            return false;
        }

        try
        {
            // A synchronise's file goes along only while it is the one its list showed, and its folder goes
            // alone, right after everything in it was looked at.
            return LocalFiles.Entry(path) is { Kind: not FileKind.Link } now &&
                (item.Seen is not { } seen || (seen.Entry is { } was && SeenFolder.IsSameFile(was, now)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>What a local delete's own turn does after an earlier item's chunk sent it.</summary>
    private enum Recycled
    {
        /// <summary>Gone, and counted with the chunk.</summary>
        Counted,

        /// <summary>Still there after the chunk: its own call, as before the chunks.</summary>
        OwnCall,

        /// <summary>The one the shell's question was declined for.</summary>
        Declined,
    }

    private async Task CopyToHereAsync(CopyItem item, Batch batch, FileWork work, bool ask, CancellationToken askToken)
    {
        string remotePath = _server.Join(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            if (await _server.ResolveLinkAsync(remotePath, entry, problem => batch.Skipped.Add(problem), Channel()).ConfigureAwait(false) is not { } resolved)
            {
                return;
            }

            entry = resolved.Entry;
            remotePath = resolved.Path;
        }

        await CopyRemoteAsync(remotePath, entry, item.ToFolder, item.ToName, item.Overwrite, work, ask, batch, item.Seen, item.JustListed, askToken).ConfigureAwait(false);
    }

    private async Task CopyToServerAsync(CopyItem item, Batch batch, FileWork work, bool ask, CancellationToken askToken)
    {
        string localPath = Path.Combine(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            FileSystemInfo info = new FileInfo(localPath);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "a link to a folder"));
                return;
            }

            if (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            {
                entry = entry with { Kind = FileKind.File, Size = target.Length, Changed = target.LastWriteTimeUtc };
                localPath = target.FullName;
            }
            else
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
                return;
            }
        }

        await CopyLocalAsync(localPath, entry, item.ToFolder, item.ToName, item.Overwrite, work, ask, batch, item.Expected, item.ExpectedFolder, item.Permissions, item.Seen, askToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts one question at a time, and an "All" answer settles the ones after
    /// it (PLAN.md 7.1). A small file in a lane never asks: it steps aside and
    /// is asked about in order (CopyAllAsync).
    /// </summary>
    /// <param name="another">It is not the file the batch's rule was chosen for (<see cref="Batch.Replaces"/>).</param>
    private async Task<ExistingAnswer> AskAsync(ExistingFile existing, bool another, Batch batch, CancellationToken askToken)
    {
        Func<ExistingFile, CancellationToken, Task<ExistingAnswer>>? ask = AskExisting;
        if (ask is null)
        {
            return ExistingAnswer.Skip;
        }

        try
        {
            await _askOne.WaitAsync(askToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ExistingAnswer.Stop;
        }

        try
        {
            if (batch.SkipAll)
            {
                return ExistingAnswer.SkipAll;
            }

            if (batch.Replaces(another))
            {
                return ExistingAnswer.OverwriteAll;
            }

            if (batch.OverwriteOlder)
            {
                return ExistingAnswer.OverwriteOlder;
            }

            if (askToken.IsCancellationRequested || _stopped)
            {
                return ExistingAnswer.Stop;
            }

            ExistingAnswer answer = await ask(existing, askToken).WaitAsync(askToken).ConfigureAwait(false);

            // Before the next question may start: it reads these first.
            if (answer == ExistingAnswer.OverwriteAll)
            {
                batch.AnswerOverwriteAll();
            }
            else if (answer == ExistingAnswer.SkipAll)
            {
                batch.SkipAll = true;
            }
            else if (answer == ExistingAnswer.OverwriteOlder)
            {
                batch.OverwriteOlder = true;
            }

            return answer;
        }
        catch (OperationCanceledException)
        {
            return ExistingAnswer.Stop;
        }
        finally
        {
            _askOne.Release();
        }
    }

    /// <param name="Skip">Why it is skipped, by the name of the file there.</param>
    /// <param name="Name">That name, for what fails after this.</param>
    private readonly record struct ExistingDecision(bool Overwrite, bool Stop, CopyProblem? Skip, string Name);

    /// <summary>Today's existing-file rules: the Overwrite answers, Overwrite Older, and one question at a time.</summary>
    /// <param name="name">The name of the file there: the question is about that one, which can have another name than the one being copied.</param>
    /// <param name="pathThere">Its path when it is on the server; null for one here.</param>
    /// <param name="listed">The file being copied as the list had it, which may be old.</param>
    /// <param name="now">Its size and time as they are now, asked for only when they decide something; null when they cannot be told.</param>
    /// <param name="sourcePath">Its path when it is on the server: either of the two can be half of a copy that was cut.</param>
    private async Task<ExistingDecision> DecideExistingAsync(
        string name,
        string toFolder,
        long sizeThere,
        DateTime changedThere,
        string? pathThere,
        FileEntry listed,
        Func<Task<(long Size, DateTime Changed)?>> now,
        string? sourcePath,
        bool overwrite,
        bool ask,
        Batch batch,
        CancellationToken askToken)
    {
        // Try Again: to overwrite was chosen for the file that was there then. A synchronise's item looks for itself.
        ItemState? state = CurrentItem.Value;
        bool another = state is { There: null, Item: { Seen: null, Last: { Looked: true } last } } && last.There != (sizeThere, changedThere);
        state?.There = (sizeThere, changedThere);
        if (overwrite && !another)
        {
            return Replace();
        }

        if (batch.SkipAll)
        {
            return Skip("already there");
        }

        if (batch.Replaces(another))
        {
            return Replace();
        }

        if (batch.OverwriteOlder)
        {
            return await OnlyOlderAsync((await SourceNowAsync().ConfigureAwait(false)).Changed).ConfigureAwait(false);
        }

        if ((ask || another) && AskExisting is not null)
        {
            if (InLane.Value)
            {
                throw new AskInOrderException();
            }

            (long size, DateTime changed) = await SourceNowAsync().ConfigureAwait(false);
            if (pathThere is null)
            {
                name = LocalCopy.NameOnDisk(Path.Combine(toFolder, name));
            }

            var existing = new ExistingFile(name, toFolder, sizeThere, changedThere, size, changed);
            ExistingAnswer answer = await AskAsync(existing, another, batch, askToken).ConfigureAwait(false);
            switch (answer)
            {
                case ExistingAnswer.Overwrite:
                    return Replace();
                case ExistingAnswer.OverwriteAll:
                    batch.AnswerOverwriteAll();
                    return Replace();
                case ExistingAnswer.OverwriteOlder:
                    batch.OverwriteOlder = true;
                    return await OnlyOlderAsync(changed).ConfigureAwait(false);
                case ExistingAnswer.SkipAll:
                    batch.SkipAll = true;
                    return Skip("already there");
                case ExistingAnswer.Stop:
                    Stop();
                    return new(false, true, null, name);
                default:
                    return Skip("already there");
            }
        }

        return Skip("already there");

        ExistingDecision Replace() => new(true, false, null, name);

        ExistingDecision Skip(string reason) => new(false, false, new CopyProblem(name, reason), name);

        async Task<ExistingDecision> OnlyOlderAsync(DateTime changed)
        {
            if (await IsHalfAsync(pathThere).ConfigureAwait(false))
            {
                return Skip(HalfFile);
            }

            if (await IsHalfAsync(sourcePath).ConfigureAwait(false))
            {
                return new(false, false, new CopyProblem(listed.Name, HalfFile), name); // that one is the half one
            }

            return IsNewer(changed, changedThere) ? Replace() : Skip("not newer");
        }

        async Task<bool> IsHalfAsync(string? path) =>
            path is not null && _continued.HasHalf && _continued.IsHalf(await RealPathAsync(path, batch).ConfigureAwait(false));

        async Task<(long Size, DateTime Changed)> SourceNowAsync()
        {
            try
            {
                if (await now().ConfigureAwait(false) is { } found)
                {
                    return found;
                }
            }
            catch (Exception ex) when (ex is SftpException or IOException or UnauthorizedAccessException)
            {
                // What the list had, then: the copy itself says why the file cannot be read.
            }

            return (listed.Size, listed.Changed);
        }
    }

    /// <summary>What a half file is remembered by: its folder with every link resolved, and its name; the path as written when that fails.</summary>
    private async Task<string> RealPathAsync(string path, Batch batch)
    {
        try
        {
            string folder = await ResolveServerFolderAsync(batch, _server.Parent(path) ?? "/").ConfigureAwait(false);
            return _server.Join(folder, path[(path.LastIndexOf('/') + 1)..]);
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            return path;
        }
    }

    /// <summary>The file is whole now, or gone; the server is asked nothing while no file is half.</summary>
    private async Task MarkWholeAsync(string path, Batch batch)
    {
        if (_continued.HasHalf)
        {
            _continued.MarkWhole(await RealPathAsync(path, batch).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Whether two folders, one here and one on the server, are one: a folder of the server can also be open on this
    /// PC, as a network drive (PLAN.md 7.1). A file is made here and looked for there, never the other way: Windows
    /// answers "not there" for a network drive from its cache. Null when no file can be made here.
    /// </summary>
    internal static async Task<bool?> IsOneFolderAsync(string localFolder, Func<string, Task<bool>> isOnServer)
    {
        string name = $"{Guid.NewGuid():N}.shh-part";
        FileStream made;
        try
        {
            made = new FileStream(
                Path.Combine(localFolder, name),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        await using (made)
        {
            return await isOnServer(name).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a file here and one on the server are one file. In one folder two names can still be one file (a Windows
    /// server's short names).
    /// </summary>
    /// <param name="serverPath">The file itself, not a link to it; null when the link cannot be followed.</param>
    private async Task<LocalSameFile> CheckAcrossSidesAsync(string localPath, string? serverPath, Batch batch)
    {
        if (serverPath is null)
        {
            return LocalSameFile.Unknown;
        }

        (string Here, string There) folders = (Path.GetDirectoryName(localPath) ?? localPath, _server.Parent(serverPath) ?? "/");
        bool? oneFolder = await AskOneFolderAsync(folders.Here, folders.There, batch).ConfigureAwait(false);
        string nameThere = serverPath[(serverPath.LastIndexOf('/') + 1)..];
        bool oneName = string.Equals(Path.GetFileName(localPath), nameThere, StringComparison.OrdinalIgnoreCase);
        if (oneFolder == false && !batch.TwoFolders.ContainsKey(folders) && !LocalCopy.ShowsAtOnce(folders.Here))
        {
            LocalSameFile same = await AskByRenameAsync(localPath, serverPath).ConfigureAwait(false);
            if (oneName && same == LocalSameFile.Different)
            {
                _ = batch.TwoFolders.TryAdd(folders, true);
            }
            else if (oneName && same == LocalSameFile.Same)
            {
                // For the next files, and for the folder itself after its move.
                batch.OneFolder[folders] = new(() => Task.FromResult<bool?>(true));
            }

            return same;
        }

        return oneFolder switch
        {
            false => LocalSameFile.Different,
            true when oneName => LocalSameFile.Same,
            _ => LocalSameFile.Unknown,
        };
    }

    /// <summary>
    /// The same by another way, for a drive that may keep a new file back until later (rclone and SSHFS with a cache): the
    /// file here gets another name for a moment, which such a drive passes on at once. When the server's is gone then, it is this one.
    /// </summary>
    private async Task<LocalSameFile> AskByRenameAsync(string localPath, string serverPath)
    {
        string aside = $"{localPath}.{Guid.NewGuid().ToString("N")[..8]}.shh-part";
        try
        {
            File.Move(localPath, aside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LocalSameFile.Unknown;
        }

        try
        {
            // Not as long as a request may take: the file here has its own name back soon.
            Task<SftpFileAttributes?> asked = Task.Run(() => RemoteAttributesAsync(serverPath));
            _ = asked.ContinueWith(static late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return await asked.WaitAsync(StopWait).ConfigureAwait(false) is null ? LocalSameFile.Same : LocalSameFile.Different;
        }
        finally
        {
            await GiveNameBackAsync(aside, localPath).ConfigureAwait(false);
        }
    }

    private static async Task GiveNameBackAsync(string aside, string localPath)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(aside, localPath);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A virus scanner, say, looks at the new name first.
                if (waited.Elapsed >= SafeFile.HeldFileWait)
                {
                    throw new IOException($"the file here is now named {Path.GetFileName(aside)}", ex);
                }
            }

            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// False for a folder that would go into itself, without an end: the server's folder can be open here as a network
    /// drive. Asked once, before anything is made, and only of the folders on the way that it could be: those with its
    /// name, and here also the top of a network drive, which has no name of its own.
    /// </summary>
    private async Task<bool> GuardAcrossSidesAsync(CopyItem item, Batch batch)
    {
        if (item.JustListed || item.Entry.Kind != FileKind.Folder)
        {
            return true;
        }

        bool toHere = item.Direction == CopyDirection.ToHere;
        string source = PathOf(item);
        string target = toHere ? Path.TrimEndingDirectorySeparator(item.ToFolder) : item.ToFolder;
        for (string? folder = target, above; folder is not null; folder = above)
        {
            above = toHere ? Path.GetDirectoryName(folder) : _server.Parent(folder);
            string name = toHere ? Path.GetFileName(folder) : folder[(folder.LastIndexOf('/') + 1)..];
            if ((string.Equals(name, item.Entry.Name, StringComparison.OrdinalIgnoreCase) || (toHere && above is null && IsOnNetwork(folder))) &&
                (!toHere || await HasWayAsync(source, folder, target).ConfigureAwait(false)) &&
                await IsOneAsync(toHere ? folder : source, toHere ? source : folder).ConfigureAwait(false))
            {
                batch.Skipped.Add(new CopyProblem(item.Entry.Name, "into itself"));
                return false;
            }
        }

        return true;

        async Task<bool> IsOneAsync(string folderHere, string folderThere)
        {
            try
            {
                return await AskOneFolderAsync(folderHere, folderThere, batch).ConfigureAwait(false) == true;
            }
            catch (Exception ex) when (IsNoOneFolder(ex, folderHere))
            {
                // Only here: before something is removed after a move a refusal must not count as an answer.
                LeaveIfSilent(ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Whether the way from a folder here down to the target is in the server's folder too. If not, the two are not one,
    /// and no file has to be made here to tell. The other way round Windows would
    /// have to be asked, which answers "not there" for a network drive from its cache.
    /// </summary>
    private async Task<bool> HasWayAsync(string folderThere, string folderHere, string target)
    {
        string way = string.Empty;
        for (string at = target; at != folderHere; at = Path.GetDirectoryName(at)!)
        {
            // A typed target can still have to be made: that is on neither side.
            if (way.Length > 0 || Directory.Exists(at))
            {
                way = $"/{LocalCopy.NameOnDisk(at)}{way}";
            }
        }

        try
        {
            // A link there can be a folder here.
            return way.Length == 0 ||
                await RemoteAttributesAsync(folderThere + way).ConfigureAwait(false) is { IsDirectory: true } or { IsSymbolicLink: true };
        }
        catch (Exception ex) when (IsNoOneFolder(ex, folderHere))
        {
            LeaveIfSilent(ex);
            return false;
        }
        catch (SftpException)
        {
            return true; // on a network drive: the small file tells, and it asks nothing of a private folder on the way
        }
    }

    /// <summary>
    /// The server refused the look whether a folder is in itself: then the copy goes on, but not to or from a network
    /// drive, which can be that server's, and not when it did not answer (unless it was stopped, which ends it anyway).
    /// </summary>
    private bool IsNoOneFolder(Exception refusal, string folderHere) =>
        IsSilence(refusal) ? _stopped : refusal is SftpException && !IsOnNetwork(Path.GetPathRoot(folderHere) ?? folderHere);

    private static bool IsOnNetwork(string root) =>
        root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network;

    /// <summary>
    /// Whether a folder that is empty after its move may go: only when it and the one its files went to are known to be
    /// two. One folder was moved onto itself, and would be gone. It says why when the folder stays.
    /// </summary>
    private async Task<bool> MayRemoveMovedFolderAsync(string folderHere, string folderThere, FileEntry entry, Batch batch) =>
        MayRemoveMovedFolder(await AskOneFolderAsync(folderHere, folderThere, batch).ConfigureAwait(false), entry, batch);

    private static bool MayRemoveMovedFolder(bool? isOneFolder, FileEntry entry, Batch batch)
    {
        switch (isOneFolder)
        {
            case false:
                return true;
            case true:
                batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                return false;
            default:
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                return false;
        }
    }

    /// <summary><see cref="IsOneFolderAsync"/>, asked once a batch for two folders, however many files wait for the answer.</summary>
    private async Task<bool?> AskOneFolderAsync(string folderHere, string folderThere, Batch batch)
    {
        try
        {
            return await batch.OneFolder.GetOrAdd(
                (folderHere, folderThere),
                folders => new(() => IsOneFolderAsync(
                    folders.Here,
                    async name => await RemoteAttributesAsync(_server.Join(folders.There, name)).ConfigureAwait(false) is not null)))
                .Value.ConfigureAwait(false);
        }
        catch
        {
            // No answer: the next file asks again.
            batch.OneFolder.TryRemove((folderHere, folderThere), out _);
            throw;
        }
    }

    private async Task CopyRemoteAsync(string remotePath, FileEntry entry, string toFolder, string? toName, bool overwrite, FileWork work, bool ask, Batch batch, SeenThere? seen, bool justListed, CancellationToken askToken)
    {
        if (entry.Kind == FileKind.Folder)
        {
            string name = toName ?? entry.Name;

            // A folder's name is checked before it is joined to a path here: a
            // server name such as "..\..\x" or "C:\x" must not leave the target.
            if (FileNames.WindowsProblem(name) is { } folderProblem)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, folderProblem));
                return;
            }

            if (_stopped)
            {
                return;
            }

            string target = Path.Combine(toFolder, name);
            if (File.Exists(target))
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            bool wasThere = Directory.Exists(target);
            if (!wasThere)
            {
                NoteMade();
            }

            Directory.CreateDirectory(target);
            IReadOnlyList<FileEntry> children = await _server.ListAsync(remotePath, Channel(), askToken).ConfigureAwait(false);
            if (!await CopyAllAsync(
                ChildItems(children, batch, seen, child => new CopyItem(CopyDirection.ToHere, remotePath, child, target, null, overwrite, work, ask)),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
            {
                return;
            }

            bool gone = work == FileWork.Move &&
                await RemoveRemoteFolderAsync(remotePath, entry, batch, wasThere ? target : null).ConfigureAwait(false);
            batch.AddFolder(copied: !wasThere && work != FileWork.Move, moved: gone);
            return;
        }

        if (entry.Kind == FileKind.Other)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
            return;
        }

        string fileName = toName ?? entry.Name;
        if (FileNames.WindowsProblem(fileName) is { } problem)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, problem));
            return;
        }

        if (_stopped)
        {
            return;
        }

        string destination = Path.Combine(toFolder, fileName);
        if (Directory.Exists(destination))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        // Makefile and makefile are one file here: the first to start owns the
        // destination and its part file, the other is already there (review F032).
        // The same item asked again in order keeps its claim.
        if (batch.Written.Contains(destination) || !batch.Claims.TryClaim(destination, remotePath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        bool overwriteThis = overwrite;
        bool keepOriginal = false;
        string there = fileName;
        (long Size, DateTime Changed)? old = null;
        NoteThere(File.Exists(destination));
        if (File.Exists(destination))
        {
            (long sizeThere, DateTime changedThere) = SeenHere(destination);
            ExistingDecision decision = await DecideExistingAsync(
                fileName,
                toFolder,
                sizeThere,
                changedThere,
                pathThere: null,
                entry,
                () => justListed ? NotAsked : RemoteSourceAsync(remotePath),
                remotePath,
                overwrite,
                ask,
                batch,
                askToken).ConfigureAwait(false);
            if (decision.Stop)
            {
                return;
            }

            if (decision.Skip is { } skip)
            {
                batch.Skipped.Add(skip);
                return;
            }

            overwriteThis = decision.Overwrite;
            there = decision.Name;
            old = (sizeThere, changedThere);
            if (work == FileWork.Move)
            {
                LocalSameFile same = await CheckAcrossSidesAsync(destination, remotePath, batch).ConfigureAwait(false);
                if (same == LocalSameFile.Same)
                {
                    batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                    return;
                }

                keepOriginal = same == LocalSameFile.Unknown;
            }
        }

        if (overwriteThis)
        {
            RefuseReadOnly(destination, there);
        }

        bool madeUp = IsMadeUp(remotePath, entry.Size);
        bool toItsEnd = madeUp && work == FileWork.Copy && !batch.ForEdit;
        string part = destination + ".shh-part";
        string partOf = $"{_server.Holder} {remotePath}";
        bool rulesKept = true;
        LocalCopy.OldRules? rules = overwriteThis ? LocalCopy.RulesOf(destination, write: false, out rulesKept) : null;
        (long Size, DateTime Changed)? before;
        bool grew = false;

        // A small one is soon fetched again; a move, an edit and a made-up file begin anew anyway.
        bool MayStay() => work == FileWork.Copy && !batch.ForEdit && !madeUp && before?.Size > SmallFile;

        // Once the part is closed: what the connection or the server cut stays, and so does what a Stop ended when it is of
        // use to the next copy, which knows it by the source's time.
        void LeavePart()
        {
            if (!_stopped)
            {
                KeepPartIfAny(part, before?.Changed);
            }
            else if (MayStay() && before?.Changed != DateTime.MinValue && KeepPartIfAny(part, before?.Changed))
            {
                batch.PartKept = true;
            }
            else
            {
                DeleteLocal(part);
            }
        }

        // The listing is older than the open, so the check after the copy covers
        // at least today's window; a mismatch is an old listing or a change, and
        // is copied again from a fresh stat.
        for (bool listed = work == FileWork.Copy && entry.Size > 0 && entry.Size <= SmallFile &&
            entry.Changed != DateTime.MinValue && !File.Exists(part); ; listed = false)
        {
            before = listed ? (entry.Size, entry.Changed) : await RemoteSourceAsync(remotePath).ConfigureAwait(false);
            grew = false;

            // A part left by a connection or server failure or a Stop continues when the
            // server's file is the one it was cut from: the same size and time, a
            // plain file, no longer than the source (PLAN.md 7.1, 2026-12-10). A whole
            // one, whose last step failed, is only put in place. Two reads of a made-up
            // file do not fit together.
            long startAt = work != FileWork.Move && !madeUp && before is { } cutFrom && PartCanContinue(part, cutFrom)
                ? new FileInfo(part).Length
                : 0;
            // It can have been for a file here that is gone by now: that one's access rules, which the part has, are not for
            // the new file.
            if (startAt > 0 && ((s_partOf.TryGetValue(part, out string? cut) && cut != partOf) ||
                (rules is null && LocalCopy.HasOwnRules(part)) ||
                !await IsPartOfAsync(part, startAt, remotePath).ConfigureAwait(false)))
            {
                startAt = 0;
            }

            if (startAt == 0)
            {
                DeleteLocal(part);
            }

            long total = entry.Size;
            long done = startAt;
            batch.AddThere(startAt);
            var fileWatch = Stopwatch.StartNew();
            FileStream partStream;
            try
            {
                partStream = new FileStream(part, startAt > 0 ? FileMode.Append : FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch
            {
                DeleteLocal(part);
                throw;
            }

            s_partOf[part] = partOf;
            using (partStream)
            {
                // Before the next byte, a continued part's too; nobody else can
                // open the part while this stream has it.
                if (rules is not null)
                {
                    rulesKept = LocalCopy.KeepRules(part, partStream.SafeFileHandle, rules);
                }

                SftpFileStream source;
                try
                {
                    source = await OpenSourceAsync(remotePath).ConfigureAwait(false);
                    if (startAt > 0)
                    {
                        source.Seek(startAt, SeekOrigin.Begin);
                    }
                }
                catch
                {
                    // The server side failed: the part is what a later attempt continues.
                    // Closed before it is stamped, so the close cannot move its time.
                    partStream.Dispose();
                    LeavePart();
                    throw;
                }

                await using (new SourceEnd(source))
                {
                    byte[] buffer = new byte[ReadBlock];

                    // Reads stop at the size the file had at the start: what was
                    // written is what the file held then. A size of 0 is no known
                    // size (files under /proc say 0) and is read to its end as
                    // before (PLAN.md 7.1, 2026-12-23). A made-up file is read to its
                    // end whatever its size says, or until it is seen to hold too much.
                    long limit = toItsEnd ? MostMadeUp + 1 : before is { Size: > 0 } held ? held.Size : 0;
                    while (!_stopped && (limit == 0 || done < limit))
                    {
                        int wanted = limit > 0 && limit - done < buffer.Length ? (int)(limit - done) : buffer.Length;
                        int read;
                        try
                        {
                            read = await source.ReadAsync(buffer.AsMemory(0, wanted), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            LeaveIfSilent(ex);
                            partStream.Dispose();
                            LeavePart();
                            throw;
                        }

                        if (read == 0)
                        {
                            break;
                        }

                        MarkMoved();
                        _pace.Came(read);
                        try
                        {
                            await partStream.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Writing here failed (a full disk, a locked file): no part.
                            // The stream is closed first, or the delete could not run.
                            partStream.Dispose();
                            DeleteLocal(part);
                            throw;
                        }

                        done += read;
                        Report(entry.Name, toFolder, done, total, work, fileWatch, there: startAt);
                        source.MaxReadAhead = ReadsAhead();
                    }

                    if (!_stopped)
                    {
                        // Stamped on the open file, after the last byte is flushed:
                        // by path it is an open, a set and a close of its own, about
                        // 23 ms a file on a share over VPN (PLAN.md 7.1, 2026-12-13).
                        try
                        {
                            await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            // The time of the bytes read, not of the old listing (review F091). A server that tells none:
                            // the file has the time of the copy.
                            DateTime changed = before?.Changed ?? entry.Changed;
                            if (changed != DateTime.MinValue)
                            {
                                File.SetLastWriteTimeUtc(partStream.SafeFileHandle, changed);
                            }

                            if (work == FileWork.Move)
                            {
                                // On the disk before the original is removed (PLAN.md 7.1).
                                LocalCopy.FlushToDisk(partStream);
                            }
                        }
                        catch
                        {
                            partStream.Dispose();
                            DeleteLocal(part);
                            throw;
                        }
                    }
                }
            }

            if (_stopped)
            {
                LeavePart();
                return;
            }

            if (toItsEnd && done > MostMadeUp)
            {
                DeleteLocal(part);
                batch.Failed.Add(new CopyProblem(entry.Name, "it does not end"));
                return;
            }

            // The server's file must be the one the copy started with: a file that
            // shrank or grew, or was replaced, is a copy that changed under us, and
            // its part is not a whole file (2026-12-10). A file larger at the end
            // than at the start, with every byte of that size written, has grown (a
            // log): what was written is what it held at the start, and the copy is
            // kept (2026-12-23). A move keeps the original of a file that has changed,
            // so there it never replaces an old file here; and with the original gone
            // meanwhile, what came is the only one there is. A made-up file is what came
            // until its end; one that states another size now is an ordinary file after all.
            SftpFileAttributes? now = await RemoteAttributesAsync(remotePath).ConfigureAwait(false);
            (long Size, DateTime Changed)? after = now is null ? null : ((long)now.Size, now.LastWriteTimeUtc);
            if (batch.ForEdit && now is not null)
            {
                batch.FetchedPermissions = RemoteFiles.Permissions(now);
            }

            bool oneSize = madeUp && before?.Size == after?.Size;

            // With as many bytes as it says it can be an ordinary file all the same: then its time counts too.
            bool toTheEnd = toItsEnd && oneSize && (done == 0 || done != before?.Size || before?.Changed == after?.Changed);
            bool same = toTheEnd || (before is { } from && after is { } to &&
                done == from.Size && done == to.Size && from.Changed == to.Changed);
            if (!same)
            {
                bool complete = before is { Size: > 0 } start && done == start.Size;
                bool kept = work == FileWork.Move && after is null
                    ? complete
                    : complete && after?.Size > before?.Size && !(work == FileWork.Move && File.Exists(destination));
                if (listed || !kept)
                {
                    DeleteLocal(part);
                    if (listed) continue;
                    batch.Failed.Add(new CopyProblem(
                        entry.Name,
                        !oneSize || (done > 0 && done == before?.Size) ? "it changed during the copy" : batch.ForEdit ? $"{NoTrueSize} · F3 shows it" : NoTrueSize));
                    return;
                }

                grew = work != FileWork.Move;
            }

            break;
        }

        try
        {
            // The download took its time: once more, right before it is put in place.
            await EnsureAsSeenAsync(seen, remote: false, destination, askToken).ConfigureAwait(false);
            if (Directory.Exists(destination) || (!overwriteThis && File.Exists(destination)))
            {
                DeleteLocal(part);
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            if (!await PutInPlaceAsync(part, destination, overwriteThis, there, MayStay(), flush: false, seen, old, batch, askToken).ConfigureAwait(false))
            {
                LeavePart();
                return;
            }

            s_partOf.TryRemove(part, out _);
            batch.Written.Add(destination);
            if (batch.ForEdit)
            {
                batch.Fetched = before;
            }

            if (!rulesKept)
            {
                batch.Failed.Add(new CopyProblem(there, RulesNotKept));
            }

            if (keepOriginal)
            {
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                batch.AddCopied();
            }
            else if (work == FileWork.Move && await MoveRemoteSourceAsync(remotePath, entry, before, destination, batch).ConfigureAwait(false))
            {
                batch.AddMoved();
            }
            else
            {
                batch.AddCopied();
                if (grew)
                {
                    batch.Grew.Add(new CopyProblem(entry.Name, "grew during the copy"));
                }
            }
        }
        catch (PartStaysException)
        {
            throw;
        }
        catch
        {
            DeleteLocal(part);
            throw;
        }
    }

    /// <summary>For a file whose size and time were listed just before: asking the server again would cost a request a file.</summary>
    private static Task<(long Size, DateTime Changed)?> NotAsked { get; } = Task.FromResult<(long Size, DateTime Changed)?>(null);

    private async Task<(long Size, DateTime Changed)?> RemoteSourceAsync(string path)
    {
        SftpFileAttributes? attributes = await RemoteAttributesAsync(path).ConfigureAwait(false);
        return attributes is null ? null : ((long)attributes.Size, attributes.LastWriteTimeUtc);
    }

    private async Task<bool> MoveRemoteSourceAsync(string remotePath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        (long Size, DateTime Changed)? after = await RemoteSourceAsync(remotePath).ConfigureAwait(false);
        long copied = new FileInfo(destination).Length;
        if (after is null && copied == before?.Size)
        {
            return true; // somebody else removed it meanwhile: the file is here, and not there
        }

        if (before is not { } from || after is not { } to || from.Size != to.Size || from.Changed != to.Changed || copied != to.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return false;
        }

        try
        {
            await Channel().DeleteFileAsync(remotePath, CancellationToken.None).ConfigureAwait(false);
            await MarkWholeAsync(remotePath, batch).ConfigureAwait(false);
            return true;
        }
        catch (SftpPathNotFoundException)
        {
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    /// <param name="targetHere">The folder here it was moved to, when that was there before: the two can be one.</param>
    /// <returns>Whether it is gone.</returns>
    private async Task<bool> RemoveRemoteFolderAsync(string remotePath, FileEntry entry, Batch batch, string? targetHere = null)
    {
        var children = new List<ISftpFile>();
        await foreach (ISftpFile child in Channel().ListDirectoryAsync(remotePath, CancellationToken.None).ConfigureAwait(false))
        {
            if (child.Name is not ("." or ".."))
            {
                children.Add(child);
            }
        }

        if (children.Count > 0 ||
            (targetHere is not null && !await MayRemoveMovedFolderAsync(targetHere, remotePath, entry, batch).ConfigureAwait(false)))
        {
            return false;
        }

        try
        {
            await Channel().DeleteDirectoryAsync(remotePath, CancellationToken.None).ConfigureAwait(false);
            await MarkWholeAsync(remotePath, batch).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    private async Task CopyLocalAsync(string localPath, FileEntry entry, string toFolder, string? toName, bool overwrite, FileWork work, bool ask, Batch batch, (long Size, DateTime Changed)? expected, string? expectedFolder, string? permissions, SeenThere? seen, CancellationToken askToken)
    {
        if (entry.Kind == FileKind.Folder)
        {
            if (_stopped)
            {
                return;
            }

            string name = toName ?? entry.Name;
            string target = _server.Join(toFolder, name);
            SftpFileAttributes? existing = await RemoteAttributesAsync(target).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!existing.IsDirectory)
                {
                    batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                    return;
                }
            }
            else
            {
                if (_stopped)
                {
                    return;
                }

                NoteMade();
                await Channel().CreateDirectoryAsync(target, CancellationToken.None).ConfigureAwait(false);
            }

            IReadOnlyList<FileEntry> children = await here.ListAsync(localPath, askToken).ConfigureAwait(false);
            if (!await CopyAllAsync(
                ChildItems(children, batch, seen, child => new CopyItem(CopyDirection.ToServer, localPath, child, target, null, overwrite, work, ask)),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
            {
                return;
            }

            bool gone = work == FileWork.Move && Directory.Exists(localPath) && !Directory.EnumerateFileSystemEntries(localPath).Any() &&
                (existing is null || await MayRemoveMovedFolderAsync(localPath, target, entry, batch).ConfigureAwait(false)) &&
                RemoveLocalFolder(localPath, entry, batch);
            batch.AddFolder(copied: existing is null && work != FileWork.Move, moved: gone);
            return;
        }

        if (_stopped)
        {
            return;
        }

        string fileName = toName ?? entry.Name;
        string destination = _server.Join(toFolder, fileName);

        // Two of one name would write one part file: the first to start owns it, as here (review F032).
        string named = PlaceName(destination);
        if (batch.ServerWritten.Contains(named) || !batch.ServerClaims.TryClaim(named, localPath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        // So is what an edit's folder leads to: a save goes only where the file was opened.
        if (expectedFolder is not null)
        {
            string folder = await ResolveServerFolderAsync(batch, toFolder).ConfigureAwait(false);
            if (!string.Equals(folder, expectedFolder, ServerPathCase(folder)))
            {
                batch.Failed.Add(new CopyProblem(entry.Name, FolderElsewhere));
                return;
            }
        }

        long lookedAt = Environment.TickCount64;
        SftpFileAttributes? found = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        NoteThere(found is not null);
        if (expectedFolder is not null && found is { IsRegularFile: false })
        {
            batch.Failed.Add(new CopyProblem(entry.Name, NoFileNow(found.IsSymbolicLink)));
            return;
        }

        // An edit's upload was checked against the server file before it waited
        // in the queue: changed since, or there again, it is not overwritten (review F030).
        if (!IsExpected(expected, found) || (expectedFolder is not null && expected is null && found is not null))
        {
            batch.Failed.Add(new CopyProblem(entry.Name, ChangedWhileSaving));
            return;
        }

        if (found is not null)
        {
            // A link is written through (ReplaceExistingAsync): the folder check,
            // Overwrite Older and the question look at the file behind it (review F029).
            (SftpFileAttributes there, string? written) = await BehindLinkAsync(destination, found).ConfigureAwait(false);
            if (there.IsDirectory)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            // A device, a pipe or a socket is never replaced by a plain file (review F092).
            if (!there.IsRegularFile && !there.IsSymbolicLink)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
                return;
            }

            ExistingDecision decision = await DecideExistingAsync(
                fileName,
                toFolder,
                (long)there.Size,
                there.LastWriteTimeUtc,
                written ?? destination,
                entry,
                () => Task.FromResult(LocalSource(localPath)),
                sourcePath: null,
                overwrite,
                ask,
                batch,
                askToken).ConfigureAwait(false);
            if (decision.Stop)
            {
                return;
            }

            if (decision.Skip is { } skip)
            {
                batch.Skipped.Add(skip);
                return;
            }

            FailsAs(decision.Name);
            bool keepOriginal = false;
            if (work == FileWork.Move)
            {
                LocalSameFile same = await CheckAcrossSidesAsync(localPath, written, batch).ConfigureAwait(false);
                if (same == LocalSameFile.Same)
                {
                    batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                    return;
                }

                keepOriginal = same == LocalSameFile.Unknown;
            }

            using IDisposable? alone = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
            if (alone is null)
            {
                batch.Failed.Add(new CopyProblem(decision.Name, WrittenElsewhere));
                return;
            }

            (long Size, DateTime Changed)? beforeUpload = LocalSource(localPath);
            if (!await TellIfEmptiedAsync(
                () => ReplaceExistingAsync(localPath, destination, written, found, lookedAt, there, toFolder, entry, work, beforeUpload, expected, seen, batch),
                written,
                there,
                batch).ConfigureAwait(false))
            {
                return; // stopped before the rename, or skipped as the same file: the old file is whole
            }

            batch.ServerWritten.Add(named);
            if (keepOriginal)
            {
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                batch.AddCopied();
            }
            else if (work == FileWork.Move && await MoveLocalSourceAsync(localPath, entry, beforeUpload, written ?? destination, batch).ConfigureAwait(false))
            {
                batch.AddMoved();
            }
            else
            {
                batch.AddCopied();
            }

            return;
        }

        using IDisposable? only = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
        if (only is null)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, WrittenElsewhere));
            return;
        }

        (long Size, DateTime Changed)? before = LocalSource(localPath);
        string part = destination + ".shh-part";
        ServerTarget file;
        try
        {
            file = await ContinueUploadAsync(localPath, destination, before, replaced: null, toFolder, entry, work).ConfigureAwait(false) is { } continued
                ? continued.File
                : await UploadNewFileAsync(localPath, destination, before, permissions, ProgressFor(entry.Name, toFolder, entry.Size, work), batch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DropPartAsync(ex, null, destination).ConfigureAwait(false);
            throw;
        }

        if (_stopped)
        {
            file.Dispose();
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            return;
        }

        try
        {
            EnsureSourceUnchanged(localPath, before);
            bool timeKept = await SetTimeAsync(file, before?.Changed ?? entry.Changed).ConfigureAwait(false);
            await file.CloseAsync().ConfigureAwait(false);
            await EnsureAsSeenAsync(seen, remote: true, destination, askToken).ConfigureAwait(false);
            try
            {
                // The plain rename refuses a destination that is there, so it is
                // the check; one lstat then says whether that is why it failed.
                await Channel().RenameFileAsync(part, destination, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                throw; // the item's reason, as before
            }
            catch (SshException ex) when (!IsSilence(ex))
            {
                if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is not null)
                {
                    await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                    batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                    return;
                }

                throw;
            }

            batch.NoteTime(timeKept);
            await MarkWholeAsync(destination, batch).ConfigureAwait(false);
            batch.ServerWritten.Add(named);
            if (work == FileWork.Move && await MoveLocalSourceAsync(localPath, entry, before, destination, batch).ConfigureAwait(false))
            {
                batch.AddMoved();
            }
            else
            {
                batch.AddCopied();
            }
        }
        catch (Exception ex)
        {
            // Closed first: a Windows server deletes no file that is open.
            LeaveIfSilent(ex);
            file.Dispose();
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            throw;
        }
    }

    private const string WrittenElsewhere = "another copy is writing it";

    /// <summary>The server files that some tab of the app is writing now, each with its account before it.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PlaceClaim> s_sending = new(StringComparer.Ordinal);

    /// <summary>
    /// The part file has a fixed name, so that a cut copy can go on. Two tabs that write to one place would remove each
    /// other's, and put a half one in place. Null while another one has the place. A stopped copy, or a closed tab, keeps it
    /// up to a minute on a server that does not answer (<see cref="HoldPlaces"/>): what it sent can still arrive there.
    /// </summary>
    private async Task<PlaceClaim?> ClaimPlaceAsync(string destination, Batch batch)
    {
        string account = _server.Account + " ";
        string named = PlaceName(destination);
        var claim = new PlaceClaim(account + named, this);
        while (!s_sending.TryAdd(account + named, claim))
        {
            if (s_sending.TryGetValue(account + named, out PlaceClaim? before))
            {
                if (before.Owner != this || !before.Held)
                {
                    return null;
                }

                if (s_sending.TryUpdate(account + named, claim, before))
                {
                    break; // the clean-up of a stopped copy
                }
            }
        }

        // The folder can have two names, by a link. That costs requests, so only a file of the same name makes it ask.
        string name = named[(named.LastIndexOf('/') + 1)..];
        try
        {
            foreach ((string other, PlaceClaim its) in s_sending)
            {
                if (its.Owner != this && other.StartsWith(account, StringComparison.Ordinal) && other.EndsWith("/" + name, StringComparison.Ordinal) &&
                    PlaceName(await RealPathAsync(other[account.Length..], batch).ConfigureAwait(false)) ==
                    PlaceName(await RealPathAsync(destination, batch).ConfigureAwait(false)))
                {
                    claim.Dispose();
                    return null;
                }
            }
        }
        catch
        {
            claim.Dispose();
            throw;
        }

        return claim;
    }

    private sealed class PlaceClaim(string place, CopyQueue owner) : IDisposable
    {
        private volatile bool _held;

        public CopyQueue Owner => owner;

        /// <summary>Its copy is over, but what it asked for may still be done.</summary>
        public bool Held => _held;

        public void Dispose()
        {
            long left = Interlocked.Read(ref owner._heldUntil) - Environment.TickCount64;
            if (left <= 0)
            {
                Free();
                return;
            }

            _held = true;
            _ = Task.Delay(TimeSpan.FromMilliseconds(left)).ContinueWith(_ => Free(), TaskScheduler.Default);
        }

        private void Free() => _ = s_sending.TryRemove(KeyValuePair.Create(place, this));
    }

    /// <summary>A server's name as it tells names apart: a Windows server does not by their case.</summary>
    private static string PlaceName(string destination) =>
        ServerPathCase(destination) == StringComparison.Ordinal ? destination : destination.ToUpperInvariant();

    /// <summary>The file here that is sent.</summary>
    private Stream OpenToSend(string path)
    {
        try
        {
            return OpenHere(path);
        }
        catch
        {
            FailsOfSource();
            throw;
        }
    }

    /// <summary>An edit's file is read while its program has it open.</summary>
    private Stream OpenHere(string path)
    {
        if (_batch?.ForEdit != true)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > ServerEdits.MaxBytes)
        {
            return file;
        }

        // Read at once and let go: the program can save in any way it likes, and what goes up is what the file held now.
        using (file)
        {
            var copy = new MemoryStream((int)file.Length);
            file.CopyTo(copy);
            copy.Position = 0;
            return copy;
        }
    }

    /// <summary>Whether a save's file on the server is still the one it was for; other work expects nothing.</summary>
    private static bool IsExpected((long Size, DateTime Changed)? expected, SftpFileAttributes? found) =>
        expected is not { } want ||
        (found is not null && (found.IsRegularFile ? (long)found.Size : 0) == want.Size && found.LastWriteTimeUtc == want.Changed);

    private static (long Size, DateTime Changed)? LocalSource(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
    }

    /// <summary>
    /// An upload compares its source before the server's file is replaced: a
    /// local file written meanwhile would be sent half old, half new, so the
    /// item fails and the server keeps what it had (vetting F-10).
    /// </summary>
    private static void EnsureSourceUnchanged(string localPath, (long Size, DateTime Changed)? before)
    {
        if (before is not { } start || LocalSource(localPath) is not { } now)
        {
            return;
        }

        if (start.Size != now.Size || start.Changed != now.Changed)
        {
            FailsOfSource();
            throw new IOException(SourceChanged);
        }
    }

    private async Task<bool> MoveLocalSourceAsync(string localPath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        // The one here last: nothing but the delete follows it.
        SftpFileAttributes? copied = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        (long Size, DateTime Changed)? after = LocalSource(localPath);
        if (before is not { } from || after is not { } to || from.Size != to.Size || from.Changed != to.Changed ||
            copied is null || (long)copied.Size != to.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return false;
        }

        try
        {
            File.Delete(localPath);
            return true;
        }
        catch (Exception ex)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    /// <returns>Whether it is gone.</returns>
    private static bool RemoveLocalFolder(string localPath, FileEntry entry, Batch batch)
    {
        if (!Directory.Exists(localPath) || Directory.EnumerateFileSystemEntries(localPath).Any())
        {
            return false;
        }

        FileAttributes marks = default;
        try
        {
            using IDisposable watchersLetGo = FolderWatcher.LetGo([localPath]);
            marks = File.GetAttributes(localPath);
            if (marks.HasFlag(FileAttributes.ReadOnly))
            {
                // Windows marks a folder with an icon of its own so, and then does not delete it. For what is in it the mark means nothing.
                File.SetAttributes(localPath, marks & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(localPath);
            return true;
        }
        catch (Exception ex)
        {
            if (marks.HasFlag(FileAttributes.ReadOnly))
            {
                MarkAgain(localPath, marks);
            }

            batch.Failed.Add(new CopyProblem(entry.Name, $"copied, but the original could not be removed: {OneLine(ex.Message)}"));
            return false;
        }
    }

    private static void MarkAgain(string folder, FileAttributes marks)
    {
        try
        {
            File.SetAttributes(folder, marks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It keeps its files, and loses only its icon.
        }
    }

    /// <summary>
    /// Replaces the file that is there (V6). The new bytes go to the part file,
    /// which takes the old file's permissions when it is made (and its owner and
    /// group where the server allows), and a posix rename puts it in place in one step, so a
    /// failure or a stop before that leaves the old file whole. The part that a lost connection
    /// left is gone on with (<see cref="ContinueUploadAsync"/>). A link, an owner
    /// the server will not set, or a server without posix rename is written in
    /// place instead, as before.
    /// </summary>
    /// <param name="written">The file itself when <paramref name="found"/> is a link; null when that cannot be followed.</param>
    /// <param name="lookedAt">When <paramref name="found"/> was asked for (<see cref="Environment.TickCount64"/>).</param>
    /// <param name="there">Its attributes as they were seen.</param>
    /// <returns><see langword="false"/> when the copy was stopped before the rename, or skipped as the same file.</returns>
    private async Task<bool> ReplaceExistingAsync(string localPath, string destination, string? written, SftpFileAttributes found, long lookedAt, SftpFileAttributes there, string toFolder, FileEntry entry, FileWork work, (long Size, DateTime Changed)? before, (long Size, DateTime Changed)? expected, SeenThere? seen, Batch batch)
    {
        // What has the part's name goes first: a server may not know "only a new one".
        // Not between the look below and the making of the part, which are to follow each other.
        string part = destination + ".shh-part";
        bool wasCut = false;
        if (!found.IsSymbolicLink)
        {
            // The question can have stood for long: the part gets the owner and permissions the file has now.
            (found, lookedAt) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            wasCut = _continued.TryGet(PlaceName(destination), out _);
            if (!wasCut)
            {
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            }
        }

        // The destination must be writable at all before anything is sent:
        // opening it without truncating changes nothing, and a refusal (a 444
        // file) is the item's real reason, as before.
        using (await Channel().OpenUploadAsync(destination, FileMode.Open, CancellationToken.None).ConfigureAwait(false))
        {
        }

        if (expected is not null && !_server.IsOpenSsh &&
            await RemoteAttributesAsync(destination).ConfigureAwait(false) is { IsRegularFile: true, Size: 0 } emptied)
        {
            // A server that empties what is opened for writing has just done that: so it is still the one expected.
            expected = (0, emptied.LastWriteTimeUtc);
        }

        if (found.IsSymbolicLink)
        {
            // A link keeps its identity as the path it is: write through it.
            return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
        }

        // The empty part decides the path before a byte of the file is sent: a
        // folder that cannot take a new file, or an owner the part cannot be
        // given, means the old file is written into instead (V6's follow-up).
        ServerTarget file;
        SftpFileAttributes? made = null;
        long madeAt = Environment.TickCount64;
        if (wasCut && await ContinueUploadAsync(localPath, destination, before, found, toFolder, entry, work).ConfigureAwait(false) is { } continued)
        {
            (file, made) = continued;
        }
        else
        {
            if (wasCut)
            {
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            }

            try
            {
                file = await CreatePartAsync(part).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
            }
        }

        try
        {
            if (made is null)
            {
                made = await AttributesOfAsync(file).ConfigureAwait(false);
                if (!await AdoptIdentityAsync(file, made, found).ConfigureAwait(false))
                {
                    file.Dispose();
                    await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                    return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
                }

                using var source = OpenToSend(localPath);
                CutUpload? upload = UploadOf(source, before, made, madeAt, found.UserId, replaces: true);
                await WritePartAsync(file, source, destination, upload, ProgressFor(entry.Name, toFolder, entry.Size, work)).ConfigureAwait(false);
            }

            if (_stopped)
            {
                file.Dispose();
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                return false;
            }

            // The permissions once more, after the owner and the bytes: both clear the setuid bits.
            EnsureSourceUnchanged(localPath, before);
            short mode = await ModeNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            if (mode != ModeOf(found))
            {
                // Only what differs from what was read is sent, and the part has had the old file's since then.
                made = await AttributesOfAsync(file).ConfigureAwait(false);
            }

            bool timeKept = await FinishPartAsync(file, made, mode, before?.Changed ?? entry.Changed).ConfigureAwait(false);
            await file.CloseAsync().ConfigureAwait(false);
            // The upload took its time: once more, right before the file there is replaced.
            await EnsureAsSeenAsync(seen, remote: true, destination, CancellationToken.None).ConfigureAwait(false);
            if (expected is not null && !IsExpected(expected, await RemoteAttributesAsync(destination).ConfigureAwait(false)))
            {
                throw new IOException(ChangedWhileSaving);
            }

            try
            {
                Channel().RenameFile(part, destination, isPosix: true);
            }
            catch (Exception ex) when (ex is SftpPermissionDeniedException or NotSupportedException ||
                (ex is SftpException { StatusCode: StatusCode.OperationUnsupported }))
            {
                // A server without posix-rename@openssh.com, or one that refuses
                // the rename here: the old file is written in place and keeps its
                // own identity.
                batch.StartsOver();
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
            }

            batch.NoteTime(timeKept);
            await MarkWholeAsync(destination, batch).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            await DropPartAsync(ex, file, destination).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Runs a copy over a file that is there. Its look whether that file can be written at all has emptied it on a server
    /// that empties what is opened for writing (Erlang's): when the copy then ends early, the file is a half one.
    /// </summary>
    private async Task<bool> TellIfEmptiedAsync(Func<Task<bool>> replace, string? written, SftpFileAttributes there, Batch batch)
    {
        Exception? why = null;
        try
        {
            if (await replace().ConfigureAwait(false))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is not IncompleteCopyException)
        {
            LeaveIfSilent(ex);
            why = ex;
        }

        if ((why is not null || _stopped) && written is not null && there.Size > 0)
        {
            bool emptied = false;

            // It may not answer this either.
            using var limit = new CancellationTokenSource(CurrentItem.Value?.Silence is null ? Timeout.InfiniteTimeSpan : StopWait);
            try
            {
                emptied = await Channel().GetAttributesAsync(written, limit.Token).ConfigureAwait(false) is { IsRegularFile: true, Size: 0 };
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                // Nobody can tell: the copy's own reason stands.
                LeaveIfSilent(limit.IsCancellationRequested ? new TimeoutException() : ex);
            }

            if (emptied)
            {
                _continued.MarkHalf(await RealPathAsync(written, batch).ConfigureAwait(false));
                throw new IncompleteCopyException(why ?? new OperationCanceledException("the copy was stopped"));
            }
        }

        if (why is not null)
        {
            ExceptionDispatchInfo.Capture(why).Throw();
        }

        return false;
    }

    /// <summary>
    /// Makes a part and keeps it open. It is made new, so an existing name, a link included, is never opened. Everything
    /// it gets goes through the open file: by its name, whoever may write in the folder could point that at another file.
    /// </summary>
    private async Task<ServerTarget> CreatePartAsync(string part)
    {
        _continued.Forget(_server.Account, PlaceName(part[..^".shh-part".Length]));
        return new(part, await Channel().OpenUploadAsync(part, FileMode.CreateNew, CancellationToken.None).ConfigureAwait(false), ServerTargetKind.Part);
    }

    /// <summary>
    /// A part for a new file: made without a look first, which saves a request. What is there is removed by its own name
    /// (never a link's target) and the part made once more.
    /// </summary>
    private async Task<ServerTarget> CreatePartAnewAsync(string part)
    {
        if (!_server.IsOpenSsh)
        {
            // It may not know "only a new one", and would open what has the name.
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
        }

        try
        {
            return await CreatePartAsync(part).ConfigureAwait(false);
        }
        catch (SftpException)
        {
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            return await CreatePartAsync(part).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens the file that is there, without emptying it, and only when it is still the one that was seen.
    /// </summary>
    /// <param name="named">The file itself when <paramref name="path"/> is a link that can be followed.</param>
    /// <param name="seen">Null when nobody could see it: a link that cannot be followed.</param>
    /// <param name="real">What a half file is remembered by.</param>
    private async Task<ServerTarget> OpenSeenAsync(string path, string named, SftpFileAttributes? seen, string real)
    {
        var target = new ServerTarget(
            named,
            await Channel().OpenUploadAsync(path, FileMode.Open, CancellationToken.None).ConfigureAwait(false),
            seen is null ? ServerTargetKind.Link : ServerTargetKind.File);
        try
        {
            if (seen is null)
            {
                return target;
            }

            SftpFileAttributes opened = await AttributesOfAsync(target).ConfigureAwait(false);
            if (IsSameFile(seen, opened))
            {
                return target;
            }

            // A server that empties what is opened for writing alone (Erlang's) did it to this one: then its name still
            // leads to it, as empty and as new.
            if (opened.Size != 0 || !IsSameOwner(seen, opened))
            {
                throw new IOException(ChangedOnServer);
            }

            if (await RemoteAttributesAsync(named).ConfigureAwait(false) is { IsRegularFile: true } now && IsSameFile(now, opened))
            {
                return target;
            }

            if (seen.Size == 0)
            {
                throw new IOException(ChangedOnServer);
            }

            _continued.MarkHalf(real);
            throw new IncompleteCopyException(new IOException(ChangedOnServer));
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private static bool IsSameOwner(SftpFileAttributes seen, SftpFileAttributes opened) =>
        (opened.UserId == -1 || opened.UserId == seen.UserId) &&
        (opened.GroupId == -1 || opened.GroupId == seen.GroupId);

    /// <summary>
    /// Compares what the server tells of the open file (what it leaves out reads as -1). Not the mode: a Windows server
    /// makes it up differently for a name and for an open file.
    /// </summary>
    private static bool IsSameFile(SftpFileAttributes seen, SftpFileAttributes opened) =>
        IsSameOwner(seen, opened) &&
        opened.Size == seen.Size &&
        (opened.LastWriteTimeUtc == DateTime.MinValue || opened.LastWriteTimeUtc == seen.LastWriteTimeUtc);

    /// <summary>
    /// A server file being written, through the one that was opened. Once that is closed the rest goes by its name: on a
    /// server that knows a new file only then.
    /// </summary>
    private sealed class ServerTarget(string path, SftpUploadFile file, ServerTargetKind kind) : IDisposable
    {
        public string Path => path;

        public ServerTargetKind Kind => kind;

        /// <summary>Null once it is closed.</summary>
        public SftpUploadFile? Open { get; private set; } = file;

        /// <summary>Closes it, when it still is open, and throws what the server says to that.</summary>
        public async Task CloseAsync()
        {
            if (Open is { } open)
            {
                Open = null;
                try
                {
                    await open.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (SftpException ex) when (IsBareFailure(ex))
                {
                    // A full disk or a used-up quota often shows only now.
                    throw CouldNotWrite(ex);
                }
            }
        }

        public void Dispose()
        {
            Open?.Dispose();
            Open = null;
        }
    }

    private enum ServerTargetKind
    {
        /// <summary>A part this copy made.</summary>
        Part,

        /// <summary>A plain file that was there.</summary>
        File,

        /// <summary>Behind a link that the server does not follow for us: the link's name is all there is.</summary>
        Link,
    }

    /// <summary>
    /// Whether an open part has to be closed before the server knows it. OpenSSH answers for the file that is open: from
    /// it "no such file" means that something happened to the part, and it is not looked for by name.
    /// </summary>
    private bool KnowsWhenClosed(ServerTarget target) => target.Kind == ServerTargetKind.Part && !_server.IsOpenSsh;

    /// <summary>A name's attributes, for what cannot be done on the open file: only of a plain file, or of the link it was from the start.</summary>
    private async Task<SftpFileAttributes> NamedAsync(ServerTarget target) =>
        await RemoteAttributesAsync(target.Path).ConfigureAwait(false) is { } named &&
            (named.IsRegularFile || (named.IsSymbolicLink && target.Kind == ServerTargetKind.Link))
            ? named
            : throw new IOException(ChangedOnServer);

    /// <summary>An open file's attributes; those of its name from a server that tells none of an open file.</summary>
    private async Task<SftpFileAttributes> AttributesOfAsync(ServerTarget target)
    {
        if (_knowsWhenClosed && target.Kind == ServerTargetKind.Part)
        {
            await target.CloseAsync().ConfigureAwait(false);
        }

        if (target.Open is { } open)
        {
            try
            {
                Interlocked.Increment(ref _serverRequests);
                SftpFileAttributes opened = await open.GetAttributesAsync(CancellationToken.None).ConfigureAwait(false);
                if (opened.Size >= 0)
                {
                    return opened;
                }
            }
            catch (SftpPathNotFoundException) when (KnowsWhenClosed(target))
            {
                await target.CloseAsync().ConfigureAwait(false);
                _knowsWhenClosed = true;
            }
            catch (SftpException ex) when (ex.StatusCode is StatusCode.OperationUnsupported or StatusCode.Failure)
            {
                // By name, below.
            }
        }

        return await NamedAsync(target).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets something on an open file. A server that refuses that is asked by name, once the name is seen to be a plain
    /// file; one that does not know the request at all, for as long as the channel lives. A plain "permission denied" is
    /// about the file, and stands.
    /// </summary>
    private async Task SetAsync(ServerTarget target, Func<SftpUploadFile, Task> onFile, Action<SftpFileAttributes> change)
    {
        if (_knowsWhenClosed && target.Kind == ServerTargetKind.Part)
        {
            await target.CloseAsync().ConfigureAwait(false);
        }

        bool unknown = false;
        if (target.Open is { } open && !_setsByName)
        {
            try
            {
                Interlocked.Increment(ref _serverRequests);
                await onFile(open).ConfigureAwait(false);
                return;
            }
            catch (SftpPathNotFoundException) when (KnowsWhenClosed(target))
            {
                await target.CloseAsync().ConfigureAwait(false);
                _knowsWhenClosed = true;
            }
            catch (SftpException ex) when (ex.StatusCode is StatusCode.OperationUnsupported or StatusCode.Failure)
            {
                unknown = ex.StatusCode == StatusCode.OperationUnsupported;
            }
        }

        SftpFileAttributes named = await NamedAsync(target).ConfigureAwait(false);
        if (named.IsSymbolicLink)
        {
            // Only what differs is sent, and a link's own size and mode are not those of the file behind it.
            named = await AttributesOfAsync(target).ConfigureAwait(false);
        }

        change(named);
        Channel().SetAttributes(target.Path, named);
        _setsByName |= unknown;
    }

    /// <summary>Sets the changed time. A server that refuses it has the file all the same (PLAN.md 7.1).</summary>
    /// <returns><see langword="false"/> when it refused.</returns>
    private async Task<bool> SetTimeAsync(ServerTarget target, DateTime changed)
    {
        if (changed == DateTime.MinValue)
        {
            return true; // not told by the server it comes from
        }

        try
        {
            await SetAsync(target, open => open.SetLastWriteTimeUtcAsync(WithinSftp(changed), CancellationToken.None), named => Stamp(named, changed)).ConfigureAwait(false);
            return true;
        }
        catch (SftpException ex) when (IsRefusal(ex))
        {
            return false;
        }
    }

    /// <summary>The server does not do it, for this file or at all. "No such file" is none: something happened to the file then.</summary>
    private static bool IsRefusal(SftpException ex) =>
        ex.StatusCode is StatusCode.PermissionDenied or StatusCode.Failure or StatusCode.OperationUnsupported;

    private Task SetLengthAsync(ServerTarget target, long length) =>
        SetAsync(target, open => open.SetLengthAsync(length, CancellationToken.None), named => named.Size = length);

    /// <summary>
    /// A server may say yes to a new length and leave the old one: a file written in place that was longer has the old
    /// one's end then. Behind a link nobody followed, the server may not be able to tell.
    /// </summary>
    private async Task EnsureLengthAsync(ServerTarget target, SftpFileAttributes there, long written)
    {
        if ((target.Kind == ServerTargetKind.Link || there.Size > written) &&
            await AttributesOfAsync(target).ConfigureAwait(false) is { IsSymbolicLink: false } now && now.Size != written)
        {
            throw new IOException("the server did not shorten it");
        }
    }

    /// <summary>Permissions, and the time when there is one, in one request.</summary>
    /// <param name="now">The open file's attributes; only what differs from them is sent.</param>
    private Task SetAttributesAsync(ServerTarget target, SftpFileAttributes now, short mode, DateTime? changed = null)
    {
        void Change(SftpFileAttributes attributes)
        {
            attributes.SetPermissions(mode);
            if (changed is { } value)
            {
                Stamp(attributes, value);
            }
        }

        return SetAsync(
            target,
            open =>
            {
                Change(now);
                return open.SetAttributesAsync(now, CancellationToken.None);
            },
            Change);
    }

    /// <summary>
    /// A finished part's permissions and time, in one request. A server that refuses the time has the file all the same,
    /// but with no other permissions than these: they are looked at again then.
    /// </summary>
    /// <returns><see langword="false"/> when the time was refused.</returns>
    private async Task<bool> FinishPartAsync(ServerTarget part, SftpFileAttributes now, short mode, DateTime changed)
    {
        try
        {
            await SetAttributesAsync(part, now, mode, changed).ConfigureAwait(false);
            return true;
        }
        catch (SftpException ex) when (IsRefusal(ex))
        {
            // Which of the two it was, the part itself tells.
        }

        SftpFileAttributes left = await AttributesOfAsync(part).ConfigureAwait(false);
        if (ModeOf(left) != mode)
        {
            await SetAttributesAsync(part, left, mode).ConfigureAwait(false);
        }

        return changed == DateTime.MinValue;
    }

    /// <summary>SFTP sets both times or none. One that the other server does not tell is not set.</summary>
    private static void Stamp(SftpFileAttributes attributes, DateTime changed)
    {
        if (changed != DateTime.MinValue)
        {
            attributes.LastAccessTimeUtc = DateTime.UtcNow;
            attributes.LastWriteTimeUtc = WithinSftp(changed);
        }
    }

    /// <summary>The last second that SFTP can tell, in 2106.</summary>
    private static readonly DateTime s_lastTime = DateTime.UnixEpoch.AddSeconds(uint.MaxValue);

    /// <summary>The nearest time that SFTP can hold, in 32 bits from 1970 on: another one would arrive as one of a wrong year.</summary>
    private static DateTime WithinSftp(DateTime changed) =>
        changed < DateTime.UnixEpoch ? DateTime.UnixEpoch : changed > s_lastTime ? s_lastTime : changed;

    /// <summary>Writes the rest of a stream into a file on the server, as fast as the connection confirms.</summary>
    private async Task WriteFromAsync(ServerTarget target, PacedStream paced, long offset, IProgress<UploadFileProgressReport> progress)
    {
        Interlocked.Increment(ref _sending);
        if (paced.Share is { } share)
        {
            progress = new SharedProgress(share, progress);
        }

        try
        {
            await (target.Open is { } open
                ? open.WriteFromAsync(paced, offset, progress, CancellationToken.None)
                : Channel().UploadFileAsync(paced, target.Path, canOverride: true, progress, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex) when (paced.ReadFailed || IsSilence(ex))
        {
            LeaveIfSilent(ex);
            if (paced.ReadFailed)
            {
                FailsOfSource();
            }

            throw;
        }
        catch (SftpException ex) when (paced.WasRead && IsBareFailure(ex))
        {
            // Also for the first bytes: the file is open, so it is not that the user may not write it.
            throw CouldNotWrite(ex);
        }
        finally
        {
            Interlocked.Decrement(ref _sending);
            paced.Share?.End();
            MarkMovedIf(paced);
        }
    }

    /// <summary>What the library says when the server sent no text of its own.</summary>
    private static readonly string s_failureWithoutText = new SftpException(StatusCode.Failure).Message;

    /// <summary>The server's answer to whatever SFTP has no code for: the word "Failure", or no word at all.</summary>
    private static bool IsBareFailure(SftpException ex) =>
        ex.StatusCode == StatusCode.Failure &&
        (string.Equals(ex.Message, "Failure", StringComparison.OrdinalIgnoreCase) || ex.Message == s_failureWithoutText);

    /// <summary>The same refusal in words that help; it stays the kind of failure it is, which decides what becomes of the part.</summary>
    private static SftpException CouldNotWrite(Exception ex) => new(StatusCode.Failure, FileWords.CouldNotWrite, ex);

    /// <summary>Gives the new part the old file's permissions, owner and group in one request; false when the server refuses.</summary>
    private async Task<bool> AdoptIdentityAsync(ServerTarget part, SftpFileAttributes made, SftpFileAttributes found)
    {
        (int user, int group) = (made.UserId, made.GroupId);
        if (user == found.UserId && group == found.GroupId && ModeOf(made) == ModeOf(found))
        {
            return true;
        }

        void Change(SftpFileAttributes attributes)
        {
            attributes.SetPermissions(ModeOf(found));
            attributes.UserId = found.UserId;
            attributes.GroupId = found.GroupId;
        }

        try
        {
            await SetAsync(
                part,
                open =>
                {
                    Change(made);
                    return open.SetAttributesAsync(made, CancellationToken.None);
                },
                Change).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SftpException or NotSupportedException)
        {
            // Only root may give a file away: the old file keeps its owner
            // because it is written into instead.
            return false;
        }
        finally
        {
            // Not sent again with the permissions after the upload: a new owner clears the setuid bits.
            made.UserId = user;
            made.GroupId = group;
        }
    }

    /// <summary>The old file's permission bits as <see cref="Renci.SshNet.SftpClient.ChangePermissions"/> takes them.</summary>
    private static short ModeOf(SftpFileAttributes found)
    {
        int mode = (found.IsUIDBitSet ? 4000 : 0) + (found.IsGroupIDBitSet ? 2000 : 0) + (found.IsStickyBitSet ? 1000 : 0) +
            (found.OwnerCanRead ? 400 : 0) + (found.OwnerCanWrite ? 200 : 0) + (found.OwnerCanExecute ? 100 : 0) +
            (found.GroupCanRead ? 40 : 0) + (found.GroupCanWrite ? 20 : 0) + (found.GroupCanExecute ? 10 : 0) +
            (found.OthersCanRead ? 4 : 0) + (found.OthersCanWrite ? 2 : 0) + (found.OthersCanExecute ? 1 : 0);
        return (short)mode;
    }

    /// <summary>A list's <c>rwxr-x---</c> in the same form.</summary>
    private static short ModeOf(string permissions)
    {
        int mode = 0;
        for (int i = 0; i < 9; i += 3)
        {
            mode = (mode * 10) + (permissions[i] == 'r' ? 4 : 0) + (permissions[i + 1] == 'w' ? 2 : 0) + (permissions[i + 2] == 'x' ? 1 : 0);
        }

        return (short)mode;
    }

    /// <summary>
    /// The file that is to be replaced as it is now, when more than a second has passed since it was looked at, and when
    /// that was. As it was then when it is gone or a link by now, or the server does not say.
    /// </summary>
    private async Task<(SftpFileAttributes File, long LookedAt)> OldFileNowAsync(string destination, SftpFileAttributes found, long lookedAt)
    {
        long now = Environment.TickCount64;
        if (now - lookedAt > 1000)
        {
            try
            {
                if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is { IsRegularFile: true } file)
                {
                    return (file, now);
                }
            }
            catch (SftpException)
            {
                // The copy itself finds out what is wrong there.
            }
        }

        return (found, lookedAt);
    }

    /// <summary>
    /// The permissions for a finished part: those the file it replaces has now, as they can have been changed while the
    /// bytes went up. When its owner or group is another one by now, only what both sets allow: what somebody has taken
    /// away stays away, and nobody gets more.
    /// </summary>
    private async Task<short> ModeNowAsync(string destination, SftpFileAttributes found, long lookedAt)
    {
        (SftpFileAttributes now, _) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
        return now.UserId == found.UserId && now.GroupId == found.GroupId
            ? ModeOf(now)
            : short.Parse(Convert.ToString(Bits(ModeOf(now)) & Bits(ModeOf(found)), 8), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The in-place path: writes into the file that is there, so its owner and
    /// permissions stay (PLAN.md 7.1), for a link, a folder that cannot take the
    /// part file, an owner the part cannot be given, or a rename the server
    /// refuses. A longer file is cut to the new length first, so a server that refuses it leaves the old one whole, and
    /// the new bytes go over the old ones: written onto itself under another name (a hard link in another folder) a file
    /// keeps its content. A stop or a failure after the cut or the first byte leaves it incomplete, and the report says so.
    /// Only the file that was seen there is written into (<see cref="OpenSeenAsync"/>).
    /// </summary>
    /// <returns><see langword="false"/> when nothing was written: the two are one file, or the copy was stopped before.</returns>
    private async Task<bool> UploadIntoExistingAsync(string localPath, string destination, string? written, SftpFileAttributes there, string toFolder, FileEntry entry, FileWork work, (long Size, DateTime Changed)? before, Batch batch)
    {
        // One file under two names has nothing to copy, and a server that empties what is opened would empty it.
        LocalSameFile same = await CheckAcrossSidesAsync(localPath, written, batch).ConfigureAwait(false);
        if (same == LocalSameFile.Same ||
            (same == LocalSameFile.Unknown && await HasSameContentAsync(localPath, destination).ConfigureAwait(false)))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
            return false;
        }

        if (_stopped)
        {
            return false;
        }

        using var source = OpenToSend(localPath);
        string named = written ?? destination;
        string real = await RealPathAsync(named, batch).ConfigureAwait(false);
        using ServerTarget file = await OpenSeenAsync(destination, named, written is null ? null : there, real).ConfigureAwait(false);
        bool wasHalf = _continued.IsHalf(real);
        _continued.MarkHalf(real);
        bool cut = file.Kind == ServerTargetKind.Link || there.Size > source.Length;
        if (cut)
        {
            try
            {
                await SetLengthAsync(file, source.Length).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SftpException or IOException)
            {
                // Refused: it is what it was.
                if (!wasHalf)
                {
                    _continued.MarkWhole(real);
                }

                throw;
            }
            catch (Exception ex)
            {
                // The connection went: nobody can tell whether it was cut.
                throw new IncompleteCopyException(ex);
            }
        }

        PacedStream paced = Paced(source);
        try
        {
            await WriteFromAsync(file, paced, 0, ProgressFor(entry.Name, toFolder, entry.Size, work)).ConfigureAwait(false);
            if (_stopped)
            {
                throw new OperationCanceledException("the copy was stopped");
            }
        }
        catch (Exception ex)
        {
            if (cut || paced.BytesRead > 0)
            {
                throw new IncompleteCopyException(ex);
            }

            // Nothing was sent: it is what it was.
            if (!wasHalf)
            {
                _continued.MarkWhole(real);
            }

            if (_stopped)
            {
                return false;
            }

            throw;
        }

        try
        {
            EnsureSourceUnchanged(localPath, before);
        }
        catch (IOException ex)
        {
            throw new IncompleteCopyException(ex, SourceChanged);
        }

        try
        {
            await EnsureLengthAsync(file, there, source.Length).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IncompleteCopyException(ex);
        }

        batch.NoteTime(await StampAndCloseAsync(file, before?.Changed ?? entry.Changed).ConfigureAwait(false));
        _continued.MarkWhole(real);
        return true;
    }

    /// <summary>
    /// Sets the time of a file written in place, and closes it: only then has the server said that every byte is there.
    /// </summary>
    /// <returns><see langword="false"/> when the server refused the time, as for someone else's file: only its owner may set it. The bytes are there (review F031).</returns>
    private async Task<bool> StampAndCloseAsync(ServerTarget file, DateTime changed)
    {
        try
        {
            bool timeKept = await SetTimeAsync(file, changed).ConfigureAwait(false);
            await file.CloseAsync().ConfigureAwait(false);
            return timeKept;
        }
        catch (Exception ex)
        {
            throw new IncompleteCopyException(ex);
        }
    }

    /// <summary>
    /// Whether a file here and one on the server hold the same bytes, read from both up to the first difference. Only
    /// then can they be one file when their folders do not tell.
    /// </summary>
    private async Task<bool> HasSameContentAsync(string localPath, string serverPath)
    {
        await using var local = OpenToSend(localPath);
        await using SftpFileStream there = await OpenSourceAsync(serverPath).ConfigureAwait(false);
        if (local.Length != there.Length)
        {
            return false;
        }

        byte[] ours = new byte[ReadBlock];
        byte[] theirs = new byte[ReadBlock];
        while (!_stopped)
        {
            int read = await there.ReadAsync(theirs, CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
            {
                return local.Position == local.Length;
            }

            int mine = await local.ReadAtLeastAsync(ours.AsMemory(0, read), read, throwOnEndOfStream: false).ConfigureAwait(false);
            if (!ours.AsSpan(0, mine).SequenceEqual(theirs.AsSpan(0, read)))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes the rest of a local file into the server part that a lost connection left (PLAN.md 7.1, 2026-12-10), and
    /// returns it still open, with its attributes; null when there is none that can be used, and the upload starts over.
    /// The file here must be the one that was cut, and what has the part's name the part that was left.
    /// </summary>
    /// <param name="now">The size and time of the file here.</param>
    /// <param name="replaced">The file that the part is to replace, as it is now; null when there is none.</param>
    private async Task<(ServerTarget File, SftpFileAttributes Made)?> ContinueUploadAsync(string localPath, string destination, (long Size, DateTime Changed)? now, SftpFileAttributes? replaced, string toFolder, FileEntry entry, FileWork work)
    {
        // After a move the file here is deleted, and a save goes up from a copy in memory: both start over.
        if (work == FileWork.Move || _batch?.ForEdit == true || !_continued.TryGet(PlaceName(destination), out CutUpload? upload) ||
            now != (upload.Size, upload.Changed))
        {
            return null;
        }

        string part = destination + ".shh-part";

        // Nobody can write into it from here on, so it is what it is compared to be.
        using var local = OpenToSend(localPath);
        if (LocalCopy.ChangeTimeOf(local) != upload.ChangeTime || (replaced is not null && upload.ChangeTime == 0))
        {
            return null;
        }

        ServerTarget? file = null;
        SftpFileAttributes? seen;
        try
        {
            // Looked at before it is opened: opening a pipe would hold up the server.
            seen = await RemoteAttributesAsync(part).ConfigureAwait(false);
            if (seen is not { IsRegularFile: true } || !IsCutPart(upload, seen, replaced))
            {
                return null;
            }

            // Somebody else's cut upload of that name, or an older one of this file, is not gone on with: its start, its
            // end and what is before the place to go on are this file's.
            await using (SftpFileStream left = await OpenSourceAsync(part).ConfigureAwait(false))
            {
                left.MaxReadAhead = 1; // three places of it are read, not all of it
                if (!await StartsWithAsync(local, left, seen.Size).ConfigureAwait(false) || !await StartsWithAsync(local, left, upload.From).ConfigureAwait(false))
                {
                    return null;
                }
            }

            file = new(part, await Channel().OpenUploadAsync(part, FileMode.Open, CancellationToken.None).ConfigureAwait(false), ServerTargetKind.File);
            SftpFileAttributes opened = await AttributesOfAsync(file).ConfigureAwait(false);
            if (!IsSameFile(seen, opened))
            {
                file.Dispose();
                return null;
            }

            upload = upload with { Accessed = opened.LastAccessTimeUtc }; // it has just been read
        }
        catch (Exception ex) when (ex is SshException or NotSupportedException or IOException { InnerException: SftpException } && !IsGone(ex) && !IsSilence(ex))
        {
            // An account that may only upload cannot read it back: then nobody can tell, and it starts over.
            file?.Dispose();
            return null;
        }
        catch
        {
            file?.Dispose();
            throw;
        }

        try
        {
            // It is this upload's from here on, whatever comes of it.
            _continued.Forget(_server.Account, PlaceName(destination));
            await WritePartAsync(file, local, destination, upload, ProgressFor(entry.Name, toFolder, entry.Size, work)).ConfigureAwait(false);
            if (_stopped)
            {
                return (file, seen);
            }

            SftpFileAttributes made = await AttributesOfAsync(file).ConfigureAwait(false);
            return made.Size == upload.Size ? (file, made) : throw new IOException(ChangedOnServer);
        }
        catch (Exception ex)
        {
            await DropPartAsync(ex, file, destination).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Whether what has the part's name can be the part that was cut: by its owner, by its length, by the time of its last
    /// byte and by its access time, which tells one from another that was made at nearly the same time. Some servers give
    /// the time of the last byte for that one too: then a new file goes on all the same, but nothing is replaced.
    /// One that is to replace a file must have that file's owner, group and permissions as they are now, or
    /// more people could read the new bytes than the old ones.
    /// </summary>
    private static bool IsCutPart(CutUpload upload, SftpFileAttributes part, SftpFileAttributes? replaced) =>
        part.UserId == upload.Owner &&
        part.Size >= upload.Confirmed && part.Size <= upload.Sent &&
        part.LastWriteTimeUtc >= upload.Made && part.LastWriteTimeUtc <= upload.Written &&
        (part.LastAccessTimeUtc == upload.Accessed || (replaced is null && part.LastAccessTimeUtc == part.LastWriteTimeUtc)) &&
        (replaced is null
            ? !upload.Replaces
            : part.UserId == replaced.UserId && part.GroupId == replaced.GroupId && ModeOf(part) == ModeOf(replaced));

    /// <summary>
    /// What an upload that begins is known by when it is cut; null for one that starts over then: a small file, also one
    /// that has grown since and goes beside others, with no limit on what is on the way, or a save.
    /// </summary>
    /// <param name="made">Its part, right after it was made.</param>
    /// <param name="madeAt">Right before that (<see cref="Environment.TickCount64"/>).</param>
    private static CutUpload? UploadOf(Stream source, (long Size, DateTime Changed)? before, SftpFileAttributes made, long madeAt, int owner, bool replaces) =>
        source is FileStream && source.Length > SmallFile && !InLane.Value && before is { } file
            ? new(file.Size, file.Changed, LocalCopy.ChangeTimeOf(source), From: 0, Confirmed: 0, Sent: 0,
                made.LastWriteTimeUtc, madeAt, made.LastWriteTimeUtc, made.LastAccessTimeUtc, owner, replaces)
            : null;

    /// <summary>
    /// Writes a file into its open part, from where <paramref name="upload"/> goes on, and remembers how far that came
    /// when the connection goes meanwhile. After a refused write there can be a hole that the part's length hides, so
    /// that part is not gone on with (review F093).
    /// </summary>
    private async Task WritePartAsync(ServerTarget part, Stream source, string destination, CutUpload? upload, ConfirmingProgress progress)
    {
        long from = upload?.From ?? 0;
        long confirmed = 0;
        long ahead = LeastBack;
        long start = from;
        source.Seek(from, SeekOrigin.Begin);
        PacedStream paced = Paced(source, from, counts: upload is not null);
        try
        {
            await WriteFromAsync(part, paced, from, new ConfirmingProgress(uploaded =>
            {
                if (upload is not null)
                {
                    paced.Came(uploaded - start);
                }

                Interlocked.Exchange(ref confirmed, Math.Max(uploaded, Interlocked.Read(ref confirmed)));
                Interlocked.Exchange(ref ahead, Math.Max(_pace.Limit + ReadBlock, Interlocked.Read(ref ahead)));
                progress.Report(uploaded);
            })).ConfigureAwait(false);
        }
        catch (Exception ex) when (upload is not null && ex is not SftpException && IsGone(ex))
        {
            // A server may answer out of order: what was on the way with the last byte it confirmed may be missing, and so
            // may a write from long before that was never answered.
            long reached = Interlocked.Read(ref confirmed);
            from = Math.Max(from, Math.Min(reached - Interlocked.Read(ref ahead), start + paced.WholeTo));
            if (from > 0)
            {
                _continued.Remember(_server.Account, PlaceName(destination), upload with
                {
                    From = from,
                    Confirmed = Math.Max(reached, upload.Confirmed),
                    Sent = Math.Max(source.Position, upload.Sent),
                    Written = upload.Made.AddMilliseconds(Environment.TickCount64 - upload.MadeAt) + ClockSlack,
                });
            }

            throw;
        }
    }

    /// <summary>How far before the last confirmed byte a cut upload goes on, at least.</summary>
    private const long LeastBack = 1024 * 1024;

    /// <summary>A server tells whole seconds, and writes what it still has a little after the line has gone.</summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(5);

    /// <summary>After a failure the part goes, but not one that the next copy goes on with.</summary>
    private async Task DropPartAsync(Exception why, ServerTarget? file, string destination)
    {
        // Closed first: a Windows server deletes no file that is open.
        LeaveIfSilent(why);
        file?.Dispose();
        if (!_continued.TryGet(PlaceName(destination), out _))
        {
            await TryDeleteServerFileAsync(destination + ".shh-part").ConfigureAwait(false);
        }
    }

    /// <summary>Makes a new file's part, writes the file into it and returns it still open.</summary>
    /// <param name="permissions">Those it gets, before its first byte; null: the server's own.</param>
    private async Task<ServerTarget> UploadNewFileAsync(string localPath, string destination, (long Size, DateTime Changed)? before, string? permissions, ConfirmingProgress progress, Batch batch)
    {
        using var source = OpenToSend(localPath);
        long madeAt = Environment.TickCount64;
        ServerTarget file = await CreatePartAnewAsync(destination + ".shh-part").ConfigureAwait(false);
        try
        {
            if (permissions is not null)
            {
                await GivePermissionsAsync(file, ModeOf(permissions), batch).ConfigureAwait(false);
            }

            CutUpload? upload = null;
            if (source.Length > SmallFile && file.Open is { } open)
            {
                try
                {
                    Interlocked.Increment(ref _serverRequests);
                    SftpFileAttributes made = await open.GetAttributesAsync(CancellationToken.None).ConfigureAwait(false);
                    upload = UploadOf(source, before, made, madeAt, made.UserId, replaces: false);
                }
                catch (SftpException)
                {
                    // Not told: a cut upload starts over.
                }
            }

            await WritePartAsync(file, source, destination, upload, progress).ConfigureAwait(false);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>The permissions of a file that is put back. A server that refuses them has it all the same, and the save says so.</summary>
    private async Task GivePermissionsAsync(ServerTarget part, short mode, Batch batch)
    {
        SftpFileAttributes made = await AttributesOfAsync(part).ConfigureAwait(false);
        if (ModeOf(made) % PermissionMask == mode)
        {
            return;
        }

        try
        {
            await SetAttributesAsync(part, made, mode).ConfigureAwait(false);
        }
        catch (SftpException ex) when (IsRefusal(ex))
        {
            batch.PermissionsRefused = true;
        }
    }

    /// <summary>A byte of this item moved: a failure now is a cut transfer, and its channel goes (vetting R3-7).</summary>
    private static void MarkMoved()
    {
        CurrentItem.Value?.Moved = true;
    }

    private static void MarkMovedIf(PacedStream paced)
    {
        if (paced.WasRead)
        {
            MarkMoved();
        }
    }

    /// <summary>
    /// How many blocks of a file to ask for at once. Small files side by side share what may be on the way (<see cref="HasRoomFor"/>).
    /// </summary>
    private int ReadsAhead()
    {
        int beside = Math.Max(1, Volatile.Read(ref _atOnce));
        return Math.Max(beside > 1 ? 1 : 2, _pace.Limit / ReadBlock / beside);
    }

    /// <param name="offset">Where in the file the first byte goes: what is before it counts as confirmed.</param>
    private PacedStream Paced(Stream source, long offset = 0, bool counts = false)
    {
        if (InLane.Value)
        {
            return new(source, () => _pace.Limit, () => 0, () => _stopped, _confirmedSignal) { Share = _beside.Begin(offset) };
        }

        Interlocked.Exchange(ref _confirmed, offset);
        return new(source, () => _pace.Limit, () => Interlocked.Read(ref _confirmed) - offset, () => _stopped, _confirmedSignal) { Counts = counts };
    }

    private ConfirmingProgress ProgressFor(string name, string toFolder, long total, FileWork work, string? route = null)
    {
        // One clock per file: a file beside others must not be timed from its
        // neighbour's start (2026-12-10).
        var fileWatch = Stopwatch.StartNew();
        if (InLane.Value)
        {
            // A small file beside others: what is confirmed of it counts for all of them (WriteFromAsync).
            return new ConfirmingProgress(uploaded => Report(name, toFolder, uploaded, total, work, fileWatch, route));
        }

        _confirmed = 0;
        long there = -1;
        return new ConfirmingProgress(uploaded =>
        {
            long previous = Interlocked.Read(ref _confirmed);
            if (there < 0)
            {
                there = previous; // where the upload goes on (Paced)
                _batch?.AddThere(there);
            }

            if (uploaded <= previous)
            {
                return;
            }

            Interlocked.Exchange(ref _confirmed, uploaded);
            _confirmedSignal.Release();
            Report(name, toFolder, uploaded, total, work, fileWatch, route, there: there);
        });
    }

    private SftpClient Channel()
    {
        Interlocked.Increment(ref _serverRequests);
        return OpenChannel();
    }

    private SftpClient OpenChannel()
    {
        ItemState? item = CurrentItem.Value;
        lock (_channelGate)
        {
            if (item?.Silence is null)
            {
                Moved();
                if (item?.Channel is { } own && _silent.Contains(own))
                {
                    // Another file had no answer on it; this one goes well.
                    return own;
                }
            }

            if (_copy is { IsConnected: false } ended && _server.HasConnection)
            {
                // The server closed this channel alone: what was asked on it fails, what comes now has another.
                ForgetChannel();
                _ = Task.Run(() => CloseChannel(ended));
            }

            _noChannel?.Throw();
            if (_copy is null)
            {
                try
                {
                    _copy = _server.OpenCopyChannel();
                    _copy.BufferSize = ReadBlock;
                }
                catch (Exception ex)
                {
                    _noChannel = ExceptionDispatchInfo.Capture(ex);
                    _unanswered = true;
                    throw;
                }
            }

            item?.Channel = _copy;
            return _copy;
        }
    }

    /// <summary>Why a file failed that had no answer, or was cut off with the channel another one had none on.</summary>
    private const string NoAnswer = "the server did not answer";

    /// <summary>The server did not answer in time, or the channel was closed under it because it did not answer another.</summary>
    private bool IsSilence(Exception ex)
    {
        ex = ex is IncompleteCopyException { InnerException: { } inner } ? inner : ex;
        return ex is SshOperationTimeoutException or TimeoutException ||
            (_unanswered && ex is InvalidOperationException or SshConnectionException && _server.HasConnection);
    }

    /// <summary>What the status line says of it too.</summary>
    private const string ConnectionLost = "connection lost";

    /// <summary>
    /// The connection went under the current item, and not only its channel. Whoever waits for an answer hears of the end a
    /// moment before the client says it. A refusal, or a failure of this PC, stays the reason, whatever became of the connection.
    /// </summary>
    private bool IsLost(Exception ex) =>
        ex is SshException and not SftpException or InvalidOperationException or System.Net.Sockets.SocketException &&
        CurrentItem.Value is { } state && ItemUsesServer(state.Item) &&
        SpinWait.SpinUntil(() => !_server.HasConnection, TimeSpan.FromMilliseconds(200));

    /// <summary>Why the current item failed, on one line.</summary>
    private string ReasonOf(Exception ex) =>
        ex is IncompleteCopyException ? OneLine(ex.Message)
        : IsSilence(ex) ? NoAnswer
        : IsLost(ex) ? ConnectionLost
        : OneLine(ex.Message);

    /// <summary>
    /// The words when a name is why the item failed; null for another reason. A name can be too long, also only with the
    /// ending of its part: that is seen by its length, and only once it was refused, as each server says something else to
    /// it and some take more.
    /// </summary>
    private static string? NameRefused(Exception ex, CopyItem item, bool moved)
    {
        if (item.Direction is CopyDirection.ToHere or CopyDirection.OnServer && RemoteFiles.IsNotFoundByName(ex, item.Entry.Name))
        {
            return RemoteFiles.NotFoundByName;
        }

        bool here = item.Direction is CopyDirection.ToHere or CopyDirection.OnThisPc;
        bool refused = here ? OneLine(ex.Message) is FileWords.NoSuchName or FileWords.PathTooLong : ex is SftpException and not SftpPermissionDeniedException;
        if (moved || !refused || item.Work == FileWork.Delete)
        {
            return null;
        }

        // Windows counts characters, on a server too.
        bool characters = here || ServerPathCase(item.ToFolder) == StringComparison.OrdinalIgnoreCase;
        string name = item.ToName ?? item.Entry.Name;
        int most = item.Entry.Kind == FileKind.Folder ? 255 : 255 - ".shh-part".Length;
        return (characters ? name.Length : System.Text.Encoding.UTF8.GetByteCount(name)) > most
            ? $"the name is too long: {most} {(characters ? "characters" : "bytes")} at most"
            : null;
    }

    private string OriginalNotRemoved(Exception ex) => $"copied, but the original could not be removed: {ReasonOf(ex)}";

    /// <summary>
    /// A server answers a channel's requests one after the other: after one it does not answer nothing comes back there
    /// any more. What the item still has to ask, and whoever comes after it, goes over a new channel. The silent one is
    /// closed at once, or, when other small files are on it, once they have ended or nothing moves
    /// (<see cref="WaitForLanesAsync"/>): a server that does answer side by side finishes them.
    /// </summary>
    private void LeaveIfSilent(Exception ex)
    {
        ex = ex is IncompleteCopyException { InnerException: { } inner } ? inner : ex;
        if (CurrentItem.Value is not { } item || ReferenceEquals(item.Silence, ex) || !IsSilence(ex))
        {
            return;
        }

        item.Silence = ex;
        LeaveChannel(item);
        if (!InLane.Value)
        {
            CloseSilent();
        }
    }

    /// <param name="by">Who had no answer; null: nobody has moved anything.</param>
    private void LeaveChannel(ItemState? by = null)
    {
        lock (_channelGate)
        {
            _unanswered = true;
            if (_copy is not null && (by is null || ReferenceEquals(_copy, by.Channel)))
            {
                _silent.Add(_copy);
                ForgetChannel();
            }
        }
    }

    private void CloseSilent()
    {
        SftpClient[] silent;
        lock (_channelGate)
        {
            silent = [.. _silent];
            _silent.Clear();
            if (_unanswered)
            {
                // A little less than the wait: the last files may have been asked a little after the first.
                _nothingMoved ??= Environment.TickCount64 - Interlocked.Read(ref _byteAt) > (RemoteFiles.AnswerWait - StopWait).TotalMilliseconds;
            }
        }

        foreach (SftpClient channel in silent)
        {
            CloseChannel(channel);
        }
    }

    /// <summary>
    /// Nothing is under way on the channel any more: silent ones go, and the server is asked for a channel again. The
    /// silence counts toward giving up when no byte moved meanwhile: on a slow line one file waits so long behind the others'.
    /// </summary>
    private void EndSilence(Batch batch)
    {
        if (!_unanswered)
        {
            return;
        }

        CloseSilent();
        lock (_channelGate)
        {
            if (_noChannel is not null || _nothingMoved == true)
            {
                batch.NotAnswered();
            }
            else
            {
                batch.Answered();
            }

            _noChannel = null;
            _nothingMoved = null;
            _unanswered = false;
        }
    }

    /// <summary>
    /// The parts of files that had no answer go when the batch ends, not at once: a server that only paused does what was
    /// asked of it later, and would make a part after its delete. All have one short wait together, as it may still be silent.
    /// </summary>
    private async Task RemovePartsLeftAsync(Batch batch)
    {
        string[] parts = [.. _partsLeft.Distinct()];
        _partsLeft.Clear();
        if (parts.Length == 0 || !_server.HasConnection)
        {
            return;
        }

        using var limit = new CancellationTokenSource();
        await Task.WhenAll(parts.Select(RemoveAsync)).ConfigureAwait(false);
        if (_unanswered || limit.IsCancellationRequested)
        {
            // The next batch asks for a channel of its own.
            DropChannel();
            _nothingMoved = null;
            _unanswered = false;
        }

        async Task RemoveAsync(string part)
        {
            string destination = part[..^".shh-part".Length];
            try
            {
                SftpClient channel = Channel();
                limit.CancelAfter(StopWait);

                // Not one that another tab writes by now, or that the next copy goes on with.
                using IDisposable? alone = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
                if (alone is not null && !_continued.TryGet(PlaceName(destination), out _))
                {
                    await channel.DeleteFileAsync(part, limit.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException or OperationCanceledException)
            {
                // It is not there, or it stays: the next copy of that file replaces it.
            }
        }
    }

    /// <summary>Under <see cref="_channelGate"/>: the next request opens another channel.</summary>
    private void ForgetChannel()
    {
        _copy = null;
        _setsByName = false;
        _knowsWhenClosed = false;
    }

    private async Task PingAsync()
    {
        // The panes' channel may be held by the server: the copy, on its own, does not wait for that.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            _pace.Report(await _server.PingAsync(limit.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // A dead connection ends the copy; the copy itself reports it. Nothing may leave here:
            // the batch is off the queue already, and whoever waits for it would wait for ever.
        }
    }

    private void DropChannel()
    {
        SftpClient? copy;
        lock (_channelGate)
        {
            copy = _copy;
            _noChannel = null;
            ForgetChannel();
        }

        CloseSilent();
        CloseChannel(copy);
    }

    private static void CloseChannel(SftpClient? channel)
    {
        try
        {
            channel?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // A dead channel is already gone. Nothing may leave here: the queue would stop for good, with nobody told.
        }
    }

    /// <summary>
    /// A name's attributes and path, or for a link those of what it points at; the link's own and no path when it
    /// cannot be followed.
    /// </summary>
    private async Task<(SftpFileAttributes Attributes, string? Path)> BehindLinkAsync(string path, SftpFileAttributes found)
    {
        if (!found.IsSymbolicLink)
        {
            return (found, path);
        }

        try
        {
            string target = await Channel().ResolvePathAsync(path, CancellationToken.None).ConfigureAwait(false);
            return await RemoteAttributesAsync(target).ConfigureAwait(false) is { IsSymbolicLink: false } there ? (there, target) : (found, null);
        }
        catch (SshException)
        {
            return (found, null);
        }
    }

    /// <summary>
    /// One name's attributes, or null when it is not there. It asks for the one
    /// name: listing the whole folder for every file was round 1's cost.
    /// </summary>
    private async Task<SftpFileAttributes?> RemoteAttributesAsync(string path)
    {
        try
        {
            return await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Removes a part as the path it is: a planted link goes, its target stays.</summary>
    private async Task DeleteRemoteFileAsync(string path)
    {
        try
        {
            await Channel().DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            // Nothing to remove.
        }
    }

    /// <summary>The connection itself is gone: nothing more can be copied on it.</summary>
    private bool IsGone(Exception ex, CopyItem? item = null)
    {
        if (item is not null && !ItemUsesServer(item))
        {
            return false;
        }

        if (ex is IncompleteCopyException { InnerException: { } inner })
        {
            ex = inner;
        }

        return !_server.HasConnection || (ex is SshConnectionException or ObjectDisposedException && !_unanswered);
    }

    /// <summary>
    /// A refusal or a local disk error leaves the copy channel usable, so the
    /// next file does not pay a new channel (vetting F-3). A cut transfer, a
    /// timeout or a connection error drops it, and so does any failure once a
    /// byte of the item moved (CopyEntryAsync).
    /// </summary>
    private bool KeepsChannel(Exception ex, CopyItem? item = null) =>
        !IsGone(ex, item) &&
        ex is not (IncompleteCopyException or SshOperationTimeoutException or TimeoutException) &&
        ex is SftpPermissionDeniedException or SftpPathNotFoundException or IOException or UnauthorizedAccessException;

    /// <summary>Reports on the upload's own thread, in order, not on the thread pool.</summary>
    /// <summary>
    /// Reports on the upload's own thread, in order, not on the thread pool. A
    /// continued upload counts its bytes itself (2026-12-10).
    /// </summary>
    private sealed class ConfirmingProgress(Action<long> report) : IProgress<UploadFileProgressReport>
    {
        public void Report(UploadFileProgressReport value) => Report((long)value.TotalBytesUploaded);

        public void Report(long uploaded) => report(uploaded);
    }

    /// <summary>Gives room to the files beside it with every confirmation, then reports as the file's own progress does.</summary>
    private sealed class SharedProgress(SharedPace.Share share, IProgress<UploadFileProgressReport> own) : IProgress<UploadFileProgressReport>
    {
        public void Report(UploadFileProgressReport value)
        {
            share.Confirm((long)value.TotalBytesUploaded);
            own.Report(value);
        }
    }

    private static void DeleteLocal(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A part that cannot be deleted is not the copy's failure.
        }
    }

    /// <summary>A part that a connection or server failure or a Stop left, cut from this source, or a whole one that could not be put in place.</summary>
    private static bool PartCanContinue(string part, (long Size, DateTime Changed) source)
    {
        var info = new FileInfo(part);
        return info.Exists &&
            !info.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            info.LastWriteTimeUtc == source.Changed &&
            info.Length > 0 &&
            info.Length <= source.Size;
    }

    /// <summary>
    /// Whether the part is of this very file, by 16 pieces of 64 KiB from its start to its end. Its size and time do not say
    /// it: whatever came out of one archive has one time, and a newer version of the file can have the old one's. Two
    /// images can also have the same start and the same padding, so its two ends alone do not say it either.
    /// </summary>
    private async Task<bool> IsPartOfAsync(string part, long length, string remotePath)
    {
        FileStream here;
        try
        {
            here = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (UnauthorizedAccessException)
        {
            // It has the access rules of the file it is to replace, which may not let the user read it.
            return false;
        }

        await using (here)
        {
            await using SftpFileStream there = await OpenSourceAsync(remotePath).ConfigureAwait(false);
            there.MaxReadAhead = 1; // pieces of it are read, not all of it
            return await StartsWithAsync(there, here, length, pieces: 16).ConfigureAwait(false);
        }
    }

    /// <param name="pieces">How many pieces are compared, spread evenly: two are the start and the end.</param>
    private static async Task<bool> StartsWithAsync(Stream whole, Stream part, long length, int pieces = 2)
    {
        byte[] first = new byte[ReadBlock];
        byte[] second = new byte[ReadBlock];
        long last = Math.Max(0, length - ReadBlock);
        foreach (long at in Enumerable.Range(0, pieces).Select(piece => last * piece / (pieces - 1)).Distinct())
        {
            int wanted = (int)Math.Min(ReadBlock, length - at);
            whole.Seek(at, SeekOrigin.Begin);
            part.Seek(at, SeekOrigin.Begin);
            int one = await whole.ReadAtLeastAsync(first.AsMemory(0, wanted), wanted, throwOnEndOfStream: false).ConfigureAwait(false);
            int other = await part.ReadAtLeastAsync(second.AsMemory(0, wanted), wanted, throwOnEndOfStream: false).ConfigureAwait(false);
            if (one != wanted || other != wanted || !first.AsSpan(0, wanted).SequenceEqual(second.AsSpan(0, wanted)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A part with bytes is a partial file a later attempt continues; an empty
    /// one is deleted, so a refused download leaves nothing behind (vetting
    /// F-1).
    /// </summary>
    /// <returns>Whether there is one now that has the source's time.</returns>
    private static bool KeepPartIfAny(string part, DateTime? changed)
    {
        try
        {
            if (new FileInfo(part) is { Exists: true } info && info.Length > 0)
            {
                KeepPart(part, changed);
                return changed is { } time && File.GetLastWriteTimeUtc(part) == time;
            }

            DeleteLocal(part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next attempt to this name deletes it.
        }

        return false;
    }

    /// <summary>
    /// Keeps the part of a copy that was cut or stopped, marked with the
    /// source's time so the next attempt recognises it (PLAN.md 7.1).
    /// </summary>
    private static void KeepPart(string part, DateTime? changed)
    {
        try
        {
            if (changed is { } value && value != DateTime.MinValue)
            {
                File.SetLastWriteTimeUtc(part, value);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <param name="there">What an earlier copy had brought of the file: it is done, but says nothing about the speed.</param>
    private void Report(string name, string toFolder, long done, long total, FileWork work, Stopwatch fileWatch, string? route = null, string? waits = null, long there = 0)
    {
        Moved();
        if (done > 0)
        {
            Interlocked.Exchange(ref _byteAt, Environment.TickCount64);
        }

        DateTime now = DateTime.UtcNow;
        bool last = total > 0 && done == total;

        // The line's gate is the file's own too: a lane's first read can arrive
        // 10 ms after its clock started, read ahead of the wire, and done over
        // 10 ms is many times the link (2026-12-10).
        // A delete's report has no total and its own clock is new, so only the
        // line's shared gate applies to it (vetting F-4).
        bool delete = work == FileWork.Delete;
        if (!last && (now - _lastReport < ReportInterval || (!delete && fileWatch.Elapsed < ReportInterval)))
        {
            return;
        }

        _lastReport = now;
        double seconds = fileWatch.Elapsed.TotalSeconds;
        Batch? batch = _batch;
        int fileNumber = Math.Max(1, batch?.FileNumber ?? 1);
        int? fileCount = null;
        long? batchTotal = null;
        if (batch?.Counted is { } counted && counted.Count > 0)
        {
            fileCount = counted.Count;
            batchTotal = counted.Total;
        }

        long batchDone = (batch?.DoneBefore ?? 0) + done;
        double batchSeconds = batch?.BatchWatch.Elapsed.TotalSeconds ?? 0;
        var progress = new CopyProgress(
            name,
            toFolder,
            done,
            total,
            seconds > 0 ? (done - there) / seconds : 0,
            work,
            fileNumber,
            fileCount,
            batchDone,
            batchTotal,
            batchSeconds > 0 ? Math.Max(0, batchDone - (batch?.There ?? 0)) / batchSeconds : 0,
            route,
            batch?.ForEdit == true,
            waits);
        if (_caller is { } caller)
        {
            caller.Post(_ => Progressed?.Invoke(progress), null);
        }
        else
        {
            Progressed?.Invoke(progress);
        }
    }

    /// <summary>
    /// A server file, to read. A Windows server answers a file that another program
    /// has locked with a bare "Failure" (measured 2026-12-22): the reason says what that can mean.
    /// </summary>
    private async Task<SftpFileStream> OpenSourceAsync(string path)
    {
        try
        {
            return await Channel().OpenAsync(path, FileMode.Open, FileAccess.Read, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
        {
            throw new IOException(FileWords.CouldNotOpen, ex);
        }
    }

    /// <summary>
    /// Closes a server file that was read. When the server has stopped answering nobody waits for that: it would be
    /// another minute, and the file goes with its channel.
    /// </summary>
    private readonly struct SourceEnd(SftpFileStream source) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Task closing = source.DisposeAsync().AsTask();
            if (CurrentItem.Value?.Silence is null)
            {
                await closing.ConfigureAwait(false);
                return;
            }

            _ = closing.ContinueWith(static left => _ = left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    private static string OneLine(string message)
    {
        string line = FileWords.Reason(message);
        return line.Length == 0 ? "the copy failed" : line;
    }

    /// <summary>How far a listing has got: files only, sizes as the copy counts them.</summary>
    private sealed class Counted
    {
        public int Files;
        public long Bytes;
    }

    /// <summary>
    /// Walks the batch's folders beside its copy and records their file count and
    /// byte total (PLAN.md 7.1). It is cancelled with the batch; a folder that
    /// cannot be listed is left out; at <see cref="ListingCap"/> files it gives
    /// up and the line keeps today's form.
    /// </summary>
    private async Task ListBatchAsync(Batch batch, CancellationToken stop)
    {
        var counted = new Counted();
        SftpClient? listing = null;
        try
        {
            // Of a folder that is tried again only what did not come counts.
            var items = new Stack<CopyItem>(batch.Items);
            while (items.TryPop(out CopyItem? item))
            {
                stop.ThrowIfCancellationRequested();
                if (item.Work == FileWork.Delete)
                {
                    continue;
                }

                if (item.Entry.Kind != FileKind.Folder)
                {
                    counted.Files++;
                    counted.Bytes += item.Entry.Size;
                }
                else if (item.Last?.Inside is { } inside)
                {
                    foreach (CopyItem child in inside)
                    {
                        items.Push(child);
                    }
                }
                else
                {
                    switch (item.Direction)
                    {
                        case CopyDirection.ToHere:
                        case CopyDirection.OnServer:
                            listing ??= ListingChannel();
                            await CountRemoteAsync(listing, _server.Join(item.FromFolder, item.Entry.Name), batch.Filter, counted, stop).ConfigureAwait(false);
                            break;
                        case CopyDirection.ToServer:
                        case CopyDirection.OnThisPc:
                            await CountLocalAsync(Path.Combine(item.FromFolder, item.Entry.Name), item.Seen is not null, batch.Filter, counted, stop).ConfigureAwait(false);
                            break;
                        default:
                            throw new NotSupportedException("unknown copy direction");
                    }
                }

                if (counted.Files >= ListingCap)
                {
                    return;
                }
            }

            batch.SetCount(counted.Files, counted.Bytes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException or ObjectDisposedException
            or NotSupportedException or InvalidOperationException or System.Net.Sockets.SocketException or TimeoutException or ArgumentException)
        {
            // A listing that fails is not the copy's error: the line keeps today's form.
            // Nothing may escape: this task is not awaited, and an unobserved
            // exception is written as a crash report.
        }
        finally
        {
            RemoteFiles.LetGo(listing);
        }
    }

    private SftpClient ListingChannel()
    {
        // The copy's own first: the server may allow only one more, and the count can be done without.
        _ = OpenChannel();
        SftpClient listing = _server.OpenCopyChannel();
        listing.BufferSize = ReadBlock;
        return listing;
    }

    private async Task CountLocalAsync(string path, bool synchronise, FileFilter filter, Counted counted, CancellationToken stop)
    {
        IReadOnlyList<FileEntry> entries;
        try
        {
            entries = await here.ListAsync(path, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (FileEntry entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            if (counted.Files >= ListingCap)
            {
                return;
            }

            if (entry.Kind == FileKind.Folder && filter.Takes(entry.Name, folder: true))
            {
                await CountLocalAsync(Path.Combine(path, entry.Name), synchronise, filter, counted, stop).ConfigureAwait(false);
            }
            else if ((synchronise ? entry.AsItIs : entry).Kind == FileKind.File && filter.Takes(entry.Name, folder: false))
            {
                // A link inside a copied folder is skipped by the copy, so it is not counted.
                counted.Files++;
                counted.Bytes += entry.Size;
            }
        }
    }

    private async Task CountRemoteAsync(SftpClient listing, string path, FileFilter filter, Counted counted, CancellationToken stop)
    {
        var children = new List<ISftpFile>();
        try
        {
            await foreach (ISftpFile child in listing.ListDirectoryAsync(path, stop).ConfigureAwait(false))
            {
                if (child.Name is not ("." or ".."))
                {
                    children.Add(child);
                }
            }
        }
        catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (ISftpFile child in children)
        {
            stop.ThrowIfCancellationRequested();
            if (counted.Files >= ListingCap)
            {
                return;
            }

            if (child.IsSymbolicLink)
            {
                // Skipped by the copy, so not counted (and never followed).
            }
            else if (child.IsDirectory && filter.Takes(child.Name, folder: true))
            {
                await CountRemoteAsync(listing, _server.Join(path, child.Name), filter, counted, stop).ConfigureAwait(false);
            }
            else if (child.IsRegularFile && filter.Takes(child.Name, folder: false))
            {
                counted.Files++;
                counted.Bytes += child.Length;
            }
        }
    }

    /// <summary>How the reason of a copy that left half a file on the server begins.</summary>
    internal const string Incomplete = "incomplete on the server";

    private sealed class IncompleteCopyException(Exception inner, string? why = null)
        : Exception((why ?? Refusal(inner)) is { } reason ? $"{Incomplete} · {reason}" : Incomplete, inner)
    {
        /// <summary>What the server said to it, when that says something.</summary>
        private static string? Refusal(Exception ex) => ex is SftpException refused && !IsBareFailure(refused) ? refused.Message : null;
    }

    private sealed class Batch
    {
        private int _leftOut;
        private readonly CopyOptions _options;
        private readonly List<CopyItem> _notCome = [];

        public Batch(IReadOnlyList<CopyItem> items, CopyOptions options)
        {
            _options = options;
            Filter = options.Filter;
            ForEdit = options.ForEdit;
            switch (options.Existing)
            {
                case ExistingRule.Ask:
                    break;
                case ExistingRule.Overwrite:
                    OverwriteAll = true;
                    break;
                case ExistingRule.Skip:
                    SkipAll = true;
                    break;
                case ExistingRule.OverwriteOlder:
                    OverwriteOlder = true;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options), options.Existing, "unknown existing-file rule");
            }

            var kept = new List<CopyItem>(items.Count);
            foreach (CopyItem item in items)
            {
                if (Filter.Takes(item.Entry.Name, item.Entry.Kind == FileKind.Folder))
                {
                    kept.Add(item);
                }
                else
                {
                    AddLeftOut();
                }
            }

            Items = kept;
            DeletesWait = kept.Exists(item => item.Work == FileWork.Delete && item.Seen is not null) &&
                kept.Exists(item => item.Work != FileWork.Delete);
        }

        public List<CopyItem> Items { get; }

        /// <summary>A synchronise's batch: its deletes come after its copies, and only when these went well.</summary>
        public bool DeletesWait { get; }

        private bool? _mayDelete;

        /// <summary>Decided once, at the first delete: every copy is done by then, and a delete that fails holds back no other.</summary>
        public bool MayDelete() => !DeletesWait || (_mayDelete ??= !Skipped.Any() && !Failed.Any(problem => problem.Reason != RulesNotKept));

        public FileFilter Filter { get; }

        /// <summary>A server file's edit copy or save (<see cref="CopyOptions.Edit"/>).</summary>
        public bool ForEdit { get; }

        public TaskCompletionSource<CopyReport> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Small files copy beside each other (CopyAllAsync): every count and list
        // here is changed from several tasks at once.
        private int _copied;
        private int _moved;
        private int _deleted;
        private int _fileNumber;
        private long _doneBefore;

        public int Copied => Volatile.Read(ref _copied);

        public int Moved => Volatile.Read(ref _moved);

        public int Deleted => Volatile.Read(ref _deleted);

        public int LeftOut => Volatile.Read(ref _leftOut);

        private int _foldersCopied;
        private int _foldersMoved;
        private int _foldersRenamed;

        /// <summary>
        /// A folder is done with. One that was there already, and whose original stays, is nothing that was done; nor is
        /// one made for a move that left something in the original.
        /// </summary>
        public void AddFolder(bool copied, bool moved)
        {
            if (moved)
            {
                Interlocked.Increment(ref _foldersMoved);
            }
            else if (copied)
            {
                Interlocked.Increment(ref _foldersCopied);
            }
        }

        /// <summary>A folder went by one rename, with all that is in it.</summary>
        public void AddRenamedFolder()
        {
            AddMoved();
            Interlocked.Increment(ref _foldersRenamed);
            Interlocked.Increment(ref _foldersMoved);
        }

        /// <inheritdoc cref="CopyReport.Fetched"/>
        public (long Size, DateTime Changed)? Fetched { get; set; }

        /// <inheritdoc cref="CopyReport.FetchedPermissions"/>
        public string? FetchedPermissions { get; set; }

        public volatile bool OverwriteAll;

        /// <summary><see cref="OverwriteAll"/> is an answer to a question of this batch, not the rule it came with.</summary>
        private volatile bool _answeredAll;

        public void AnswerOverwriteAll()
        {
            _answeredAll = true;
            OverwriteAll = true;
        }

        /// <summary>Whether a file there is replaced without a question.</summary>
        /// <param name="another">It is tried again, and what is there is not what the rule was chosen for.</param>
        public bool Replaces(bool another) => OverwriteAll && (!another || _answeredAll);

        /// <summary>Replace only files there that are more than 2 s older (PLAN.md 7.1).</summary>
        public volatile bool OverwriteOlder;

        public volatile bool SkipAll;

        /// <summary>One file waited its whole time for another program to let go: the others do not wait (<see cref="PutInPlaceAsync"/>).</summary>
        public volatile bool HeldInVain;

        public volatile bool Stopped;

        private volatile bool _timeNotKept;

        /// <summary>Something was copied: whether it has its changed time (<see cref="CopyReport.TimeNotKept"/>).</summary>
        public void NoteTime(bool kept)
        {
            if (!kept)
            {
                _timeNotKept = true;
            }
        }

        /// <inheritdoc cref="CopyReport.PartKept"/>
        public volatile bool PartKept;

        /// <inheritdoc cref="CopyReport.PermissionsRefused"/>
        public bool PermissionsRefused { get; set; }

        private const string AndAllAfter = "left, and all after it: ";

        /// <summary>So many times in a row the server is waited for in vain.</summary>
        private const int MostSilences = 3;

        /// <summary>The <see cref="Silences"/> there were when it last answered.</summary>
        private volatile int _answeredAfter;

        /// <summary>How often it did not answer one file, or those that went side by side, or gave no channel.</summary>
        public int Silences { get; private set; }

        /// <summary>The connection, or its part for files, went while the server was used (<see cref="IsGone"/>).</summary>
        public volatile bool Gone;

        /// <summary>To go on is of no use: nobody is there, or each file would wait out its minute, for as many as there are.</summary>
        public bool GivesUp => Gone || Silences - _answeredAfter >= MostSilences;

        /// <summary>It gave up, and something was left that nobody tried.</summary>
        public bool LeftSome { get; private set; }

        public void NotAnswered() => Silences++;

        public void Answered() => _answeredAfter = Silences;

        /// <summary>One that still waited for its question.</summary>
        public void Leave(string name, string why)
        {
            LeftSome = true;
            Failed.AddNamed(new CopyProblem(name, $"left: {why}"));
        }

        /// <summary>Names the first one nobody tried, in full, as it can be deep in a tree; what comes after it there, and after its folders, is left too.</summary>
        public void LeaveFrom(string path, string why)
        {
            LeftSome = true;
            if (!Failed.Any(problem => problem.Reason.StartsWith(AndAllAfter, StringComparison.Ordinal)))
            {
                Failed.AddNamed(new CopyProblem(path, AndAllAfter + why));
            }
        }

        /// <summary>The file being copied, 1-based, files only (PLAN.md 7.1); with small files at once, the last one started.</summary>
        public int FileNumber => Volatile.Read(ref _fileNumber);

        private readonly object _countGate = new();
        private int _fileCount;
        private long _fileTotal;

        /// <summary>The listing's cancellation: a batch that ends stops its walk (PLAN.md 7.1).</summary>
        public CancellationTokenSource ListingStop { get; } = new();

        /// <summary>The tree listing started beside the copy; null for a batch of files.</summary>
        public Task? Listing { get; set; }

        /// <summary>The server a server-using batch started on.</summary>
        public RemoteFiles? Server { get; set; }

        /// <summary>The file count and byte total, once known; null while the listing runs or when it was capped.</summary>
        public (int Count, long Total)? Counted
        {
            get
            {
                lock (_countGate)
                {
                    return _fileCount > 0 ? (_fileCount, _fileTotal) : null;
                }
            }
        }

        /// <summary>Sets the count and the total together, so a report never sees one without the other.</summary>
        public void SetCount(int count, long total)
        {
            lock (_countGate)
            {
                _fileCount = count;
                _fileTotal = total;
            }
        }

        /// <summary>The bytes of this batch's files finished before the current one.</summary>
        public long DoneBefore => Interlocked.Read(ref _doneBefore);

        /// <summary>What earlier copies had brought of the files this one went on with.</summary>
        public long There => Interlocked.Read(ref _there);

        private long _there;

        /// <summary>That of the last file that did not go beside others.</summary>
        private long _thereOfLast;

        public void AddThere(long bytes)
        {
            Interlocked.Add(ref _there, bytes);
            Interlocked.Exchange(ref _thereOfLast, bytes);
        }

        /// <summary>The file it went on with is sent from its start after all.</summary>
        public void StartsOver() => Interlocked.Add(ref _there, -Interlocked.Exchange(ref _thereOfLast, 0));

        public void AddCopied() => Interlocked.Increment(ref _copied);

        public void AddMoved() => Interlocked.Increment(ref _moved);

        public void AddDeleted() => Interlocked.Increment(ref _deleted);

        public void AddLeftOut() => Interlocked.Increment(ref _leftOut);

        public void NextFile() => Interlocked.Increment(ref _fileNumber);

        public void PreviousFile() => Interlocked.Decrement(ref _fileNumber);

        public void AddDone(long bytes) => Interlocked.Add(ref _doneBefore, bytes);

        /// <summary>The batch's clock, for the progress line's speed and time left.</summary>
        public Stopwatch BatchWatch { get; } = Stopwatch.StartNew();

        public Problems Skipped { get; } = new();

        public Problems Failed { get; } = new(didNotCome: true);

        /// <summary>A marked item that did not come, or of which something did not.</summary>
        public void AddNotCome(CopyItem item)
        {
            lock (_notCome)
            {
                _notCome.Add(item);
            }
        }

        public Problems Grew { get; } = new();

        public Names Written { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Claims Claims { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Names ServerWritten { get; } = new(StringComparer.Ordinal);

        public Claims ServerClaims { get; } = new(StringComparer.Ordinal);

        public System.Collections.Concurrent.ConcurrentDictionary<string, string> ResolvedFolders { get; } = new(StringComparer.Ordinal);

        public System.Collections.Concurrent.ConcurrentDictionary<string, string> ResolvedLocalFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Whether a folder here and one on the server are one, by the two paths.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<(string Here, string There), Lazy<Task<bool?>>> OneFolder { get; } = new();

        /// <summary>Two folders that a file with another name has shown to be two (<see cref="AskByRenameAsync"/>).</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<(string Here, string There), bool> TwoFolders { get; } = new();

        /// <summary>It has been taken from the queue; one that never was did not even begin.</summary>
        public volatile bool Began;

        public CopyReport Report() => new(Copied, Skipped.ToList(), Failed.ToList(), Stopped) { NeverBegan = !Began, Moved = Moved, Deleted = Deleted, Grew = Grew.ToList(), LeftOut = LeftOut, FoldersCopied = _foldersCopied, FoldersMoved = _foldersMoved, FoldersRenamed = _foldersRenamed, Fetched = Fetched, FetchedPermissions = FetchedPermissions, NothingDeleted = DeletesWait && _mayDelete != true, TimeNotKept = _timeNotKept, PartKept = PartKept, PermissionsRefused = PermissionsRefused, NotCome = _notCome.Count > 0 ? [new CopyAgain(_notCome, _options)] : [] };
    }

    /// <summary>A batch's skipped, failed or grown names, added to from several tasks at once.</summary>
    /// <param name="didNotCome">The item that is named did not come, but for one that only lost its old access rules.</param>
    private sealed class Problems(bool didNotCome = false) : IEnumerable<CopyProblem>
    {
        private readonly List<CopyProblem> _items = [];

        /// <summary>One of the item that is copied now, by its name in its folder: told with the folders before it.</summary>
        public void Add(CopyProblem problem)
        {
            if (didNotCome && problem.Reason != RulesNotKept)
            {
                CurrentItem.Value?.Failed = true;
            }

            AddNamed(CurrentItem.Value?.Item.Within is { Length: > 0 } within ? problem with { Name = within + problem.Name } : problem);
        }

        /// <summary>One whose name has its folders already.</summary>
        public void AddNamed(CopyProblem problem)
        {
            lock (_items)
            {
                _items.Add(problem);
            }
        }

        public IEnumerator<CopyProblem> GetEnumerator()
        {
            lock (_items)
            {
                return _items.ToList().GetEnumerator();
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The paths a batch has written, from several tasks at once.</summary>
    private sealed class Names(StringComparer comparison)
    {
        private readonly HashSet<string> _items = new(comparison);

        public void Add(string path)
        {
            lock (_items)
            {
                _items.Add(path);
            }
        }

        public bool Contains(string path)
        {
            lock (_items)
            {
                return _items.Contains(path);
            }
        }
    }

    /// <summary>Local destinations by the server path copying to them; this PC's names ignore case.</summary>
    private sealed class Claims(StringComparer comparison)
    {
        private readonly Dictionary<string, string> _owners = new(comparison);

        public bool TryClaim(string destination, string owner)
        {
            lock (_owners)
            {
                return _owners.TryAdd(destination, owner) || string.Equals(_owners[destination], owner, StringComparison.Ordinal);
            }
        }
    }

    private sealed class RunTotals
    {
        /// <summary>No batch but edits' so far: they are never added.</summary>
        private bool _nothing = true;

        public int Copied { get; set; }

        public int Moved { get; set; }

        public int Deleted { get; set; }

        public int LeftOut { get; set; }

        public int FoldersCopied { get; set; }

        public int FoldersMoved { get; set; }

        public int FoldersRenamed { get; set; }

        public bool Stopped { get; set; }

        public bool NothingDeleted { get; set; }

        public bool TimeNotKept { get; set; }

        public bool PartKept { get; set; }

        public List<CopyProblem> Skipped { get; } = [];

        public List<CopyProblem> Failed { get; } = [];

        public List<CopyProblem> Grew { get; } = [];

        public List<CopyAgain> NotCome { get; } = [];

        public void Add(CopyReport report)
        {
            _nothing = false;
            Copied += report.Copied;
            Moved += report.Moved;
            Deleted += report.Deleted;
            LeftOut += report.LeftOut;
            FoldersCopied += report.FoldersCopied;
            FoldersMoved += report.FoldersMoved;
            FoldersRenamed += report.FoldersRenamed;
            Stopped |= report.Stopped;
            NothingDeleted |= report.NothingDeleted;
            TimeNotKept |= report.TimeNotKept;
            PartKept |= report.PartKept;
            Skipped.AddRange(report.Skipped);
            Failed.AddRange(report.Failed);
            Grew.AddRange(report.Grew);
            NotCome.AddRange(report.NotCome);
        }

        public CopyReport ToReport() => new(Copied, Skipped, Failed, Stopped) { Moved = Moved, Deleted = Deleted, Grew = Grew, LeftOut = LeftOut, FoldersCopied = FoldersCopied, FoldersMoved = FoldersMoved, FoldersRenamed = FoldersRenamed, NothingDeleted = NothingDeleted, TimeNotKept = TimeNotKept, PartKept = PartKept, NotCome = NotCome, Nothing = _nothing };
    }
}
