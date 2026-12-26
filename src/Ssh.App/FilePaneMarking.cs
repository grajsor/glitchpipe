using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The right mouse button marks rows as Insert does (PLAN.md 7.1): a click marks
/// or unmarks, a drag does the same to every row it passes, and held still on a
/// row it opens the row menu.
/// </summary>
public partial class FilePane
{
    private readonly DispatcherTimer _markHold = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _markScroll = new() { Interval = TimeSpan.FromMilliseconds(50) };

    /// <summary>The row the right button is held on, or null when no press is on.</summary>
    private FileRow? _markRow;
    private int _markFrom;

    /// <summary>The last row a drag painted; -1 while the press has marked nothing.</summary>
    private int _markLast = -1;
    private bool _markOn;
    private Point _markAt;

    /// <summary>Where the rows are in the list: under the headings, beside the scroll bar.</summary>
    private Rect _markArea;

    /// <summary>The next right release belongs to a press handled here: it opens no menu and picks no item.</summary>
    private bool _markRelease;

    /// <summary>True while rows are painted: the tab hears of them once, not once per row.</summary>
    private bool _painting;

    /// <summary>A right click marked a row (false), or the button was held and opened the menu (true).</summary>
    internal event Action<bool>? RightUsed;

    private void InitMarking()
    {
        _markHold.Tick += (_, _) => HoldMark();
        _markScroll.Tick += (_, _) => ScrollMark();
    }

    private void List_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        EndMark();
        _markRelease = false;
        if (_drag is not null || List.IsMouseCaptured)
        {
            // The left button holds or drags a row.
            _markRelease = true;
            e.Handled = true;
            return;
        }

        Activated?.Invoke(this);
        if (RowAt(e.OriginalSource) is not { } row)
        {
            if (!InHeaderOrScrollBar(e.OriginalSource))
            {
                List.SelectedItems.Clear();
            }

            return;
        }

        if (e.StylusDevice is not null || !StartMark(row, e.GetPosition(List)))
        {
            // A pen's or finger's long press: WPF opens the menu on its release.
            SelectForMenu(row);
            return;
        }

        // Handled, or the row would select itself.
        e.Handled = true;
    }

    /// <summary>The row menu is for the selected rows when this row is one of them, else for this row alone.</summary>
    private void SelectForMenu(FileRow row)
    {
        if (!List.SelectedItems.Contains(row))
        {
            List.SelectedItems.Clear();
            List.SelectedItems.Add(row);
        }

        _cursor = row;
        _cursorIndex = _rows.IndexOf(row);
        _hiddenCursor = null;
    }

    private bool StartMark(FileRow row, Point at)
    {
        if (List.ItemContainerGenerator.ContainerFromItem(row) is not ListViewItem item ||
            VisualTreeHelper.GetParent(item) is not UIElement rows)
        {
            return false;
        }

        // All set before the capture: WPF sends a mouse move while it is taken.
        _markRow = row;
        _markFrom = _rows.IndexOf(row);
        _markLast = -1;
        _markAt = at;
        _markArea = rows.TransformToAncestor(List).TransformBounds(new Rect(rows.RenderSize));
        if (!List.CaptureMouse())
        {
            _markRow = null;
            return false;
        }

        _markRelease = true;
        _markHold.Start();
        FocusMark(_markFrom);
        return true;
    }

    /// <summary>
    /// The keyboard goes to this row without changing the selection, and the list
    /// stays where it is: a row cut off at the edge is not scrolled away from the pointer.
    /// </summary>
    private void FocusMark(int index)
    {
        _cursor = _rows[index];
        _cursorIndex = index;
        if (List.ItemContainerGenerator.ContainerFromItem(_cursor) is ListViewItem { IsKeyboardFocused: true })
        {
            List.StartRangeAt(_cursor);
            return;
        }

        ScrollViewer? scroller = FindScroller(List);
        double offset = scroller?.VerticalOffset ?? 0;
        FocusCursor();
        List.StartRangeAt(_cursor);
        List.UpdateLayout();
        if (scroller is not null && scroller.VerticalOffset != offset)
        {
            scroller.ScrollToVerticalOffset(offset);
            List.UpdateLayout();
        }
    }

    /// <summary>Ends the press, whatever ended it; what it has marked stays.</summary>
    private void EndMark()
    {
        if (_markRow is null)
        {
            return;
        }

        _markRow = null;
        _markHold.Stop();
        _markScroll.Stop();
        List.ReleaseMouseCapture();
    }

    private void MoveMark(Point at)
    {
        _markAt = at;
        if (!_markArea.Contains(at))
        {
            _markHold.Stop();
        }

        _markScroll.IsEnabled = at.Y < _markArea.Top || at.Y >= _markArea.Bottom;
        PaintToPointer();
    }

    /// <summary>Past the top or bottom edge the list scrolls, faster further out, and paints as it goes.</summary>
    private void ScrollMark()
    {
        if (_markRow is null || FindScroller(List) is not { } scroller)
        {
            return;
        }

        bool up = _markAt.Y < _markArea.Top;
        double past = up ? _markArea.Top - _markAt.Y : _markAt.Y - _markArea.Bottom;
        for (int lines = Math.Min(10, 1 + (int)(past / 24)); lines > 0; lines--)
        {
            if (up)
            {
                scroller.LineUp();
            }
            else
            {
                scroller.LineDown();
            }
        }

        List.UpdateLayout();

        // The new layout can end the press (a mouse move, a lost capture).
        if (_markRow is not null)
        {
            PaintToPointer();
        }
    }

    private void PaintToPointer()
    {
        // Beside the list or past an edge counts as the nearest row, below the last row as the last.
        double x = Math.Max(_markArea.Left, Math.Min(_markAt.X, _markArea.Right - 1));
        double y = Math.Max(_markArea.Top, Math.Min(_markAt.Y, _markArea.Bottom - 1));
        int index;
        if (List.InputHitTest(new Point(x, y)) is { } hit && RowAt(hit) is { } row)
        {
            index = _rows.IndexOf(row);
        }
        else if (List.ItemContainerGenerator.ContainerFromIndex(_rows.Count - 1) is ListViewItem last &&
            last.TranslatePoint(default, List).Y < y)
        {
            index = _rows.Count - 1;
        }
        else
        {
            return;
        }

        if (index != (_markLast < 0 ? _markFrom : _markLast))
        {
            _markHold.Stop();
            PaintTo(index);
        }
    }

    /// <summary>Does to every row up to this one what a click does to the pressed row; a fast move skips rows.</summary>
    private void PaintTo(int index)
    {
        _syncing = true;
        _painting = true;
        try
        {
            if (_markLast < 0)
            {
                // A row only the arrows or a click reached is not a mark (PLAN.md 7.1).
                bool selected = List.SelectedItems.Contains(_rows[_markFrom]);
                bool up = _rows[_markFrom].IsUp;
                if (!_marking && !_picked && List.SelectedItems.Count == 1 && (!selected || up))
                {
                    List.SelectedItems.Clear();
                }

                _markOn = !selected || up;
                _markLast = _markFrom;
            }

            for (int i = Math.Min(_markLast, index); i <= Math.Max(_markLast, index); i++)
            {
                FileRow row = _rows[i];
                if (row.IsUp || List.SelectedItems.Contains(row) == _markOn)
                {
                    continue;
                }

                if (_markOn)
                {
                    List.SelectedItems.Add(row);
                }
                else
                {
                    List.SelectedItems.Remove(row);
                }
            }

            _markLast = index;
            _marking = List.SelectedItems.Count > 0;
        }
        finally
        {
            _syncing = false;
            _painting = false;
        }

        SelectionChanged?.Invoke(this);
    }

    private void List_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_markRelease)
        {
            return;
        }

        // Handled, or WPF would open the menu.
        _markRelease = false;
        e.Handled = true;
        if (_markRow is not { } row)
        {
            CloseEmptyFilter();
            return;
        }

        bool click = _markLast < 0 && !row.IsUp;
        if (click)
        {
            PaintTo(_markFrom);
        }

        EndMark();
        if (_markLast >= 0)
        {
            FocusMark(_markLast);
        }

        CloseEmptyFilter();
        if (click && _markOn)
        {
            RightUsed?.Invoke(false);
        }
    }

    private void List_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, List))
        {
            EndMark();
        }
    }

    private void List_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => EndMark();

    /// <summary>Held still on a row for half a second: the row menu, at the pointer.</summary>
    private void HoldMark()
    {
        _markHold.Stop();
        if (_markRow is not { } row)
        {
            return;
        }

        EndMark();
        CloseEmptyFilter();
        SelectForMenu(row);
        RowMenu.PlacementTarget = List;
        RowMenu.PlacementRectangle = new Rect(_markAt, default(Size));
        RowMenu.CustomPopupPlacementCallback = PlaceHeldMenu;
        RowMenu.Placement = PlacementMode.Custom;
        RowMenu.IsOpen = true;
        RightUsed?.Invoke(true);
    }

    /// <summary>
    /// The pointer is on the menu's own edge, in whichever corner the screen has
    /// room for: a release there is over no item, and not outside the menu, which
    /// would close it. Sizes are in screen pixels.
    /// </summary>
    private CustomPopupPlacement[] PlaceHeldMenu(Size menu, Size target, Point offset)
    {
        double edge = 2 * VisualTreeHelper.GetDpi(List).DpiScaleX;
        double left = edge - menu.Width;
        double above = edge - menu.Height;
        return
        [
            new CustomPopupPlacement(new Point(-edge, -edge), PopupPrimaryAxis.None),
            new CustomPopupPlacement(new Point(left, -edge), PopupPrimaryAxis.None),
            new CustomPopupPlacement(new Point(-edge, above), PopupPrimaryAxis.None),
            new CustomPopupPlacement(new Point(left, above), PopupPrimaryAxis.None),
        ];
    }

    private void RowMenu_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) => _markRelease = false;

    /// <summary>The release of the press that opened the menu: WPF takes a right release on an item as a click.</summary>
    private void RowMenu_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_markRelease)
        {
            _markRelease = false;
            e.Handled = true;
        }
    }

    /// <summary>The menu key places the menu itself; the held button's rectangle must not move it.</summary>
    private void RowMenu_Closed(object sender, RoutedEventArgs e)
    {
        RowMenu.ClearValue(ContextMenu.PlacementTargetProperty);
        RowMenu.ClearValue(ContextMenu.PlacementRectangleProperty);
        RowMenu.ClearValue(ContextMenu.CustomPopupPlacementCallbackProperty);
        RowMenu.ClearValue(ContextMenu.PlacementProperty);
    }
}
