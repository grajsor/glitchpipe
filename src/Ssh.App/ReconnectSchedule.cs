using System.Globalization;

namespace Ssh.App;

/// <summary>
/// The auto-reconnect schedule (design 2026-12-11): the delays between the
/// attempts, the give-up time and the delays field's text. No clock and no UI,
/// so the whole arithmetic is unit-tested.
/// </summary>
public static class ReconnectSchedule
{
    /// <summary>The delays the first attempts wait: 5 s, 15 s, 30 s, then every 60 s.</summary>
    public static readonly IReadOnlyList<int> DefaultDelays = [5, 15, 30, 60];

    /// <summary>Minutes before a lost connection gives up retrying.</summary>
    public const int DefaultGiveUpMinutes = 10;

    /// <summary>How many delays the field may hold.</summary>
    public const int MaxDelays = 10;

    /// <summary>The longest delay, in seconds.</summary>
    public const int MaxDelaySeconds = 3600;

    /// <summary>The longest give-up time, in minutes.</summary>
    public const int MaxGiveUpMinutes = 1440;

    /// <summary>The most one attempt counts toward the give-up time: the PC may have slept during it.</summary>
    public static readonly TimeSpan LongestAttempt = TimeSpan.FromMinutes(1);

    /// <summary>How long a connection must have lasted for its loss to start the count anew.</summary>
    public static readonly TimeSpan LastingConnection = TimeSpan.FromMinutes(1);

    /// <summary>What a refused delays field is told, word for word.</summary>
    public const string DelaysRule = "retry delays must be 1 to 10 whole numbers of 1–3600 seconds, separated by commas";

    /// <summary>What a refused give-up field is told, word for word.</summary>
    public const string GiveUpRule = "give up must be 0–1440 minutes";

    /// <summary>Reads <c>5,15, 30 ,60</c>; false for anything outside the rule.</summary>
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

    /// <summary>The field's text: <c>5, 15, 30, 60</c>.</summary>
    public static string Format(IReadOnlyList<int> delays)
    {
        ArgumentNullException.ThrowIfNull(delays);
        return string.Join(", ", delays);
    }

    /// <summary>The wait before attempt <paramref name="attempt"/> (1 is the first); past the end the last repeats.</summary>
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
    /// The time spent on reconnecting with one more attempt in it, which counts at most
    /// <see cref="LongestAttempt"/> and its wait for a woken server (<paramref name="wakeWait"/>).
    /// </summary>
    public static TimeSpan AddAttempt(TimeSpan spent, TimeSpan took, TimeSpan wakeWait)
    {
        TimeSpan longest = LongestAttempt + wakeWait;
        return spent + (took < longest ? took : longest);
    }

    /// <summary>True when the waits and attempts since the loss add up to the give-up time; 0 is never.</summary>
    public static bool GiveUpReached(TimeSpan spent, TimeSpan giveUp) =>
        giveUp > TimeSpan.Zero && spent >= giveUp;
}
