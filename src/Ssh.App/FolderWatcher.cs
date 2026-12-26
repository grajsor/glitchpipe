using System.IO;

namespace Ssh.App;

/// <summary>
/// Watches one folder of this PC for a pane (PLAN.md 7.1). A watcher keeps its folder open, and Windows renames, moves and
/// deletes no folder while one inside it is open: whoever does that here has the app's watchers let go first, those of
/// every tab and window (<see cref="LetGo"/>), and they watch again when it is done.
/// </summary>
internal sealed class FolderWatcher : IDisposable
{
    private static readonly Lock Gate = new();
    private static readonly List<FolderWatcher> All = [];

    /// <summary>The folders that are being renamed, moved or deleted right now.</summary>
    private static readonly List<string> Busy = [];

    private readonly Action _changed;
    private readonly Action<FolderWatcher> _ended;

    /// <summary>Null while it has let go.</summary>
    private FileSystemWatcher? _watcher;

    /// <summary>Where the path really leads: a junction or a drive made with subst is another way to the same folder.</summary>
    private string? _final;
    private bool _disposed;

    /// <summary>Throws as Windows' own watcher does when the folder cannot be watched.</summary>
    /// <param name="changed">Something in the folder changed, or may have while nobody watched; on any thread.</param>
    /// <param name="ended">It watches no longer: too much at once, or the folder is gone; on any thread.</param>
    public FolderWatcher(string folder, Action changed, Action<FolderWatcher> ended)
    {
        Path = folder;
        _changed = changed;
        _ended = ended;
        lock (Gate)
        {
            All.Add(this);
        }

        try
        {
            Start();
        }
        catch
        {
            Dispose();
            throw;
        }

        // Off the window's thread: a share can take long to answer.
        _ = Task.Run(() =>
        {
            string? final = FinalPath(folder);
            lock (Gate)
            {
                _final = final;
            }
        });
    }

    public string Path { get; }

    /// <summary>It ended because Windows cannot watch this folder at all.</summary>
    public bool Refused { get; private set; }

    /// <summary>
    /// No watcher of the app holds one of these folders, or one inside it, until the answer is disposed. Not for the
    /// window's thread: a share can take long to answer.
    /// </summary>
    public static IDisposable LetGo(IReadOnlyList<string> paths)
    {
        var folders = new List<string>();
        foreach (string path in paths.Where(Directory.Exists))
        {
            folders.Add(path);
            if (FinalPath(path) is { } final)
            {
                folders.Add(final);
            }
        }

        lock (Gate)
        {
            Busy.AddRange(folders);
            foreach (FolderWatcher watcher in All.Where(watcher => watcher.IsBusy))
            {
                watcher._watcher?.Dispose();
                watcher._watcher = null;
            }
        }

        return new Release(folders);
    }

    public void Dispose()
    {
        lock (Gate)
        {
            _disposed = true;
            _ = All.Remove(this);
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    /// <summary>Inside the lock.</summary>
    private bool IsBusy => Busy.Exists(top =>
        FileView.IsInFolder(local: true, Path, top) || (_final is { } final && FileView.IsInFolder(local: true, final, top)));

    /// <summary>Not while the folder is busy: <see cref="WatchAgain"/> comes back for it.</summary>
    private void Start()
    {
        lock (Gate)
        {
            if (IsBusy)
            {
                return;
            }
        }

        // Outside the lock: on a share that is gone it takes long.
        var watcher = new FileSystemWatcher(Path)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size |
                           NotifyFilters.LastWrite | NotifyFilters.Attributes,
            IncludeSubdirectories = false,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Created += (_, _) => _changed();
        watcher.Deleted += (_, _) => _changed();
        watcher.Changed += (_, _) => _changed();
        watcher.Renamed += (_, _) => _changed();
        watcher.Error += (_, e) =>
        {
            // ERROR_INVALID_FUNCTION and ERROR_NOT_SUPPORTED: the drive or share has no notices, and will not have any later.
            Refused = e.GetException() is System.ComponentModel.Win32Exception { NativeErrorCode: 1 or 50 };
            _ended(this);
        };
        try
        {
            watcher.EnableRaisingEvents = true;
            lock (Gate)
            {
                if (!_disposed && _watcher is null && !IsBusy)
                {
                    _watcher = watcher;
                    return;
                }
            }
        }
        catch
        {
            watcher.Dispose();
            throw;
        }

        watcher.Dispose();
    }

    private static void WatchAgain(List<string> folders)
    {
        List<FolderWatcher> waiting;
        lock (Gate)
        {
            foreach (string folder in folders)
            {
                _ = Busy.Remove(folder);
            }

            waiting = [.. All.Where(watcher => watcher._watcher is null && !watcher.IsBusy)];
        }

        foreach (FolderWatcher watcher in waiting)
        {
            try
            {
                watcher.Start();
                watcher._changed();
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                watcher._ended(watcher);
            }
        }
    }

    private static string? FinalPath(string folder)
    {
        try
        {
            return LocalCopy.FinalPath(folder);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed class Release(List<string> folders) : IDisposable
    {
        public void Dispose()
        {
            // Most often it was a file, and nobody has let go.
            if (folders.Count > 0)
            {
                WatchAgain(folders);
            }
        }
    }
}
