using System.Diagnostics;
using Renci.SshNet;

namespace Ssh.App;

// What the queue remembers of the work: a batch and its report, and an item with what did not come of it.
public sealed partial class CopyQueue
{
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

        /// <inheritdoc cref="CopyReport.Lost"/>
        public bool Lost { get; set; }

        /// <inheritdoc cref="CopyReport.WentOn"/>
        public bool WentOn { get; init; }

        /// <summary>The connection cut a file, and the next copy goes on further in it than this one did.</summary>
        public volatile bool GotFurther;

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

        public CopyReport Report() => new(Copied, Skipped.ToList(), Failed.ToList(), Stopped) { NeverBegan = !Began, Moved = Moved, Deleted = Deleted, Grew = Grew.ToList(), LeftOut = LeftOut, FoldersCopied = _foldersCopied, FoldersMoved = _foldersMoved, FoldersRenamed = _foldersRenamed, Fetched = Fetched, FetchedPermissions = FetchedPermissions, NothingDeleted = DeletesWait && _mayDelete != true, TimeNotKept = _timeNotKept, PartKept = PartKept, PermissionsRefused = PermissionsRefused, Lost = Lost, WentOn = WentOn, GotOn = GotFurther || Copied + Moved > 0, NotCome = _notCome.Count > 0 ? [new CopyAgain(_notCome, _options)] : [] };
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
