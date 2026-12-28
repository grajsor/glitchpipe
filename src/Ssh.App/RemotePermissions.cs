using System.IO;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>
/// Changes permissions on the server, inside folders too when asked (PLAN.md 7.1). Each mode is read just before
/// writing, as the listing can be old. Links are never followed or changed.
/// </summary>
internal sealed class RemotePermissions(
    PermissionChange change,
    bool inside,
    Func<Exception, bool> gone,
    IProgress<int> progress,
    CancellationToken stop)
{
    /// <summary>Milliseconds between progress reports.</summary>
    private const int ShownEvery = 250;

    /// <summary>Needed to walk into a folder.</summary>
    private const int OwnerReadRun = 0x140;

    private readonly Lock _lock = new();
    private readonly List<CopyProblem> _failed = [];
    private readonly List<string> _links = [];
    private long _shown = Environment.TickCount64;
    private int _done;

    /// <summary>Set when a worker throws (stop or lost connection): the others take no more names.</summary>
    private volatile bool _over;

    public int Changed { get; private set; }

    public string LastChanged { get; private set; } = string.Empty;

    public IReadOnlyList<CopyProblem> Failed => _failed;

    /// <summary>Selected names that are links.</summary>
    public IReadOnlyList<string> Links => _links;

    /// <summary>Throws on stop or lost connection; a name's own failure is in <see cref="Failed"/>.</summary>
    public Task RunAsync(ISftpClient channel, IReadOnlyList<Target> selected) => VisitAllAsync(channel, selected, selected: true);

    /// <summary>Files side by side, then folders one by one.</summary>
    private async Task VisitAllAsync(ISftpClient channel, IReadOnlyList<Target> targets, bool selected)
    {
        Target[] files = [.. targets.Where(target => !target.Folder)];
        int next = -1;
        async Task WorkAsync()
        {
            int i;
            while (!_over && (i = Interlocked.Increment(ref next)) < files.Length)
            {
                try
                {
                    await VisitAsync(channel, files[i], selected).ConfigureAwait(false);
                }
                catch
                {
                    _over = true;
                    throw;
                }
            }
        }

        // SSH.NET writes attributes only synchronously, hence the threads.
        await Task.WhenAll(Enumerable.Range(0, Math.Min(CopyQueue.Lanes, files.Length)).Select(_ => Task.Run(WorkAsync))).ConfigureAwait(false);
        foreach (Target folder in targets.Where(target => target.Folder))
        {
            await VisitAsync(channel, folder, selected).ConfigureAwait(false);
        }
    }

    private async Task VisitAsync(ISftpClient channel, Target target, bool selected)
    {
        bool written = false;
        Exception? problem = null;
        try
        {
            stop.ThrowIfCancellationRequested();
            SftpFileAttributes found = await channel.GetAttributesAsync(target.Path, stop).ConfigureAwait(false);
            if (found.IsSymbolicLink)
            {
                if (selected)
                {
                    lock (_lock)
                    {
                        _links.Add(target.Name);
                    }
                }

                return;
            }

            if (!SaysWhatItIs(found))
            {
                // Writing to a link would change its target.
                throw new IOException("the server does not say what it is");
            }

            int was = ModeOf(found);
            int wanted = change.NewMode(was, found.IsDirectory, selected);
            bool walk = found.IsDirectory && inside && change.Inside != 0;

            // Rights the owner loses are removed after the content, rights it gains are added before it.
            int loses = walk ? was & ~wanted & OwnerReadRun : 0;
            if (loses == 0 || (wanted & ~was & OwnerReadRun) != 0)
            {
                try
                {
                    written = Write(channel, target.Path, found, wanted | loses);
                    if (written)
                    {
                        // Count now, or a stop inside would forget it.
                        CountChanged(target.Name);
                    }
                }
                catch (Exception ex) when (IsFailure(ex))
                {
                    problem = ex;
                }
            }

            if (walk)
            {
                List<Target> children = [];
                try
                {
                    children = await ListAsync(channel, target).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFailure(ex))
                {
                    problem ??= ex;
                }

                await VisitAllAsync(channel, children, selected: false).ConfigureAwait(false);
            }

            if (loses != 0)
            {
                stop.ThrowIfCancellationRequested();
                found = await channel.GetAttributesAsync(target.Path, stop).ConfigureAwait(false);
                if (!found.IsDirectory)
                {
                    throw new IOException("it is no longer a folder");
                }

                if (Write(channel, target.Path, found, change.NewMode(ModeOf(found), folder: true, selected)) && !written)
                {
                    CountChanged(target.Name);
                }
            }
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            problem ??= ex;
        }

        CountDone(target.Name, problem);
    }

    /// <summary>Without links, and without files nothing would change in.</summary>
    private async Task<List<Target>> ListAsync(ISftpClient channel, Target folder)
    {
        var children = new List<Target>();
        await foreach (ISftpFile child in RemoteFiles.NamesAsync(channel, folder.Path, stop).ConfigureAwait(false))
        {
            if (child.IsSymbolicLink ||
                (child.IsRegularFile && change.ReachInside(folder: false) == 0))
            {
                continue;
            }

            children.Add(new Target(folder.Path == "/" ? "/" + child.Name : folder.Path + "/" + child.Name, $"{folder.Name}/{child.Name}", child.IsDirectory));
        }

        return children;
    }

    /// <summary>False, sending nothing, when the mode is already right.</summary>
    private static bool Write(ISftpClient channel, string path, SftpFileAttributes found, int mode)
    {
        if (ModeOf(found) == mode)
        {
            return false;
        }

        // Only what differs from the attributes read is sent: the mode, no size, owner or time.
        found.SetPermissions(PermissionChange.Digits(mode));
        channel.SetAttributes(path, found);
        return true;
    }

    private void CountChanged(string name)
    {
        lock (_lock)
        {
            Changed++;
            LastChanged = name;
        }
    }

    private void CountDone(string name, Exception? problem)
    {
        lock (_lock)
        {
            _done++;
            if (problem is not null)
            {
                _failed.Add(new CopyProblem(name, RemoteFiles.WhyNot(name, problem)));
            }

            if (Environment.TickCount64 - _shown >= ShownEvery)
            {
                _shown = Environment.TickCount64;
                progress.Report(_done);
            }
        }
    }

    private bool IsFailure(Exception ex) => ex is not OperationCanceledException && !gone(ex);

    /// <summary>A server may leave out the mode or the file kind.</summary>
    private static bool SaysWhatItIs(SftpFileAttributes found) =>
        found.IsDirectory || found.IsRegularFile || found.IsSocket || found.IsNamedPipe || found.IsBlockDevice || found.IsCharacterDevice;

    private static int ModeOf(SftpFileAttributes found) =>
        (found.IsUIDBitSet ? 0x800 : 0) | (found.IsGroupIDBitSet ? 0x400 : 0) | (found.IsStickyBitSet ? 0x200 : 0) |
        (found.OwnerCanRead ? 0x100 : 0) | (found.OwnerCanWrite ? 0x80 : 0) | (found.OwnerCanExecute ? 0x40 : 0) |
        (found.GroupCanRead ? 0x20 : 0) | (found.GroupCanWrite ? 0x10 : 0) | (found.GroupCanExecute ? 0x8 : 0) |
        (found.OthersCanRead ? 0x4 : 0) | (found.OthersCanWrite ? 0x2 : 0) | (found.OthersCanExecute ? 0x1 : 0);

    /// <summary>
    /// <c>Name</c> includes the folders before it. <c>Folder</c> is the listing's word and only decides what runs side
    /// by side.
    /// </summary>
    internal sealed record Target(string Path, string Name, bool Folder);
}
