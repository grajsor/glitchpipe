using System.Diagnostics;
using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// A copy from the server to this PC, the part it leaves here when it is cut, and reading a file there.
public sealed partial class CopyQueue
{
    /// <summary>A move that copied over a file nobody can tell from its original.</summary>
    private const string OriginalKept = "copied, but the original is kept: it could be the same file";

    /// <summary>The most that is taken of a made-up file: some never end.</summary>
    private const long MostMadeUp = 16L * 1024 * 1024;

    /// <summary>The file is there, and who may open it can have changed (<see cref="LocalCopy.RulesOf"/>).</summary>
    private const string RulesNotKept = "the old file's access rules could not be kept · it has the folder's";

    private async Task CopyToHereAsync(CopyItem item, Batch batch, FileWork work, bool ask, CancellationToken askToken)
    {
        string remotePath = _server.Join(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            if (await _server.ResolveLinkAsync(remotePath, entry, problem => batch.Skipped.Add(problem), Channel()).ConfigureAwait(false) is not { } resolved)
            {
                return;
            }

            entry = resolved.Entry;
            remotePath = resolved.Path;
        }

        await CopyRemoteAsync(remotePath, entry, item.ToFolder, item.ToName, item.Overwrite, work, ask, batch, item.Seen, item.JustListed, askToken).ConfigureAwait(false);
    }

    private async Task CopyRemoteAsync(string remotePath, FileEntry entry, string toFolder, string? toName, bool overwrite, FileWork work, bool ask, Batch batch, SeenThere? seen, bool justListed, CancellationToken askToken)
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

            bool wasThere = Directory.Exists(target);
            if (!wasThere)
            {
                NoteMade();
            }

            Directory.CreateDirectory(target);
            IReadOnlyList<FileEntry> children = await _server.ListAsync(remotePath, Channel(), askToken).ConfigureAwait(false);
            if (!await CopyAllAsync(
                ChildItems(children, batch, seen, child => new CopyItem(CopyDirection.ToHere, remotePath, child, target, null, overwrite, work, ask)),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
            {
                return;
            }

            bool gone = work == FileWork.Move &&
                await RemoveRemoteFolderAsync(remotePath, entry, batch, wasThere ? target : null).ConfigureAwait(false);
            batch.AddFolder(copied: !wasThere && work != FileWork.Move, moved: gone);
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

        // Makefile and makefile are one file here: the first to start owns the
        // destination and its part file, the other is already there (review F032).
        // The same item asked again in order keeps its claim.
        if (batch.Written.Contains(destination) || !batch.Claims.TryClaim(destination, remotePath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        bool overwriteThis = overwrite;
        bool keepOriginal = false;
        string there = fileName;
        (long Size, DateTime Changed)? old = null;
        NoteThere(File.Exists(destination));
        if (File.Exists(destination))
        {
            (long sizeThere, DateTime changedThere) = SeenHere(destination);
            ExistingDecision decision = await DecideExistingAsync(
                fileName,
                toFolder,
                sizeThere,
                changedThere,
                pathThere: null,
                entry,
                () => justListed ? NotAsked : RemoteSourceAsync(remotePath),
                remotePath,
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

            overwriteThis = decision.Overwrite;
            there = decision.Name;
            old = (sizeThere, changedThere);
            if (work == FileWork.Move)
            {
                LocalSameFile same = await CheckAcrossSidesAsync(destination, remotePath, batch).ConfigureAwait(false);
                if (same == LocalSameFile.Same)
                {
                    batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                    return;
                }

                keepOriginal = same == LocalSameFile.Unknown;
            }
        }

        if (overwriteThis)
        {
            RefuseReadOnly(destination, there);
        }

        bool madeUp = IsMadeUp(remotePath, entry.Size);
        bool toItsEnd = madeUp && work == FileWork.Copy && !batch.ForEdit;
        string part = destination + ".shh-part";
        string partOf = $"{_server.Holder} {remotePath}";
        bool rulesKept = true;
        LocalCopy.OldRules? rules = overwriteThis ? LocalCopy.RulesOf(destination, write: false, out rulesKept) : null;
        (long Size, DateTime Changed)? before;
        bool grew = false;

        // A small one is soon fetched again; a move, an edit and a made-up file begin anew anyway.
        bool MayStay() => work == FileWork.Copy && !batch.ForEdit && !madeUp && before?.Size > SmallFile;

        // Once the part is closed: what the connection or the server cut stays, and so does what a Stop ended when it is of
        // use to the next copy, which knows it by the source's time.
        void LeavePart()
        {
            if (!_stopped)
            {
                KeepPartIfAny(part, before?.Changed);
            }
            else if (MayStay() && before?.Changed != DateTime.MinValue && KeepPartIfAny(part, before?.Changed))
            {
                batch.PartKept = true;
            }
            else
            {
                DeleteLocal(part);
            }
        }

        // The listing is older than the open, so the check after the copy covers
        // at least today's window; a mismatch is an old listing or a change, and
        // is copied again from a fresh stat.
        for (bool listed = work == FileWork.Copy && entry.Size > 0 && entry.Size <= SmallFile &&
            entry.Changed != DateTime.MinValue && !File.Exists(part); ; listed = false)
        {
            before = listed ? (entry.Size, entry.Changed) : await RemoteSourceAsync(remotePath).ConfigureAwait(false);
            grew = false;

            // A part left by a connection or server failure or a Stop continues when the
            // server's file is the one it was cut from: the same size and time, a
            // plain file, no longer than the source (PLAN.md 7.1, 2026-12-10). A whole
            // one, whose last step failed, is only put in place. Two reads of a made-up
            // file do not fit together.
            long startAt = work != FileWork.Move && !madeUp && before is { } cutFrom && PartCanContinue(part, cutFrom)
                ? new FileInfo(part).Length
                : 0;
            // It can have been for a file here that is gone by now: that one's access rules, which the part has, are not for
            // the new file.
            if (startAt > 0 && ((s_partOf.TryGetValue(part, out string? cut) && cut != partOf) ||
                (rules is null && LocalCopy.HasOwnRules(part)) ||
                !await IsPartOfAsync(part, startAt, remotePath).ConfigureAwait(false)))
            {
                startAt = 0;
            }

            if (startAt == 0)
            {
                DeleteLocal(part);
            }

            long total = entry.Size;
            long done = startAt;
            batch.AddThere(startAt);
            var fileWatch = Stopwatch.StartNew();
            FileStream partStream;
            try
            {
                partStream = new FileStream(part, startAt > 0 ? FileMode.Append : FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch
            {
                DeleteLocal(part);
                throw;
            }

            s_partOf[part] = partOf;
            bool looksAtOnce = false;
            Task<SftpFileAttributes?>? looked = null;
            using (partStream)
            {
                // Before the next byte, a continued part's too; nobody else can
                // open the part while this stream has it.
                if (rules is not null)
                {
                    rulesKept = LocalCopy.KeepRules(part, partStream.SafeFileHandle, rules);
                }

                SftpFileStream source;
                try
                {
                    source = await OpenSourceAsync(remotePath).ConfigureAwait(false);
                    if (startAt > 0)
                    {
                        source.Seek(startAt, SeekOrigin.Begin);
                    }
                }
                catch
                {
                    // The server side failed: the part is what a later attempt continues.
                    // Closed before it is stamped, so the close cannot move its time.
                    partStream.Dispose();
                    LeavePart();
                    throw;
                }

                // Behind the close, so that both cost one wait: every byte has come by then.
                void LookAgain()
                {
                    if (looksAtOnce)
                    {
                        LetGo(looked = RemoteAttributesAsync(remotePath));
                    }
                }

                await using (new SourceEnd(source, LookAgain))
                {
                    byte[] buffer = new byte[ReadBlock];

                    // Reads stop at the size the file had at the start: what was
                    // written is what the file held then. A size of 0 is no known
                    // size (files under /proc say 0) and is read to its end as
                    // before (PLAN.md 7.1, 2026-12-23). A made-up file is read to its
                    // end whatever its size says, or until it is seen to hold too much.
                    long limit = toItsEnd ? MostMadeUp + 1 : before is { Size: > 0 } held ? held.Size : 0;
                    while (!_stopped && (limit == 0 || done < limit))
                    {
                        int wanted = limit > 0 && limit - done < buffer.Length ? (int)(limit - done) : buffer.Length;
                        int read;
                        try
                        {
                            read = await source.ReadAsync(buffer.AsMemory(0, wanted), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            LeaveIfSilent(ex);
                            partStream.Dispose();
                            LeavePart();
                            if (work != FileWork.Move && done > startAt)
                            {
                                batch.GotFurther = true; // a move begins anew
                            }

                            throw;
                        }

                        if (read == 0)
                        {
                            break;
                        }

                        MarkMoved();
                        _pace.Came(read);
                        try
                        {
                            await partStream.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Writing here failed (a full disk, a locked file): no part.
                            // The stream is closed first, or the delete could not run.
                            partStream.Dispose();
                            DeleteLocal(part);
                            throw;
                        }

                        done += read;
                        Report(entry.Name, toFolder, done, total, work, fileWatch, there: startAt);
                        source.MaxReadAhead = ReadsAhead();
                    }

                    if (!_stopped)
                    {
                        // Stamped on the open file, after the last byte is flushed:
                        // by path it is an open, a set and a close of its own, about
                        // 23 ms a file on a share over VPN (PLAN.md 7.1, 2026-12-13).
                        try
                        {
                            await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            // The time of the bytes read, not of the old listing (review F091). A server that tells none:
                            // the file has the time of the copy.
                            DateTime changed = before?.Changed ?? entry.Changed;
                            if (changed != DateTime.MinValue)
                            {
                                File.SetLastWriteTimeUtc(partStream.SafeFileHandle, changed);
                            }

                            if (work == FileWork.Move)
                            {
                                // On the disk before the original is removed (PLAN.md 7.1).
                                LocalCopy.FlushToDisk(partStream);
                            }
                        }
                        catch
                        {
                            partStream.Dispose();
                            DeleteLocal(part);
                            throw;
                        }

                        looksAtOnce = listed && _server.IsOpenSsh;
                    }
                }
            }

            if (_stopped)
            {
                LeavePart();
                return;
            }

            if (toItsEnd && done > MostMadeUp)
            {
                DeleteLocal(part);
                batch.Failed.Add(new CopyProblem(entry.Name, "it does not end"));
                return;
            }

            // The server's file must be the one the copy started with: a file that
            // shrank or grew, or was replaced, is a copy that changed under us, and
            // its part is not a whole file (2026-12-10). A file larger at the end
            // than at the start, with every byte of that size written, has grown (a
            // log): what was written is what it held at the start, and the copy is
            // kept (2026-12-23). A move keeps the original of a file that has changed,
            // so there it never replaces an old file here; and with the original gone
            // meanwhile, what came is the only one there is. A made-up file is what came
            // until its end; one that states another size now is an ordinary file after all.
            SftpFileAttributes? now = await (looked ?? RemoteAttributesAsync(remotePath)).ConfigureAwait(false);
            (long Size, DateTime Changed)? after = now is null ? null : ((long)now.Size, now.LastWriteTimeUtc);
            if (batch.ForEdit && now is not null)
            {
                batch.FetchedPermissions = RemoteFiles.Permissions(now);
            }

            bool oneSize = madeUp && before?.Size == after?.Size;

            // With as many bytes as it says it can be an ordinary file all the same: then its time counts too.
            bool toTheEnd = toItsEnd && oneSize && (done == 0 || done != before?.Size || before?.Changed == after?.Changed);
            bool same = toTheEnd || (before is { } from && after is { } to &&
                done == from.Size && done == to.Size && from.Changed == to.Changed);
            if (!same)
            {
                bool complete = before is { Size: > 0 } start && done == start.Size;
                bool kept = work == FileWork.Move && after is null
                    ? complete
                    : complete && after?.Size > before?.Size && !(work == FileWork.Move && File.Exists(destination));
                if (listed || !kept)
                {
                    DeleteLocal(part);
                    if (listed) continue;
                    batch.Failed.Add(new CopyProblem(
                        entry.Name,
                        !oneSize || (done > 0 && done == before?.Size) ? "it changed during the copy" : batch.ForEdit ? $"{NoTrueSize} · F3 shows it" : NoTrueSize));
                    return;
                }

                grew = work != FileWork.Move;
            }

            break;
        }

        try
        {
            // The download took its time: once more, right before it is put in place.
            await EnsureAsSeenAsync(seen, remote: false, destination, askToken).ConfigureAwait(false);
            if (Directory.Exists(destination) || (!overwriteThis && File.Exists(destination)))
            {
                DeleteLocal(part);
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            if (!await PutInPlaceAsync(part, destination, overwriteThis, there, MayStay(), flush: false, seen, old, batch, askToken).ConfigureAwait(false))
            {
                LeavePart();
                return;
            }

            s_partOf.TryRemove(part, out _);
            batch.Written.Add(destination);
            if (batch.ForEdit)
            {
                batch.Fetched = before;
            }

            if (!rulesKept)
            {
                batch.Failed.Add(new CopyProblem(there, RulesNotKept));
            }

            if (keepOriginal)
            {
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                batch.AddCopied();
            }
            else if (work == FileWork.Move && await MoveRemoteSourceAsync(remotePath, entry, before, destination, batch).ConfigureAwait(false))
            {
                batch.AddMoved();
            }
            else
            {
                batch.AddCopied();
                if (grew)
                {
                    batch.Grew.Add(new CopyProblem(entry.Name, "grew during the copy"));
                }
            }
        }
        catch (PartStaysException)
        {
            throw;
        }
        catch
        {
            DeleteLocal(part);
            throw;
        }
    }

    private async Task<(long Size, DateTime Changed)?> RemoteSourceAsync(string path)
    {
        SftpFileAttributes? attributes = await RemoteAttributesAsync(path).ConfigureAwait(false);
        return attributes is null ? null : ((long)attributes.Size, attributes.LastWriteTimeUtc);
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

    /// <summary>A part that a connection or server failure or a Stop left, cut from this source, or a whole one that could not be put in place.</summary>
    private static bool PartCanContinue(string part, (long Size, DateTime Changed) source)
    {
        var info = new FileInfo(part);
        return info.Exists &&
            !info.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            info.LastWriteTimeUtc == source.Changed &&
            info.Length > 0 &&
            info.Length <= source.Size;
    }

    /// <summary>
    /// Whether the part is of this very file, by 16 pieces of 64 KiB from its start to its end. Its size and time do not say
    /// it: whatever came out of one archive has one time, and a newer version of the file can have the old one's. Two
    /// images can also have the same start and the same padding, so its two ends alone do not say it either.
    /// </summary>
    private async Task<bool> IsPartOfAsync(string part, long length, string remotePath)
    {
        FileStream here;
        try
        {
            here = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (UnauthorizedAccessException)
        {
            // It has the access rules of the file it is to replace, which may not let the user read it.
            return false;
        }

        await using (here)
        {
            await using SftpFileStream there = await OpenSourceAsync(remotePath).ConfigureAwait(false);
            there.MaxReadAhead = 1; // pieces of it are read, not all of it
            return await StartsWithAsync(there, here, length, pieces: 16).ConfigureAwait(false);
        }
    }

    /// <param name="pieces">How many pieces are compared, spread evenly: two are the start and the end.</param>
    private static async Task<bool> StartsWithAsync(Stream whole, Stream part, long length, int pieces = 2)
    {
        byte[] first = new byte[ReadBlock];
        byte[] second = new byte[ReadBlock];
        long last = Math.Max(0, length - ReadBlock);
        foreach (long at in Enumerable.Range(0, pieces).Select(piece => last * piece / (pieces - 1)).Distinct())
        {
            int wanted = (int)Math.Min(ReadBlock, length - at);
            whole.Seek(at, SeekOrigin.Begin);
            part.Seek(at, SeekOrigin.Begin);
            int one = await whole.ReadAtLeastAsync(first.AsMemory(0, wanted), wanted, throwOnEndOfStream: false).ConfigureAwait(false);
            int other = await part.ReadAtLeastAsync(second.AsMemory(0, wanted), wanted, throwOnEndOfStream: false).ConfigureAwait(false);
            if (one != wanted || other != wanted || !first.AsSpan(0, wanted).SequenceEqual(second.AsSpan(0, wanted)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A part with bytes is a partial file a later attempt continues; an empty
    /// one is deleted, so a refused download leaves nothing behind (vetting
    /// F-1).
    /// </summary>
    /// <returns>Whether there is one now that has the source's time.</returns>
    private static bool KeepPartIfAny(string part, DateTime? changed)
    {
        try
        {
            if (new FileInfo(part) is { Exists: true } info && info.Length > 0)
            {
                KeepPart(part, changed);
                return changed is { } time && File.GetLastWriteTimeUtc(part) == time;
            }

            DeleteLocal(part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next attempt to this name deletes it.
        }

        return false;
    }

    /// <summary>
    /// Keeps the part of a copy that was cut or stopped, marked with the
    /// source's time so the next attempt recognises it (PLAN.md 7.1).
    /// </summary>
    private static void KeepPart(string part, DateTime? changed)
    {
        try
        {
            if (changed is { } value && value != DateTime.MinValue)
            {
                File.SetLastWriteTimeUtc(part, value);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// A server file, to read. A Windows server answers a file that another program
    /// has locked with a bare "Failure" (measured 2026-12-22): the reason says what that can mean.
    /// </summary>
    private async Task<SftpFileStream> OpenSourceAsync(string path)
    {
        try
        {
            return await Channel().OpenAsync(path, FileMode.Open, FileAccess.Read, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
        {
            throw new IOException(FileWords.CouldNotOpen, ex);
        }
    }

    /// <summary>
    /// Closes a server file that was read. When the server has stopped answering nobody waits for that: it would be
    /// another minute, and the file goes with its channel.
    /// </summary>
    /// <param name="asked">Called once the close is asked for, before the answer.</param>
    private readonly struct SourceEnd(SftpFileStream source, Action? asked = null) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Task closing = source.DisposeAsync().AsTask();
            asked?.Invoke();
            if (CurrentItem.Value?.Silence is null)
            {
                await closing.ConfigureAwait(false);
                return;
            }

            LetGo(closing);
        }
    }
}
