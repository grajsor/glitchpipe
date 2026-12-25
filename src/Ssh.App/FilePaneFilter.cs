using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The filter: a strip at the bottom of the pane, and the list shows only what fits
/// (PLAN.md 7.1). What it hides is not in <see cref="_rows"/>, so nothing acts on it.
/// </summary>
public partial class FilePane
{
    private bool _filterOpen;

    /// <summary>What <see cref="_filter"/> was made of.</summary>
    private string _filterText = string.Empty;
    private NameFilter _filter = NameFilter.None;

    /// <summary>The marked rows the filter hides: marks again when they are shown, and no part of the selection until then.</summary>
    private HashSet<FileRow> _resting = [];

    /// <summary>
    /// The keyboard's row while the filter hides it and the list has not had the keyboard
    /// since: <see cref="_cursor"/> stands in for it, null when nothing fits.
    /// </summary>
    private FileRow? _hiddenCursor;

    /// <summary>
    /// The row the keyboard is on, <c>..</c> too. While it is elsewhere, on the command line say, no row has the frame: then
    /// the one selected row, and null for several, as nothing on the screen says which.
    /// </summary>
    internal FileEntry? KeyboardRow =>
        _cursor is not null && List.ItemContainerGenerator.ContainerFromItem(_cursor) is ListViewItem { IsKeyboardFocusWithin: true } ? _cursor.Entry
        : List.SelectedItems.Count == 1 ? ((FileRow)List.SelectedItems[0]!).Entry
        : null;

    private void InitFilter()
    {
        FilterField.TextChanged += (_, _) => ApplyFilter();
        FilterField.GotKeyboardFocus += (_, _) => Activated?.Invoke(this);
        FilterField.LostKeyboardFocus += FilterField_LostKeyboardFocus;
        FilterClose.Click += (_, _) => CloseFilter();
        List.PreviewMouseUp += (_, _) => CloseEmptyFilter();
    }

    public bool FilterHasKeyboard => FilterField.IsKeyboardFocusWithin;

    /// <summary>Its strip is there, and the next Escape is the strip's.</summary>
    internal bool FilterIsOpen => _filterOpen;

    /// <summary>Opens the strip, or goes back to its field.</summary>
    public void OpenFilter()
    {
        if (HoldsRow)
        {
            return;
        }

        Activated?.Invoke(this);
        if (!_filterOpen)
        {
            // The strip takes the list's last rows: the keyboard's stays in sight if it was.
            bool inSight = CursorInSight;
            _filterOpen = true;
            FilterStrip.Visibility = Visibility.Visible;
            ShowFilterCount();
            UpdateLayout();
            if (inSight)
            {
                List.ScrollIntoView(_cursor);
            }
        }

        _ = FilterField.Focus();
        FilterField.SelectAll();
    }

    /// <summary>A key pressed in the tab; true: it was the filter's.</summary>
    internal bool FilterKey(KeyEventArgs e)
    {
        if (!_filterOpen || !(FilterHasKeyboard || List.IsKeyboardFocusWithin))
        {
            return false;
        }

        if (e.Key == Key.Escape)
        {
            // Not held on from the press that closed something else: one press does one thing.
            if (!e.IsRepeat)
            {
                CloseFilter();
            }

            return true;
        }

        if (!FilterHasKeyboard || Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Enter or Key.Down or Key.Tab))
        {
            return false;
        }

        if (!_filter.IsEmpty && List.SelectedItems.Count == 0)
        {
            // A file that fits has come since: it is reached as the others are while typing.
            ReachCursor();
        }

        FocusKeyboardRow();
        return true;
    }

    /// <summary>Shows everything again; the list has the keyboard, on the row it was on.</summary>
    private void CloseFilter()
    {
        Activated?.Invoke(this);
        PutAwayStrip();
        FocusKeyboardRow();
    }

    /// <summary>The field was left with nothing in it.</summary>
    private void CloseEmptyFilter()
    {
        if (_filterOpen && _filter.IsEmpty && !FilterHasKeyboard)
        {
            PutAwayStrip();
        }
    }

    private void PutAwayStrip()
    {
        _filterOpen = false;
        FilterStrip.Visibility = Visibility.Collapsed;
        FilterField.Clear();
    }

    private void FilterField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => LeaveFilter(e);

    /// <summary>From a question or a menu the keyboard may go elsewhere in the tab, and not back to the field it came from.</summary>
    internal void LeaveFields(KeyboardFocusChangedEventArgs e)
    {
        if (!ReferenceEquals(e.NewFocus, PathField) && !ComesBack(PathField, e))
        {
            ShowPath();
        }

        if (!ReferenceEquals(e.NewFocus, FilterField))
        {
            LeaveFilter(e);
        }
    }

    private void LeaveFilter(KeyboardFocusChangedEventArgs e)
    {
        if (ComesBack(FilterField, e))
        {
            return;
        }

        if (List.IsMouseOver && (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed))
        {
            // The list grows when the strip goes, and a row under a held button must
            // not move away from the pointer: the button's release closes it.
            return;
        }

        CloseEmptyFilter();
    }

    /// <summary>The strip for rows that come with their filter, or no strip: the caller puts the rows.</summary>
    private void PutStrip(string text)
    {
        _filterText = text;
        _filter = NameFilter.Parse(text);
        _filterOpen = text.Length > 0;
        FilterStrip.Visibility = _filterOpen ? Visibility.Visible : Visibility.Collapsed;
        FilterField.Text = text;
        FilterField.CaretIndex = text.Length;
    }

    private bool Fits(FileRow row) => !row.IsUp && _filter.Fits(row.Entry.Name, row.Entry.Kind == FileKind.Folder);

    /// <summary>What the list shows of these rows: the same list while nothing is typed.</summary>
    private FileRowList Fitting(FileRowList every) => _filter.IsEmpty ? every : new FileRowList([.. every.Where(Fits)]);

    /// <summary>The field's text has changed, or the strip closed: other rows of the same folder are shown.</summary>
    private void ApplyFilter()
    {
        string text = _filterOpen ? FilterField.Text : string.Empty;
        if (text == _filterText)
        {
            return;
        }

        bool none = _filter.IsEmpty;
        _filterText = text;
        _filter = NameFilter.Parse(text);
        if (none && _filter.IsEmpty)
        {
            return;
        }

        EndMark();
        _dragStart = null;
        _dragRow = null;
        _dragSelected = [];
        bool hadFocus = List.IsKeyboardFocusWithin;
        FileRow? keyboard = _hiddenCursor ?? _cursor;
        HashSet<FileRow> marks = Marks();
        bool rested = _resting.Count > 0;
        marks.UnionWith(_resting);

        // The tab hears of it once, as in SetMarks.
        _syncing = true;
        _painting = true;
        try
        {
            List.SelectedItems.Clear();
            _rows = Fitting(_every);
            List.ItemsSource = _rows;
            List<FileRow> shown = marks.Count == 0 ? [] : [.. _rows.Where(marks.Contains)];
            marks.ExceptWith(shown);
            _resting = marks;
            _cursorIndex = keyboard is null ? -1 : _rows.IndexOf(keyboard);
            _hiddenCursor = _cursorIndex < 0 ? keyboard : null;
            if (_cursorIndex < 0 && _rows.Count > 0)
            {
                _cursorIndex = 0;
            }

            _cursor = _cursorIndex < 0 ? null : _rows[_cursorIndex];
            if (shown.Count > 0)
            {
                // One of several marks left alone is still a mark, and so is one that is back.
                _marking |= rested || _resting.Count > 0;
                List.SelectRows(shown);
            }
            else
            {
                ReachCursor();
            }
        }
        finally
        {
            _syncing = false;
            _painting = false;
        }

        ShowFilterCount();
        List.UpdateLayout();
        if (hadFocus)
        {
            FocusKeyboardRow();
        }
        else if (_cursor is not null)
        {
            List.ScrollIntoView(_cursor);
        }

        SelectionChanged?.Invoke(this);
    }

    /// <summary>With no mark shown the keyboard's row is selected, as if an arrow had reached it.</summary>
    private void ReachCursor()
    {
        _marking = false;
        _picked = false;
        if (_cursor is not { IsUp: false } row)
        {
            return;
        }

        bool syncing = _syncing;
        _syncing = true;
        try
        {
            List.SelectRows([row]);
        }
        finally
        {
            _syncing = syncing;
        }
    }

    /// <summary>The list has the keyboard, on its row; on none when it shows none.</summary>
    private void FocusKeyboardRow()
    {
        if (_cursor is null)
        {
            List.Focus();
            return;
        }

        FocusCursor();
        List.StartRangeAt(_cursor);
    }

    /// <summary><c>3 of 14</c>, never counting <c>..</c>.</summary>
    private void ShowFilterCount()
    {
        if (!_filterOpen)
        {
            return;
        }

        int all = _every.Count - (_every.Count > 0 && _every[0].IsUp ? 1 : 0);
        int shown = _filter.IsEmpty ? all : _rows.Count;
        FilterCount.Text = $"{shown} of {all}";
        FilterCount.Foreground = (Brush)FindResource(shown == 0 && !_filter.IsEmpty ? "Warn" : "Dim");
    }
}
