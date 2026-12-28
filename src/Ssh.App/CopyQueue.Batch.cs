using System.Diagnostics;
using Renci.SshNet;

namespace Ssh.App;

// Batches and their report, and each item with what did not come of it.
public sealed partial class CopyQueue
{
    private sealed class ItemState(CopyItem item, ItemState? folder)
    {
        private readonly List<CopyItem> _inside = [];

        public CopyItem Item => item;

        /// <summary>The copied folder it is in; null for a marked item.</summary>
        public ItemState? Folder => folder;

        /// <summary>For a folder that shares the lanes of the one it is in (<see cref="RunsOn"/>), else null.</summary>
        public LaneSet? Lanes { get; init; }

        /// <summary>Its walk, and what of it is in a lane, waits for its question or is a folder that has not ended.</summary>
        private int _open = 1;

        /// <summary>A folder that was newly made and walked to its end.</summary>
        public bool Copied { get; set; }

        /// <summary>What to do when the last of it has ended, which can be long after its walk.</summary>
        public Action? AtEnd { get; set; }

        /// <summary>Only the walk through the tree calls this and <see cref="Ended"/>, never a lane.</summary>
        public void Began() => _open++;

        public void Ended()
        {
            if (--_open == 0)
            {
                AtEnd?.Invoke();
            }
        }

        /// <summary>It did not come.</summary>
        public bool Failed { get; set; }

        /// <summary>A folder whose files have had their turn, or are having it.</summary>
        public bool Entered { get; set; }

        /// <summary>The size and time of the file there when it was decided what to do.</summary>
        public (long Size, DateTime Changed)? There { get; set; }

        /// <summary>The place was looked at, and no file was there.</summary>
        public bool NothingThere { get; set; }

        /// <inheritdoc cref="LastTime"/>
        public bool Made { get; set; }

        /// <summary>Small files call this from several tasks at once.</summary>
        public void AddInside(CopyItem notCome)
        {
            lock (_inside)
            {
                _inside.Add(notCome);
            }
        }

        /// <summary>The item for Try Again, if it or something in it did not come.</summary>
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

        /// <summary>A byte of it has moved (<see cref="KeepsChannel"/>).</summary>
        public bool Moved { get; set; }

        /// <summary>The name of the file there that is being overwritten; failures are reported under it.</summary>
        public string? Over { get; set; }

        /// <summary>It is the source file that failed, so it is reported by its own name.</summary>
        public bool OfSource { get; set; }

        /// <summary>The channel it asked on last.</summary>
        public SftpClient? Channel { get; set; }

        /// <summary>What showed the server is not answering (<see cref="LeaveIfSilent"/>).</summary>
        public Exception? Silence { get; set; }
    }

    /// <summary>Later failures belong to the file there with this name; null: to the item itself again.</summary>
    private static void FailsAs(string? there) => CurrentItem.Value?.Over = there;

    /// <summary>What fails from now on is the source file.</summary>
    private static void FailsOfSource() => CurrentItem.Value?.OfSource = true;

    /// <summary>For Try Again: if no file was there, one that is found later has appeared since.</summary>
    private static void NoteThere(bool isThere)
    {
        if (!isThere)
        {
            CurrentItem.Value?.NothingThere = true;
        }
    }

    /// <summary>Call this before making the folder: the server may make it and then vanish before answering.</summary>
    private static void NoteMade() => CurrentItem.Value?.Made = true;

    /// <summary>Records an item that nobody tried, keeping what was known, so Try Again does it.</summary>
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

        /// <summary>For Synchronise: deletes run after the copies, and only if those went well.</summary>
        public bool DeletesWait { get; }

        private bool? _mayDelete;

        /// <summary>Decided once, at the first delete, when all copies are done. A failed delete does not block other deletes.</summary>
        public bool MayDelete() => !DeletesWait || (_mayDelete ??= !Skipped.Any() && !Failed.Any(problem => problem.Reason != RulesNotKept));

        public FileFilter Filter { get; }

        /// <summary>An edit's download or save (<see cref="CopyOptions.Edit"/>).</summary>
        public bool ForEdit { get; }

        public TaskCompletionSource<CopyReport> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Small files copy in parallel (CopyAllAsync), so all counts and lists here are changed by several tasks.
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
        /// A folder that was already there and keeps its original does not count, nor one made for a move that left
        /// something behind.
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

        /// <summary>A folder moved with everything in it by one rename.</summary>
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

        /// <summary><see cref="OverwriteAll"/> was answered in this batch, not preset.</summary>
        private volatile bool _answeredAll;

        public void AnswerOverwriteAll()
        {
            _answeredAll = true;
            OverwriteAll = true;
        }

        /// <summary>Whether a file there is replaced without a question.</summary>
        /// <param name="another">It is being tried again, and the file there is not the one the rule was chosen
        /// for.</param>
        public bool Replaces(bool another) => OverwriteAll && (!another || _answeredAll);

        /// <summary>Replace only files more than 2 s older (PLAN.md 7.1).</summary>
        public volatile bool OverwriteOlder;

        public volatile bool SkipAll;

        /// <summary>One file waited the full time for a lock, so the others do not wait (<see cref="PutInPlaceAsync"/>).</summary>
        public volatile bool HeldInVain;

        public volatile bool Stopped;

        private volatile bool _timeNotKept;

        /// <summary>Records whether a copy kept its changed time (<see cref="CopyReport.TimeNotKept"/>).</summary>
        public void NoteTime(bool kept)
        {
            if (!kept)
            {
                _timeNotKept = true;
            }
        }

        /// <inheritdoc cref="CopyReport.PartKept"/>
        public volatile bool PartKept;

        /// <inheritdoc cref="CopyReport.Lost"/>
        public bool Lost { get; set; }

        /// <inheritdoc cref="CopyReport.WentOn"/>
        public bool WentOn { get; init; }

        /// <summary>A file was cut, and the next copy will resume it further on than this one did.</summary>
        public volatile bool GotFurther;

        /// <inheritdoc cref="CopyReport.PermissionsRefused"/>
        public bool PermissionsRefused { get; set; }

        private const string AndAllAfter = "left, and all after it: ";

        /// <summary>Give up after this many unanswered waits in a row.</summary>
        private const int MostSilences = 3;

        /// <summary>The value of <see cref="Silences"/> when the server last answered.</summary>
        private volatile int _answeredAfter;

        /// <summary>How often the server did not answer a file (files in parallel count once), or gave no channel.</summary>
        public int Silences { get; private set; }

        /// <summary>The connection, or its file part, was lost in use (<see cref="IsGone"/>).</summary>
        public volatile bool Gone;

        /// <summary>There is no use going on: the server is gone, or every file would time out.</summary>
        public bool GivesUp => Gone || Silences - _answeredAfter >= MostSilences;

        /// <summary>It gave up, and something was left that nobody tried.</summary>
        public bool LeftSome { get; private set; }

        public void NotAnswered() => Silences++;

        public void Answered() => _answeredAfter = Silences;

        /// <summary>Records a file that still waited for its question.</summary>
        public void Leave(string name, string why)
        {
            LeftSome = true;
            Failed.AddNamed(new CopyProblem(name, $"left: {why}"));
        }

        /// <summary>
        /// Names only the first untried item, by full path. Everything after it, there and after its folders, is left
        /// too.
        /// </summary>
        public void LeaveFrom(string path, string why)
        {
            LeftSome = true;
            if (!Failed.Any(problem => problem.Reason.StartsWith(AndAllAfter, StringComparison.Ordinal)))
            {
                Failed.AddNamed(new CopyProblem(path, AndAllAfter + why));
            }
        }

        /// <summary>
        /// The number of the file being copied, from 1, files only (PLAN.md 7.1). With parallel files it is the last
        /// one started.
        /// </summary>
        public int FileNumber => Volatile.Read(ref _fileNumber);

        private readonly object _countGate = new();
        private int _fileCount;
        private long _fileTotal;

        /// <summary>Cancelled when the batch ends, to stop the listing (PLAN.md 7.1).</summary>
        public CancellationTokenSource ListingStop { get; } = new();

        /// <summary>The listing beside the copy; null for files only.</summary>
        public Task? Listing { get; set; }

        /// <summary>The server the batch started on, if it uses one.</summary>
        public RemoteFiles? Server { get; set; }

        /// <summary>Null while the listing runs, or if it was capped.</summary>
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

        /// <summary>Sets both together, so a report never sees only one of them.</summary>
        public void SetCount(int count, long total)
        {
            lock (_countGate)
            {
                _fileCount = count;
                _fileTotal = total;
            }
        }

        /// <summary>Bytes of files finished before the current one.</summary>
        public long DoneBefore => Interlocked.Read(ref _doneBefore);

        /// <summary>Bytes earlier copies had brought of resumed files.</summary>
        public long There => Interlocked.Read(ref _there);

        private long _there;

        /// <summary>The same, for the last file that did not go beside others.</summary>
        private long _thereOfLast;

        public void AddThere(long bytes)
        {
            Interlocked.Add(ref _there, bytes);
            Interlocked.Exchange(ref _thereOfLast, bytes);
        }

        /// <summary>The resumed file is sent from the start after all.</summary>
        public void StartsOver() => Interlocked.Add(ref _there, -Interlocked.Exchange(ref _thereOfLast, 0));

        public void AddCopied() => Interlocked.Increment(ref _copied);

        public void AddMoved() => Interlocked.Increment(ref _moved);

        public void AddDeleted() => Interlocked.Increment(ref _deleted);

        public void AddLeftOut() => Interlocked.Increment(ref _leftOut);

        public void NextFile() => Interlocked.Increment(ref _fileNumber);

        public void PreviousFile() => Interlocked.Decrement(ref _fileNumber);

        public void AddDone(long bytes) => Interlocked.Add(ref _doneBefore, bytes);

        /// <summary>For the progress line's speed and time left.</summary>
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

        /// <summary>Whether a folder here is the same as one on the server.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<(string Here, string There), Lazy<Task<bool?>>> OneFolder { get; } = new();

        /// <summary>Pairs of folders proven to be two by a file with another name (<see cref="AskByRenameAsync"/>).</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<(string Here, string There), bool> TwoFolders { get; } = new();

        /// <summary>False if the batch was never taken from the queue.</summary>
        public volatile bool Began;

        public CopyReport Report() => new(Copied, Skipped.ToList(), Failed.ToList(), Stopped) { NeverBegan = !Began, Moved = Moved, Deleted = Deleted, Grew = Grew.ToList(), LeftOut = LeftOut, FoldersCopied = _foldersCopied, FoldersMoved = _foldersMoved, FoldersRenamed = _foldersRenamed, Fetched = Fetched, FetchedPermissions = FetchedPermissions, NothingDeleted = DeletesWait && _mayDelete != true, TimeNotKept = _timeNotKept, PartKept = PartKept, PermissionsRefused = PermissionsRefused, Lost = Lost, WentOn = WentOn, GotOn = GotFurther || Copied + Moved > 0, NotCome = _notCome.Count > 0 ? [new CopyAgain(_notCome, _options)] : [] };
    }

    /// <summary>A list that several tasks add to at once.</summary>
    /// <param name="didNotCome">A named item did not come, unless it only lost its old access rules.</param>
    private sealed class Problems(bool didNotCome = false) : IEnumerable<CopyProblem>
    {
        private readonly List<CopyProblem> _items = [];

        /// <summary>Adds a problem of the current item, with its folders put before the name.</summary>
        public void Add(CopyProblem problem)
        {
            if (didNotCome && problem.Reason != RulesNotKept)
            {
                CurrentItem.Value?.Failed = true;
            }

            AddNamed(CurrentItem.Value?.Item.Within is { Length: > 0 } within ? problem with { Name = within + problem.Name } : problem);
        }

        /// <summary>Adds a problem whose name already has its folders.</summary>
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

    /// <summary>The paths a batch has written; thread-safe.</summary>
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

    /// <summary>Destinations, each with the source that is copied to it. This PC's names ignore case, the server's do not.</summary>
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

        public bool Has(string destination)
        {
            lock (_owners)
            {
                return _owners.ContainsKey(destination);
            }
        }
    }

    private sealed class RunTotals
    {
        /// <summary>Only edits' batches so far; they are never added.</summary>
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

        public bool Lost { get; set; }

        public bool WentOn { get; set; }

        public bool GotOn { get; set; }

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
            Lost |= report.Lost;
            WentOn |= report.WentOn;
            GotOn |= report.GotOn;
            Skipped.AddRange(report.Skipped);
            Failed.AddRange(report.Failed);
            Grew.AddRange(report.Grew);
            NotCome.AddRange(report.NotCome);
        }

        public CopyReport ToReport() => new(Copied, Skipped, Failed, Stopped) { Moved = Moved, Deleted = Deleted, Grew = Grew, LeftOut = LeftOut, FoldersCopied = FoldersCopied, FoldersMoved = FoldersMoved, FoldersRenamed = FoldersRenamed, NothingDeleted = NothingDeleted, TimeNotKept = TimeNotKept, PartKept = PartKept, Lost = Lost, WentOn = WentOn, GotOn = GotOn, NotCome = NotCome, Nothing = _nothing };
    }
}
