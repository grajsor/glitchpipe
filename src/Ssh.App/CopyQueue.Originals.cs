using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// An original is removed only once its copy is whole.
public sealed partial class CopyQueue
{
    /// <summary>Removes a moved file's original (PLAN.md 7.1), if the copy has its size and it is as it was before the copy. Records why it stays.</summary>
    /// <param name="now">The original as it is now; null when it is gone.</param>
    /// <param name="copied">The copy's length; null when there is none.</param>
    private async Task<bool> RemoveOriginalAsync(FileEntry entry, (long Size, DateTime Changed)? before, (long Size, DateTime Changed)? now, long? copied, Func<Task> delete, Batch batch)
    {
        if (before is not { } start || now is not { } current ||
            start.Size != current.Size || start.Changed != current.Changed ||
            copied != start.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return false;
        }

        try
        {
            await delete().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LeaveIfSilent(ex);
            batch.Failed.Add(new CopyProblem(entry.Name, OriginalNotRemoved(ex)));
            return false;
        }
    }

    private Task<bool> MoveLocalSourceAfterCopy(string sourcePath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        (long Size, DateTime Changed)? after = LocalSource(sourcePath);
        var copied = new FileInfo(destination);
        return RemoveOriginalAsync(entry, before, after, copied.Exists ? copied.Length : null, () =>
        {
            File.Delete(sourcePath);
            return Task.CompletedTask;
        }, batch);
    }

    private async Task<bool> MoveServerSourceAfterCopyAsync(string sourcePath, FileEntry entry, SftpFileAttributes start, string destination, Batch batch)
    {
        // The original is checked last, so only the delete follows.
        SftpFileAttributes? copied = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        SftpFileAttributes? after = await RemoteAttributesAsync(sourcePath).ConfigureAwait(false);
        return await RemoveOriginalAsync(
            entry,
            ((long)start.Size, start.LastWriteTimeUtc),
            after is null ? null : ((long)after.Size, after.LastWriteTimeUtc),
            copied is null ? null : (long)copied.Size,
            async () =>
            {
                await Channel().DeleteFileAsync(sourcePath, CancellationToken.None).ConfigureAwait(false);
            },
            batch).ConfigureAwait(false);
    }

    private async Task<bool> MoveRemoteSourceAsync(string remotePath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        (long Size, DateTime Changed)? after = await RemoteSourceAsync(remotePath).ConfigureAwait(false);
        long copied = new FileInfo(destination).Length;
        if (after is null && copied == before?.Size)
        {
            return true; // removed by someone else: it is here now and not there
        }

        return await RemoveOriginalAsync(entry, before, after, copied, async () =>
        {
            try
            {
                await Channel().DeleteFileAsync(remotePath, CancellationToken.None).ConfigureAwait(false);
                await MarkWholeAsync(remotePath, batch).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException)
            {
            }
        }, batch).ConfigureAwait(false);
    }

    private async Task<bool> MoveLocalSourceAsync(string localPath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        // The local file is checked last, so only the delete follows.
        SftpFileAttributes? copied = await RemoteAttributesAsync(destination).ConfigureAwait(false);
        (long Size, DateTime Changed)? after = LocalSource(localPath);
        return await RemoveOriginalAsync(entry, before, after, copied is null ? null : (long)copied.Size, () =>
        {
            File.Delete(localPath);
            return Task.CompletedTask;
        }, batch).ConfigureAwait(false);
    }
}
