using System.IO;
using System.Runtime.CompilerServices;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// Writing into a server file in place, and the half mark it carries until it is whole or untouched.
public sealed partial class CopyQueue
{
    /// <summary>
    /// Writes into the existing file, which keeps its owner and permissions (PLAN.md 7.1): for a link, a folder that
    /// cannot take a part, an owner that cannot be set or a refused rename. A longer file is cut first, so a server
    /// that refuses that leaves it whole. New bytes go over old ones, so a file written onto itself (a hard link) keeps
    /// its content. A stop or failure after the cut or first byte leaves it incomplete, and the report says so. Only
    /// the file that was seen is written into (<see cref="OpenSeenAsync"/>).
    /// </summary>
    /// <returns><see langword="false"/> when nothing was written: the two are one file, or the copy was stopped before.</returns>
    private async Task<bool> UploadIntoExistingAsync(string localPath, string destination, string? written, SftpFileAttributes there, string toFolder, FileEntry entry, FileWork work, (long Size, DateTime Changed)? before, Batch batch)
    {
        // One file under two names has nothing to copy, and a server that empties opened files would empty it.
        LocalSameFile same = await CheckAcrossSidesAsync(localPath, written, batch).ConfigureAwait(false);
        if (same == LocalSameFile.Same ||
            (same == LocalSameFile.Unknown && await HasSameContentAsync(localPath, destination).ConfigureAwait(false)))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
            return false;
        }

        if (_stopped)
        {
            return false;
        }

        using var source = OpenToSend(localPath);
        using InPlaceFile file = await OpenInPlaceAsync(destination, written, there, batch).ConfigureAwait(false);
        bool cut = file.Target.Kind == ServerTargetKind.Link || there.Size > source.Length;
        if (cut)
        {
            try
            {
                await SetLengthAsync(file.Target, source.Length).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SftpException or IOException)
            {
                // Refused, so the file is as it was.
                file.IsAsItWas();

                throw;
            }
            catch (Exception ex)
            {
                // The connection was lost, so nobody can tell whether the file was cut.
                throw new IncompleteCopyException(ex);
            }
        }

        PacedStream paced = Paced(source);
        try
        {
            await WriteFromAsync(file.Target, paced, 0, ProgressFor(entry.Name, toFolder, entry.Size, work)).ConfigureAwait(false);
            if (_stopped)
            {
                throw new OperationCanceledException("the copy was stopped");
            }
        }
        catch (Exception ex)
        {
            if (cut || paced.BytesRead > 0)
            {
                throw new IncompleteCopyException(ex);
            }

            // Nothing was sent, so the file is as it was.
            file.IsAsItWas();

            if (_stopped)
            {
                return false;
            }

            throw;
        }

        try
        {
            EnsureSourceUnchanged(localPath, before);
        }
        catch (IOException ex)
        {
            throw new IncompleteCopyException(ex, SourceChanged);
        }

        try
        {
            await EnsureLengthAsync(file.Target, there, source.Length).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IncompleteCopyException(ex);
        }

        batch.NoteTime(await StampAndCloseAsync(file.Target, before?.Changed ?? entry.Changed).ConfigureAwait(false));
        _continued.MarkWhole(file.Real);
        return true;
    }

    /// <summary>Sets the time of a file written in place and closes it. Only the close confirms that every byte is there.</summary>
    /// <returns><see langword="false"/> if the time was refused, for example on someone else's file (only its owner may
    /// set it). The bytes are there.</returns>
    private async Task<bool> StampAndCloseAsync(ServerTarget file, DateTime changed)
    {
        try
        {
            bool timeKept = await SetTimeAsync(file, changed).ConfigureAwait(false);
            await file.CloseAsync().ConfigureAwait(false);
            return timeKept;
        }
        catch (Exception ex)
        {
            throw new IncompleteCopyException(ex);
        }
    }

    /// <summary>Compares until the first difference. When the folders do not tell, only equal content can mean one file.</summary>
    private async Task<bool> HasSameContentAsync(string localPath, string serverPath)
    {
        await using var local = OpenToSend(localPath);
        await using SftpFileStream there = await OpenSourceAsync(serverPath).ConfigureAwait(false);
        if (local.Length != there.Length)
        {
            return false;
        }

        byte[] ours = new byte[ReadBlock];
        byte[] theirs = new byte[ReadBlock];
        while (!_stopped)
        {
            there.MaxReadAhead = (int)Math.Clamp(_pace.ComesInTime / ReadBlock / Math.Max(1, Volatile.Read(ref _atOnce)), 1, 100);
            int read = await there.ReadAsync(theirs, CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
            {
                return local.Position == local.Length;
            }

            _pace.Came(read);

            int mine = await local.ReadAtLeastAsync(ours.AsMemory(0, read), read, throwOnEndOfStream: false).ConfigureAwait(false);
            if (!ours.AsSpan(0, mine).SequenceEqual(theirs.AsSpan(0, read)))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// A failure, stop or changed source after the first byte leaves the file half new, half old. It is reported and
    /// remembered as half.
    /// </summary>
    private async Task<bool> CopyServerIntoExistingAsync(CopyItem item, FileEntry entry, string sourcePath, SftpFileAttributes source, string destination, string? written, SftpFileAttributes there, Batch batch)
    {
        using InPlaceFile file = await OpenInPlaceAsync(destination, written, there, batch).ConfigureAwait(false);
        var begun = new StrongBox<bool>();
        try
        {
            await FillServerFileAsync(sourcePath, file.Target, source, entry.Name, item.ToFolder, item.Work, inPlace: true, begun).ConfigureAwait(false);
            if (_stopped)
            {
                throw new OperationCanceledException("the copy was stopped");
            }

            SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
            if (after is null || after.Size != source.Size || after.LastWriteTimeUtc != source.LastWriteTimeUtc)
            {
                throw new ServerCopyChangedException();
            }

            await EnsureLengthAsync(file.Target, there, source.Size).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (begun.Value && !await IsUntouchedAsync(ex, file.Target, there).ConfigureAwait(false))
            {
                throw new IncompleteCopyException(ex, ex is ServerCopyChangedException ? SourceChanged : null);
            }

            file.IsAsItWas();

            throw;
        }

        batch.NoteTime(await StampAndCloseAsync(file.Target, source.LastWriteTimeUtc).ConfigureAwait(false));
        _continued.MarkLike(await RealPathAsync(sourcePath, batch).ConfigureAwait(false), file.Real);
        return true;
    }

    /// <summary>
    /// A server copy was refused at the source or at the first block, of which some may be written. The open file tells
    /// which.
    /// </summary>
    private async Task<bool> IsUntouchedAsync(Exception why, ServerTarget target, SftpFileAttributes there)
    {
        if (why is not (SftpPermissionDeniedException or SftpPathNotFoundException))
        {
            return false;
        }

        try
        {
            return IsSameFile(there, await AttributesOfAsync(target).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            return false;
        }
    }

    /// <summary>Opens the server file that was seen and marks it half, remembering whether it was half already.</summary>
    private async Task<InPlaceFile> OpenInPlaceAsync(string destination, string? written, SftpFileAttributes there, Batch batch)
    {
        string named = written ?? destination;
        string real = await RealPathAsync(named, batch).ConfigureAwait(false);
        ServerTarget target = await OpenSeenAsync(destination, named, written is null ? null : there, real).ConfigureAwait(false);
        try
        {
            bool wasHalf = _continued.IsHalf(real);
            _continued.MarkHalf(real);
            return new InPlaceFile(target, real, wasHalf, _continued);
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    /// <summary>A server file open for writing in place. It counts as half until it is whole or known to be untouched.</summary>
    private sealed class InPlaceFile(ServerTarget target, string real, bool wasHalf, ContinuedUploads continued) : IDisposable
    {
        public ServerTarget Target => target;

        public string Real => real;

        /// <summary>Nothing was written: the mark is as it was before.</summary>
        public void IsAsItWas()
        {
            if (!wasHalf)
            {
                continued.MarkWhole(real);
            }
        }

        public void Dispose() => target.Dispose();
    }
}
