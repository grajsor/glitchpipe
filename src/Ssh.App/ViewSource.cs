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

    /// <summary>The length as of the open or the last time it was asked.</summary>
    long Length { get; }

    /// <summary>The length now: a log grows, and one rotated in place shrinks.</summary>
    Task<long> LengthNowAsync(CancellationToken cancellationToken);

    Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>A second stream, so scrolling need not wait for a search. May wait for the server. Dispose it before this source.</summary>
    Stream OpenForFind();
}

/// <summary>
/// Holds a file whose size is given as 0 (all of <c>/proc</c>): each read makes it anew, so parts would not fit
/// together.
/// </summary>
internal sealed class HeldViewSource : IViewSource
{
    private const int Most = 16 * 1024 * 1024;

    /// <summary>A file that never ends, such as a kernel log, shows what came in this time.</summary>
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

    /// <summary>Returns the source itself if it has a size or is empty. Never waits for the window's thread.</summary>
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
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, Shared, bufferSize: 0); // no buffer, as the file may be written anew
        Length = _stream.Length;
    }

    /// <summary>Opens it off the UI thread; a failure throws from the task.</summary>
    public static Task<IViewSource> OpenAsync(string path) =>
        Task.Run(() => HeldViewSource.IfSizelessAsync(new LocalViewSource(path)));

    public string Name => Path.GetFileName(_path);

    /// <summary>Stored: the stream would ask Windows on every UI-thread read.</summary>
    public long Length { get; private set; }

    public Task<long> LengthNowAsync(CancellationToken cancellationToken) => Task.Run(() => Length = _stream.Length, cancellationToken);

    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        _stream.Position = offset;
        return _stream.ReadAsync(buffer, cancellationToken).AsTask();
    }

    /// <summary>The open file, not its path: a rotated log has another file there.</summary>
    public Stream OpenForFind()
    {
        SafeFileHandle same = ReOpenFile(_stream.SafeFileHandle, GenericRead, Shared, 0);
        if (!same.IsInvalid)
        {
            return new FileStream(same, FileAccess.Read);
        }

        // Some file systems cannot do that. Then open what is at the path.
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
    /// SSH.NET keeps its read-ahead, even an end or a refusal, until a read elsewhere. Set to ask anew, as the file may
    /// have changed.
    /// </summary>
    private bool _askAnew;
    private int _readsOn;
    private readonly CopyPace _pace = new();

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

    /// <summary>Of the open file, not what is at its path now.</summary>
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

    /// <summary>Off the caller's thread: SSH.NET sends before first awaiting, and a stuck server blocks the sender.</summary>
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

            // SSH.NET would fetch a hundred reads ahead on every seek; only a copy reads that far.
            // On a slow line even sixteen take too long.
            _stream.MaxReadAhead = ++_readsOn > 8 ? (int)Math.Clamp(_pace.ComesInTime / MeasuredReads.Block, 4, 16) : 4;
            int read = await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _pace.Came(read);
            return read;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Of any kind: the viewer may close the source while this reads.
            _askAnew = true;
            throw new IOException(ex.Message, ex);
        }
    }, cancellationToken);

    /// <summary>
    /// Same channel, read as far ahead as the line's speed allows. SFTP can only reopen the path, so a file now shorter than ours (rotated) is
    /// not searched.
    /// </summary>
    public Stream OpenForFind()
    {
        SftpFileStream stream = _channel.OpenRead(_path);
        if (stream.Length < Length)
        {
            stream.Dispose();
            throw new IOException("another file is there now");
        }

        return MeasuredReads.Alone(stream);
    }

    public void Dispose()
    {
        // Channel first: it ends anything waiting on it. A throw from one still disposes the other.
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
