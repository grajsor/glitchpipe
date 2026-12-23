using System.IO;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>
/// One search for files in a folder, on this PC or the server (PLAN.md 7.1).
/// It runs off the UI thread, which fetches what was found with <see cref="Take"/>.
/// </summary>
internal sealed class FileSearch(
    IFileSide side,
    string top,
    NameFilter names,
    string text,
    bool inside,
    Func<Exception, bool> gone)
{
    /// <summary>It stops after this many.</summary>
    public const int Most = 10_000;

    private readonly Lock _lock = new();
    private List<FoundFile> _new = [];
    private int _found;
    private int _looked;
    private int _unread;

    /// <summary>What was found since the last call, and the counts so far.</summary>
    public (IReadOnlyList<FoundFile> New, SearchCounts Counts) Take()
    {
        lock (_lock)
        {
            List<FoundFile> found = _new;
            _new = [];
            return (found, new SearchCounts(_found, _looked, _unread));
        }
    }

    /// <summary>
    /// The folders nearest the top first; a link is not followed. Throws when it was
    /// stopped or the connection is gone; what cannot be read is counted.
    /// </summary>
    public async Task RunAsync(CancellationToken stop)
    {
        SftpClient? channel = null;
        try
        {
            channel = (side as RemoteFiles)?.OpenCopyChannel();
            var folders = new Queue<string>([top]);
            while (!IsFull && folders.TryDequeue(out string? folder))
            {
                stop.ThrowIfCancellationRequested();
                await LookInAsync(channel, folder, folders, stop).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                channel?.Dispose();
            }
            catch (Exception ex) when (ex is SshException or ObjectDisposedException or IOException)
            {
                // The connection is already gone.
            }
        }
    }

    private bool IsFull
    {
        get
        {
            lock (_lock)
            {
                return _found >= Most;
            }
        }
    }

    private async Task LookInAsync(SftpClient? channel, string folder, Queue<string> folders, CancellationToken stop)
    {
        var toRead = new List<FileEntry>();
        try
        {
            await foreach (FileEntry entry in ListAsync(channel, folder, stop).ConfigureAwait(false))
            {
                bool isFolder = entry.Kind == FileKind.Folder;
                bool fits = names.IsEmpty || names.Fits(entry.Name, isFolder);

                // The server's /proc is no place of files: some never end, most of those listed with
                // 0 bytes, and one with all of the memory there can be.
                bool read = fits && text.Length > 0 && entry is { Kind: FileKind.File, Size: > 0 } &&
                    !(channel is not null && (folder + "/").StartsWith("/proc/", StringComparison.Ordinal));
                if (read && !entry.OnlyInCloud)
                {
                    toRead.Add(entry);
                }
                else
                {
                    Count(folder, entry, found: fits && text.Length == 0, unread: read);
                }

                if (isFolder && inside)
                {
                    folders.Enqueue(side.Join(folder, entry.Name));
                }

                if (IsFull)
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            lock (_lock)
            {
                _unread++;
            }
        }

        if (toRead.Count > 0)
        {
            await ReadAsync(channel, folder, toRead, stop).ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<FileEntry> ListAsync(SftpClient? channel, string folder, [EnumeratorCancellation] CancellationToken stop)
    {
        if (channel is not null)
        {
            await foreach (ISftpFile file in channel.ListDirectoryAsync(folder, stop).ConfigureAwait(false))
            {
                if (file.Name is not ("." or ".."))
                {
                    yield return RemoteFiles.Entry(file);
                }
            }

            yield break;
        }

        if (folder[^1] is '.' or ' ')
        {
            // Windows drops the last dot or blank: this would list another folder, maybe the one it is in.
            throw new IOException("Windows cannot open it");
        }

        foreach (FileEntry entry in LocalFiles.Enumerate(folder))
        {
            stop.ThrowIfCancellationRequested();
            yield return entry;
        }
    }

    /// <summary>Several files side by side: on a server each is a few round trips.</summary>
    private async Task ReadAsync(SftpClient? channel, string folder, List<FileEntry> files, CancellationToken stop)
    {
        // Also when the list is full: another file may still have gigabytes to go.
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            await Parallel.ForEachAsync(
                files,
                new ParallelOptions { MaxDegreeOfParallelism = CopyQueue.Lanes, CancellationToken = end.Token },
                async (entry, token) =>
                {
                    bool found = false;
                    bool unread = false;
                    try
                    {
                        found = await HasTextAsync(channel, folder, entry, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsFailure(ex))
                    {
                        unread = true;
                    }

                    Count(folder, entry, found, unread);
                    if (IsFull)
                    {
                        await end.CancelAsync().ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsFull && !stop.IsCancellationRequested)
        {
            // Enough was found.
        }
    }

    private async Task<bool> HasTextAsync(SftpClient? channel, string folder, FileEntry entry, CancellationToken stop)
    {
        string path = side.Join(folder, entry.Name);
        if (channel is not null)
        {
            SftpFileStream remote = await channel.OpenAsync(path, FileMode.Open, FileAccess.Read, stop).ConfigureAwait(false);
            await using (remote.ConfigureAwait(false))
            {
                return await ViewerFind.ContainsAsync(remote, entry.Size, text, stop).ConfigureAwait(false);
            }
        }

        if (FileNames.WindowsProblem(entry.Name) is { } problem)
        {
            // Such a path leads to another file, or to a device.
            throw new IOException(problem);
        }

        var local = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 0,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (local.ConfigureAwait(false))
        {
            return await ViewerFind.ContainsAsync(local, local.Length, text, stop).ConfigureAwait(false);
        }
    }

    private void Count(string folder, FileEntry entry, bool found, bool unread)
    {
        lock (_lock)
        {
            if (entry.Kind != FileKind.Folder)
            {
                _looked++;
            }

            if (unread)
            {
                _unread++;
            }

            if (found && _found < Most)
            {
                _found++;
                _new.Add(new FoundFile(side is LocalFiles, folder, entry));
            }
        }
    }

    private bool IsFailure(Exception ex) => ex is not OperationCanceledException && !gone(ex);
}

/// <summary>A name that fits, and the folder it is in, on this PC or the server.</summary>
internal sealed record FoundFile(bool Local, string Folder, FileEntry Entry);

/// <summary>How far a search has got; <c>Unread</c> is folders, and with a text files too.</summary>
internal readonly record struct SearchCounts(int Found, int Looked, int Unread);
