using System.Diagnostics;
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

            if (!Directory.Exists(target))
            {
                if (_stopped)
                {
                    return;
                }

                Directory.CreateDirectory(target);
            }

            IReadOnlyList<FileEntry> children = await here.ListAsync(sourcePath).ConfigureAwait(false);
            if (!await CopyAllAsync(
                ChildItems(children, batch, item.Seen, child => new CopyItem(CopyDirection.OnThisPc, sourcePath, child, target, null, item.Overwrite, item.Work, item.Ask)),
                batch,
                askToken).ConfigureAwait(false) || _stopped)
            {
                return;
            }

            if (moveByCopy)
            {
                RemoveLocalFolder(sourcePath, entry, batch);
            }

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
        if (overwriteDecision is null && File.Exists(destination))
        {
            ExistingDecision existing = await DecideExistingAsync(
                entry.Name,
                item.ToFolder,
                new FileInfo(destination).Length,
                File.GetLastWriteTimeUtc(destination),
                entry,
                () => Task.FromResult(before),
                [],
                overwriteThis,
                item.Ask,
                batch,
                askToken).ConfigureAwait(false);
            if (existing.Stop)
            {
                return;
            }

            if (existing.SkipReason is { } reason)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, reason));
                return;
            }

            overwriteThis = existing.Overwrite;
        }

        string part = destination + ".shh-part";
        DeleteLocalPart(part);
        long total = before?.Size ?? entry.Size;
        ConfirmingProgress progress = ProgressFor(entry.Name, item.ToFolder, total, item.Work);
        bool copied;
        try
        {
            copied = await LocalCopy.CopyAsync(
                sourcePath,
                part,
                done =>
                {
                    progress.Report(done);
                    return !_stopped;
                }).ConfigureAwait(false);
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

            if (moveByCopy && !keepOriginal)
            {
                // On the disk before the original is removed (PLAN.md 7.1).
                LocalCopy.FlushToDisk(part);
            }

            File.Move(part, destination, overwriteThis);
            batch.Written.Add(destination);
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

                RemoveLocalFolder(sourcePath, entry, batch);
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

            if (!batch.Filter.IsEmpty)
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

                RemoveLocalFolder(sourcePath, entry, batch);
                return;
            }

            if (LocalCopy.TryMove(sourcePath, destination, replace: false))
            {
                batch.Written.Add(destination);
                batch.AddMoved();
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
        bool overwriteThis = item.Overwrite;
        if (destinationExists)
        {
            ExistingDecision decision = await DecideExistingAsync(
                entry.Name,
                item.ToFolder,
                new FileInfo(target).Length,
                File.GetLastWriteTimeUtc(target),
                entry,
                () => Task.FromResult(LocalSource(sourcePath)),
                [],
                overwriteThis,
                item.Ask,
                batch,
                askToken).ConfigureAwait(false);
            if (decision.Stop)
            {
                return;
            }

            if (decision.SkipReason is { } reason)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, reason));
                return;
            }

            overwriteThis = decision.Overwrite;
        }

        if (_stopped)
        {
            return;
        }

        if (LocalCopy.TryMove(sourcePath, target, overwriteThis))
        {
            batch.Written.Add(target);
            batch.AddMoved();
            return;
        }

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

                await RemoveRemoteFolderAsync(sourcePath, item.Entry, batch).ConfigureAwait(false);
                return;
            }

            if (!batch.Filter.IsEmpty)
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
                await RemoveRemoteFolderAsync(sourcePath, item.Entry, batch).ConfigureAwait(false);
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
                        await RenamedOnServerAsync(sourcePath, destination, batch).ConfigureAwait(false);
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

            await RenamedOnServerAsync(sourcePath, destination, batch).ConfigureAwait(false);
            return;
        }

        if (batch.ServerWritten.Contains(destination) || !batch.ServerClaims.TryClaim(destination, sourcePath))
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "already there"));
            return;
        }

        SftpFileAttributes? found = await RemoteAttributesAsync(destination).ConfigureAwait(false);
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
                item.Entry.Name,
                item.ToFolder,
                (long)there.Size,
                there.LastWriteTimeUtc,
                item.Entry,
                () => item.JustListed || kind == FileKind.Link ? NotAsked : RemoteSourceAsync(sourcePath),
                [written ?? destination, sourcePath],
                item.Overwrite,
                item.Ask,
                batch,
                askToken).ConfigureAwait(false);
            if (decision.Stop)
            {
                return;
            }

            if (decision.SkipReason is { } reason)
            {
                batch.Skipped.Add(new CopyProblem(item.Entry.Name, reason));
                return;
            }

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

        try
        {
            await Channel().RenameFileAsync(sourcePath, destination, CancellationToken.None).ConfigureAwait(false);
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

    private async Task RenamedOnServerAsync(string sourcePath, string destination, Batch batch)
    {
        if (_continued.HasHalf)
        {
            _continued.MoveMarks(
                await RealPathAsync(sourcePath, batch).ConfigureAwait(false),
                await RealPathAsync(destination, batch).ConfigureAwait(false));
        }

        batch.ServerWritten.Add(destination);
        batch.AddMoved();
    }

    private async Task<bool> MoveServerFolderChildrenAsync(CopyItem item, string sourcePath, string destination, Batch batch, CancellationToken askToken)
    {
        IReadOnlyList<FileEntry> children = await _server.ListAsync(sourcePath, Channel(), askToken).ConfigureAwait(false);
        var childItems = new List<CopyItem>(children.Count);
        foreach (FileEntry child in children)
        {
            if (!batch.Filter.Takes(child.Name, child.Kind == FileKind.Folder))
            {
                batch.AddLeftOut();
                continue;
            }

            childItems.Add(new CopyItem(CopyDirection.OnServer, sourcePath, child, destination, null, item.Overwrite, FileWork.Move, item.Ask) { JustListed = true });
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

        if (moveByCopy)
        {
            await RemoveRemoteFolderAsync(sourcePath, entry, batch).ConfigureAwait(false);
        }
    }

    private async Task CreateServerFolderAsync(string destination, SftpFileAttributes source)
    {
        await Channel().CreateDirectoryAsync(destination, CancellationToken.None).ConfigureAwait(false);

        // Before its files arrive, and also when a copy stops halfway: no more
        // open than the source folder, but always open to its owner.
        await SetFolderModeAsync(destination, (ModeOf(source) % 100) + 700).ConfigureAwait(false);
    }

    private async Task FinishServerFolderAsync(string destination, SftpFileAttributes source, Batch batch)
    {
        await SetFolderModeAsync(destination, ModeOf(source) % PermissionMask).ConfigureAwait(false);
        Channel().SetLastWriteTimeUtc(destination, source.LastWriteTimeUtc);
        batch.ServerWritten.Add(destination);
    }

    /// <summary>A new folder's mode; the setgid bit the server gave it stays.</summary>
    private async Task SetFolderModeAsync(string path, int mode)
    {
        SftpFileAttributes made = await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
        Channel().ChangePermissions(path, (short)(made.IsGroupIDBitSet ? mode + SetGidBit : mode));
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
        SftpFileAttributes? found = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        bool overwrite = false;
        bool keepOriginalUnknown = false;
        string? written = destination;
        if (found is not null)
        {
            (SftpFileAttributes there, written) = await BehindLinkAsync(destination, found).ConfigureAwait(false);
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
                entry.Name,
                item.ToFolder,
                (long)there.Size,
                there.LastWriteTimeUtc,
                entry,
                () => Task.FromResult<(long Size, DateTime Changed)?>(((long)source.Size, source.LastWriteTimeUtc)),
                [written ?? destination, sourcePath],
                item.Overwrite,
                item.Ask,
                batch,
                askToken).ConfigureAwait(false);
            if (decision.Stop)
            {
                return;
            }

            if (decision.SkipReason is { } reason)
            {
                batch.Skipped.Add(new CopyProblem(entry.Name, reason));
                return;
            }

            overwrite = decision.Overwrite;
            if (_stopped)
            {
                return;
            }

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

        bool copied = found is null
            ? await CopyServerNewFileAsync(item, entry, sourcePath, source, destination, batch).ConfigureAwait(false)
            : await CopyServerExistingFileAsync(item, entry, sourcePath, source, destination, written, found, overwrite, keepOriginalUnknown, batch).ConfigureAwait(false);
        if (!copied)
        {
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
        try
        {
            await CreateServerPartAsync(part).ConfigureAwait(false);
            Channel().ChangePermissions(part, (short)PrivateFileMode);
            await FillServerFileAsync(sourcePath, part, source, entry.Name, item.ToFolder, item.Work, inPlace: false).ConfigureAwait(false);
            if (_stopped)
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return false;
            }

            if (!await ServerSourceUnchangedAsync(sourcePath, source, part).ConfigureAwait(false))
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                batch.Failed.Add(new CopyProblem(entry.Name, "it changed during the copy"));
                return false;
            }

            Channel().ChangePermissions(part, (short)(ModeOf(source) % PermissionMask));
            Channel().SetLastWriteTimeUtc(part, source.LastWriteTimeUtc);
            await EnsureAsSeenAsync(item.Seen, remote: true, destination, CancellationToken.None).ConfigureAwait(false);
            await Channel().RenameFileAsync(part, destination, CancellationToken.None).ConfigureAwait(false);
            await MarkLikeAsync(sourcePath, destination, batch).ConfigureAwait(false);
            return true;
        }
        catch (ServerCopyChangedException)
        {
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            batch.Failed.Add(new CopyProblem(entry.Name, "it changed during the copy"));
            return false;
        }
        catch
        {
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CreateServerPartAsync(string part)
    {
        try
        {
            await using SftpFileStream empty = await Channel().OpenAsync(part, FileMode.CreateNew, FileAccess.Write, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SshException)
        {
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            await using SftpFileStream again = await Channel().OpenAsync(part, FileMode.CreateNew, FileAccess.Write, CancellationToken.None).ConfigureAwait(false);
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
        bool overwrite,
        bool keepOriginalUnknown,
        Batch batch)
    {
        string part = destination + ".shh-part";
        await using (SftpFileStream access = await Channel().OpenAsync(destination, FileMode.Open, FileAccess.Write, CancellationToken.None).ConfigureAwait(false))
        {
        }

        bool inPlace = keepOriginalUnknown || found.IsSymbolicLink;
        if (!inPlace)
        {
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            try
            {
                await using SftpFileStream empty = await Channel().OpenAsync(part, FileMode.CreateNew, FileAccess.Write, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                inPlace = true;
            }
        }

        if (!inPlace)
        {
            try
            {
                Channel().ChangePermissions(part, ModeOf(found));
                if (!await AdoptIdentityAsync(part, found).ConfigureAwait(false))
                {
                    await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                    inPlace = true;
                }
            }
            catch
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                throw;
            }
        }

        if (inPlace)
        {
            return await CopyServerIntoExistingAsync(item, entry, sourcePath, source, destination, written, batch).ConfigureAwait(false);
        }

        try
        {
            await FillServerFileAsync(sourcePath, part, source, entry.Name, item.ToFolder, item.Work, inPlace: false).ConfigureAwait(false);
            if (_stopped)
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return false;
            }

            if (!await ServerSourceUnchangedAsync(sourcePath, source, part).ConfigureAwait(false))
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                batch.Failed.Add(new CopyProblem(entry.Name, "it changed during the copy"));
                return false;
            }

            Channel().ChangePermissions(part, ModeOf(found));
            Channel().SetLastWriteTimeUtc(part, source.LastWriteTimeUtc);
            await EnsureAsSeenAsync(item.Seen, remote: true, destination, CancellationToken.None).ConfigureAwait(false);
            try
            {
                Channel().RenameFile(part, destination, isPosix: true);
            }
            catch (Exception ex) when (ex is SftpPermissionDeniedException or NotSupportedException ||
                (ex is SftpException { StatusCode: StatusCode.OperationUnsupported }))
            {
                await TryDeleteServerFileAsync(part).ConfigureAwait(false);
                return await CopyServerIntoExistingAsync(item, entry, sourcePath, source, destination, written, batch).ConfigureAwait(false);
            }

            await MarkLikeAsync(sourcePath, destination, batch).ConfigureAwait(false);
            return true;
        }
        catch (ServerCopyChangedException)
        {
            await TryDeleteServerFileAsync(part).ConfigureAwait(false);
            batch.Failed.Add(new CopyProblem(entry.Name, "it changed during the copy"));
            return false;
        }
        catch
        {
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
    private async Task<bool> CopyServerIntoExistingAsync(CopyItem item, FileEntry entry, string sourcePath, SftpFileAttributes source, string destination, string? written, Batch batch)
    {
        string real = await RealPathAsync(written ?? destination, batch).ConfigureAwait(false);
        bool wasHalf = _continued.IsHalf(real);
        var begun = new StrongBox<bool>();
        _continued.MarkHalf(real);
        try
        {
            await FillServerFileAsync(sourcePath, destination, source, entry.Name, item.ToFolder, item.Work, inPlace: true, begun).ConfigureAwait(false);
            if (_stopped)
            {
                throw new OperationCanceledException("the copy was stopped");
            }

            SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
            if (after is null || after.Size != source.Size || after.LastWriteTimeUtc != source.LastWriteTimeUtc)
            {
                throw new ServerCopyChangedException();
            }
        }
        catch (Exception ex) when (begun.Value)
        {
            throw new IncompleteCopyException(ex, ex is ServerCopyChangedException ? SourceChanged : null);
        }
        catch
        {
            if (!wasHalf)
            {
                _continued.MarkWhole(real);
            }

            throw;
        }

        _continued.MarkLike(await RealPathAsync(sourcePath, batch).ConfigureAwait(false), real);
        try
        {
            Channel().SetLastWriteTimeUtc(destination, source.LastWriteTimeUtc);
        }
        catch (SftpPermissionDeniedException)
        {
            // Written in place in another owner's file: the bytes are there, the time is not ours to set.
        }

        return true;
    }

    /// <param name="begun">Set for a file written in place, before the first byte that may reach it.</param>
    private async Task FillServerFileAsync(
        string sourcePath,
        string destinationPath,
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

            // The first block can fail with some of it written: only a refusal to open one of the two files leaves
            // the one there as it was.
            begun?.Value = true;
            try
            {
                await Channel().CopyDataAsync(
                    sourcePath,
                    destinationPath,
                    length,
                    ServerCopyBlock,
                    done =>
                    {
                        moved = true;
                        progress.Report(done);
                        return !_stopped;
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (SshException ex) when (ex is SftpException { StatusCode: StatusCode.Eof } ||
                (ex.GetType() == typeof(SshException) && ex.Message == ShortWriteMessage))
            {
                // A source that got shorter ends a block with "end of file", or leaves it short.
                SftpFileAttributes? now = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
                if (now is null || now.Size != source.Size || now.LastWriteTimeUtc != source.LastWriteTimeUtc)
                {
                    throw new ServerCopyChangedException();
                }

                throw;
            }
            catch (SftpException ex) when (!moved && ex is SftpPermissionDeniedException or SftpPathNotFoundException)
            {
                begun?.Value = false;
                throw;
            }
            catch (SftpException ex) when (!moved && ex.StatusCode == StatusCode.Failure)
            {
                // The copy opens both files itself: only when the source alone refuses too is it the source.
                try
                {
                    await using (await OpenSourceAsync(sourcePath).ConfigureAwait(false))
                    {
                    }
                }
                catch (IOException)
                {
                    begun?.Value = false;
                    throw;
                }

                throw;
            }

            if (inPlace && !_stopped)
            {
                await using SftpFileStream target = await Channel().OpenAsync(destinationPath, FileMode.Open, FileAccess.Write, CancellationToken.None).ConfigureAwait(false);
                target.SetLength(length);
            }

            return;
        }

        if (!inPlace)
        {
            await using SftpFileStream input = await OpenSourceAsync(sourcePath).ConfigureAwait(false);
            var paced = Paced(input);
            try
            {
                await UploadPacedAsync(paced, destinationPath, canOverride: true, progress).ConfigureAwait(false);
            }
            finally
            {
                MarkMovedIf(paced);
            }

            return;
        }

        await using SftpFileStream readable = await OpenSourceAsync(sourcePath).ConfigureAwait(false);
        await using SftpFileStream writable = await Channel().OpenAsync(destinationPath, FileMode.Open, FileAccess.Write, CancellationToken.None).ConfigureAwait(false);
        var sourcePaced = Paced(readable);
        byte[] buffer = new byte[ReadBlock];
        long copied = 0;
        while (!_stopped)
        {
            int read = await sourcePaced.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            MarkMoved();
            begun?.Value = true;
            await writable.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
            copied += read;
            progress.Report(copied);
        }

        if (!_stopped)
        {
            begun?.Value = true;
            writable.SetLength(copied);
        }
    }

    private async Task<bool> ServerSourceUnchangedAsync(string sourcePath, SftpFileAttributes source, string part)
    {
        SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
        SftpFileAttributes? partNow = await RemoteAttributesAsync(part).ConfigureAwait(false);
        return after is not null &&
            after.Size == source.Size &&
            after.LastWriteTimeUtc == source.LastWriteTimeUtc &&
            partNow is not null &&
            partNow.Size == source.Size;
    }

    private async Task<bool> MoveServerSourceAfterCopyAsync(string sourcePath, FileEntry entry, SftpFileAttributes start, string destination, Batch batch)
    {
        SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
        SftpFileAttributes? copied = await RemoteAttributesAsync(destination).ConfigureAwait(false);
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
            batch.Failed.Add(new CopyProblem(entry.Name, $"copied, but the original could not be removed: {OneLine(ex.Message)}"));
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

    private async Task TryDeleteServerFileAsync(string path)
    {
        try
        {
            await Channel().DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private sealed class ServerCopyChangedException() : Exception("it changed during the copy");
}
