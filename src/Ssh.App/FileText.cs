using System.Globalization;

namespace Ssh.App;

/// <summary>The file panes' words: a size and the time a copy has left (PLAN.md 7.1).</summary>
public static class FileText
{
    /// <summary>A path longer than <paramref name="most"/> with its start, its end and … between: the end says which folder it is.</summary>
    public static string Shortened(string path, int most)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length <= most)
        {
            return path;
        }

        int start = most / 3;
        int end = path.Length - (most - start - 1);

        // Never half of a character that takes two.
        start -= char.IsLowSurrogate(path[start]) ? 1 : 0;
        end += char.IsLowSurrogate(path[end]) ? 1 : 0;
        return $"{path[..start]}…{path[end..]}";
    }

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

    /// <summary>
    /// A file's changed time as the panes show it: <c>09:05</c> today, <c>3 dec</c> within about six months and else
    /// <c>2025</c>. The same for a time to come, as a server's clock can be ahead; no day and month stands for two days.
    /// </summary>
    public static string Changed(DateTime changed, DateTime now)
    {
        if (changed.Date == now.Date)
        {
            return changed.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        return Math.Abs((changed.Date - now.Date).Days) <= 182
            ? changed.ToString("d MMM", CultureInfo.InvariantCulture).ToLowerInvariant()
            : changed.ToString("yyyy", CultureInfo.InvariantCulture);
    }

    private static bool HasControl(string text) => text.Any(char.IsControl);

    // The copy row's parts in reading order, the folder of the left text last.
    private const int WentOn = 0;
    private const int Percentage = 1;
    private const int File = 2;
    private const int Sizes = 3;
    private const int Rate = 4;
    private const int Left = 5;
    private const int Route = 6;
    private const int Folder = 7;

    /// <summary>Of the rest of a copy that a lost connection cut, begun by itself: why its count is smaller than the user's.</summary>
    internal const string WentOnWords = "went on after a lost connection";

    /// <summary>What a row too narrow for everything gives up, in this order; the name and the percentage stay (PLAN.md 7.1).</summary>
    private static readonly int[] DropOrder = [WentOn, Rate, Route, Sizes, File, Folder, Left];

    /// <summary>The copy row's two texts, with the parts dropped (PLAN.md 7.1) until fits(left, right) says yes.</summary>
    public static (string Left, string Right) CopyRow(CopyProgress progress, Func<string, string, bool> fits)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(fits);
        string name = FileWords.Visible(progress.Name);
        string?[] parts = CopyParts(progress);
        (string Left, string Right) row = Join();
        foreach (int part in DropOrder)
        {
            if (parts[part] is null)
            {
                continue;
            }

            if (fits(row.Left, row.Right))
            {
                break;
            }

            parts[part] = null;
            row = Join();
        }

        return row;

        (string Left, string Right) Join() =>
            (parts[Folder] is { } folder ? $"{name} → {folder}" : name,
            string.Join(" · ", parts[..Folder].Where(part => part is not null)));
    }

    /// <summary>The share done, 0 to 1; null while the total is not known (a folder still being listed) or is 0.</summary>
    public static double? CopyShare(CopyProgress progress) =>
        CopyAmount(progress) is { } amount ? (double)amount.Done / amount.Total : null;

    /// <summary>The share as the row and the tab's badge say it: whole, rounded down, so 100 is said only when all is copied.</summary>
    public static int? CopyPercent(CopyProgress progress) =>
        CopyAmount(progress) is { } amount ? (int)(amount.Done * 100 / amount.Total) : null;

    /// <summary>
    /// What is copied and the whole, for the share: a lone file's own bytes, a
    /// batch's of files. Null when there is no total to measure by. The total is
    /// never below what is copied (a file grew, or the count was too small).
    /// </summary>
    private static (long Done, long Total)? CopyAmount(CopyProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (progress.Work == FileWork.Delete || StillCounting(progress))
        {
            return null;
        }

        (long done, long total) = progress.FileCount is > 1
            ? (progress.BatchDone, progress.BatchTotal ?? 0)
            : (progress.Done, progress.Total);
        return total > 0 ? (Math.Max(0, done), Math.Max(done, total)) : null;
    }

    /// <summary>
    /// A folder's tree is still being listed. Every report of the queue counts its
    /// file's bytes in the batch's too, so one with neither says nothing of a lone file.
    /// </summary>
    private static bool StillCounting(CopyProgress progress) =>
        progress.FileCount is null && (progress.BatchDone > 0 || progress.Done == 0);

    private static string?[] CopyParts(CopyProgress progress)
    {
        var parts = new string?[Folder + 1];
        parts[Folder] = progress.ToFolder.Length > 0 ? FileWords.Visible(progress.ToFolder) : null;
        if (progress.Waits is { } waits)
        {
            // Nothing is on its way: this is all there is to say, and it stays in a narrow row as the percentage does.
            parts[Percentage] = waits;
            return parts;
        }

        parts[WentOn] = progress.WentOn ? WentOnWords : null;
        parts[Route] = string.IsNullOrEmpty(progress.Route) ? null : progress.Route;

        bool counting = StillCounting(progress);
        bool batch = progress.FileCount is > 1;
        double speed = batch || counting ? progress.BatchBytesPerSecond : progress.BytesPerSecond;
        parts[Rate] = Speed(speed);
        if (counting)
        {
            parts[File] = $"file {progress.FileNumber}";
            parts[Sizes] = $"{Size(progress.BatchDone)} so far";
            return parts;
        }

        if (batch)
        {
            int count = progress.FileCount!.Value;
            parts[File] = $"file {Math.Min(progress.FileNumber, count)} of {count}";
        }

        if (CopyAmount(progress) is not { } amount)
        {
            // Empty files: there is no size to say.
            return parts;
        }

        parts[Percentage] = $"{CopyPercent(progress)!.Value.ToString(CultureInfo.InvariantCulture)} %";
        parts[Sizes] = BatchSize(amount.Done, amount.Total);
        if (speed > 0 && amount.Total > amount.Done)
        {
            // Capped: a crawl over terabytes is more seconds than a TimeSpan holds.
            parts[Left] = TimeLeft(TimeSpan.FromSeconds(Math.Min((amount.Total - amount.Done) / speed, 1e9)));
        }

        return parts;
    }

    /// <summary>The first problems, 20 unless told otherwise, as <c>name: reason</c> lines, escaped, then how many more.</summary>
    public static string ProblemList(IReadOnlyList<CopyProblem> problems, int most = 20)
    {
        string list = string.Join('\n', problems.Take(most).Select(problem => $"{FileWords.Visible(problem.Name)}: {FileWords.Visible(problem.Reason)}"));
        return problems.Count > most ? $"{list}\nand {problems.Count - most} more" : list;
    }

    /// <summary>Null for a speed that would read as 0: nothing moved yet, and that is no speed to say.</summary>
    private static string? Speed(double bytesPerSecond)
    {
        double megabytes = bytesPerSecond / (1024 * 1024);
        if (megabytes >= 1)
        {
            return $"{megabytes.ToString("0.0", CultureInfo.InvariantCulture)} MB/s";
        }

        string kilobytes = (bytesPerSecond / 1024).ToString("0", CultureInfo.InvariantCulture);
        return kilobytes == "0" ? null : $"{kilobytes} KB/s";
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
