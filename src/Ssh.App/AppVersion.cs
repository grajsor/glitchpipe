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

    /// <summary>The publish's UTC time as local time, or "unknown" when the build did not set it.</summary>
    public static string BuildTime()
    {
        string? value = Assembly.GetEntryAssembly()
            ?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "BuildTime")?.Value;
        if (string.IsNullOrWhiteSpace(value) ||
            !DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset utc))
        {
            return "unknown";
        }

        return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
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
