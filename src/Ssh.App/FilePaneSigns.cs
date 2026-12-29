using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>Comparison signs (PLAN.md 7.1); they go with the rows when panes swap.</summary>
public partial class FilePane
{
    /// <summary>Also true during a reread, and before the first folder is read.</summary>
    internal bool IsReading => _listing || _now.BuiltSide is null;

    /// <summary>The entries in row order, without <c>..</c> but with those a filter hides.</summary>
    internal List<FileEntry> Entries => [.. EveryRow.Where(row => !row.IsUp).Select(row => row.Entry)];

    /// <summary>Shows the signs; no mark changes.</summary>
    internal void ShowSigns(IReadOnlyList<PaneSign> signs)
    {
        int at = 0;
        foreach (FileRow row in EveryRow)
        {
            row.Sign = row.IsUp ? PaneSign.None : signs[at++];
        }
    }

    internal void ClearSigns()
    {
        foreach (FileRow row in EveryRow)
        {
            row.Sign = null;
        }
    }

    /// <summary>
    /// Only signed rows are marked. The keyboard's row is not selected, or F5 would take it with no mark. Hidden marks
    /// are dropped, and hidden rows get none.
    /// </summary>
    internal void MarkSigned()
    {
        List<FileRow> now = [.. _now.Rows.Where(row => row.SignText.Length > 0)];
        _now.Marking = now.Count > 0;
        _now.Picked = false;
        _now.Resting = [];
        ReplaceMarks(now);
    }
}

/// <summary>Screen readers skip this text and get the row's words instead.</summary>
public sealed class SignText : TextBlock
{
    protected override AutomationPeer OnCreateAutomationPeer() => null!;
}
