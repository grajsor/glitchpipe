using System.Globalization;
using System.IO;

namespace Ssh.Tests;

/// <summary>
/// The driver's <c>driver-waits.txt</c>: one line per wait the acceptance
/// driver makes, so a nightly can say where a test's time goes between the
/// app's own stalls. Written only when <c>SSH_KEY_TRACE_DIR</c> is set; a
/// trace that cannot be written never fails a test.
/// </summary>
internal static class WaitTrace
{
    /// <summary>One lock for the process: every test's app and the driver's waits share the file.</summary>
    private static readonly object WriteLock = new();

    /// <summary><c>&lt;SSH_KEY_TRACE_DIR&gt;\driver-waits.txt</c>, or null when the variable is unset or empty.</summary>
    internal static string? Path { get; set; } =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE_DIR") is { Length: > 0 } traceDir
            ? System.IO.Path.Combine(traceDir, "driver-waits.txt")
            : null;

    /// <summary>The test every line names; the launch sets it.</summary>
    internal static string Test { get; set; } = "?";

    /// <summary>
    /// One wait: <c>&lt;time&gt; &lt;Test&gt; &lt;kind&gt; &lt;ms&gt; &lt;what&gt;</c>, with
    /// <c> (timed out)</c> when it timed out. A newline in
    /// <paramref name="what"/> becomes a space so a line is one line.
    /// </summary>
    internal static void Add(string kind, long milliseconds, string what, bool timedOut = false)
    {
        string? path = Path;
        if (path is null)
        {
            return;
        }

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} {Test} {kind} {milliseconds} {what.ReplaceLineEndings(" ")}{(timedOut ? " (timed out)" : string.Empty)}");
        lock (WriteLock)
        {
            try
            {
                File.AppendAllText(path, line + "\n");
            }
            // The whole documented set of "this file cannot be written"
            // failures: the trace lives wherever SSH_KEY_TRACE_DIR points, so a
            // path the file APIs refuse must drop the line, never fail a test.
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
            }
        }
    }
}
