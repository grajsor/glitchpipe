namespace Ssh.App;

/// <summary>
/// A tab or a window that the user closed. <see cref="Window"/> has no placement for a tab that comes back as a tab.
/// </summary>
internal sealed record ClosedItem(string Title, LastWindow Window, DateTime At);

/// <summary>What the user closed in this run, in all windows, the latest first (PLAN.md 7). UI thread only.</summary>
internal static class ClosedTabs
{
    private const int Most = 10;
    private static readonly List<ClosedItem> Items = [];

    public static IReadOnlyList<ClosedItem> All => Items;

    public static void Add(ClosedItem item)
    {
        Items.Insert(0, item);
        if (Items.Count > Most)
        {
            Items.RemoveAt(Most);
        }
    }

    /// <summary>False when it is used already.</summary>
    public static bool Take(ClosedItem item) => Items.Remove(item);
}
