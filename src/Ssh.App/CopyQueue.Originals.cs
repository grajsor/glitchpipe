using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// An original is removed only once its copy is whole.
public sealed partial class CopyQueue
{
    private static Task<bool> MoveLocalSourceAfterCopy(string sourcePath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        (long Size, DateTime Changed)? after = LocalSource(sourcePath);
        var copied = new FileInfo(destination);
        if (before is not { } start || after is not { } now ||
            start.Size != now.Size || start.Changed != now.Changed ||
            !copied.Exists || copied.Length != start.Size)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, "copied, but it changed meanwhile: the original is kept"));
            return Task.FromResult(false);
        }

        try
        {
            File.Delete(sourcePath);
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            batch.Failed.Add(new CopyProblem(entry.Name, $"copied, but the original could not be removed: {OneLine(ex.Message)}"));
            return Task.FromResult(false);
        }
    }

    private async Task<bool> MoveServerSourceAfterCopyAsync(string sourcePath, FileEntry entry, SftpFileAttributes start, string destination, Batch batch)
    {
        // The original is checked last, so only the delete follows.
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

    private async Task<bool> MoveRemoteSourceAsync(string remotePath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        (long Size, DateTime Changed)? after = await RemoteSourceAsync(remotePath).ConfigureAwait(false);
        long copied = new FileInfo(destination).Length;
        if (after is null && copied == before?.Size)
        {
            return true; // removed by someone else: it is here now and not there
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

    private async Task<bool> MoveLocalSourceAsync(string localPath, FileEntry entry, (long Size, DateTime Changed)? before, string destination, Batch batch)
    {
        // The local file is checked last, so only the delete follows.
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
}
