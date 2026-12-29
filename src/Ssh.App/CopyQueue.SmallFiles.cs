using System.IO;

namespace Ssh.App;

// Small files side by side: which go in a lane, how many at once, and how the lanes end.
public sealed partial class CopyQueue
{
    /// <summary>
    /// Server-side moves up to this size also go in parallel, as they are renames. Not bigger ones: some servers copy
    /// the file, one at a time, and the sixth would wait for all.
    /// </summary>
    private const long SmallRename = 64 * SmallFile;

    /// <summary>The least a small file that comes here has on the way at a time; one copied on the server through this PC does too.</summary>
    private long AsksFor(CopyItem item) => item.Direction == CopyDirection.ToHere || ComesThroughHere(item) ? Math.Min(item.Entry.Size, ReadBlock) : 0;

    /// <summary>Also true before the channel is open, when nobody knows whether the server copies by itself.</summary>
    private bool ComesThroughHere(CopyItem item) =>
        item.Direction == CopyDirection.OnServer && (item.Work == FileWork.Copy || item.ByCopy) &&
        !(CopyOnServer && _copy?.SupportsCopyData == true);

    /// <summary>
    /// A small file waits behind what the others asked for. On a slow line that exceeds the answer timeout and all
    /// would fail, so only one or two go there. Without a known speed one block is asked for: at 2 KB/s it takes 32 s.
    /// </summary>
    private bool HasRoomFor(long asks) => Interlocked.Read(ref _asked) + asks <= Math.Max(ReadBlock, _pace.ComesInTime);

    /// <summary>
    /// A send the server does not take blocks for ever and stalls the channel, so it is closed after the answer timeout
    /// with nothing moving. After one file got no answer a short wait is enough, as all were asked together; a server
    /// answering in parallel goes on however long it takes.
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

    /// <summary>
    /// Whether a folder is entered beside the small files in flight (PLAN.md 7.1). Not while one waits for its question
    /// or the channel has to go, nor on a line so slow that the folder's list would wait too long behind them.
    /// </summary>
    private bool RunsOn(CopyItem item, LaneSet lanes, Batch batch) =>
        item is { Work: FileWork.Copy, Entry.Kind: FileKind.Folder, Direction: CopyDirection.ToHere or CopyDirection.ToServer, Seen: null } &&
        !lanes.HasAside && !_laneFailed && !_unanswered &&
        Interlocked.Read(ref _asked) <= _pace.ComesInTime &&

        // A file that came first keeps its name: a server's "x" and "X" are one here, and marked items can share one.
        !ClaimsAt(item, batch).Claims.Has(ClaimsAt(item, batch).Place);

    /// <summary>Where a download or an upload claims its place, and the place.</summary>
    private (Claims Claims, string Place) ClaimsAt(CopyItem item, Batch batch) => item.Direction == CopyDirection.ToHere
        ? (batch.Claims, Path.Combine(item.ToFolder, item.ToName ?? item.Entry.Name))
        : (batch.ServerClaims, PlaceName(_server.Join(item.ToFolder, item.ToName ?? item.Entry.Name)));

    /// <summary>Others use the copy channel now: this is a lane, or a folder entered beside small files.</summary>
    private static bool HasCompany => InLane.Value || CurrentItem.Value?.Lanes is { Running.Count: > 0 };

    /// <summary>
    /// A folder's own request. Beside small files it is watched as they are, and on another task, as a send the server
    /// does not take would hold the walk. When it had no answer it may only have waited behind a file the server hangs
    /// on, so it is asked once more, alone and on a new channel.
    /// </summary>
    private async Task<T> AskForFolderAsync<T>(Batch batch, Func<Task<T>> ask)
    {
        if (CurrentItem.Value?.Lanes is not { Running.Count: > 0 } lanes)
        {
            return await ask().ConfigureAwait(false);
        }

        try
        {
            Task<T> asked = Task.Run(ask);
            await WaitForLanesAsync(asked).ConfigureAwait(false);
            return await asked.ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSilence(ex) && !_stopped)
        {
            LeaveChannel(CurrentItem.Value);
            _ = await EndLanesAsync(lanes, batch).ConfigureAwait(false);
            if (batch.GivesUp || _stopped)
            {
                throw;
            }

            return await ask().ConfigureAwait(false);
        }
    }

    /// <summary>Records the lanes that have ended, without waiting; false when the connection is gone.</summary>
    private static async Task<bool> TakeEndedAsync(LaneSet lanes)
    {
        bool alive = true;
        foreach (Task<LaneEnd> ended in lanes.Running.FindAll(lane => lane.IsCompleted))
        {
            lanes.Running.Remove(ended);
            alive &= lanes.Took(await ended.ConfigureAwait(false));
        }

        return alive;
    }

    /// <summary>
    /// Waits for the small files in flight. A failed file's channel is dropped once none uses it, and so are channels
    /// the server stopped answering on.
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
    /// Waits for the lanes, then copies the files that met an existing one, one at a time in order and asking as usual,
    /// or names them as left if the batch gives up.
    /// </summary>
    private async Task<bool> SettleAsync(LaneSet lanes, Batch batch, CancellationToken askToken)
    {
        bool alive = await EndLanesAsync(lanes, batch).ConfigureAwait(false);
        foreach (LaneEnd aside in lanes.TakeAsideInOrder())
        {
            // Its own folder, as the walk may be in another one by now.
            CurrentItem.Value = aside.Folder;
            if (_stopped)
            {
                // It only ends in its folder.
            }
            else if (batch.GivesUp)
            {
                batch.Leave(aside.Item.Within + aside.Item.Entry.Name, WhyLeft(batch));
                AddLeft(aside.Item, batch);
            }
            else
            {
                alive = await CopyEntryAsync(aside.Item, batch, askToken).ConfigureAwait(false);
            }

            aside.Folder?.Ended();
        }

        return alive;
    }

    private async Task<LaneEnd> CopyInLaneAsync(int at, CopyItem item, long asks, Batch batch, CancellationToken askToken)
    {
        ItemState? folder = CurrentItem.Value;
        InLane.Value = true;
        int now = Interlocked.Increment(ref _atOnce);
        int most;
        while ((most = Volatile.Read(ref _mostAtOnce)) < now && Interlocked.CompareExchange(ref _mostAtOnce, now, most) != most)
        {
        }

        try
        {
            return new LaneEnd(at, item, folder, await CopyEntryAsync(item, batch, askToken).ConfigureAwait(false), Aside: false);
        }
        catch (AskInOrderException)
        {
            return new LaneEnd(at, item, folder, Alive: true, Aside: true);
        }
        finally
        {
            Interlocked.Decrement(ref _atOnce);
            Interlocked.Add(ref _asked, -asks);
        }
    }

    /// <summary>
    /// How a small file's lane ended: the connection is up or gone, or the file stepped aside to be asked about in
    /// order.
    /// </summary>
    private sealed record LaneEnd(int At, CopyItem Item, ItemState? Folder, bool Alive, bool Aside);

    /// <summary>
    /// The small files that are in flight or stepped aside: of one <see cref="CopyAllAsync"/>, or of a tree whose
    /// folders share them (<see cref="RunsOn"/>).
    /// </summary>
    private sealed class LaneSet
    {
        private readonly List<LaneEnd> _aside = [];
        private int _next;

        public List<Task<LaneEnd>> Running { get; } = [];

        public bool HasAside => _aside.Count > 0;

        public bool HasAsideOutside(ItemState? folder) => _aside.Exists(end => !ReferenceEquals(end.Folder, folder));

        /// <summary>A file's place in the order of the questions.</summary>
        public int Next() => _next++;

        /// <summary>Records a lane's end; false when the connection is gone.</summary>
        public bool Took(LaneEnd end)
        {
            if (end.Aside)
            {
                _aside.Add(end); // it ends in its folder once it has been asked about
            }
            else
            {
                end.Folder?.Ended();
            }

            return end.Alive;
        }

        public List<LaneEnd> TakeAsideInOrder()
        {
            List<LaneEnd> aside = [.. _aside.OrderBy(end => end.At)];
            _aside.Clear();
            return aside;
        }
    }

    /// <summary>Thrown by a small file in a lane that found an existing file, so it is asked about in order.</summary>
    private sealed class AskInOrderException() : Exception("asked in order");

    private bool IsSmall(CopyItem item) =>
        item.Work is FileWork.Copy or FileWork.Move && item.Entry.Kind == FileKind.File &&
        item.Entry.Size <= (item is { Work: FileWork.Move, Direction: CopyDirection.OnServer, ByCopy: false }
            ? Math.Clamp(4 * Interlocked.Read(ref _quickRename), SmallFile, SmallRename)
            : SmallFile);
}
