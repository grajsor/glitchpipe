using System.IO;
using System.Net.Sockets;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Where a typed destination puts one item, or several items.</summary>
public sealed record CopyTargetResult(string Folder, string? ToName, string? Problem);

/// <summary>
/// What a path typed in the copy dialog means on the target pane's side; no
/// file is touched here (PLAN.md 7.1).
/// </summary>
public static class CopyTarget
{
    public static async Task<CopyTargetResult> ReadAsync(IFileSide side, string typed, string current, string? itemName)
    {
        ArgumentNullException.ThrowIfNull(side);
        ArgumentNullException.ThrowIfNull(typed);
        ArgumentNullException.ThrowIfNull(current);
        bool local = side is LocalFiles;
        try
        {
            // An item's own name may end with a space: only what follows it is trimmed.
            string text = typed.TrimStart();
            if (itemName is null || !text.EndsWith(itemName, StringComparison.Ordinal))
            {
                text = text.TrimEnd();
            }

            if (text.Length == 0)
            {
                return new(current, null, "type where to");
            }

            if (local && LocalFiles.IsDrive(text))
            {
                text += "\\";
            }
            else if (local && Path.IsPathRooted(text) && !Path.IsPathFullyQualified(text))
            {
                // D:sub depends on the app's own working folder, and \sub does not say which drive it writes to.
                return new(current, null, LocalFiles.NotWhole);
            }

            string folderText = text;
            string? name = null;
            if (itemName is not null && !EndsWithSeparator(text, local))
            {
                int slash = text.LastIndexOfAny(local ? ['\\', '/'] : ['/']);
                string last = slash < 0 ? text : text[(slash + 1)..];
                if (last is not ("." or ".." or "~"))
                {
                    if (!string.Equals(last, itemName, StringComparison.OrdinalIgnoreCase) &&
                        await ExistingFolderAsync(side, text, current).ConfigureAwait(false) is { } wholeFolder)
                    {
                        return new(wholeFolder, null, null);
                    }

                    name = last;
                    folderText = slash < 0 ? current : text[..(slash + 1)];
                }
            }

            string folder;
            try
            {
                folder = await side.ResolveAsync(folderText, current).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException)
            {
                string missing = CleanFolder(folderText, local);
                return new(missing, null, $"{missing}: there is no such folder");
            }

            folder = CleanFolder(folder, local);
            if (!await IsFolderAsync(side, folder).ConfigureAwait(false))
            {
                return new(folder, null, $"{folder}: there is no such folder");
            }

            if (local && name is not null && FileNames.WindowsProblem(name) is { } reason)
            {
                return new(folder, null, $"{name}: {reason}");
            }

            return new(folder, name is not null && !string.Equals(name, itemName, StringComparison.Ordinal) ? name : null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or SocketException or TimeoutException)
        {
            return new(string.Empty, null, OneLine(ex.Message));
        }
    }

    private static async Task<string?> ExistingFolderAsync(IFileSide side, string text, string current)
    {
        try
        {
            string resolved = await side.ResolveAsync(text, current).ConfigureAwait(false);
            return await IsFolderAsync(side, resolved).ConfigureAwait(false) ? resolved : null;
        }
        catch (Exception ex) when (ex is SftpPathNotFoundException || (ex is IOException && side is LocalFiles))
        {
            // Not there, or a name Windows cannot hold: as a new name it is refused with its reason.
            return null;
        }
    }

    private static async Task<bool> IsFolderAsync(IFileSide side, string path)
    {
        if (side is LocalFiles)
        {
            // Not on the caller's thread, which may be the window's: a network drive that is gone takes many seconds.
            return await Task.Run(() => Directory.Exists(path)).ConfigureAwait(false);
        }

        return side is RemoteFiles remote && await remote.IsFolderAsync(path).ConfigureAwait(false);
    }

    private static bool EndsWithSeparator(string text, bool local) =>
        text.Length > 0 && (text[^1] == '/' || local && text[^1] == '\\');

    private static string CleanFolder(string folder, bool local)
    {
        if (local)
        {
            return Path.TrimEndingDirectorySeparator(folder);
        }

        return folder.Length > 1 ? folder.TrimEnd('/') : folder;
    }

    private static string OneLine(string message)
    {
        string line = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length == 0 ? "it did not work" : line;
    }
}
