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
}
