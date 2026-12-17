using System.Globalization;
using System.Reflection;

namespace Ssh.App;

/// <summary>The header's version text: a release tag, or the build's commit.</summary>
public static class AppVersion
{
    public static string Label(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational))
        {
            return "dev";
        }

        string value = informational.Trim();
        int plus = value.IndexOf('+');
        string version = plus >= 0 ? value[..plus] : value;
        string commit = plus >= 0 ? value[(plus + 1)..] : string.Empty;
        if (IsRelease(version))
        {
            return "v" + version;
        }

        return commit.Length switch
        {
            >= 7 => "dev " + commit[..7],
            > 0 => "dev " + commit,
            _ => "dev",
        };
    }

    /// <summary>The entry assembly's informational version, as the header shows it.</summary>
    public static string Current() => Label(
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>The publish's UTC time, or null when the build did not set it.</summary>
    public static DateTimeOffset? BuiltUtc()
    {
        string? value = Assembly.GetEntryAssembly()
            ?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "BuildTime")?.Value;
        return !string.IsNullOrWhiteSpace(value) &&
            DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset utc)
            ? utc
            : null;
    }

    /// <summary>The publish's UTC time as local time, or "unknown" when the build did not set it.</summary>
    public static string BuildTime() => BuiltUtc() is { } utc
        ? utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
        : "unknown";

    /// <summary>A dev build's age as the title bar shows it, to the minute (PLAN.md Updates).</summary>
    public static string Age(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1))
        {
            return "built just now";
        }

        string text = age.Days > 0 ? string.Create(CultureInfo.InvariantCulture, $"{age.Days}d {age.Hours}h {age.Minutes}m")
            : age.Hours > 0 ? string.Create(CultureInfo.InvariantCulture, $"{age.Hours}h {age.Minutes}m")
            : string.Create(CultureInfo.InvariantCulture, $"{age.Minutes}m");
        return $"built {text} ago";
    }

    /// <summary>How long until <see cref="Age"/>'s text changes (the next whole minute), plus a second so the tick lands past it.</summary>
    public static TimeSpan UntilAgeChanges(TimeSpan age) =>
        (age < TimeSpan.Zero ? -age : TimeSpan.FromTicks(TimeSpan.TicksPerMinute - (age.Ticks % TimeSpan.TicksPerMinute)))
        + TimeSpan.FromSeconds(1);

    private static bool IsRelease(string value)
    {
        if (value.Length < 8 || value[6] != '.')
        {
            return false;
        }

        return int.TryParse(value.AsSpan(0, 6), NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
            int.TryParse(value.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }
}
