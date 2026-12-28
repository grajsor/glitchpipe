using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>The connect form's recent targets (PLAN.md 3.1), newest first, in <c>recent.json</c>. A damaged file starts over.</summary>
internal static class RecentTargets
{
    private const int Kept = 20;

    /// <summary>Empty when the file cannot be read.</summary>
    internal static List<string> Load()
    {
        try
        {
            return Read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Puts the target first and returns the list to show. An unreadable file stays as it is; the target then goes in
    /// front of <paramref name="shown"/>, the form's list.
    /// </summary>
    internal static List<string> Add(string target, List<string> shown)
    {
        List<string> recent = shown;
        try
        {
            // The lock also covers the read, and the list comes from the file, not the tab: else tabs lose each other's
            // targets.
            using IDisposable alone = AppFile.Recent.Lock();
            recent = Read();
            PutFirst(recent, target);
            AppFile.Recent.Write(JsonSerializer.Serialize(recent));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a convenience: it must never block a connect.
            PutFirst(recent, target);
        }

        return recent;
    }

    private static List<string> Read()
    {
        try
        {
            return AppFile.Recent.Read().Text is { } text
                ? [.. (JsonSerializer.Deserialize<List<string>>(text) ?? []).Where(target => !string.IsNullOrWhiteSpace(target))]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void PutFirst(List<string> recent, string target)
    {
        _ = recent.RemoveAll(item => string.Equals(item, target, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, target);
        if (recent.Count > Kept)
        {
            recent.RemoveRange(Kept, recent.Count - Kept);
        }
    }
}
