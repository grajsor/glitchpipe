using System.IO;
using System.Runtime.ExceptionServices;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// Replacing a server file by a part: an upload's, or a server copy's.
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
            return await InPlaceAsync().ConfigureAwait(false);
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
                return await InPlaceAsync().ConfigureAwait(false);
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
                    return await InPlaceAsync().ConfigureAwait(false);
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

            if (await PutOverAsync(file, part, made, mode, before?.Changed ?? entry.Changed, destination, expected, seen).ConfigureAwait(false) is not { } timeKept)
            {
                // Without posix-rename@openssh.com, or if the rename is refused, the old file is written in place and
                // keeps its owner and permissions.
                batch.StartsOver();
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                return await InPlaceAsync().ConfigureAwait(false);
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

        Task<bool> InPlaceAsync() =>
            UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch);
    }

    private async Task<bool> CopyServerExistingFileAsync(
        CopyItem item,
        FileEntry entry,
        string sourcePath,
        SftpFileAttributes source,
        string destination,
        string? written,
        SftpFileAttributes found,
        long lookedAt,
        SftpFileAttributes there,
        bool keepOriginalUnknown,
        Batch batch)
    {
        // Whatever has the part's name is deleted first, as for an upload (ReplaceExistingAsync).
        string part = destination + ".shh-part";
        bool byPart = !keepOriginalUnknown && !found.IsSymbolicLink;
        if (byPart)
        {
            (found, lookedAt) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
        }

        // Check that the file can be written before changing it.
        using (await Channel().OpenUploadAsync(destination, FileMode.Open, CancellationToken.None).ConfigureAwait(false))
        {
        }

        ServerTarget? target = null;
        if (byPart)
        {
            try
            {
                target = await CreatePartAsync(part).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                // Written in place, below.
            }
        }

        if (target is null)
        {
            return await InPlaceAsync().ConfigureAwait(false);
        }

        try
        {
            SftpFileAttributes made = await AttributesOfAsync(target).ConfigureAwait(false);
            if (!await AdoptIdentityAsync(target, made, found).ConfigureAwait(false))
            {
                target.Dispose();
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return await InPlaceAsync().ConfigureAwait(false);
            }

            await FillServerFileAsync(sourcePath, target, source, entry.Name, item.ToFolder, item.Work, inPlace: false).ConfigureAwait(false);
            if (_stopped)
            {
                target.Dispose();
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return false;
            }

            SftpFileAttributes filled = await FilledAsync(sourcePath, source, target).ConfigureAwait(false);
            short mode = await ModeNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            if (await PutOverAsync(target, part, filled, mode, source.LastWriteTimeUtc, destination, expected: null, seen: item.Seen).ConfigureAwait(false) is not { } timeKept)
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return await InPlaceAsync().ConfigureAwait(false);
            }

            batch.NoteTime(timeKept);
            await MarkLikeAsync(sourcePath, destination, batch).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            target.Dispose();
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            throw;
        }

        Task<bool> InPlaceAsync() =>
            CopyServerIntoExistingAsync(item, entry, sourcePath, source, destination, written, there, batch);
    }

    /// <summary>Finishes a filled part, looks at the old file once more and puts the part in its place in one step.</summary>
    /// <param name="expected">The old file an edit's save was made from; null for every other copy.</param>
    /// <returns>Whether the time was kept; null when the server refuses the rename: the part is still there and nothing was replaced.</returns>
    private async Task<bool?> PutOverAsync(ServerTarget part, string partPath, SftpFileAttributes now, short mode, DateTime changed, string destination, (long Size, DateTime Changed)? expected, SeenThere? seen)
    {
        bool timeKept = await FinishPartAsync(part, now, mode, changed).ConfigureAwait(false);
        await part.CloseAsync().ConfigureAwait(false);

        // The copy took a while, so check again right before the file is replaced.
        await EnsureAsSeenAsync(seen, remote: true, destination, CancellationToken.None).ConfigureAwait(false);
        if (expected is not null && !IsExpected(expected, await RemoteAttributesAsync(destination).ConfigureAwait(false)))
        {
            throw new IOException(ChangedWhileSaving);
        }

        try
        {
            Channel().RenameFile(partPath, destination, isPosix: true);
        }
        catch (Exception ex) when (ex is SftpPermissionDeniedException or NotSupportedException ||
            (ex is SftpException { StatusCode: StatusCode.OperationUnsupported }))
        {
            return null;
        }

        return timeKept;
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
}
