using System.Diagnostics;
using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// Copies from the server to this PC, the part a cut one leaves here, and reading a server file.
public sealed partial class CopyQueue
{
    /// <summary>A move copied over a file that cannot be told apart from its original.</summary>
    private const string OriginalKept = "copied, but the original is kept: it could be the same file";

    /// <summary>The most that is taken of a made-up file, because some never end.</summary>
    private const long MostMadeUp = 16L * 1024 * 1024;

    /// <summary>The file arrived, but its access rights may have changed (<see cref="LocalCopy.RulesOf"/>).</summary>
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

            // Checked before the name is joined to a local path: a server name such as "..\..\x" or "C:\x" must not
            // leave the target.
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
            IReadOnlyList<FileEntry> children = await AskForFolderAsync(batch, () => _server.ListAsync(remotePath, Channel(), askToken)).ConfigureAwait(false);
            if (!await CopyAllAsync(
                ChildItems(children, batch, seen, child => new CopyItem(CopyDirection.ToHere, remotePath, child, target, null, overwrite, work, ask)),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
            {
                return;
            }

            if (CurrentItem.Value is { Lanes: not null } shared)
            {
                shared.Copied = !wasThere;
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

        // Makefile and makefile are one file here: the first to start owns the file and its part, and the other counts
        // as already there. The same item asked again in order keeps its claim.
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

        // A small file is soon fetched again, and a move, an edit and a made-up file always start over.
        bool MayStay() => work == FileWork.Copy && !batch.ForEdit && !madeUp && before?.Size > SmallFile;

        // Run after the part is closed. A part cut by the connection or the server stays. After a Stop it stays only if
        // the next copy can use it, which knows it by the source's time.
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

        // A small file skips the stat and uses the list's size and time, so the later check covers no less time. On a
        // mismatch (old list or change) it is copied again from a fresh stat.
        for (bool listed = work == FileWork.Copy && entry.Size > 0 && entry.Size <= SmallFile &&
            entry.Changed != DateTime.MinValue && !File.Exists(part); ; listed = false)
        {
            before = listed ? (entry.Size, entry.Changed) : await RemoteSourceAsync(remotePath).ConfigureAwait(false);
            grew = false;

            // A part left by a failed connection or a Stop is continued when it was cut from the server's file as it is
            // now: the same time, a plain file, and no longer than the source (PLAN.md 7.1). A whole part whose last
            // step failed is only put in place. A made-up file is never continued, as two reads of it do not fit
            // together.
            long startAt = work != FileWork.Move && !madeUp && before is { } cutFrom && PartCanContinue(part, cutFrom)
                ? new FileInfo(part).Length
                : 0;
            // The part may be for a local file that is gone by now. The part has that file's access rules, which are
            // not for the new file.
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
                // The rules are set before the next byte, for a continued part too. Nobody else can open the part while
                // this stream has it.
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
                    // The server side failed, so a later attempt continues the part. It is closed before it is stamped,
                    // so the close cannot change its time.
                    partStream.Dispose();
                    LeavePart();
                    throw;
                }

                // Sent right behind the close, so both cost one wait; all bytes have arrived by then.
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

                    // Stop at the size the file had at the start. Size 0 means unknown (/proc), so read to the end
                    // (PLAN.md 7.1), as for a made-up file, until it proves too big.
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
                                batch.GotFurther = true; // a move starts over anyway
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
                            // Writing here failed (a full disk, a locked file), so no part is kept. The stream is
                            // closed first, or the delete would fail.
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
                        // Stamped on the open file after the flush. By path it takes an open, a set and a close, about
                        // 23 ms a file on a share over VPN (PLAN.md 7.1).
                        try
                        {
                            await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            // The time of the bytes read, not of the old list. If the server gives none, the copy's
                            // time stays.
                            DateTime changed = before?.Changed ?? entry.Changed;
                            if (changed != DateTime.MinValue)
                            {
                                File.SetLastWriteTimeUtc(partStream.SafeFileHandle, changed);
                            }

                            if (work == FileWork.Move)
                            {
                                // It must be on the disk before the original is removed (PLAN.md 7.1).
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

            // A source that shrank, grew or was replaced means the part is not whole. But one that only grew, with the
            // start size all written (a log), is kept. A move keeps a changed original, so it then never replaces a
            // file here, but if the original is gone, this is the only copy. A made-up file that now states another
            // size is ordinary after all.
            SftpFileAttributes? now = await (looked ?? RemoteAttributesAsync(remotePath)).ConfigureAwait(false);
            (long Size, DateTime Changed)? after = now is null ? null : ((long)now.Size, now.LastWriteTimeUtc);
            if (batch.ForEdit && now is not null)
            {
                batch.FetchedPermissions = RemoteFiles.Permissions(now);
            }

            bool oneSize = madeUp && before?.Size == after?.Size;

            // With exactly the bytes it states, it may still be an ordinary file, so its time counts too.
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
            // The download took a while, so check again right before it is put in place.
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
            // A leftover part is not the copy's failure.
        }
    }

    /// <summary>A part that a failure or a Stop left, cut from this source, or a whole one that could not be put in place.</summary>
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
    /// Compares 16 pieces of 64 KiB across the part. Size and time are not enough (files from one archive share a time,
    /// and a newer version can keep the old one), nor the two ends (images can share a start and padding).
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
            // The part has the access rules of the file it replaces, which may not let the user read it.
            return false;
        }

        await using (here)
        {
            await using SftpFileStream there = await OpenSourceAsync(remotePath).ConfigureAwait(false);
            there.MaxReadAhead = 1; // only pieces of it are read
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
    /// Keeps a part that has bytes, for a later attempt to continue. An empty one is deleted, so a refused download
    /// leaves nothing behind.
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
            // The next attempt on this name deletes it.
        }

        return false;
    }

    /// <summary>Marks the part with the source's time, so the next attempt knows it (PLAN.md 7.1).</summary>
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

    /// <summary>A Windows server answers a locked file with a bare "Failure", so the reason says what that may mean.</summary>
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
    /// A server that stopped answering is not waited for: that would take another minute, and the file goes with its
    /// channel.
    /// </summary>
    /// <param name="asked">Called once the close is sent, before the answer.</param>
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
