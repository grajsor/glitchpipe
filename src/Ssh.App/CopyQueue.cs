using System.Diagnostics;
using System.IO;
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
    private SynchronizationContext? _caller;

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
            _caller = SynchronizationContext.Current;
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

                if (!await CopyEntryAsync(item, state).ConfigureAwait(false))
                {
                    break;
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

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Every exception is one file's failure; the rest of its folder goes on (PLAN.md 7.1).")]
    private async Task<bool> CopyEntryAsync(CopyItem item, RunState state)
    {
        try
        {
            if (item.Direction == CopyDirection.ToHere)
            {
                await CopyToHereAsync(item, state).ConfigureAwait(false);
            }
            else
            {
                await CopyToServerAsync(item, state).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex)
        {
            state.Failed.Add(new CopyProblem(item.Entry.Name, OneLine(ex.Message)));
            DropChannel();
            return !IsGone(ex);
        }
    }

    private async Task CopyToHereAsync(CopyItem item, RunState state)
    {
        string remotePath = server.Join(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            if (await ResolveRemoteLinkAsync(remotePath, entry, state).ConfigureAwait(false) is not { } resolved)
            {
                return;
            }

            entry = resolved.Entry;
            remotePath = resolved.Path;
        }

        await CopyRemoteAsync(remotePath, entry, item.ToFolder, state).ConfigureAwait(false);
    }

    private async Task CopyToServerAsync(CopyItem item, RunState state)
    {
        string localPath = Path.Combine(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            FileSystemInfo info = new FileInfo(localPath);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo)
            {
                state.Skipped.Add(new CopyProblem(entry.Name, "a link to a folder"));
                return;
            }

            if (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            {
                entry = entry with { Kind = FileKind.File, Size = target.Length, Changed = target.LastWriteTimeUtc };
                localPath = target.FullName;
            }
            else
            {
                state.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
                return;
            }
        }

        await CopyLocalAsync(localPath, entry, item.ToFolder, state).ConfigureAwait(false);
    }

    /// <summary>
    /// A selected link: its target's kind, size and time. A link to a folder, or
    /// to anything that is not a regular file, is skipped instead of followed.
    /// </summary>
    private async Task<(FileEntry Entry, string Path)?> ResolveRemoteLinkAsync(string remotePath, FileEntry link, RunState state)
    {
        string target;
        try
        {
            target = await server.ResolveAsync(remotePath, string.Empty).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            state.Skipped.Add(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        SftpFileAttributes attributes;
        try
        {
            attributes = await Channel().GetAttributesAsync(target, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            state.Skipped.Add(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        if (attributes.IsDirectory)
        {
            state.Skipped.Add(new CopyProblem(link.Name, "a link to a folder"));
            return null;
        }

        if (!attributes.IsRegularFile)
        {
            state.Skipped.Add(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        return (link with
        {
            Kind = FileKind.File,
            Size = (long)attributes.Size,
            Changed = attributes.LastWriteTimeUtc,
        }, target);
    }

    private async Task CopyRemoteAsync(string remotePath, FileEntry entry, string toFolder, RunState state)
    {
        if (entry.Kind == FileKind.Folder)
        {
            // A folder's name is checked before it is joined to a path here: a
            // server name such as "..\..\x" or "C:\x" must not leave the target.
            if (FileNames.WindowsProblem(entry.Name) is { } folderProblem)
            {
                state.Skipped.Add(new CopyProblem(entry.Name, folderProblem));
                return;
            }

            if (_stopped)
            {
                return;
            }

            string target = Path.Combine(toFolder, entry.Name);
            if (File.Exists(target))
            {
                state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            Directory.CreateDirectory(target);
            foreach (FileEntry child in await server.ListAsync(remotePath).ConfigureAwait(false))
            {
                if (_stopped)
                {
                    return;
                }

                if (child.Kind == FileKind.Link)
                {
                    state.Skipped.Add(new CopyProblem(child.Name, "a link"));
                    continue;
                }

                if (!await CopyEntryAsync(new CopyItem(CopyDirection.ToHere, remotePath, child, target), state).ConfigureAwait(false))
                {
                    return;
                }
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

        if (_stopped)
        {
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
        if (File.Exists(destination) || Directory.Exists(destination))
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
            if (_stopped)
            {
                return;
            }

            string target = server.Join(toFolder, entry.Name);
            SftpFileAttributes? existing = await RemoteAttributesAsync(target).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!existing.IsDirectory)
                {
                    state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                    return;
                }
            }
            else
            {
                if (_stopped)
                {
                    return;
                }

                Channel().CreateDirectory(target);
            }

            foreach (FileEntry child in await here.ListAsync(localPath).ConfigureAwait(false))
            {
                if (_stopped)
                {
                    return;
                }

                if (child.Kind == FileKind.Link)
                {
                    state.Skipped.Add(new CopyProblem(child.Name, "a link"));
                    continue;
                }

                if (!await CopyEntryAsync(new CopyItem(CopyDirection.ToServer, localPath, child, target), state).ConfigureAwait(false))
                {
                    return;
                }
            }

            return;
        }

        if (_stopped)
        {
            return;
        }

        string destination = server.Join(toFolder, entry.Name);
        if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is not null)
        {
            state.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        string part = destination + ".shh-part";
        await DeleteRemoteFileAsync(part).ConfigureAwait(false);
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
        var progress = new ConfirmingProgress(report =>
        {
            long uploaded = (long)report.TotalBytesUploaded;
            long previous = Interlocked.Read(ref _confirmed);
            if (uploaded <= previous)
            {
                return;
            }

            Interlocked.Exchange(ref _confirmed, uploaded);
            _confirmedSignal.Release();
            Report(entry.Name, toFolder, uploaded, total);
        });
        try
        {
            await Channel().UploadFileAsync(paced, part, canOverride: false, progress, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            throw;
        }
        if (_stopped)
        {
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            return;
        }

        Channel().SetLastWriteTimeUtc(part, entry.Changed);
        if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is not null)
        {
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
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

    /// <summary>
    /// One name's attributes, or null when it is not there. It asks for the one
    /// name: listing the whole folder for every file was round 1's cost.
    /// </summary>
    private async Task<SftpFileAttributes?> RemoteAttributesAsync(string path)
    {
        try
        {
            return await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Removes a part as the path it is: a planted link goes, its target stays.</summary>
    private async Task DeleteRemoteFileAsync(string path)
    {
        try
        {
            await Channel().DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            // Nothing to remove.
        }
    }

    /// <summary>The connection itself is gone: nothing more can be copied on it.</summary>
    private bool IsGone(Exception ex) =>
        ex is SshConnectionException or ObjectDisposedException || !server.IsConnected;

    /// <summary>Reports on the upload's own thread, in order, not on the thread pool.</summary>
    private sealed class ConfirmingProgress(Action<UploadFileProgressReport> report) : IProgress<UploadFileProgressReport>
    {
        public void Report(UploadFileProgressReport value) => report(value);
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
        var progress = new CopyProgress(name, toFolder, done, total, seconds > 0 ? done / seconds : 0);
        if (_caller is { } caller)
        {
            caller.Post(_ => Progressed?.Invoke(progress), null);
        }
        else
        {
            Progressed?.Invoke(progress);
        }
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
