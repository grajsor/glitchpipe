using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>Column widths, and tooltips for cut cells (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>The name column keeps at least this width when the pane is wide enough.</summary>
    private const double LeastName = 180;

    /// <summary>No column can be dragged narrower, so its edge can still be found.</summary>
    private const double LeastColumn = 30;

    /// <summary>The widths from FilePane.xaml, by heading, without the name column.</summary>
    private readonly Dictionary<string, double> _usualWidths = [];

    private Dictionary<string, double> _draggedWidths = [];

    /// <summary>The held column and its width at the press.</summary>
    private (GridViewColumn Column, double Width)? _heldEdge;

    private GridViewColumnCollection Columns => ((GridView)List.View).Columns;

    private void InitColumns()
    {
        foreach (GridViewColumn column in Beside())
        {
            _usualWidths[HeadingOf(column)] = column.Width;
        }

        ShowSort();
        List.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(Edge_Pressed));

        // Also for handled events: the heading sets a width first, and ours must win.
        List.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(Edge_DragStarted), handledEventsToo: true);
        List.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(Edge_DragDelta), handledEventsToo: true);
        List.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(Edge_DragCompleted), handledEventsToo: true);
    }

    /// <summary>All shown columns but the name column, which takes what they leave.</summary>
    private IEnumerable<GridViewColumn> Beside() => Columns.Where(column => column != NameColumn);

    private static string HeadingOf(GridViewColumn column) => (string)column.Header;

    private static FileSort SortOf(GridViewColumn column) => HeadingOf(column) switch
    {
        "size" => FileSort.Size,
        "permissions" => FileSort.Permissions,
        "owner" => FileSort.Owner,
        "group" => FileSort.Group,
        "changed" => FileSort.Changed,
        _ => FileSort.Name,
    };

    /// <summary>A click on another heading moves the arrow only when the sorted rows are there.</summary>
    private void ShowSort()
    {
        foreach (GridViewColumn column in new[] { NameColumn, SizeColumn, PermissionsColumn, OwnerColumn, GroupColumn, ChangedColumn })
        {
            column.HeaderTemplate = SortOf(column) == _builtSort
                ? (DataTemplate)FindResource(_builtDescending ? "FileHeadingDown" : "FileHeadingUp")
                : null;
        }
    }

    /// <summary>The width that was dragged, else the usual one.</summary>
    private double Wanted(GridViewColumn column) =>
        _draggedWidths.TryGetValue(HeadingOf(column), out double dragged) ? dragged : _usualWidths[HeadingOf(column)];

    /// <summary>
    /// A double-click on an edge fits the column to the rows in sight. The heading's own handling would leave the other
    /// columns in place.
    /// </summary>
    private void Edge_Pressed(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && e.OriginalSource is FrameworkElement { TemplatedParent: Thumb edge } && ColumnOf(edge) is { } column)
        {
            e.Handled = true;
            double had = column.Width;
            column.Width = double.NaN;
            List.UpdateLayout();
            Resize(column, Math.Ceiling(column.ActualWidth), had);
        }
    }

    /// <summary>The column whose right edge this is; null for the scroll bar's thumb.</summary>
    private static GridViewColumn? ColumnOf(object edge) => ((edge as Thumb)?.TemplatedParent as GridViewColumnHeader)?.Column;

    private void Edge_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (ColumnOf(e.OriginalSource) is { } column)
        {
            _heldEdge = (column, column.Width);
        }
    }

    /// <summary>
    /// Widens at the left end, where the name gives way, so the held edge stays and nothing is pushed out. The heading
    /// would count from the edge each time.
    /// </summary>
    private void Edge_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_heldEdge is { } held)
        {
            Resize(held.Column, held.Width + e.HorizontalChange, held.Width);
        }
    }

    private void Edge_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_heldEdge is not { } held)
        {
            return;
        }

        _heldEdge = null;
        if (e.Canceled)
        {
            // Another program took the mouse: restore the old width, as the heading does.
            _draggedWidths[HeadingOf(held.Column)] = held.Width;
        }

        UpdateNameWidth();
    }

    /// <summary>
    /// The name column keeps its least width. A column already wider than that allows may keep what it
    /// <paramref name="had"/>.
    /// </summary>
    private void Resize(GridViewColumn column, double width, double had)
    {
        double most = RoomForColumns - LeastName - Beside().Where(other => other != column).Sum(other => other.Width);
        _draggedWidths[HeadingOf(column)] = Math.Round(Math.Clamp(width, LeastColumn, Math.Max(LeastColumn, Math.Max(Math.Floor(most), had))));
        UpdateNameWidth();
    }

    /// <summary>4: the headings' edges; 11: the scroll bar.</summary>
    private double RoomForColumns => List.ActualWidth - 4 - 11;

    /// <summary>No tooltip for text that can be read as it is.</summary>
    private void Cell_ToolTipOpening(object sender, ToolTipEventArgs e) => e.Handled = sender is TextBlock cell && !IsCut(cell);

    internal static bool IsCut(TextBlock cell)
    {
        // Measured as WPF lays out the cell: FormattedText comes out a few pixels short.
        var whole = new TextBlock
        {
            Text = cell.Text,
            FontFamily = cell.FontFamily,
            FontSize = cell.FontSize,
            FontWeight = cell.FontWeight,
            FontStyle = cell.FontStyle,
            FontStretch = cell.FontStretch,
            UseLayoutRounding = cell.UseLayoutRounding,
        };
        TextOptions.SetTextFormattingMode(whole, TextOptions.GetTextFormattingMode(cell));
        VisualTreeHelper.SetRootDpi(whole, VisualTreeHelper.GetDpi(cell));
        whole.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return whole.DesiredSize.Width > cell.ActualWidth + 0.5;
    }
}
