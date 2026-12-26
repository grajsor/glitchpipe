using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>A file the viewer reads in pieces (PLAN.md 7.1).</summary>
public interface IViewSource : IDisposable
{
    string Name { get; }

    /// <summary>As it was at the open, or when it was last asked for.</summary>
    long Length { get; }

    /// <summary>Asks how long the file is now: a log grows, and one that is rotated in place gets short.</summary>
    Task<long> LengthNowAsync(CancellationToken cancellationToken);

    Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>
    /// A second stream of the file, for one search: <see cref="ReadAsync"/> does
    /// one read at a time, and scrolling must not wait for a search. May wait
    /// for the server; the caller disposes it, before this source.
    /// </summary>
    Stream OpenForFind();
}

/// <summary>
/// What a file held when it was opened whose size is given as 0, as for all those under <c>/proc</c>: each read of one makes
/// it anew, so its parts would not fit together either.
/// </summary>
internal sealed class HeldViewSource : IViewSource
{
    private const int Most = 16 * 1024 * 1024;

    /// <summary>One that never ends, as a log of the kernel's does, shows what came until then.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(10);

    private readonly byte[] _held;

    private HeldViewSource(string name, byte[] held, bool isWhole)
    {
        Name = name;
        _held = held;
        IsWhole = isWhole;
    }

    /// <summary>False: there was more than is held, or it did not end in time.</summary>
    public bool IsWhole { get; }

    /// <summary>The source itself when it has a size, or when there is nothing in it; it waits on the file, not for the window's thread.</summary>
    public static async Task<IViewSource> IfSizelessAsync(IViewSource source)
    {
        if (source.Length > 0)
        {
            return source;
        }

        var held = new MemoryStream();
        byte[] piece = new byte[64 * 1024];
        using var stop = new CancellationTokenSource(Longest);
        bool isWhole = false;
        try
        {
            while (!isWhole && held.Length < Most)
            {
                int read = await source.ReadAsync(held.Length, piece, stop.Token).ConfigureAwait(false);
                held.Write(piece, 0, read);
                isWhole = read == 0;
            }
        }
        catch (OperationCanceledException)
        {
            // What came is shown.
        }
        catch
        {
            source.Dispose();
            throw;
        }

        if (held.Length == 0)
        {
            return source;
        }

        source.Dispose();
        return new HeldViewSource(source.Name, held.ToArray(), isWhole);
    }

    public string Name { get; }

    public long Length => _held.Length;

    public Task<long> LengthNowAsync(CancellationToken cancellationToken) => Task.FromResult(Length);

    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = (int)Math.Clamp(_held.Length - offset, 0, buffer.Length);
        _held.AsMemory((int)Math.Min(offset, _held.Length), read).CopyTo(buffer);
        return Task.FromResult(read);
    }

    public Stream OpenForFind() => new MemoryStream(_held, writable: false);

    public void Dispose()
    {
    }
}

/// <summary>A file on this PC; a network share is read as Windows reads it (PLAN.md 7.1).</summary>
public sealed class LocalViewSource : IViewSource
{
    private readonly FileStream _stream;
    private readonly string _path;

    private LocalViewSource(string path)
    {
        _path = path;
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, Shared, bufferSize: 0); // what it holds may be written anew
        Length = _stream.Length;
    }

    /// <summary>Opens it off the UI thread; a failure throws from the task.</summary>
    public static Task<IViewSource> OpenAsync(string path) =>
        Task.Run(() => HeldViewSource.IfSizelessAsync(new LocalViewSource(path)));

    public string Name => Path.GetFileName(_path);

    /// <summary>Kept: the stream asks Windows each time, and the window's thread reads this.</summary>
    public long Length { get; private set; }

    public Task<long> LengthNowAsync(CancellationToken cancellationToken) => Task.Run(() => Length = _stream.Length, cancellationToken);

    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        _stream.Position = offset;
        return _stream.ReadAsync(buffer, cancellationToken).AsTask();
    }

    /// <summary>The file that is open, not its path again: a log rotated since then has another file there.</summary>
    public Stream OpenForFind()
    {
        SafeFileHandle same = ReOpenFile(_stream.SafeFileHandle, GenericRead, Shared, 0);
        if (!same.IsInvalid)
        {
            return new FileStream(same, FileAccess.Read);
        }

        // A file system that cannot do that: what is at the path.
        same.Dispose();
        return new FileStream(_path, FileMode.Open, FileAccess.Read, Shared);
    }

    private const FileShare Shared = FileShare.ReadWrite | FileShare.Delete;

    private const uint GenericRead = 0x80000000;

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, FileShare share, uint flags);

    public void Dispose() => _stream.Dispose();
}

/// <summary>A server file on its own SFTP channel, read in pieces by the viewer (PLAN.md 7.1).</summary>
public sealed class RemoteViewSource : IViewSource
{
    private readonly SftpClient _channel;
    private readonly SftpFileStream _stream;
    private readonly string _path;

    /// <summary>
    /// SSH.NET keeps what it has read ahead, the file's end or a refusal too, until it is to read elsewhere: the
    /// file may have grown since then, or may be read now.
    /// </summary>
    private bool _askAnew;
    private int _readsOn;

    private RemoteViewSource(RemoteFiles files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        _path = path;
        Name = path[(path.LastIndexOf('/') + 1)..];
        _channel = files.OpenCopyChannel();
        try
        {
            Length = (long)_channel.GetAttributes(path).Size;
            _stream = _channel.OpenRead(path);
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or InvalidOperationException or IOException)
        {
            _channel.Dispose();
            throw new IOException(ex is SftpException { StatusCode: StatusCode.Failure } ? FileWords.CouldNotOpen : ex.Message, ex);
        }
    }

    /// <summary>Opens the channel and the file off the UI thread; a failure throws from the task.</summary>
    public static Task<IViewSource> OpenAsync(RemoteFiles files, string path) =>
        Task.Run(() => HeldViewSource.IfSizelessAsync(new RemoteViewSource(files, path)));

    public string Name { get; }

    public long Length { get; private set; }

    /// <summary>Of the file that is open: a log rotated since then has another one at its path.</summary>
    public Task<long> LengthNowAsync(CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            try
            {
                _askAnew = true;
                return Length = _stream.Length;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new IOException(ex.Message, ex);
            }
        },
        cancellationToken);

    /// <summary>Off the caller's thread: SSH.NET sends before it first waits, and a server that takes nothing holds the sender.</summary>
    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        try
        {
            if (_askAnew)
            {
                _askAnew = false;
                _ = _stream.Seek(offset + (1024 * 1024), SeekOrigin.Begin);
            }

            if (_stream.Position != offset)
            {
                _ = _stream.Seek(offset, SeekOrigin.Begin);
                _readsOn = 0;
            }

            // The viewer needs the window around the top row, not the hundred
            // reads SSH.NET fetches past it on every seek (vetting G-12); a copy reads on and on.
            _stream.MaxReadAhead = ++_readsOn > 8 ? 16 : 4;
            return await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Of any kind: the viewer may close the source while this reads.
            _askAnew = true;
            throw new IOException(ex.Message, ex);
        }
    }, cancellationToken);

    /// <summary>
    /// On the same channel, with SSH.NET's own read-ahead: a search reads on and
    /// on. SFTP can open only the path again, and a log rotated since then has
    /// another file there: one shorter than the viewer's is not searched.
    /// </summary>
    public Stream OpenForFind()
    {
        SftpFileStream stream = _channel.OpenRead(_path);
        if (stream.Length < Length)
        {
            stream.Dispose();
            throw new IOException("another file is there now");
        }

        return stream;
    }

    public void Dispose()
    {
        // The channel first: it ends whatever still waits on it, the file's own close too. One that throws
        // on a dying connection still lets the other go (vetting R45-11).
        try
        {
            _channel.Dispose();
        }
        finally
        {
            _stream.Dispose();
        }
    }
}
