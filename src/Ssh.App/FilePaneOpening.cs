namespace Ssh.App;

/// <summary>Another folder on its way to the pane (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>A folder that is there sooner is not said to be opening.</summary>
    private static readonly TimeSpan LateAfter = TimeSpan.FromMilliseconds(500);

    /// <summary>The folder on its way, or the pane's first one; null while the folder shown is only read again.</summary>
    private Opening? _coming;

    private sealed class Opening(IFileSide side, string folder, FolderPlace? place)
    {
        public string Folder => folder;

        /// <summary>It is not there after half a second.</summary>
        public bool Late { get; set; }

        /// <summary>For whoever asks for it once more. True: it is shown. False: it did not open. Null: another took over.</summary>
        public TaskCompletionSource<bool?> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Is(IFileSide other, string path, FolderPlace? wanted) =>
            ReferenceEquals(side, other) && string.Equals(folder, path, StringComparison.Ordinal) &&
            (wanted is null || ReferenceEquals(wanted, place));
    }

    /// <summary>A folder is late, or one that was is no longer on its way.</summary>
    public event Action? LateChanged;

    /// <summary>The folder that is not there after half a second; null when none is.</summary>
    internal string? LateFolder => _coming is { Late: true } late ? late.Folder : null;

    /// <summary>What comes of the opening of this very folder; null when it is not on its way.</summary>
    private Task<bool?>? OnItsWay(IFileSide side, string folder, FolderPlace? place = null) =>
        _coming is { } coming && coming.Is(side, folder, place) ? coming.End.Task : null;

    /// <summary>A list is about to begin; the one on its way is given up for it. Null: the folder shown is read again.</summary>
    private Opening? BeginOpening(IFileSide side, string folder, FolderPlace? place)
    {
        Opening? opening = _builtSide is not null && SameSide(Side, side) && string.Equals(folder, Folder, StringComparison.Ordinal)
            ? null
            : new Opening(side, folder, place);

        // The folder shown was being read: if the other one does not open, it is read after all.
        _reloadAfter |= opening is not null && _listing && !_opening;
        SetComing(opening);
        if (opening is not null)
        {
            _ = SayLateAsync(opening);
        }

        return opening;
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

    private async Task SayLateAsync(Opening opening)
    {
        await Task.Delay(LateAfter).ConfigureAwait(true);
        if (ReferenceEquals(_coming, opening) && !_stopped)
        {
            opening.Late = true;
            LateChanged?.Invoke();
        }
    }

    /// <summary>Escape: the pane stays in its folder, and the one on its way is not asked for any more. False when none is.</summary>
    internal bool GiveUpOpening()
    {
        if (_coming is null || _builtSide is null)
        {
            // The pane's first folder is waited for: there is none to stay in.
            return false;
        }

        _generation++;
        EndListing();
        _opening = false;
        _listing = false;
        _going = null;
        _selectAfter = null;
        SetComing(null);
        if (PathField.IsKeyboardFocusWithin)
        {
            ShowPath();
            FocusList();
        }

        if (_reloadAfter)
        {
            _reloadAfter = false;
            _ = ReloadAsync();
        }

        return true;
    }
}
