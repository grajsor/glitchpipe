using System.IO;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>What the pane's menu says of a drive: its name, and its free space or why there is none.</summary>
internal sealed record DriveNote(string Name, string Room);

/// <summary>
/// This PC's drives for the pane's menu (PLAN.md 7.1). Used from the UI thread
/// only; the drives themselves are asked off it.
/// </summary>
internal static class LocalDrives
{
    private const int ErrorConnectionUnavailable = 1201;

    private static readonly Dictionary<string, DriveNote> LastAnswers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Task<DriveNote>> Questions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The drives' tops, <c>C:\</c>; no drive is touched.</summary>
    public static IReadOnlyList<string> Roots() => [.. DriveInfo.GetDrives().Select(drive => drive.Name)];

    /// <summary>The drive's last answer, or null when it has not answered yet.</summary>
    public static DriveNote? Known(string root) => LastAnswers.GetValueOrDefault(root);

    /// <summary>
    /// Asks the drive. One that has not answered yet is not asked again: a network
    /// drive that is gone holds one thread, however often the menu opens.
    /// </summary>
    public static Task<DriveNote> AskAsync(string root)
    {
        if (!Questions.TryGetValue(root, out Task<DriveNote>? question) || question.IsCompleted)
        {
            question = AskAndKeepAsync(root);
            Questions[root] = question;
        }

        return question;
    }

    private static async Task<DriveNote> AskAndKeepAsync(string root)
    {
        // A thread of its own: a drive that is gone takes many seconds, and the pool's are for the copies.
        DriveNote note = await Task.Factory
            .StartNew(() => Ask(root), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .ConfigureAwait(true);
        LastAnswers[root] = note;
        return note;
    }

    private static DriveNote Ask(string root)
    {
        var drive = new DriveInfo(root);
        DriveType type = drive.DriveType;
        string name = type == DriveType.Network ? Share(root) : string.Empty;
        string? room = null;
        try
        {
            if (drive.IsReady)
            {
                if (name.Length == 0)
                {
                    name = drive.VolumeLabel;
                }

                // A disc has no free space to say.
                room = type == DriveType.CDRom ? string.Empty : $"{FileText.Size(drive.AvailableFreeSpace)} free";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It went away between the questions: not ready.
        }

        room ??= type switch
        {
            DriveType.Network => "not connected",
            DriveType.CDRom => "empty",
            _ => "not ready",
        };
        return new DriveNote(FileWords.Visible(name), room);
    }

    /// <summary>A network drive's share, <c>\\nas\media</c>, as Windows remembers it; the network is not asked.</summary>
    private static string Share(string root)
    {
        char[] share = new char[1024];
        int length = share.Length;
        int result = WNetGetConnection(root.TrimEnd('\\'), share, ref length);
        return result is 0 or ErrorConnectionUnavailable
            ? new string(share, 0, Math.Max(0, Array.IndexOf(share, '\0')))
            : string.Empty;
    }

    [DllImport("mpr.dll", EntryPoint = "WNetGetConnectionW", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, [Out] char[] remoteName, ref int length);
}
