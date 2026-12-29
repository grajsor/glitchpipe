using System.Diagnostics;
using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// Progress: pacing what is sent, the progress line, and counting a batch's files ahead of the copy.
public sealed partial class CopyQueue
{
    /// <summary>The listing stops at this many files, and then the line shows no total (PLAN.md 7.1).</summary>
    private const int ListingCap = 200_000;

    /// <summary>A byte of this item moved: a failure now is a cut transfer, and its channel goes.</summary>
    private static void MarkMoved()
    {
        CurrentItem.Value?.Moved = true;
    }

    private static void MarkMovedIf(PacedStream paced)
    {
        if (paced.WasRead)
        {
            MarkMoved();
        }
    }

    /// <summary>How many blocks to ask for at once. Small files side by side share the allowance (<see cref="HasRoomFor"/>).</summary>
    private int ReadsAhead()
    {
        int beside = Math.Max(1, Volatile.Read(ref _atOnce));
        int inTime = (int)Math.Min(CopyPace.Most, _pace.ComesInTime) / ReadBlock;
        return Math.Max(beside > 1 || inTime < 2 ? 1 : 2, Math.Min(inTime, _pace.Limit / ReadBlock) / beside);
    }

    /// <param name="offset">Where in the file the first byte goes: what is before it counts as confirmed.</param>
    private PacedStream Paced(Stream source, long offset = 0, bool counts = false)
    {
        if (InLane.Value)
        {
            return new(source, () => _pace.Limit, () => 0, () => _stopped, _confirmedSignal) { Share = _beside.Begin(offset) };
        }

        Interlocked.Exchange(ref _confirmed, offset);
        return new(source, () => _pace.Limit, () => Interlocked.Read(ref _confirmed) - offset, () => _stopped, _confirmedSignal) { Counts = counts };
    }

    private ConfirmingProgress ProgressFor(string name, string toFolder, long total, FileWork work, string? route = null)
    {
        // Each file has its own clock, so it is not timed from its neighbour's start.
        var fileWatch = Stopwatch.StartNew();
        if (InLane.Value)
        {
            // A small file beside others: its confirmed bytes count for all of them (WriteFromAsync).
            return new ConfirmingProgress(uploaded => Report(name, toFolder, uploaded, total, work, fileWatch, route));
        }

        _confirmed = 0;
        long there = -1;
        return new ConfirmingProgress(uploaded =>
        {
            long previous = Interlocked.Read(ref _confirmed);
            if (there < 0)
            {
                there = previous; // where the upload resumes (Paced)
                _batch?.AddThere(there);
            }

            if (uploaded <= previous)
            {
                return;
            }

            Interlocked.Exchange(ref _confirmed, uploaded);
            _confirmedSignal.Release();
            Report(name, toFolder, uploaded, total, work, fileWatch, route, there: there);
        });
    }

    /// <summary>Reports in order on the upload's own thread, not the thread pool. A continued upload counts its bytes itself.</summary>
    private sealed class ConfirmingProgress(Action<long> report) : IProgress<UploadFileProgressReport>
    {
        public void Report(UploadFileProgressReport value) => Report((long)value.TotalBytesUploaded);

        public void Report(long uploaded) => report(uploaded);
    }

    /// <summary>Each confirmation also makes room for the files beside it.</summary>
    private sealed class SharedProgress(SharedPace.Share share, IProgress<UploadFileProgressReport> own) : IProgress<UploadFileProgressReport>
    {
        public void Report(UploadFileProgressReport value)
        {
            share.Confirm((long)value.TotalBytesUploaded);
            own.Report(value);
        }
    }

    /// <param name="there">Bytes an earlier copy brought: they are done, but do not count in the speed.</param>
    private void Report(string name, string toFolder, long done, long total, FileWork work, Stopwatch fileWatch, string? route = null, string? waits = null, long there = 0)
    {
        Moved();
        if (done > 0)
        {
            Interlocked.Exchange(ref _byteAt, Environment.TickCount64);
        }

        DateTime now = DateTime.UtcNow;
        bool last = total > 0 && done == total;

        // The file's own clock must pass too: a lane's first read, read ahead of the wire, can arrive after 10 ms and
        // look many times faster than the link. A delete has no total and a new clock, so only the shared gate applies.
        bool delete = work == FileWork.Delete;
        if (!last && (now - _lastReport < ReportInterval || (!delete && fileWatch.Elapsed < ReportInterval)))
        {
            return;
        }

        _lastReport = now;
        double seconds = fileWatch.Elapsed.TotalSeconds;
        Batch? batch = _batch;
        int fileNumber = Math.Max(1, batch?.FileNumber ?? 1);
        int? fileCount = null;
        long? batchTotal = null;
        if (batch?.Counted is { } counted && counted.Count > 0)
        {
            fileCount = counted.Count;
            batchTotal = counted.Total;
        }

        long batchDone = (batch?.DoneBefore ?? 0) + done;
        double batchSeconds = batch?.BatchWatch.Elapsed.TotalSeconds ?? 0;
        var progress = new CopyProgress(
            name,
            toFolder,
            done,
            total,
            seconds > 0 ? (done - there) / seconds : 0,
            work,
            fileNumber,
            fileCount,
            batchDone,
            batchTotal,
            batchSeconds > 0 ? Math.Max(0, batchDone - (batch?.There ?? 0)) / batchSeconds : 0,
            route,
            batch?.ForEdit == true,
            waits,
            batch?.WentOn == true);
        if (_caller is { } caller)
        {
            caller.Post(_ => Progressed?.Invoke(progress), null);
        }
        else
        {
            Progressed?.Invoke(progress);
        }
    }

    /// <summary>How far a listing has got: files only, with sizes as the copy counts them.</summary>
    private sealed class Counted
    {
        public int Files;
        public long Bytes;
    }

    /// <summary>
    /// Counts the batch's files and bytes beside its copy (PLAN.md 7.1). A folder that cannot be listed is left out,
    /// and at <see cref="ListingCap"/> files it gives up, so the line shows no total.
    /// </summary>
    private async Task ListBatchAsync(Batch batch, CancellationToken stop)
    {
        var counted = new Counted();
        SftpClient? listing = null;
        try
        {
            // For a folder that is tried again, only what did not come counts.
            var items = new Stack<CopyItem>(batch.Items);
            while (items.TryPop(out CopyItem? item))
            {
                stop.ThrowIfCancellationRequested();
                if (item.Work == FileWork.Delete)
                {
                    continue;
                }

                if (item.Entry.Kind != FileKind.Folder)
                {
                    counted.Files++;
                    counted.Bytes += item.Entry.Size;
                }
                else if (item.Last?.Inside is { } inside)
                {
                    foreach (CopyItem child in inside)
                    {
                        items.Push(child);
                    }
                }
                else
                {
                    switch (item.Direction)
                    {
                        case CopyDirection.ToHere:
                        case CopyDirection.OnServer:
                            listing ??= ListingChannel();
                            await CountRemoteAsync(listing, _server.Join(item.FromFolder, item.Entry.Name), batch.Filter, counted, stop).ConfigureAwait(false);
                            break;
                        case CopyDirection.ToServer:
                        case CopyDirection.OnThisPc:
                            await CountLocalAsync(Path.Combine(item.FromFolder, item.Entry.Name), item.Seen is not null, batch.Filter, counted, stop).ConfigureAwait(false);
                            break;
                        default:
                            throw new NotSupportedException("unknown copy direction");
                    }
                }

                if (counted.Files >= ListingCap)
                {
                    return;
                }
            }

            batch.SetCount(counted.Files, counted.Bytes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException or ObjectDisposedException
            or NotSupportedException or InvalidOperationException or System.Net.Sockets.SocketException or TimeoutException or ArgumentException)
        {
            // A failed listing is not the copy's error, and the line just shows no total. Nothing may escape: this task
            // is not awaited, and an unobserved exception is written as a crash report.
        }
        finally
        {
            RemoteFiles.LetGo(listing);
        }
    }

    private SftpClient ListingChannel()
    {
        // The copy's own channel is opened first: the server may allow only one more, and the count can be done
        // without.
        _ = OpenChannel();
        SftpClient listing = _server.OpenCopyChannel();
        listing.BufferSize = ReadBlock;
        return listing;
    }

    private async Task CountLocalAsync(string path, bool synchronise, FileFilter filter, Counted counted, CancellationToken stop)
    {
        IReadOnlyList<FileEntry> entries;
        try
        {
            entries = await here.ListAsync(path, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (FileEntry entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            if (counted.Files >= ListingCap)
            {
                return;
            }

            if (entry.Kind == FileKind.Folder && filter.Takes(entry.Name, folder: true))
            {
                await CountLocalAsync(Path.Combine(path, entry.Name), synchronise, filter, counted, stop).ConfigureAwait(false);
            }
            else if ((synchronise ? entry.AsItIs : entry).Kind == FileKind.File && filter.Takes(entry.Name, folder: false))
            {
                // The copy skips a link inside a copied folder, so it is not counted.
                counted.Files++;
                counted.Bytes += entry.Size;
            }
        }
    }

    private async Task CountRemoteAsync(SftpClient listing, string path, FileFilter filter, Counted counted, CancellationToken stop)
    {
        var children = new List<ISftpFile>();
        try
        {
            await foreach (ISftpFile child in listing.ListDirectoryAsync(path, stop).ConfigureAwait(false))
            {
                if (child.Name is not ("." or ".."))
                {
                    children.Add(child);
                }
            }
        }
        catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (ISftpFile child in children)
        {
            stop.ThrowIfCancellationRequested();
            if (counted.Files >= ListingCap)
            {
                return;
            }

            if (child.IsSymbolicLink)
            {
                // The copy skips links, so they are not counted (and never followed).
            }
            else if (child.IsDirectory && filter.Takes(child.Name, folder: true))
            {
                await CountRemoteAsync(listing, _server.Join(path, child.Name), filter, counted, stop).ConfigureAwait(false);
            }
            else if (child.IsRegularFile && filter.Takes(child.Name, folder: false))
            {
                counted.Files++;
                counted.Bytes += child.Length;
            }
        }
    }
}
