using System.IO;

namespace Ssh.App;

/// <summary>
/// The one writer of the <c>SSH_KEY_TRACE</c> file: the UI thread's key, focus
/// and stall lines and the <c>ui-load</c> timer's line all go through it, so one
/// thread's write cannot make another thread's line vanish with a sharing
/// violation (found in the ui-load vet). A trace that cannot be written is dropped, as every
/// writer did on its own before.
/// </summary>
public static class KeyTraceFile
{
    /// <summary>
    /// One lock for the process: the UI thread's writers and the timer's, so an
    /// append on one thread waits for the other instead of dropping a line on a
    /// sharing violation.
    /// </summary>
    private static readonly object WriteLock = new();

    /// <summary>Appends one line; an unwritable trace drops it and the app goes on.</summary>
    public static void Append(string path, string line)
    {
        // A caller's bug fails loudly here, outside the lock, not as an
        // ArgumentNullException thrown by File.AppendAllText inside it.
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(line);

        lock (WriteLock)
        {
            try
            {
                File.AppendAllText(path, line + "\n");
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
