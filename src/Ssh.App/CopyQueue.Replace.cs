using System.IO;
using System.Runtime.ExceptionServices;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// Uploading over a server file, by a part that replaces it or by writing into it.
public sealed partial class CopyQueue
{
    /// <summary>
    /// The new bytes go to a part, which gets the old permissions when made (and owner and group where allowed). A
    /// posix rename then replaces the file in one step, so a failure or stop before that leaves it whole. A part from a
    /// lost connection is continued (<see cref="ContinueUploadAsync"/>). Links, owners the server will not set and
    /// servers without posix rename are written in place.
    /// </summary>
    /// <param name="written">The file itself when <paramref name="found"/> is a link; null when that cannot be followed.</param>
    /// <param name="lookedAt">When <paramref name="found"/> was asked for (<see cref="Environment.TickCount64"/>).</param>
    /// <param name="there">Its attributes as they were seen.</param>
    /// <returns><see langword="false"/> when the copy was stopped before the rename, or skipped as the same file.</returns>
    private async Task<bool> ReplaceExistingAsync(string localPath, string destination, string? written, SftpFileAttributes found, long lookedAt, SftpFileAttributes there, string toFolder, FileEntry entry, FileWork work, (long Size, DateTime Changed)? before, (long Size, DateTime Changed)? expected, SeenThere? seen, Batch batch)
    {
        // Whatever has the part's name is deleted first, as a server may not support "create only if new". Nothing may
        // come between the look below and making the part.
        string part = destination + ".shh-part";
        bool wasCut = false;
        if (!found.IsSymbolicLink)
        {
            // The question may have been open long, so use the file's owner and permissions as they are now.
            (found, lookedAt) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            wasCut = _continued.TryGet(PlaceName(destination), out _);
            if (!wasCut)
            {
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            }
        }

        // Check that the file can be written before sending: opening it without truncating changes nothing, and a
        // refusal (a 444 file) is the real reason.
        using (await Channel().OpenUploadAsync(destination, FileMode.Open, CancellationToken.None).ConfigureAwait(false))
        {
        }

        if (expected is not null && !_server.IsOpenSsh &&
            await RemoteAttributesAsync(destination).ConfigureAwait(false) is { IsRegularFile: true, Size: 0 } emptied)
        {
            // A server that empties a file opened for writing has just done that, so this is still the expected file.
            expected = (0, emptied.LastWriteTimeUtc);
        }

        if (found.IsSymbolicLink)
        {
            // Write through a link, so it stays a link.
            return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
        }

        // The empty part decides before any byte is sent: if the folder refuses it or the owner cannot be set, the old
        // file is written into.
        ServerTarget file;
        SftpFileAttributes? made = null;
        long madeAt = Environment.TickCount64;
        if (wasCut && await ContinueUploadAsync(localPath, destination, before, found, toFolder, entry, work).ConfigureAwait(false) is { } continued)
        {
            (file, made) = continued;
        }
        else
        {
            if (wasCut)
            {
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            }

            try
            {
                file = await CreatePartAsync(part).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
            }
        }

        try
        {
            if (made is null)
            {
                made = await AttributesOfAsync(file).ConfigureAwait(false);
                if (!await AdoptIdentityAsync(file, made, found).ConfigureAwait(false))
                {
                    file.Dispose();
                    await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                    return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
                }

                using var source = OpenToSend(localPath);
                CutUpload? upload = UploadOf(source, before, made, madeAt, found.UserId, replaces: true);
                await WritePartAsync(file, source, destination, upload, ProgressFor(entry.Name, toFolder, entry.Size, work)).ConfigureAwait(false);
            }

            if (_stopped)
            {
                file.Dispose();
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                return false;
            }

            // Set the permissions again: a new owner and new bytes both clear the setuid bits.
            EnsureSourceUnchanged(localPath, before);
            short mode = await ModeNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            if (mode != ModeOf(found))
            {
                // Only what differs from what was read is sent, and the part has had the old file's permissions since
                // then.
                made = await AttributesOfAsync(file).ConfigureAwait(false);
            }

            bool timeKept = await FinishPartAsync(file, made, mode, before?.Changed ?? entry.Changed).ConfigureAwait(false);
            await file.CloseAsync().ConfigureAwait(false);
            // The upload took a while, so check again right before the file is replaced.
            await EnsureAsSeenAsync(seen, remote: true, destination, CancellationToken.None).ConfigureAwait(false);
            if (expected is not null && !IsExpected(expected, await RemoteAttributesAsync(destination).ConfigureAwait(false)))
            {
                throw new IOException(ChangedWhileSaving);
            }

            try
            {
                Channel().RenameFile(part, destination, isPosix: true);
            }
            catch (Exception ex) when (ex is SftpPermissionDeniedException or NotSupportedException ||
                (ex is SftpException { StatusCode: StatusCode.OperationUnsupported }))
            {
                // Without posix-rename@openssh.com, or if the rename is refused, the old file is written in place and
                // keeps its owner and permissions.
                batch.StartsOver();
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
            }

            batch.NoteTime(timeKept);
            await MarkWholeAsync(destination, batch).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            await DropPartAsync(ex, file, destination).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// On a server that empties files opened for writing (Erlang's), the writability check has already emptied the
    /// file, so a copy that ends early leaves it half.
    /// </summary>
    private async Task<bool> TellIfEmptiedAsync(Func<Task<bool>> replace, string? written, SftpFileAttributes there, Batch batch)
    {
        Exception? why = null;
        try
        {
            if (await replace().ConfigureAwait(false))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is not IncompleteCopyException)
        {
            LeaveIfSilent(ex);
            why = ex;
        }

        if ((why is not null || _stopped) && written is not null && there.Size > 0)
        {
            bool emptied = false;

            // The server may not answer this either.
            using var limit = new CancellationTokenSource(CurrentItem.Value?.Silence is null ? Timeout.InfiniteTimeSpan : StopWait);
            try
            {
                emptied = await Channel().GetAttributesAsync(written, limit.Token).ConfigureAwait(false) is { IsRegularFile: true, Size: 0 };
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                // Nobody can tell, so the copy's own reason stands.
                LeaveIfSilent(limit.IsCancellationRequested ? new TimeoutException() : ex);
            }

            if (emptied)
            {
                _continued.MarkHalf(await RealPathAsync(written, batch).ConfigureAwait(false));
                throw new IncompleteCopyException(why ?? new OperationCanceledException("the copy was stopped"));
            }
        }

        if (why is not null)
        {
            ExceptionDispatchInfo.Capture(why).Throw();
        }

        return false;
    }

    /// <summary>
    /// The file to be replaced and when it was looked at, asked for again after a second. The old answer is kept if the
    /// file is now gone or a link, or the server does not say.
    /// </summary>
    private async Task<(SftpFileAttributes File, long LookedAt)> OldFileNowAsync(string destination, SftpFileAttributes found, long lookedAt)
    {
        long now = Environment.TickCount64;
        if (now - lookedAt > 1000)
        {
            try
            {
                if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is { IsRegularFile: true } file)
                {
                    return (file, now);
                }
            }
            catch (SftpException)
            {
                // The copy itself will find out what is wrong there.
            }
        }

        return (found, lookedAt);
    }

    /// <summary>
    /// The replaced file's current permissions, as they may have changed during the upload. If its owner or group
    /// changed, only what both sets allow, so nobody gets more.
    /// </summary>
    private async Task<short> ModeNowAsync(string destination, SftpFileAttributes found, long lookedAt)
    {
        (SftpFileAttributes now, _) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
        return now.UserId == found.UserId && now.GroupId == found.GroupId
            ? ModeOf(now)
            : short.Parse(Convert.ToString(Bits(ModeOf(now)) & Bits(ModeOf(found)), 8), System.Globalization.CultureInfo.InvariantCulture);
    }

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
        string named = written ?? destination;
        string real = await RealPathAsync(named, batch).ConfigureAwait(false);
        using ServerTarget file = await OpenSeenAsync(destination, named, written is null ? null : there, real).ConfigureAwait(false);
        bool wasHalf = _continued.IsHalf(real);
        _continued.MarkHalf(real);
        bool cut = file.Kind == ServerTargetKind.Link || there.Size > source.Length;
        if (cut)
        {
            try
            {
                await SetLengthAsync(file, source.Length).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SftpException or IOException)
            {
                // Refused, so the file is as it was.
                if (!wasHalf)
                {
                    _continued.MarkWhole(real);
                }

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
            await WriteFromAsync(file, paced, 0, ProgressFor(entry.Name, toFolder, entry.Size, work)).ConfigureAwait(false);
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
            if (!wasHalf)
            {
                _continued.MarkWhole(real);
            }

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
            await EnsureLengthAsync(file, there, source.Length).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IncompleteCopyException(ex);
        }

        batch.NoteTime(await StampAndCloseAsync(file, before?.Changed ?? entry.Changed).ConfigureAwait(false));
        _continued.MarkWhole(real);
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
}
