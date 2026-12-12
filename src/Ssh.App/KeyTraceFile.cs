using System.IO;
using System.Text;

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

    /// <summary>
    /// One open writer per trace file, kept for the process. Opening, writing
    /// and closing the file for every line cost about 10 % of the UI thread's
    /// busy time in the acceptance tests (run 451, 2026-12-10).
    /// </summary>
    private static readonly Dictionary<string, StreamWriter> Writers = new(StringComparer.Ordinal);

    static KeyTraceFile()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (WriteLock)
            {
                foreach (StreamWriter writer in Writers.Values)
                {
                    writer.Dispose();
                }

                Writers.Clear();
            }
        };
    }

    /// <summary>Appends one line; an unwritable trace drops it and the app goes on.</summary>
    public static void Append(string path, string line)
    {
        // A caller's bug fails loudly here, outside the lock, not as an
        // ArgumentNullException thrown by the writer inside it.
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(line);

        lock (WriteLock)
        {
            try
            {
                Writers.TryGetValue(path, out StreamWriter? writer);

                // A file deleted between appends stays gone, and a write through
                // the cached handle would be lost silently (measured: the write
                // succeeds and the path is still missing), so open it again.
                if (writer is not null && !File.Exists(path))
                {
                    Drop(path);
                    writer = null;
                }

                writer ??= Add(path);
                writer.WriteLine(line);
            }
            catch (IOException)
            {
                Drop(path);
            }
            catch (UnauthorizedAccessException)
            {
                Drop(path);
            }
        }
    }

    private static StreamWriter Add(string path)
    {
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,

            // The trace's format stays one line per record, LF only, as every
            // writer before this one wrote it.
            NewLine = "\n",
        };

        Writers[path] = writer;
        return writer;
    }

    /// <summary>
    /// Forgets a writer whose open or write failed, so the next append opens the
    /// file again (an unwritable trace drops its line and the app goes on).
    /// </summary>
    /// <summary>Closes and forgets a trace's writer (a test's cleanup; the cache never evicts).</summary>
    internal static void Close(string path)
    {
        lock (WriteLock)
        {
            Drop(path);
        }
    }

    private static void Drop(string path)
    {
        if (Writers.Remove(path, out StreamWriter? writer))
        {
            writer.Dispose();
        }
    }
}
