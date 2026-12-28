using System.Diagnostics;
using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// What is already where a copy goes: the overwrite question and its answers, and whether a place here and one on the
// server are one file or folder.
public sealed partial class CopyQueue
{
    /// <summary><c>Overwrite Older</c> skips a half file, because its time says nothing.</summary>
    private const string HalfFile = "a copy over it was cut: check it and copy it again";

    /// <summary>The file is here already, and by its time in the list it is not copied.</summary>
    private static bool StaysHere(CopyItem item, Batch batch)
    {
        // The server chose the name: an invalid one here could lead elsewhere.
        string name = item.ToName ?? item.Entry.Name;
        if ((!batch.SkipAll && !batch.OverwriteOlder) || FileNames.WindowsProblem(name) is not null)
        {
            return false;
        }

        string here = Path.Combine(item.ToFolder, name);
        try
        {
            return File.Exists(here) && (batch.SkipAll || !IsNewer(item.Entry.Changed, SeenHere(here).Changed));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // it is gone just now, and its own copy will say why
        }
    }

    /// <summary>
    /// The size and time for the question and <c>Overwrite Older</c>: a link target's, or the link's own if the target
    /// cannot be read.
    /// </summary>
    private static (long Size, DateTime Changed) SeenHere(string path)
    {
        var file = new FileInfo(path);
        try
        {
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true } target)
            {
                file = target;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return (file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// Asks one question at a time, and an "All" answer settles the rest (PLAN.md 7.1). A small file in a lane never
    /// asks: it is asked about later, in order (CopyAllAsync).
    /// </summary>
    /// <param name="another">It is not the file the batch's rule was chosen for (<see cref="Batch.Replaces"/>).</param>
    private async Task<ExistingAnswer> AskAsync(ExistingFile existing, bool another, Batch batch, CancellationToken askToken)
    {
        Func<ExistingFile, CancellationToken, Task<ExistingAnswer>>? ask = AskExisting;
        if (ask is null)
        {
            return ExistingAnswer.Skip;
        }

        try
        {
            await _askOne.WaitAsync(askToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ExistingAnswer.Stop;
        }

        try
        {
            if (batch.SkipAll)
            {
                return ExistingAnswer.SkipAll;
            }

            if (batch.Replaces(another))
            {
                return ExistingAnswer.OverwriteAll;
            }

            if (batch.OverwriteOlder)
            {
                return ExistingAnswer.OverwriteOlder;
            }

            if (askToken.IsCancellationRequested || _stopped)
            {
                return ExistingAnswer.Stop;
            }

            ExistingAnswer answer = await ask(existing, askToken).WaitAsync(askToken).ConfigureAwait(false);

            // Set this before the next question starts, because it reads these first.
            if (answer == ExistingAnswer.OverwriteAll)
            {
                batch.AnswerOverwriteAll();
            }
            else if (answer == ExistingAnswer.SkipAll)
            {
                batch.SkipAll = true;
            }
            else if (answer == ExistingAnswer.OverwriteOlder)
            {
                batch.OverwriteOlder = true;
            }

            return answer;
        }
        catch (OperationCanceledException)
        {
            return ExistingAnswer.Stop;
        }
        finally
        {
            _askOne.Release();
        }
    }

    /// <param name="Skip">Why the file is skipped, under the name of the file there.</param>
    /// <param name="Name">The name of the file there, for later failures.</param>
    private readonly record struct ExistingDecision(bool Overwrite, bool Stop, CopyProblem? Skip, string Name);

    /// <summary>Applies the Overwrite answers and Overwrite Older, and asks one question at a time.</summary>
    /// <param name="name">The name of the file there, which the question is about. It can differ from the name being
    /// copied.</param>
    /// <param name="pathThere">The path of the file there, if it is on the server; null for a file here.</param>
    /// <param name="listed">The source file as the list had it, which may be old.</param>
    /// <param name="now">The source's size and time now, asked only when they matter; null if they cannot be
    /// told.</param>
    /// <param name="sourcePath">The source's path, if it is on the server. Either of the two files can be half of a cut
    /// copy.</param>
    private async Task<ExistingDecision> DecideExistingAsync(
        string name,
        string toFolder,
        long sizeThere,
        DateTime changedThere,
        string? pathThere,
        FileEntry listed,
        Func<Task<(long Size, DateTime Changed)?>> now,
        string? sourcePath,
        bool overwrite,
        bool ask,
        Batch batch,
        CancellationToken askToken)
    {
        // Try Again: overwrite was chosen for the file that was there then. A Synchronise item checks for itself.
        ItemState? state = CurrentItem.Value;
        bool another = state is { There: null, Item: { Seen: null, Last: { Looked: true } last } } && last.There != (sizeThere, changedThere);
        state?.There = (sizeThere, changedThere);
        if (overwrite && !another)
        {
            return Replace();
        }

        if (batch.SkipAll)
        {
            return Skip("already there");
        }

        if (batch.Replaces(another))
        {
            return Replace();
        }

        if (batch.OverwriteOlder)
        {
            return await OnlyOlderAsync((await SourceNowAsync().ConfigureAwait(false)).Changed).ConfigureAwait(false);
        }

        if ((ask || another) && AskExisting is not null)
        {
            if (InLane.Value)
            {
                throw new AskInOrderException();
            }

            (long size, DateTime changed) = await SourceNowAsync().ConfigureAwait(false);
            if (pathThere is null)
            {
                name = LocalCopy.NameOnDisk(Path.Combine(toFolder, name));
            }

            var existing = new ExistingFile(name, toFolder, sizeThere, changedThere, size, changed);
            ExistingAnswer answer = await AskAsync(existing, another, batch, askToken).ConfigureAwait(false);
            switch (answer)
            {
                case ExistingAnswer.Overwrite:
                    return Replace();
                case ExistingAnswer.OverwriteAll:
                    batch.AnswerOverwriteAll();
                    return Replace();
                case ExistingAnswer.OverwriteOlder:
                    batch.OverwriteOlder = true;
                    return await OnlyOlderAsync(changed).ConfigureAwait(false);
                case ExistingAnswer.SkipAll:
                    batch.SkipAll = true;
                    return Skip("already there");
                case ExistingAnswer.Stop:
                    Stop();
                    return new(false, true, null, name);
                default:
                    return Skip("already there");
            }
        }

        return Skip("already there");

        ExistingDecision Replace() => new(true, false, null, name);

        ExistingDecision Skip(string reason) => new(false, false, new CopyProblem(name, reason), name);

        async Task<ExistingDecision> OnlyOlderAsync(DateTime changed)
        {
            if (await IsHalfAsync(pathThere).ConfigureAwait(false))
            {
                return Skip(HalfFile);
            }

            if (await IsHalfAsync(sourcePath).ConfigureAwait(false))
            {
                return new(false, false, new CopyProblem(listed.Name, HalfFile), name); // the source is the half one
            }

            return IsNewer(changed, changedThere) ? Replace() : Skip("not newer");
        }

        async Task<bool> IsHalfAsync(string? path) =>
            path is not null && _continued.HasHalf && _continued.IsHalf(await RealPathAsync(path, batch).ConfigureAwait(false));

        async Task<(long Size, DateTime Changed)> SourceNowAsync()
        {
            try
            {
                if (await now().ConfigureAwait(false) is { } found)
                {
                    return found;
                }
            }
            catch (Exception ex) when (ex is SftpException or IOException or UnauthorizedAccessException)
            {
                // Use the list's values: the copy itself says why the file cannot be read.
            }

            return (listed.Size, listed.Changed);
        }
    }

    /// <summary>The key a half file is remembered by: folder links resolved, or the path as written if that fails.</summary>
    private async Task<string> RealPathAsync(string path, Batch batch)
    {
        try
        {
            string folder = await ResolveServerFolderAsync(batch, _server.Parent(path) ?? "/").ConfigureAwait(false);
            return _server.Join(folder, path[(path.LastIndexOf('/') + 1)..]);
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            return path;
        }
    }

    /// <summary>The server is asked nothing while no file is half.</summary>
    private async Task MarkWholeAsync(string path, Batch batch)
    {
        if (_continued.HasHalf)
        {
            _continued.MarkWhole(await RealPathAsync(path, batch).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Whether a folder here and one on the server are the same, as when it is open here as a network drive (PLAN.md
    /// 7.1). The file is made here and looked for there, because Windows answers "not there" for a network drive from
    /// its cache. Null if no file can be made here.
    /// </summary>
    internal static async Task<bool?> IsOneFolderAsync(string localFolder, Func<string, Task<bool>> isOnServer)
    {
        string name = $"{Guid.NewGuid():N}.shh-part";
        FileStream made;
        try
        {
            made = new FileStream(
                Path.Combine(localFolder, name),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        await using (made)
        {
            return await isOnServer(name).ConfigureAwait(false);
        }
    }

    /// <summary>Even in one folder, two names can be one file (a Windows server's short names).</summary>
    /// <param name="serverPath">The file itself, not a link; null if the link cannot be followed.</param>
    private async Task<LocalSameFile> CheckAcrossSidesAsync(string localPath, string? serverPath, Batch batch)
    {
        if (serverPath is null)
        {
            return LocalSameFile.Unknown;
        }

        (string Here, string There) folders = (Path.GetDirectoryName(localPath) ?? localPath, _server.Parent(serverPath) ?? "/");
        bool? oneFolder = await AskOneFolderAsync(folders.Here, folders.There, batch).ConfigureAwait(false);
        string nameThere = serverPath[(serverPath.LastIndexOf('/') + 1)..];
        bool oneName = string.Equals(Path.GetFileName(localPath), nameThere, StringComparison.OrdinalIgnoreCase);
        if (oneFolder == false && !batch.TwoFolders.ContainsKey(folders) && !LocalCopy.ShowsAtOnce(folders.Here))
        {
            LocalSameFile same = await AskByRenameAsync(localPath, serverPath).ConfigureAwait(false);
            if (oneName && same == LocalSameFile.Different)
            {
                _ = batch.TwoFolders.TryAdd(folders, true);
            }
            else if (oneName && same == LocalSameFile.Same)
            {
                // For later files, and the folder itself after its move.
                batch.OneFolder[folders] = new(() => Task.FromResult<bool?>(true));
            }

            return same;
        }

        return oneFolder switch
        {
            false => LocalSameFile.Different,
            true when oneName => LocalSameFile.Same,
            _ => LocalSameFile.Unknown,
        };
    }

    /// <summary>
    /// For a drive that may hold back a new file (rclone, SSHFS with a cache): it passes a rename on at once, so rename
    /// the file here for a moment. If the server's file is then gone, the two are one.
    /// </summary>
    private async Task<LocalSameFile> AskByRenameAsync(string localPath, string serverPath)
    {
        string aside = $"{localPath}.{Guid.NewGuid().ToString("N")[..8]}.shh-part";
        try
        {
            File.Move(localPath, aside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LocalSameFile.Unknown;
        }

        try
        {
            // This waits less long than a request may, so the file here soon gets its name back.
            Task<SftpFileAttributes?> asked = Task.Run(() => RemoteAttributesAsync(serverPath));
            _ = asked.ContinueWith(static late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return await asked.WaitAsync(StopWait).ConfigureAwait(false) is null ? LocalSameFile.Same : LocalSameFile.Different;
        }
        finally
        {
            await GiveNameBackAsync(aside, localPath).ConfigureAwait(false);
        }
    }

    private static async Task GiveNameBackAsync(string aside, string localPath)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(aside, localPath);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A virus scanner, say, checks the new name first.
                if (waited.Elapsed >= SafeFile.HeldFileWait)
                {
                    throw new IOException($"the file here is now named {Path.GetFileName(aside)}", ex);
                }
            }

            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// False for a folder that would go into itself without end (the server folder open here as a network drive). Asked
    /// once, before anything is made, only of folders with its name on the way, and here also of a network drive's top.
    /// </summary>
    private async Task<bool> GuardAcrossSidesAsync(CopyItem item, Batch batch)
    {
        if (item.JustListed || item.Entry.Kind != FileKind.Folder)
        {
            return true;
        }

        bool toHere = item.Direction == CopyDirection.ToHere;
        string source = PathOf(item);
        string target = toHere ? Path.TrimEndingDirectorySeparator(item.ToFolder) : item.ToFolder;
        for (string? folder = target, above; folder is not null; folder = above)
        {
            above = toHere ? Path.GetDirectoryName(folder) : _server.Parent(folder);
            string name = toHere ? Path.GetFileName(folder) : folder[(folder.LastIndexOf('/') + 1)..];
            if ((string.Equals(name, item.Entry.Name, StringComparison.OrdinalIgnoreCase) || (toHere && above is null && IsOnNetwork(folder))) &&
                (!toHere || await HasWayAsync(source, folder, target).ConfigureAwait(false)) &&
                await IsOneAsync(toHere ? folder : source, toHere ? source : folder).ConfigureAwait(false))
            {
                batch.Skipped.Add(new CopyProblem(item.Entry.Name, "into itself"));
                return false;
            }
        }

        return true;

        async Task<bool> IsOneAsync(string folderHere, string folderThere)
        {
            try
            {
                return await AskOneFolderAsync(folderHere, folderThere, batch).ConfigureAwait(false) == true;
            }
            catch (Exception ex) when (IsNoOneFolder(ex, folderHere))
            {
                // Only here: before removing after a move, a refusal must not count as an answer.
                LeaveIfSilent(ex);
                return false;
            }
        }
    }

    /// <summary>
    /// If the path down to the target is not also in the server folder, the two are not one, and no file has to be
    /// made. Not asked the other way, because Windows answers "not there" for a network drive from its cache.
    /// </summary>
    private async Task<bool> HasWayAsync(string folderThere, string folderHere, string target)
    {
        string way = string.Empty;
        for (string at = target; at != folderHere; at = Path.GetDirectoryName(at)!)
        {
            // A typed target may not exist yet, so it is on neither side.
            if (way.Length > 0 || Directory.Exists(at))
            {
                way = $"/{LocalCopy.NameOnDisk(at)}{way}";
            }
        }

        try
        {
            // A link there can be a folder here.
            return way.Length == 0 ||
                await RemoteAttributesAsync(folderThere + way).ConfigureAwait(false) is { IsDirectory: true } or { IsSymbolicLink: true };
        }
        catch (Exception ex) when (IsNoOneFolder(ex, folderHere))
        {
            LeaveIfSilent(ex);
            return false;
        }
        catch (SftpException)
        {
            return true; // maybe a network drive: the small file will tell, without asking about a private folder
        }
    }

    /// <summary>
    /// The server refused this check. The copy goes on, but not to or from a network drive (maybe that server's), and
    /// not after no answer, unless the copy was stopped.
    /// </summary>
    private bool IsNoOneFolder(Exception refusal, string folderHere) =>
        IsSilence(refusal) ? _stopped : refusal is SftpException && !IsOnNetwork(Path.GetPathRoot(folderHere) ?? folderHere);

    private static bool IsOnNetwork(string root) =>
        root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network;

    /// <summary>
    /// A moved, empty folder goes only if it and the destination are known to be two, or the files would be lost.
    /// Records why it stays.
    /// </summary>
    private async Task<bool> MayRemoveMovedFolderAsync(string folderHere, string folderThere, FileEntry entry, Batch batch) =>
        MayRemoveMovedFolder(await AskOneFolderAsync(folderHere, folderThere, batch).ConfigureAwait(false), entry, batch);

    private static bool MayRemoveMovedFolder(bool? isOneFolder, FileEntry entry, Batch batch)
    {
        switch (isOneFolder)
        {
            case false:
                return true;
            case true:
                batch.Skipped.Add(new CopyProblem(entry.Name, "the same file"));
                return false;
            default:
                batch.Failed.Add(new CopyProblem(entry.Name, OriginalKept));
                return false;
        }
    }

    /// <summary><see cref="IsOneFolderAsync"/>, asked once per batch for each pair of folders, however many files wait.</summary>
    private async Task<bool?> AskOneFolderAsync(string folderHere, string folderThere, Batch batch)
    {
        try
        {
            return await batch.OneFolder.GetOrAdd(
                (folderHere, folderThere),
                folders => new(() => IsOneFolderAsync(
                    folders.Here,
                    async name => await RemoteAttributesAsync(_server.Join(folders.There, name)).ConfigureAwait(false) is not null)))
                .Value.ConfigureAwait(false);
        }
        catch
        {
            // No answer: the next file asks again.
            batch.OneFolder.TryRemove((folderHere, folderThere), out _);
            throw;
        }
    }
}
