using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>One server edit that was still unsent when the session ended (PLAN.md 7.1).</summary>
public sealed record UnsentEdit(string Host, string ServerPath, string Copy);

/// <summary>
/// The list logoff, and Close Without Saving, leave for the next start, beside
/// the edit copies.
/// </summary>
public static class UnsentEditStore
{
    public static string FilePath => Path.Combine(ServerEdits.Root, "unsent-edits.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>The listed edits; an entry with no copy path (a hand-edited or damaged file) is skipped (F6-9).</summary>
    public static IReadOnlyList<UnsentEdit> Read()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return [];
            }

            List<UnsentEdit?>? read = JsonSerializer.Deserialize<List<UnsentEdit?>>(File.ReadAllText(FilePath), Options);
            return read is null
                ? []
                : [.. read.OfType<UnsentEdit>().Where(edit => !string.IsNullOrEmpty(edit.Copy))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Adds edits to the list, after the ones already there (a copy listed
    /// twice is listed once): Close Without Saving and logoff in one run both
    /// reach the next start (F6-1).
    /// </summary>
    public static void Add(IEnumerable<UnsentEdit> edits)
    {
        UnsentEdit[] added = [.. edits];
        if (added.Length == 0)
        {
            return;
        }

        var list = new List<UnsentEdit>(Read());
        foreach (UnsentEdit edit in added)
        {
            if (!list.Exists(listed => string.Equals(listed.Copy, edit.Copy, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(edit);
            }
        }

        try
        {
            Directory.CreateDirectory(ServerEdits.Root);
            SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(list, Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A notice is not worth failing the close for.
        }
    }

    public static void Clear()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
