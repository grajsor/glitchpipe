using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ssh.App;

/// <summary>
/// Writes a small settings file in one step: temp file, flush to disk, atomic replace. A mutex per path makes app
/// instances take turns. A failed save leaves the old file.
/// </summary>
public static class SafeFile
{
    public static void WriteAllText(string path, string text, Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(text);

        string fullPath = BehindLink(new FileInfo(path));
        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);

        using (Lock(fullPath))
        {
            string temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(text);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                Replace(temp, fullPath);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }
    }

    /// <summary>A link's target, so a save goes there and the link stays.</summary>
    internal static string BehindLink(FileInfo file) =>
        file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.ResolveLinkTarget(returnFinalTarget: true) is { } target
            ? target.FullName
            : file.FullName;

    /// <summary>How long a replace waits for another program to release the file.</summary>
    internal static readonly TimeSpan HeldFileWait = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Windows refuses while another program (virus scanner, backup, slow reader) has the target open without sharing
    /// delete. That passes, so it retries for a second. A read-only target fails at once.
    /// </summary>
    private static void Replace(string temp, string fullPath)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(temp, fullPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (watch.Elapsed >= HeldFileWait || IsReadOnly(fullPath))
                {
                    throw;
                }

                Thread.Sleep(50);
            }
        }
    }

    internal static bool IsReadOnly(string path)
    {
        try
        {
            return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Guards a check-then-write across threads and app instances in one Windows session. A second session (remote
    /// login) is not held back: files stay whole, but one of two changes can be lost. Throws <see cref="IOException"/>,
    /// shown as one line, after <paramref name="timeout"/> (default 5 s). A lock left by a dead owner is taken over.
    /// </summary>
    public static IDisposable Lock(string path, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string mutexName = MutexName(path);
        var mutex = new Mutex(initiallyOwned: false, mutexName);
        try
        {
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(timeout ?? DefaultLockTimeout);
            }
            catch (AbandonedMutexException)
            {
                // The owner died; the mutex is ours now.
                acquired = true;
            }

            if (!acquired)
            {
                throw new IOException($"another window is saving {Path.GetFileName(path)} · try again");
            }

            return new Releaser(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private static string MutexName(string path)
    {
        string full = AppFolders.AsBefore(Path.GetFullPath(path)).ToLowerInvariant(); // an older version takes the same lock
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(full));
        return $@"Local\fkshh-{Convert.ToHexString(hash.AsSpan(0, 8))}";
    }

    private sealed class Releaser(Mutex mutex) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
