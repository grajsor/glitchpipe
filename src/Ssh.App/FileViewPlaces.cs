namespace Ssh.App;

/// <summary>Swapping the panes, the same folder in both, and folder back and forward (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Each pane shows what the other showed; nothing is listed again and the keyboard stays.</summary>
    private void SwapSides() => ShowStatus("not built yet", "Warn");

    /// <summary>The other pane shows the side and folder of the pane in use; the keyboard stays.</summary>
    private Task ShowSameFolderAsync()
    {
        ShowStatus("not built yet", "Warn");
        return Task.CompletedTask;
    }

    /// <summary>The pane's folder before this one, or the one after it.</summary>
    private Task GoInHistoryAsync(FilePane pane, bool back)
    {
        ShowStatus($"{pane.Folder}: not built yet {back}", "Warn");
        return Task.CompletedTask;
    }
}
