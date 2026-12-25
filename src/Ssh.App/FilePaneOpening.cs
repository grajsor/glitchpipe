namespace Ssh.App;

/// <summary>Another folder on its way to the pane (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>A folder that is there sooner is not said to be opening.</summary>
    private static readonly TimeSpan LateAfter = TimeSpan.FromMilliseconds(500);

    /// <summary>The folder on its way, or the pane's first one; null while the folder shown is only read again.</summary>
    private Opening? _coming;

    /// <summary>A typed path that is still asked about, before its folder is listed or after it was found to be none.</summary>
    private Opening? _asked;

    private sealed class Opening(IFileSide side, string folder, FolderPlace? place)
    {
        public string Folder => folder;

        /// <summary>It is not there after half a second.</summary>
        public bool Late { get; set; }

        /// <summary>For whoever asks for it once more. True: it is shown. False: it did not open. Null: another took over.</summary>
        public TaskCompletionSource<bool?> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsOn(IFileSide other) => ReferenceEquals(side, other);

        public bool Is(IFileSide other, string path, FolderPlace? wanted) =>
            ReferenceEquals(side, other) && string.Equals(folder, path, StringComparison.Ordinal) &&
            (wanted is null || ReferenceEquals(wanted, place));
    }

    /// <summary>A folder is late, or one that was is no longer on its way.</summary>
    public event Action? LateChanged;

    /// <summary>The folder that is not there after half a second; null when none is.</summary>
    internal string? LateFolder => _asked is { Late: true } asked ? asked.Folder : _coming is { Late: true } late ? late.Folder : null;

    /// <summary>The folder the pane will show: the one on its way, else the one it shows; null when it goes to the other side.</summary>
    internal string? GoesTo => !_opening || _coming is not { } coming ? Folder : coming.IsOn(Side) ? coming.Folder : null;

    /// <summary>The pane has shown a folder: before that it stands empty.</summary>
    internal bool HasShown => _builtSide is not null;

    /// <summary>What comes of the opening of this very folder; null when it is not on its way.</summary>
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

    /// <summary>A path was typed: until the pane is asked for something else, or it is given up, this is what it waits for.</summary>
    private Opening Ask(IFileSide side, string path)
    {
        var asked = new Opening(side, path, place: null);
        SetAsked(asked);
        _ = SayLateAsync(asked);
        return asked;
    }

    /// <summary>A list is about to begin; the one on its way is given up for it. Null: the folder shown is read again.</summary>
    private Opening? BeginOpening(IFileSide side, string folder, FolderPlace? place)
    {
        Opening? opening = _builtSide is not null && SameSide(Side, side) && string.Equals(folder, Folder, StringComparison.Ordinal)
            ? null
            : new Opening(side, folder, place);

        // The folder shown was being read: if the other one does not open, it is read after all.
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

        // One that takes over from a late one is late from the start: the line would come and go.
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

    /// <summary>Escape: the pane stays in its folder, and the one on its way is not asked for any more. False when none is.</summary>
    internal bool GiveUpOpening()
    {
        // The pane's first folder is waited for: there is none to stay in.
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
