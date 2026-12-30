using System.Diagnostics;
using System.IO;

namespace Ssh.App;

// Copies and moves on this PC: the part's name, putting it in place, and removing a moved folder.
public sealed partial class CopyQueue
{
    private const int ErrorAccessDenied = 5;

    private const int ErrorSharingViolation = 32;

    private static string ResolveLocalFolder(Batch batch, string folder)
    {
        if (batch.ResolvedLocalFolders.TryGetValue(folder, out string? known))
        {
            return known;
        }

        string resolved = LocalCopy.FinalPath(folder);
        batch.ResolvedLocalFolders[folder] = resolved;
        return resolved;
    }

    /// <summary>
    /// A new name whose part has the item's own name: every route deletes that name first, so the original would be
    /// lost. Checked for any folders, because one folder can have two paths that resolve differently (a bind mount, a
    /// share of this PC).
    /// </summary>
    private static bool IsOwnPartName(CopyItem item, Batch batch)
    {
        if (item.ToName is not { } newName ||
            item.Entry.Kind == FileKind.Folder ||
            !string.Equals(newName + ".shh-part", item.Entry.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        batch.Skipped.Add(new CopyProblem(item.Entry.Name, "the copy itself uses that name"));
        return true;
    }

    private static bool GuardOnThisPc(CopyItem item, Batch batch)
    {
        string from = ResolveLocalFolder(batch, item.FromFolder);
        string to = ResolveLocalFolder(batch, item.ToFolder);
        string newName = item.ToName ?? item.Entry.Name;
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(newName, item.Entry.Name, StringComparison.OrdinalIgnoreCase))
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "the same folder"));
            return false;
        }

        string source = Path.TrimEndingDirectorySeparator(Path.Combine(from, item.Entry.Name));
        string target = Path.TrimEndingDirectorySeparator(Path.Combine(to, newName));
        if (string.Equals(target, source, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "into itself"));
            return false;
        }

        return true;
    }

    private async Task CopyOnThisPcAsync(
        CopyItem item,
        Batch batch,
        CancellationToken askToken,
        bool? overwriteDecision = null,
        bool keepOriginal = false)
    {
        bool moveByCopy = item.Work == FileWork.Move;
        string sourcePath = Path.Combine(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (entry.Kind == FileKind.Link)
        {
            if (moveByCopy)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "a link"));
                return;
            }

            FileSystemInfo info = new FileInfo(sourcePath);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "a link to a folder"));
                return;
            }

            if (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo targetFile)
            {
                entry = entry with { Kind = FileKind.File, Size = targetFile.Length, Changed = targetFile.LastWriteTimeUtc };
                sourcePath = targetFile.FullName;
            }
            else
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
                return;
            }
        }

        if (entry.Kind == FileKind.Other)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
            return;
        }

        if (entry.Kind == FileKind.Folder)
        {
            if (_stopped)
            {
                return;
            }

            string folderName = item.ToName ?? entry.Name;
            if (FileNames.WindowsProblem(folderName) is { } folderProblem)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, folderProblem));
                return;
            }

            string target = Path.Combine(item.ToFolder, folderName);
            if (File.Exists(target))
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            bool made = !Directory.Exists(target);
            if (made)
            {
                if (_stopped)
                {
                    return;
                }

                NoteMade();
                Directory.CreateDirectory(target);
            }

            IReadOnlyList<FileEntry> children = await here.ListAsync(sourcePath, askToken).ConfigureAwait(false);
            if (!await CopyChildrenAsync(
                children,
                batch,
                item.Seen,
                child => new CopyItem(CopyDirection.OnThisPc, sourcePath, child, target, null, item.Overwrite, item.Work, item.Ask),
                askToken).ConfigureAwait(false))
            {
                return;
            }

            batch.AddFolder(made && !moveByCopy, moved: moveByCopy && await RemoveMovedFolderAsync(sourcePath, made ? null : target, entry, batch).ConfigureAwait(false));
            return;
        }

        if (_stopped)
        {
            return;
        }

        string fileName = item.ToName ?? entry.Name;
        if (FileNames.WindowsProblem(fileName) is { } problem)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, problem));
            return;
        }

        string destination = Path.Combine(item.ToFolder, fileName);
        if (Directory.Exists(destination))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        if (batch.Written.Contains(destination) || !batch.Claims.TryClaim(destination, sourcePath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        (long Size, DateTime Changed)? before = LocalSource(sourcePath);
        bool overwriteThis = overwriteDecision ?? item.Overwrite;
        string there = fileName;
        (long Size, DateTime Changed)? old = overwriteDecision is not null && File.Exists(destination) ? SeenHere(destination) : null;
        NoteThere(File.Exists(destination));
        if (overwriteDecision is null && File.Exists(destination))
        {
            (long sizeThere, DateTime changedThere) = SeenHere(destination);
            ExistingDecision existing = await DecideExistingAsync(
                fileName,
                item.ToFolder,
                sizeThere,
                changedThere,
                pathThere: null,
                entry,
                () => Task.FromResult(before),
                sourcePath: null,
                overwriteThis,
                item.Ask,
                batch,
                askToken).ConfigureAwait(false);
            if (existing.Stop)
            {
                return;
            }

            if (existing.Skip is { } skip)
            {
                batch.Skipped.Add(skip);
                return;
            }

            overwriteThis = existing.Overwrite;
            there = existing.Name;
            old = (sizeThere, changedThere);
        }

        if (overwriteThis)
        {
            RefuseReadOnly(destination, there);
        }

        string part = destination + ".shh-part";
        DeleteLocalPart(part);
        bool rulesKept = true;
        LocalCopy.OldRules? rules = overwriteThis ? LocalCopy.RulesOf(destination, write: true, out rulesKept) : null;
        long total = before?.Size ?? entry.Size;
        ConfirmingProgress progress = ProgressFor(entry.Name, item.ToFolder, total, item.Work);
        bool copied;
        try
        {
            (copied, bool rulesSet) = await LocalCopy.CopyAsync(
                sourcePath,
                part,
                rules,
                done =>
                {
                    progress.Report(done);
                    return !_stopped;
                }).ConfigureAwait(false);
            rulesKept &= rulesSet;
        }
        catch
        {
            DeleteLocalPart(part);
            throw;
        }

        if (!copied || _stopped)
        {
            DeleteLocalPart(part);
            return;
        }

        (long Size, DateTime Changed)? after = LocalSource(sourcePath);
        var partInfo = new FileInfo(part);
        if (before is not { } start || after is not { } now ||
            start.Size != now.Size || start.Changed != now.Changed ||
            !partInfo.Exists || partInfo.Length != start.Size)
        {
            DeleteLocalPart(part);
            batch.Failed.Add(new CopyProblem(entry.Name, "it changed during the copy"));
            return;
        }

        try
        {
            // The copy took a while, so check again before it is put in place.
            await EnsureAsSeenAsync(item.Seen, remote: false, destination, askToken).ConfigureAwait(false);
            if (Directory.Exists(destination) || (!overwriteThis && File.Exists(destination)))
            {
                DeleteLocalPart(part);
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            // It must be on the disk before the original is removed (PLAN.md 7.1).
            if (!await PutInPlaceAsync(part, destination, overwriteThis, there, mayStay: false, flush: moveByCopy && !keepOriginal, item.Seen, old, batch, askToken).ConfigureAwait(false))
            {
                DeleteLocalPart(part);
                return;
            }

            batch.Written.Add(destination);
            if (!rulesKept)
            {
                batch.Failed.Add(new CopyProblem(there, RulesNotKept));
            }
        }
        catch (PartStaysException)
        {
            throw;
        }
        catch
        {
            DeleteLocalPart(part);
            throw;
        }

        if (moveByCopy)
        {
            if (keepOriginal)
            {
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                batch.AddCopied();
                return;
            }

            if (await MoveLocalSourceAfterCopy(sourcePath, entry, before, destination, batch).ConfigureAwait(false))
            {
                batch.AddMoved();
            }
            else
            {
                batch.AddCopied();
            }

            return;
        }

        batch.AddCopied();
    }

    private async Task MoveOnThisPcAsync(CopyItem item, Batch batch, CancellationToken askToken)
    {
        string sourcePath = Path.Combine(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        FileKind kind = LocalFiles.Entry(sourcePath)?.Kind ?? entry.Kind;
        if (kind == FileKind.Folder)
        {
            string folderName = item.ToName ?? entry.Name;
            if (FileNames.WindowsProblem(folderName) is { } folderProblem)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, folderProblem));
                return;
            }

            string destination = Path.Combine(item.ToFolder, folderName);
            if (Directory.Exists(destination))
            {
                IReadOnlyList<FileEntry> children = await here.ListAsync(sourcePath, askToken).ConfigureAwait(false);
                if (!await CopyChildrenAsync(
                    children,
                    batch,
                    item.Seen,
                    child => new CopyItem(CopyDirection.OnThisPc, sourcePath, child, destination, null, item.Overwrite, FileWork.Move, item.Ask),
                    askToken).ConfigureAwait(false))
                {
                    return;
                }

                batch.AddFolder(copied: false, moved: await RemoveMovedFolderAsync(sourcePath, destination, entry, batch).ConfigureAwait(false));
                return;
            }

            if (LocalFiles.Entry(destination) is not null || File.Exists(destination))
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            if (_stopped)
            {
                return;
            }

            if (!batch.Filter.IsEmpty || item.Last?.Inside is not null)
            {
                Directory.CreateDirectory(destination);
                IReadOnlyList<FileEntry> children = await here.ListAsync(sourcePath, askToken).ConfigureAwait(false);
                if (!await CopyChildrenAsync(
                    children,
                    batch,
                    item.Seen,
                    child => new CopyItem(CopyDirection.OnThisPc, sourcePath, child, destination, null, item.Overwrite, FileWork.Move, item.Ask),
                    askToken).ConfigureAwait(false))
                {
                    return;
                }

                batch.AddFolder(copied: false, moved: RemoveLocalFolder(sourcePath, entry, batch));
                return;
            }

            if (LocalCopy.TryMove(sourcePath, destination, replace: false))
            {
                batch.Written.Add(destination);
                batch.AddRenamedFolder();
                return;
            }

            await CopyOnThisPcAsync(item with { Work = FileWork.Move }, batch, askToken, overwriteDecision: false).ConfigureAwait(false);
            return;
        }

        string fileName = item.ToName ?? entry.Name;
        if (FileNames.WindowsProblem(fileName) is { } nameProblem)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, nameProblem));
            return;
        }

        if (_stopped)
        {
            return;
        }

        string target = Path.Combine(item.ToFolder, fileName);
        if (Directory.Exists(target))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        if (batch.Written.Contains(target) || !batch.Claims.TryClaim(target, sourcePath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        bool destinationExists = LocalFiles.Entry(target) is not null;
        NoteThere(destinationExists);
        (long Size, DateTime Changed)? old = null;
        bool overwriteThis = item.Overwrite;
        if (destinationExists)
        {
            (long sizeThere, DateTime changedThere) = SeenHere(target);
            ExistingDecision decision = await DecideExistingAsync(
                fileName,
                item.ToFolder,
                sizeThere,
                changedThere,
                pathThere: null,
                entry,
                () => Task.FromResult(LocalSource(sourcePath)),
                sourcePath: null,
                overwriteThis,
                item.Ask,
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
            old = (sizeThere, changedThere);
            FailsAs(decision.Name);
        }

        if (_stopped)
        {
            return;
        }

        try
        {
            if (await MoveInPlaceAsync(sourcePath, target, overwriteThis, old, batch).ConfigureAwait(false) is not { } renamed)
            {
                return;
            }

            if (renamed)
            {
                batch.Written.Add(target);
                batch.AddMoved();
                return;
            }
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == ErrorSharingViolation)
        {
            // The original is open in a program. (For the target file Windows says "access denied".)
            FailsOfSource();
            throw;
        }
        catch (IOException) when (!LocalCopy.MayGo(sourcePath))
        {
            // Windows says "access denied" about the original too.
            FailsOfSource();
            throw;
        }

        FailsAs(null);
        bool keepOriginal = false;
        if (destinationExists)
        {
            LocalSameFile same = CheckLocalSameFile(sourcePath, target);
            if (same == LocalSameFile.Same)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                return;
            }

            keepOriginal = same == LocalSameFile.Unknown;
        }

        await CopyOnThisPcAsync(
            item with { Work = FileWork.Move },
            batch,
            askToken,
            overwriteDecision: overwriteThis,
            keepOriginal: keepOriginal).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes an empty folder moved on this PC. After a move into an existing folder it goes only if the two are known
    /// to differ, as a share of this PC can lead to the same folder.
    /// </summary>
    private static async Task<bool> RemoveMovedFolderAsync(string original, string? wasThere, FileEntry entry, Batch batch) =>
        Directory.Exists(original) && !Directory.EnumerateFileSystemEntries(original).Any() &&
        (wasThere is null || MayRemoveMovedFolder(
            await IsOneFolderAsync(wasThere, name => Task.FromResult(File.Exists(Path.Combine(original, name)))).ConfigureAwait(false),
            entry,
            batch)) &&
        RemoveLocalFolder(original, entry, batch);

    private enum LocalSameFile
    {
        Different,
        Same,
        Unknown,
    }

    private static LocalSameFile CheckLocalSameFile(string source, string destination)
    {
        try
        {
            using (var first = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LocalSameFile.Unknown;
        }

        FileStream held;
        try
        {
            held = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LocalSameFile.Unknown;
        }

        try
        {
            try
            {
                using var again = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                return LocalSameFile.Different;
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == ErrorSharingViolation)
            {
                return LocalSameFile.Same;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return LocalSameFile.Unknown;
            }
        }
        finally
        {
            held.Dispose();
        }
    }

    /// <summary>Windows cannot replace a read-only file, so fail before the first byte.</summary>
    private static void RefuseReadOnly(string destination, string there)
    {
        if (SafeFile.IsReadOnly(destination))
        {
            FailsAs(there);
            throw new IOException("it is read-only");
        }
    }

    /// <summary>The part must not be removed: it is whole and the next copy only renames it, or it is another copy's.</summary>
    private sealed class PartStaysException(string message) : IOException(message);

    /// <summary>
    /// Gives a finished part the file's name. A virus scanner, sync tool or editor may briefly hold the part or old
    /// file, so it retries for up to a second. After one file waits in vain the batch stops waiting, or a full folder
    /// would take a second per file. Other refusals are final, as is a file that appeared where none was.
    /// </summary>
    /// <param name="there">The old file's name, for failures.</param>
    /// <param name="mayStay">Leave the part for the next copy if the wait fails (PLAN.md 7.1).</param>
    /// <param name="flush">Write the bytes to disk first.</param>
    /// <param name="old">The old file's size and time when replacing was decided; null if there was none.</param>
    /// <returns>False if stopped while waiting; the part is still there.</returns>
    private async Task<bool> PutInPlaceAsync(string part, string destination, bool overwrite, string there, bool mayStay, bool flush, SeenThere? seen, (long Size, DateTime Changed)? old, Batch batch, CancellationToken askToken)
    {
        FailsAs(overwrite ? there : null);
        var waited = Stopwatch.StartNew();
        (long Size, DateTime Changed)? whole = null;
        bool atOnce = false;
        while (true)
        {
            bool held = true;
            try
            {
                if (flush)
                {
                    LocalCopy.FlushToDisk(part);
                }

                File.Move(part, destination, overwrite);
                FailsAs(null);
                return true;
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == ErrorSharingViolation)
            {
            }
            catch (UnauthorizedAccessException) when (overwrite && ((held = LocalCopy.IsOpenElsewhere(destination)) || !atOnce))
            {
                // It may have been closed just now, so try once more without waiting.
            }

            atOnce = !held;
            if (held)
            {
                if (batch.HeldInVain || waited.Elapsed >= SafeFile.HeldFileWait)
                {
                    batch.HeldInVain = true;
                    throw mayStay ? new PartStaysException(OpenElsewhere) : new IOException(OpenElsewhere);
                }

                whole ??= LocalSource(part);
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                if (LocalSource(part) != whole)
                {
                    // Another tab copies to this name too and has started its own part meanwhile.
                    throw new PartStaysException(ChangedMeanwhile);
                }

                if (_stopped)
                {
                    return false;
                }
            }

            // The program that had it open may have saved it since we decided.
            await EnsureAsSeenAsync(seen, remote: false, destination, askToken).ConfigureAwait(false);
            if (old is { } decided && HasChanged(destination, decided))
            {
                throw mayStay ? new PartStaysException(ChangedMeanwhile) : new IOException(ChangedMeanwhile);
            }
        }
    }

    /// <summary>
    /// <see cref="LocalCopy.TryMove"/>, retried like <see cref="PutInPlaceAsync"/> while the old file is open
    /// elsewhere; null if stopped while waiting.
    /// </summary>
    /// <param name="old">The old file's size and time when replacing was decided; null if there was none.</param>
    private async Task<bool?> MoveInPlaceAsync(string source, string target, bool overwrite, (long Size, DateTime Changed)? old, Batch batch)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return LocalCopy.TryMove(source, target, overwrite);
            }
            catch (IOException ex) when (overwrite && old is not null && (ex.HResult & 0xFFFF) == ErrorAccessDenied &&
                LocalCopy.MayGo(source) && LocalCopy.IsOpenElsewhere(target))
            {
                if (batch.HeldInVain || waited.Elapsed >= SafeFile.HeldFileWait)
                {
                    batch.HeldInVain = true;
                    throw new IOException(OpenElsewhere);
                }
            }

            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
            if (_stopped)
            {
                return null;
            }

            // The program that had it open may have saved it since we decided.
            if (old is { } decided && HasChanged(target, decided))
            {
                throw new IOException(ChangedMeanwhile);
            }
        }
    }

    /// <summary>A vanished file counts as unchanged, as nothing is lost by replacing it.</summary>
    private static bool HasChanged(string file, (long Size, DateTime Changed) seen)
    {
        try
        {
            return File.Exists(file) && SeenHere(file) != seen;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void DeleteLocalPart(string part)
    {
        try
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(part);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }

            bool link = (attributes & FileAttributes.ReparsePoint) != 0;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                // A link to a folder is a folder here, and Directory.Delete takes the link only, never its target.
                // It is never recursive, so a folder with something in it stays, and a read-only folder keeps its mark.
                Directory.Delete(part);
                return;
            }

            if (!link && (attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(part, attributes & ~FileAttributes.ReadOnly);
            }

            File.Delete(part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of this item's part.
        }
    }
}
