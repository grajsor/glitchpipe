using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// A copy from this PC to the server: the place it claims there, a new file's part, and going on with one that
// was cut. A file that is there already is in CopyQueue.Replace.cs.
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
            SftpFileAttributes? existing = inNewFolder ? null : await RemoteAttributesAsync(target).ConfigureAwait(false);
            if (existing is null)
            {
                if (_stopped)
                {
                    return;
                }

                NoteMade();
                try
                {
                    await Channel().CreateDirectoryAsync(target, CancellationToken.None).ConfigureAwait(false);
                }
                catch (SftpException ex) when (inNewFolder && ex.StatusCode == StatusCode.Failure)
                {
                    // Somebody else was quicker, or two names are one there: then it is one that was there.
                    existing = await RemoteAttributesAsync(target).ConfigureAwait(false);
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

            // A synchronise looks at every place before it writes there.
            bool isNew = existing is null && seen is null && _server.IsOpenSsh;
            IReadOnlyList<FileEntry> children = await here.ListAsync(localPath, askToken).ConfigureAwait(false);
            if (!await CopyAllAsync(
                ChildItems(children, batch, seen, child => new CopyItem(CopyDirection.ToServer, localPath, child, target, null, overwrite, work, ask) { InNewFolder = isNew }),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
            {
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

        // Two of one name would write one part file: the first to start owns it, as here (review F032).
        string named = PlaceName(destination);
        if (batch.ServerWritten.Contains(named) || !batch.ServerClaims.TryClaim(named, localPath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        // So is what an edit's folder leads to: a save goes only where the file was opened.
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

        // A small file is soon sent, and the rename is the check. A big one would be sent in vain.
        SftpFileAttributes? found = inNewFolder && entry.Size <= SmallFile ? null : await RemoteAttributesAsync(destination).ConfigureAwait(false);
        NoteThere(found is not null);
        if (expectedFolder is not null && found is { IsRegularFile: false })
        {
            batch.Failed.Add(new CopyProblem(entry.Name, NoFileNow(found.IsSymbolicLink)));
            return;
        }

        // An edit's upload was checked against the server file before it waited
        // in the queue: changed since, or there again, it is not overwritten (review F030).
        if (!IsExpected(expected, found) || (expectedFolder is not null && expected is null && found is not null))
        {
            batch.Failed.Add(new CopyProblem(entry.Name, ChangedWhileSaving));
            return;
        }

        if (found is not null)
        {
            // A link is written through (ReplaceExistingAsync): the folder check,
            // Overwrite Older and the question look at the file behind it (review F029).
            (SftpFileAttributes there, string? written) = await BehindLinkAsync(destination, found).ConfigureAwait(false);
            if (there.IsDirectory)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            // A device, a pipe or a socket is never replaced by a plain file (review F092).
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
                // The plain rename refuses a destination that is there, so it is
                // the check; one lstat then says whether that is why it failed.
                await Channel().RenameFileAsync(part, destination, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                throw; // the item's reason, as before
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
            // Closed first: a Windows server deletes no file that is open.
            LeaveIfSilent(ex);
            file.Dispose();
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            throw;
        }
    }

    private const string WrittenElsewhere = "another copy is writing it";

    /// <summary>
    /// The part file has a fixed name, so that a cut copy can go on. Two tabs that write to one place would remove each
    /// other's, and put a half one in place. Null while another one has the place. A stopped copy, or a closed tab, keeps it
    /// up to a minute on a server that does not answer (<see cref="HoldPlaces"/>): what it sent can still arrive there.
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
                    break; // the clean-up of a stopped copy
                }
            }
        }

        // The folder can have two names, by a link. That costs requests, so only a file of the same name makes it ask.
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

        /// <summary>Its copy is over, but what it asked for may still be done.</summary>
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

    /// <summary>A server's name as it tells names apart: a Windows server does not by their case.</summary>
    private static string PlaceName(string destination) =>
        ServerPathCase(destination) == StringComparison.Ordinal ? destination : destination.ToUpperInvariant();

    /// <summary>The file here that is sent.</summary>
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

        // Read at once and let go: the program can save in any way it likes, and what goes up is what the file held now.
        using (file)
        {
            var copy = new MemoryStream((int)file.Length);
            file.CopyTo(copy);
            copy.Position = 0;
            return copy;
        }
    }

    /// <summary>Whether a save's file on the server is still the one it was for; other work expects nothing.</summary>
    private static bool IsExpected((long Size, DateTime Changed)? expected, SftpFileAttributes? found) =>
        expected is not { } want ||
        (found is not null && (found.IsRegularFile ? (long)found.Size : 0) == want.Size && found.LastWriteTimeUtc == want.Changed);

    private static (long Size, DateTime Changed)? LocalSource(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
    }

    /// <summary>
    /// An upload compares its source before the server's file is replaced: a
    /// local file written meanwhile would be sent half old, half new, so the
    /// item fails and the server keeps what it had (vetting F-10).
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
    /// Writes the rest of a local file into the server part that a lost connection left (PLAN.md 7.1, 2026-12-10), and
    /// returns it still open, with its attributes; null when there is none that can be used, and the upload starts over.
    /// The file here must be the one that was cut, and what has the part's name the part that was left.
    /// </summary>
    /// <param name="now">The size and time of the file here.</param>
    /// <param name="replaced">The file that the part is to replace, as it is now; null when there is none.</param>
    private async Task<(ServerTarget File, SftpFileAttributes Made)?> ContinueUploadAsync(string localPath, string destination, (long Size, DateTime Changed)? now, SftpFileAttributes? replaced, string toFolder, FileEntry entry, FileWork work)
    {
        // After a move the file here is deleted, and a save goes up from a copy in memory: both start over.
        if (work == FileWork.Move || _batch?.ForEdit == true || !_continued.TryGet(PlaceName(destination), out CutUpload? upload) ||
            now != (upload.Size, upload.Changed))
        {
            return null;
        }

        string part = destination + ".shh-part";

        // Nobody can write into it from here on, so it is what it is compared to be.
        using var local = OpenToSend(localPath);
        if (LocalCopy.ChangeTimeOf(local) != upload.ChangeTime || (replaced is not null && upload.ChangeTime == 0))
        {
            return null;
        }

        ServerTarget? file = null;
        SftpFileAttributes? seen;
        try
        {
            // Looked at before it is opened: opening a pipe would hold up the server.
            seen = await RemoteAttributesAsync(part).ConfigureAwait(false);
            if (seen is not { IsRegularFile: true } || !IsCutPart(upload, seen, replaced))
            {
                return null;
            }

            // Somebody else's cut upload of that name, or an older one of this file, is not gone on with: its start, its
            // end and what is before the place to go on are this file's.
            await using (SftpFileStream left = await OpenSourceAsync(part).ConfigureAwait(false))
            {
                left.MaxReadAhead = 1; // three places of it are read, not all of it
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
            // An account that may only upload cannot read it back: then nobody can tell, and it starts over.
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
            // It is this upload's from here on, whatever comes of it.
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
    /// Whether what has the part's name can be the part that was cut: by its owner, by its length, by the time of its last
    /// byte and by its access time, which tells one from another that was made at nearly the same time. Some servers give
    /// the time of the last byte for that one too: then a new file goes on all the same, but nothing is replaced.
    /// One that is to replace a file must have that file's owner, group and permissions as they are now, or
    /// more people could read the new bytes than the old ones.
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
    /// What an upload that begins is known by when it is cut; null for one that starts over then: a small file, also one
    /// that has grown since and goes beside others, with no limit on what is on the way, or a save.
    /// </summary>
    /// <param name="made">Its part, right after it was made.</param>
    /// <param name="madeAt">Right before that (<see cref="Environment.TickCount64"/>).</param>
    private static CutUpload? UploadOf(Stream source, (long Size, DateTime Changed)? before, SftpFileAttributes made, long madeAt, int owner, bool replaces) =>
        source is FileStream && source.Length > SmallFile && !InLane.Value && before is { } file
            ? new(file.Size, file.Changed, LocalCopy.ChangeTimeOf(source), From: 0, Confirmed: 0, Sent: 0,
                made.LastWriteTimeUtc, madeAt, made.LastWriteTimeUtc, made.LastAccessTimeUtc, owner, replaces)
            : null;

    /// <summary>
    /// Writes a file into its open part, from where <paramref name="upload"/> goes on, and remembers how far that came
    /// when the connection goes meanwhile. After a refused write there can be a hole that the part's length hides, so
    /// that part is not gone on with (review F093).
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
            // A server may answer out of order: what was on the way with the last byte it confirmed may be missing, and so
            // may a write from long before that was never answered.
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

    /// <summary>How far before the last confirmed byte a cut upload goes on, at least.</summary>
    private const long LeastBack = 1024 * 1024;

    /// <summary>After a failure the part goes, but not one that the next copy goes on with.</summary>
    private async Task DropPartAsync(Exception why, ServerTarget? file, string destination)
    {
        // Closed first: a Windows server deletes no file that is open.
        LeaveIfSilent(why);
        file?.Dispose();
        if (!_continued.TryGet(PlaceName(destination), out _))
        {
            await TryDeleteServerFileAsync(destination + ".shh-part").ConfigureAwait(false);
        }
    }

    /// <summary>Makes a new file's part, writes the file into it and returns it still open.</summary>
    /// <param name="permissions">Those it gets, before its first byte; null: the server's own.</param>
    /// <returns>The part. A small one is closed already on a server that does what it is asked in the order it is asked.</returns>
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
                    // Not told: a cut upload starts over.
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

    /// <summary>The permissions of a file that is put back. A server that refuses them has it all the same, and the save says so.</summary>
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
