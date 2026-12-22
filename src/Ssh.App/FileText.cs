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

    /// <summary>
    /// The progress row's text (PLAN.md 7.1): a one-file batch keeps the line it
    /// has always had; a batch of files counts the whole batch; one with folders
    /// says how far it has got without inventing a total.
    /// </summary>
    public static string CopyLine(CopyProgress progress)
    {
        string head = $"{FileWords.Visible(progress.Name)} → {FileWords.Visible(progress.ToFolder)}";
        if (progress.FileCount is > 1)
        {
            int fileCount = progress.FileCount.Value;
            int fileNumber = Math.Min(progress.FileNumber, fileCount);
            long done = progress.BatchDone;
            long total = progress.BatchTotal ?? done;
            if (total < done)
            {
                total = done;
            }

            string sizes = BatchSize(done, total);
            string left = progress.BatchBytesPerSecond > 0 && total > done
                ? TimeLeft(TimeSpan.FromSeconds((total - done) / progress.BatchBytesPerSecond))
                : string.Empty;
            return WithRoute(Drop($"{head} · file {fileNumber} of {fileCount} · {sizes} · {left}"), progress.Route);
        }

        if (progress.FileCount is null && progress.BatchDone > 0)
        {
            string soFarSpeed = progress.BatchBytesPerSecond > 0 ? Speed(progress.BatchBytesPerSecond) : string.Empty;
            return WithRoute(Drop($"{head} · file {progress.FileNumber} · {Size(progress.BatchDone)} so far · {soFarSpeed}"), progress.Route);
        }

        string percent = progress.Total > 0
            ? $"{(progress.Done * 100 / progress.Total).ToString(CultureInfo.InvariantCulture)} %"
            : string.Empty;
        string leftOne = progress.BytesPerSecond > 0 && progress.Total > progress.Done
            ? TimeLeft(TimeSpan.FromSeconds((progress.Total - progress.Done) / progress.BytesPerSecond))
            : string.Empty;
        return WithRoute(Drop($"{head} · {percent} · {Speed(progress.BytesPerSecond)} · {leftOne}"), progress.Route);
    }

    private static string WithRoute(string line, string? route) =>
        string.IsNullOrEmpty(route) ? line : $"{line} · {route}";

    /// <summary>The first 20 problems as <c>name: reason</c> lines, escaped, then how many more.</summary>
    public static string ProblemList(IReadOnlyList<CopyProblem> problems)
    {
        string list = string.Join('\n', problems.Take(20).Select(problem => $"{FileWords.Visible(problem.Name)}: {FileWords.Visible(problem.Reason)}"));
        return problems.Count > 20 ? $"{list}\nand {problems.Count - 20} more" : list;
    }

    private static string Drop(string line)
    {
        while (line.EndsWith(" · ", StringComparison.Ordinal))
        {
            line = line[..^3];
        }

        return line.TrimEnd(' ', '·');
    }

    private static string Speed(double bytesPerSecond)
    {
        double megabytes = bytesPerSecond / (1024 * 1024);
        return megabytes >= 1
            ? $"{megabytes.ToString("0.0", CultureInfo.InvariantCulture)} MB/s"
            : $"{(bytesPerSecond / 1024).ToString("0", CultureInfo.InvariantCulture)} KB/s";
    }

    private static string BatchSize(long done, long total)
    {
        // The done part in the total's unit when the total is a gigabyte or more,
        // so "1.2 of 4 GB" reads as one number.
        if (total >= 1024L * 1024 * 1024)
        {
            const double Gibibyte = 1024.0 * 1024 * 1024;
            return $"{Number(done / Gibibyte)} of {Number(total / Gibibyte)} GB";
        }

        return $"{Size(done)} of {Size(total)}";
    }

    private static string Number(double value) =>
        value < 10 ? value.ToString("0.#", CultureInfo.InvariantCulture) : value.ToString("0", CultureInfo.InvariantCulture);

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
