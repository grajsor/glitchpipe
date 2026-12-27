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

    /// <summary>The file a symbolic link stands for, so that a save goes there and the link stays; any other file is itself.</summary>
    internal static string BehindLink(FileInfo file) =>
        file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.ResolveLinkTarget(returnFinalTarget: true) is { } target
            ? target.FullName
            : file.FullName;

    /// <summary>How long a replace waits for another program to let go of the file.</summary>
    internal static readonly TimeSpan HeldFileWait = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Reads a file that is written again with what it held: one that another program has open for a moment is waited
    /// for, as the replace does, or it would count as empty and be written over.
    /// </summary>
    internal static string ReadAllText(string path)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException && watch.Elapsed < HeldFileWait)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// The atomic replace. Windows refuses it while any other program has the
    /// target open without sharing delete (a virus scanner, a sync or backup
    /// tool, a reader that is slow to close): that passes in moments, so the
    /// replace is tried again for up to a second. A read-only target will not
    /// pass and fails at once.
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

    /// <summary>How long a save waits for another window's save of the same file.</summary>
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Serializes a check-then-write for one path across threads and app
    /// instances in one Windows session. The same user's app in a second session (a remote
    /// login) is not held back: each file still stays whole, but of two changes at once one can be lost. A save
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
