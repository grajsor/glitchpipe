using System.IO;

namespace Ssh.App;

/// <summary>A file the viewer reads in pieces (PLAN.md 7.1).</summary>
public interface IViewSource : IDisposable
{
    string Name { get; }

    long Length { get; }

    Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);
}

/// <summary>A file on this PC; a network share is read as Windows reads it (PLAN.md 7.1).</summary>
public sealed class LocalViewSource(string path) : IViewSource
{
    private readonly FileStream _stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public string Name => Path.GetFileName(path);

    public long Length => _stream.Length;

    public Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        _stream.Position = offset;
        return _stream.ReadAsync(buffer, cancellationToken).AsTask();
    }

    public void Dispose() => _stream.Dispose();
}
