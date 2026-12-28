namespace Ssh.App;

/// <summary>
/// Where a dragged pill lands and how others make room (PLAN.md 7); no WPF types. <c>widths</c> include each pill's 4
/// px right margin; <c>offset</c> is the drag in DIP, negative left.
/// </summary>
public static class TabReorder
{
    /// <summary>
    /// The slot the pill lands in: a neighbour is passed only when the dragged pill's leading edge is strictly past its
    /// centre. Clamped to the strip.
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
    /// How far the pill slides: the dragged pill's width towards its old place; zero for the dragged pill and outside
    /// the moved range.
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

    /// <summary>Relative to the old place: the widths between the slots, signed.</summary>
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
