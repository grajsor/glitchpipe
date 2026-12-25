namespace Ssh.App;

/// <summary>One side of a file tab: this PC or the server (PLAN.md 7.1).</summary>
public interface IFileSide
{
    /// <summary>The folder the side starts in.</summary>
    string Home { get; }

    /// <summary>The folder above this one; null at the top.</summary>
    string? Parent(string folder);

    /// <summary>Joins a name to a folder.</summary>
    string Join(string folder, string name);

    /// <summary>The absolute folder a typed path means; every letter of it counts, blanks at its ends too.</summary>
    Task<string> ResolveAsync(string typed, string current);

    /// <summary>
    /// What is there under exactly this path: a folder, or else the folder it is in and its name
    /// there. Null when nothing is.
    /// </summary>
    Task<(string Folder, string? Name)?> LocateAsync(string typed, string current);

    /// <summary>What the folder holds, unsorted, without <c>.</c> and <c>..</c>. Told to stop, it is over at once.</summary>
    Task<IReadOnlyList<FileEntry>> ListAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>Renames a name in a folder; throws <see cref="IOException"/> with the reason.</summary>
    Task RenameAsync(string folder, string name, string newName);

    /// <summary>Makes a folder in a folder; throws <see cref="IOException"/> with the reason.</summary>
    Task MakeFolderAsync(string folder, string name);

    /// <summary>
    /// Makes an empty file in a folder and gives its entry. A file or a link that
    /// is there already is never emptied, its entry comes back as it is and
    /// <c>Made</c> is false; anything else throws <see cref="IOException"/> with the reason.
    /// </summary>
    Task<(FileEntry Entry, bool Made)> MakeFileAsync(string folder, string name);
}
