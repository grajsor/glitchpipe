using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>What moves to the other pane on a swap, and the folder history (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>The history place the newest listing opens, else null.</summary>
    private FolderPlace? _going;

    private bool _listing;

    /// <summary>The history stays with the pane when the panes swap.</summary>
    public FolderHistory History { get; } = new();

    /// <summary>Counted from the folder being opened, so two quick presses go two places.</summary>
    public FolderPlace? PlaceBeside(bool back) => History.Beside(_going ?? History.Current, back);

    /// <summary>The current place remembers the keyboard's row.</summary>
    private void LeavePlace()
    {
        if (History.Current is { } place)
        {
            FileRow? row = _hiddenCursor ?? _cursor;
            place.Row = row is null ? null : row.IsUp ? ".." : row.Entry.Name;
        }
    }

    /// <summary>Records a place from the history, or a folder opened in some other way.</summary>
    private void ReachPlace(FolderPlace? place)
    {
        if (place is not null)
        {
            History.Reached(place);
        }
        else
        {
            History.Arrived(Side is LocalFiles, Folder);
        }
    }

    /// <summary>A mouse button marks, holds or drags one of the rows.</summary>
    public bool HoldsRow =>
        _drag is not null || _markRow is not null || List.IsMouseCaptured || (_dragStart is not null && Mouse.LeftButton == MouseButtonState.Pressed);

    /// <summary>A row is held or its menu open, so rows must not be rebuilt.</summary>
    internal bool KeepsRows => HoldsRow || RowMenu.IsOpen;

    /// <summary>The folder changed while the rows had to stay; it is reread afterwards.</summary>
    internal bool HasOldRows { get; private set; }

    /// <summary>
    /// Everything that moves in a swap. State of the rows or their folder must be here, in <see cref="TakeShown"/> and
    /// in <see cref="PutShown"/>.
    /// </summary>
    internal sealed record Shown
    {
        public required IFileSide Side { get; init; }

        public required string Folder { get; init; }

        public required IFileSide? BuiltSide { get; init; }

        /// <summary>The folder's rows, and those of them the list shows.</summary>
        public required FileRowList Every { get; init; }

        public required FileRowList Rows { get; init; }

        /// <summary>The filter's text; empty also for a strip with nothing typed, which closes as it is left.</summary>
        public required string Filter { get; init; }

        /// <summary>The marks and the keyboard's row that the filter hides.</summary>
        public required HashSet<FileRow> Resting { get; init; }

        public required FileRow? HiddenCursor { get; init; }

        public required FileRow? Cursor { get; init; }

        public required int CursorIndex { get; init; }

        public required FileRow[] SelectedRows { get; init; }

        public required bool Marking { get; init; }

        public required bool Picked { get; init; }

        /// <summary>The counted folders; a count still running goes on for the pane that gets it.</summary>
        public required FolderSizes Sizes { get; init; }

        public required double Offset { get; init; }

        public required (FileSort By, bool Descending) Sort { get; init; }

        public required (FileSort By, bool Descending) BuiltSort { get; init; }

        public required FolderWatcher? Watcher { get; init; }

        public required StrongBox<FilePane>? WatchedBy { get; init; }

        /// <summary>So a cut column stays as wide in the other pane.</summary>
        public required Dictionary<string, double> Widths { get; init; }

        /// <summary>The watcher timer's interval while running; null when nothing changed.</summary>
        public required TimeSpan? ChangedIn { get; init; }

        /// <summary>The name to select after the listing that is read again.</summary>
        public required string? SelectAfter { get; init; }

        /// <summary>This folder was being read, or waited to be: the pane that gets it reads it again.</summary>
        public required bool ReadAgain { get; init; }
    }

    /// <summary>Kept until <see cref="PutShown"/> replaces it.</summary>
    internal Shown TakeShown() => new()
    {
        Side = Side,
        Folder = Folder,
        BuiltSide = _builtSide,
        Every = _every,
        Rows = _rows,
        Filter = _filter.IsEmpty ? string.Empty : _filterText,
        Resting = _resting,
        HiddenCursor = _hiddenCursor,
        Cursor = _cursor,
        CursorIndex = _cursorIndex,
        SelectedRows = [.. List.SelectedItems.OfType<FileRow>()],
        Marking = _marking,
        Picked = _picked,
        Sizes = _folderSizes,
        Offset = FindScroller(List)?.VerticalOffset ?? 0,
        Sort = (_sort, _descending),
        BuiltSort = (_builtSort, _builtDescending),
        Widths = _draggedWidths,
        Watcher = _watcher,
        WatchedBy = _watchedBy,
        ChangedIn = _changed.IsEnabled ? _changed.Interval : null,

        // Another folder on its way is given up, and the name to select there with it.
        SelectAfter = _opening ? null : _selectAfter,
        ReadAgain = _reloadAfter || (_listing && !_opening),
    };

    /// <summary>
    /// Shows it without listing. A listing on its way here is dropped. The caller tells the tab when both panes are
    /// done.
    /// </summary>
    internal void PutShown(Shown shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        LeavePlace();
        EndMark();
        _generation++;
        EndListing();
        _opening = false;
        _listing = false;
        _reloadAfter = false;
        _going = null;
        _asked = null;
        SetComing(null);
        _selectAfter = shown.SelectAfter;
        _dragStart = null;
        _dragRow = null;
        _dragSelected = [];

        Side = shown.Side;
        Folder = shown.Folder;
        PathField.Text = Folder;
        _builtSide = shown.BuiltSide;
        (_sort, _descending) = shown.Sort;
        (_builtSort, _builtDescending) = shown.BuiltSort;
        ShowSort();
        _draggedWidths = shown.Widths;
        UpdateSideHeading();
        FolderSizes = shown.Sizes;

        // Moved, not restarted: a vanished share would freeze the window.
        _watcher = shown.Watcher;
        _watchedBy = shown.WatchedBy;
        if (_watchedBy is not null)
        {
            _watchedBy.Value = this;
        }

        _changed.Stop();
        if (shown.ChangedIn is { } interval)
        {
            _changed.Interval = interval;
            _changed.Start();
        }

        // The filter field disappears when the new filter is empty, maybe while it has the keyboard.
        bool hadFocus = List.IsKeyboardFocusWithin || (FilterHasKeyboard && shown.Filter.Length == 0);
        _syncing = true;
        _painting = true;
        try
        {
            List.SelectedItems.Clear();
            _every = shown.Every;
            _rows = shown.Rows;
            _resting = shown.Resting;
            _hiddenCursor = shown.HiddenCursor;
            PutStrip(shown.Filter);
            ShowFilterCount();
            List.ItemsSource = _rows;
            _cursor = shown.Cursor;
            _cursorIndex = shown.CursorIndex;
            _marking = shown.Marking;
            _picked = shown.Picked;
            UpdateNameWidth();
            List.UpdateLayout();
            if (hadFocus)
            {
                if (_cursor is null)
                {
                    List.Focus();
                }
                else
                {
                    FocusCursor();
                }
            }

            // After focusing, which selects and scrolls.
            _syncing = true;
            List.SelectRows(shown.SelectedRows);
            FindScroller(List)?.ScrollToVerticalOffset(shown.Offset);
            List.UpdateLayout();
            if (_cursor is not null)
            {
                List.StartRangeAt(_cursor);
            }
        }
        finally
        {
            _syncing = false;
            _painting = false;
        }

        ReachPlace(null);
    }
}
