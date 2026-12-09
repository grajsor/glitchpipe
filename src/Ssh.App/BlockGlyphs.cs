using System.Windows;

namespace Ssh.App;

/// <summary>
/// The box and block characters the app draws itself, as rectangles that reach
/// their cell's edges (PLAN.md 7.1). A box character is its arms (L, R, U, D);
/// an arm is one line, or two when its orientation is double.
/// </summary>
public static class BlockGlyphs
{
    // character: arms, horizontal arms double, vertical arms double.
    private static readonly Dictionary<char, (string Arms, bool H, bool V)> Box = new()
    {
        ['─'] = ("LR", false, false),
        ['═'] = ("LR", true, true),
        ['│'] = ("UD", false, false),
        ['║'] = ("UD", true, true),
        ['┌'] = ("RD", false, false),
        ['╔'] = ("RD", true, true),
        ['╒'] = ("RD", true, false),
        ['╓'] = ("RD", false, true),
        ['┐'] = ("LD", false, false),
        ['╗'] = ("LD", true, true),
        ['╕'] = ("LD", true, false),
        ['╖'] = ("LD", false, true),
        ['└'] = ("RU", false, false),
        ['╚'] = ("RU", true, true),
        ['╘'] = ("RU", true, false),
        ['╙'] = ("RU", false, true),
        ['┘'] = ("LU", false, false),
        ['╝'] = ("LU", true, true),
        ['╛'] = ("LU", true, false),
        ['╜'] = ("LU", false, true),
        ['├'] = ("UDR", false, false),
        ['╠'] = ("UDR", true, true),
        ['╞'] = ("UDR", true, false),
        ['╟'] = ("UDR", false, true),
        ['┤'] = ("UDL", false, false),
        ['╣'] = ("UDL", true, true),
        ['╡'] = ("UDL", true, false),
        ['╢'] = ("UDL", false, true),
        ['┬'] = ("LRD", false, false),
        ['╦'] = ("LRD", true, true),
        ['╤'] = ("LRD", true, false),
        ['╥'] = ("LRD", false, true),
        ['┴'] = ("LRU", false, false),
        ['╩'] = ("LRU", true, true),
        ['╧'] = ("LRU", true, false),
        ['╨'] = ("LRU", false, true),
        ['┼'] = ("LRUD", false, false),
        ['╬'] = ("LRUD", true, true),
        ['╪'] = ("LRUD", true, false),
        ['╫'] = ("LRUD", false, true),
    };

    public static bool TryShapes(char character, Rect cell, List<Rect> shapes, out double opacity)
    {
        ArgumentNullException.ThrowIfNull(shapes);
        opacity = 1;
        double left = Math.Round(cell.Left);
        double top = Math.Round(cell.Top);
        double right = Math.Round(cell.Right);
        double bottom = Math.Round(cell.Bottom);
        double width = right - left;
        double height = bottom - top;
        double thickness = Math.Max(1, Math.Round(width / 8));
        double centerX = left + Math.Round(width / 2);
        double centerY = top + Math.Round(height / 2);

        if (Box.TryGetValue(character, out (string Arms, bool H, bool V) box))
        {
            AddBox(box.Arms, box.H, box.V);
            return true;
        }
        switch (character)
        {
            case '█':
                Add(left, top, width, height);
                return true;
            case '▀':
                Add(left, top, width, centerY - top);
                return true;
            case '▄':
                Add(left, centerY, width, bottom - centerY);
                return true;
            case '▌':
                Add(left, top, centerX - left, height);
                return true;
            case '▐':
                Add(centerX, top, right - centerX, height);
                return true;
            case '░':
                Add(left, top, width, height);
                opacity = 0.25;
                return true;
            case '▒':
                Add(left, top, width, height);
                opacity = 0.5;
                return true;
            case '▓':
                Add(left, top, width, height);
                opacity = 0.75;
                return true;
        }

        if (character is >= '\u2581' and <= '\u2587')
        {
            double bar = Math.Max(1, Math.Round(height * (character - '\u2580') / 8));
            Add(left, bottom - bar, width, bar);
            return true;
        }

        if (character is >= '\u2589' and <= '\u258F')
        {
            double bar = Math.Max(1, Math.Round(width * ('\u2590' - character) / 8));
            Add(left, top, bar, height);
            return true;
        }

        return false;

        void Add(double x, double y, double w, double h)
        {
            double ww = Math.Max(1, Math.Round(w));
            double hh = Math.Max(1, Math.Round(h));
            double x1 = Math.Clamp(Math.Round(x), left, Math.Max(left, right - 1));
            double y1 = Math.Clamp(Math.Round(y), top, Math.Max(top, bottom - 1));
            double x2 = Math.Clamp(x1 + ww, x1 + 1, right);
            double y2 = Math.Clamp(y1 + hh, y1 + 1, bottom);
            if (x2 > x1 && y2 > y1)
            {
                shapes.Add(new Rect(x1, y1, x2 - x1, y2 - y1));
            }
        }

        // The junction as a small grid: a single line is one band at the centre,
        // a double line is band, gap, band. Arms run from the junction to their
        // edge. Which cells are filled decides how the lines meet, so a double
        // corner's outer and inner lines both turn the corner.
        void AddBox(string arms, bool horizontalDouble, bool verticalDouble)
        {
            bool l = arms.Contains('L', StringComparison.Ordinal);
            bool r = arms.Contains('R', StringComparison.Ordinal);
            bool u = arms.Contains('U', StringComparison.Ordinal);
            bool d = arms.Contains('D', StringComparison.Ordinal);
            double vs = centerX - Math.Floor(thickness / 2);
            double hs = centerY - Math.Floor(thickness / 2);
            double[] xs = verticalDouble
                ? [left, vs - thickness, vs, vs + thickness, vs + (2 * thickness), right]
                : [left, vs, vs + thickness, right];
            double[] ys = horizontalDouble
                ? [top, hs - thickness, hs, hs + thickness, hs + (2 * thickness), bottom]
                : [top, hs, hs + thickness, bottom];
            int nx = xs.Length - 1;
            int ny = ys.Length - 1;

            bool Inside(int c, int row)
            {
                if (c < 0 || c >= nx || row < 0 || row >= ny)
                {
                    return true; // past the cell's edge an arm goes on
                }

                bool midX = c >= 1 && c <= nx - 2;
                bool midY = row >= 1 && row <= ny - 2;
                return (midX && midY) ||
                    (l && c == 0 && midY) ||
                    (r && c == nx - 1 && midY) ||
                    (u && row == 0 && midX) ||
                    (d && row == ny - 1 && midX);
            }

            bool Filled(int c, int row)
            {
                if (!Inside(c, row))
                {
                    return false;
                }

                if (horizontalDouble == verticalDouble)
                {
                    // All single or all double: the outline of the arms' shape.
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            if (!Inside(c + dx, row + dy))
                            {
                                return true;
                            }
                        }
                    }

                    return false;
                }

                if (horizontalDouble)
                {
                    // Two horizontal lines (rows 1 and 3), one vertical (column 1).
                    if (row is 1 or 3)
                    {
                        return true;
                    }

                    return c == 1 && (row != 2 || (u && d) || (l != r));
                }

                // Two vertical lines (columns 1 and 3), one horizontal (row 1).
                if (c is 1 or 3)
                {
                    return true;
                }

                return row == 1 && (c != 2 || (l && r) || (u != d));
            }

            for (int c = 0; c < nx; c++)
            {
                for (int row = 0; row < ny; row++)
                {
                    if (Filled(c, row) && xs[c + 1] > xs[c] && ys[row + 1] > ys[row])
                    {
                        Add(xs[c], ys[row], xs[c + 1] - xs[c], ys[row + 1] - ys[row]);
                    }
                }
            }
        }
    }

    /// <summary>Whether the app draws this character itself (a cheap test for the renderer).</summary>
    public static bool Draws(char character) =>
        Box.ContainsKey(character) ||
        character is '█' or '▀' or '▄' or '▌' or '▐' or '░' or '▒' or '▓' ||
        character is (>= '\u2581' and <= '\u2587') or (>= '\u2589' and <= '\u258F');
}