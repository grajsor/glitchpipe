using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ssh.App;

/// <summary>
/// An X server on this machine (PLAN.md 3.11): <c>host:N[.screen]</c>, reached
/// at TCP port 6000 + N, as Windows X servers (VcXsrv, X410) listen.
/// </summary>
public sealed record X11Display(string Host, int Number, int Screen)
{
    public const string Default = "localhost:0";

    public int Port => 6000 + Number;

    public override string ToString() => $"{Host}:{Number.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Empty is no forwarding (<paramref name="display"/> null) and valid.</summary>
    public static bool TryParse(string text, out X11Display? display, out string error)
    {
        ArgumentNullException.ThrowIfNull(text);
        display = null;
        error = string.Empty;
        string value = text.Trim();
        if (value.Length == 0)
        {
            return true;
        }

        error = $"X11 display: {(value.Length > 40 ? value[..40] + "…" : value)} is not host:number (localhost:0)";
        int colon = value.LastIndexOf(':');
        if (colon <= 0 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return false;
        }

        string host = value[..colon];
        string[] parts = value[(colon + 1)..].Split('.');
        if (parts.Length > 2 || host.Contains(':', StringComparison.Ordinal) ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number > 59535)
        {
            return false;
        }

        int screen = 0;
        if (parts.Length == 2 && !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out screen))
        {
            return false;
        }

        display = new X11Display(host, number, screen);
        error = string.Empty;
        return true;
    }
}

/// <summary>
/// One forwarded X11 connection. The server's X client must open with the
/// session's one-time cookie, as OpenSSH requires; only then is the local X
/// server dialled, with the cookie stripped, so it sees a plain local client.
/// Any other first packet closes the channel without reaching the X server.
/// </summary>
public sealed class X11GateStream : Stream
{
    private const string CookieName = "MIT-MAGIC-COOKIE-1";

    /// <summary>What waits for a slow X server before the server's program has to wait too (PLAN.md 3.11).</summary>
    private const int MaxQueued = 1024 * 1024;

    private readonly X11Display _display;
    private readonly byte[] _cookie;
    private readonly TaskCompletionSource<Stream?> _server = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MemoryStream _setup = new();
    private readonly object _gate = new();
    private readonly Queue<byte[]> _queue = new();
    private int _queued;
    private bool _workerStarted;
    private bool _ended;

    public X11GateStream(X11Display display, byte[] cookie)
    {
        _display = display;
        _cookie = cookie;
    }

    /// <summary>A new cookie for <c>x11-req</c>: 16 random bytes, never the real X server's.</summary>
    public static byte[] NewCookie() => RandomNumberGenerator.GetBytes(16);

    /// <summary>The cookie as the request carries it: lowercase hex.</summary>
    public static byte[] Hex(byte[] cookie) => Encoding.ASCII.GetBytes(Convert.ToHexStringLower(cookie));

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>The X server's answers; 0 (end) when the gate refused or closed.</summary>
    public override int Read(byte[] buffer, int offset, int count) =>
        _server.Task.GetAwaiter().GetResult() is { } server ? server.Read(buffer, offset, count) : 0;

    /// <summary>The asynchronous read does not hold a thread pool thread while the X server is quiet.</summary>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc/>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(buffer, cancellationToken);

    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        Stream? server = await _server.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return server is null ? 0 : await server.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Bytes from the server's X client: they are queued and a worker checks the setup, dials the X server and
    /// writes them in order. Waits while the X server is behind, never on the connection's receive
    /// thread, and the channel's window then makes the server's program wait.
    /// </summary>
    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return;
        }

        lock (_gate)
        {
            while (_queued > MaxQueued && !_ended)
            {
                Monitor.Wait(_gate);
            }

            if (_ended)
            {
                return;
            }

            _queue.Enqueue(buffer.AsSpan(offset, count).ToArray());
            _queued += count;
            if (!_workerStarted)
            {
                _workerStarted = true;
                _ = Task.Factory.StartNew(Pump, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>The worker: the setup packet first, then the dial, then the queued bytes in order.</summary>
    private void Pump()
    {
        TcpClient? client = null;
        NetworkStream? server = null;
        bool handedOver = false;
        try
        {
            while (true)
            {
                byte[] item;
                lock (_gate)
                {
                    while (_queue.Count == 0 && !_ended)
                    {
                        Monitor.Wait(_gate);
                    }

                    if (_ended || _queue.Count == 0)
                    {
                        return;
                    }

                    item = _queue.Dequeue();
                    _queued -= item.Length;
                    Monitor.PulseAll(_gate);
                }

                if (server is null)
                {
                    _setup.Write(item);
                    byte[] data = _setup.ToArray();
                    if (!TryCheck(data, out byte[]? setup, out byte[]? rest))
                    {
                        continue; // more of the setup packet to come
                    }

                    if (setup is null)
                    {
                        End(); // refused: Read ends, the channel closes
                        return;
                    }

                    client = new TcpClient();
                    try
                    {
                        client.Connect(_display.Host, _display.Port);
                    }
                    catch (SocketException)
                    {
                        End();
                        return;
                    }

                    // fkshh: the X connection can end while the dial is in flight;
                    // a late X server is closed at once and never gets the setup.
                    lock (_gate)
                    {
                        if (_ended)
                        {
                            return;
                        }
                    }

                    server = client.GetStream();
                    server.Write(setup);
                    server.Write(rest);
                    if (!_server.TrySetResult(server))
                    {
                        return; // End() already answered the read; the finally closes both
                    }

                    handedOver = true;
                    continue;
                }

                server.Write(item);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            End(); // the X server or the channel went away
        }
        finally
        {
            if (!handedOver)
            {
                server?.Dispose();
                client?.Dispose();
            }
        }
    }

    /// <summary>Ends this X connection: nothing more is queued, and Read reports 0.</summary>
    private void End()
    {
        lock (_gate)
        {
            _ended = true;
            _queued = 0;
            _queue.Clear();
            Monitor.PulseAll(_gate);
        }

        _ = _server.TrySetResult(null);
        if (_server.Task.IsCompletedSuccessfully && _server.Task.Result is { } server)
        {
            server.Dispose();
        }
    }

    /// <summary>Nothing to flush: the worker writes the queue, and waiting for it here would hold the caller.</summary>
    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            End();
            _setup.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// The X11 connection setup (byte order, version, auth name and data, padded
    /// to 4): false while incomplete; then <paramref name="setup"/> is the packet
    /// with the auth stripped, or null when the cookie is not the session's.
    /// </summary>
    public bool TryCheck(byte[] data, out byte[]? setup, out byte[]? rest)
    {
        ArgumentNullException.ThrowIfNull(data);
        setup = null;
        rest = null;
        if (data.Length < 12)
        {
            return false;
        }

        bool little = data[0] == (byte)'l';
        if (!little && data[0] != (byte)'B')
        {
            return true; // not an X11 setup: refused
        }

        int nameLength = little ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6)) : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        int dataLength = little ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8)) : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8));
        int total = 12 + Pad(nameLength) + Pad(dataLength);
        if (data.Length < total)
        {
            return false;
        }

        string name = Encoding.ASCII.GetString(data, 12, nameLength);
        ReadOnlySpan<byte> cookie = data.AsSpan(12 + Pad(nameLength), dataLength);
        if (name != CookieName || !CryptographicOperations.FixedTimeEquals(cookie, _cookie))
        {
            return true;
        }

        setup = data[..12];
        setup[6] = setup[7] = setup[8] = setup[9] = 0; // no auth name, no auth data
        rest = data[total..];
        return true;
    }

    private static int Pad(int length) => (length + 3) & ~3;
}
