using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace Ssh.App;

/// <summary>Replaces the running exe with a verified download and restarts (PLAN.md Updates).</summary>
public static class UpdateSwap
{
    /// <summary>How long a step is tried while another program, such as a virus scanner, holds one of the files.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>The first start unpacks about 180 MB; a new copy that has said nothing by then is ended.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(3);

    /// <summary>The exe whose old copy could not be put back; the next install begins with it.</summary>
    private static string? _notPutBack;

    /// <summary>Held until this copy ends: the old one may look for it only after it was set.</summary>
    private static EventWaitHandle? _running;

    /// <summary>
    /// Installs <paramref name="newExe"/> with <see cref="Install"/>, starts
    /// it with <c>--after-update</c> and returns once it says that it runs
    /// (<see cref="SayRunning"/>). When it does not start, ends before that or
    /// stays silent, the old exe is put back.
    /// </summary>
    public static void Apply(string tag, string currentExe, string newExe, string signatureBase64, IReadOnlyList<string> publicKeys)
    {
        Install(currentExe, newExe, signatureBase64, publicKeys);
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

            WaitUntilRunning(started, tag);
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or Win32Exception
            or NotSupportedException)
        {
            throw new IOException($"{ex.Message} · {AfterPutBack(currentExe)}", ex);
        }
    }

    /// <summary>The new copy, as it waits for the old one to go: it runs, so the old one may close.</summary>
    public static void SayRunning()
    {
        try
        {
            _running = new EventWaitHandle(false, EventResetMode.ManualReset, RunningName(Environment.ProcessId));
            _ = _running.Set();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // The old copy then takes this one's window as the sign.
        }
    }

    private static string RunningName(int processId) => $@"Local\shh-updated-{processId}";

    private static void WaitUntilRunning(Process started, string tag)
    {
        using var running = new EventWaitHandle(false, EventResetMode.ManualReset, RunningName(started.Id));
        var clock = Stopwatch.StartNew();
        while (!running.WaitOne(50))
        {
            if (started.HasExited)
            {
                if (running.WaitOne(0))
                {
                    return;
                }

                int code = started.ExitCode;
                throw new InvalidOperationException($"{tag} ended as it started (code {(code < 0 ? $"0x{code:X8}" : code)})");
            }

            if (clock.Elapsed > StartLimit)
            {
                started.Refresh();
                if (started.MainWindowHandle != IntPtr.Zero)
                {
                    return;
                }

                started.Kill();
                _ = started.WaitForExit(5000);
                throw new InvalidOperationException($"{tag} did not come up in {StartLimit.TotalMinutes:0} minutes");
            }
        }
    }

    /// <summary>
    /// Copies <paramref name="newExe"/> to <c>&lt;exe&gt;.new</c>, hashing exactly
    /// the bytes it writes, and verifies that hash against the signature; only
    /// then moves <paramref name="currentExe"/> to <c>&lt;exe&gt;.old</c> (replacing
    /// an older one) and <c>&lt;exe&gt;.new</c> to its name. Until those renames
    /// <paramref name="currentExe"/> is untouched; any failure deletes <c>.new</c>.
    /// An old exe that an earlier try could not put back is put back first.
    /// </summary>
    internal static void Install(string currentExe, string newExe, string signatureBase64, params IReadOnlyList<string> publicKeys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentExe);
        ArgumentException.ThrowIfNullOrWhiteSpace(newExe);
        string oldExe = currentExe + ".old";
        string copy = currentExe + ".new";
        if (File.Exists(oldExe) && (_notPutBack == currentExe || !File.Exists(currentExe)) && !PutBack(oldExe, currentExe))
        {
            throw new IOException(RenameItBack(oldExe));
        }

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
            if (!UpdateSignature.VerifyHash(hash, signatureBase64, publicKeys))
            {
                throw new IOException("the update's signature does not verify");
            }

            if (File.Exists(oldExe))
            {
                File.Delete(oldExe);
            }

            Patiently(() => File.Move(currentExe, oldExe));
            try
            {
                Patiently(() => File.Move(copy, currentExe));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{ex.Message} · {AfterPutBack(currentExe)}", ex);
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

    /// <summary>Puts the old exe back after a failed step; how that went, for the card.</summary>
    private static string AfterPutBack(string currentExe) =>
        PutBack(currentExe + ".old", currentExe) ? "the app is as it was" : RenameItBack(currentExe + ".old");

    private static string RenameItBack(string oldExe) => $"the app is now {oldExe}: rename it back";

    private static bool PutBack(string oldExe, string currentExe)
    {
        try
        {
            Patiently(() => File.Move(oldExe, currentExe, overwrite: true));
            _notPutBack = null;
            return true;
        }
        catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
        {
            _notPutBack = currentExe;
            return false;
        }
    }

    /// <summary>Tries for <see cref="Patience"/> while the file is held; a file that is not there is not waited for.</summary>
    private static void Patiently(Action step)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                step();
                return;
            }
            catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException) and not (FileNotFoundException or DirectoryNotFoundException) &&
                clock.Elapsed < Patience)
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
