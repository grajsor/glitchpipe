namespace Ssh.App;

/// <summary>The last mark patterns, shared by all file tabs until the app closes (PLAN.md 7.1).</summary>
internal static class LastPatterns
{
    private const int Most = 5;

    private static readonly List<string> Used = [];

    /// <summary>Newest first.</summary>
    public static IReadOnlyList<string> All => Used;

    public static void Add(string pattern)
    {
        _ = Used.Remove(pattern);
        Used.Insert(0, pattern);
        if (Used.Count > Most)
        {
            Used.RemoveAt(Most);
        }
    }
}
