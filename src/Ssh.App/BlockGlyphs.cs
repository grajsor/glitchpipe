using System.Windows;

namespace Ssh.App;

/// <summary>
/// The block and box-drawing characters a text font draws with gaps, drawn as
/// rectangles that reach their cell's edges (PLAN.md 7.1).
/// </summary>
public static class BlockGlyphs
{
    public static bool TryShapes(char character, Rect cell, List<Rect> shapes, out double opacity)
    {
        ArgumentNullException.ThrowIfNull(shapes);
        opacity = 1;
        if (character is < '\u2500' or > '\u2593')
        {
            return false;
        }

        double left = Math.Round(cell.Left);
        double top = Math.Round(cell.Top);
        double right = Math.Round(cell.Right);
        double bottom = Math.Round(cell.Bottom);
        double width = right - left;
        double height = bottom - top;
        double thickness = Math.Max(1, Math.Round(width / 8));
        double halfWidth = Math.Round(width / 2);
        double halfHeight = Math.Round(height / 2);
        double centerX = left + halfWidth;
        double centerY = top + halfHeight;

        Rect Full() => new(left, top, width, height);
        Rect Horizontal() => new(left, Math.Max(top, centerY - (thickness / 2)), width, thickness);
        Rect Vertical() => new(Math.Max(left, centerX - (thickness / 2)), top, thickness, height);

        switch (character)
        {
            case '█':
                shapes.Add(Full());
                break;
            case '▀':
                shapes.Add(new Rect(left, top, width, halfHeight));
                break;
            case '▄':
                shapes.Add(new Rect(left, centerY, width, height - halfHeight));
                break;
            case '▌':
                shapes.Add(new Rect(left, top, halfWidth, height));
                break;
            case '▐':
                shapes.Add(new Rect(centerX, top, width - halfWidth, height));
                break;
            case '░':
                shapes.Add(Full());
                opacity = 0.25;
                break;
            case '▒':
                shapes.Add(Full());
                opacity = 0.5;
                break;
            case '▓':
                shapes.Add(Full());
                opacity = 0.75;
                break;
            case '─':
                shapes.Add(Horizontal());
                break;
            case '│':
                shapes.Add(Vertical());
                break;
            case '┼':
                shapes.Add(Horizontal());
                shapes.Add(Vertical());
                break;
            case '═':
                shapes.Add(new Rect(left, Math.Max(top, centerY - thickness), width, thickness));
                shapes.Add(new Rect(left, Math.Min(bottom - thickness, centerY + 1), width, thickness));
                break;
            case '╔':
                shapes.Add(new Rect(centerX, centerY, right - centerX, thickness));
                shapes.Add(new Rect(centerX, centerY, thickness, bottom - centerY));
                break;
            default:
                // The other box lines and blocks fill the cell; they are inside it
                // and reach its edges, which is what the art needs.
                shapes.Add(Full());
                break;
        }

        for (int i = 0; i < shapes.Count; i++)
        {
            Rect shape = shapes[i];
            double shapeLeft = Math.Clamp(Math.Round(shape.Left), left, right);
            double shapeTop = Math.Clamp(Math.Round(shape.Top), top, bottom);
            double shapeRight = Math.Clamp(Math.Round(shape.Right), shapeLeft, right);
            double shapeBottom = Math.Clamp(Math.Round(shape.Bottom), shapeTop, bottom);
            shapes[i] = new Rect(shapeLeft, shapeTop, shapeRight - shapeLeft, shapeBottom - shapeTop);
        }

        return true;
    }
}
