using System.Diagnostics;
using System.IO;

namespace Ssh.App;

/// <summary>Shows a file in Explorer with it selected; the test seam appends instead.</summary>
public static class ExplorerOpener
{
    private static readonly string? Seam =
        Environment.GetEnvironmentVariable("SSH_OPEN_FOLDER") is { Length: > 0 } path ? path : null;

    /// <summary>
    /// Opens Explorer on the file. With SSH_OPEN_FOLDER the path is appended to
    /// that file instead, so a test never starts Explorer on its own folder.
    /// </summary>
    public static void SelectFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (Seam is { Length: > 0 } seam)
        {
            File.AppendAllText(seam, path + "\n");
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                // By full path: a bare name is looked for in the current folder first.
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Explorer not available; the path is in the notice's line.
            }
        });
    }
}
