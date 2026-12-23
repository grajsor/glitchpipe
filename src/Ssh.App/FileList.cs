using System.Collections;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// A file pane's list (PLAN.md 7.1). It can select many rows in one change: one
/// selection event instead of one per row, which a 50,000-entry folder with
/// every row selected needs after each reload.
/// </summary>
public sealed class FileList : ListView
{
    /// <summary>Makes exactly these rows the selection, in one change.</summary>
    public void SelectRows(IEnumerable<object> rows) => SetSelectedItems(rows.ToList());

    /// <summary>The next Shift+click or Shift+arrow selects from this row, as after a click on it.</summary>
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
/// A file pane's rows, built once per listing and never changed. WPF finds each
/// selected row's place through <see cref="IList.IndexOf"/>, and a plain list
/// searches for it: putting back 20,000 selected rows took 1.4 s on the build
/// laptop (nightly 851). This list knows every row's place.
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

    int IList.IndexOf(object? value) => value is FilePane.FileRow row && _at.TryGetValue(row, out int at) ? at : -1;

    bool IList.Contains(object? value) => value is FilePane.FileRow row && _at.ContainsKey(row);
}
