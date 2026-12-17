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

    /// <summary>A dev build's age as the title bar shows it (PLAN.md Updates).</summary>
    public static string Age(TimeSpan age) => age.TotalMinutes switch
    {
        < 1 => "built just now",
        < 60 => string.Create(CultureInfo.InvariantCulture, $"built {(int)age.TotalMinutes} min ago"),
        < 48 * 60 => string.Create(CultureInfo.InvariantCulture, $"built {(int)age.TotalHours} h ago"),
        _ => string.Create(CultureInfo.InvariantCulture, $"built {(int)age.TotalDays} d ago"),
    };

    /// <summary>How long until <see cref="Age"/>'s text changes, plus a second so the tick lands past the change.</summary>
    public static TimeSpan UntilAgeChanges(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1))
        {
            return TimeSpan.FromMinutes(1) - age + TimeSpan.FromSeconds(1);
        }

        TimeSpan step = age.TotalMinutes < 60 ? TimeSpan.FromMinutes(1)
            : age.TotalHours < 48 ? TimeSpan.FromHours(1)
            : TimeSpan.FromDays(1);
        return step - TimeSpan.FromTicks(age.Ticks % step.Ticks) + TimeSpan.FromSeconds(1);
    }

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
