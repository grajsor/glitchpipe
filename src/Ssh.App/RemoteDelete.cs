using System.IO;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>
/// Deletes a name on the server. A link is removed, never followed, at any depth. A folder of a
/// synchronise (<c>seen</c>) goes only as its list showed it: each one inside is looked at once
/// more, right before what is in it goes. What fails in a folder is told with the folders before it.
/// A folder can take long: <c>answered</c> hears of every answer inside it.
/// </summary>
internal static class RemoteDelete
{
    public static async Task RunAsync(
        SftpClient channel,
        string path,
        string name,
        bool folder,
        Func<Exception, bool> gone,
        Action<string, Exception> failed,
        CancellationToken stop,
        SeenFolder? seen = null,
        Action? answered = null)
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
            if (seen is not null && !attributes.IsDirectory)
            {
                throw new IOException(CopyQueue.ChangedMeanwhile);
            }

            if (attributes.IsSymbolicLink)
            {
                await channel.DeleteFileAsync(path, stop).ConfigureAwait(false);
                return;
            }

            var children = new List<Child>();
            if (seen is not null)
            {
                IReadOnlyList<FileEntry> now = await SeenFolder.ListAsync(channel, path, stop).ConfigureAwait(false);
                if (!seen.Holds(now))
                {
                    throw new IOException(CopyQueue.ChangedMeanwhile);
                }

                children.AddRange(now.Select(entry => new Child(Join(path, entry.Name), entry.Name, entry.Kind == FileKind.Folder)));
            }
            else
            {
                await foreach (ISftpFile child in channel.ListDirectoryAsync(path, stop).ConfigureAwait(false))
                {
                    if (child.Name is not ("." or ".."))
                    {
                        children.Add(new Child(Join(path, child.Name), child.Name, child.IsDirectory && !child.IsSymbolicLink));
                    }
                }
            }

            answered?.Invoke();

            // In the listing's order, as before: a run of plain files goes up to
            // CopyQueue.Lanes at a time (each is one round trip, vetting F-5), a
            // folder waits for the run before it and is walked depth first, and
            // failures are reported in the listing's order (vetting R3-9).
            int at = 0;
            while (at < children.Count)
            {
                stop.ThrowIfCancellationRequested();
                if (children[at].Folder)
                {
                    await RunAsync(channel, children[at].Path, $"{name}/{children[at].Name}", folder: true, gone, failed, stop, seen?.Folders[children[at].Name], answered).ConfigureAwait(false);
                    at++;
                    continue;
                }

                int end = at;
                while (end < children.Count && !children[end].Folder)
                {
                    end++;
                }

                await DeleteFilesAsync(channel, name, children, at, end, gone, failed, answered, stop).ConfigureAwait(false);
                at = end;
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

    /// <summary>
    /// Deletes the plain files <paramref name="from"/> to <paramref name="to"/>
    /// with up to <see cref="CopyQueue.Lanes"/> workers over one index, then
    /// reports their failures in order.
    /// </summary>
    private static async Task DeleteFilesAsync(
        SftpClient channel,
        string folder,
        List<Child> children,
        int from,
        int to,
        Func<Exception, bool> gone,
        Action<string, Exception> failed,
        Action? answered,
        CancellationToken stop)
    {
        var failures = new Exception?[to - from];
        int next = from - 1;
        int quit = 0;
        async Task WorkAsync()
        {
            int i;
            while (Volatile.Read(ref quit) == 0 && (i = Interlocked.Increment(ref next)) < to)
            {
                try
                {
                    await channel.DeleteFileAsync(children[i].Path, stop).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !gone(ex))
                {
                    failures[i - from] = ex;
                }
                catch
                {
                    Volatile.Write(ref quit, 1);
                    throw;
                }

                answered?.Invoke();
            }
        }

        int workers = Math.Min(CopyQueue.Lanes, to - from);
        var running = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            running[w] = WorkAsync();
        }

        await Task.WhenAll(running).ConfigureAwait(false);
        for (int i = 0; i < failures.Length; i++)
        {
            if (failures[i] is { } ex)
            {
                failed($"{folder}/{children[from + i].Name}", ex);
            }
        }
    }

    private readonly record struct Child(string Path, string Name, bool Folder);

    private static string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
}
