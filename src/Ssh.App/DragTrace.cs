using System.IO;

namespace Ssh.App;

/// <summary><c>SSH_DRAG_TRACE=&lt;file&gt;</c>: logs each step of a posted drag, to show why one never starts.</summary>
internal static class DragTrace
{
    private static readonly string? TracePath =
        Environment.GetEnvironmentVariable("SSH_DRAG_TRACE") is { Length: > 0 } path ? path : null;

    /// <summary>A hot path checks this before building a line.</summary>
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
