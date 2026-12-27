namespace Ssh.App;

/// <summary>
/// The tab strip's arithmetic (PLAN.md 7): every pill's title shrinks evenly
/// with the space available, from <see cref="MaxTitle"/> down to
/// <see cref="MinTitle"/>; below that the strip overflows and scrolls, so
/// <c>+</c> stays reachable.
/// </summary>
public static class TabStripLayout
{
    public const double MaxTitle = 120;

    /// <summary>The widest title while tabs show the shell's title too, so that a folder has room.</summary>
    public const double MaxShellTitle = 200;

    public const double MinTitle = 40;

    /// <summary>
    /// The width of one pill's title when <paramref name="available"/> is the
    /// strip's width and <paramref name="chrome"/> each pill's width without
    /// its title (padding, border, margin, badge, ×), at most <paramref name="widest"/>.
    /// </summary>
    public static double TitleWidth(double available, IReadOnlyList<double> chrome, double widest = MaxTitle)
    {
        ArgumentNullException.ThrowIfNull(chrome);
        if (chrome.Count == 0)
        {
            return widest;
        }

        double chromeSum = 0;
        foreach (double width in chrome)
        {
            chromeSum += width;
        }

        return Math.Clamp((available - chromeSum) / chrome.Count, MinTitle, widest);
    }

    /// <summary>
    /// Where a tab dropped into a strip at <paramref name="slot"/> is marked
    /// (PLAN.md 7): the middle of the gap before the pill now at that slot,
    /// the end of the last pill for the last slot, the strip's start when it
    /// has none. <paramref name="others"/> are the strip's pills but the
    /// dragged one, in order, as left and right edges in the strip's own
    /// coordinates.
    /// </summary>
    public static double InsertX(IReadOnlyList<(double Left, double Right)> others, int slot)
    {
        ArgumentNullException.ThrowIfNull(others);
        if (others.Count == 0)
        {
            return 0;
        }

        if (slot <= 0)
        {
            return others[0].Left;
        }

        return slot >= others.Count
            ? others[^1].Right
            : (others[slot - 1].Right + others[slot].Left) / 2;
    }

    /// <summary>True when the pills cannot fit at <see cref="MinTitle"/> and the strip must scroll.</summary>
    public static bool Overflows(double available, IReadOnlyList<double> chrome)
    {
        ArgumentNullException.ThrowIfNull(chrome);
        double needed = chrome.Count * MinTitle;
        foreach (double width in chrome)
        {
            needed += width;
        }

        return needed > available;
    }
}
