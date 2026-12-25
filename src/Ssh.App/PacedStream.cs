using System.IO;

namespace Ssh.App;

/// <summary>
/// The source of an upload, read no faster than the connection confirms
/// (PLAN.md 7.1): bytes read minus bytes the server confirmed stay under the
/// limit. After 2 s without a confirmation one block goes through, so a refused
/// write shows its error. <see cref="CopyQueue.Stop"/> makes it return 0.
/// </summary>
public sealed class PacedStream(
    Stream inner,
    Func<int> limit,
    Func<long> confirmed,
    Func<bool> stopped,
    SemaphoreSlim confirmedSignal) : Stream
{
    private long _read;

    /// <summary>How much of the source has gone out.</summary>
    public long BytesRead => _read;

    /// <summary>The upload asked for bytes.</summary>
    public bool WasRead { get; private set; }

    /// <summary>The source itself could not be read: what ended the upload is no refusal of its server.</summary>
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
                // A confirmation came; the limit decides again.
                waited = false;
            }
        }

        if (stopped())
        {
            return 0;
        }

        int read;
        try
        {
            read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReadFailed = true;
            throw;
        }

        _read += read;
        return read;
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
