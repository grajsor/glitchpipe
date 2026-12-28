namespace Ssh.App;

/// <summary>
/// PLAN.md 7: titles shrink evenly from <see cref="MaxTitle"/> to <see cref="MinTitle"/>; then the strip scrolls,
/// keeping <c>+</c> reachable.
/// </summary>
public static class TabStripLayout
{
    public const double MaxTitle = 120;

    /// <summary>Room for a folder in the shell's title.</summary>
    public const double MaxShellTitle = 200;

    public const double MinTitle = 40;

    /// <summary>
    /// <paramref name="available"/> is the strip's width; <paramref name="chrome"/> each pill's width without its title
    /// (padding, border, margin, badge, ×).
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
    /// The mark for a drop at <paramref name="slot"/> (PLAN.md 7): mid-gap, the last pill's end, or 0 with no pills.
    /// <paramref name="others"/> are the pills but the dragged one, in strip coordinates.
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
