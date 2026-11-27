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

    public const double MinTitle = 40;

    /// <summary>
    /// The width of one pill's title when <paramref name="available"/> is the
    /// strip's width and <paramref name="chrome"/> each pill's width without
    /// its title (padding, border, margin, badge, ×).
    /// </summary>
    public static double TitleWidth(double available, IReadOnlyList<double> chrome)
    {
        ArgumentNullException.ThrowIfNull(chrome);
        if (chrome.Count == 0)
        {
            return MaxTitle;
        }

        double chromeSum = 0;
        foreach (double width in chrome)
        {
            chromeSum += width;
        }

        return Math.Clamp((available - chromeSum) / chrome.Count, MinTitle, MaxTitle);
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
