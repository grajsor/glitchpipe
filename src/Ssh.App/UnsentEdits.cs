using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>One server edit that was still unsent when the session ended (PLAN.md 7.1).</summary>
public sealed record UnsentEdit(string Host, string ServerPath, string Copy);

/// <summary>The list logoff leaves for the next start, beside the edit copies.</summary>
public static class UnsentEditStore
{
    public static string FilePath => Path.Combine(ServerEdits.Root, "unsent-edits.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static IReadOnlyList<UnsentEdit> Read()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<UnsentEdit>>(File.ReadAllText(FilePath), Options) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void Write(IEnumerable<UnsentEdit> edits)
    {
        UnsentEdit[] list = [.. edits];
        if (list.Length == 0)
        {
            return;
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
