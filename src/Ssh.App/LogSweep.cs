using System.IO;
using System.Text;

namespace Ssh.App;

/// <summary>
/// Removing old logs (PLAN.md 5): only files this app wrote, only on a local
/// fixed disk, and only through the Recycle Bin, so a wrong number of days is
/// not final.
/// </summary>
public static class LogSweep
{
    /// <summary>How much of a log's start is read for its header: a local shell's carries a 1,024-character command line and its folder.</summary>
    private const int HeaderBytes = 8 * 1024;

    /// <summary>The app's own log header: <c>== user@host:port · started … ==</c>.</summary>
    public static bool IsHeader(string firstLine) =>
        firstLine.StartsWith("== ", StringComparison.Ordinal) &&
        firstLine.EndsWith(" ==", StringComparison.Ordinal) &&
        firstLine.Contains(" · started ", StringComparison.Ordinal);

    /// <summary>
    /// True only for a folder on a local fixed disk, decided from the path
    /// alone; a UNC path is false without touching the network.
    /// </summary>
    public static bool CanRecycle(string folder)
    {
        if (folder.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } found ? found : string.Empty;
            return root.Length > 0 && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The app's own <c>.log</c> files in the folder top level older than <paramref name="days"/>; never a subfolder.</summary>
    public static IReadOnlyList<string> Old(string folder, int days, DateTime nowUtc)
    {
        if (days <= 0 || !CanRecycle(folder) || !Directory.Exists(folder))
        {
            return [];
        }

        List<string> old = [];
        DateTime cutoff = nowUtc.AddDays(-days);
        try
        {
            foreach (string path in Directory.EnumerateFiles(folder, "*.log", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) >= cutoff)
                    {
                        continue;
                    }

                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    byte[] buffer = new byte[HeaderBytes];
                    int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                    string firstLine = Encoding.UTF8.GetString(buffer, 0, read).Split('\n')[0].TrimEnd('\r');
                    if (IsHeader(firstLine))
                    {
                        old.Add(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file that cannot be read now stays; the next start tries again.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return [];
        }

        return old;
    }

    /// <summary>Moves the old logs to the Recycle Bin off the caller's thread; never throws.</summary>
    public static Task SweepAsync(string folder, int days) => Task.Run(async () =>
    {
        foreach (string path in Old(folder, days, DateTime.UtcNow))
        {
            try
            {
                await RecycleBin.SendAsync(path, IntPtr.Zero).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // A log still open, or a bin that refused it: it stays.
            }
        }
    });
}
