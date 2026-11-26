namespace Ssh.App;

/// <summary>
/// Where a dragged tab pill lands, and how the pills around it make room
/// (TABS-AND-ARROWS.md). Pure slot arithmetic: <c>widths</c> are the item
/// containers' widths in order, each including the pill's 4 px right margin;
/// <c>offset</c> is how far the dragged pill has moved, in DIP (negative is
/// left). No WPF types, so the drag gesture stays a thin layer over this.
/// </summary>
public static class TabReorder
{
    /// <summary>
    /// The slot <paramref name="from"/> lands in after moving
    /// <paramref name="offset"/>: it passes a neighbour to the right only when
    /// its right edge is strictly past that neighbour's centre, and one to the
    /// left only when its left edge is strictly before it. Clamped to the
    /// strip, so dragging past either end lands in the first or last slot.
    /// </summary>
    public static int TargetIndex(IReadOnlyList<double> widths, int from, double offset)
    {
        ArgumentNullException.ThrowIfNull(widths);
        if (widths.Count == 0)
        {
            return 0;
        }

        int to = from;
        if (offset > 0)
        {
            double passed = 0;
            for (int i = from + 1; i < widths.Count; i++)
            {
                if (offset > passed + (widths[i] / 2))
                {
                    to = i;
                }

                passed += widths[i];
            }
        }
        else
        {
            double passed = 0;
            for (int i = from - 1; i >= 0; i--)
            {
                if (offset < (-widths[i] / 2) - passed)
                {
                    to = i;
                }

                passed += widths[i];
            }
        }

        return Math.Clamp(to, 0, widths.Count - 1);
    }

    /// <summary>
    /// How far pill <paramref name="index"/> slides to open the slot: towards
    /// the dragged pill's old place by its width, and zero for the dragged
    /// pill and for everything outside the range that moves.
    /// </summary>
    public static double Shift(IReadOnlyList<double> widths, int from, int to, int index)
    {
        ArgumentNullException.ThrowIfNull(widths);
        if (index > from && index <= to)
        {
            return -widths[from];
        }

        if (index >= to && index < from)
        {
            return widths[from];
        }

        return 0;
    }

    /// <summary>
    /// Where the dragged pill settles, relative to its old place: the width of
    /// everything between the two slots, with the sign of the move.
    /// </summary>
    public static double SlotOffset(IReadOnlyList<double> widths, int from, int to)
    {
        ArgumentNullException.ThrowIfNull(widths);
        double offset = 0;
        if (to > from)
        {
            for (int i = from + 1; i <= to; i++)
            {
                offset += widths[i];
            }
        }
        else
        {
            for (int i = to; i < from; i++)
            {
                offset -= widths[i];
            }
        }

        return offset;
    }
}
