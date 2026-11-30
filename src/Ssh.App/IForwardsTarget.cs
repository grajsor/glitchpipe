namespace Ssh.App;

/// <summary>
/// What the Forwards card edits (UI redo design 4 and 9): the live tab, or the
/// saved session's working list inside the connection dialog. The card knows
/// nothing else about either one.
/// </summary>
internal interface IForwardsTarget
{
    IReadOnlyList<ForwardState> Forwards { get; }

    /// <summary>The server's name in the rows' sentences.</summary>
    string Server { get; }

    bool CanEdit { get; }

    /// <summary>States and Open in browser belong to a live tab, never to a saved list.</summary>
    bool IsLive { get; }

    bool CanSave { get; }

    bool DiffersFromSaved { get; }

    Task<string?> AddAsync(PortForward forward);

    Task<bool> RemoveAsync(PortForward forward);

    Task<string?> SaveAsync();

    /// <summary>Raised after the set or a forward's state changed.</summary>
    event Action? Changed;
}
