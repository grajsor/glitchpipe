using System.IO;
using System.Runtime.ExceptionServices;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// An upload over a file that is on the server: by a part that takes its place, or written into the file itself.
public sealed partial class CopyQueue
{
    /// <summary>
    /// Replaces the file that is there (V6). The new bytes go to the part file,
    /// which takes the old file's permissions when it is made (and its owner and
    /// group where the server allows), and a posix rename puts it in place in one step, so a
    /// failure or a stop before that leaves the old file whole. The part that a lost connection
    /// left is gone on with (<see cref="ContinueUploadAsync"/>). A link, an owner
    /// the server will not set, or a server without posix rename is written in
    /// place instead, as before.
    /// </summary>
    /// <param name="written">The file itself when <paramref name="found"/> is a link; null when that cannot be followed.</param>
    /// <param name="lookedAt">When <paramref name="found"/> was asked for (<see cref="Environment.TickCount64"/>).</param>
    /// <param name="there">Its attributes as they were seen.</param>
    /// <returns><see langword="false"/> when the copy was stopped before the rename, or skipped as the same file.</returns>
    private async Task<bool> ReplaceExistingAsync(string localPath, string destination, string? written, SftpFileAttributes found, long lookedAt, SftpFileAttributes there, string toFolder, FileEntry entry, FileWork work, (long Size, DateTime Changed)? before, (long Size, DateTime Changed)? expected, SeenThere? seen, Batch batch)
    {
        // What has the part's name goes first: a server may not know "only a new one".
        // Not between the look below and the making of the part, which are to follow each other.
        string part = destination + ".shh-part";
        bool wasCut = false;
        if (!found.IsSymbolicLink)
        {
            // The question can have stood for long: the part gets the owner and permissions the file has now.
            (found, lookedAt) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            wasCut = _continued.TryGet(PlaceName(destination), out _);
            if (!wasCut)
            {
                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            }
        }

        // The destination must be writable at all before anything is sent:
        // opening it without truncating changes nothing, and a refusal (a 444
        // file) is the item's real reason, as before.
        using (await Channel().OpenUploadAsync(destination, FileMode.Open, CancellationToken.None).ConfigureAwait(false))
        {
        }

        if (expected is not null && !_server.IsOpenSsh &&
            await RemoteAttributesAsync(destination).ConfigureAwait(false) is { IsRegularFile: true, Size: 0 } emptied)
        {
            // A server that empties what is opened for writing has just done that: so it is still the one expected.
            expected = (0, emptied.LastWriteTimeUtc);
        }

        if (found.IsSymbolicLink)
        {
            // A link keeps its identity as the path it is: write through it.
            return await UploadIntoExistingAsync(localPath, destination, written, there, toFolder, entry, work, before, batch).ConfigureAwait(false);
        }

        // The empty part decides the path before a byte of the file is sent: a
        // folder that cannot take a new file, or an owner the part cannot be
        // given, means the old file is written into instead (V6's follow-up).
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

            // The permissions once more, after the owner and the bytes: both clear the setuid bits.
            EnsureSourceUnchanged(localPath, before);
            short mode = await ModeNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            if (mode != ModeOf(found))
            {
                // Only what differs from what was read is sent, and the part has had the old file's since then.
                made = await AttributesOfAsync(file).ConfigureAwait(false);
            }

            bool timeKept = await FinishPartAsync(file, made, mode, before?.Changed ?? entry.Changed).ConfigureAwait(false);
            await file.CloseAsync().ConfigureAwait(false);
            // The upload took its time: once more, right before the file there is replaced.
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
                // A server without posix-rename@openssh.com, or one that refuses
                // the rename here: the old file is written in place and keeps its
                // own identity.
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
    /// Runs a copy over a file that is there. Its look whether that file can be written at all has emptied it on a server
    /// that empties what is opened for writing (Erlang's): when the copy then ends early, the file is a half one.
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

            // It may not answer this either.
            using var limit = new CancellationTokenSource(CurrentItem.Value?.Silence is null ? Timeout.InfiniteTimeSpan : StopWait);
            try
            {
                emptied = await Channel().GetAttributesAsync(written, limit.Token).ConfigureAwait(false) is { IsRegularFile: true, Size: 0 };
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                // Nobody can tell: the copy's own reason stands.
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
    /// The file that is to be replaced as it is now, when more than a second has passed since it was looked at, and when
    /// that was. As it was then when it is gone or a link by now, or the server does not say.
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
                // The copy itself finds out what is wrong there.
            }
        }

        return (found, lookedAt);
    }

    /// <summary>
    /// The permissions for a finished part: those the file it replaces has now, as they can have been changed while the
    /// bytes went up. When its owner or group is another one by now, only what both sets allow: what somebody has taken
    /// away stays away, and nobody gets more.
    /// </summary>
    private async Task<short> ModeNowAsync(string destination, SftpFileAttributes found, long lookedAt)
    {
        (SftpFileAttributes now, _) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
        return now.UserId == found.UserId && now.GroupId == found.GroupId
            ? ModeOf(now)
            : short.Parse(Convert.ToString(Bits(ModeOf(now)) & Bits(ModeOf(found)), 8), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The in-place path: writes into the file that is there, so its owner and
    /// permissions stay (PLAN.md 7.1), for a link, a folder that cannot take the
    /// part file, an owner the part cannot be given, or a rename the server
    /// refuses. A longer file is cut to the new length first, so a server that refuses it leaves the old one whole, and
    /// the new bytes go over the old ones: written onto itself under another name (a hard link in another folder) a file
    /// keeps its content. A stop or a failure after the cut or the first byte leaves it incomplete, and the report says so.
    /// Only the file that was seen there is written into (<see cref="OpenSeenAsync"/>).
    /// </summary>
    /// <returns><see langword="false"/> when nothing was written: the two are one file, or the copy was stopped before.</returns>
    private async Task<bool> UploadIntoExistingAsync(string localPath, string destination, string? written, SftpFileAttributes there, string toFolder, FileEntry entry, FileWork work, (long Size, DateTime Changed)? before, Batch batch)
    {
        // One file under two names has nothing to copy, and a server that empties what is opened would empty it.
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
                // Refused: it is what it was.
                if (!wasHalf)
                {
                    _continued.MarkWhole(real);
                }

                throw;
            }
            catch (Exception ex)
            {
                // The connection went: nobody can tell whether it was cut.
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

            // Nothing was sent: it is what it was.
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

    /// <summary>
    /// Sets the time of a file written in place, and closes it: only then has the server said that every byte is there.
    /// </summary>
    /// <returns><see langword="false"/> when the server refused the time, as for someone else's file: only its owner may set it. The bytes are there (review F031).</returns>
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

    /// <summary>
    /// Whether a file here and one on the server hold the same bytes, read from both up to the first difference. Only
    /// then can they be one file when their folders do not tell.
    /// </summary>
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
            int read = await there.ReadAsync(theirs, CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
            {
                return local.Position == local.Length;
            }

            int mine = await local.ReadAtLeastAsync(ours.AsMemory(0, read), read, throwOnEndOfStream: false).ConfigureAwait(false);
            if (!ours.AsSpan(0, mine).SequenceEqual(theirs.AsSpan(0, read)))
            {
                return false;
            }
        }

        return false;
    }
}
