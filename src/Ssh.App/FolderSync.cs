using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// Lists a folder on the left (true) or right. <see cref="IOException"/> means it could not be read; anything else ends
/// the reading.
/// </summary>
internal delegate Task<IReadOnlyList<FileEntry>> SyncLister(bool onLeft, string folder);

/// <summary>
/// Reads two folder trees and lists what differs (PLAN.md 7.1, synchronise). Equal names in a folder are paired and
/// compared as <see cref="FolderCompare"/> does. Doubtful lines are left alone.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "A stopped compare may leave an ask still running behind it, so the shared lanes live on for that ask.")]
internal sealed class FolderSync
{
    /// <summary>In milliseconds: how often the number of folders read is reported.</summary>
    private const int ShownEvery = 250;

    private const string OnlyCase = "another name differs from it only in case";

    private const string OtherKind = "not the same kind on both sides";

    private const string Half = "a copy over it was cut: check it and copy it again";
    private const string HalfInside = "a cut copy left a file in it half: check it and copy it again";

    private readonly SyncSide _left;
    private readonly SyncSide _right;
    private readonly bool _inside;
    private readonly SyncLister _list;
    private readonly IProgress<int> _progress;
    private readonly CancellationToken _stop;
    private readonly ContinuedUploads? _copies;

    /// <summary>Names that are left out on both sides, before they are read.</summary>
    private readonly FileFilter _skip;

    /// <summary>
    /// The two folders with every link in their paths followed, which is how a half file is remembered. Links inside
    /// the folders are left out.
    /// </summary>
    private readonly (string Left, string Right) _real;
    private readonly bool _ignoreCase;
    private readonly StringComparer _names;

    /// <summary>Folders are read in parallel; this guards everything below.</summary>
    private readonly Lock _lock = new();

    /// <summary>The files of all folders compared at once share these lanes, so they do not each ask six.</summary>
    private readonly SemaphoreSlim _lanes = new(CopyQueue.Lanes);
    private readonly List<SyncLine> _lines = [];

    /// <summary>The folders to read next, on both sides or on one.</summary>
    private List<Func<Task>> _next = [];

    /// <summary>Every folder only one side has, at any depth, each listed after the folder it is in.</summary>
    private readonly List<SeenFolder> _seen = [];

    /// <summary>For the highest of those folders: makes its line, once everything in it is counted.</summary>
    private readonly List<(SeenFolder Folder, Func<SyncLine> Line)> _alone = [];
    private int _same;
    private int _links;
    private int _others;
    private int _skipped;
    private int _unread;
    private int _read;
    private long _shown = Environment.TickCount64;

    private FolderSync(SyncSide left, SyncSide right, bool inside, SyncLister list, IProgress<int> progress, ContinuedUploads? copies, FileFilter? skip, (string Left, string Right) real, CancellationToken stop)
    {
        _skip = skip ?? FileFilter.None;
        (_left, _right, _inside, _list, _progress, _copies, _real, _stop) = (left, right, inside, list, progress, copies, real, stop);
        _ignoreCase = CopyQueue.IgnoresCase(left.Local, left.Folder) || CopyQueue.IgnoresCase(right.Local, right.Folder);
        _names = _ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }

    /// <summary>
    /// Why two folders of one side cannot be made alike; null when they can. The case and a last separator they are
    /// written with make no difference.
    /// </summary>
    public static string? Problem(SyncSide left, SyncSide right, string leftFolder, string rightFolder)
    {
        if (left.Local != right.Local)
        {
            return null;
        }

        StringComparison paths = left.Local ? StringComparison.OrdinalIgnoreCase : CopyQueue.ServerPathCase(leftFolder);
        string one = WithEnd(leftFolder);
        string other = WithEnd(rightFolder);
        return string.Equals(one, other, paths) ? "both panes show the same folder"
            : one.StartsWith(other, paths) || other.StartsWith(one, paths) ? "one folder is inside the other"
            : null;

        string WithEnd(string folder) => left.Local ? LocalFiles.Full(folder).TrimEnd('\\') + "\\" : folder.TrimEnd('/') + "/";
    }

    /// <summary>
    /// Reads both sides, the server over its own channel. Throws if either folder cannot be read, the connection is
    /// lost or it is stopped: half a list is none. <paramref name="copies"/> knows half-written server files;
    /// <paramref name="skip"/> the names to leave out.
    /// </summary>
    public static async Task<SyncList> ReadAsync(
        SyncSide left, SyncSide right, bool inside, RemoteFiles server, IProgress<int> progress, CancellationToken stop,
        ContinuedUploads? copies = null, FileFilter? skip = null)
    {
        SftpClient? channel = null;
        (string Left, string Right) real = (left.Folder, right.Folder);
        try
        {
            channel = left.Local && right.Local ? null : server.OpenCopyChannel();
            if (left.Local == right.Local)
            {
                // One folder can have two names: a link, a junction, a subst drive.
                string one = channel is null ? LocalCopy.FinalPath(left.Folder) : await channel.ResolvePathAsync(left.Folder, stop).ConfigureAwait(false);
                string other = channel is null ? LocalCopy.FinalPath(right.Folder) : await channel.ResolvePathAsync(right.Folder, stop).ConfigureAwait(false);
                if (Problem(left, right, one, other) is { } problem)
                {
                    throw new IOException(problem);
                }

                real = (one, other);
            }
            else if (copies?.HasHalf == true)
            {
                try
                {
                    string resolved = await channel!.ResolvePathAsync((left.Local ? right : left).Folder, stop).ConfigureAwait(false);
                    real = left.Local ? (left.Folder, resolved) : (resolved, right.Folder);
                }
                catch (SshException) when (server.HasConnection)
                {
                    // Then the folder as it is written has to do.
                }
            }

            async Task<IReadOnlyList<FileEntry>> ListAsync(bool onLeft, string folder)
            {
                try
                {
                    return await SeenFolder.ListAsync((onLeft ? left : right).Local ? null : channel, folder, stop).ConfigureAwait(false);
                }
                catch (SftpException ex) when (server.HasConnection)
                {
                    throw new IOException(ex.Message, ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new IOException(ex.Message, ex);
                }
            }

            return await new FolderSync(left, right, inside, ListAsync, progress, copies, skip, real, stop).RunAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                channel?.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // The connection is already gone; the list that was read is still good.
            }
        }
    }

    public static Task<SyncList> ReadAsync(
        SyncSide left, SyncSide right, bool inside, SyncLister list, IProgress<int> progress, CancellationToken stop,
        ContinuedUploads? copies = null, FileFilter? skip = null) =>
        new FolderSync(left, right, inside, list, progress, copies, skip, (left.Folder, right.Folder), stop).RunAsync();

    private async Task<SyncList> RunAsync()
    {
        Compare(
            _left.Folder,
            _right.Folder,
            string.Empty,
            string.Empty,
            await FirstAsync(onLeft: true).ConfigureAwait(false),
            await FirstAsync(onLeft: false).ConfigureAwait(false));

        var together = new ParallelOptions { MaxDegreeOfParallelism = CopyQueue.Lanes, CancellationToken = _stop };
        while (_next.Count > 0)
        {
            List<Func<Task>> now = _next;
            _next = [];
            await Parallel.ForEachAsync(now, together, async (read, _) => await read().ConfigureAwait(false)).ConfigureAwait(false);
        }

        // From the bottom up, so that an unreadable folder or a link counts for every folder above it.
        for (int i = _seen.Count - 1; i >= 0; i--)
        {
            _seen[i].AddToParent();
        }

        // An unreadable folder already has its line.
        _lines.AddRange(_alone.Where(alone => !alone.Folder.Unread).Select(alone => alone.Line()));
        _lines.Sort((one, other) => string.Compare(Place(one), Place(other), StringComparison.OrdinalIgnoreCase) is var order and not 0
            ? order
            : string.CompareOrdinal(Place(one), Place(other)));
        return new SyncList(_left, _right, _lines, _same, _links, _others, _skipped, _unread, _skip);

        static string Place(SyncLine line) => (line.Left.Entry is null ? line.Right : line.Left).Shown.Replace('\\', '/');
    }

    /// <summary>Lists one of the two top folders, without which there is nothing to compare.</summary>
    private async Task<IReadOnlyList<FileEntry>> FirstAsync(bool onLeft)
    {
        string folder = (onLeft ? _left : _right).Folder;
        try
        {
            IReadOnlyList<FileEntry> entries = await _list(onLeft, folder).ConfigureAwait(false);
            CountRead();
            return entries;
        }
        catch (IOException ex)
        {
            throw new IOException($"{folder} could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>Null when the folder could not be read.</summary>
    private async Task<IReadOnlyList<FileEntry>?> TryListAsync(bool onLeft, string folder)
    {
        _stop.ThrowIfCancellationRequested();
        try
        {
            return await _list(onLeft, folder).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            CountRead();
        }
    }

    private void CountRead()
    {
        lock (_lock)
        {
            _read++;
            if (Environment.TickCount64 - _shown >= ShownEvery)
            {
                _shown = Environment.TickCount64;
                _progress.Report(_read);
            }
        }
    }

    /// <summary>A folder both sides have.</summary>
    private async Task ReadBothAsync(SyncPart left, SyncPart right)
    {
        string leftFolder = PathOf(left);
        string rightFolder = PathOf(right);
        Task<IReadOnlyList<FileEntry>?> leftRead = TryListAsync(onLeft: true, leftFolder);
        Task<IReadOnlyList<FileEntry>?> rightRead = TryListAsync(onLeft: false, rightFolder);
        await Task.WhenAll(leftRead, rightRead).ConfigureAwait(false);
        IReadOnlyList<FileEntry>? leftEntries = await leftRead.ConfigureAwait(false);
        IReadOnlyList<FileEntry>? rightEntries = await rightRead.ConfigureAwait(false);
        if (leftEntries is null || rightEntries is null)
        {
            lock (_lock)
            {
                _unread += (leftEntries is null ? 1 : 0) + (rightEntries is null ? 1 : 0);
                Hold(left with { Unread = leftEntries is null }, right with { Unread = rightEntries is null }, "could not be read");
            }

            return;
        }

        Compare(leftFolder, rightFolder, left.Shown, right.Shown, leftEntries, rightEntries);
    }

    /// <summary>A folder only one side has, or one inside it.</summary>
    private async Task ReadAloneAsync(bool onLeft, SyncPart part, SyncPart nothing, SeenFolder folder)
    {
        string path = PathOf(part);
        IReadOnlyList<FileEntry>? entries = await TryListAsync(onLeft, path).ConfigureAwait(false);
        lock (_lock)
        {
            if (entries is null)
            {
                folder.Unread = true;
                _unread++;
                HoldAlone(onLeft, part with { Unread = true }, nothing, "could not be read");
                return;
            }

            foreach (FileEntry entry in entries)
            {
                if (IsSkipped(entry))
                {
                    folder.LeaveOut(entry.Name);
                    CountLeftOut(entry);
                    continue;
                }

                switch (entry.Kind)
                {
                    case FileKind.File:
                        folder.Files[entry.Name] = entry;
                        folder.Half |= IsHalf(new SyncPart(part.Side, path, Shown(part.Side, part.Shown, entry), entry));
                        break;
                    case FileKind.Folder:
                        var child = new SeenFolder(folder);
                        folder.Folders[entry.Name] = child;
                        ReadLater(onLeft, new SyncPart(part.Side, path, Shown(part.Side, part.Shown, entry), entry), nothing, child);
                        break;
                    default:
                        folder.LeaveOut(entry.Name);
                        CountLeftOut(entry);
                        break;
                }
            }
        }
    }

    private void ReadLater(bool onLeft, SyncPart part, SyncPart nothing, SeenFolder folder)
    {
        _seen.Add(folder);
        _next.Add(() => ReadAloneAsync(onLeft, part, nothing, folder));
    }

    private void Compare(
        string leftFolder, string rightFolder, string leftShown, string rightShown, IReadOnlyList<FileEntry> left, IReadOnlyList<FileEntry> right)
    {
        SyncPart Part(bool onLeft, FileEntry entry) => onLeft
            ? new SyncPart(_left, leftFolder, Shown(_left, leftShown, entry), entry)
            : new SyncPart(_right, rightFolder, Shown(_right, rightShown, entry), entry);
        SyncPart Nothing(bool onLeft) => new(onLeft ? _left : _right, onLeft ? leftFolder : rightFolder, string.Empty, null);

        List<(int Left, int Right)> pairs = FolderCompare.Pairs(left, right, _ignoreCase);

        // Done before the lock: thousands of files are asked beside each other, and the other folders go on meanwhile.
        List<(int Left, int Right)> asked = _skip.IsEmpty ? pairs : pairs.FindAll(pair => !IsSkipped(left[pair.Left]));
        (left, right) = FolderCompare.Asked(
            asked, left, _left.Local ? leftFolder : null, right, _right.Local ? rightFolder : null, LocalFiles.Asked, _stop, _lanes);
        var leftDone = new bool[left.Count];
        var rightDone = new bool[right.Count];
        lock (_lock)
        {
            foreach ((int l, int r) in pairs)
            {
                leftDone[l] = rightDone[r] = true;
                if (IsSkipped(left[l]) || IsSkipped(right[r]))
                {
                    CountLeftOut(IsSkipped(left[l]) ? left[l] : right[r]);
                    continue;
                }

                (SyncPart one, SyncPart other) = (Part(true, left[l]), Part(false, right[r]));
                if (left[l].Kind != FileKind.Folder)
                {
                    AddPair(one, other, left[l], right[r]);
                }
                else if (_inside)
                {
                    _next.Add(() => ReadBothAsync(one, other));
                }
            }

            // A name the other side has too, but as something else.
            var rightNames = new Dictionary<string, int>(_names);
            for (int r = 0; r < right.Count; r++)
            {
                if (!rightDone[r])
                {
                    rightNames.TryAdd(right[r].Name, r);
                }
            }

            for (int l = 0; l < left.Count; l++)
            {
                if (!leftDone[l] && rightNames.Remove(left[l].Name, out int r))
                {
                    leftDone[l] = rightDone[r] = true;
                    AddOtherKind(Part(true, left[l]), Part(false, right[r]), left[l], right[r]);
                }
            }

            AddAlone(onLeft: true, left, leftDone, right);
            AddAlone(onLeft: false, right, rightDone, left);
        }

        void AddAlone(bool onLeft, IReadOnlyList<FileEntry> mine, bool[] done, IReadOnlyList<FileEntry> others)
        {
            if (Array.TrueForAll(done, one => one))
            {
                return;
            }

            var theirs = new HashSet<string>(others.Select(entry => entry.Name), _names);
            var once = new HashSet<string>(_names);
            var twice = new HashSet<string>(mine.Select(entry => entry.Name).Where(name => !once.Add(name)), _names);
            for (int i = 0; i < mine.Count; i++)
            {
                if (!done[i])
                {
                    this.AddAlone(onLeft, Part(onLeft, mine[i]), Nothing(!onLeft), mine[i], theirs.Contains(mine[i].Name), twice.Contains(mine[i].Name));
                }
            }
        }
    }

    /// <summary>A pair of names that are not folders.</summary>
    private void AddPair(SyncPart left, SyncPart right, FileEntry one, FileEntry other)
    {
        if (one.Kind != FileKind.File || other.Kind != FileKind.File)
        {
            CountLeftOut(one.Kind != FileKind.File ? one : other);
            if (one.Kind == FileKind.File || other.Kind == FileKind.File)
            {
                Hold(left, right, OtherKind);
            }

            return;
        }

        PaneSign sign = FolderCompare.Signs(one, other).Left;
        if (sign == PaneSign.Same)
        {
            _same++;
        }
        else if (IsHalf(left) || IsHalf(right))
        {
            Hold(left, right, Half);
        }
        else
        {
            _lines.Add(new SyncLine(left, right, sign, held: Reserved(one) ?? (_ignoreCase ? FileNames.WindowsProblem(one.Name) : null)));
        }
    }

    /// <summary>
    /// A file opposite a folder of its name, or a link instead of the file. What could be copied is held: the name is
    /// taken there, even by something left out.
    /// </summary>
    private void AddOtherKind(SyncPart left, SyncPart right, FileEntry one, FileEntry other)
    {
        bool goes = false;
        foreach (FileEntry entry in new[] { one, other })
        {
            if (IsSkipped(entry) || entry.Kind is FileKind.Link or FileKind.Other)
            {
                CountLeftOut(entry);
            }
            else
            {
                goes |= entry.Kind == FileKind.File || _inside;
            }
        }

        if (goes)
        {
            Hold(left, right, OtherKind);
        }
    }

    /// <summary>
    /// A name with no partner. <paramref name="taken"/>: the other side has the name, paired with another one of this
    /// side. <paramref name="twice"/>: this side has it again in another case, and this PC cannot hold both.
    /// </summary>
    private void AddAlone(bool onLeft, SyncPart part, SyncPart nothing, FileEntry entry, bool taken, bool twice)
    {
        if (IsSkipped(entry) || entry.Kind is FileKind.Link or FileKind.Other)
        {
            CountLeftOut(entry);
            return;
        }

        if (entry.Kind == FileKind.Folder && !_inside)
        {
            return;
        }

        string? problem = _ignoreCase ? FileNames.WindowsProblem(entry.Name) : null;
        string? held = taken ? OnlyCase : IsHalf(part) ? Half : Reserved(entry) ?? (part.Side.Local ? problem : null);
        string? noCopy = nothing.Side.Local ? problem ?? (twice ? OnlyCase : null) : null;
        SyncLine Line(SeenFolder? inside) => onLeft
            ? new SyncLine(part, nothing, PaneSign.OnlyHere, inside, held ?? (inside?.Half == true ? HalfInside : null), noCopy)
            : new SyncLine(nothing, part, PaneSign.OnlyHere, inside, held ?? (inside?.Half == true ? HalfInside : null), noCopy);
        if (entry.Kind == FileKind.File || held is not null)
        {
            _lines.Add(Line(null));
            return;
        }

        var folder = new SeenFolder(skip: _skip);
        _alone.Add((folder, () => Line(folder)));
        ReadLater(onLeft, part, nothing, folder);
    }

    private void HoldAlone(bool onLeft, SyncPart part, SyncPart nothing, string why) =>
        Hold(onLeft ? part : nothing, onLeft ? nothing : part, why);

    private void Hold(SyncPart left, SyncPart right, string why) =>
        _lines.Add(new SyncLine(left, right, PaneSign.None, held: why));

    /// <summary>What <c>skip</c> names is left out on both sides.</summary>
    private bool IsSkipped(FileEntry entry) => !_skip.Takes(entry.Name, entry.Kind == FileKind.Folder);

    private void CountLeftOut(FileEntry entry)
    {
        if (IsSkipped(entry))
        {
            // Without the folders inside, no folder takes part anyway, so it is not counted.
            _skipped += entry.Kind != FileKind.Folder || _inside ? 1 : 0;
        }
        else if (entry.Kind == FileKind.Link)
        {
            _links++;
        }
        else
        {
            _others++;
        }
    }

    /// <summary>The copy writes and removes such names itself, so they are not yet the user's files.</summary>
    private static string? Reserved(FileEntry entry) =>
        entry.Kind == FileKind.File && CopyQueue.IsPartName(entry.Name) ? CopyQueue.PartOfCopy : null;

    /// <summary>A server file that a copy began writing in place and never finished: newer than the whole one.</summary>
    private bool IsHalf(SyncPart part)
    {
        if (part.Side.Local || _copies is null)
        {
            return false;
        }

        string below = PathOf(part)[part.Side.Folder.Length..].TrimStart('/');
        return _copies.IsHalf(SeenFolder.Join(local: false, ReferenceEquals(part.Side, _left) ? _real.Left : _real.Right, below));
    }

    private static string PathOf(SyncPart part) => SeenFolder.Join(part.Side.Local, part.Folder, part.Entry!.Name);

    /// <summary>The name after the folders before it; a folder ends with its side's separator.</summary>
    private static string Shown(SyncSide side, string before, FileEntry entry) =>
        before + entry.Name + (entry.Kind == FileKind.Folder ? (side.Local ? "\\" : "/") : entry.Kind == FileKind.Link ? " →" : string.Empty);
}
