using System.IO;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>
/// The counted folders of the folder a pane shows, by name (PLAN.md 7.1). They
/// are counted one at a time, off the UI thread; everything here is called on
/// that thread, and so are the callbacks.
/// </summary>
internal sealed class FolderSizes
{
    /// <summary>How often a running count shows what it has found.</summary>
    private const int ShownEvery = 250;

    /// <summary>What was counted; for the running one, what was found so far.</summary>
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    private readonly List<Request> _waiting = [];

    /// <summary>The one being counted; stopped, it is here until its walk has really ended.</summary>
    private Request? _running;

    /// <summary>This name's size has changed, or is gone.</summary>
    public Action<string>? Changed { get; set; }

    /// <summary>A folder is counted but for some it could not read: <c>src: 2 folders could not be read</c>.</summary>
    public Action<string>? Warned { get; set; }

    /// <summary>A folder could not be counted, and why.</summary>
    public Action<string>? Failed { get; set; }

    /// <summary>The names that are counted now or wait for it.</summary>
    public IReadOnlyList<string> Unfinished =>
        [.. _waiting.Append(_running).OfType<Request>().Where(request => !request.Stop.IsCancellationRequested).Select(request => request.Name)];

    /// <summary>Every name with a size, or with one on its way.</summary>
    public IReadOnlyList<string> Names => [.. _sizes.Keys.Union(Unfinished, StringComparer.Ordinal)];

    /// <summary>What was counted of this name so far; null when nothing was.</summary>
    public long? SizeOf(string name) => _sizes.TryGetValue(name, out long size) ? size : null;

    /// <summary>Counts this folder, from the start when it was counted before.</summary>
    public void Count(IFileSide side, string folder, string name)
    {
        Drop(name);
        _waiting.Add(new Request(side, side.Join(folder, name), name));
        if (_running is null)
        {
            _ = RunAsync();
        }
    }

    /// <summary>Stops this name's count and forgets its size.</summary>
    public void Drop(string name)
    {
        _waiting.RemoveAll(request => request.Name == name);
        if (_running is { } running && running.Name == name)
        {
            // Not Cancel: the walk would go on, and close its channel, on this thread.
            _ = running.Stop.CancelAsync();
        }

        if (_sizes.Remove(name))
        {
            Changed?.Invoke(name);
        }
    }

    /// <summary>Stops every count that is not done; whole sizes stay.</summary>
    public void Stop()
    {
        foreach (string name in Unfinished)
        {
            Drop(name);
        }
    }

    /// <summary>Another folder is shown.</summary>
    public void Clear()
    {
        Stop();
        _sizes.Clear();
    }

    private async Task RunAsync()
    {
        while (_waiting.Count > 0)
        {
            Request request = _waiting[0];
            _waiting.RemoveAt(0);
            _running = request;
            CancellationToken stop = request.Stop.Token;
            void Show(long size)
            {
                if (!stop.IsCancellationRequested)
                {
                    _sizes[request.Name] = size;
                    Changed?.Invoke(request.Name);
                }
            }

            // Made here, so its reports come back on this thread.
            var progress = new Progress<long>(Show);
            try
            {
                (long size, int unread) = await Task.Run(() => WalkAsync(request, progress, stop), stop).ConfigureAwait(true);
                Show(size);
                if (unread > 0 && !stop.IsCancellationRequested)
                {
                    Warned?.Invoke($"{request.Name}: {unread} {(unread == 1 ? "folder" : "folders")} could not be read");
                }
            }
            catch (Exception ex)
            {
                // Nobody awaits this task: nothing may escape it.
                if (!stop.IsCancellationRequested)
                {
                    Drop(request.Name);
                    Failed?.Invoke($"{request.Name}: {Reason(request.Side, ex)}");
                }
            }
        }

        _running = null;
    }

    /// <summary>
    /// Adds up the files at every depth. A link is not followed, here or on the
    /// server; a folder that cannot be read is left out and counted.
    /// </summary>
    private static async Task<(long Size, int Unread)> WalkAsync(Request request, IProgress<long> progress, CancellationToken stop)
    {
        var counting = new Lock();
        long size = 0;
        int unread = 0;
        long shown = Environment.TickCount64;
        void Add(long bytes)
        {
            // The sizes are the server's own: the sum stops at the largest number (FileEntry.TotalSize).
            bytes = Math.Max(bytes, 0);
            lock (counting)
            {
                size = bytes > long.MaxValue - size ? long.MaxValue : size + bytes;
                if (Environment.TickCount64 - shown >= ShownEvery)
                {
                    shown = Environment.TickCount64;
                    progress.Report(size); // in the lock: a smaller one must not come after it
                }
            }
        }

        // The one found last is read first: level by level, a whole level of the tree would wait here at once.
        var folders = new Stack<string>();
        using var waiting = new SemaphoreSlim(0); // as many as there are folders, and one more when all are read
        int unfinished = 0;
        void Put(string folder)
        {
            lock (counting)
            {
                folders.Push(folder);
                unfinished++;
            }

            waiting.Release();
        }

        async IAsyncEnumerable<string> FoldersAsync([EnumeratorCancellation] CancellationToken token)
        {
            while (true)
            {
                await waiting.WaitAsync(token).ConfigureAwait(false);
                string? folder;
                lock (counting)
                {
                    if (!folders.TryPop(out folder))
                    {
                        yield break;
                    }
                }

                yield return folder;
            }
        }

        SftpClient? channel = null;
        async Task ReadAsync(string folder, CancellationToken token)
        {
            try
            {
                if (channel is not null)
                {
                    await foreach (ISftpFile child in RemoteFiles.NamesAsync(channel, folder, token).ConfigureAwait(false))
                    {
                        if (child.IsSymbolicLink)
                        {
                            continue;
                        }

                        if (child.IsDirectory)
                        {
                            Put(request.Side.Join(folder, child.Name));
                        }
                        else if (child.IsRegularFile)
                        {
                            Add(child.Length);
                        }
                    }

                    return;
                }

                if (request.Side is LocalFiles && folder[^1] is '.' or ' ')
                {
                    // Windows drops the last dot or blank: this would list another folder, maybe the one it is in.
                    Interlocked.Increment(ref unread);
                    return;
                }

                foreach (FileEntry entry in await request.Side.ListAsync(folder, token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Kind == FileKind.Folder)
                    {
                        Put(request.Side.Join(folder, entry.Name));
                    }
                    else if (entry.Kind == FileKind.File)
                    {
                        Add(entry.Size);
                    }
                }
            }
            catch (Exception ex) when (request.Side is RemoteFiles server
                ? ex is SftpException or IOException && server.HasConnection // too many names is an IOException
                : ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref unread);
            }
        }

        try
        {
            channel = (request.Side as RemoteFiles)?.OpenCopyChannel();
            if (channel is not null)
            {
                channel.OperationTimeout = TimeSpan.FromMinutes(3); // the last of six waits for the five before it too, as in a search
            }

            Put(request.Path);

            // Several at once on a server, one by one on this PC, as a search does (FileSearch.RunAsync). It is over when
            // none of them runs any more, also when one has thrown: only then is the channel let go.
            await Parallel.ForEachAsync(
                FoldersAsync(stop),
                new ParallelOptions { MaxDegreeOfParallelism = channel is null ? 1 : CopyQueue.Lanes, CancellationToken = stop },
                async (folder, token) =>
                {
                    await ReadAsync(folder, token).ConfigureAwait(false);
                    lock (counting)
                    {
                        if (--unfinished == 0)
                        {
                            waiting.Release();
                        }
                    }
                }).ConfigureAwait(false);
            return (size, unread);
        }
        finally
        {
            RemoteFiles.LetGo(channel);
        }
    }

    private static string Reason(IFileSide side, Exception ex)
    {
        if (side is RemoteFiles { HasConnection: false } || ex is SshConnectionException or ObjectDisposedException)
        {
            return "connection lost";
        }

        string line = FileWords.Reason(ex.Message);
        return line.Length == 0 ? "could not be counted" : line;
    }

    private sealed record Request(IFileSide Side, string Path, string Name)
    {
        public CancellationTokenSource Stop { get; } = new();
    }
}
