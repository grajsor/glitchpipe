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

    long Length { get; }

    Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>
    /// A second stream of the file, for one search: <see cref="ReadAsync"/> does
    /// one read at a time, and scrolling must not wait for a search. May wait
    /// for the server; the caller disposes it, before this source.
    /// </summary>
    Stream OpenForFind();
}

/// <summary>A file on this PC; a network share is read as Windows reads it (PLAN.md 7.1).</summary>
public sealed class LocalViewSource : IViewSource
{
    private readonly FileStream _stream;
    private readonly string _path;

    private LocalViewSource(string path)
    {
        _path = path;
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, Shared);
    }

    /// <summary>Opens it off the UI thread; a failure throws from the task.</summary>
    public static Task<IViewSource> OpenAsync(string path) => Task.Run<IViewSource>(() => new LocalViewSource(path));

    public string Name => Path.GetFileName(_path);

    public long Length => _stream.Length;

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
            // The viewer needs the window around the top row, not the hundred
            // reads SSH.NET fetches past it on every seek (vetting G-12).
            _stream.MaxReadAhead = 4;
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or InvalidOperationException or IOException)
        {
            _channel.Dispose();
            throw new IOException($"could not read {Name}: {(ex is SftpException { StatusCode: StatusCode.Failure } ? FileWords.CouldNotOpen : ex.Message)}", ex);
        }
    }

    /// <summary>Opens the channel and the file off the UI thread; a failure throws from the task.</summary>
    public static Task<IViewSource> OpenAsync(RemoteFiles files, string path) =>
        Task.Run<IViewSource>(() => new RemoteViewSource(files, path));

    public string Name { get; }

    public long Length { get; }

    /// <summary>Off the caller's thread: SSH.NET sends before it first waits, and a server that takes nothing holds the sender.</summary>
    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        try
        {
            if (_stream.Position != offset)
            {
                _ = _stream.Seek(offset, SeekOrigin.Begin);
            }

            return await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Of any kind: the viewer may close the source while this reads.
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
            throw new IOException($"{Name}: another file is there now");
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
