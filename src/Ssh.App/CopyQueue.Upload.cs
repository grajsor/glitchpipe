using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// PC-to-server copies: claiming the place, a new file's part, and resuming a cut one. An existing file is handled in
// CopyQueue.Replace.cs.
public sealed partial class CopyQueue
{
    private async Task CopyToServerAsync(CopyItem item, Batch batch, FileWork work, bool ask, CancellationToken askToken)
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

        await CopyLocalAsync(localPath, entry, item.ToFolder, item.ToName, item.Overwrite, work, ask, batch, item.Expected, item.ExpectedFolder, item.Permissions, item.Seen, item.InNewFolder, askToken).ConfigureAwait(false);
    }

    private async Task CopyLocalAsync(string localPath, FileEntry entry, string toFolder, string? toName, bool overwrite, FileWork work, bool ask, Batch batch, (long Size, DateTime Changed)? expected, string? expectedFolder, string? permissions, SeenThere? seen, bool inNewFolder, CancellationToken askToken)
    {
        if (entry.Kind == FileKind.Folder)
        {
            if (_stopped)
            {
                return;
            }

            string name = toName ?? entry.Name;
            string target = _server.Join(toFolder, name);
            SftpFileAttributes? existing = inNewFolder ? null : await AskForFolderAsync(batch, () => RemoteAttributesAsync(target)).ConfigureAwait(false);
            if (existing is null)
            {
                if (_stopped)
                {
                    return;
                }

                NoteMade();
                try
                {
                    bool sent = false;
                    existing = await AskForFolderAsync(batch, async () =>
                    {
                        // The second time, the first may have made it after all.
                        if (sent && await RemoteAttributesAsync(target).ConfigureAwait(false) is { } made)
                        {
                            return made;
                        }

                        sent = true;
                        await Channel().CreateDirectoryAsync(target, CancellationToken.None).ConfigureAwait(false);
                        return null;
                    }).ConfigureAwait(false);
                }
                catch (SftpException ex) when (inNewFolder && ex.StatusCode == StatusCode.Failure)
                {
                    // Someone else was quicker, or two names are one there, so treat it as an existing file.
                    existing = await AskForFolderAsync(batch, () => RemoteAttributesAsync(target)).ConfigureAwait(false);
                    if (existing is null)
                    {
                        throw;
                    }
                }
            }

            if (existing is { IsDirectory: false })
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            // Synchronise looks at every place before it writes there.
            bool isNew = existing is null && seen is null && _server.IsOpenSsh;
            IReadOnlyList<FileEntry> children = await here.ListAsync(localPath, askToken).ConfigureAwait(false);
            if (!await CopyAllAsync(
                ChildItems(children, batch, seen, child => new CopyItem(CopyDirection.ToServer, localPath, child, target, null, overwrite, work, ask) { InNewFolder = isNew }),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
            {
                return;
            }

            if (CurrentItem.Value is { Lanes: not null } shared)
            {
                shared.Copied = existing is null;
                return;
            }

            bool gone = work == FileWork.Move && Directory.Exists(localPath) && !Directory.EnumerateFileSystemEntries(localPath).Any() &&
                (existing is null || await MayRemoveMovedFolderAsync(localPath, target, entry, batch).ConfigureAwait(false)) &&
                RemoveLocalFolder(localPath, entry, batch);
            batch.AddFolder(copied: existing is null && work != FileWork.Move, moved: gone);
            return;
        }

        if (_stopped)
        {
            return;
        }

        string fileName = toName ?? entry.Name;
        string destination = _server.Join(toFolder, fileName);

        // Two files of one name would write one part file, so the first to start owns it.
        string named = PlaceName(destination);
        if (batch.ServerWritten.Contains(named) || !batch.ServerClaims.TryClaim(named, localPath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        // A save goes only where the file was opened, so compare where the edit's folder leads.
        if (expectedFolder is not null)
        {
            string folder = await ResolveServerFolderAsync(batch, toFolder).ConfigureAwait(false);
            if (!string.Equals(folder, expectedFolder, ServerPathCase(folder)))
            {
                batch.Failed.Add(new CopyProblem(entry.Name, FolderElsewhere));
                return;
            }
        }

        long lookedAt = Environment.TickCount64;

        // A small file is soon sent and the rename is the check. A big one would be sent in vain.
        SftpFileAttributes? found = inNewFolder && entry.Size <= SmallFile ? null : await RemoteAttributesAsync(destination).ConfigureAwait(false);
        NoteThere(found is not null);
        if (expectedFolder is not null && found is { IsRegularFile: false })
        {
            batch.Failed.Add(new CopyProblem(entry.Name, NoFileNow(found.IsSymbolicLink)));
            return;
        }

        // An edit's upload was checked before it waited in the queue: if the server file has changed or reappeared
        // since, it is not overwritten.
        if (!IsExpected(expected, found) || (expectedFolder is not null && expected is null && found is not null))
        {
            batch.Failed.Add(new CopyProblem(entry.Name, ChangedWhileSaving));
            return;
        }

        if (found is not null)
        {
            // A link is written through (ReplaceExistingAsync), so the folder check, Overwrite Older and the question
            // look at its target.
            (SftpFileAttributes there, string? written) = await BehindLinkAsync(destination, found).ConfigureAwait(false);
            if (there.IsDirectory)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            // A device, pipe or socket is never replaced by a plain file.
            if (!there.IsRegularFile && !there.IsSymbolicLink)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
                return;
            }

            ExistingDecision decision = await DecideExistingAsync(
                fileName,
                toFolder,
                (long)there.Size,
                there.LastWriteTimeUtc,
                written ?? destination,
                entry,
                () => Task.FromResult(LocalSource(localPath)),
                sourcePath: null,
                overwrite,
                ask,
                batch,
                askToken).ConfigureAwait(false);
            if (decision.Stop)
            {
                return;
            }

            if (decision.Skip is { } skip)
            {
                batch.Skipped.Add(skip);
                return;
            }

            FailsAs(decision.Name);
            bool keepOriginal = false;
            if (work == FileWork.Move)
            {
                LocalSameFile same = await CheckAcrossSidesAsync(localPath, written, batch).ConfigureAwait(false);
                if (same == LocalSameFile.Same)
                {
                    batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                    return;
                }

                keepOriginal = same == LocalSameFile.Unknown;
            }

            using IDisposable? alone = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
            if (alone is null)
            {
                batch.Failed.Add(new CopyProblem(decision.Name, WrittenElsewhere));
                return;
            }

            (long Size, DateTime Changed)? beforeUpload = LocalSource(localPath);
            if (!await TellIfEmptiedAsync(
                () => ReplaceExistingAsync(localPath, destination, written, found, lookedAt, there, toFolder, entry, work, beforeUpload, expected, seen, batch),
                written,
                there,
                batch).ConfigureAwait(false))
            {
                return; // stopped before the rename, or skipped as the same file: the old file is whole
            }

            batch.ServerWritten.Add(named);
            if (keepOriginal)
            {
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                batch.AddCopied();
            }
            else if (work == FileWork.Move && await MoveLocalSourceAsync(localPath, entry, beforeUpload, written ?? destination, batch).ConfigureAwait(false))
            {
                batch.AddMoved();
            }
            else
            {
                batch.AddCopied();
            }

            return;
        }

        using IDisposable? only = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
        if (only is null)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, WrittenElsewhere));
            return;
        }

        (long Size, DateTime Changed)? before = LocalSource(localPath);
        string part = destination + ".shh-part";
        ServerTarget file;
        try
        {
            file = await ContinueUploadAsync(localPath, destination, before, replaced: null, toFolder, entry, work).ConfigureAwait(false) is { } continued
                ? continued.File
                : await UploadNewFileAsync(localPath, destination, before, before?.Changed ?? entry.Changed, permissions, ProgressFor(entry.Name, toFolder, entry.Size, work), batch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DropPartAsync(ex, null, destination).ConfigureAwait(false);
            throw;
        }

        if (_stopped)
        {
            file.Dispose();
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            return;
        }

        try
        {
            EnsureSourceUnchanged(localPath, before);
            bool timeKept = file.TimeKept ?? await SetTimeAndCloseAsync(file, before?.Changed ?? entry.Changed).ConfigureAwait(false);
            await EnsureAsSeenAsync(seen, remote: true, destination, askToken).ConfigureAwait(false);
            try
            {
                // The plain rename refuses an existing target, so it is the check; one lstat then tells whether that is
                // why it failed.
                await Channel().RenameFileAsync(part, destination, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                throw; // the item's reason
            }
            catch (SshException ex) when (!IsSilence(ex))
            {
                if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is not null)
                {
                    await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                    batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                    return;
                }

                throw;
            }

            batch.NoteTime(timeKept);
            await MarkWholeAsync(destination, batch).ConfigureAwait(false);
            batch.ServerWritten.Add(named);
            if (work == FileWork.Move && await MoveLocalSourceAsync(localPath, entry, before, destination, batch).ConfigureAwait(false))
            {
                batch.AddMoved();
            }
            else
            {
                batch.AddCopied();
            }
        }
        catch (Exception ex)
        {
            // Close first: Windows servers will not delete open files.
            LeaveIfSilent(ex);
            file.Dispose();
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            throw;
        }
    }

    private const string WrittenElsewhere = "another copy is writing it";

    /// <summary>
    /// The part name is fixed for resuming, so two tabs writing one place would remove each other's part and place a
    /// half one. Null while another has it. A stopped copy or closed tab holds it up to a minute on a silent server
    /// (<see cref="HoldPlaces"/>), as what it sent can still arrive.
    /// </summary>
    private async Task<PlaceClaim?> ClaimPlaceAsync(string destination, Batch batch)
    {
        string account = _server.Account + " ";
        string named = PlaceName(destination);
        var claim = new PlaceClaim(account + named, this);
        while (!s_sending.TryAdd(account + named, claim))
        {
            if (s_sending.TryGetValue(account + named, out PlaceClaim? before))
            {
                if (before.Owner != this || !before.Held)
                {
                    return null;
                }

                if (s_sending.TryUpdate(account + named, claim, before))
                {
                    break; // a stopped copy's cleanup
                }
            }
        }

        // A link can give the folder two names. Checking costs requests, so only a file with the same name makes it
        // ask.
        string name = named[(named.LastIndexOf('/') + 1)..];
        try
        {
            foreach ((string other, PlaceClaim its) in s_sending)
            {
                if (its.Owner != this && other.StartsWith(account, StringComparison.Ordinal) && other.EndsWith("/" + name, StringComparison.Ordinal) &&
                    PlaceName(await RealPathAsync(other[account.Length..], batch).ConfigureAwait(false)) ==
                    PlaceName(await RealPathAsync(destination, batch).ConfigureAwait(false)))
                {
                    claim.Dispose();
                    return null;
                }
            }
        }
        catch
        {
            claim.Dispose();
            throw;
        }

        return claim;
    }

    private sealed class PlaceClaim(string place, CopyQueue owner) : IDisposable
    {
        private volatile bool _held;

        public CopyQueue Owner => owner;

        /// <summary>Its copy is over, but its requests may still be running.</summary>
        public bool Held => _held;

        public void Dispose()
        {
            long left = Interlocked.Read(ref owner._heldUntil) - Environment.TickCount64;
            if (left <= 0)
            {
                Free();
                return;
            }

            _held = true;
            _ = Task.Delay(TimeSpan.FromMilliseconds(left)).ContinueWith(_ => Free(), TaskScheduler.Default);
        }

        private void Free() => _ = s_sending.TryRemove(KeyValuePair.Create(place, this));
    }

    /// <summary>The name as the server tells names apart: a Windows server ignores case.</summary>
    private static string PlaceName(string destination) =>
        ServerPathCase(destination) == StringComparison.Ordinal ? destination : destination.ToUpperInvariant();

    private Stream OpenToSend(string path)
    {
        try
        {
            return OpenHere(path);
        }
        catch
        {
            FailsOfSource();
            throw;
        }
    }

    /// <summary>An edit's file is read while its program has it open.</summary>
    private Stream OpenHere(string path)
    {
        if (_batch?.ForEdit != true)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > ServerEdits.MaxBytes)
        {
            return file;
        }

        // Read it at once and let go, so the program can save however it likes; what goes up is what the file held now.
        using (file)
        {
            var copy = new MemoryStream((int)file.Length);
            file.CopyTo(copy);
            copy.Position = 0;
            return copy;
        }
    }

    /// <summary>Whether the server file is still the one a save was for; other work expects nothing.</summary>
    private static bool IsExpected((long Size, DateTime Changed)? expected, SftpFileAttributes? found) =>
        expected is not { } want ||
        (found is not null && (found.IsRegularFile ? (long)found.Size : 0) == want.Size && found.LastWriteTimeUtc == want.Changed);

    private static (long Size, DateTime Changed)? LocalSource(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
    }

    /// <summary>
    /// A local file written during the upload would be sent half old, half new. The item then fails and the server
    /// keeps what it had.
    /// </summary>
    private static void EnsureSourceUnchanged(string localPath, (long Size, DateTime Changed)? before)
    {
        if (before is not { } start || LocalSource(localPath) is not { } now)
        {
            return;
        }

        if (start.Size != now.Size || start.Changed != now.Changed)
        {
            FailsOfSource();
            throw new IOException(SourceChanged);
        }
    }

    /// <summary>
    /// Writes the rest of a local file into the part a lost connection left (PLAN.md 7.1) and returns it open. Null if
    /// it cannot be used, and the upload starts over.
    /// </summary>
    /// <param name="now">The local file's size and time.</param>
    /// <param name="replaced">The file the part will replace, as it is now; null if there is none.</param>
    private async Task<(ServerTarget File, SftpFileAttributes Made)?> ContinueUploadAsync(string localPath, string destination, (long Size, DateTime Changed)? now, SftpFileAttributes? replaced, string toFolder, FileEntry entry, FileWork work)
    {
        // After a move the local file is deleted, and a save is sent from a copy in memory, so both start over.
        if (work == FileWork.Move || _batch?.ForEdit == true || !_continued.TryGet(PlaceName(destination), out CutUpload? upload) ||
            now != (upload.Size, upload.Changed))
        {
            return null;
        }

        string part = destination + ".shh-part";

        // The file is open now, so nobody can write into it while it is compared.
        using var local = OpenToSend(localPath);
        if (LocalCopy.ChangeTimeOf(local) != upload.ChangeTime || (replaced is not null && upload.ChangeTime == 0))
        {
            return null;
        }

        ServerTarget? file = null;
        SftpFileAttributes? seen;
        try
        {
            // Look before opening, because opening a pipe would block the server.
            seen = await RemoteAttributesAsync(part).ConfigureAwait(false);
            if (seen is not { IsRegularFile: true } || !IsCutPart(upload, seen, replaced))
            {
                return null;
            }

            // Do not continue another upload of this name, or an older one of this file: the part's start, end and the
            // bytes before the resume point must match.
            await using (SftpFileStream left = await OpenSourceAsync(part).ConfigureAwait(false))
            {
                left.MaxReadAhead = 1; // only three places of it are read, not all
                if (!await StartsWithAsync(local, left, seen.Size).ConfigureAwait(false) || !await StartsWithAsync(local, left, upload.From).ConfigureAwait(false))
                {
                    return null;
                }
            }

            file = new(part, await Channel().OpenUploadAsync(part, FileMode.Open, CancellationToken.None).ConfigureAwait(false), ServerTargetKind.File);
            SftpFileAttributes opened = await AttributesOfAsync(file).ConfigureAwait(false);
            if (!IsSameFile(seen, opened))
            {
                file.Dispose();
                return null;
            }

            upload = upload with { Accessed = opened.LastAccessTimeUtc }; // it has just been read
        }
        catch (Exception ex) when (ex is SshException or NotSupportedException or IOException { InnerException: SftpException } && !IsGone(ex) && !IsSilence(ex))
        {
            // An account that may only upload cannot read the file back, so the upload starts over.
            file?.Dispose();
            return null;
        }
        catch
        {
            file?.Dispose();
            throw;
        }

        try
        {
            // This upload owns it from here on, whatever happens.
            _continued.Forget(_server.Account, PlaceName(destination));
            await WritePartAsync(file, local, destination, upload, ProgressFor(entry.Name, toFolder, entry.Size, work)).ConfigureAwait(false);
            if (_stopped)
            {
                return (file, seen);
            }

            SftpFileAttributes made = await AttributesOfAsync(file).ConfigureAwait(false);
            return made.Size == upload.Size ? (file, made) : throw new IOException(ChangedOnServer);
        }
        catch (Exception ex)
        {
            await DropPartAsync(ex, file, destination).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Judges by owner, length, write time and access time (which separates parts made almost together) whether this
    /// can be the cut part. Where a server reports the write time as access time, a new file still resumes, but nothing
    /// is replaced. A replacing part needs the old file's current owner, group and permissions, or more people could
    /// read the new bytes.
    /// </summary>
    private static bool IsCutPart(CutUpload upload, SftpFileAttributes part, SftpFileAttributes? replaced) =>
        part.UserId == upload.Owner &&
        part.Size >= upload.Confirmed && part.Size <= upload.Sent &&
        part.LastWriteTimeUtc >= upload.Made && part.LastWriteTimeUtc <= upload.Written &&
        (part.LastAccessTimeUtc == upload.Accessed || (replaced is null && part.LastAccessTimeUtc == part.LastWriteTimeUtc)) &&
        (replaced is null
            ? !upload.Replaces
            : part.UserId == replaced.UserId && part.GroupId == replaced.GroupId && ModeOf(part) == ModeOf(replaced));

    /// <summary>
    /// Null if a cut upload starts over: a save, or a small file, even one grown since, which runs beside others with
    /// no limit on data in flight.
    /// </summary>
    /// <param name="made">Its part, right after it was made.</param>
    /// <param name="madeAt">Right before that (<see cref="Environment.TickCount64"/>).</param>
    private static CutUpload? UploadOf(Stream source, (long Size, DateTime Changed)? before, SftpFileAttributes made, long madeAt, int owner, bool replaces) =>
        source is FileStream && source.Length > SmallFile && !InLane.Value && before is { } file
            ? new(file.Size, file.Changed, LocalCopy.ChangeTimeOf(source), From: 0, Confirmed: 0, Sent: 0,
                made.LastWriteTimeUtc, madeAt, made.LastWriteTimeUtc, made.LastAccessTimeUtc, owner, replaces)
            : null;

    /// <summary>
    /// Writes the file into the open part from <paramref name="upload"/>'s resume point, and remembers progress if the
    /// connection drops. A refused write can leave a hole that the part's length hides, so that part is not resumed.
    /// </summary>
    private async Task WritePartAsync(ServerTarget part, Stream source, string destination, CutUpload? upload, ConfirmingProgress progress, DateTime? closesWith = null)
    {
        long from = upload?.From ?? 0;
        long confirmed = 0;
        long ahead = LeastBack;
        long start = from;
        source.Seek(from, SeekOrigin.Begin);
        PacedStream paced = Paced(source, from, counts: upload is not null);
        try
        {
            await WriteFromAsync(part, paced, from, new ConfirmingProgress(uploaded =>
            {
                if (upload is not null)
                {
                    paced.Came(uploaded - start);
                }

                Interlocked.Exchange(ref confirmed, Math.Max(uploaded, Interlocked.Read(ref confirmed)));
                Interlocked.Exchange(ref ahead, Math.Max(_pace.Limit + ReadBlock, Interlocked.Read(ref ahead)));
                progress.Report(uploaded);
            }), closesWith).ConfigureAwait(false);
        }
        catch (Exception ex) when (upload is not null && ex is not SftpException && IsGone(ex))
        {
            // A server may answer out of order, so data in flight with the last confirmed byte may be missing, and so
            // may an older write that was never answered.
            long reached = Interlocked.Read(ref confirmed);
            from = Math.Max(from, Math.Min(reached - Interlocked.Read(ref ahead), start + paced.WholeTo));
            if (from > 0)
            {
                if (from > start)
                {
                    _batch?.GotFurther = true;
                }

                _continued.Remember(_server.Account, PlaceName(destination), upload with
                {
                    From = from,
                    Confirmed = Math.Max(reached, upload.Confirmed),
                    Sent = Math.Max(source.Position, upload.Sent),
                    Written = upload.Made.AddMilliseconds(Environment.TickCount64 - upload.MadeAt) + ClockSlack,
                });
            }

            throw;
        }
    }

    /// <summary>The least a resumed upload goes back from the last confirmed byte.</summary>
    private const long LeastBack = 1024 * 1024;

    /// <summary>After a failure the part is deleted, unless the next copy will resume it.</summary>
    private async Task DropPartAsync(Exception why, ServerTarget? file, string destination)
    {
        // Close first: Windows servers will not delete open files.
        LeaveIfSilent(why);
        file?.Dispose();
        if (!_continued.TryGet(PlaceName(destination), out _))
        {
            await TryDeleteServerFileAsync(destination + ".shh-part").ConfigureAwait(false);
        }
    }

    /// <summary>Makes a new file's part, writes the file into it and returns it still open.</summary>
    /// <param name="permissions">Set before the first byte; null leaves the server's default.</param>
    /// <returns>The part. A small one is already closed on a server that works in order.</returns>
    private async Task<ServerTarget> UploadNewFileAsync(string localPath, string destination, (long Size, DateTime Changed)? before, DateTime changed, string? permissions, ConfirmingProgress progress, Batch batch)
    {
        using var source = OpenToSend(localPath);
        long madeAt = Environment.TickCount64;
        ServerTarget file = await CreatePartAnewAsync(destination + ".shh-part").ConfigureAwait(false);
        try
        {
            if (permissions is not null)
            {
                await GivePermissionsAsync(file, ModeOf(permissions), batch).ConfigureAwait(false);
            }

            CutUpload? upload = null;
            if (source.Length > SmallFile && file.Open is { } open)
            {
                try
                {
                    Interlocked.Increment(ref _serverRequests);
                    SftpFileAttributes made = await open.GetAttributesAsync(CancellationToken.None).ConfigureAwait(false);
                    upload = UploadOf(source, before, made, madeAt, made.UserId, replaces: false);
                }
                catch (SftpException)
                {
                    // Not told: a cut upload then starts over.
                }
            }

            bool closes = source.Length <= SmallFile && _server.IsOpenSsh && !_setsByName && file.Open is not null;
            await WritePartAsync(file, source, destination, upload, progress, closes ? changed : null).ConfigureAwait(false);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Sets the permissions of a restored file. If the server refuses, the file is still there and the save reports it.</summary>
    private async Task GivePermissionsAsync(ServerTarget part, short mode, Batch batch)
    {
        SftpFileAttributes made = await AttributesOfAsync(part).ConfigureAwait(false);
        if (ModeOf(made) % PermissionMask == mode)
        {
            return;
        }

        try
        {
            await SetAttributesAsync(part, made, mode).ConfigureAwait(false);
        }
        catch (SftpException ex) when (IsRefusal(ex))
        {
            batch.PermissionsRefused = true;
        }
    }
}
