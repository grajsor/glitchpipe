namespace Ssh.App;

/// <summary>A folder a pane has shown, and the name of the row its keyboard was on there.</summary>
public sealed class FolderPlace(bool local, string folder)
{
    /// <summary>This PC's folder, not the server's.</summary>
    public bool Local { get; } = local;

    public string Folder { get; } = folder;

    /// <summary>Known once the pane has left the folder; <c>..</c> for the row that goes up.</summary>
    public string? Row { get; set; }

    /// <summary>The same folder; this PC's names ignore case.</summary>
    public bool Is(bool local, string folder) =>
        Local == local && string.Equals(Folder, folder, local ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>The folders one pane has shown, for back and forward (PLAN.md 7.1).</summary>
public sealed class FolderHistory
{
    /// <summary>With the folder shown now.</summary>
    private const int Most = 50;

    private readonly List<FolderPlace> _places = [];

    /// <summary>The folder shown now; null until the first one has opened.</summary>
    public FolderPlace? Current { get; private set; }

    /// <summary>The place before this one, or the one after it; null at the end.</summary>
    public FolderPlace? Beside(FolderPlace? place, bool back)
    {
        int at = place is null ? -1 : _places.IndexOf(place);
        int next = back ? at - 1 : at + 1;
        return at >= 0 && next >= 0 && next < _places.Count ? _places[next] : null;
    }

    /// <summary>A folder opened in any other way than back or forward: the ones forward are forgotten.</summary>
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

    /// <summary>Back or forward has opened this place.</summary>
    public void Reached(FolderPlace place) => Current = place;

    /// <summary>A place that does not open any more.</summary>
    public void Forget(FolderPlace place)
    {
        int at = _places.IndexOf(place);
        if (at < 0)
        {
            return;
        }

        _places.RemoveAt(at);

        // Its neighbours may be one folder, and a step between them would change nothing.
        if (at > 0 && at < _places.Count && _places[at].Is(_places[at - 1].Local, _places[at - 1].Folder))
        {
            _places.RemoveAt(ReferenceEquals(_places[at], Current) ? at - 1 : at);
        }
    }
}
