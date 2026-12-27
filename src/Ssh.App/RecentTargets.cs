using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>The connection form's recent targets (PLAN.md 3.1), newest first, in <c>recent.json</c>. A damaged file begins anew.</summary>
internal static class RecentTargets
{
    private const int Kept = 20;

    /// <summary>What the file holds; nothing when it cannot be read.</summary>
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
    /// Puts the target first in the file and gives the list to show. A file that cannot be read stays as it is: the
    /// target is then only in front of what the form <paramref name="shown"/>.
    /// </summary>
    internal static List<string> Add(string target, List<string> shown)
    {
        List<string> recent = shown;
        try
        {
            // The lock covers the read too, and the list is the file's, not the tab's: else tabs lose each other's targets.
            using IDisposable alone = AppFile.Recent.Lock();
            recent = Read();
            PutFirst(recent, target);
            AppFile.Recent.Write(JsonSerializer.Serialize(recent));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A convenience, never a connect blocker.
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
