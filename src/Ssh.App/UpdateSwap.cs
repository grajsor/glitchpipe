using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Ssh.App;

/// <summary>Replaces the running exe with a verified download and restarts (PLAN.md Updates).</summary>
public static class UpdateSwap
{
    /// <summary>
    /// Moves <paramref name="currentExe"/> to <c>&lt;exe&gt;.old</c> (replacing
    /// an older one), copies <paramref name="newExe"/> to its name and starts it
    /// with <c>--after-update</c>. A failed step puts the old exe back.
    /// </summary>
    public static void Apply(string currentExe, string newExe)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentExe);
        ArgumentException.ThrowIfNullOrWhiteSpace(newExe);
        string oldExe = currentExe + ".old";
        bool movedOld = false;
        bool copiedNew = false;
        try
        {
            if (File.Exists(oldExe))
            {
                File.Delete(oldExe);
            }

            File.Move(currentExe, oldExe);
            movedOld = true;
            File.Copy(newExe, currentExe, overwrite: false);
            copiedNew = true;
            var start = new ProcessStartInfo(currentExe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(currentExe) ?? Environment.CurrentDirectory,
            };
            start.ArgumentList.Add("--after-update");
            using Process? started = Process.Start(start);
            if (started is null)
            {
                throw new InvalidOperationException("the new instance did not start");
            }
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or Win32Exception
            or NotSupportedException)
        {
            if (copiedNew)
            {
                TryDelete(currentExe);
            }

            if (movedOld)
            {
                try
                {
                    File.Move(oldExe, currentExe, overwrite: true);
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    // The old exe stays at .old; the original failure is reported.
                }
            }

            throw;
        }
    }

    /// <summary>Deletes <c>&lt;exe&gt;.old</c>, retrying for up to 5 s while the old process ends.</summary>
    public static void DeleteOld(string exePath)
    {
        if (string.IsNullOrEmpty(exePath))
        {
            return;
        }

        string oldExe = exePath + ".old";
        for (int attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                if (!File.Exists(oldExe))
                {
                    return;
                }

                File.Delete(oldExe);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The rollback keeps going; the original failure is reported.
        }
    }
}
