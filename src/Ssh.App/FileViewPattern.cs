namespace Ssh.App;

/// <summary>Marking by pattern, and the counted folders in the status (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>What the pattern field starts with: the last pattern used in this window.</summary>
    private string _lastPattern = "*";

    /// <summary>The status <see cref="UpdateStatus"/> wrote last; a count renews only that, never a message.</summary>
    private string _selectionStatus = string.Empty;

    /// <summary>Marks, or unmarks, every row of the pane that fits.</summary>
    private void MarkPattern(FilePane pane, string pattern, bool mark)
    {
        // A copy filter's skip has this grammar: names, and with a / at the end folders alone.
        if (!FileFilter.TryParse(string.Empty, pattern, out FileFilter filter, out string? problem) || filter.IsEmpty)
        {
            ShowStatus(problem ?? "the pattern is empty", "Warn");
            return;
        }

        _lastPattern = pattern;
        if (pane.MarkLeftOut(filter, mark))
        {
            UpdateStatus();
        }
        else
        {
            ShowStatus($"nothing fits {pattern}", "Warn");
        }
    }

    private void OnFolderCounted()
    {
        if (StatusLine.Text == _selectionStatus)
        {
            UpdateStatus();
        }
    }
}
