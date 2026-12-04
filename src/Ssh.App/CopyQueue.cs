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
/// <param name="ToName">The name to give it there; null keeps the entry's name (typed copies).</param>
/// <param name="Overwrite">Replace what is there instead of skipping it (typed copies).</param>
public sealed record CopyItem(CopyDirection Direction, string FromFolder, FileEntry Entry, string ToFolder,
    string? ToName = null, bool Overwrite = false);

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
/// renamed when whole; what exists is skipped and reported. F5 and typed copies
/// join the same queue; <see cref="Add"/>'s task is done when its own items are.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The plan and the panes call it a copy queue.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The queue lives as long as the tab; CloseAsync stops the copy and releases the channel.")]
public sealed class CopyQueue(LocalFiles here, RemoteFiles server)
{
    private readonly object _gate = new();
    private readonly Queue<Batch> _queue = new();
    private readonly SemaphoreSlim _confirmedSignal = new(0);
    private readonly CopyPace _pace = new();
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _running;
    private volatile bool _stopped;
    private SftpClient? _copy;
    private long _confirmed;
    private DateTime _lastReport;
    private Stopwatch _fileWatch = Stopwatch.StartNew();
    private SynchronizationContext? _caller;
    private RunTotals _totals = new();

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

    /// <summary>At most five a second, on the caller's thread when there is one.</summary>
    public event Action<CopyProgress>? Progressed;

    /// <summary>Once, when the queue is empty: every batch since it was last empty.</summary>
    public event Action<CopyReport>? Finished;

    /// <summary>Joins the queue; the task is done when these items are.</summary>
    public Task<CopyReport> Add(IReadOnlyList<CopyItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var batch = new Batch(items);
        lock (_gate)
        {
            _queue.Enqueue(batch);
            if (_running)
            {
                return batch.Done.Task;
            }

            _running = true;
            _stopped = false;
            _caller = SynchronizationContext.Current;
            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _ = Task.Run(RunAsync);
        return batch.Done.Task;
    }

    /// <summary>Every waiting batch ends with <c>Stopped</c>; the queue is emptied.</summary>
    public void Stop()
    {
        List<Batch> waiting;
        lock (_gate)
        {
            _stopped = true;
            waiting = [.. _queue];
            _queue.Clear();
        }

        foreach (Batch batch in waiting)
        {
            batch.Stopped = true;
            Complete(batch);
        }
    }

    /// <summary>Stops, waits for the clean-up (at most 5 s), and closes the channel.</summary>
    public async Task CloseAsync()
    {
        Stop();
        if (IsRunning)
        {
            try
            {
                await _idle.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The copy did not end in 5 s; closing the channel below ends it.
            }
        }

        DropChannel();
    }

    private async Task RunAsync()
    {
        using var paceStop = new CancellationTokenSource();
        try
        {
            // One round trip before the first byte: the copy starts at the
            // connection's pace, not at the most.
            await PingAsync().ConfigureAwait(false);
            _ = PaceLoopAsync(paceStop.Token);
            while (true)
            {
                Batch? batch;
                lock (_gate)
                {
                    if (_queue.Count == 0)
                    {
                        batch = null;
                    }
                    else
                    {
                        if (_stopped)
                        {
                            // These were added after Stop: they run.
                            _stopped = false;
                        }

                        batch = _queue.Dequeue();
                    }
                }

                if (batch is null)
                {
                    break;
                }

                if (!await RunBatchAsync(batch).ConfigureAwait(false))
                {
                    // The connection itself is gone: nothing more can be copied.
                    Stop();
                    break;
                }
            }
        }
        finally
        {
            paceStop.Cancel();
            DropChannel();
            bool again;
            CopyReport report;
            lock (_gate)
            {
                again = _queue.Count > 0;
                report = _totals.ToReport();
                if (!again)
                {
                    _totals = new RunTotals();
                    _running = false;
                }
            }

            if (again)
            {
                // A batch was added while the clean-up ran: it runs now, on the fresh channel.
                _ = Task.Run(RunAsync);
            }
            else
            {
                _idle.TrySetResult();
                if (_caller is { } caller)
                {
                    // After every progress post, so the summary is the last word.
                    caller.Post(_ => Finished?.Invoke(report), null);
                }
                else
                {
                    Finished?.Invoke(report);
                }
            }
        }
    }

    private async Task<bool> RunBatchAsync(Batch batch)
    {
        foreach (CopyItem item in batch.Items)
        {
            if (_stopped)
            {
                batch.Stopped = true;
                break;
            }

            if (!await CopyEntryAsync(item, batch).ConfigureAwait(false))
            {
                Complete(batch);
                return false;
            }
        }

        if (_stopped)
        {
            batch.Stopped = true;
        }

        Complete(batch);
        return true;
    }

    private void Complete(Batch batch)
    {
        CopyReport report = batch.Report();
        lock (_gate)
        {
            _totals.Add(report);
        }

        batch.Done.TrySetResult(report);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Every exception is one file's failure; the rest of its folder goes on (PLAN.md 7.1).")]
    private async Task<bool> CopyEntryAsync(CopyItem item, Batch batch)
    {
        try
        {
            if (item.Direction == CopyDirection.ToHere)
            {
                await CopyToHereAsync(item, batch).ConfigureAwait(false);
            }
            else
            {
                await CopyToServerAsync(item, batch).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex)
        {
            batch.Failed.Add(new CopyProblem(item.Entry.Name, OneLine(ex.Message)));
            DropChannel();
            return !IsGone(ex);
        }
    }

    private async Task CopyToHereAsync(CopyItem item, Batch batch)
    {
        string remotePath = server.Join(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            if (await ResolveRemoteLinkAsync(remotePath, entry, batch).ConfigureAwait(false) is not { } resolved)
            {
                return;
            }

            entry = resolved.Entry;
            remotePath = resolved.Path;
        }

        await CopyRemoteAsync(remotePath, entry, item.ToFolder, item.ToName, item.Overwrite, batch).ConfigureAwait(false);
    }

    private async Task CopyToServerAsync(CopyItem item, Batch batch)
    {
        string localPath = Path.Combine(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            FileSystemInfo info = new FileInfo(localPath);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "a link to a folder"));
                return;
            }

            if (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            {
                entry = entry with { Kind = FileKind.File, Size = target.Length, Changed = target.LastWriteTimeUtc };
                localPath = target.FullName;
            }
            else
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
                return;
            }
        }

        await CopyLocalAsync(localPath, entry, item.ToFolder, item.ToName, item.Overwrite, batch).ConfigureAwait(false);
    }

    /// <summary>
    /// A selected link: its target's kind, size and time. A link to a folder, or
    /// to anything that is not a regular file, is skipped instead of followed.
    /// </summary>
    private async Task<(FileEntry Entry, string Path)?> ResolveRemoteLinkAsync(string remotePath, FileEntry link, Batch batch)
    {
        string target;
        try
        {
            target = await server.ResolveAsync(remotePath, string.Empty).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            batch.Skipped.Add(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        SftpFileAttributes attributes;
        try
        {
            attributes = await Channel().GetAttributesAsync(target, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            batch.Skipped.Add(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        if (attributes.IsDirectory)
        {
            batch.Skipped.Add(new CopyProblem(link.Name, "a link to a folder"));
            return null;
        }

        if (!attributes.IsRegularFile)
        {
            batch.Skipped.Add(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        return (link with
        {
            Kind = FileKind.File,
            Size = (long)attributes.Size,
            Changed = attributes.LastWriteTimeUtc,
        }, target);
    }

    private async Task CopyRemoteAsync(string remotePath, FileEntry entry, string toFolder, string? toName, bool overwrite, Batch batch)
    {
        if (entry.Kind == FileKind.Folder)
        {
            string name = toName ?? entry.Name;

            // A folder's name is checked before it is joined to a path here: a
            // server name such as "..\..\x" or "C:\x" must not leave the target.
            if (FileNames.WindowsProblem(name) is { } folderProblem)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, folderProblem));
                return;
            }

            if (_stopped)
            {
                return;
            }

            string target = Path.Combine(toFolder, name);
            if (File.Exists(target))
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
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
                    batch.Skipped.Add(new CopyProblem(child.Name, "a link"));
                    continue;
                }

                if (!await CopyEntryAsync(new CopyItem(CopyDirection.ToHere, remotePath, child, target, null, overwrite), batch).ConfigureAwait(false))
                {
                    return;
                }
            }

            return;
        }

        if (entry.Kind == FileKind.Other)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
            return;
        }

        string fileName = toName ?? entry.Name;
        if (FileNames.WindowsProblem(fileName) is { } problem)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, problem));
            return;
        }

        if (_stopped)
        {
            return;
        }

        string destination = Path.Combine(toFolder, fileName);
        if (Directory.Exists(destination))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        if (batch.Written.Contains(destination))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        if (File.Exists(destination) && !overwrite)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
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

        try
        {
            File.SetLastWriteTimeUtc(part, entry.Changed);
            if (Directory.Exists(destination) || (!overwrite && File.Exists(destination)))
            {
                DeleteLocal(part);
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            File.Move(part, destination, overwrite);
            batch.Written.Add(destination);
            batch.Copied++;
        }
        catch
        {
            DeleteLocal(part);
            throw;
        }
    }

    private async Task CopyLocalAsync(string localPath, FileEntry entry, string toFolder, string? toName, bool overwrite, Batch batch)
    {
        if (entry.Kind == FileKind.Folder)
        {
            if (_stopped)
            {
                return;
            }

            string name = toName ?? entry.Name;
            string target = server.Join(toFolder, name);
            SftpFileAttributes? existing = await RemoteAttributesAsync(target).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!existing.IsDirectory)
                {
                    batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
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
                    batch.Skipped.Add(new CopyProblem(child.Name, "a link"));
                    continue;
                }

                if (!await CopyEntryAsync(new CopyItem(CopyDirection.ToServer, localPath, child, target, null, overwrite), batch).ConfigureAwait(false))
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

        string fileName = toName ?? entry.Name;
        string destination = server.Join(toFolder, fileName);
        if (batch.Written.Contains(destination))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        SftpFileAttributes? found = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        if (found is not null)
        {
            if (found.IsDirectory || !overwrite)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            await UploadIntoExistingAsync(localPath, destination, entry, batch).ConfigureAwait(false);
            batch.Written.Add(destination);
            return;
        }

        string part = destination + ".shh-part";
        await DeleteRemoteFileAsync(part).ConfigureAwait(false);
        IProgress<UploadFileProgressReport> progress = ProgressFor(entry.Name, toFolder, entry.Size);
        try
        {
            await UploadAsync(localPath, part, canOverride: false, progress).ConfigureAwait(false);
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

        try
        {
            Channel().SetLastWriteTimeUtc(part, entry.Changed);
            if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is not null)
            {
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            Channel().RenameFile(part, destination);
            batch.Written.Add(destination);
            batch.Copied++;
        }
        catch
        {
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Writes into the file that is there, so its owner and permissions stay
    /// (PLAN.md 7.1). A stop or a failure leaves it incomplete, and the report
    /// says so.
    /// </summary>
    private async Task UploadIntoExistingAsync(string localPath, string destination, FileEntry entry, Batch batch)
    {
        IProgress<UploadFileProgressReport> progress = ProgressFor(entry.Name, string.Empty, entry.Size);
        try
        {
            await UploadAsync(localPath, destination, canOverride: true, progress).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Interlocked.Read(ref _confirmed) > 0)
            {
                throw new IncompleteCopyException(ex);
            }

            throw;
        }

        if (_stopped)
        {
            throw new IncompleteCopyException(new OperationCanceledException("the copy was stopped"));
        }

        Channel().SetLastWriteTimeUtc(destination, entry.Changed);
        batch.Copied++;
    }

    private async Task UploadAsync(string localPath, string destination, bool canOverride, IProgress<UploadFileProgressReport> progress)
    {
        using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var paced = new PacedStream(
            source,
            () => _pace.Limit,
            () => Interlocked.Read(ref _confirmed),
            () => _stopped,
            _confirmedSignal);
        await Channel().UploadFileAsync(paced, destination, canOverride, progress, CancellationToken.None).ConfigureAwait(false);
    }

    private ConfirmingProgress ProgressFor(string name, string toFolder, long total)
    {
        _confirmed = 0;
        _fileWatch = Stopwatch.StartNew();
        return new ConfirmingProgress(report =>
        {
            long uploaded = (long)report.TotalBytesUploaded;
            long previous = Interlocked.Read(ref _confirmed);
            if (uploaded <= previous)
            {
                return;
            }

            Interlocked.Exchange(ref _confirmed, uploaded);
            _confirmedSignal.Release();
            Report(name, toFolder, uploaded, total);
        });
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
    private bool IsGone(Exception ex)
    {
        if (ex is IncompleteCopyException { InnerException: { } inner })
        {
            ex = inner;
        }

        return ex is SshConnectionException or ObjectDisposedException || !server.IsConnected;
    }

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

    private sealed class IncompleteCopyException(Exception inner)
        : Exception("incomplete on the server", inner);

    private sealed class Batch(IReadOnlyList<CopyItem> items)
    {
        public IReadOnlyList<CopyItem> Items { get; } = items;

        public TaskCompletionSource<CopyReport> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Copied { get; set; }

        public bool Stopped { get; set; }

        public List<CopyProblem> Skipped { get; } = [];

        public List<CopyProblem> Failed { get; } = [];

        public HashSet<string> Written { get; } = new(StringComparer.OrdinalIgnoreCase);

        public CopyReport Report() => new(Copied, Skipped, Failed, Stopped);
    }

    private sealed class RunTotals
    {
        public int Copied { get; set; }

        public bool Stopped { get; set; }

        public List<CopyProblem> Skipped { get; } = [];

        public List<CopyProblem> Failed { get; } = [];

        public void Add(CopyReport report)
        {
            Copied += report.Copied;
            Stopped |= report.Stopped;
            Skipped.AddRange(report.Skipped);
            Failed.AddRange(report.Failed);
        }

        public CopyReport ToReport() => new(Copied, Skipped, Failed, Stopped);
    }
}
