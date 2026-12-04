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

    /// <summary>
    /// The owner and group names from a listing's <c>ls -l</c> line
    /// (<c>-rw-r----- 1 syslog adm 18686787 Dec 4 16:00 syslog</c>): the third
    /// word, and everything from the fourth up to the size. Anything else — no
    /// line, one too long or of another shape, a control character — gives the
    /// numbers the attributes hold.
    /// </summary>
    public static (string Owner, string Group) Owners(string? line, long size, string userId, string groupId)
    {
        (string Owner, string Group) numbers = (userId, groupId);
        if (line is null || line.Length > 1024)
        {
            return numbers;
        }

        string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 7)
        {
            return numbers;
        }

        // The mode, the link count, the owner, then the group up to the size.
        int owner = 2;
        string digits = size.ToString(CultureInfo.InvariantCulture);
        int at = -1;
        for (int i = owner + 1; i < words.Length - 1; i++)
        {
            if (words[i] == digits)
            {
                at = i;
                break;
            }
        }

        if (at <= owner + 1)
        {
            return numbers;
        }

        string ownerName = words[owner];
        string groupName = string.Join(' ', words[(owner + 1)..at]).Trim();
        if (groupName.Length == 0 || HasControl(ownerName) || HasControl(groupName))
        {
            return numbers;
        }

        return (ownerName, groupName);
    }

    /// <summary>A file's changed time as the panes show it: <c>09:05</c>, <c>3 dec</c> or <c>2025</c>.</summary>
    public static string Changed(DateTime changed, DateTime now)
    {
        if (changed.Date == now.Date)
        {
            return changed.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        return changed.Year == now.Year
            ? changed.ToString("d MMM", CultureInfo.InvariantCulture).ToLowerInvariant()
            : changed.ToString("yyyy", CultureInfo.InvariantCulture);
    }

    private static bool HasControl(string text) => text.Any(char.IsControl);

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
