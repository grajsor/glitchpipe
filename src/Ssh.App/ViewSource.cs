using System.IO;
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
        _stream = Open(path);
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>Opens it off the UI thread; a failure throws from the task.</summary>
    public static Task<IViewSource> OpenAsync(string path) => Task.Run<IViewSource>(() => new LocalViewSource(path));

    public string Name => Path.GetFileName(_path);

    public long Length => _stream.Length;

    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        _stream.Position = offset;
        return _stream.ReadAsync(buffer, cancellationToken).AsTask();
    }

    public Stream OpenForFind() => Open(_path);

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
        catch (Exception ex) when (ex is SshException or InvalidOperationException or IOException)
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

    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            if (_stream.Position != offset)
            {
                _ = _stream.Seek(offset, SeekOrigin.Begin);
            }

            return _stream.ReadAsync(buffer, cancellationToken).AsTask();
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException)
        {
            throw new IOException($"{Name}: {ex.Message}", ex);
        }
    }

    /// <summary>On the same channel, with SSH.NET's own read-ahead: a search reads on and on.</summary>
    public Stream OpenForFind() => _channel.OpenRead(_path);

    public void Dispose()
    {
        // A close that throws on a dying connection still lets the channel go (vetting R45-11).
        try
        {
            _stream.Dispose();
        }
        finally
        {
            _channel.Dispose();
        }
    }
}
