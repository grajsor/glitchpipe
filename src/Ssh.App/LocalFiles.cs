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

        string full = Path.GetFullPath(folder);
        string root = Path.GetPathRoot(full) ?? string.Empty;
        if (string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return Path.GetDirectoryName(full) is { Length: > 0 } parent ? parent : string.Empty;
    }

    public string Join(string folder, string name) => folder.Length == 0 ? name : Path.Combine(folder, name);

    public Task<string> ResolveAsync(string typed, string current)
    {
        string path = typed.Trim();
        if (path.Length == 0 || path == "~")
        {
            path = Home;
        }
        else if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(Home, path[2..]);
        }
        else if (!Path.IsPathRooted(path))
        {
            path = Path.Combine(current.Length == 0 ? Home : current, path);
        }

        return Task.FromResult(Path.GetFullPath(path));
    }

    public Task<IReadOnlyList<FileEntry>> ListAsync(string folder) => Task.Run<IReadOnlyList<FileEntry>>(() =>
    {
        if (folder.Length == 0)
        {
            return DriveInfo.GetDrives()
                .Select(drive => new FileEntry(drive.Name, FileKind.Folder, 0, DateTime.MinValue, false))
                .ToList();
        }

        var entries = new List<FileEntry>();
        foreach (FileSystemInfo info in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            FileAttributes attributes = info.Attributes;
            bool reparse = (attributes & FileAttributes.ReparsePoint) != 0;
            FileKind kind = reparse && info.LinkTarget is not null
                ? FileKind.Link
                : (attributes & FileAttributes.Directory) != 0 ? FileKind.Folder : FileKind.File;
            long size = kind == FileKind.File && info is FileInfo file ? file.Length : 0;
            bool hidden = info.Name.StartsWith('.') || (attributes & FileAttributes.Hidden) != 0;
            entries.Add(new FileEntry(info.Name, kind, size, info.LastWriteTimeUtc, hidden));
        }

        return entries;
    });
}
