using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>Deletes a name on the server. A link is removed, never followed, at any depth.</summary>
internal static class RemoteDelete
{
    public static async Task RunAsync(SftpClient channel, string path, string name, bool folder, Func<bool> stopped, Action<string, Exception> failed)
    {
        try
        {
            if (!folder)
            {
                await channel.DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var children = new List<(string Path, string Name, bool Folder, bool Link)>();
            await foreach (ISftpFile child in channel.ListDirectoryAsync(path, CancellationToken.None).ConfigureAwait(false))
            {
                if (child.Name is not ("." or ".."))
                {
                    children.Add((Join(path, child.Name), child.Name, child.IsDirectory, child.IsSymbolicLink));
                }
            }

            foreach (var child in children)
            {
                if (stopped())
                {
                    return;
                }

                await RunAsync(channel, child.Path, child.Name, child.Folder && !child.Link, stopped, failed).ConfigureAwait(false);
            }

            if (stopped())
            {
                return;
            }

            await channel.DeleteDirectoryAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is SshConnectionException or ObjectDisposedException)
            {
                throw;
            }

            failed(name, ex);
        }
    }

    private static string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
}
