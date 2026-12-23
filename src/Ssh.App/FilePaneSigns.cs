using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>The signs a comparison puts before the names (PLAN.md 7.1). They belong to the rows and go along when the panes swap.</summary>
public partial class FilePane
{
    /// <summary>A folder is being read, this one again or another, or none has been read yet.</summary>
    internal bool IsReading => _listing || _builtSide is null;

    /// <summary>The folder's entries without <c>..</c>, also those a filter hides, in the order of the rows.</summary>
    internal List<FileEntry> Entries => [.. EveryRow.Where(row => !row.IsUp).Select(row => row.Entry)];

    /// <summary>Shows a sign per entry of <see cref="Entries"/>; no mark changes.</summary>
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
    /// What has a sign is marked, and nothing else: the keyboard stays where it is, and
    /// its row is not selected either, as F5 would take it when there is no mark. A mark
    /// the filter hides goes too, and what it hides gets none.
    /// </summary>
    internal void MarkSigned()
    {
        List<FileRow> now = [.. _rows.Where(row => row.SignText.Length > 0)];
        _marking = now.Count > 0;
        _picked = false;
        _resting = [];
        ReplaceMarks(now);
    }
}

/// <summary>A sign beside a name: a screen reader gets the row's words instead.</summary>
public sealed class SignText : TextBlock
{
    protected override AutomationPeer OnCreateAutomationPeer() => null!;
}
