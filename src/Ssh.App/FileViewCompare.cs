namespace Ssh.App;

/// <summary>Comparing the two panes' folders (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Compares the folders shown, marks what is missing, newer or different, and says why.</summary>
    private void Compare() => ShowStatus("not built yet", "Warn");
}
