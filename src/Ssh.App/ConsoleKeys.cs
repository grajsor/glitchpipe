using System.Windows.Input;

namespace Ssh.App;

/// <summary>What the command line does with a key (PLAN.md 7.1).</summary>
public enum ConsoleAction
{
    /// <summary>Not the command line's: typed text, or the window's shortcut.</summary>
    None,
    Complete,
    Enter,
    Panes,
    Console,
    PaneKey,
    Paste,
    Edit,
}

/// <summary>The command line's keys, in one table that a test can read.</summary>
public static class ConsoleKeys
{
    public static ConsoleAction For(int virtualKey, ModifierKeys modifiers) => (virtualKey, modifiers) switch
    {
        (0x09, ModifierKeys.None) => ConsoleAction.Complete,
        (0x0D, ModifierKeys.None or ModifierKeys.Shift) => ConsoleAction.Enter,
        (0x26, ModifierKeys.Control) => ConsoleAction.Panes,
        (0x28, ModifierKeys.Control) => ConsoleAction.Console,
        (0x71, ModifierKeys.None) => ConsoleAction.PaneKey,
        (0x74, ModifierKeys.None) => ConsoleAction.PaneKey,
        (0x75, ModifierKeys.None) => ConsoleAction.PaneKey,
        (0x76, ModifierKeys.None) => ConsoleAction.PaneKey,
        (0x77, ModifierKeys.None) => ConsoleAction.PaneKey,
        (0x56, ModifierKeys.Control | ModifierKeys.Shift) => ConsoleAction.Paste,
        (0x2D, ModifierKeys.Shift) => ConsoleAction.Paste,
        (0x25 or 0x26 or 0x27 or 0x28 or 0x23 or 0x24 or 0x2E, ModifierKeys.None) => ConsoleAction.Edit,
        _ => ConsoleAction.None,
    };
}
