using System.Diagnostics;
using System.Globalization;

namespace Ssh.App;

/// <summary>
/// <c>SSH_KEY_TRACE</c>'s <c>startup</c> line: the phases of one launch, from
/// <c>on-startup</c> through <c>before-window</c>, <c>xaml-done</c>,
/// <c>window-built</c>, <c>show-called</c>, <c>loaded</c>, <c>show-returned</c>
/// and <c>window-shown</c> to <c>first-idle</c> (TOOLING.md lists them), with
/// the time since the process started, so a nightly can say whether a test's
/// first waits are its app starting up (nightly 259).
/// Written only when the key trace is on; a trace that cannot be written never
/// breaks the app.
/// </summary>
internal static class StartupTrace
{
    /// <summary>The key trace, read once: null when <c>SSH_KEY_TRACE</c> is unset or empty.</summary>
    private static readonly string? Path =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } trace ? trace : null;

    /// <summary>The process's own start, read on the first mark only, so a phase costs one handle.</summary>
    private static DateTime? _startedAt;

    /// <summary>One phase of this launch; does nothing without the key trace.</summary>
    public static void Mark(string phase)
    {
        if (Path is null)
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
