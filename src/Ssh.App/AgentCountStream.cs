using System.Buffers.Binary;
using System.IO;

namespace Ssh.App;

/// <summary>One signature the server asks the forwarded agent for (PLAN.md 3.10).</summary>
/// <param name="KeyBlob">The public key blob from the request; empty when it cannot be read.</param>
/// <param name="Gone">Cancelled when the channel ends: nobody waits for the signature any more.</param>
public sealed record SignQuestion(byte[] KeyBlob, CancellationToken Gone = default);

/// <summary>
/// A pass-through for the "all keys" forwarded agent channel: it reads each
/// client-to-agent frame's length and type byte and counts a signature
/// request (13), changing nothing (PLAN.md 3.10). With the setting to ask before
/// each signature on, the channel is a <see cref="ScopedAgentStream.EveryKey"/>
/// instead, which asks off SSH.NET's receive thread.
/// </summary>
internal sealed class AgentCountStream(Stream inner, Action signRequested) : Stream
{
    private readonly byte[] _prefix = new byte[4];
    private int _prefixHave;
    private int _frameLength;
    private int _remaining;
    private bool _inBody;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }

    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);

    public override void Write(byte[] buffer, int offset, int count)
    {
        Count(new ReadOnlySpan<byte>(buffer, offset, count));
        inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Count(buffer);
        inner.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Count(new ReadOnlySpan<byte>(buffer, offset, count));
        return inner.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Count(buffer.Span);
        return inner.WriteAsync(buffer, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Reads the 4-byte length and the type byte of each frame as it passes.</summary>
    private void Count(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            if (_inBody)
            {
                if (_remaining == _frameLength && value == 13)
                {
                    signRequested();
                }

                if (--_remaining == 0)
                {
                    _inBody = false;
                    _prefixHave = 0;
                }

                continue;
            }

            _prefix[_prefixHave++] = value;
            if (_prefixHave < 4)
            {
                continue;
            }

            _prefixHave = 0;
            uint length = BinaryPrimitives.ReadUInt32BigEndian(_prefix);
            if (length == 0 || length > ScopedAgentStream.MaxFrame)
            {
                continue;
            }

            _frameLength = (int)length;
            _remaining = _frameLength;
            _inBody = true;
        }
    }
}
