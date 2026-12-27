using System.Windows;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The find's matches on the terminal's scroll bar: a line for each row that has one, over the bar's right third
/// (PLAN.md 6). The bar has no arrows, so its whole height is the history and the screen.
/// </summary>
internal sealed class ScrollMarks : FrameworkElement
{
    private int[] _rows = [];
    private int _of;
    private Brush _brush = Brushes.Transparent;

    /// <summary>
    /// Marks <paramref name="rows"/>, ascending, of the <paramref name="of"/> rows the bar stands for, in the terminal's
    /// yellow: the bar has the terminal's background, whatever the app's theme.
    /// </summary>
    internal void Show(int[] rows, int of, ColorScheme scheme)
    {
        _brush = new SchemeChoice(scheme).Colours[2];
        _rows = rows;
        _of = of;
        InvalidateVisual();
    }

    internal void Clear()
    {
        _rows = [];
        InvalidateVisual();
    }

    /// <summary>One line a pixel row, however many matches are there, as the viewer's ticks.</summary>
    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleY;
        double tall = Math.Max(1, Math.Round(2 * dpi)) / dpi;
        double lowest = Math.Floor(Math.Max(0, ActualHeight - tall) * dpi);
        double last = -1;
        foreach (int row in _rows)
        {
            double at = Math.Min(lowest, Math.Floor(ActualHeight * dpi * row / _of));
            if (at > last)
            {
                last = at;
                drawingContext.DrawRectangle(_brush, null, new Rect(0, at / dpi, ActualWidth, tall));
            }
        }
    }
}
