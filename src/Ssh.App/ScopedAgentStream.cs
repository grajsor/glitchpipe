using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Ssh.App;

/// <summary>One signature the server asks the forwarded agent for (PLAN.md 3.10).</summary>
/// <param name="KeyBlob">The public key blob from the request; empty when it cannot be read.</param>
/// <param name="Gone">Cancelled when the channel ends: nobody waits for the signature any more.</param>
public sealed record SignQuestion(byte[] KeyBlob, CancellationToken Gone = default);

/// <summary>
/// The server's agent channel, answered only for the key this session logged
/// in with. Frames are untrusted: a bad length, a truncated or unknown frame,
/// or a request for another key gets a failure, never a forwarded request.
/// <see cref="EveryKey"/> is the "every key" channel: it lists and signs with
/// every key, and refuses the rest as well, so a server can neither add a key to
/// the agent, nor remove one, nor lock it.
/// </summary>
public sealed class ScopedAgentStream : Stream
{
    public const int MaxFrame = 256 * 1024;
    private readonly byte[][] _allowed;
    private readonly Func<byte[], Task<byte[]>> _exchange;
    private readonly Action? _signRequested;
    private readonly Func<SignQuestion, bool>? _ask;
    private readonly bool _everyKey;
    private readonly bool _oldRsa;
    private readonly object _gate = new();
    private readonly List<byte> _incoming = [];
    private readonly List<byte[]> _outgoing = [];
    private int _outgoingBytes;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _gone = new();
    private bool _ended;

    // Set while a worker answers the queued frames; at most one runs, so the
    // answers keep the order of the requests.
    private bool _processing;

    public ScopedAgentStream(
        IEnumerable<byte[]> allowed,
        Func<byte[], Task<byte[]>> exchange,
        Action? signRequested = null,
        Func<SignQuestion, bool>? ask = null)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        _exchange = exchange ?? throw new ArgumentNullException(nameof(exchange));
        _signRequested = signRequested;
        _ask = ask;
        _allowed = [.. allowed.Select(blob => blob.ToArray())];
    }

    private ScopedAgentStream(Func<byte[], Task<byte[]>> exchange, Action? signRequested, Func<SignQuestion, bool> ask, bool oldRsa)
    {
        _exchange = exchange ?? throw new ArgumentNullException(nameof(exchange));
        _signRequested = signRequested;
        _ask = ask ?? throw new ArgumentNullException(nameof(ask));
        _allowed = [];
        _everyKey = true;
        _oldRsa = oldRsa;
    }

    /// <summary>
    /// The "every key" channel (PLAN.md 3.10). Requests are answered off SSH.NET's
    /// receive thread, as in the scoped mode, so a question never stalls the
    /// connection; a list or sign request goes to the agent unchanged, and a
    /// refused one is answered with a failure in its turn.
    /// </summary>
    /// <param name="oldRsa">An RSA signature with SHA-1 passes: an <c>ssh</c> on an old server knows no other.</param>
    public static ScopedAgentStream EveryKey(
        Func<byte[], Task<byte[]>> exchange,
        Action? signRequested,
        Func<SignQuestion, bool> ask,
        bool oldRsa = false) => new(exchange, signRequested, ask, oldRsa);

    public override bool CanRead => true;
    public override bool CanSeek => false;

    /// <summary>False once the channel has ended: SSH.NET then ends it, also under an answer the server does not take.</summary>
    public override bool CanWrite
    {
        get
        {
            lock (_gate)
            {
                return !_ended;
            }
        }
    }

    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <summary>
    /// Queues the server's bytes and returns at once. SSH.NET calls this from
    /// the connection's receive thread; asking the agent there (which can take
    /// up to its 60 s timeout) would freeze the whole session, so a worker
    /// answers the frames off that thread.
    /// </summary>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        bool start = false;
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _incoming.AddRange(buffer);

            // Bounded: a server streaming past a channel's window while a
            // question waits ends the channel here (vetting D-9).
            if (_incoming.Count > (2 * MaxFrame) + 4)
            {
                _ended = true;
                _processing = false;
                _incoming.Clear();
                _outgoing.Clear();
                Monitor.PulseAll(_gate);
                _signal.Release();
                return;
            }

            if (!_processing)
            {
                _processing = true;
                start = true;
            }
        }

        if (start)
        {
            // A thread of its own: it may wait for the user, and several channels at once would hold up the pool.
            _ = Task.Factory.StartNew(ProcessFrames, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        lock (_gate)
        {
            while (_outgoing.Count == 0 && !_ended)
            {
                _ = Monitor.Wait(_gate);
            }

            if (_outgoing.Count == 0)
            {
                return 0;
            }

            byte[] next = _outgoing[0];
            int count = Math.Min(buffer.Length, next.Length);
            _outgoingBytes -= count;
            next.AsSpan(0, count).CopyTo(buffer);
            if (count == next.Length)
            {
                _outgoing.RemoveAt(0);
            }
            else
            {
                _outgoing[0] = next[count..];
            }

            return count;
        }
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_outgoing.Count > 0 || _ended)
                {
                    return Read(buffer.AsSpan(offset, count));
                }
            }

            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_outgoing.Count > 0 || _ended)
                {
                    return Read(buffer.Span);
                }
            }

            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (_gate)
        {
            _ended = true;
            Monitor.PulseAll(_gate);
            _signal.Release();
        }

        _gone.Cancel(); // a question for it is not asked any more
        base.Dispose(disposing);
    }

    private void ProcessFrames()
    {
        while (true)
        {
            byte[]? body;
            lock (_gate)
            {
                if (_ended || _incoming.Count < 4)
                {
                    _processing = false;
                    return;
                }

                uint length = BinaryPrimitives.ReadUInt32BigEndian(CollectionsMarshal.AsSpan(_incoming));
                if (length > MaxFrame)
                {
                    _ended = true;
                    _processing = false;
                    _incoming.Clear();
                    _outgoing.Clear();
                    Monitor.PulseAll(_gate);
                    _signal.Release();
                    return;
                }

                if (length == 0)
                {
                    _ended = true;
                    _processing = false;
                    _incoming.Clear();
                    Monitor.PulseAll(_gate);
                    _signal.Release();
                    return;
                }

                if (_incoming.Count < 4 + length)
                {
                    _processing = false;
                    return;
                }

                body = _incoming.GetRange(4, (int)length).ToArray();
                _incoming.RemoveRange(0, 4 + (int)length);
            }

            byte[] answer;
            try
            {
                answer = Answer(body);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                answer = [5];
            }

            lock (_gate)
            {
                if (!_ended)
                {
                    byte[] frame = FrameAnswer(answer);
                    _outgoing.Add(frame);
                    _outgoingBytes += frame.Length;

                    // Bounded like the requests: a server that takes no answers ends the channel.
                    if (_outgoingBytes > 2 * MaxFrame)
                    {
                        _ended = true;
                        _incoming.Clear();
                        _outgoing.Clear();
                    }

                    Monitor.PulseAll(_gate);
                    _signal.Release();
                }
            }
        }
    }

    private byte[] Answer(byte[] body)
    {
        if (body is [13, ..])
        {
            // Every request counts, including one this stream refuses (PLAN.md 3.10).
            _signRequested?.Invoke();
            return Sign(body);
        }

        if (body is not [11])
        {
            return [AgentFailure];
        }

        if (!_everyKey)
        {
            return Identities();
        }

        byte[] listed = _exchange(body).GetAwaiter().GetResult();
        return listed.Length == 0 ? [AgentFailure] : listed;
    }

    private byte[] Identities()
    {
        if (_allowed.Length == 0)
        {
            return [12, 0, 0, 0, 0];
        }

        byte[] answer = _exchange([11]).GetAwaiter().GetResult();
        if (answer.Length < 5 || answer[0] != 12)
        {
            return [5];
        }

        int position = 5;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(answer.AsSpan(1, 4));
        var kept = new List<(byte[] Blob, byte[] Comment)>();
        for (uint i = 0; i < count; i++)
        {
            if (!TryReadString(answer, ref position, out byte[]? blob) ||
                !TryReadString(answer, ref position, out byte[]? comment))
            {
                return [5];
            }

            if (_allowed.Any(allowed => allowed.AsSpan().SequenceEqual(blob)))
            {
                kept.Add((blob, comment));
            }
        }

        using var output = new MemoryStream();
        output.WriteByte(12);
        WriteUInt32(output, (uint)kept.Count);
        foreach ((byte[] blob, byte[] comment) in kept)
        {
            WriteString(output, blob);
            WriteString(output, comment);
        }

        return output.ToArray();
    }

    private byte[] Sign(byte[] body)
    {
        int position = 1;
        if (!TryReadString(body, ref position, out byte[]? blob) ||
            !TryReadString(body, ref position, out _) ||
            position + 4 > body.Length)
        {
            return [AgentFailure];
        }

        if (!_everyKey && !_allowed.Any(allowed => allowed.AsSpan().SequenceEqual(blob)))
        {
            return [AgentFailure];
        }

        // A forwarded RSA key signs only with SHA-2, as the app's own login does
        // (PLAN.md 2.3): a request without the flags, or an answer of another
        // kind, is refused here rather than passed on (V3).
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(position, 4));
        bool rsa = !_oldRsa && IsRsa(blob);
        if (rsa && (flags & (AgentRsaSha2_256 | AgentRsaSha2_512)) == 0)
        {
            return [AgentFailure];
        }

        // Asked only about a request the channel would sign (D5).
        if (_ask is not null && !_ask(new SignQuestion(blob, _gone.Token)))
        {
            return [AgentFailure];
        }

        byte[] answer = _exchange(body).GetAwaiter().GetResult();
        if (answer.Length == 0)
        {
            return [AgentFailure];
        }

        if (rsa && !SignsWith(answer, (flags & AgentRsaSha2_512) != 0 ? "rsa-sha2-512" : "rsa-sha2-256"))
        {
            return [AgentFailure];
        }

        return answer;
    }

    private const byte AgentFailure = 5;
    private const byte AgentSignResponse = 14;
    private const uint AgentRsaSha2_256 = 2;
    private const uint AgentRsaSha2_512 = 4;

    /// <summary>Whether the key blob's type is one whose signatures must be SHA-2.</summary>
    private static bool IsRsa(byte[] blob)
    {
        int position = 0;
        return TryReadString(blob, ref position, out byte[] type) &&
            (type.AsSpan().SequenceEqual("ssh-rsa"u8) || type.AsSpan().SequenceEqual("ssh-rsa-cert-v01@openssh.com"u8));
    }

    /// <summary>Whether the agent's answer is a sign response signing with <paramref name="kind"/>.</summary>
    private static bool SignsWith(byte[] answer, string kind)
    {
        if (answer.Length < 2 || answer[0] != AgentSignResponse)
        {
            return false;
        }

        int position = 1;
        if (!TryReadString(answer, ref position, out byte[] signature))
        {
            return false;
        }

        int inner = 0;
        return TryReadString(signature, ref inner, out byte[] format) &&
            format.AsSpan().SequenceEqual(System.Text.Encoding.ASCII.GetBytes(kind));
    }

    private static byte[] FrameAnswer(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    private static bool TryReadString(byte[] data, ref int position, out byte[] value)
    {
        value = [];
        if (position + 4 > data.Length)
        {
            return false;
        }

        uint length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
        position += 4;
        if (length > data.Length - position)
        {
            return false;
        }

        value = data.AsSpan(position, (int)length).ToArray();
        position += (int)length;
        return true;
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteString(Stream stream, byte[] value)
    {
        WriteUInt32(stream, (uint)value.Length);
        stream.Write(value);
    }
}
