namespace Ssh.App;

/// <summary>The hover scroll (PLAN.md 7): out, pause, back, pause, repeat. The caller waits <see cref="Delay"/> first.</summary>
public static class TitleMarquee
{
    /// <summary>The leftward speed, in DIP per second.</summary>
    public const double Speed = 60;

    /// <summary>How long the title rests at each end.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    /// <summary>How long the pointer rests on the pill before the title moves.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(0.7);

    /// <summary>The leftward shift in DIP; 0 for a title that fits.</summary>
    public static double OffsetAt(TimeSpan sinceStart, double overflow)
    {
        if (overflow <= 0 || sinceStart <= TimeSpan.Zero)
        {
            return 0;
        }

        double travel = overflow / Speed;
        double period = (2 * travel) + (2 * Pause.TotalSeconds);
        double time = sinceStart.TotalSeconds % period;
        if (time < travel)
        {
            return time * Speed;
        }

        if (time < travel + Pause.TotalSeconds)
        {
            return overflow;
        }

        if (time < (2 * travel) + Pause.TotalSeconds)
        {
            return overflow - ((time - travel - Pause.TotalSeconds) * Speed);
        }

        return 0;
    }
}
