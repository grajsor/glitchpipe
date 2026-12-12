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

            var files = new List<(string Path, string Name)>();
            var folders = new List<(string Path, string Name)>();
            await foreach (ISftpFile child in channel.ListDirectoryAsync(path, stop).ConfigureAwait(false))
            {
                if (child.Name is not ("." or ".."))
                {
                    var entry = (Path: Join(path, child.Name), Name: child.Name);
                    if (child.IsDirectory && !child.IsSymbolicLink)
                    {
                        folders.Add(entry);
                    }
                    else
                    {
                        files.Add(entry);
                    }
                }
            }

            // A folder's plain files go up to CopyQueue.Lanes at a time: each is
            // one round trip, and six at once is what the copy engine already
            // does for small files (vetting F-5). Its folders follow them, depth
            // first as before.
            if (files.Count > 0)
            {
                using var gate = new SemaphoreSlim(CopyQueue.Lanes);
                await Task.WhenAll(files.Select(async file =>
                {
                    await gate.WaitAsync(stop).ConfigureAwait(false);
                    try
                    {
                        await RunAsync(channel, file.Path, file.Name, folder: false, gone, failed, stop).ConfigureAwait(false);
                    }
                    finally
                    {
                        _ = gate.Release();
                    }
                })).ConfigureAwait(false);
            }

            foreach ((string childPath, string childName) in folders)
            {
                stop.ThrowIfCancellationRequested();
                await RunAsync(channel, childPath, childName, folder: true, gone, failed, stop).ConfigureAwait(false);
            }

            stop.ThrowIfCancellationRequested();
            await channel.DeleteDirectoryAsync(path, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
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
