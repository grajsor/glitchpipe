namespace Ssh.App;

/// <summary>Changing the permissions of names on the server (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Opens the dialog for the pane's selected names.</summary>
    private void OpenPermissions(FilePane pane) => ShowStatus($"{pane.Folder}: not built yet", "Warn");
}
