using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The columns' widths, and the whole text of a cell that is cut (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>The name keeps this much, as long as the pane has it.</summary>
    private const double LeastName = 180;

    /// <summary>A column is never dragged narrower: its edge can still be found.</summary>
    private const double LeastColumn = 30;

    /// <summary>The columns beside the name as FilePane.xaml has them, by their headings.</summary>
    private readonly Dictionary<string, double> _usualWidths = [];

    /// <summary>The widths of those that were dragged.</summary>
    private Dictionary<string, double> _draggedWidths = [];

    /// <summary>The column whose edge is held, and its width when it was pressed.</summary>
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

        // Also what the heading has handled: it sets a width of its own first, and this one is the last word.
        List.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(Edge_DragStarted), handledEventsToo: true);
        List.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(Edge_DragDelta), handledEventsToo: true);
        List.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(Edge_DragCompleted), handledEventsToo: true);
    }

    /// <summary>The columns shown now but the name's, which takes what they leave.</summary>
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

    /// <summary>The arrow at the heading the rows shown are sorted by: a click on another one moves it when its rows are there.</summary>
    private void ShowSort()
    {
        foreach (GridViewColumn column in new[] { NameColumn, SizeColumn, PermissionsColumn, OwnerColumn, GroupColumn, ChangedColumn })
        {
            column.HeaderTemplate = SortOf(column) == _builtSort
                ? (DataTemplate)FindResource(_builtDescending ? "FileHeadingDown" : "FileHeadingUp")
                : null;
        }
    }

    /// <summary>The width a column has when there is room: as it was dragged, else its usual one.</summary>
    private double Wanted(GridViewColumn column) =>
        _draggedWidths.TryGetValue(HeadingOf(column), out double dragged) ? dragged : _usualWidths[HeadingOf(column)];

    /// <summary>A double-click on an edge: as wide as the rows in sight need it. The heading would leave the others where they are.</summary>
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
    /// The column gets wider by as much as the pointer went right, at its left end, where the name gives way: the edge that
    /// is held stays, and nothing is pushed out of the pane. The heading itself would count from the edge each time.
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
            // Another program took the mouse: as it was, as the heading has it too.
            _draggedWidths[HeadingOf(held.Column)] = held.Width;
        }

        UpdateNameWidth();
    }

    /// <summary>As wide as asked, as long as the name keeps its least; a column that takes more already may keep what it <paramref name="had"/>.</summary>
    private void Resize(GridViewColumn column, double width, double had)
    {
        double most = RoomForColumns - LeastName - Beside().Where(other => other != column).Sum(other => other.Width);
        _draggedWidths[HeadingOf(column)] = Math.Round(Math.Clamp(width, LeastColumn, Math.Max(LeastColumn, Math.Max(Math.Floor(most), had))));
        UpdateNameWidth();
    }

    /// <summary>4: the headings' edges; 11: the scroll bar.</summary>
    private double RoomForColumns => List.ActualWidth - 4 - 11;

    /// <summary>A cell's tooltip is its whole text: not for one that can be read as it is.</summary>
    private void Cell_ToolTipOpening(object sender, ToolTipEventArgs e) => e.Handled = sender is TextBlock cell && !IsCut(cell);

    internal static bool IsCut(TextBlock cell)
    {
        // A text block of its own, measured as WPF lays the cell out: a FormattedText comes out a few pixels short.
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
