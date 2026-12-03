using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

public enum CopyDirection
{
    ToHere,
    ToServer,
}

/// <summary>One entry to copy: from a folder, to another, in one direction.</summary>
public sealed record CopyItem(CopyDirection Direction, string FromFolder, FileEntry Entry, string ToFolder);

public sealed record CopyProgress(string Name, string ToFolder, long Done, long Total, double BytesPerSecond);

public sealed record CopyProblem(string Name, string Reason);

public sealed record CopyReport(int Copied, IReadOnlyList<CopyProblem> Skipped, IReadOnlyList<CopyProblem> Failed, bool Stopped)
{
    /// <summary>What the progress line says when the queue is done (PLAN.md 7.1).</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Copied > 0)
            {
                parts.Add($"{Copied} copied");
            }

            if (Skipped.Count > 0)
            {
                string? reason = Skipped[0].Reason;
                parts.Add(Skipped.All(problem => problem.Reason == reason)
                    ? $"{Skipped.Count} skipped ({reason})"
                    : $"{Skipped.Count} skipped");
            }

            if (Failed.Count > 0)
            {
                parts.Add($"{Failed.Count} failed: {Failed[0].Name}: {Failed[0].Reason}");
            }

            if (Stopped)
            {
                parts.Add("stopped");
            }

            return parts.Count == 0 ? "nothing copied" : string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// One queue per file tab: one file at a time on a copy channel of its own
/// (PLAN.md 7.1). A new file is written as <c>&lt;name&gt;.shh-part</c> and
/// renamed when whole; what exists is skipped and reported.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The plan and the panes call it a copy queue.")]
public sealed class CopyQueue(LocalFiles here, RemoteFiles server) : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<CopyItem> _queue = new();
    private readonly SemaphoreSlim _confirmedSignal = new(0);
    private readonly CopyPace _pace = new();
    private bool _running;
    private volatile bool _stopped;
    private SftpClient? _copy;
    private long _confirmed;
    private DateTime _lastReport;
    private Stopwatch _fileWatch = Stopwatch.StartNew();

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    /// <summary>At most five a second, on the queue's thread.</summary>
    public event Action<CopyProgress>? Progressed;

    /// <summary>Once, when the queue is empty or stopped.</summary>
    public event Action<CopyReport>? Finished;

    public void Add(IReadOnlyList<CopyItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        lock (_gate)
        {
            foreach (CopyItem item in items)
            {
                _queue.Enqueue(item);
            }

            if (_running || _queue.Count == 0)
            {
                return;
            }

            _running = true;
            _stopped = false;
        }

        _ = Task.Run(RunAsync);
    }

    public void Stop() => _stopped = true;

    public void Dispose()
    {
        _stopped = true;
        DropChannel();
        _confirmedSignal.Dispose();
    }

    private async Task RunAsync()
    {
        var state = new RunState();
        using var paceStop = new CancellationTokenSource();
        try
        {
            // One round trip before the first byte: the copy starts at the
            // connection's pace, not at the most.
            await PingAsync().ConfigureAwait(false);
            _ = PaceLoopAsync(paceStop.Token);
            while (true)
            {
                CopyItem? item;
                lock (_gate)
                {
                    if (_stopped || _queue.Count == 0)
                    {
                        item = null;
                    }
                    else
                    {
                        item = _queue.Dequeue();
                    }
                }

                if (item is null)
                {
                    break;
                }

                try
                {
                    await CopyAsync(item, state).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SshException or SshConnectionException or SocketException or
                    ObjectDisposedException or InvalidOperationException or IOException or UnauthorizedAccessException or
                    NotSupportedException)
                {
                    state.Failed.Add(new CopyProblem(item.Entry.Name, OneLine(ex.Message)));
                    DropChannel();
                }
            }
        }
        finally
        {
            paceStop.Cancel();
            DropChannel();
            bool stopped = _stopped;
            var report = new CopyReport(state.Copied, state.Skipped, state.Failed, stopped);
            lock (_gate)
            {
                _running = false;
            }

            Finished?.Invoke(report);
        }
    }

    private async Task CopyAsync(CopyItem item, RunState state)
    {
        if (item.Direction == CopyDirection.ToHere)
        {
            string remotePath = server.Join(item.FromFolder, item.Entry.Name);
            FileEntry entry = item.Entry;
            if (entry.Kind == FileKind.Link)
            {
                if (await IsRemoteLinkToFolderAsync(remotePath).ConfigureAwait(false))
                {
                    state.Skipped.Add(new CopyProblem(entry.Name, "a link to a folder"));
                    return;
                }

                entry = entry with { Kind = FileKind.File };
            }

            await CopyRemoteAsync(remotePath, entry, item.ToFolder, state).ConfigureAwait(false);
            return;
        }

        string localPath = Path.Combine(item.FromFolder, item.Entry.Name);
        FileEntry local = item.Entry;
        if (local.Kind == FileKind.Link)
        {
            FileSystemInfo info = new FileInfo(localPath);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo)
            {
                state.Skipped.Add(new CopyProblem(local.Name, "a link to a folder"));
                return;
            }

            local = local with { Kind = FileKind.File };
        }

        await CopyLocalAsync(localPath, local, item.ToFolder, state).ConfigureAwait(false);
    }

    private async Task CopyRemoteAsync(string remotePath, FileEntry entry, string toFolder, RunState state)
    {
        if (entry.Kind == FileKind.Folder)
        {
            string target = Path.Combine(toFolder, entry.Name);
            if (File.Exists(target))
            {
                state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            Directory.CreateDirectory(target);
            foreach (FileEntry child in await server.ListAsync(remotePath).ConfigureAwait(false))
            {
                if (child.Kind == FileKind.Link)
                {
                    state.Skipped.Add(new CopyProblem(child.Name, "a link"));
                    continue;
                }

                await CopyRemoteAsync(server.Join(remotePath, child.Name), child, target, state).ConfigureAwait(false);
            }

            return;
        }

        if (entry.Kind == FileKind.Other)
        {
            state.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
            return;
        }

        if (FileNames.WindowsProblem(entry.Name) is { } problem)
        {
            state.Skipped.Add(new CopyProblem(entry.Name, problem));
            return;
        }

        string destination = Path.Combine(toFolder, entry.Name);
        if (File.Exists(destination) || Directory.Exists(destination))
        {
            state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        string part = destination + ".shh-part";
        DeleteLocal(part);
        long total = entry.Size;
        long done = 0;
        _fileWatch = Stopwatch.StartNew();
        try
        {
            using (SftpFileStream source = Channel().Open(remotePath, FileMode.Open, FileAccess.Read))
            using (var target = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[32 * 1024];
                int read;
                while (!_stopped && (read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                    done += read;
                    Report(entry.Name, toFolder, done, total);
                    source.MaxReadAhead = Math.Max(2, _pace.Limit / (32 * 1024));
                }
            }
        }
        catch
        {
            DeleteLocal(part);
            throw;
        }

        if (_stopped)
        {
            DeleteLocal(part);
            return;
        }

        File.SetLastWriteTimeUtc(part, entry.Changed);
        if (File.Exists(destination))
        {
            DeleteLocal(part);
            state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        File.Move(part, destination);
        state.Copied++;
    }

    private async Task CopyLocalAsync(string localPath, FileEntry entry, string toFolder, RunState state)
    {
        if (entry.Kind == FileKind.Folder)
        {
            string target = server.Join(toFolder, entry.Name);
            if (await RemoteExistsAsync(target).ConfigureAwait(false))
            {
                if (!await IsRemoteFolderAsync(target).ConfigureAwait(false))
                {
                    state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                    return;
                }
            }
            else
            {
                Channel().CreateDirectory(target);
            }

            foreach (FileEntry child in await here.ListAsync(localPath).ConfigureAwait(false))
            {
                if (child.Kind == FileKind.Link)
                {
                    state.Skipped.Add(new CopyProblem(child.Name, "a link"));
                    continue;
                }

                await CopyLocalAsync(Path.Combine(localPath, child.Name), child, target, state).ConfigureAwait(false);
            }

            return;
        }

        if (FileNames.WindowsProblem(entry.Name) is { } problem)
        {
            state.Skipped.Add(new CopyProblem(entry.Name, problem));
            return;
        }

        string destination = server.Join(toFolder, entry.Name);
        if (await RemoteExistsAsync(destination).ConfigureAwait(false))
        {
            state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        string part = destination + ".shh-part";
        await DeleteRemoteAsync(part).ConfigureAwait(false);
        long total = entry.Size;
        _confirmed = 0;
        _fileWatch = Stopwatch.StartNew();
        using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var paced = new PacedStream(
            source,
            () => _pace.Limit,
            () => Interlocked.Read(ref _confirmed),
            () => _stopped,
            _confirmedSignal);
        var progress = new Progress<UploadFileProgressReport>(report =>
        {
            Interlocked.Exchange(ref _confirmed, (long)report.TotalBytesUploaded);
            _confirmedSignal.Release();
            Report(entry.Name, toFolder, (long)report.TotalBytesUploaded, total);
        });
        try
        {
            await Channel().UploadFileAsync(paced, part, canOverride: false, progress, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await DeleteRemoteAsync(part).ConfigureAwait(false);
            throw;
        }
        if (_stopped)
        {
            await DeleteRemoteAsync(part).ConfigureAwait(false);
            return;
        }

        Channel().SetLastWriteTimeUtc(part, entry.Changed);
        if (await RemoteExistsAsync(destination).ConfigureAwait(false))
        {
            await DeleteRemoteAsync(part).ConfigureAwait(false);
            state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        Channel().RenameFile(part, destination);
        state.Copied++;
    }

    private SftpClient Channel() => _copy ??= server.OpenCopyChannel();

    private async Task PingAsync()
    {
        try
        {
            _pace.Report(await server.PingAsync().ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is SshException or SshConnectionException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // A dead connection ends the copy; the copy itself reports it.
        }
    }

    private async Task PaceLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(100, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await PingAsync().ConfigureAwait(false);
        }
    }

    private void DropChannel()
    {
        SftpClient? copy = _copy;
        _copy = null;
        try
        {
            copy?.Dispose();
        }
        catch (Exception ex) when (ex is SshException or SshConnectionException or ObjectDisposedException or IOException)
        {
            // A dead channel is already gone.
        }
    }

    private async Task<bool> RemoteExistsAsync(string path) =>
        await RemoteEntryAsync(path).ConfigureAwait(false) is not null;

    /// <summary>
    /// The folder's own entry for a name, from the listing: unlike
    /// <see cref="SftpClient.Exists"/> it never resolves a symbolic link in the
    /// last part, so a planted <c>.shh-part</c> link can be deleted as a link.
    /// </summary>
    private async Task<ISftpFile?> RemoteEntryAsync(string path)
    {
        int slash = path.LastIndexOf('/');
        string parent = slash <= 0 ? "/" : path[..slash];
        string name = path[(slash + 1)..];
        await foreach (ISftpFile file in Channel().ListDirectoryAsync(parent, CancellationToken.None).ConfigureAwait(false))
        {
            if (file.Name == name)
            {
                return file;
            }
        }

        return null;
    }

    private async Task<bool> IsRemoteFolderAsync(string path) =>
        await RemoteEntryAsync(path).ConfigureAwait(false) is { IsDirectory: true };

    private async Task<bool> IsRemoteLinkToFolderAsync(string path)
    {
        try
        {
            await foreach (ISftpFile file in Channel().ListDirectoryAsync(path, CancellationToken.None).ConfigureAwait(false))
            {
                _ = file;
                break;
            }

            return true;
        }
        catch (Exception ex) when (ex is SshException or SshConnectionException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task DeleteRemoteAsync(string path)
    {
        ISftpFile? entry = await RemoteEntryAsync(path).ConfigureAwait(false);
        if (entry is null)
        {
            return;
        }

        try
        {
            entry.Delete();
        }
        catch (Exception ex) when (ex is SshException or SshConnectionException or IOException or InvalidOperationException)
        {
            // A part that cannot be deleted is not the copy's failure.
        }
    }

    private static void DeleteLocal(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A part that cannot be deleted is not the copy's failure.
        }
    }

    private void Report(string name, string toFolder, long done, long total)
    {
        DateTime now = DateTime.UtcNow;
        if (done < total && now - _lastReport < TimeSpan.FromMilliseconds(200))
        {
            return;
        }

        _lastReport = now;
        double seconds = _fileWatch.Elapsed.TotalSeconds;
        Progressed?.Invoke(new CopyProgress(name, toFolder, done, total, seconds > 0 ? done / seconds : 0));
    }

    private static string OneLine(string message)
    {
        string line = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length == 0 ? "the copy failed" : line;
    }

    private sealed class RunState
    {
        public int Copied { get; set; }

        public List<CopyProblem> Skipped { get; } = [];

        public List<CopyProblem> Failed { get; } = [];
    }
}
