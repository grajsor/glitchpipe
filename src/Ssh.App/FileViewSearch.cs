namespace Ssh.App;

/// <summary>Searching for files under a pane's folder (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Opens the search window for the pane's folder.</summary>
    private void OpenSearch(FilePane pane) => ShowStatus($"{pane.Folder}: not built yet", "Warn");
}
