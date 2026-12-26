using System.IO;

namespace Ssh.App;

/// <summary>This PC's files (PLAN.md 7.1). <c>""</c> is the list of drives.</summary>
public sealed class LocalFiles : IFileSide
{
    public LocalFiles()
    {
        Home = Environment.GetEnvironmentVariable("SSH_FILES_HOME") is { Length: > 0 } home
            ? home
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public string Home { get; }

    public string? Parent(string folder)
    {
        if (folder.Length == 0)
        {
            return null;
        }

        string full = Full(folder);
        string root = Path.GetPathRoot(full) ?? string.Empty;
        if (string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return Path.GetDirectoryName(full) is { Length: > 0 } parent ? parent : string.Empty;
    }

    /// <summary>
    /// A pane's folder in full. With a <c>~</c> in it, as in <c>Z:\~snapshot</c>, it is taken as it is, a whole path
    /// already: GetFullPath would ask the drive for a long name, on the window's thread.
    /// </summary>
    internal static string Full(string folder) => folder.Contains('~', StringComparison.Ordinal) ? folder : Path.GetFullPath(folder);

    public string Join(string folder, string name) => folder.Length == 0 ? name : Path.Combine(folder, name);

    /// <summary>Why a path that <see cref="LacksDrive"/> is refused.</summary>
    internal const string NotWhole = "type the whole path";

    /// <summary><c>D:</c> alone is the drive's top, not the folder the app happens to work in there.</summary>
    internal static bool IsDrive(string path) => path.Length == 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    /// <summary><c>D:sub</c> depends on the app's own working folder; <c>\sub</c> is on the drive shown, and the list of drives is on none.</summary>
    internal static bool LacksDrive(string path, string current) =>
        Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path) && !IsDrive(path) && (path[0] is not ('\\' or '/') || current.Length == 0);

    /// <summary>
    /// <c>~</c>, <c>%APPDATA%</c> and the like filled in; not a name of the path that is there with its signs: Copy Path
    /// writes it so, and it could not be reached in any other way.
    /// </summary>
    internal string Filled(string typed, string current)
    {
        string path = typed == "~" ? Home
            : typed.StartsWith("~/", StringComparison.Ordinal) || typed.StartsWith("~\\", StringComparison.Ordinal) ? Path.Join(Home, typed[2..])
            : typed;
        if (Environment.ExpandEnvironmentVariables(path) == path)
        {
            return path;
        }

        var filled = new System.Text.StringBuilder(path.Length);
        for (int start = 0; start < path.Length;)
        {
            int separator = path.IndexOfAny(['\\', '/'], start);
            int end = separator < 0 ? path.Length : separator;
            string name = path[start..end];
            string value = Environment.ExpandEnvironmentVariables(name);
            _ = filled.Append(value == name || Path.Exists(Path.GetFullPath(filled + name, current.Length == 0 ? Home : current)) ? name : value);
            if (separator >= 0)
            {
                _ = filled.Append(path[separator]);
            }

            start = end + 1;
        }

        return filled.ToString();
    }

    // Off the caller's thread, which may be the window's: a name with % is looked for.
    public Task<string> ResolveAsync(string typed, string current) => Task.Run(() => Resolve(typed, current));

    private string Resolve(string typed, string current)
    {
        string path = typed.Length == 0 ? Home : Filled(typed, current);
        if (IsDrive(path))
        {
            path += "\\";
        }
        else if (LacksDrive(path, current))
        {
            throw new IOException(NotWhole);
        }

        // Anywhere in the path, not only at its end; behind \\?\ Windows takes the names as they are.
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            path.Split('\\', '/').FirstOrDefault(LeadsElsewhere) is { } name)
        {
            throw new IOException(FileNames.LeadsToNeighbour(name));
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, current.Length == 0 ? Home : current));
    }

    private static bool LeadsElsewhere(string name) => name is not ("." or "..") && FileNames.LeadsToNeighbour(name) is not null;

    public Task<(string Folder, string? Name)?> LocateAsync(string typed, string current) => Task.Run<(string, string?)?>(() =>
    {
        int start = typed.LastIndexOfAny(['\\', '/']) + 1;
        string name = typed[start..];
        if (LeadsElsewhere(name))
        {
            // Asked by its path, Windows would answer for the neighbour: the folder's list has the names as they are.
            string folder = Resolve(start == 0 ? "." : typed[..start], current);
            return Enumerate(folder).FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } found ? null
                : found.Kind == FileKind.Folder ? (Path.Combine(folder, name), null)
                : (folder, name);
        }

        // Asked once: a share that does not answer takes its time for every question.
        var there = new FileInfo(Resolve(typed, current));
        return there.Exists ? (there.DirectoryName!, there.Name)
            : (int)there.Attributes != -1 ? (there.FullName, null)
            : null;
    });

    public async Task<IReadOnlyList<FileEntry>> ListAsync(string folder, CancellationToken cancellationToken = default)
    {
        Task<IReadOnlyList<FileEntry>> listed = Task.Run<IReadOnlyList<FileEntry>>(() =>
        {
            if (folder.Length == 0)
            {
                return DriveInfo.GetDrives()
                    .Select(drive => new FileEntry(drive.Name, FileKind.Folder, 0, DateTime.MinValue, false))
                    .ToList();
            }

            var entries = new List<FileEntry>();
            foreach (FileEntry entry in Enumerate(folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                entries.Add(entry);
            }

            return entries;
        }, cancellationToken);
        try
        {
            return await listed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Windows may hold it, for a drive that sleeps say: left alone, and what it ends with is nobody's fault to report.
            _ = listed.ContinueWith(static left => _ = left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>What a folder holds, one by one as Windows gives it; not for the list of drives.</summary>
    internal static IEnumerable<FileEntry> Enumerate(string folder) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos().Select(Entry);

    /// <summary>One path's entry, as a list shows it; null when it is not there.</summary>
    public static FileEntry? Entry(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        return info.Exists ? Entry(info) : null;
    }

    /// <summary>
    /// A listed file with the size and time it has itself: Windows' list of a folder is behind for a
    /// file a program still has open, or one changed through another hard link. A file that is gone
    /// or cannot be asked stays as it was listed.
    /// </summary>
    internal static FileEntry Asked(string folder, FileEntry listed)
    {
        // Windows drops the last dot or blank of a name: it would answer for another file.
        if (FileNames.WindowsProblem(listed.Name) is not null)
        {
            return listed;
        }

        try
        {
            var info = new FileInfo(Path.Combine(folder, listed.Name));
            return info.Exists && Entry(info) is { Kind: FileKind.File } now ? now : listed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return listed;
        }
    }

    /// <summary>FILE_ATTRIBUTE_OFFLINE, RECALL_ON_OPEN and RECALL_ON_DATA_ACCESS; .NET has a name only for the first.</summary>
    private const FileAttributes InCloud = (FileAttributes)0x441000;

    /// <summary>
    /// What a name of 0 bytes with a reparse point is that .NET knows no target for: WSL's links, pipes, sockets and
    /// devices on a Windows drive, and the Store's stand-ins for programs. None can be opened. The other files with
    /// such a mark are files: those kept in the cloud, and deduplicated ones.
    /// </summary>
    private static FileKind? NotAFile(FileSystemInfo info)
    {
        if (info is not FileInfo { Length: 0 } ||
            (info.Attributes & (FileAttributes.ReparsePoint | InCloud)) != FileAttributes.ReparsePoint)
        {
            return null;
        }

        // IO_REPARSE_TAG_APPEXECLINK; AF_UNIX, LX_FIFO, LX_CHR and LX_BLK; and the bit that any kind of link has.
        uint tag = LocalCopy.ReparseTag(info.FullName);
        return tag is 0x8000001B or (>= 0x80000023 and <= 0x80000026) ? FileKind.Other
            : (tag & 0x20000000) != 0 ? FileKind.Link
            : null;
    }

    private static FileEntry Entry(FileSystemInfo info)
    {
        FileAttributes attributes = info.Attributes;
        string? target = (attributes & FileAttributes.ReparsePoint) != 0 ? info.LinkTarget : null;
        FileKind kind = target is not null
            ? FileKind.Link
            : (attributes & FileAttributes.Directory) != 0 ? FileKind.Folder : FileKind.File;
        long size = kind == FileKind.File && info is FileInfo file ? file.Length : 0;
        bool hidden = info.Name.StartsWith('.') || (attributes & FileAttributes.Hidden) != 0;
        return new FileEntry(info.Name, kind, size, info.LastWriteTimeUtc, hidden)
        {
            LinkTarget = target,
            NotAFile = target is null ? NotAFile(info) : null,
            OnlyInCloud = (attributes & InCloud) != 0,
        };
    }

    public Task RenameAsync(string folder, string name, string newName) => Task.Run(() =>
    {
        if (FileNames.WindowsProblem(newName) is { } problem)
        {
            throw new IOException(problem);
        }

        if (FileNames.WindowsProblem(name) is { } oldProblem)
        {
            throw new IOException(oldProblem);
        }

        string oldPath = Join(folder, name);
        string newPath = Join(folder, newName);
        bool caseOnly = !string.Equals(name, newName, StringComparison.Ordinal) &&
            string.Equals(name, newName, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (File.Exists(newPath) || Directory.Exists(newPath)))
        {
            throw new IOException("already there");
        }

        if (Directory.Exists(oldPath))
        {
            using (FolderWatcher.LetGo([oldPath]))
            {
                Directory.Move(oldPath, newPath);
            }
        }
        else
        {
            File.Move(oldPath, newPath);
        }
    });

    public Task MakeFolderAsync(string folder, string name) => Task.Run(() =>
    {
        if (FileNames.WindowsProblem(name) is { } problem)
        {
            throw new IOException(problem);
        }

        string path = Join(folder, name);
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new IOException("already there");
        }

        _ = Directory.CreateDirectory(path);
    });

    public Task<(FileEntry Entry, bool Made)> MakeFileAsync(string folder, string name) => Task.Run(() =>
    {
        if (FileNames.WindowsProblem(name) is { } problem)
        {
            throw new IOException(problem);
        }

        string path = Join(folder, name);

        bool made = false;

        // Looked at first: making a file through a link that leads nowhere would make the link's target.
        if (Entry(path) is null)
        {
            try
            {
                new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
                made = true;
            }
            catch (IOException) when (Entry(path) is not null)
            {
                // Another program made it in between: that one is taken as it is.
            }
        }

        return Entry(path) switch
        {
            { Kind: FileKind.File or FileKind.Link } entry => (entry, made),
            null => throw new IOException("the file is gone again"),
            _ => throw new IOException("already there"),
        };
    });
}
