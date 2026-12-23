using System.Windows.Input;

namespace Ssh.App;

/// <summary>Marking by pattern, turning the marks around, and Space, which also counts a folder (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>The marking keys the tab runs; they type anywhere but in a list.</summary>
    private static readonly KeyCommand[] PatternCommands =
    [
        KeyCommand.FileMarkPattern,
        KeyCommand.FileUnmarkPattern,
        KeyCommand.FileInvertMarks,
    ];

    /// <summary>True while a name is being typed to jump to: its Space is part of the name.</summary>
    private bool SpaceTypes(KeyEventArgs e) => e.Key == Key.Space && _stopped;

    /// <summary>Marks the keyboard's row, or unmarks it, without moving down; a folder it marks is counted.</summary>
    private void ToggleAndCount() => Failed?.Invoke("not built yet");

    /// <summary>What was marked is not, and everything else is; never <c>..</c>.</summary>
    public void InvertMarks() => Failed?.Invoke("not built yet");
}
