using System.Diagnostics;
using System.Globalization;

namespace Ssh.App;

/// <summary>
/// The <c>startup</c> lines of <c>SSH_KEY_TRACE</c>: the phases of one launch, from <c>on-startup</c> to
/// <c>first-idle</c> (TOOLING.md lists them), each with the time since the process started. They show whether a test's
/// first waits are its app starting up. Written only when the key trace is on; a trace that cannot be written never
/// breaks the app.
/// </summary>
internal static class StartupTrace
{
    /// <summary>Read once; null when <c>SSH_KEY_TRACE</c> is unset or empty.</summary>
    private static readonly string? Path =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } trace ? trace : null;

    /// <summary>A phase is written only once per process, on the UI thread.</summary>
    private static readonly HashSet<string> Written = new(StringComparer.Ordinal);

    /// <summary>The process's start time. It is read on the first mark only, so the phases cost one handle.</summary>
    private static DateTime? _startedAt;

    /// <summary>Does nothing without the key trace, or for a phase already written.</summary>
    public static void Mark(string phase)
    {
        if (Path is null || !Written.Add(phase))
        {
            return;
        }

        DateTime now = DateTime.Now;
        _startedAt ??= Process.GetCurrentProcess().StartTime;
        long milliseconds = (long)(now - _startedAt.Value).TotalMilliseconds;
        KeyTraceFile.Append(
            Path,
            string.Create(CultureInfo.InvariantCulture, $"{now:O} startup phase={phase} ms={milliseconds}"));
    }
}
