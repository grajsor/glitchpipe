namespace Ssh.App;

/// <summary>
/// What the Forwards card edits: the live tab, or a saved session's working list in the connection dialog. The card
/// knows nothing else about either one.
/// </summary>
internal interface IForwardsTarget
{
    IReadOnlyList<ForwardState> Forwards { get; }

    /// <summary>The server's name in the rows' sentences.</summary>
    string Server { get; }

    bool CanEdit { get; }

    /// <summary>Only a live tab has states and Open in Browser.</summary>
    bool IsLive { get; }

    bool CanSave { get; }

    bool DiffersFromSaved { get; }

    Task<string?> AddAsync(PortForward forward);

    Task<bool> RemoveAsync(PortForward forward);

    Task<string?> SaveAsync();

    /// <summary>Raised after the set or a forward's state changed.</summary>
    event Action? Changed;
}
