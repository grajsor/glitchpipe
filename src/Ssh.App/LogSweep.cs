using System.IO;
using System.Text;

namespace Ssh.App;

/// <summary>
/// Removes old logs (PLAN.md 5): only files this app wrote, only on a local fixed disk, and only to the Recycle Bin, so
/// a wrong number of days is not final.
/// </summary>
public static class LogSweep
{
    /// <summary>A local shell's header holds a command line of 1,024 characters and its folder.</summary>
    private const int HeaderBytes = 8 * 1024;

    /// <summary>The app's own log header: <c>== user@host:port · started … ==</c>.</summary>
    public static bool IsHeader(string firstLine) =>
        firstLine.StartsWith("== ", StringComparison.Ordinal) &&
        firstLine.EndsWith(" ==", StringComparison.Ordinal) &&
        firstLine.Contains(" · started ", StringComparison.Ordinal);

    /// <summary>Judged from the path alone, so a UNC path never touches the network.</summary>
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

    /// <summary>The app's own <c>.log</c> files older than <paramref name="days"/>, in the folder itself and no subfolder.</summary>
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
                    // A file that cannot be read now stays until a later start.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return [];
        }

        return old;
    }

    /// <summary>Runs off the caller's thread and never throws.</summary>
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
                // The log is still open or the bin refused it, so it stays.
            }
        }
    });
}
