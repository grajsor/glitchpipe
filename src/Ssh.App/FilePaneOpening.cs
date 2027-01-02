namespace Ssh.App;

/// <summary>Another folder on its way to the pane (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>A folder that arrives sooner is never shown as opening.</summary>
    private static readonly TimeSpan LateAfter = TimeSpan.FromMilliseconds(500);

    /// <summary>The folder being opened, or the pane's first; null while the folder shown is only reread.</summary>
    private Opening? _coming;

    /// <summary>A typed path still being checked, before listing or after it proved no folder.</summary>
    private Opening? _asked;

    private sealed class Opening(IFileSide side, string folder, FolderPlace? place)
    {
        public string Folder => folder;

        public bool Late { get; set; }

        /// <summary>For a repeat request. True: shown. False: did not open. Null: overtaken.</summary>
        public TaskCompletionSource<bool?> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsOn(IFileSide other) => ReferenceEquals(side, other);

        public bool Is(IFileSide other, string path, FolderPlace? wanted) =>
            ReferenceEquals(side, other) && string.Equals(folder, path, StringComparison.Ordinal) &&
            (wanted is null || ReferenceEquals(wanted, place));
    }

    /// <summary>A folder became late, or a late one is no longer on its way.</summary>
    public event Action? LateChanged;

    /// <summary>The late folder; null when none is late.</summary>
    internal string? LateFolder => _asked is { Late: true } asked ? asked.Folder : _coming is { Late: true } late ? late.Folder : null;

    /// <summary>The folder the pane will show: the one on its way, else the one it shows; null when it goes to the other side.</summary>
    internal string? GoesTo => !_opening || _coming is not { } coming ? Folder : coming.IsOn(Side) ? coming.Folder : null;

    /// <summary>A path typed by hand is being checked; it is newer than any folder already on its way.</summary>
    internal bool HasAsked => _asked is not null;

    /// <summary>False until the pane has shown a folder.</summary>
    internal bool HasShown => _now.BuiltSide is not null;

    /// <summary>Null when this folder is not on its way.</summary>
    private Task<bool?>? OnItsWay(IFileSide side, string folder, FolderPlace? place = null)
    {
        if (_coming is not { } coming || !coming.Is(side, folder, place))
        {
            return null;
        }

        if (_opening)
        {
            // Not for the pane's first folder, which a re-read may ask for too.
            SetAsked(null);
        }

        return coming.End.Task;
    }

    /// <summary>The pane waits for this path until something else is asked or it is given up.</summary>
    private Opening Ask(IFileSide side, string path)
    {
        var asked = new Opening(side, path, place: null);
        SetAsked(asked);
        _ = SayLateAsync(asked);
        return asked;
    }

    /// <summary>Gives up the folder on its way. Returns null when the folder shown is only reread.</summary>
    private Opening? BeginOpening(IFileSide side, string folder, FolderPlace? place)
    {
        Opening? opening = _now.BuiltSide is not null && SameSide(Side, side) && string.Equals(folder, Folder, StringComparison.Ordinal)
            ? null
            : new Opening(side, folder, place);

        // If the new folder fails, the interrupted reread still happens.
        _reloadAfter |= opening is not null && _listing && !_opening;
        if (opening is null)
        {
            if (!Reloading)
            {
                // The folder shown was asked for: the pane stays.
                SetAsked(null);
            }

            SetComing(null);
            return null;
        }

        // After a late folder the next one is late at once, or the line would flicker.
        opening.Late = LateFolder is not null;
        _asked = null;
        SetComing(opening);
        _ = SayLateAsync(opening);
        return opening;
    }

    /// <summary>The list of this one has ended; one that began after it goes on.</summary>
    private void EndOpening(Opening? opening)
    {
        if (opening is not null && ReferenceEquals(_coming, opening))
        {
            SetComing(null);
        }
    }

    private void SetComing(Opening? opening)
    {
        bool late = LateFolder is not null;
        _coming = opening;
        if (late)
        {
            LateChanged?.Invoke();
        }
    }

    private void SetAsked(Opening? asked)
    {
        bool late = LateFolder is not null;
        _asked = asked;
        if (late || LateFolder is not null)
        {
            LateChanged?.Invoke();
        }
    }

    private async Task SayLateAsync(Opening opening)
    {
        await Task.Delay(LateAfter).ConfigureAwait(true);
        opening.Late = true;
        if ((ReferenceEquals(_coming, opening) || ReferenceEquals(_asked, opening)) && !_stopped)
        {
            LateChanged?.Invoke();
        }
    }

    /// <summary>For Escape: the pane stays and gives up the folder on its way. False when there is none.</summary>
    internal bool GiveUpOpening()
    {
        // The first folder cannot be given up: there is none to stay in.
        bool listed = _coming is not null && _opening;
        if (_asked is null && !listed)
        {
            return false;
        }

        SetAsked(null);
        if (listed)
        {
            _generation++;
            EndListing();
            _opening = false;
            _listing = false;
            _going = null;
            _selectAfter = null;
            SetComing(null);
        }

        if (PathField.IsKeyboardFocusWithin)
        {
            ShowPath();
            FocusList();
        }

        if (listed && _reloadAfter)
        {
            _reloadAfter = false;
            _ = ReloadAsync();
        }

        return true;
    }
}
