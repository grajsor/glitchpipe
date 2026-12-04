using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>Deletes a name on the server. A link is removed, never followed, at any depth.</summary>
internal static class RemoteDelete
{
    public static async Task RunAsync(
        SftpClient channel,
        string path,
        string name,
        bool folder,
        Func<Exception, bool> gone,
        Action<string, Exception> failed,
        CancellationToken stop)
    {
        try
        {
            if (!folder)
            {
                await channel.DeleteFileAsync(path, stop).ConfigureAwait(false);
                return;
            }

            // The listing that chose this name can be old: read it again before
            // walking into it, so a folder that is a link by now is removed as
            // the link it is.
            SftpFileAttributes attributes = await channel.GetAttributesAsync(path, stop).ConfigureAwait(false);
            if (attributes.IsSymbolicLink)
            {
                await channel.DeleteFileAsync(path, stop).ConfigureAwait(false);
                return;
            }

            var children = new List<(string Path, string Name, bool Folder, bool Link)>();
            await foreach (ISftpFile child in channel.ListDirectoryAsync(path, stop).ConfigureAwait(false))
            {
                if (child.Name is not ("." or ".."))
                {
                    children.Add((Join(path, child.Name), child.Name, child.IsDirectory, child.IsSymbolicLink));
                }
            }

            foreach (var child in children)
            {
                stop.ThrowIfCancellationRequested();
                await RunAsync(channel, child.Path, child.Name, child.Folder && !child.Link, gone, failed, stop).ConfigureAwait(false);
            }

            stop.ThrowIfCancellationRequested();
            await channel.DeleteDirectoryAsync(path, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (gone(ex))
            {
                throw;
            }

            failed(name, ex);
        }
    }

    private static string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
}
