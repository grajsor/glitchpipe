using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ssh.App;

/// <summary>
/// Writes a small settings or sessions file in one step: a unique temp name in
/// the target folder, a flush to disk, then an atomic replace. A named mutex
/// per path serializes two app instances; the temp is removed on failure so a
/// failed save leaves the old file intact.
/// </summary>
public static class SafeFile
{
    /// <summary>Writes <paramref name="text"/> over <paramref name="path"/> atomically.</summary>
    public static void WriteAllText(string path, string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(text);

        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);

        using (Lock(fullPath))
        {
            string temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(text);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temp, fullPath, overwrite: true);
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

    /// <summary>How long a save waits for another window's save of the same file.</summary>
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Serializes a check-then-write for one path across threads and app
    /// instances. The mutex is per Windows session, as every writer is. A save
    /// never waits forever: past <paramref name="timeout"/> (5 s by default) it
    /// gives up with an <see cref="IOException"/> the callers show as one line.
    /// A lock whose owner ended without releasing it is taken over.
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
                // The previous owner ended (a crashed window) without releasing
                // it; Windows hands it to this waiter, which now owns it.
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
        string full = Path.GetFullPath(path).ToLowerInvariant();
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
