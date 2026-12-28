using System.IO;

namespace Ssh.App;

/// <summary>
/// The single-file exe unpacks itself (about 170 MB) to <c>%TEMP%\.net\GlitchPipe\&lt;hash&gt;</c> at a build's first
/// start, and .NET never deletes it (TOOLING.md "Publish"). Each start marks its own copy as used and deletes those
/// beside it that nobody has started for a day. A deleted build just unpacks itself again.
/// </summary>
public static class UnpackedCopies
{
    private const string Doomed = ".old";
    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    /// <summary>
    /// Deletes the old copies beside <paramref name="ownDirectory"/> and those under the exe's other names, and returns how many.
    /// </summary>
    public static int Clean(string ownDirectory, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(ownDirectory);
        var own = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownDirectory)));

        // Only for the unpacked layout: the neighbours of a plain build folder are not ours.
        if (own.Parent is not { } copies ||
            !string.Equals(copies.Parent?.Name, ".net", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        int deleted = 0;
        try
        {
            own.LastWriteTimeUtc = nowUtc;
            foreach (DirectoryInfo folder in copies.Parent!.GetDirectories())
            {
                if (string.Equals(folder.Name, copies.Name, StringComparison.OrdinalIgnoreCase) || IsOtherName(folder.Name))
                {
                    deleted += CleanFolder(folder, own, nowUtc);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retried at next start.
        }

        return deleted;
    }

    /// <summary>The exe was Ssh.App.exe before, and a release is downloaded with its tag in the name.</summary>
    private static bool IsOtherName(string folder) => folder.Split('-') switch
    {
        ["Ssh.App"] => true,
        ["GlitchPipe" or "Ssh.App", var tag] => UpdateCheck.TryParseTag(tag, out _, out _),
        _ => false,
    };

    private static int CleanFolder(DirectoryInfo folder, DirectoryInfo own, DateTime nowUtc)
    {
        int deleted = 0;
        try
        {
            foreach (DirectoryInfo copy in folder.GetDirectories())
            {
                if (!string.Equals(copy.FullName, own.FullName, StringComparison.OrdinalIgnoreCase) &&
                    nowUtc - copy.LastWriteTimeUtc > Keep &&
                    TryDelete(copy))
                {
                    deleted++;
                }
            }

            if (folder.GetFileSystemInfos().Length == 0)
            {
                folder.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retried at next start; the other folders are still cleaned.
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

            // Renamed first, so a build starting now finds no copy and unpacks a whole one, never half of this one.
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
