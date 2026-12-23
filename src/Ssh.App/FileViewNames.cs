namespace Ssh.App;

/// <summary>Names and paths on the clipboard and the command line, and a new file (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The selected rows' names or whole paths on the clipboard, one a line.</summary>
    private void CopyNames(bool paths) => ShowStatus($"not built yet {paths}", "Warn");

    /// <summary>The selected names at the command line's caret, quoted as the line needs them.</summary>
    private void NamesToLine() => ShowStatus("not built yet", "Warn");

    /// <summary>Makes an empty file and opens it as F4 does; one that is there already opens as it is.</summary>
    private Task MakeAndEditAsync(FilePane pane, IFileSide side, string folder, string name)
    {
        ShowStatus($"{side.Join(folder, name)}: not built yet", "Warn");
        pane.FocusList();
        return Task.CompletedTask;
    }
}
