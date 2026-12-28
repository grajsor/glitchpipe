namespace Ssh.App;

// Small files side by side: which go in a lane, how many at once, and how the lanes end.
public sealed partial class CopyQueue
{
    /// <summary>
    /// Server-side moves up to this size also go in parallel, as they are renames. Not bigger ones: some servers copy
    /// the file, one at a time, and the sixth would wait for all.
    /// </summary>
    private const long SmallRename = 64 * SmallFile;

    /// <summary>The least a small download has on the way at a time.</summary>
    private static long AsksFor(CopyItem item) => item.Direction == CopyDirection.ToHere ? Math.Min(item.Entry.Size, ReadBlock) : 0;

    /// <summary>
    /// A small file waits behind what the others asked for. On a slow line that exceeds the answer timeout and all
    /// would fail, so only one or two go there.
    /// </summary>
    private bool HasRoomFor(long asks) => Interlocked.Read(ref _asked) + asks <= Math.Max(2 * ReadBlock, 15 * _pace.PerSecond);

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

    /// <summary>
    /// How a small file's lane ended: the connection is up or gone, or the file stepped aside to be asked about in
    /// order.
    /// </summary>
    private sealed record LaneEnd(int At, CopyItem Item, bool Alive, bool Aside);

    /// <summary>The small files of one <see cref="CopyAllAsync"/> that are in flight or stepped aside.</summary>
    private sealed class LaneSet
    {
        private readonly List<(int At, CopyItem Item)> _aside = [];

        public List<Task<LaneEnd>> Running { get; } = [];

        /// <summary>Records a lane's end; false when the connection is gone.</summary>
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

    /// <summary>Thrown by a small file in a lane that found an existing file, so it is asked about in order.</summary>
    private sealed class AskInOrderException() : Exception("asked in order");

    private bool IsSmall(CopyItem item) =>
        item.Work is FileWork.Copy or FileWork.Move && item.Entry.Kind == FileKind.File &&
        item.Entry.Size <= (item is { Work: FileWork.Move, Direction: CopyDirection.OnServer, ByCopy: false }
            ? Math.Clamp(4 * Interlocked.Read(ref _quickRename), SmallFile, SmallRename)
            : SmallFile);
}
