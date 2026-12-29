using System.IO;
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
            FileRow? row = _now.HiddenCursor ?? _now.Cursor;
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
    /// What a swap carries besides the content: what the controls and the timer say. State of the rows or their folder
    /// must be in <see cref="PaneContent"/>, in <see cref="TakeShown"/> and in <see cref="PutShown"/>.
    /// </summary>
    /// <param name="Now">The pane's content, handed over as a copy.</param>
    /// <param name="Filter">The filter's text; empty also for a strip with nothing typed, which closes as it is left.</param>
    /// <param name="SelectedRows">The rows the list selects.</param>
    /// <param name="Offset">The list's vertical scroll offset.</param>
    /// <param name="ChangedIn">The watcher timer's interval while running; null when nothing changed.</param>
    /// <param name="SelectAfter">The name to select after the listing that is read again.</param>
    /// <param name="ReadAgain">This folder was being read, or waited to be: the pane that gets it reads it again.</param>
    internal sealed record Shown(
        PaneContent Now,
        string Filter,
        FileRow[] SelectedRows,
        double Offset,
        TimeSpan? ChangedIn,
        string? SelectAfter,
        bool ReadAgain);

    /// <summary>Kept until <see cref="PutShown"/> replaces it.</summary>
    internal Shown TakeShown() => new(
        Now: _now.Copy(),
        Filter: _filter.IsEmpty ? string.Empty : _filterText,
        SelectedRows: [.. List.SelectedItems.OfType<FileRow>()],
        Offset: FindScroller(List)?.VerticalOffset ?? 0,
        ChangedIn: _changed.IsEnabled ? _changed.Interval : null,

        // Another folder on its way is given up, and the name to select there with it.
        SelectAfter: _opening ? null : _selectAfter,
        ReadAgain: _reloadAfter || (_listing && !_opening));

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

        _now = shown.Now;
        PathField.Text = Folder;
        ShowSort();
        UpdateSideHeading();
        FolderSizes = _now.Sizes;

        // Moved, not restarted: a vanished share would freeze the window.
        if (_now.WatchedBy is not null)
        {
            _now.WatchedBy.Value = this;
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
            PutStrip(shown.Filter);
            ShowFilterCount();
            List.ItemsSource = _now.Rows;
            UpdateNameWidth();
            List.UpdateLayout();
            if (hadFocus)
            {
                if (_now.Cursor is null)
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
            if (_now.Cursor is not null)
            {
                List.StartRangeAt(_now.Cursor);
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
