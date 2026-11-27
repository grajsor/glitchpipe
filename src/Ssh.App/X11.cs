using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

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

/// <summary>At most 16 X11 channels per session; the 17th ends at once.</summary>
public sealed class X11ChannelBudget(int limit = 16)
{
    private int _open;

    public bool TryOpen(Func<Stream> create, out Stream stream)
    {
        ArgumentNullException.ThrowIfNull(create);
        if (Interlocked.Increment(ref _open) > limit)
        {
            _ = Interlocked.Decrement(ref _open);
            stream = Stream.Null;
            return false;
        }

        stream = new Counted(create(), () => Interlocked.Decrement(ref _open));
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

/// <summary>
/// One forwarded X11 connection. The server's X client must open with the
/// session's one-time cookie, as OpenSSH requires; only then is the local X
/// server dialled, with the cookie stripped, so it sees a plain local client.
/// Any other first packet closes the channel without reaching the X server.
/// </summary>
public sealed class X11GateStream : Stream
{
    private const string CookieName = "MIT-MAGIC-COOKIE-1";
    private readonly X11Display _display;
    private readonly byte[] _cookie;
    private readonly TaskCompletionSource<Stream?> _server = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MemoryStream _setup = new();
    private bool _open;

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

    /// <summary>Bytes from the server's X client: the setup packet is checked first.</summary>
    public override void Write(byte[] buffer, int offset, int count)
    {
        if (_open)
        {
            Stream server = _server.Task.Result!;
            server.Write(buffer, offset, count);
            return;
        }

        _setup.Write(buffer, offset, count);
        if (!TryCheck(_setup.ToArray(), out byte[]? setup, out byte[]? rest))
        {
            return; // more of the setup packet to come
        }

        if (setup is null)
        {
            _ = _server.TrySetResult(null); // refused: Read ends, the channel closes
            return;
        }

        TcpClient client = new();
        try
        {
            client.Connect(_display.Host, _display.Port);
        }
        catch (SocketException)
        {
            client.Dispose();
            _ = _server.TrySetResult(null);
            return;
        }

        NetworkStream stream = client.GetStream();
        stream.Write(setup);
        stream.Write(rest);
        _open = true;
        _ = _server.TrySetResult(stream);
    }

    public override void Flush()
    {
        if (_open)
        {
            _server.Task.Result!.Flush();
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ = _server.TrySetResult(null);
            if (_server.Task.Result is { } server)
            {
                server.Dispose();
            }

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
