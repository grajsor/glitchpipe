namespace Ssh.App;

/// <summary>The filter: a strip at the bottom of the pane, and the list shows only what fits (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>Opens the strip, or goes back to its field.</summary>
    public void OpenFilter() => Warned?.Invoke("not built yet");
}
