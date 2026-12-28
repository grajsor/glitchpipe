namespace Ssh.App;

/// <summary>One side of a file tab: this PC or the server (PLAN.md 7.1).</summary>
public interface IFileSide
{
    /// <summary>The folder the side starts in.</summary>
    string Home { get; }

    /// <summary>Returns null at the top.</summary>
    string? Parent(string folder);

    string Join(string folder, string name);

    /// <summary>The absolute folder a typed path means; every letter of it counts, blanks at its ends too.</summary>
    Task<string> ResolveAsync(string typed, string current);

    /// <summary>Returns a folder, or a file's folder and name. Null when nothing has exactly this path.</summary>
    Task<(string Folder, string? Name)?> LocateAsync(string typed, string current);

    /// <summary>The entries are unsorted, without <c>.</c> and <c>..</c>. Returns at once when cancelled.</summary>
    Task<IReadOnlyList<FileEntry>> ListAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>Throws <see cref="IOException"/> with the reason.</summary>
    Task RenameAsync(string folder, string name, string newName);

    /// <summary>Throws <see cref="IOException"/> with the reason.</summary>
    Task MakeFolderAsync(string folder, string name);

    /// <summary>
    /// An existing file or link is never emptied; it is returned with <c>Made</c> false. Anything else throws
    /// <see cref="IOException"/> with the reason.
    /// </summary>
    Task<(FileEntry Entry, bool Made)> MakeFileAsync(string folder, string name);
}
