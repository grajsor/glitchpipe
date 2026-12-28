using System.Globalization;

namespace Ssh.App;

/// <summary>
/// The auto-reconnect schedule: delays between attempts, the give-up time and the text of the delays field. It has no
/// clock and no UI, so it is unit-tested.
/// </summary>
public static class ReconnectSchedule
{
    /// <summary>In seconds; the last one repeats.</summary>
    public static readonly IReadOnlyList<int> DefaultDelays = [5, 15, 30, 60];

    public const int DefaultGiveUpMinutes = 10;

    public const int MaxDelays = 10;

    public const int MaxDelaySeconds = 3600;

    public const int MaxGiveUpMinutes = 1440;

    /// <summary>An attempt counts at most this long, as the PC may have slept during it.</summary>
    public static readonly TimeSpan LongestAttempt = TimeSpan.FromMinutes(1);

    /// <summary>A connection must have lasted this long for its loss to start the count anew.</summary>
    public static readonly TimeSpan LastingConnection = TimeSpan.FromMinutes(1);

    /// <summary>What a refused delays field is told, word for word.</summary>
    public const string DelaysRule = "retry delays must be 1 to 10 whole numbers of 1–3600 seconds, separated by commas";

    /// <summary>What a refused give-up field is told, word for word.</summary>
    public const string GiveUpRule = "give up must be 0–1440 minutes";

    public static bool TryParseDelays(string text, out int[] delays)
    {
        delays = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string[] parts = text.Split(',');
        if (parts.Length is < 1 or > MaxDelays)
        {
            return false;
        }

        int[] parsed = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ||
                seconds is < 1 or > MaxDelaySeconds)
            {
                return false;
            }

            parsed[i] = seconds;
        }

        delays = parsed;
        return true;
    }

    /// <summary>E.g. <c>5, 15, 30, 60</c>.</summary>
    public static string Format(IReadOnlyList<int> delays)
    {
        ArgumentNullException.ThrowIfNull(delays);
        return string.Join(", ", delays);
    }

    /// <summary>Attempt 1 is the first. Past the end of the list the last delay repeats.</summary>
    public static TimeSpan DelayFor(int attempt, IReadOnlyList<int> delays)
    {
        ArgumentNullException.ThrowIfNull(delays);
        if (delays.Count == 0)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromSeconds(delays[Math.Clamp(attempt - 1, 0, delays.Count - 1)]);
    }

    /// <summary>
    /// <paramref name="spent"/> plus one more attempt. The attempt counts at most <see cref="LongestAttempt"/> plus
    /// <paramref name="wakeWait"/>, the wait for a woken server.
    /// </summary>
    public static TimeSpan AddAttempt(TimeSpan spent, TimeSpan took, TimeSpan wakeWait)
    {
        TimeSpan longest = LongestAttempt + wakeWait;
        return spent + (took < longest ? took : longest);
    }

    /// <summary>A <paramref name="giveUp"/> of 0 never gives up.</summary>
    public static bool GiveUpReached(TimeSpan spent, TimeSpan giveUp) =>
        giveUp > TimeSpan.Zero && spent >= giveUp;
}
