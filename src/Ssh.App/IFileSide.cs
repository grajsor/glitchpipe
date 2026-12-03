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

    /// <summary>The absolute folder a typed path means.</summary>
    Task<string> ResolveAsync(string typed, string current);

    /// <summary>What the folder holds, unsorted, without <c>.</c> and <c>..</c>.</summary>
    Task<IReadOnlyList<FileEntry>> ListAsync(string folder);
}
