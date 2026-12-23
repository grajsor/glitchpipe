namespace Ssh.App;

/// <summary>Marking by pattern (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>What the pattern field starts with: the last pattern used in this window.</summary>
    private string _lastPattern = "*";

    /// <summary>Marks, or unmarks, every row of the pane that fits.</summary>
    private void MarkPattern(FilePane pane, string pattern, bool mark)
    {
        _lastPattern = pattern;
        ShowStatus($"{pane.Folder}: not built yet {mark}", "Warn");
    }
}
