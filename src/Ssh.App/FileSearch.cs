using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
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

    /// <summary>
    /// ERROR_CANT_ACCESS_FILE: what Windows says of a name of 0 bytes that is no ordinary file, as the Store's stand-ins
    /// for its programs are (python.exe), or a link that WSL made. Nothing in it is missed.
    /// </summary>
    private const int NoContent = unchecked((int)0x80070780);

    private readonly Lock _lock = new();

    /// <summary>The folders to look in, those nearest the top first. It ends when <see cref="_done"/> is as many as were put in.</summary>
    private readonly Channel<(int Depth, int Number, string Path)> _folders =
        Channel.CreateUnboundedPrioritized<(int Depth, int Number, string Path)>();

    private int _put;
    private int _done;
    private List<FoundFile> _new = [];
    private int _found;
    private int _looked;
    private int _unread;

    /// <summary>From here on the line says that the server is waited for.</summary>
    private static readonly TimeSpan Silent = TimeSpan.FromSeconds(5);

    /// <summary>When the server last answered.</summary>
    private long _answeredAt = Environment.TickCount64;

    /// <summary>What was found since the last call, and the counts so far.</summary>
    public (IReadOnlyList<FoundFile> New, SearchCounts Counts) Take()
    {
        var silent = TimeSpan.FromMilliseconds(side is LocalFiles ? 0 : Environment.TickCount64 - Interlocked.Read(ref _answeredAt));
        lock (_lock)
        {
            List<FoundFile> found = _new;
            _new = [];
            return (found, new SearchCounts(_found, _looked, _unread, silent < Silent ? 0 : (int)silent.TotalSeconds));
        }
    }

    private void Answered() => Interlocked.Exchange(ref _answeredAt, Environment.TickCount64);

    /// <summary>
    /// The folders nearest the top first; a link is not followed. Throws when it was
    /// stopped or the connection is gone; what cannot be read is counted.
    /// </summary>
    public async Task RunAsync(CancellationToken stop)
    {
        using ServerReads? server = side is RemoteFiles files ? new ServerReads(files, files.OpenCopyChannel(), withText: text.Length > 0, stop) : null;
        Answered();
        Put(0, top);
        try
        {
            // A folder on a server is four round trips, one after the other, so several are asked for at once. On
            // this PC they go one by one: a disk is slower when it is read in many places.
            await Parallel.ForEachAsync(
                _folders.Reader.ReadAllAsync(stop),
                new ParallelOptions { MaxDegreeOfParallelism = server is null ? 1 : CopyQueue.Lanes, CancellationToken = stop },
                async (folder, token) =>
                {
                    await LookInAsync(server, folder.Path, folder.Depth, token).ConfigureAwait(false);
                    if (Interlocked.Increment(ref _done) == Volatile.Read(ref _put))
                    {
                        _folders.Writer.Complete();
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsFull && !stop.IsCancellationRequested)
        {
            // Enough was found.
        }
    }

    private void Put(int depth, string folder) => _folders.Writer.TryWrite((depth, Interlocked.Increment(ref _put), folder));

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

    /// <summary>Stops everything beside it too: another folder may have a million names to come, another file gigabytes.</summary>
    private void EndWhenFull()
    {
        if (IsFull)
        {
            throw new OperationCanceledException();
        }
    }

    private async Task LookInAsync(ServerReads? server, string folder, int depth, CancellationToken stop)
    {
        var toRead = new List<FileEntry>();
        try
        {
            await foreach (FileEntry entry in ListAsync(server?.Channel, folder, stop).ConfigureAwait(false))
            {
                bool isFolder = entry.Kind == FileKind.Folder;
                bool fits = names.IsEmpty || names.Fits(entry.Name, isFolder);

                // The server's /proc is no place of files: some never end, most of those listed with
                // 0 bytes, and one with all of the memory there can be. On this PC the list says 0 bytes
                // for a new file until the program that writes it closes it: only the file itself knows.
                bool read = fits && text.Length > 0 && entry.Kind == FileKind.File &&
                    (server is null || (entry.Size > 0 && !(folder + "/").StartsWith("/proc/", StringComparison.Ordinal)));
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
                    Put(depth + 1, side.Join(folder, entry.Name));
                }

                EndWhenFull();
            }
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            Answered();
            lock (_lock)
            {
                _unread++;
            }
        }

        if (toRead.Count > 0)
        {
            await ReadAsync(server, folder, toRead, stop).ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<FileEntry> ListAsync(SftpClient? channel, string folder, [EnumeratorCancellation] CancellationToken stop)
    {
        if (channel is not null)
        {
            await foreach (ISftpFile file in RemoteFiles.NamesAsync(channel, folder, stop).ConfigureAwait(false))
            {
                Answered();
                yield return RemoteFiles.Entry(file);
            }

            Answered();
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
    private Task ReadAsync(ServerReads? server, string folder, List<FileEntry> files, CancellationToken stop) => Parallel.ForEachAsync(
        files,
        new ParallelOptions { MaxDegreeOfParallelism = CopyQueue.Lanes, CancellationToken = stop },
        async (entry, token) =>
        {
            bool found = false;
            bool unread = false;
            try
            {
                found = await HasTextAsync(server, folder, entry, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsFailure(ex))
            {
                Answered();
                unread = true;
            }

            Count(folder, entry, found, unread);
            EndWhenFull();
        });

    private async Task<bool> HasTextAsync(ServerReads? server, string folder, FileEntry entry, CancellationToken stop)
    {
        string path = side.Join(folder, entry.Name);
        if (server is not null)
        {
            return await HasTextThereAsync(server, path, entry.Size, stop).ConfigureAwait(false);
        }

        if (FileNames.WindowsProblem(entry.Name) is { } problem)
        {
            // Such a path leads to another file, or to a device.
            throw new IOException(problem);
        }

        FileStream local;
        try
        {
            local = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 0,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException ex) when (entry.Size == 0 && ex.HResult == NoContent)
        {
            return false;
        }

        await using (local.ConfigureAwait(false))
        {
            return await ViewerFind.ContainsAsync(local, local.Length, text, stop).ConfigureAwait(false);
        }
    }

    private async Task<bool> HasTextThereAsync(ServerReads server, string path, long size, CancellationToken stop)
    {
        await server.Files.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            SftpFileStream file = await server.Channel.OpenAsync(path, FileMode.Open, FileAccess.Read, stop).ConfigureAwait(false);
            await using (file.ConfigureAwait(false))
            {
                int reads = 0;
                void BeforeRead()
                {
                    Answered(); // the open, or the read before
                    file.MaxReadAhead = server.ReadsAhead(reads++);
                }

                try
                {
                    bool has = await ViewerFind.ContainsAsync(file, size, text, stop, BeforeRead).ConfigureAwait(false);
                    Answered(); // the last read
                    return has;
                }
                catch (SshOperationTimeoutException)
                {
                    // It ends the search; the file's close, which nobody answers either, would hold that up as long again.
                    server.Channel.OperationTimeout = TimeSpan.FromSeconds(1);
                    throw;
                }
            }
        }
        finally
        {
            _ = server.Files.Release();
        }
    }

    private void Count(string folder, FileEntry entry, bool found, bool unread)
    {
        lock (_lock)
        {
            if (_found >= Most)
            {
                return; // from another folder, before it heard of the end
            }

            if (entry.Kind != FileKind.Folder)
            {
                _looked++;
            }

            if (unread)
            {
                _unread++;
            }

            if (found)
            {
                _found++;
                _new.Add(new FoundFile(side is LocalFiles, folder, entry));
            }
        }
    }

    private bool IsFailure(Exception ex) => ex is not OperationCanceledException && !gone(ex);

    /// <summary>The search's own channel, and what its folders and files side by side on it have to share.</summary>
    private sealed class ServerReads : IDisposable
    {
        /// <summary>What SSH.NET asks for in one read.</summary>
        private const int Block = 32 * 1024;

        /// <summary>How much may be on the way, as for a copy: the terminal is on the same connection, and its answers wait behind it.</summary>
        private readonly CopyPace _pace = new();

        private readonly CancellationTokenSource _ended;

        public ServerReads(RemoteFiles server, SftpClient channel, bool withText, CancellationToken stop)
        {
            Channel = channel;

            // A server answers one after the other: with slow folders the last of six waits for the five before it too,
            // so a minute without an answer does not say yet that none comes.
            channel.OperationTimeout = TimeSpan.FromMinutes(3);
            _ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (withText)
            {
                _pace.Start(server.PingAsync, _ended.Token);
            }
        }

        public SftpClient Channel { get; }

        /// <summary>The files that are read at once, whatever folders they are in.</summary>
        public SemaphoreSlim Files { get; } = new(CopyQueue.Lanes);

        /// <summary>
        /// How many blocks of a file to ask for ahead, its share of what may be on the way; few at first, as a find can
        /// be at its start.
        /// </summary>
        public int ReadsAhead(int readsBefore)
        {
            int share = _pace.Limit / Block / Math.Max(1, CopyQueue.Lanes - Files.CurrentCount);
            return Math.Clamp(share, 1, readsBefore < 8 ? 4 : int.MaxValue);
        }

        public void Dispose()
        {
            _ended.Cancel();
            _ended.Dispose();
            Files.Dispose();
            try
            {
                Channel.Dispose();
            }
            catch (Exception ex) when (ex is SshException or ObjectDisposedException or IOException)
            {
                // The connection is already gone.
            }
        }
    }
}

/// <summary>A name that fits, and the folder it is in, on this PC or the server.</summary>
internal sealed record FoundFile(bool Local, string Folder, FileEntry Entry);

/// <summary>
/// How far a search has got; <c>Unread</c> is folders, and with a text files too. <c>SecondsSilent</c> is how long the server
/// has not answered, 0 while that is no news.
/// </summary>
internal readonly record struct SearchCounts(int Found, int Looked, int Unread, int SecondsSilent = 0);
