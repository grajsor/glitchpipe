using System.IO;

namespace Ssh.App;

/// <summary>
/// The source of an upload, read no faster than the server confirms (PLAN.md 7.1), so unconfirmed bytes stay under the
/// limit. After 2 s without a confirmation one block goes through, so that a refused write shows its error.
/// <see cref="CopyQueue.Stop"/> makes it return 0. Files uploading in parallel share one limit (<see cref="Share"/>).
/// </summary>
public sealed class PacedStream(
    Stream inner,
    Func<int> limit,
    Func<long> confirmed,
    Func<bool> stopped,
    SemaphoreSlim confirmedSignal) : Stream
{
    private long _read;

    /// <summary>Where each read ended that was not confirmed yet, in order: each is one write.</summary>
    private readonly Queue<long> _ends = new();

    /// <summary>Confirmed before one that went out earlier.</summary>
    private readonly HashSet<long> _came = [];
    private long _wholeTo;

    /// <summary>Whoever writes tells what was confirmed (<see cref="Came"/>), to know <see cref="WholeTo"/>.</summary>
    public bool Counts { get; init; }

    /// <summary>Up to where every byte read was confirmed, with nothing missing before it.</summary>
    public long WholeTo
    {
        get
        {
            lock (_ends)
            {
                return _wholeTo;
            }
        }
    }

    /// <summary>The server has the write that ended here, counted like <see cref="BytesRead"/>.</summary>
    public void Came(long end)
    {
        lock (_ends)
        {
            _came.Add(end);
            while (_ends.TryPeek(out long next) && _came.Remove(next))
            {
                _wholeTo = _ends.Dequeue();
            }
        }
    }

    private void Went(int bytes)
    {
        _read += bytes;
        if (Counts && bytes > 0)
        {
            lock (_ends)
            {
                _ends.Enqueue(_read);
            }
        }
    }

    /// <summary>Null when the file is uploaded alone.</summary>
    public SharedPace.Share? Share { get; init; }

    public long BytesRead => _read;

    public bool WasRead { get; private set; }

    /// <summary>The source itself could not be read, so the server did not refuse anything.</summary>
    public bool ReadFailed { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        WasRead = true;
        if (Share is { } share)
        {
            if (stopped())
            {
                return 0;
            }

            // Read before it waits: only then is it known how much goes out, and the file's end needs no room.
            int next = await ReadInnerAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (next > 0 && !await share.TakeAsync(next, limit, stopped, cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            Went(next);
            return next;
        }

        bool waited = false;
        while (!stopped())
        {
            if (_read - confirmed() < limit())
            {
                break;
            }

            if (waited)
            {
                // 2 s without a confirmation: one block goes through, so the
                // library sees a refused write (a full disk) instead of waiting
                // for ever.
                break;
            }

            waited = true;
            if (await confirmedSignal.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
            {
                waited = false;
            }
        }

        if (stopped())
        {
            return 0;
        }

        int read = await ReadInnerAsync(buffer, cancellationToken).ConfigureAwait(false);
        Went(read);
        return read;
    }

    private async ValueTask<int> ReadInnerAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReadFailed = true;
            throw;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// The unconfirmed bytes of all small files uploading in parallel. They stay under the limit of one big file (PLAN.md
/// 7.1), so the terminal's keys wait behind no more than that. Thread-safe.
/// </summary>
public sealed class SharedPace
{
    /// <summary>How long, in ms, nothing is confirmed before one block goes through.</summary>
    private const int Quiet = 2000;

    /// <summary>How often a waiting file checks for a stop or a long silence.</summary>
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(250);

    private readonly Lock _gate = new();

    /// <summary>Done when there is room again; null while nobody waits.</summary>
    private TaskCompletionSource? _room;

    private long _onTheWay;

    /// <summary>Since when data has been on the way with no confirmation.</summary>
    private long _quietSince;

    /// <param name="offset">Where in the file the first byte goes: what is before it is there already.</param>
    public Share Begin(long offset) => new(this, offset);

    /// <summary>One file's part. Its <see cref="End"/> gives back what is still out, however the file ended.</summary>
    public sealed class Share
    {
        private readonly SharedPace _all;
        private long _onTheWay;
        private long _confirmed;
        private bool _ended;

        internal Share(SharedPace all, long offset)
        {
            _all = all;
            _confirmed = offset;
        }

        /// <summary>Waits for room and takes it, in one step: files that look at once would all find the same room. False: stopped.</summary>
        public async Task<bool> TakeAsync(int bytes, Func<int> limit, Func<bool> stopped, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(limit);
            ArgumentNullException.ThrowIfNull(stopped);
            while (!stopped())
            {
                Task room;
                lock (_all._gate)
                {
                    long now = Environment.TickCount64;

                    // A refused write is never confirmed, and the file only hears of it at its next block. So one block
                    // goes after a silence: one for all files together, or a slow line would have no limit.
                    bool quiet = _onTheWay > 0 && now - _all._quietSince >= Quiet;
                    if (quiet || _all._onTheWay < limit())
                    {
                        if (quiet || _all._onTheWay == 0)
                        {
                            _all._quietSince = now;
                        }

                        _onTheWay += bytes;
                        _all._onTheWay += bytes;
                        return true;
                    }

                    _all._room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    room = _all._room.Task;
                }

                try
                {
                    await room.WaitAsync(Look, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }

            return false;
        }

        /// <summary>The server has the file up to here. Answers can come out of order, and late ones after the end.</summary>
        public void Confirm(long upTo)
        {
            lock (_all._gate)
            {
                if (_ended || upTo <= _confirmed)
                {
                    return;
                }

                long came = upTo - _confirmed;
                _confirmed = upTo;
                _all._quietSince = Environment.TickCount64;
                GiveBack(came);
            }
        }

        /// <summary>Nothing more goes out, and no answer is waited for.</summary>
        public void End()
        {
            lock (_all._gate)
            {
                _ended = true;
                GiveBack(_onTheWay);
            }
        }

        private void GiveBack(long bytes)
        {
            _onTheWay -= bytes;
            _all._onTheWay -= bytes;
            _all._room?.TrySetResult();
            _all._room = null;
        }
    }
}
