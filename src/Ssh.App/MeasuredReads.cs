using System.IO;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>
/// A server file read with no more on the way than <paramref name="readsAhead"/> allows (PLAN.md 7.1). SSH.NET alone
/// goes up to a hundred reads, and on a slow line the last of them would wait longer than an answer is waited for.
/// </summary>
internal sealed class MeasuredReads(SftpFileStream file, CopyPace pace, Func<int> readsAhead) : Stream
{
    /// <summary>SSH.NET's reads without a buffer size of the channel's own.</summary>
    public const int Block = 32 * 1024;

    /// <summary>For a file with a speed of its own to measure, as nothing else of note comes on its channel meanwhile.</summary>
    public static MeasuredReads Alone(SftpFileStream file)
    {
        var pace = new CopyPace();
        return new MeasuredReads(file, pace, () => (int)Math.Min(CopyPace.Most, pace.ComesInTime) / Block);
    }

    public override bool CanRead => true;

    public override bool CanSeek => file.CanSeek;

    public override bool CanWrite => false;

    public override long Length => file.Length;

    public override long Position
    {
        get => file.Position;
        set => file.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        file.MaxReadAhead = Math.Max(1, readsAhead());
        return Counted(file.Read(buffer, offset, count));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        file.MaxReadAhead = Math.Max(1, readsAhead());
        return Counted(await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            file.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Counted(int read)
    {
        pace.Came(read);
        return read;
    }
}
