using System.Runtime.ExceptionServices;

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

    /// <summary>Same time, but different content.</summary>
    Differs,
    Same,
}

/// <summary>How many of each there are; a pair counts once, <paramref name="OneSide"/> adds up both sides.</summary>
public readonly record struct FolderCounts(int OneSide, int Newer, int Differs, int Same)
{
    /// <summary>Files that an interrupted copy left half written. They have no sign, but they are not the same.</summary>
    public int Half { get; init; }

    public bool AllSame => OneSide + Newer + Differs + Half == 0;
}

/// <summary>
/// What this PC's files told a comparison, kept while its signs show: only new or changed listings are asked again.
/// Several threads ask beside each other, so the lock covers only the stored answers, never the ask.
/// </summary>
internal sealed class CompareAnswers
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (FileEntry Listed, FileEntry Now)> _files = new(StringComparer.Ordinal);

    public FileEntry Ask(string folder, FileEntry listed)
    {
        string path = SeenFolder.Join(local: true, folder, listed.Name);
        lock (_lock)
        {
            if (_files.TryGetValue(path, out (FileEntry Listed, FileEntry Now) known) && known.Listed == listed)
            {
                return known.Now;
            }
        }

        FileEntry now = LocalFiles.Asked(folder, listed);
        lock (_lock)
        {
            if (_files.TryGetValue(path, out (FileEntry Listed, FileEntry Now) known) && known.Listed == listed)
            {
                return known.Now;
            }

            _files[path] = (listed, now);
            return now;
        }
    }

    /// <summary>Called on the window's thread; does not ask, and returns the listed entry when there is no stored answer.</summary>
    public FileEntry Known(string folder, FileEntry listed)
    {
        string path = SeenFolder.Join(local: true, folder, listed.Name);
        lock (_lock)
        {
            return _files.TryGetValue(path, out (FileEntry Listed, FileEntry Now) known) && known.Listed == listed
                ? known.Now
                : listed;
        }
    }
}

/// <summary>Two folders compared by name, size and changed time, without opening the folders in them (PLAN.md 7.1).</summary>
public static class FolderCompare
{
    /// <summary>
    /// One sign per entry, in order. What <paramref name="isHalf"/> names (true: left) gets none: it is newer than the
    /// whole file and must not be copied.
    /// </summary>
    public static (PaneSign[] Left, PaneSign[] Right, FolderCounts Counts) Compare(
        IReadOnlyList<FileEntry> left, IReadOnlyList<FileEntry> right, bool ignoreCase, Func<bool, FileEntry, bool>? isHalf = null)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        // Entries without a partner keep OnlyHere.
        var leftSigns = new PaneSign[left.Count];
        var rightSigns = new PaneSign[right.Count];
        Array.Fill(leftSigns, PaneSign.OnlyHere);
        Array.Fill(rightSigns, PaneSign.OnlyHere);
        int newer = 0, differs = 0, same = 0, pairs = 0, half = 0, halfAlone = 0;
        foreach ((int l, int r) in Pairs(left, right, ignoreCase))
        {
            pairs++;
            (leftSigns[l], rightSigns[r]) = Signs(left[l], right[r]);
            if (isHalf is not null && leftSigns[l] is not (PaneSign.Same or PaneSign.None) && (isHalf(true, left[l]) || isHalf(false, right[r])))
            {
                leftSigns[l] = rightSigns[r] = PaneSign.None;
                half++;
            }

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

        if (isHalf is not null)
        {
            LeaveAlone(true, left, leftSigns);
            LeaveAlone(false, right, rightSigns);
        }

        return (leftSigns, rightSigns, new FolderCounts(left.Count + right.Count - (2 * pairs) - halfAlone, newer, differs, same) { Half = half + halfAlone });

        void LeaveAlone(bool onLeft, IReadOnlyList<FileEntry> entries, PaneSign[] signs)
        {
            for (int i = 0; i < signs.Length; i++)
            {
                if (signs[i] == PaneSign.OnlyHere && isHalf(onLeft, entries[i]))
                {
                    signs[i] = PaneSign.None;
                    halfAlone++;
                }
            }
        }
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
    /// Only a file's size says something. Links are the same when both targets are known (this PC's are) and equal.
    /// Anything else may differ, so it does.
    /// </summary>
    private static bool SameContent(FileEntry left, FileEntry right) =>
        left.Kind == right.Kind && left.Kind switch
        {
            FileKind.File => left.Size == right.Size,
            FileKind.Link => left.LinkTarget is { } target && target == right.LinkTarget,
            _ => false,
        };

    /// <summary>
    /// Index pairs, each entry at most once. With <c>a</c> and <c>A</c> on a server, equal spelling pairs first, then
    /// letter order, so row order changes nothing.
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
    /// Asks this PC's paired files with <paramref name="ask"/> (<see cref="LocalFiles.Asked"/> or a stand-in). A server
    /// side's folder is null. Slow: never on the UI thread, except that a stop that cannot be cancelled runs inline so
    /// that the rows-changed fallback asks <see cref="CompareAnswers.Known"/> on the window's thread. At most
    /// <see cref="CopyQueue.Lanes"/> asks run at once; folders may share one <paramref name="lanes"/> limit. A stop
    /// ends it at once, although an ask in flight may finish behind.
    /// </summary>
    internal static (IReadOnlyList<FileEntry> Left, IReadOnlyList<FileEntry> Right) Asked(
        List<(int Left, int Right)> pairs,
        IReadOnlyList<FileEntry> left,
        string? leftFolder,
        IReadOnlyList<FileEntry> right,
        string? rightFolder,
        Func<string, FileEntry, FileEntry> ask,
        CancellationToken stop,
        SemaphoreSlim? lanes = null)
    {
        FileEntry[] leftNow = [.. left];
        FileEntry[] rightNow = [.. right];
        if (pairs.Count == 0)
        {
            return (leftNow, rightNow);
        }

        stop.ThrowIfCancellationRequested();

        List<(bool OnLeft, int At, string Folder, FileEntry Listed)> asks = [];
        foreach ((int l, int r) in pairs)
        {
            if (left[l].Kind != FileKind.File || right[r].Kind != FileKind.File)
            {
                continue;
            }

            if (leftFolder is not null)
            {
                asks.Add((true, l, leftFolder, left[l]));
            }

            if (rightFolder is not null)
            {
                asks.Add((false, r, rightFolder, right[r]));
            }
        }

        if (asks.Count == 0)
        {
            return (leftNow, rightNow);
        }

        void Keep(bool onLeft, int at, FileEntry now)
        {
            if (onLeft)
            {
                leftNow[at] = now;
            }
            else
            {
                rightNow[at] = now;
            }
        }

        if (!stop.CanBeCanceled)
        {
            // Nothing can interrupt it, so the caller asks: Known runs on the window's thread, without the pool.
            foreach ((bool onLeft, int at, string folder, FileEntry listed) in asks)
            {
                Keep(onLeft, at, ask(folder, listed));
            }

            return (leftNow, rightNow);
        }

        SemaphoreSlim? own = lanes is null ? new SemaphoreSlim(CopyQueue.Lanes) : null;
        SemaphoreSlim limit = lanes ?? own!;
        int workers = Math.Min(CopyQueue.Lanes, asks.Count);
        int next = -1;
        int remaining = workers;
        Exception? failure = null;
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration stopHere = stop.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(), decided);

        async Task WorkAsync()
        {
            try
            {
                while (Volatile.Read(ref failure) is null && !stop.IsCancellationRequested)
                {
                    int i = Interlocked.Increment(ref next);
                    if (i >= asks.Count)
                    {
                        return;
                    }

                    try
                    {
                        await limit.WaitAsync(stop).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        if (Volatile.Read(ref failure) is not null || stop.IsCancellationRequested)
                        {
                            return;
                        }

                        (bool onLeft, int at, string folder, FileEntry listed) = asks[i];
                        Keep(onLeft, at, ask(folder, listed));
                    }
                    catch (Exception ex)
                    {
                        if (Interlocked.CompareExchange(ref failure, ex, null) is null)
                        {
                            decided.TrySetResult();
                        }
                    }
                    finally
                    {
                        limit.Release();
                    }
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    own?.Dispose();
                    decided.TrySetResult();
                }
            }
        }

        for (int w = 0; w < workers; w++)
        {
            _ = Task.Run(WorkAsync);
        }

        decided.Task.GetAwaiter().GetResult();
        stop.ThrowIfCancellationRequested();

        if (Volatile.Read(ref failure) is { } error)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }

        return (leftNow, rightNow);
    }

    /// <summary>Keeps a folder and a file of one name apart; no name has a slash.</summary>
    private static string Key(FileEntry entry) => entry.Kind == FileKind.Folder ? "/" + entry.Name : entry.Name;
}
