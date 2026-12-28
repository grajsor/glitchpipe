using System.Diagnostics;
using System.IO;

namespace Ssh.App;

public static class ExplorerOpener
{
    private static readonly string? Seam =
        Environment.GetEnvironmentVariable("SSH_OPEN_FOLDER") is { Length: > 0 } path ? path : null;

    /// <summary>With SSH_OPEN_FOLDER set, the path is appended to the file it names, so a test never starts Explorer.</summary>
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
                // A full path, because a bare name is looked for in the current folder first.
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Explorer is not available; the notice line already shows the path.
            }
        });
    }
}
