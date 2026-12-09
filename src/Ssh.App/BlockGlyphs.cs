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

        string arms = string.Empty;
        bool horizontalDouble = false;
        bool verticalDouble = false;
        if (Box.TryGetValue(character, out (string Arms, bool H, bool V) box))
        {
            arms = box.Arms;
            horizontalDouble = box.H;
            verticalDouble = box.V;
            AddArm('L', horizontalDouble);
            AddArm('R', horizontalDouble);
            AddArm('U', verticalDouble);
            AddArm('D', verticalDouble);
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

        void AddArm(char arm, bool doubleLine)
        {
            if (!arms.Contains(arm, StringComparison.Ordinal))
            {
                return;
            }

            bool horizontal = arm is 'L' or 'R';
            bool positive = arm is 'R' or 'D';
            if (!doubleLine)
            {
                if (horizontal)
                {
                    Add(
                        positive ? centerX : left,
                        centerY - (thickness / 2),
                        positive ? right - centerX : centerX - left,
                        thickness);
                }
                else
                {
                    Add(
                        centerX - (thickness / 2),
                        positive ? centerY : top,
                        thickness,
                        positive ? bottom - centerY : centerY - top);
                }

                return;
            }

            // Two lines, one on each side of the centre, so they never overlap.
            foreach (double offset in new[] { -thickness, thickness })
            {
                if (horizontal)
                {
                    Add(
                        positive ? centerX : left,
                        centerY + offset - (thickness / 2),
                        positive ? right - centerX : centerX - left,
                        thickness);
                }
                else
                {
                    Add(
                        centerX + offset - (thickness / 2),
                        positive ? centerY : top,
                        thickness,
                        positive ? bottom - centerY : centerY - top);
                }
            }
        }
    }
}
