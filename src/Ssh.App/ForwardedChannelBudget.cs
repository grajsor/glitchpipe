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

    public bool TryOpen(Func<Stream> create, out Stream stream)
    {
        ArgumentNullException.ThrowIfNull(create);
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
            stream = new Counted(create(), () => Interlocked.Decrement(ref _open));
        }
        catch
        {
            _ = Interlocked.Decrement(ref _open);
            throw;
        }

        return true;
    }

    private sealed class Counted(Stream inner, Action release) : Stream
    {
        private bool _released;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_released)
            {
                _released = true;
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
