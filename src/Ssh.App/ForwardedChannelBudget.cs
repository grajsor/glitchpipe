using System.IO;
using System.Threading;

namespace Ssh.App;

/// <summary>At most <paramref name="limit"/> forwarded channels per session; the next ends at once.</summary>
public sealed class ForwardedChannelBudget(int limit)
{
    private int _open;
    private int _openedOnPoolThreads;

    /// <summary>Channels open now.</summary>
    public int Open => Volatile.Read(ref _open);

    /// <summary>Channels whose local end was opened on a thread pool thread.</summary>
    public int OpenedOnPoolThreads => Volatile.Read(ref _openedOnPoolThreads);

    /// <param name="allowed">
    /// Asked as the channel opens, and at each of its requests and answers: a no refuses it, or ends one that is open.
    /// Null: always allowed.
    /// </param>
    /// <exception cref="IOException">It is not allowed: the library refuses the channel.</exception>
    public bool TryOpen(Func<Stream> create, out Stream stream, Func<bool>? allowed = null)
    {
        ArgumentNullException.ThrowIfNull(create);
        ThrowIfOff(allowed);
        if (Interlocked.Increment(ref _open) > limit)
        {
            _ = Interlocked.Decrement(ref _open);
            stream = Stream.Null;
            return false;
        }

        if (Thread.CurrentThread.IsThreadPoolThread)
        {
            _ = Interlocked.Increment(ref _openedOnPoolThreads);
        }

        try
        {
            stream = new Counted(create(), () => Interlocked.Decrement(ref _open), allowed);
        }
        catch
        {
            _ = Interlocked.Decrement(ref _open);
            throw;
        }

        return true;
    }

    private static void ThrowIfOff(Func<bool>? allowed)
    {
        if (allowed?.Invoke() == false)
        {
            throw new IOException("not allowed any more");
        }
    }

    private sealed class Counted(Stream inner, Action release, Func<bool>? allowed) : Stream
    {
        private int _released;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            return allowed?.Invoke() == false ? 0 : read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            allowed is null
                ? inner.ReadAsync(buffer, offset, count, cancellationToken)
                : ReadWhileAllowedAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            allowed is null ? inner.ReadAsync(buffer, cancellationToken) : ReadWhileAllowedAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (allowed?.Invoke() == false)
            {
                // The read that waits for an answer ends with it, and so does the channel: the server's program is told.
                Dispose();
            }

            ThrowIfOff(allowed);
            inner.Write(buffer, offset, count);
        }

        /// <summary>An answer that comes after the no goes nowhere: the stream has ended.</summary>
        private async ValueTask<int> ReadWhileAllowedAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (allowed!())
            {
                return read;
            }

            Dispose(); // requests that wait are not answered either
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _released, 1) == 0)
            {
                release();
            }

            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
