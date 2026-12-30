using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// A new file on the server: its part, and giving it its name.
public sealed partial class CopyQueue
{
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
                // As for an upload, one lstat shows whether the name was taken meanwhile.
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
}
