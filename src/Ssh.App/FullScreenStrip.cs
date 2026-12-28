using System.Windows;

namespace Ssh.App;

/// <summary>
/// PLAN.md 3.13: the strip shows 3 s after entering, when the pointer rests on the top edge until 1 s after it leaves,
/// and always when pinned.
/// </summary>
public static class FullScreenStrip
{
    public static readonly TimeSpan ShownOnEnter = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Dwell = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(1);
    public const double Width = 520;
    public const double Height = 28;

    /// <summary>The middle third of the top two pixel rows.</summary>
    public static bool InZone(Point point, Rect monitor)
    {
        double third = monitor.Width / 3;
        return point.Y >= monitor.Top &&
            point.Y < monitor.Top + 2 &&
            point.X >= monitor.Left + third &&
            point.X < monitor.Left + (third * 2);
    }

    /// <summary>
    /// <paramref name="onBarFor"/>: time in the zone or on the strip, null when in neither. <paramref name="awayFor"/>:
    /// time since leaving, null when there or never there.
    /// </summary>
    public static bool Shown(bool wasShown, bool pinned, TimeSpan sinceEntered, TimeSpan? onBarFor, TimeSpan? awayFor)
    {
        if (pinned)
        {
            return true;
        }

        if (sinceEntered < ShownOnEnter)
        {
            return true; // the first three seconds are not cut short by the linger
        }

        if (onBarFor is { } onIt)
        {
            return wasShown || onIt >= Dwell;
        }

        if (wasShown)
        {
            return awayFor is not { } away || away < Linger;
        }

        return false;
    }
}
