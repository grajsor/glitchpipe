using System.Globalization;

namespace Ssh.App;

/// <summary>The file panes' words: a size and the time a copy has left (PLAN.md 7.1).</summary>
public static class FileText
{
    /// <summary>1024-based, one decimal below 10, none from 10 up.</summary>
    public static string Size(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        }

        double value = bytes / 1024.0;
        string unit = "KB";
        if (value >= 1024)
        {
            value /= 1024;
            unit = "MB";
        }

        if (value >= 1024)
        {
            value /= 1024;
            unit = "GB";
        }

        if (value >= 1024)
        {
            value /= 1024;
            unit = "TB";
        }

        string number = value < 10
            ? value.ToString("0.#", CultureInfo.InvariantCulture)
            : value.ToString("0", CultureInfo.InvariantCulture);
        return $"{number} {unit}";
    }

    public static string TimeLeft(TimeSpan time)
    {
        if (time <= TimeSpan.Zero)
        {
            return "0 s left";
        }

        if (time.TotalSeconds < 60)
        {
            return $"{(int)time.TotalSeconds} s left";
        }

        if (time.TotalMinutes < 60)
        {
            return $"{(int)time.TotalMinutes} min left";
        }

        return $"{(int)time.TotalHours} h left";
    }
}
