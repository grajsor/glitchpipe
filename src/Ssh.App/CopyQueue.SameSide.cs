using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

public sealed partial class CopyQueue
{
    private const long ServerCopyBlock = 16L * 1024 * 1024;
    // SSH.NET spells modes as the decimal digits of the octal mode (0644 -> 644).
    private const int PrivateFileMode = 600;
    private const int PermissionMask = 1000;
    private const int SetGidBit = 2000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const string ShortWriteMessage = "the server wrote less than it was asked to";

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
    /// A new name whose part file has the item's own name: every route deletes
    /// what has that name before it copies, so the original would go. Asked
    /// whatever the two folders are, since one folder can have two names that do
    /// not resolve to the same path (a bind mount, a share of this PC).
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
            if (!await CopyAllAsync(
                ChildItems(children, batch, item.Seen, child => new CopyItem(CopyDirection.OnThisPc, sourcePath, child, target, null, item.Overwrite, item.Work, item.Ask)),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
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
            // The copy took its time: once more, right before it is put in place.
            await EnsureAsSeenAsync(item.Seen, remote: false, destination, askToken).ConfigureAwait(false);
            if (Directory.Exists(destination) || (!overwriteThis && File.Exists(destination)))
            {
                DeleteLocalPart(part);
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            // On the disk before the original is removed (PLAN.md 7.1).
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

            if (MoveLocalSourceAfterCopy(sourcePath, entry, before, destination, batch))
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
                if (!await CopyAllAsync(
                    ChildItems(children, batch, item.Seen, child => new CopyItem(CopyDirection.OnThisPc, sourcePath, child, destination, null, item.Overwrite, FileWork.Move, item.Ask)),
                    batch,
                    askToken).ConfigureAwait(false) || _stopped)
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
                if (!await CopyAllAsync(
                    ChildItems(children, batch, item.Seen, child => new CopyItem(CopyDirection.OnThisPc, sourcePath, child, destination, null, item.Overwrite, FileWork.Move, item.Ask)),
                    batch,
                    askToken).ConfigureAwait(false) || _stopped)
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
            // The original is open in a program. For the file there Windows says "access denied".
            FailsOfSource();
            throw;
        }
        catch (IOException) when (!LocalCopy.MayGo(sourcePath))
        {
            // "Access denied" is said of the original too.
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
    /// Takes away the original of a folder moved on this PC, when nothing is left in it. One moved into a folder that
    /// was there goes only when the two are known to be two: a share of this PC is another way to the same folder.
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

    private static bool MoveLocalSourceAfterCopy(string sourcePath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        (long Size, DateTime Changed)? after = LocalSource(sourcePath);
        var copied = new FileInfo(destination);
        if (before is not { } start || after is not { } now ||
            start.Size != now.Size || start.Changed != now.Changed ||
            !copied.Exists || copied.Length != start.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return false;
        }

        try
        {
            File.Delete(sourcePath);
            return true;
        }
        catch (Exception ex)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, $"copied, but the original could not be removed: {OneLine(ex.Message)}"));
            return false;
        }
    }

    /// <summary>Windows replaces no file that is read-only: said before the first byte comes, not after the last.</summary>
    private static void RefuseReadOnly(string destination, string there)
    {
        if (SafeFile.IsReadOnly(destination))
        {
            FailsAs(there);
            throw new IOException("it is read-only");
        }
    }

    /// <summary>A part was not put in place, and is not to be removed: it is whole, and the next copy only gives it its name, or it is another copy's.</summary>
    private sealed class PartStaysException(string message) : IOException(message);

    /// <summary>
    /// Gives a finished part the file's name here. Another program can have the part open at that moment, or the old file (a
    /// virus scanner, a sync tool, an editor): that often passes soon, so it is tried again for up to a second. After one
    /// file that waited in vain the rest of the batch does not wait, or a folder full of them would take a second each.
    /// Any other refusal is final, and so is a file that came where none was.
    /// </summary>
    /// <param name="there">The old file's name, for what fails.</param>
    /// <param name="mayStay">Whether the part is of use to the next copy: it is left there when it waited in vain (PLAN.md 7.1).</param>
    /// <param name="flush">The bytes are written to the disk first.</param>
    /// <param name="old">Size and time of the old file when it was decided to replace it; null when there was none.</param>
    /// <returns>False when it was stopped while it waited: the part is still there.</returns>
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
                // Who had it open can have closed it between the two: then once more, without a wait.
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
                    // Another tab copies to this name too, and has begun its own part meanwhile.
                    throw new PartStaysException(ChangedMeanwhile);
                }

                if (_stopped)
                {
                    return false;
                }
            }

            // Who had it open can have saved it: it was decided about the file before.
            await EnsureAsSeenAsync(seen, remote: false, destination, askToken).ConfigureAwait(false);
            if (old is { } decided && HasChanged(destination, decided))
            {
                throw mayStay ? new PartStaysException(ChangedMeanwhile) : new IOException(ChangedMeanwhile);
            }
        }
    }

    /// <summary>
    /// <see cref="LocalCopy.TryMove"/>, tried again as <see cref="PutInPlaceAsync"/> does while another program has the old
    /// file open; null when it was stopped while it waited.
    /// </summary>
    /// <param name="old">Size and time of the old file when it was decided to replace it; null when there was none.</param>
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

            // Who had it open can have saved it: it was decided about the file before.
            if (old is { } decided && HasChanged(target, decided))
            {
                throw new IOException(ChangedMeanwhile);
            }
        }
    }

    /// <summary>One that is gone has not: nothing is lost when the new one takes its place.</summary>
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

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                File.Delete(part);
                return;
            }

            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(part, attributes & ~FileAttributes.ReadOnly);
            }

            File.Delete(part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of this item's part.
        }
    }

    private async Task<string> ResolveServerFolderAsync(Batch batch, string folder)
    {
        if (batch.ResolvedFolders.TryGetValue(folder, out string? known))
        {
            return known;
        }

        string resolved = await Channel().ResolvePathAsync(folder, CancellationToken.None).ConfigureAwait(false);
        batch.ResolvedFolders[folder] = resolved;
        return resolved;
    }

    /// <summary>A server on Windows (<c>/C:/…</c>) ignores case in paths and may answer with the case that was typed.</summary>
    internal static StringComparison ServerPathCase(string path) =>
        path.Length > 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>Whether two names that differ only in case are one name in this folder: here, and on a Windows server.</summary>
    internal static bool IgnoresCase(bool local, string folder) => local || ServerPathCase(folder) == StringComparison.OrdinalIgnoreCase;

    private async Task<bool> GuardOnServerAsync(CopyItem item, Batch batch)
    {
        string from = await ResolveServerFolderAsync(batch, item.FromFolder).ConfigureAwait(false);
        string to = await ResolveServerFolderAsync(batch, item.ToFolder).ConfigureAwait(false);
        string newName = item.ToName ?? item.Entry.Name;
        StringComparison paths = ServerPathCase(from);
        if (string.Equals(from, to, paths) &&
            string.Equals(newName, item.Entry.Name, StringComparison.OrdinalIgnoreCase))
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "the same folder"));
            return false;
        }

        string source = _server.Join(from, item.Entry.Name);
        string target = _server.Join(to, newName);
        if (string.Equals(target, source, paths) ||
            target.StartsWith(source + "/", paths))
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "into itself"));
            return false;
        }

        return true;
    }

    private async Task MoveOnServerAsync(CopyItem item, Batch batch, CancellationToken askToken)
    {
        string sourcePath = _server.Join(item.FromFolder, item.Entry.Name);
        string name = item.ToName ?? item.Entry.Name;
        string destination = _server.Join(item.ToFolder, name);
        FileKind kind = await FreshKindAsync(item).ConfigureAwait(false);
        if (kind == FileKind.Other)
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "not a file"));
            return;
        }

        if (kind == FileKind.Folder)
        {
            SftpFileAttributes? existing = await RemoteAttributesAsync(destination).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!existing.IsDirectory)
                {
                    batch.Skipped.Add(new CopyProblem(item.Entry.Name, "already there"));
                    return;
                }

                if (!await MoveServerFolderChildrenAsync(item, sourcePath, destination, batch, askToken).ConfigureAwait(false) || _stopped)
                {
                    return;
                }

                batch.AddFolder(copied: false, moved: await RemoveRemoteFolderAsync(sourcePath, item.Entry, batch).ConfigureAwait(false));
                return;
            }

            if (!batch.Filter.IsEmpty || item.Last?.Inside is not null)
            {
                if (_stopped)
                {
                    return;
                }

                SftpFileAttributes source = await Channel().GetAttributesAsync(sourcePath, CancellationToken.None).ConfigureAwait(false);
                await CreateServerFolderAsync(destination, source).ConfigureAwait(false);
                if (!await MoveServerFolderChildrenAsync(item, sourcePath, destination, batch, askToken).ConfigureAwait(false) || _stopped)
                {
                    return;
                }

                await FinishServerFolderAsync(destination, source, batch).ConfigureAwait(false);
                batch.AddFolder(copied: false, moved: await RemoveRemoteFolderAsync(sourcePath, item.Entry, batch).ConfigureAwait(false));
                return;
            }

            try
            {
                await Channel().RenameFileAsync(sourcePath, destination, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException first)
            {
                try
                {
                    if (await RenameAfterPermissionDeniedAsync(sourcePath, destination, first).ConfigureAwait(false))
                    {
                        await RenamedOnServerAsync(sourcePath, destination, batch, folder: true).ConfigureAwait(false);
                    }
                }
                catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
                {
                    await CopyOnServerAsync(item with { ByCopy = true }, batch, askToken).ConfigureAwait(false);
                }

                return;
            }
            catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
            {
                await CopyOnServerAsync(item with { ByCopy = true }, batch, askToken).ConfigureAwait(false);
                return;
            }

            await RenamedOnServerAsync(sourcePath, destination, batch, folder: true).ConfigureAwait(false);
            return;
        }

        if (batch.ServerWritten.Contains(destination) || !batch.ServerClaims.TryClaim(destination, sourcePath))
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "already there"));
            return;
        }

        SftpFileAttributes? found = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        NoteThere(found is not null);
        if (found is not null)
        {
            (SftpFileAttributes there, string? written) = await BehindLinkAsync(destination, found).ConfigureAwait(false);
            if (there.IsDirectory)
            {
                batch.Skipped.Add(new CopyProblem(item.Entry.Name, "already there"));
                return;
            }

            if (!there.IsRegularFile && !there.IsSymbolicLink)
            {
                batch.Skipped.Add(new CopyProblem(item.Entry.Name, "not a file"));
                return;
            }

            ExistingDecision decision = await DecideExistingAsync(
                name,
                item.ToFolder,
                (long)there.Size,
                there.LastWriteTimeUtc,
                written ?? destination,
                item.Entry,
                () => item.JustListed || kind == FileKind.Link ? NotAsked : RemoteSourceAsync(sourcePath),
                sourcePath,
                item.Overwrite,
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

            // A refusal is not of the file there: a rename asks for the right to the two folders.
            try
            {
                Channel().RenameFile(sourcePath, destination, isPosix: true);
            }
            catch (Exception ex) when (ex is NotSupportedException or SftpException { StatusCode: StatusCode.OperationUnsupported })
            {
                await CopyOnServerAsync(item with { ByCopy = true, Overwrite = true, Ask = false }, batch, askToken).ConfigureAwait(false);
                return;
            }
            catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
            {
                await CopyOnServerAsync(item with { ByCopy = true, Overwrite = true, Ask = false }, batch, askToken).ConfigureAwait(false);
                return;
            }

            await RenamedOnServerAsync(sourcePath, destination, batch).ConfigureAwait(false);
            return;
        }

        long asked = Environment.TickCount64;
        try
        {
            await Channel().RenameFileAsync(sourcePath, destination, CancellationToken.None).ConfigureAwait(false);
            if (item.Entry.Size > SmallFile)
            {
                Interlocked.Exchange(ref _quickRename, Environment.TickCount64 - asked < 1000 ? Math.Max(item.Entry.Size, Interlocked.Read(ref _quickRename)) : 0);
            }
        }
        catch (SftpPermissionDeniedException first)
        {
            if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is not null)
            {
                ExceptionDispatchInfo.Capture(first).Throw();
            }

            try
            {
                Channel().RenameFile(sourcePath, destination, isPosix: true);
            }
            catch (Exception ex) when (ex is NotSupportedException or SftpException { StatusCode: StatusCode.OperationUnsupported })
            {
                ExceptionDispatchInfo.Capture(first).Throw();
            }
            catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
            {
                await CopyOnServerAsync(item with { ByCopy = true }, batch, askToken).ConfigureAwait(false);
                return;
            }

            await RenamedOnServerAsync(sourcePath, destination, batch).ConfigureAwait(false);
            return;
        }
        catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
        {
            await CopyOnServerAsync(item with { ByCopy = true }, batch, askToken).ConfigureAwait(false);
            return;
        }

        await RenamedOnServerAsync(sourcePath, destination, batch).ConfigureAwait(false);
    }

    private async Task RenamedOnServerAsync(string sourcePath, string destination, Batch batch, bool folder = false)
    {
        if (_continued.HasHalf)
        {
            _continued.MoveMarks(
                await RealPathAsync(sourcePath, batch).ConfigureAwait(false),
                await RealPathAsync(destination, batch).ConfigureAwait(false));
        }

        batch.ServerWritten.Add(destination);
        if (folder)
        {
            batch.AddRenamedFolder();
        }
        else
        {
            batch.AddMoved();
        }
    }

    private async Task<bool> MoveServerFolderChildrenAsync(CopyItem item, string sourcePath, string destination, Batch batch, CancellationToken askToken)
    {
        IReadOnlyList<FileEntry> children = await _server.ListAsync(sourcePath, Channel(), askToken).ConfigureAwait(false);
        var childItems = new List<CopyItem>(children.Count);
        foreach ((FileEntry child, LastTime? last) in ToCopy(children))
        {
            if (!batch.Filter.Takes(child.Name, child.Kind == FileKind.Folder))
            {
                batch.AddLeftOut();
                continue;
            }

            childItems.Add(new CopyItem(CopyDirection.OnServer, sourcePath, child, destination, null, item.Overwrite, FileWork.Move, item.Ask) { JustListed = true, Within = item.Inside, Last = last });
        }

        return await CopyAllAsync(childItems, batch, askToken).ConfigureAwait(false);
    }

    /// <summary>One posix rename after a plain rename was refused for permission; false means the first refusal stands.</summary>
    private async Task<bool> RenameAfterPermissionDeniedAsync(string sourcePath, string destination, SftpPermissionDeniedException first)
    {
        if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is not null)
        {
            ExceptionDispatchInfo.Capture(first).Throw();
            return false;
        }

        try
        {
            Channel().RenameFile(sourcePath, destination, isPosix: true);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or SftpException { StatusCode: StatusCode.OperationUnsupported })
        {
            ExceptionDispatchInfo.Capture(first).Throw();
            return false;
        }
    }

    private async Task CopyOnServerAsync(CopyItem item, Batch batch, CancellationToken askToken)
    {
        if (InLane.Value && item.Entry.Size > SmallFile)
        {
            // The server would not rename it, and nothing has changed: it is copied alone, after the small ones.
            throw new AskInOrderException();
        }

        bool moveByCopy = item.Work == FileWork.Move && item.ByCopy;
        string sourcePath = _server.Join(item.FromFolder, item.Entry.Name);
        FileEntry entry = item.Entry;
        if (moveByCopy && await FreshKindAsync(item).ConfigureAwait(false) == FileKind.Link)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "a link"));
            return;
        }

        if (entry.Kind == FileKind.Link)
        {
            if (moveByCopy)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "a link"));
                return;
            }

            if (await _server.ResolveLinkAsync(sourcePath, entry, problem => batch.Skipped.Add(problem), Channel()).ConfigureAwait(false) is not { } resolved)
            {
                return;
            }

            entry = resolved.Entry;
            sourcePath = resolved.Path;
        }

        if (entry.Kind == FileKind.Other)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
            return;
        }

        string destination = _server.Join(item.ToFolder, item.ToName ?? entry.Name);
        if (entry.Kind == FileKind.Folder)
        {
            await CopyServerFolderAsync(item, entry, sourcePath, destination, batch, askToken).ConfigureAwait(false);
        }
        else
        {
            await CopyServerFileAsync(item, entry, sourcePath, destination, batch, askToken).ConfigureAwait(false);
        }
    }

    private async Task CopyServerFolderAsync(CopyItem item, FileEntry entry, string sourcePath, string destination, Batch batch, CancellationToken askToken)
    {
        bool moveByCopy = item.Work == FileWork.Move && item.ByCopy;
        SftpFileAttributes? existing = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        if (existing is not null && !existing.IsDirectory)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        if (_stopped)
        {
            return;
        }

        SftpFileAttributes source = await Channel().GetAttributesAsync(sourcePath, CancellationToken.None).ConfigureAwait(false);
        bool created = existing is null;
        if (created)
        {
            NoteMade();
            await CreateServerFolderAsync(destination, source).ConfigureAwait(false);
        }

        IReadOnlyList<FileEntry> children = await _server.ListAsync(sourcePath, Channel(), askToken).ConfigureAwait(false);
        if (!await CopyAllAsync(
            ChildItems(children, batch, item.Seen, child => new CopyItem(CopyDirection.OnServer, sourcePath, child, destination, null, item.Overwrite, item.Work, item.Ask, null, moveByCopy)),
            batch,
            askToken).ConfigureAwait(false) || _stopped)
        {
            return;
        }

        if (created)
        {
            await FinishServerFolderAsync(destination, source, batch).ConfigureAwait(false);
        }

        batch.AddFolder(created && !moveByCopy, moved: moveByCopy && await RemoveRemoteFolderAsync(sourcePath, entry, batch).ConfigureAwait(false));
    }

    private async Task CreateServerFolderAsync(string destination, SftpFileAttributes source)
    {
        // Before its files arrive, and also when a copy stops halfway: no more
        // open than the source folder, but always open to its owner.
        short mode = (short)((ModeOf(source) % 100) + 700);
        await Channel().CreateDirectoryAsync(destination, mode, CancellationToken.None).ConfigureAwait(false);

        // A server may take no notice of the mode, never of more than that.
        SftpFileAttributes made = await Channel().GetAttributesAsync(destination, CancellationToken.None).ConfigureAwait(false);
        if ((Bits(ModeOf(made) % PermissionMask) & ~Bits(mode)) != 0)
        {
            SetFolder(destination, made, mode);
        }
    }

    /// <summary>A mode's bits, from its octal digits read as a decimal number.</summary>
    private static int Bits(int mode) => Convert.ToInt32(mode.ToString(CultureInfo.InvariantCulture), 8);

    private async Task FinishServerFolderAsync(string destination, SftpFileAttributes source, Batch batch)
    {
        SftpFileAttributes made = await Channel().GetAttributesAsync(destination, CancellationToken.None).ConfigureAwait(false);
        int mode = ModeOf(source) % PermissionMask;
        Stamp(made, source.LastWriteTimeUtc);
        try
        {
            SetFolder(destination, made, mode);
        }
        catch (SftpException ex) when (IsRefusal(ex))
        {
            // The time was refused, or the permissions: these it must have (FinishPartAsync).
            made = await Channel().GetAttributesAsync(destination, CancellationToken.None).ConfigureAwait(false);
            if (ModeOf(made) % PermissionMask != mode)
            {
                SetFolder(destination, made, mode);
            }

            batch.NoteTime(source.LastWriteTimeUtc == DateTime.MinValue);
        }

        batch.ServerWritten.Add(destination);
    }

    /// <summary>
    /// A new folder's mode, where it differs from what it has; the setgid bit the server gave it stays. SFTP cannot set
    /// a folder through an open handle, so it is done by name, right after the name was seen to be a folder.
    /// </summary>
    private void SetFolder(string path, SftpFileAttributes made, int mode)
    {
        if (!made.IsDirectory)
        {
            throw new IOException(ChangedOnServer);
        }

        made.SetPermissions((short)(made.IsGroupIDBitSet ? mode + SetGidBit : mode));
        Channel().SetAttributes(path, made);
    }

    private async Task CopyServerFileAsync(CopyItem item, FileEntry entry, string sourcePath, string destination, Batch batch, CancellationToken askToken)
    {
        bool moveByCopy = item.Work == FileWork.Move && item.ByCopy;
        if (batch.ServerWritten.Contains(destination) || !batch.ServerClaims.TryClaim(destination, sourcePath))
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
            return;
        }

        SftpFileAttributes source = await Channel().GetAttributesAsync(sourcePath, CancellationToken.None).ConfigureAwait(false);
        if (source.Size == 0 && IsMadeUp(sourcePath, 0))
        {
            // The server would copy its 0 bytes: an empty file, and no word of it.
            batch.Failed.Add(new CopyProblem(entry.Name, NoTrueSize));
            return;
        }

        long lookedAt = Environment.TickCount64;
        SftpFileAttributes? found = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        NoteThere(found is not null);
        bool keepOriginalUnknown = false;
        string name = entry.Name;
        string? written = destination;
        SftpFileAttributes? there = found;
        if (found is not null)
        {
            (there, written) = await BehindLinkAsync(destination, found).ConfigureAwait(false);
            if (there.IsDirectory)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return;
            }

            if (!there.IsRegularFile && !there.IsSymbolicLink)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "not a file"));
                return;
            }

            string resolvedSource = await Channel().ResolvePathAsync(sourcePath, CancellationToken.None).ConfigureAwait(false);
            string resolvedDestination = await Channel().ResolvePathAsync(destination, CancellationToken.None).ConfigureAwait(false);
            if (string.Equals(resolvedSource, resolvedDestination, StringComparison.Ordinal))
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                return;
            }

            ExistingDecision decision = await DecideExistingAsync(
                item.ToName ?? entry.Name,
                item.ToFolder,
                (long)there.Size,
                there.LastWriteTimeUtc,
                written ?? destination,
                entry,
                () => Task.FromResult<(long Size, DateTime Changed)?>(((long)source.Size, source.LastWriteTimeUtc)),
                sourcePath,
                item.Overwrite,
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

            if (_stopped)
            {
                return;
            }

            name = decision.Name;
            FailsAs(name);
        }

        using IDisposable? alone = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
        if (alone is null)
        {
            batch.Failed.Add(new CopyProblem(name, WrittenElsewhere));
            return;
        }

        if (found is not null)
        {
            if (moveByCopy)
            {
                if (found.IsSymbolicLink)
                {
                    keepOriginalUnknown = true;
                }
                else
                {
                    SameFolderProbe probe = await ProbeMoveOverExistingAsync(item, entry, destination, batch).ConfigureAwait(false);
                    if (probe == SameFolderProbe.SameFolder)
                    {
                        return;
                    }

                    keepOriginalUnknown = probe == SameFolderProbe.Unknown;
                }
            }
        }

        try
        {
            bool copied = found is null || there is null
                ? await CopyServerNewFileAsync(item, entry, sourcePath, source, destination, batch).ConfigureAwait(false)
                : await TellIfEmptiedAsync(
                    () => CopyServerExistingFileAsync(item, entry, sourcePath, source, destination, written, found, lookedAt, there, keepOriginalUnknown, batch),
                    written,
                    there,
                    batch).ConfigureAwait(false);
            if (!copied)
            {
                return;
            }
        }
        catch (ServerCopyChangedException)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, IsMadeUp(sourcePath, source.Size) ? NoTrueSize : "it changed during the copy"));
            return;
        }

        batch.ServerWritten.Add(destination);
        if (moveByCopy)
        {
            if (keepOriginalUnknown)
            {
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                batch.AddCopied();
                return;
            }

            if (await MoveServerSourceAfterCopyAsync(sourcePath, entry, source, destination, batch).ConfigureAwait(false))
            {
                await MarkWholeAsync(sourcePath, batch).ConfigureAwait(false);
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

    private async Task<bool> CopyServerNewFileAsync(CopyItem item, FileEntry entry, string sourcePath, SftpFileAttributes source, string destination, Batch batch)
    {
        string part = destination + ".shh-part";
        ServerTarget? target = null;
        try
        {
            target = await CreatePartAnewAsync(part).ConfigureAwait(false);
            SftpFileAttributes made = await AttributesOfAsync(target).ConfigureAwait(false);
            await SetAttributesAsync(target, made, PrivateFileMode).ConfigureAwait(false);
            await FillServerFileAsync(sourcePath, target, source, entry.Name, item.ToFolder, item.Work, inPlace: false).ConfigureAwait(false);
            if (_stopped)
            {
                target.Dispose();
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return false;
            }

            SftpFileAttributes filled = await FilledAsync(sourcePath, source, target).ConfigureAwait(false);
            bool timeKept = await FinishPartAsync(target, filled, (short)(ModeOf(source) % PermissionMask), source.LastWriteTimeUtc).ConfigureAwait(false);
            await target.CloseAsync().ConfigureAwait(false);
            await EnsureAsSeenAsync(item.Seen, remote: true, destination, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await Channel().RenameFileAsync(part, destination, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SshException ex) when (ex is not SftpPermissionDeniedException && !IsSilence(ex))
            {
                // As for an upload: one lstat says whether the name was taken meanwhile.
                if (await RemoteAttributesAsync(destination).ConfigureAwait(false) is null)
                {
                    throw;
                }

                await DeleteRemoteFileAsync(part).ConfigureAwait(false);
                batch.Skipped.Add(new CopyProblem(entry.Name, "already there"));
                return false;
            }

            batch.NoteTime(timeKept);
            await MarkLikeAsync(sourcePath, destination, batch).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            target?.Dispose();
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            throw;
        }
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
        // What has the part's name goes first, as for an upload (ReplaceExistingAsync).
        string part = destination + ".shh-part";
        bool byPart = !keepOriginalUnknown && !found.IsSymbolicLink;
        if (byPart)
        {
            (found, lookedAt) = await OldFileNowAsync(destination, found, lookedAt).ConfigureAwait(false);
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
        }

        // Writable at all, before the file there is changed.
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
                // In place, below.
            }
        }

        if (target is null)
        {
            return await CopyServerIntoExistingAsync(item, entry, sourcePath, source, destination, written, there, batch).ConfigureAwait(false);
        }

        try
        {
            SftpFileAttributes made = await AttributesOfAsync(target).ConfigureAwait(false);
            if (!await AdoptIdentityAsync(target, made, found).ConfigureAwait(false))
            {
                target.Dispose();
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return await CopyServerIntoExistingAsync(item, entry, sourcePath, source, destination, written, there, batch).ConfigureAwait(false);
            }

            await FillServerFileAsync(sourcePath, target, source, entry.Name, item.ToFolder, item.Work, inPlace: false).ConfigureAwait(false);
            if (_stopped)
            {
                target.Dispose();
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return false;
            }

            SftpFileAttributes filled = await FilledAsync(sourcePath, source, target).ConfigureAwait(false);
            bool timeKept = await FinishPartAsync(target, filled, await ModeNowAsync(destination, found, lookedAt).ConfigureAwait(false), source.LastWriteTimeUtc).ConfigureAwait(false);
            await target.CloseAsync().ConfigureAwait(false);
            await EnsureAsSeenAsync(item.Seen, remote: true, destination, CancellationToken.None).ConfigureAwait(false);
            try
            {
                Channel().RenameFile(part, destination, isPosix: true);
            }
            catch (Exception ex) when (ex is SftpPermissionDeniedException or NotSupportedException ||
                (ex is SftpException { StatusCode: StatusCode.OperationUnsupported }))
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return await CopyServerIntoExistingAsync(item, entry, sourcePath, source, destination, written, there, batch).ConfigureAwait(false);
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
    }

    /// <summary>A server file was copied whole from another: it is half only when that one was.</summary>
    private async Task MarkLikeAsync(string sourcePath, string destination, Batch batch)
    {
        if (_continued.HasHalf)
        {
            _continued.MarkLike(
                await RealPathAsync(sourcePath, batch).ConfigureAwait(false),
                await RealPathAsync(destination, batch).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Writes into the file that is there. A failure or a stop after the first byte leaves it half new, half old, and
    /// so does a source that changed meanwhile: the report says so, and the file is remembered as half.
    /// </summary>
    private async Task<bool> CopyServerIntoExistingAsync(CopyItem item, FileEntry entry, string sourcePath, SftpFileAttributes source, string destination, string? written, SftpFileAttributes there, Batch batch)
    {
        string named = written ?? destination;
        string real = await RealPathAsync(named, batch).ConfigureAwait(false);
        using ServerTarget target = await OpenSeenAsync(destination, named, written is null ? null : there, real).ConfigureAwait(false);
        bool wasHalf = _continued.IsHalf(real);
        var begun = new StrongBox<bool>();
        _continued.MarkHalf(real);
        try
        {
            await FillServerFileAsync(sourcePath, target, source, entry.Name, item.ToFolder, item.Work, inPlace: true, begun).ConfigureAwait(false);
            if (_stopped)
            {
                throw new OperationCanceledException("the copy was stopped");
            }

            SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
            if (after is null || after.Size != source.Size || after.LastWriteTimeUtc != source.LastWriteTimeUtc)
            {
                throw new ServerCopyChangedException();
            }

            await EnsureLengthAsync(target, there, source.Size).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (begun.Value && !await IsUntouchedAsync(ex, target, there).ConfigureAwait(false))
            {
                throw new IncompleteCopyException(ex, ex is ServerCopyChangedException ? SourceChanged : null);
            }

            if (!wasHalf)
            {
                _continued.MarkWhole(real);
            }

            throw;
        }

        batch.NoteTime(await StampAndCloseAsync(target, source.LastWriteTimeUtc).ConfigureAwait(false));
        _continued.MarkLike(await RealPathAsync(sourcePath, batch).ConfigureAwait(false), real);
        return true;
    }

    /// <summary>
    /// A copy on the server was refused: at the source, or at the first block, of which some may be there. The open file
    /// itself tells.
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

    /// <param name="begun">Set for a file written in place, before the first byte that may reach it.</param>
    private async Task FillServerFileAsync(
        string sourcePath,
        ServerTarget target,
        SftpFileAttributes source,
        string name,
        string toFolder,
        FileWork work,
        bool inPlace,
        StrongBox<bool>? begun = null)
    {
        bool onServer = CopyOnServer && Channel().SupportsCopyData;
        string route = onServer ? "on the server" : "through this PC";
        long length = (long)source.Size;
        ConfirmingProgress progress = ProgressFor(name, toFolder, length, work, route);
        if (onServer)
        {
            bool moved = false;

            // The first block can fail with some of it written: only a refusal to open the source leaves the file
            // there as it was.
            begun?.Value = true;
            _copiesThere = true;
            try
            {
                bool Go(long done)
                {
                    moved = true;
                    progress.Report(done);
                    return !_stopped;
                }

                await (target.Open is { } open
                    ? open.CopyFromAsync(sourcePath, length, ServerCopyBlock, Go, CancellationToken.None)
                    : Channel().CopyDataAsync(sourcePath, target.Path, length, ServerCopyBlock, Go, CancellationToken.None)).ConfigureAwait(false);
            }
            catch (SshException ex) when (ex is SftpException { StatusCode: StatusCode.Eof } ||
                (ex.GetType() == typeof(SshException) && ex.Message == ShortWriteMessage))
            {
                // A source that got shorter ends a block with "end of file", or leaves it short, and so does one the kernel makes.
                SftpFileAttributes? now = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
                if (now is null || now.Size != source.Size || now.LastWriteTimeUtc != source.LastWriteTimeUtc || IsMadeUp(sourcePath, length))
                {
                    throw new ServerCopyChangedException();
                }

                if (ex is not SftpException)
                {
                    // It said yes and wrote less: OpenSSH does that when the disk is full.
                    throw CouldNotWrite(ex);
                }

                throw;
            }
            catch (SftpException ex) when (!moved && ex.StatusCode == StatusCode.Failure)
            {
                // The copy opens the source itself: only when that alone refuses too was nothing copied.
                try
                {
                    await using (await OpenSourceAsync(sourcePath).ConfigureAwait(false))
                    {
                    }
                }
                catch (IOException)
                {
                    begun?.Value = false;
                    FailsOfSource();
                    throw;
                }

                if (IsBareFailure(ex))
                {
                    throw CouldNotWrite(ex);
                }

                throw;
            }
            catch (SftpException ex) when (IsBareFailure(ex))
            {
                throw CouldNotWrite(ex);
            }
            catch (SftpException ex) when (!moved && ex is SftpPermissionDeniedException or SftpPathNotFoundException)
            {
                // The file there is open to write by now: it is the source that may not be read, or is gone.
                FailsOfSource();
                throw;
            }
            finally
            {
                _copiesThere = false;
            }

            if (inPlace && !_stopped)
            {
                await SetLengthAsync(target, length).ConfigureAwait(false);
            }

            return;
        }

        SftpFileStream opened;
        try
        {
            opened = await OpenSourceAsync(sourcePath).ConfigureAwait(false);
        }
        catch
        {
            FailsOfSource();
            throw;
        }

        await using var end = new SourceEnd(opened);
        PacedStream paced = Paced(opened);
        try
        {
            await WriteFromAsync(target, paced, 0, progress).ConfigureAwait(false);
        }
        finally
        {
            begun?.Value = paced.BytesRead > 0;
        }

        if (inPlace && !_stopped)
        {
            begun?.Value = true;
            await SetLengthAsync(target, paced.BytesRead).ConfigureAwait(false);
        }
    }

    /// <summary>The part's attributes once it is filled; throws when the source is not what was copied, or the part not as long.</summary>
    private async Task<SftpFileAttributes> FilledAsync(string sourcePath, SftpFileAttributes source, ServerTarget target)
    {
        SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
        SftpFileAttributes filled = await AttributesOfAsync(target).ConfigureAwait(false);
        return after is not null &&
            after.Size == source.Size &&
            after.LastWriteTimeUtc == source.LastWriteTimeUtc &&
            filled.Size == source.Size
            ? filled
            : throw new ServerCopyChangedException();
    }

    private async Task<bool> MoveServerSourceAfterCopyAsync(string sourcePath, FileEntry entry, SftpFileAttributes start, string destination, Batch batch)
    {
        // The original last: nothing but the delete follows it.
        SftpFileAttributes? copied = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
        if (after is null || copied is null ||
            after.Size != start.Size || after.LastWriteTimeUtc != start.LastWriteTimeUtc ||
            copied.Size != start.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return false;
        }

        try
        {
            await Channel().DeleteFileAsync(sourcePath, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    private enum SameFolderProbe
    {
        Different,
        SameFolder,
        Unknown,
    }

    private async Task<SameFolderProbe> ProbeMoveOverExistingAsync(CopyItem item, FileEntry entry, string destination, Batch batch)
    {
        if (!string.Equals(item.ToName ?? entry.Name, entry.Name, StringComparison.OrdinalIgnoreCase))
        {
            // Two names can still be one file on a Windows server (a short name, a
            // trailing dot), and no part name can tell: the original is kept.
            return SameFolderProbe.Unknown;
        }

        string partName = (item.ToName ?? entry.Name) + ".shh-part";
        string targetPart = destination + ".shh-part";
        string sourcePart = _server.Join(item.FromFolder, partName);
        try
        {
            await DeleteRemoteFileAsync(targetPart).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SftpPermissionDeniedException or SftpException { StatusCode: StatusCode.Failure })
        {
            return SameFolderProbe.Unknown;
        }

        if (await RemoteAttributesAsync(sourcePart).ConfigureAwait(false) is not null)
        {
            return SameFolderProbe.Different;
        }

        try
        {
            await using SftpFileStream probe = await Channel().OpenAsync(targetPart, FileMode.CreateNew, FileAccess.Write, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SftpPermissionDeniedException or SftpException { StatusCode: StatusCode.Failure })
        {
            return SameFolderProbe.Unknown;
        }

        bool seen = await RemoteAttributesAsync(sourcePart).ConfigureAwait(false) is not null;
        await TryDeleteServerFileAsync(targetPart).ConfigureAwait(false);
        if (seen)
        {
            batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
            return SameFolderProbe.SameFolder;
        }

        return SameFolderProbe.Different;
    }

    /// <summary>Removes a part this copy made, now or, when the server does not answer, at the batch's end.</summary>
    private async Task TryDeleteServerFileAsync(string part)
    {
        if (CurrentItem.Value?.Silence is null)
        {
            try
            {
                await Channel().DeleteFileAsync(part, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                LeaveIfSilent(ex);
            }
        }

        if (CurrentItem.Value?.Silence is not null)
        {
            _partsLeft.Enqueue(part);
        }
    }

    private sealed class ServerCopyChangedException() : Exception("it changed during the copy");
}
