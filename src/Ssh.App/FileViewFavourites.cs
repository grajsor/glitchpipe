namespace Ssh.App;

/// <summary>The favourite folders' menu (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Opens the favourites under the pane's star.</summary>
    private void OpenFavourites(FilePane pane) => ShowStatus($"{pane.Folder}: not built yet", "Warn");
}
