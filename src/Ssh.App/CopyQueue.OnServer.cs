using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// Copies and moves on the server: guards, folders, and a server file's own copy.
public sealed partial class CopyQueue
{
    private const long ServerCopyBlock = 16L * 1024 * 1024;

    // SSH.NET writes a mode as its octal digits read as decimal (0644 -> 644).
    private const int PrivateFileMode = 600;

    private const int PermissionMask = 1000;

    private const int SetGidBit = 2000;

    private const string ShortWriteMessage = "the server wrote less than it was asked to";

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

    /// <summary>A Windows server (<c>/C:/…</c>) ignores case and may answer with the typed case.</summary>
    internal static StringComparison ServerPathCase(string path) =>
        path.Length > 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>True here and on a Windows server, where names that differ only in case are one name.</summary>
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

            // The refusal is not about the file there: a rename needs rights to both folders.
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

    // A rename on the server also takes links and devices along, which ChildItems leaves out.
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

    /// <summary>
    /// One posix rename after a plain rename was refused for permission. If it cannot be done, the first refusal is
    /// thrown.
    /// </summary>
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
            // The server refused the rename and nothing changed, so it is copied alone, after the small files.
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
        if (!await CopyChildrenAsync(
            children,
            batch,
            item.Seen,
            child => new CopyItem(CopyDirection.OnServer, sourcePath, child, destination, null, item.Overwrite, item.Work, item.Ask, null, moveByCopy),
            askToken).ConfigureAwait(false))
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
        // Set before the files arrive, so it holds if the copy stops halfway: no more open than the source folder, but
        // always open to the owner.
        short mode = (short)((ModeOf(source) % 100) + 700);
        await Channel().CreateDirectoryAsync(destination, mode, CancellationToken.None).ConfigureAwait(false);

        // A server may ignore the mode: the folder must never be more open than that.
        SftpFileAttributes made = await Channel().GetAttributesAsync(destination, CancellationToken.None).ConfigureAwait(false);
        if ((Bits(ModeOf(made) % PermissionMask) & ~Bits(mode)) != 0)
        {
            SetFolder(destination, made, mode);
        }
    }

    /// <summary>The bits of a mode from its octal digits read as a decimal number.</summary>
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
            // The server refused the time or the permissions, and the folder must have these permissions
            // (FinishPartAsync).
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
    /// Sets a new folder's mode if it differs, keeping the server's setgid bit. SFTP cannot set a folder by open
    /// handle, so it is set by name, right after checking it is a folder.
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
            // The server would copy 0 bytes and make an empty file without saying so.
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

    /// <summary>A file copied whole from another is half only if the source was.</summary>
    private async Task MarkLikeAsync(string sourcePath, string destination, Batch batch)
    {
        if (_continued.HasHalf)
        {
            _continued.MarkLike(
                await RealPathAsync(sourcePath, batch).ConfigureAwait(false),
                await RealPathAsync(destination, batch).ConfigureAwait(false));
        }
    }

    /// <param name="begun">For a file written in place: set before the first byte that may reach it.</param>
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

            // The first block can fail partly written; only a refusal to open the source leaves the target as it was.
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
                // A source that got shorter, or one the kernel makes, gives "end of file" or a short block.
                SftpFileAttributes? now = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
                if (now is null || now.Size != source.Size || now.LastWriteTimeUtc != source.LastWriteTimeUtc || IsMadeUp(sourcePath, length))
                {
                    throw new ServerCopyChangedException();
                }

                if (ex is not SftpException)
                {
                    // The server said yes but wrote less, which OpenSSH does when the disk is full.
                    throw CouldNotWrite(ex);
                }

                throw;
            }
            catch (SftpException ex) when (!moved && ex.StatusCode == StatusCode.Failure)
            {
                // The copy opens the source itself, so nothing was copied only if opening it alone fails too.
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
                // The target is already open for writing, so it is the source that cannot be read or is gone.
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
        PacedStream paced = Paced(new MeasuredReads(opened, _pace, ReadsAhead));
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

    /// <summary>The part's attributes once it is filled; throws if the source changed or the part has the wrong length.</summary>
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
            // A Windows server can see two names as one file (short name, trailing dot), which no part name shows, so
            // keep the original.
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

    /// <summary>Removes a part this copy made, now or at the end of the batch if the server does not answer.</summary>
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
