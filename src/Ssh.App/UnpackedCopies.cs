using System.IO;

namespace Ssh.App;

/// <summary>
/// The single-file exe unpacks itself (about 170 MB) to
/// <c>%TEMP%\.net\Ssh.App\&lt;hash&gt;</c> on a build's first start, and nothing
/// in .NET ever deletes it (TOOLING.md "Publish"). Each start marks its own copy
/// as used and deletes the others that no one has started for a day. A deleted
/// build still works: it unpacks itself again.
/// </summary>
public static class UnpackedCopies
{
    private const string Doomed = ".old";
    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    /// <summary>Deletes the old copies beside <paramref name="ownDirectory"/>; returns how many.</summary>
    public static int Clean(string ownDirectory, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(ownDirectory);
        var own = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownDirectory)));

        // Only the unpacked layout: a plain build folder's neighbours are not ours.
        if (own.Parent is not { } copies ||
            !string.Equals(copies.Parent?.Name, ".net", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        int deleted = 0;
        try
        {
            own.LastWriteTimeUtc = nowUtc;
            foreach (DirectoryInfo copy in copies.GetDirectories())
            {
                if (!string.Equals(copy.Name, own.Name, StringComparison.OrdinalIgnoreCase) &&
                    nowUtc - copy.LastWriteTimeUtc > Keep &&
                    TryDelete(copy))
                {
                    deleted++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start tries again.
        }

        return deleted;
    }

    private static bool TryDelete(DirectoryInfo copy)
    {
        try
        {
            if (InUse(copy))
            {
                return false;
            }

            // Renamed first, so a build starting right now finds no copy and
            // unpacks a whole one, never half of this one.
            if (!copy.Name.EndsWith(Doomed, StringComparison.Ordinal))
            {
                copy.MoveTo(copy.FullName + Doomed);
            }

            copy.Delete(recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A running app has its libraries loaded, and Windows refuses to open those for writing.</summary>
    private static bool InUse(DirectoryInfo copy)
    {
        foreach (FileInfo library in copy.EnumerateFiles("*.dll", SearchOption.AllDirectories))
        {
            try
            {
                using FileStream _ = library.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }
}
