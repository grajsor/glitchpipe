using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace Ssh.App;

/// <summary>Replaces the running exe with a verified download and restarts (PLAN.md Updates).</summary>
public static class UpdateSwap
{
    /// <summary>A step is retried this long while another program, such as a virus scanner, holds a file.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>The first start unpacks about 180 MB, on a slow disk too; a new copy that has said nothing by then is ended.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// After its windows are closed, how long the old copy waits for the new one's window; also how long it then tries
    /// to put itself back.
    /// </summary>
    private static readonly TimeSpan ShownLimit = TimeSpan.FromMinutes(2);

    /// <summary>Tells the old exe, started again, why the update did not take.</summary>
    private const string FailedVariable = "SSH_UPDATE_FAILED";

    /// <summary>The exe whose old copy could not be put back; the next install begins with that.</summary>
    private static string? _notPutBack;

    /// <summary>Held until this copy ends, because the old copy may look for these events only after they were set.</summary>
    private static readonly List<EventWaitHandle> Said = [];

    /// <summary>The new copy that <see cref="Apply"/> started, for <see cref="SeeItUp"/>.</summary>
    private static (Process Process, string Tag, string Exe)? _new;

    /// <summary>
    /// Installs (<see cref="Install"/>), starts the new exe with <c>--after-update</c> and returns once it says it runs
    /// (<see cref="SayRunning"/>). If it does not start, ends first or stays silent, the old exe is put back.
    /// </summary>
    public static void Apply(string tag, string currentExe, string newExe, string signatureBase64, IReadOnlyList<string> publicKeys)
    {
        Install(currentExe, newExe, signatureBase64, publicKeys);
        try
        {
            Process started = Start(currentExe, failed: null)
                ?? throw new InvalidOperationException("the new instance did not start");
            WaitUntilRunning(started, tag);
            _new = (started, tag, currentExe);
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

    private static Process? Start(string exe, string? failed)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
        };
        start.ArgumentList.Add("--after-update");
        // Use a tab's environment, not this copy's own: in the new copy, a value that Windows has changed since would
        // count as set only for the app (PLAN.md 3.15).
        if (LocalShell.TabEnvironment([]) is { } variables)
        {
            start.Environment.Clear();
            foreach ((string name, string value) in variables)
            {
                start.Environment[name] = value;
            }
        }

        if (failed is not null)
        {
            start.Environment[FailedVariable] = failed;
        }

        return Process.Start(start);
    }

    /// <summary>For the new copy, as it waits for the old one to go: it says it runs, so the old one may close its windows.</summary>
    public static void SayRunning() => Say(RunningName(Environment.ProcessId));

    /// <summary>For the new copy, once its first window is drawn: the old one may end.</summary>
    public static void SayShown() => Say(ShownName(Environment.ProcessId));

    private static void Say(string name)
    {
        try
        {
            var said = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            Said.Add(said);
            _ = said.Set();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // The old copy then takes this one's window as the sign.
        }
    }

    /// <summary>
    /// Why the last update did not take, when this copy is the old one started again. Asked once, so that no program a
    /// tab starts inherits it.
    /// </summary>
    public static string? TakeFailure()
    {
        string? failed = Environment.GetEnvironmentVariable(FailedVariable);
        Environment.SetEnvironmentVariable(FailedVariable, null);
        return string.IsNullOrWhiteSpace(failed) ? null : failed;
    }

    /// <summary>
    /// The old copy's last step, after its windows are closed and its lock released: it ends once the new copy's window
    /// is up. If the new copy ends first, or has no window in time, the old exe is put back and started again.
    /// </summary>
    public static void SeeItUp()
    {
        if (_new is not { } started)
        {
            return;
        }

        try
        {
            using var shown = new EventWaitHandle(false, EventResetMode.ManualReset, ShownName(started.Process.Id));
            var clock = Stopwatch.StartNew();
            string? failed = null;
            while (failed is null && !shown.WaitOne(50))
            {
                if (started.Process.HasExited && !shown.WaitOne(0))
                {
                    failed = $"{started.Tag} ended before its window was up (code {CodeOf(started.Process)})";
                }
                else if (clock.Elapsed > ShownLimit)
                {
                    if (HasWindow(started.Process))
                    {
                        return;
                    }

                    End(started.Process);
                    failed = $"{started.Tag} had no window after {ShownLimit.TotalMinutes:0} minutes";
                }
            }

            // At a logoff it is Windows that ended the new copy, so the new version stays.
            if (failed is not null && GetSystemMetrics(SmShuttingDown) == 0 && PutBack(started.Exe + ".old", started.Exe, ShownLimit))
            {
                Start(started.Exe, $"{failed} · this is the version you had")?.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or Win32Exception
            or WaitHandleCannotBeOpenedException)
        {
            // This copy is ending either way and has no window left to say it in.
        }
    }

    private static string RunningName(int processId) => $@"Local\shh-updated-{processId}";

    private static string ShownName(int processId) => $@"Local\shh-shown-{processId}";

    private const int SmShuttingDown = 0x2000;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static bool HasWindow(Process process)
    {
        process.Refresh();
        return process.MainWindowHandle != IntPtr.Zero;
    }

    private static void End(Process process)
    {
        process.Kill();
        _ = process.WaitForExit(5000);
    }

    private static string CodeOf(Process ended) => ended.ExitCode is < 0 and int code ? $"0x{code:X8}" : $"{ended.ExitCode}";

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

                throw new InvalidOperationException($"{tag} ended as it started (code {CodeOf(started)})");
            }

            if (clock.Elapsed > StartLimit)
            {
                if (HasWindow(started))
                {
                    return;
                }

                End(started);
                throw new InvalidOperationException($"{tag} did not come up in {StartLimit.TotalMinutes:0} minutes");
            }
        }
    }

    /// <summary>
    /// Copies <paramref name="newExe"/> to <c>&lt;exe&gt;.new</c>, hashing exactly the bytes written, and verifies that
    /// hash against the signature. Only then are <paramref name="currentExe"/> renamed to <c>.old</c> (replacing an
    /// older one) and <c>.new</c> to its name. Until then <paramref name="currentExe"/> is untouched; any failure
    /// deletes <c>.new</c>. An old exe that an earlier try could not put back is restored first.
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
            // Create it anew: an existing file would keep the rights its creator gave it.
            File.Delete(copy);
            using (FileStream source = new(newExe, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream target = new(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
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

            try
            {
                File.Delete(oldExe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another login's copy, or this one, still runs from it.
                throw new IOException($"{oldExe} is still in use · close every GlitchPipe and start it again", ex);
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

    /// <summary>Puts the old exe back after a failed step and says, for the card, how that went.</summary>
    private static string AfterPutBack(string currentExe) =>
        PutBack(currentExe + ".old", currentExe) ? "the app is as it was" : RenameItBack(currentExe + ".old");

    private static string RenameItBack(string oldExe) => $"the app is now {oldExe}: rename it back";

    private static bool PutBack(string oldExe, string currentExe, TimeSpan? patience = null)
    {
        try
        {
            Patiently(() => File.Move(oldExe, currentExe, overwrite: true), patience);
            _notPutBack = null;
            return true;
        }
        catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
        {
            _notPutBack = currentExe;
            return false;
        }
    }

    /// <summary>
    /// Retries while a file is held, for <see cref="Patience"/> or for <paramref name="patience"/> when given. A
    /// missing file is not waited for.
    /// </summary>
    private static void Patiently(Action step, TimeSpan? patience = null)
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
                clock.Elapsed < (patience ?? Patience))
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
