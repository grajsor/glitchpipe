namespace Ssh.App;

/// <summary>
/// The form's forwards as the Forwards card edits them (UI redo design 9): a
/// working copy of the saved list with the rules a live tab applies and no
/// connection. Done copies it back; Cancel throws it away.
/// </summary>
internal sealed class SavedForwardsTarget : IForwardsTarget
{
    private readonly List<PortForward> _lines;

    internal SavedForwardsTarget(IEnumerable<PortForward> forwards, string server)
    {
        ArgumentNullException.ThrowIfNull(forwards);
        ArgumentNullException.ThrowIfNull(server);
        _lines = [.. forwards];
        Server = server;
    }

    public IReadOnlyList<ForwardState> Forwards =>
        [.. _lines.Select(forward => new ForwardState(forward, ForwardStatus.NotConnected, string.Empty, null))];

    /// <summary>The working copy the form's list takes on Done.</summary>
    internal IReadOnlyList<PortForward> Lines => _lines;

    public string Server { get; }

    public bool CanEdit => true;

    public bool IsLive => false;

    public bool CanSave => false;

    public bool DiffersFromSaved => false;

    public event Action? Changed;

    public Task<string?> AddAsync(PortForward forward)
    {
        ArgumentNullException.ThrowIfNull(forward);
        if (_lines.Count >= PortForward.MaxForwards)
        {
            return Task.FromResult<string?>($"at most {PortForward.MaxForwards} forwards");
        }

        if (_lines.Any(existing => PortForward.SameListenEndpoint(existing, forward)))
        {
            return Task.FromResult<string?>($"already forwarded: {forward.Display}");
        }

        _lines.Add(forward);
        Changed?.Invoke();
        return Task.FromResult<string?>(null);
    }

    public Task<bool> RemoveAsync(PortForward forward)
    {
        ArgumentNullException.ThrowIfNull(forward);
        int index = _lines.FindIndex(existing => existing == forward);
        if (index < 0)
        {
            return Task.FromResult(false);
        }

        _lines.RemoveAt(index);
        Changed?.Invoke();
        return Task.FromResult(true);
    }

    /// <summary>The card offers no Save for a saved list: nothing reaches the disk before the form's Save.</summary>
    public Task<string?> SaveAsync() => Task.FromResult<string?>(null);
}
