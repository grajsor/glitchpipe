namespace Ssh.App;

// Small files side by side: which files go in a lane, how many at once, and how the lanes end.
public sealed partial class CopyQueue
{
    /// <summary>
    /// A file this size or smaller that is moved within the server goes beside others too: that is a rename. Not a
    /// bigger one, as some servers copy the file for it, one after the other, and the last of six waits for them all.
    /// </summary>
    private const long SmallRename = 64 * SmallFile;

    /// <summary>What a small file from the server has on the way at a time, at least.</summary>
    private static long AsksFor(CopyItem item) => item.Direction == CopyDirection.ToHere ? Math.Min(item.Entry.Size, ReadBlock) : 0;

    /// <summary>
    /// Whether a small file may go beside the others. It waits behind what they asked for: on a slow line that is longer
    /// than an answer is waited for, and all would fail, so there they go one or two at a time.
    /// </summary>
    private bool HasRoomFor(long asks) => Interlocked.Read(ref _asked) + asks <= Math.Max(2 * ReadBlock, 15 * _pace.PerSecond);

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

    private bool IsSmall(CopyItem item) =>
        item.Work is FileWork.Copy or FileWork.Move && item.Entry.Kind == FileKind.File &&
        item.Entry.Size <= (item is { Work: FileWork.Move, Direction: CopyDirection.OnServer, ByCopy: false }
            ? Math.Clamp(4 * Interlocked.Read(ref _quickRename), SmallFile, SmallRename)
            : SmallFile);
}
