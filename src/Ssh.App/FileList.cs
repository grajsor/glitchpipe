using System.Collections;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// A file pane's list (PLAN.md 7.1). It selects many rows with one event, not one per row, which 50,000 selected rows
/// need after each reload.
/// </summary>
public sealed class FileList : ListView
{
    /// <summary>Replaces the selection in one change.</summary>
    public void SelectRows(IEnumerable<object> rows) => SetSelectedItems(rows.ToList());

    /// <summary>The next Shift+click or Shift+arrow selects from this row.</summary>
    public void StartRangeAt(object row)
    {
        // WPF takes only a row that is on screen as the start.
        if (ItemContainerGenerator.ContainerFromItem(row) is not null)
        {
            AnchorItem = row;
        }
    }
}

/// <summary>
/// A pane's rows, never changed once built. WPF finds each selected row with <see cref="IList.IndexOf"/>; a plain list
/// searches, and putting back 20,000 rows took 1.4 s.
/// </summary>
public sealed class FileRowList : List<FilePane.FileRow>, IList
{
    private readonly Dictionary<FilePane.FileRow, int> _at;

    public FileRowList(List<FilePane.FileRow> rows)
        : base(rows)
    {
        _at = new Dictionary<FilePane.FileRow, int>(Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < Count; i++)
        {
            _at[this[i]] = i;
        }
    }

    public new int IndexOf(FilePane.FileRow row) => _at.TryGetValue(row, out int at) ? at : -1;

    public new bool Contains(FilePane.FileRow row) => _at.ContainsKey(row);

    int IList.IndexOf(object? value) => value is FilePane.FileRow row ? IndexOf(row) : -1;

    bool IList.Contains(object? value) => value is FilePane.FileRow row && Contains(row);
}
