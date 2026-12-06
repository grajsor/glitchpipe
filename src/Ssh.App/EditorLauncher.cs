using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace Ssh.App;

/// <summary>
/// Starts the editor a server file opens in (PLAN.md 5, 7.1): the program from
/// Settings, else Windows' app for the type, and Notepad when Windows has none.
/// With <c>SSH_OPEN_EDITOR</c> set the call is written to that file instead and
/// nothing starts, so a test sees exactly what the app asked for.
/// </summary>
public static class EditorLauncher
{
    /// <summary>The test seam: <c>&lt;editor or (default)&gt;\t&lt;path&gt;</c> per call, one per line.</summary>
    public const string SeamVariable = "SSH_OPEN_EDITOR";

    /// <summary>Windows' "no association" for a shell execute of a file.</summary>
    private const int NoAssociation = 1155;

    /// <summary>Raised on the UI thread, with the reason, when the editor could not start.</summary>
    public static event Action<string>? Failed;

    public static void Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (Environment.GetEnvironmentVariable(SeamVariable) is { Length: > 0 } seam)
        {
            string editor = AppSettings.Current.Editor.Trim();
            File.AppendAllText(seam, $"{(editor.Length > 0 ? editor : "(default)")}\t{path}\n");
            return;
        }

        _ = Task.Run(() => Start(path));
    }

    /// <summary>Starts it off the UI thread; a failure is reported back on the UI thread.</summary>
    private static void Start(string path)
    {
        string editor = AppSettings.Current.Editor.Trim();
        string? failure = null;
        try
        {
            if (editor.Length > 0)
            {
                _ = Process.Start(new ProcessStartInfo(editor, $"\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                try
                {
                    _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == NoAssociation)
                {
                    // Windows says it has no app for the type: Notepad opens anything.
                    _ = Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            failure = ex.Message;
        }

        if (failure is not null && Application.Current is { } app)
        {
            app.Dispatcher.BeginInvoke(() => Failed?.Invoke(failure));
        }
    }
}
