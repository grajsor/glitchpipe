using System.IO;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>What the synchronise window's list showed at the place an item writes to or deletes (PLAN.md 7.1).</summary>
/// <param name="Entry">What was there; null when nothing was.</param>
/// <param name="Inside">What the folder held that is deleted, or that is copied from the other side; null for a file.</param>
internal sealed record SeenThere(FileEntry? Entry, SeenFolder? Inside = null);

/// <summary>A folder only one side has, as read at every depth (PLAN.md 7.1).</summary>
/// <param name="parent">The parent, if also on that side only.</param>
/// <param name="skip">The window's <c>skip</c>; a subfolder uses its parent's.</param>
internal sealed class SeenFolder(SeenFolder? parent = null, FileFilter? skip = null)
{
    private readonly FileFilter _skip = parent?._skip ?? skip ?? FileFilter.None;

    /// <summary>Links, devices, pipes, sockets and skipped names: never copied or deleted.</summary>
    private readonly HashSet<string> _leftOut = new(StringComparer.Ordinal);

    public Dictionary<string, FileEntry> Files { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, SeenFolder> Folders { get; } = new(StringComparer.Ordinal);

    /// <summary>It could not be read, so its content is unknown.</summary>
    public bool Unread { get; set; }

    /// <summary>
    /// A copy to the server that was cut left a file in it half written; at every depth once <see cref="AddToParent"/>
    /// ran for everything inside.
    /// </summary>
    public bool Half { get; set; }

    /// <summary>The files at every depth, once <see cref="AddToParent"/> ran for everything inside.</summary>
    public int FileCount { get; private set; }

    /// <summary>True when all of it was read and nothing was left out. Only then may it be deleted.</summary>
    public bool Whole { get; private set; } = true;

    public void LeaveOut(string name) => _leftOut.Add(name);

    /// <summary>Call for the deepest folders first.</summary>
    public void AddToParent()
    {
        FileCount += Files.Count;
        Whole &= !Unread && _leftOut.Count == 0;
        if (parent is not null)
        {
            parent.FileCount += FileCount;
            parent.Whole &= Whole;
            parent.Half |= Half;
        }
    }

    /// <summary>
    /// True for what the window said does not go with the folder: a link, an unreadable folder, or a skipped name, also
    /// a new one.
    /// </summary>
    public bool LeavesOut(FileEntry child) => !_skip.Takes(child.Name, child.Kind == FileKind.Folder) || (child.Kind == FileKind.Folder
        ? Folders.TryGetValue(child.Name, out SeenFolder? folder) && folder.Unread
        : child.Kind != FileKind.File && _leftOut.Contains(child.Name));

    /// <summary>The folder's own entries are the ones seen, and there are no others.</summary>
    public bool Holds(IReadOnlyCollection<FileEntry> now) =>
        !Unread && _leftOut.Count == 0 && now.Count == Files.Count + Folders.Count &&
        now.All(entry => entry.Kind == FileKind.Folder
            ? Folders.ContainsKey(entry.Name)
            : Files.TryGetValue(entry.Name, out FileEntry? was) && IsSameFile(was, entry));

    /// <summary>The folder at this path holds what was seen, at every depth, and nothing else.</summary>
    public async Task<bool> IsStillAsync(SftpClient? channel, string path, CancellationToken stop)
    {
        var folders = new Stack<(string Path, SeenFolder Seen)>([(path, this)]);
        while (folders.TryPop(out (string Path, SeenFolder Seen) folder))
        {
            stop.ThrowIfCancellationRequested();
            if (!folder.Seen.Holds(await ListAsync(channel, folder.Path, stop).ConfigureAwait(false)))
            {
                return false;
            }

            foreach ((string name, SeenFolder child) in folder.Seen.Folders)
            {
                folders.Push((Join(channel is null, folder.Path, name), child));
            }
        }

        return true;
    }

    /// <summary>A plain file with the same size and time.</summary>
    public static bool IsSameFile(FileEntry was, FileEntry? now) =>
        now is { Kind: FileKind.File, NotAFile: null } && was.Kind == FileKind.File && was.Size == now.Size && was.Changed == now.Changed;

    public static string Join(bool local, string folder, string name) =>
        local ? Path.Combine(folder, name) : folder == "/" ? "/" + name : folder + "/" + name;

    /// <summary>A folder's entries, from this PC when there is no channel. Throws when unreadable: that must never look empty.</summary>
    public static async Task<IReadOnlyList<FileEntry>> ListAsync(SftpClient? channel, string folder, CancellationToken stop)
    {
        if (channel is null)
        {
            // Windows drops a trailing dot or blank, so this would list another folder.
            if (Path.GetFileName(folder) is { Length: > 0 } name && FileNames.WindowsProblem(name) is { } problem)
            {
                throw new IOException(problem);
            }

            IReadOnlyList<FileEntry> here = await new LocalFiles().ListAsync(folder, stop).ConfigureAwait(false);
            return [.. here.Select(entry => entry.AsItIs)];
        }

        var entries = new List<FileEntry>();
        bool any = false;
        int names = 0;
        await foreach (ISftpFile file in channel.ListDirectoryAsync(folder, stop).ConfigureAwait(false))
        {
            any = true;
            names += RemoteFiles.CountOf(file.Name);
            if (names > RemoteFiles.MostNames)
            {
                throw new IOException(RemoteFiles.TooManyNames);
            }

            if (file.Name is not ("." or ".."))
            {
                entries.Add(EntryOf(file.Name, file.Attributes));
            }
        }

        if (!any)
        {
            // OpenSSH hides what you may not look at: a folder you cannot enter looks empty, without even ".". Asking
            // for "." then throws.
            _ = await channel.GetAttributesAsync(Join(local: false, folder, "."), stop).ConfigureAwait(false);
        }

        return entries;
    }

    /// <summary>A link stays a link, whatever it points to.</summary>
    public static FileEntry EntryOf(string name, SftpFileAttributes found) => new(
        name,
        found.IsSymbolicLink ? FileKind.Link
            : found.IsDirectory ? FileKind.Folder
            : found.IsRegularFile ? FileKind.File
            : FileKind.Other,
        found.IsRegularFile ? (long)found.Size : 0,
        found.LastWriteTimeUtc,
        Hidden: false);
}
