namespace Ssh.App;

/// <summary>A folder a pane has shown, and the name of the row its keyboard was on there.</summary>
public sealed class FolderPlace(bool local, string folder)
{
    public bool Local { get; } = local;

    public string Folder { get; } = folder;

    /// <summary>Known once the pane has left the folder; <c>..</c> for the row that goes up.</summary>
    public string? Row { get; set; }

    /// <summary>Ignores case for this PC's names.</summary>
    public bool Is(bool local, string folder) =>
        Local == local && string.Equals(Folder, folder, local ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>The folders one pane has shown, for back and forward (PLAN.md 7.1).</summary>
public sealed class FolderHistory
{
    /// <summary>Counts the folder shown now too.</summary>
    private const int Most = 50;

    private readonly List<FolderPlace> _places = [];

    /// <summary>Null until the first folder opens.</summary>
    public FolderPlace? Current { get; private set; }

    /// <summary>Null at the end.</summary>
    public FolderPlace? Beside(FolderPlace? place, bool back)
    {
        int at = place is null ? -1 : _places.IndexOf(place);
        int next = back ? at - 1 : at + 1;
        return at >= 0 && next >= 0 && next < _places.Count ? _places[next] : null;
    }

    /// <summary>For a folder opened other than by back or forward, so the forward places are dropped.</summary>
    public void Arrived(bool local, string folder)
    {
        if (Current is not null)
        {
            if (Current.Is(local, folder))
            {
                return;
            }

            int next = _places.IndexOf(Current) + 1;
            _places.RemoveRange(next, _places.Count - next);
        }

        Current = new FolderPlace(local, folder);
        _places.Add(Current);
        if (_places.Count > Most)
        {
            _places.RemoveAt(0);
        }
    }

    public void Reached(FolderPlace place) => Current = place;

    /// <summary>Removes a place that no longer opens.</summary>
    public void Forget(FolderPlace place)
    {
        int at = _places.IndexOf(place);
        if (at < 0)
        {
            return;
        }

        _places.RemoveAt(at);

        // Equal neighbours would make a step that changes nothing.
        if (at > 0 && at < _places.Count && _places[at].Is(_places[at - 1].Local, _places[at - 1].Folder))
        {
            _places.RemoveAt(ReferenceEquals(_places[at], Current) ? at - 1 : at);
        }
    }
}
