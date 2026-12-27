using System.Diagnostics;
using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// Moves and deletes: the original goes once its copy is whole, and a delete here goes to the Recycle Bin.
public sealed partial class CopyQueue
{
    /// <summary>The most local deletes one Recycle Bin call takes; Stop is checked between calls.</summary>
    private const int RecycleChunk = 100;

    private async Task MoveEntryAsync(CopyItem item, Batch batch, CancellationToken askToken)
    {
        if (item.Direction == CopyDirection.OnServer && !item.ByCopy)
        {
            await MoveOnServerAsync(item, batch, askToken).ConfigureAwait(false);
            return;
        }

        if (item.Direction == CopyDirection.OnServer && item.ByCopy)
        {
            await CopyOnServerAsync(item, batch, askToken).ConfigureAwait(false);
            return;
        }

        if (await FreshKindAsync(item).ConfigureAwait(false) == FileKind.Link)
        {
            batch.Skipped.Add(new CopyProblem(item.Entry.Name, "a link"));
            return;
        }

        if (item.Direction == CopyDirection.ToHere)
        {
            await CopyToHereAsync(item, batch, FileWork.Move, item.Ask, askToken).ConfigureAwait(false);
        }
        else if (item.Direction == CopyDirection.ToServer)
        {
            await CopyToServerAsync(item, batch, FileWork.Move, item.Ask, askToken).ConfigureAwait(false);
        }
        else if (item.Direction == CopyDirection.OnThisPc)
        {
            await MoveOnThisPcAsync(item, batch, askToken).ConfigureAwait(false);
        }
        else
        {
            throw new NotSupportedException("unknown copy direction");
        }
    }

    /// <summary>The entry's kind now: the list that chose it can be old.</summary>
    private async Task<FileKind> FreshKindAsync(CopyItem item)
    {
        if (item.Direction == CopyDirection.ToHere)
        {
            SftpFileAttributes? attributes = await RemoteAttributesAsync(_server.Join(item.FromFolder, item.Entry.Name)).ConfigureAwait(false);
            return attributes is null
                ? item.Entry.Kind
                : attributes.IsSymbolicLink ? FileKind.Link : attributes.IsDirectory ? FileKind.Folder : FileKind.File;
        }

        if (item.Direction == CopyDirection.OnServer)
        {
            SftpFileAttributes? attributes = await RemoteAttributesAsync(_server.Join(item.FromFolder, item.Entry.Name)).ConfigureAwait(false);
            return attributes is null
                ? item.Entry.Kind
                : attributes.IsSymbolicLink ? FileKind.Link : attributes.IsDirectory ? FileKind.Folder : attributes.IsRegularFile ? FileKind.File : FileKind.Other;
        }

        return LocalFiles.Entry(Path.Combine(item.FromFolder, item.Entry.Name))?.Kind ?? item.Entry.Kind;
    }

    /// <summary>A plain file on the server that F8 deletes. Not a synchronise's: that is looked at first, and goes in its order.</summary>
    private static bool IsMarkedServerFile(CopyItem item) =>
        item is { Work: FileWork.Delete, Direction: CopyDirection.ToHere, Entry.Kind: FileKind.File, Seen: null, NotRead: null };

    /// <summary>
    /// Deletes the marked server files that follow each other from <paramref name="at"/> on, up to <see cref="Lanes"/> at a
    /// time, and then tells of those that failed in their order. The server's OK is enough here: no file is looked for again.
    /// </summary>
    /// <returns>Where the batch goes on: at the first one that was not asked for.</returns>
    private async Task<int> DeleteServerFilesAsync(int at, Batch batch, CancellationToken stop)
    {
        List<CopyItem> files = [.. batch.Items.Skip(at).TakeWhile(IsMarkedServerFile)];
        string[] paths = [.. files.Select(PathOf)];
        CurrentItem.Value = new ItemState(files[0], CurrentItem.Value);
        RemoteDelete.FilesRun run;
        try
        {
            if (_continued.HasHalf)
            {
                // Now, and once for each folder: MarkWholeAsync then asks a server that is gone by the end nothing.
                foreach (string path in paths.DistinctBy(_server.Parent))
                {
                    _ = await RealPathAsync(path, batch).ConfigureAwait(false);
                }
            }

            run = await RemoteDelete.DeleteFilesAsync(
                Channel(),
                paths,
                i => Report(files[i].Entry.Name, string.Empty, 0, 0, FileWork.Delete, Stopwatch.StartNew()),
                Moved,
                ex => IsGone(ex) || IsSilence(ex),
                stop).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // No channel: the first one fails, and the next one asks for another, as any item does.
            run = new(1, [ex], ex);
        }

        Exception? end = run.End;
        bool answered = false;
        if (end is OperationCanceledException)
        {
            // As in DeleteEntryAsync: the last ones asked for may still be under way. One answer is enough for all of them.
            try
            {
                _ = await Channel().GetAttributesAsync(paths[0], CancellationToken.None).ConfigureAwait(false);
                end = null;
            }
            catch (Exception ex)
            {
                end = ex is SftpException or OperationCanceledException ? null : ex;
            }

            if (end is null)
            {
                Moved();
                answered = true;
            }
        }

        for (int i = 0; i < run.Asked; i++)
        {
            Exception? failure = run.Failures[i];
            if (failure is null or SftpPathNotFoundException)
            {
                await MarkWholeAsync(paths[i], batch).ConfigureAwait(false);
            }

            answered |= failure is null or SftpException;
            if (failure is null)
            {
                batch.AddDeleted();
            }
            else if ((failure is OperationCanceledException ? end : failure) is { } why)
            {
                batch.Failed.Add(new CopyProblem(files[i].Entry.Name, NameRefused(why, files[i], moved: false) ?? ReasonOf(why)));
            }
        }

        if (answered)
        {
            batch.Answered();
        }

        if (end is not null)
        {
            _ = GoesOnAfter(end, IsSilence(end), files[0], moved: false, batch);
        }

        EndSilence(batch);
        return at + run.Asked;
    }

    private async Task DeleteEntryAsync(CopyItem item, Batch batch, CancellationToken stop)
    {
        bool remote = item.Direction switch
        {
            CopyDirection.ToHere => true,
            CopyDirection.ToServer => false,
            _ => throw new NotSupportedException("a delete's direction names where the item is"),
        };
        string path = remote ? _server.Join(item.FromFolder, item.Entry.Name) : Path.Combine(item.FromFolder, item.Entry.Name);
        Recycled? earlier = !remote && _recycled is not null && _recycled.Remove(path, out Recycled found) ? found : null;
        if (earlier == Recycled.Counted)
        {
            // It went with an earlier item's chunk and was counted then.
            return;
        }

        Report(item.Entry.Name, string.Empty, 0, 0, FileWork.Delete, Stopwatch.StartNew());
        if (item.Seen is not null)
        {
            try
            {
                await EnsureAsSeenAsync(item.Seen, remote, path, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_stopped)
            {
                return;
            }
        }

        if (remote)
        {
            bool told = false;
            try
            {
                await RemoteDelete.RunAsync(
                    Channel(),
                    path,
                    item.Entry.Name,
                    item.Entry.Kind == FileKind.Folder,
                    ex => IsGone(ex) || IsSilence(ex), // else each name in it would wait out its minute
                    (name, ex) =>
                    {
                        told |= name == item.Entry.Name;
                        batch.Failed.Add(new CopyProblem(name, OneLine(RemoteFiles.WhyNot(name, ex))));
                    },
                    stop,
                    item.Seen?.Inside,
                    Moved).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The last ones asked for may still be under way, and a late one would take a new file away. A server that
                // answers in order, as OpenSSH does, has done them when it answers this; without an answer the places are held.
                try
                {
                    _ = await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
                }
                catch (SftpException)
                {
                }

                return;
            }

            if (_stopped)
            {
                return;
            }

            try
            {
                _ = await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException)
            {
                await MarkWholeAsync(path, batch).ConfigureAwait(false);
                if (!told)
                {
                    batch.AddDeleted();
                }

                return;
            }

            if (!told)
            {
                batch.Failed.Add(new CopyProblem(item.Entry.Name, "not deleted"));
            }

            return;
        }

        if (earlier == Recycled.Declined)
        {
            batch.Failed.Add(new CopyProblem(item.Entry.Name, RecycleBin.Declined));
            return;
        }

        if (LocalFiles.Entry(path) is { Kind: FileKind.Link })
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path);
                }
                else
                {
                    File.Delete(path);
                }

                batch.AddDeleted();
            }
            catch (Exception ex)
            {
                batch.Failed.Add(new CopyProblem(item.Entry.Name, OneLine(ex.Message)));
            }

            return;
        }

        if (earlier is null && await RecycleChunkAsync(item, path, batch).ConfigureAwait(false))
        {
            return;
        }

        // The item's own call, as before the chunks: an item gone before its
        // chunk, one a failed chunk left, or one alone.
        string? reason = await RecycleBin.SendAsync(path, Owner).ConfigureAwait(false);
        if (reason is null)
        {
            batch.AddDeleted();
        }
        else
        {
            batch.Failed.Add(new CopyProblem(item.Entry.Name, reason));
        }
    }

    /// <summary>
    /// Sends this item and up to <see cref="RecycleChunk"/> − 1 of the batch's
    /// next local deletes to the Recycle Bin in one shell operation (vetting
    /// F-5). Only items the per-item path would send go: a name Windows cannot
    /// hold is left out (the shell would take <c>foo.</c> for <c>foo</c>), and so
    /// is one that is a link now or is gone. Stop is checked between chunks, as
    /// it was between items. Each item is counted by whether it is gone after
    /// the call; one still there gets its own call on its turn, with its own
    /// reason and its own question. True when this item's result is recorded.
    /// </summary>
    private async Task<bool> RecycleChunkAsync(CopyItem item, string path, Batch batch)
    {
        int at = -1;
        for (int i = _recycleScan; i < batch.Items.Count; i++)
        {
            if (ReferenceEquals(batch.Items[i], item))
            {
                at = i;
                break;
            }
        }

        if (at < 0 || !Recyclable(item, path))
        {
            return false;
        }

        var chunk = new List<string> { path };
        var taken = new HashSet<string>(StringComparer.Ordinal) { path };
        int next = at + 1;
        for (; next < batch.Items.Count && chunk.Count < RecycleChunk; next++)
        {
            CopyItem other = batch.Items[next];
            if (other.Work != FileWork.Delete || other.Direction != CopyDirection.ToServer)
            {
                continue;
            }

            string otherPath = Path.Combine(other.FromFolder, other.Entry.Name);
            if (Recyclable(other, otherPath) && taken.Add(otherPath))
            {
                chunk.Add(otherPath);
            }
        }

        _recycleScan = next;
        if (chunk.Count == 1)
        {
            // Alone: the item's own call.
            return false;
        }

        string? reason = await RecycleBin.SendManyAsync(chunk, Owner).ConfigureAwait(false);
        _recycled ??= new(StringComparer.Ordinal);
        bool declinedOne = false;
        Recycled? mine = null;
        for (int i = 0; i < chunk.Count; i++)
        {
            string sent = chunk[i];
            Recycled outcome;
            if (RecycleBin.Went(sent, reason))
            {
                batch.AddDeleted();
                outcome = Recycled.Counted;
            }
            else if (reason == RecycleBin.Declined && !declinedOne)
            {
                // The shell asked and was told no: the first item still there is the
                // one asked about; the others ask again on their own turns.
                declinedOne = true;
                outcome = Recycled.Declined;
            }
            else
            {
                outcome = Recycled.OwnCall;
            }

            if (i == 0)
            {
                mine = outcome;
            }
            else
            {
                _recycled[sent] = outcome;
            }
        }

        if (mine == Recycled.Declined)
        {
            batch.Failed.Add(new CopyProblem(item.Entry.Name, RecycleBin.Declined));
        }

        return mine != Recycled.OwnCall;
    }

    /// <summary>
    /// Throws unless the place is as a synchronise's list showed it: the same file, a folder that holds
    /// the same at every depth, or nothing at all. Other work (<see langword="null"/>) is not looked at.
    /// </summary>
    private async Task EnsureAsSeenAsync(SeenThere? seen, bool remote, string path, CancellationToken stop)
    {
        if (seen is null)
        {
            return;
        }

        FileEntry? now = !remote ? LocalFiles.Entry(path)
            : await RemoteAttributesAsync(path).ConfigureAwait(false) is { } found ? SeenFolder.EntryOf(string.Empty, found)
            : null;
        bool same = seen.Entry switch
        {
            null => now is null,
            { Kind: FileKind.Folder } => now?.Kind == FileKind.Folder && seen.Inside is { } inside &&
                await inside.IsStillAsync(remote ? Channel() : null, path, stop).ConfigureAwait(false),
            { } was => SeenFolder.IsSameFile(was, now),
        };
        if (!same)
        {
            throw new IOException(ChangedMeanwhile);
        }
    }

    /// <summary>What the per-item path would send to the Recycle Bin (vetting R3-1).</summary>
    internal static bool Recyclable(CopyItem item, string path)
    {
        if (FileNames.WindowsProblem(item.Entry.Name) is not null)
        {
            return false;
        }

        try
        {
            // A synchronise's file goes along only while it is the one its list showed, and its folder goes
            // alone, right after everything in it was looked at.
            return LocalFiles.Entry(path) is { Kind: not FileKind.Link } now &&
                (item.Seen is not { } seen || (seen.Entry is { } was && SeenFolder.IsSameFile(was, now)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>What a local delete's own turn does after an earlier item's chunk sent it.</summary>
    private enum Recycled
    {
        /// <summary>Gone, and counted with the chunk.</summary>
        Counted,

        /// <summary>Still there after the chunk: its own call, as before the chunks.</summary>
        OwnCall,

        /// <summary>The one the shell's question was declined for.</summary>
        Declined,
    }

    private async Task<bool> MoveRemoteSourceAsync(string remotePath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        (long Size, DateTime Changed)? after = await RemoteSourceAsync(remotePath).ConfigureAwait(false);
        long copied = new FileInfo(destination).Length;
        if (after is null && copied == before?.Size)
        {
            return true; // somebody else removed it meanwhile: the file is here, and not there
        }

        if (before is not { } from || after is not { } to || from.Size != to.Size || from.Changed != to.Changed || copied != to.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return false;
        }

        try
        {
            await Channel().DeleteFileAsync(remotePath, CancellationToken.None).ConfigureAwait(false);
            await MarkWholeAsync(remotePath, batch).ConfigureAwait(false);
            return true;
        }
        catch (SftpPathNotFoundException)
        {
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    /// <param name="targetHere">The folder here it was moved to, when that was there before: the two can be one.</param>
    /// <returns>Whether it is gone.</returns>
    private async Task<bool> RemoveRemoteFolderAsync(string remotePath, FileEntry entry, Batch batch, string? targetHere = null)
    {
        var children = new List<ISftpFile>();
        await foreach (ISftpFile child in Channel().ListDirectoryAsync(remotePath, CancellationToken.None).ConfigureAwait(false))
        {
            if (child.Name is not ("." or ".."))
            {
                children.Add(child);
            }
        }

        if (children.Count > 0 ||
            (targetHere is not null && !await MayRemoveMovedFolderAsync(targetHere, remotePath, entry, batch).ConfigureAwait(false)))
        {
            return false;
        }

        try
        {
            await Channel().DeleteDirectoryAsync(remotePath, CancellationToken.None).ConfigureAwait(false);
            await MarkWholeAsync(remotePath, batch).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    private async Task<bool> MoveLocalSourceAsync(string localPath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        // The one here last: nothing but the delete follows it.
        SftpFileAttributes? copied = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        (long Size, DateTime Changed)? after = LocalSource(localPath);
        if (before is not { } from || after is not { } to || from.Size != to.Size || from.Changed != to.Changed ||
            copied is null || (long)copied.Size != to.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return false;
        }

        try
        {
            File.Delete(localPath);
            return true;
        }
        catch (Exception ex)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    /// <returns>Whether it is gone.</returns>
    private static bool RemoveLocalFolder(string localPath, FileEntry entry, Batch batch)
    {
        if (!Directory.Exists(localPath) || Directory.EnumerateFileSystemEntries(localPath).Any())
        {
            return false;
        }

        FileAttributes marks = default;
        try
        {
            using IDisposable watchersLetGo = FolderWatcher.LetGo([localPath]);
            marks = File.GetAttributes(localPath);
            if (marks.HasFlag(FileAttributes.ReadOnly))
            {
                // Windows marks a folder with an icon of its own so, and then does not delete it. For what is in it the mark means nothing.
                File.SetAttributes(localPath, marks & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(localPath);
            return true;
        }
        catch (Exception ex)
        {
            if (marks.HasFlag(FileAttributes.ReadOnly))
            {
                MarkAgain(localPath, marks);
            }

            batch.Failed.Add(new CopyProblem(entry.Name, $"copied, but the original could not be removed: {OneLine(ex.Message)}"));
            return false;
        }
    }

    private static void MarkAgain(string folder, FileAttributes marks)
    {
        try
        {
            File.SetAttributes(folder, marks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It keeps its files, and loses only its icon.
        }
    }
}
