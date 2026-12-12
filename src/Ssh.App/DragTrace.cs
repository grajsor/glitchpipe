using System.IO;

namespace Ssh.App;

/// <summary>
/// <c>SSH_DRAG_TRACE=&lt;file&gt;</c>: one line per step of a posted drag, with
/// the capture and <c>Mouse.LeftButton</c> state each handler sees. It names
/// why a posted drag never starts (2026-11-28).
/// </summary>
internal static class DragTrace
{
    private static readonly string? TracePath =
        Environment.GetEnvironmentVariable("SSH_DRAG_TRACE") is { Length: > 0 } path ? path : null;

    /// <summary>Tracing is on: a hot path checks this before building its line (vetting C-5).</summary>
    public static bool On => TracePath is not null;

    public static void Write(string what)
    {
        if (TracePath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(TracePath, $"{DateTime.Now:O} {what}\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
