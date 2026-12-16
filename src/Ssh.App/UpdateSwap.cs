using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace Ssh.App;

/// <summary>Replaces the running exe with a verified download and restarts (PLAN.md Updates).</summary>
public static class UpdateSwap
{
    /// <summary>
    /// Installs <paramref name="newExe"/> with <see cref="Install"/>, then starts
    /// it with <c>--after-update</c>. A failed start puts the old exe back.
    /// </summary>
    public static void Apply(string currentExe, string newExe, string signatureBase64, string publicKeyBase64)
    {
        Install(currentExe, newExe, signatureBase64, publicKeyBase64);
        try
        {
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
            TryDelete(currentExe);
            PutBack(currentExe + ".old", currentExe);
            throw;
        }
    }

    /// <summary>
    /// Copies <paramref name="newExe"/> to <c>&lt;exe&gt;.new</c>, hashing exactly
    /// the bytes it writes, and verifies that hash against the signature; only
    /// then moves <paramref name="currentExe"/> to <c>&lt;exe&gt;.old</c> (replacing
    /// an older one) and <c>&lt;exe&gt;.new</c> to its name. Until those renames
    /// <paramref name="currentExe"/> is untouched; any failure deletes <c>.new</c>.
    /// </summary>
    internal static void Install(string currentExe, string newExe, string signatureBase64, string publicKeyBase64)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentExe);
        ArgumentException.ThrowIfNullOrWhiteSpace(newExe);
        string oldExe = currentExe + ".old";
        string copy = currentExe + ".new";
        try
        {
            byte[] hash;
            using (FileStream source = new(newExe, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream target = new(copy, FileMode.Create, FileAccess.Write, FileShare.None))
            using (IncrementalHash sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = source.Read(buffer)) > 0)
                {
                    sha256.AppendData(buffer, 0, read);
                    target.Write(buffer, 0, read);
                }

                target.Flush(flushToDisk: true);
                hash = sha256.GetHashAndReset();
            }

            // .new is never reopened by path: the bytes renamed into place are the ones hashed here.
            if (!UpdateSignature.VerifyHash(hash, signatureBase64, publicKeyBase64))
            {
                throw new IOException("the update's signature does not verify");
            }

            if (File.Exists(oldExe))
            {
                File.Delete(oldExe);
            }

            File.Move(currentExe, oldExe);
            try
            {
                File.Move(copy, currentExe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PutBack(oldExe, currentExe);
                throw;
            }
        }
        catch
        {
            TryDelete(copy);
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

    private static void PutBack(string oldExe, string currentExe)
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
