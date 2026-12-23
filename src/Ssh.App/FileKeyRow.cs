using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The file tab's key row (SCREENS.md 7.13): its buttons fill the row's width and
/// follow it. They are equally wide while every text fits that; else each has its
/// own width and an equal share of what is left. When not even their own widths
/// fit, they go on as few rows as they need, spread evenly.
/// </summary>
public sealed class FileKeyRow : Panel
{
    private const double Gap = 8;
    private const double RowGap = 4;

    protected override Size MeasureOverride(Size availableSize)
    {
        double widest = 0;
        double height = 0;
        foreach (UIElement button in InternalChildren)
        {
            button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        foreach (UIElement[] row in Rows(availableSize.Width))
        {
            widest = Math.Max(widest, OwnWidth(row));
            height += (height > 0 ? RowGap : 0) + row.Max(button => button.DesiredSize.Height);
        }

        return new Size(Math.Min(widest, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (UIElement[] row in Rows(finalSize.Width))
        {
            double height = row.Max(button => button.DesiredSize.Height);
            double equal = Math.Max(0, (finalSize.Width - (Gap * (row.Length - 1))) / row.Length);
            bool even = row.All(button => button.DesiredSize.Width <= equal);
            double share = Math.Max(0, finalSize.Width - OwnWidth(row)) / row.Length;
            double x = 0;
            foreach (UIElement button in row)
            {
                double width = even ? equal : button.DesiredSize.Width + share;
                button.Arrange(new Rect(x, y, width, height));
                x += width + Gap;
            }

            y += height + RowGap;
        }

        return finalSize;
    }

    private static double OwnWidth(UIElement[] row) => row.Sum(button => button.DesiredSize.Width) + (Gap * (row.Length - 1));

    /// <summary>The fewest rows that hold the buttons at their own widths, about as many in each; else one button a row.</summary>
    private IEnumerable<UIElement[]> Rows(double width)
    {
        UIElement[] buttons = [.. InternalChildren.Cast<UIElement>().Where(button => button.Visibility != Visibility.Collapsed)];
        for (int count = 1; count < buttons.Length; count++)
        {
            UIElement[][] rows = [.. buttons.Chunk((buttons.Length + count - 1) / count)];
            if (rows.All(row => OwnWidth(row) <= width))
            {
                return rows;
            }
        }

        return buttons.Chunk(1);
    }
}
