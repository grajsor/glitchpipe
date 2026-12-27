using System.IO;
using System.Runtime.ExceptionServices;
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

                List<Child> files = children.GetRange(at, end - at);
                FilesRun run = await DeleteFilesAsync(channel, [.. files.Select(file => file.Path)], null, answered, gone, stop, stop).ConfigureAwait(false);
                if (run.End is not null)
                {
                    ExceptionDispatchInfo.Throw(run.End);
                }

                for (int i = 0; i < files.Count; i++)
                {
                    if (run.Failures[i] is { } ex)
                    {
                        failed($"{name}/{files[i].Name}", ex);
                    }
                }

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
    /// Deletes plain files with up to <see cref="CopyQueue.Lanes"/> workers over one index: each is one round trip, and
    /// the server's OK says that it is gone. After <paramref name="stop"/>, or a failure that <paramref name="ends"/> it, no
    /// other is asked for; those under way are given up only with <paramref name="abandon"/>.
    /// </summary>
    public static async Task<FilesRun> DeleteFilesAsync(
        SftpClient channel,
        string[] paths,
        Action<int>? asks,
        Action? answered,
        Func<Exception, bool> ends,
        CancellationToken stop,
        CancellationToken abandon)
    {
        var failures = new Exception?[paths.Length];
        int next = -1;
        Exception? end = null;
        async Task WorkAsync()
        {
            int i;
            while (Volatile.Read(ref end) is null)
            {
                if (stop.IsCancellationRequested)
                {
                    _ = Interlocked.CompareExchange(ref end, new OperationCanceledException(stop), null);
                    return;
                }

                if ((i = Interlocked.Increment(ref next)) >= paths.Length)
                {
                    return;
                }

                try
                {
                    asks?.Invoke(i);
                    await channel.DeleteFileAsync(paths[i], abandon).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failures[i] = ex;
                    if (ex is OperationCanceledException || ends(ex))
                    {
                        _ = Interlocked.CompareExchange(ref end, ex, null);
                        return;
                    }
                }

                answered?.Invoke();
            }
        }

        int workers = Math.Min(CopyQueue.Lanes, paths.Length);
        var running = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            running[w] = WorkAsync();
        }

        await Task.WhenAll(running).ConfigureAwait(false);
        return new FilesRun(Math.Min(next + 1, paths.Length), failures, end);
    }

    /// <summary>What became of files that were deleted side by side.</summary>
    /// <param name="Asked">So many, from the first on, were asked for; the others were not touched.</param>
    /// <param name="Failures">Why each of them did not go, or had no answer; null for one that is gone.</param>
    /// <param name="End">What ended it before the last one; null when all were answered.</param>
    internal readonly record struct FilesRun(int Asked, Exception?[] Failures, Exception? End);

    private readonly record struct Child(string Path, string Name, bool Folder);

    private static string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
}
