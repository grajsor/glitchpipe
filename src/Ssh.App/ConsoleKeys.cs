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
    /// <summary>The file commands the command line hands to the panes.</summary>
    private static readonly KeyCommand[] PaneCommands =
    [
        KeyCommand.FileRename,
        KeyCommand.FileCopy,
        KeyCommand.FileMove,
        KeyCommand.FileNewFolder,
        KeyCommand.FileDelete,
        KeyCommand.FileLeftSide,
        KeyCommand.FileRightSide,
        KeyCommand.FileSwapSides,
        KeyCommand.FileSameFolder,
        KeyCommand.FileBack,
        KeyCommand.FileForward,
        KeyCommand.FileCopyName,
        KeyCommand.FileCopyPath,
        KeyCommand.FileNameToLine,
        KeyCommand.FileNewFile,
        KeyCommand.FileFilter,
        KeyCommand.FileFavourites,
        KeyCommand.FileCompare,
        KeyCommand.FilePermissions,
        KeyCommand.FileSearch,
        KeyCommand.FileSynchronise,
        KeyCommand.FileOpenTerminal,
    ];

    /// <summary>
    /// The action for a key, with the file command for <see cref="ConsoleAction.PaneKey"/>.
    /// Paste and the moves between panes and line come first, as the Keyboard
    /// page has them (PLAN.md 5); then the line's own fixed keys (Tab
    /// completes, Enter, the edit keys); then the file commands.
    /// </summary>
    public static (ConsoleAction Action, KeyCommand? Command) For(int virtualKey, ModifierKeys modifiers, KeyMap keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        modifiers &= KeyChord.Used;
        if (keys.Matches(KeyCommand.Paste, virtualKey, modifiers) || keys.Matches(KeyCommand.PasteAlso, virtualKey, modifiers))
        {
            return (ConsoleAction.Paste, null);
        }

        if (keys.Matches(KeyCommand.FilePanes, virtualKey, modifiers))
        {
            return (ConsoleAction.Panes, null);
        }

        if (keys.Matches(KeyCommand.FileCommandLine, virtualKey, modifiers))
        {
            return (ConsoleAction.Console, null);
        }

        ConsoleAction own = (virtualKey, modifiers) switch
        {
            (0x09, ModifierKeys.None) => ConsoleAction.Complete,
            (0x0D, ModifierKeys.None or ModifierKeys.Shift) => ConsoleAction.Enter,
            (0x25 or 0x26 or 0x27 or 0x28 or 0x23 or 0x24 or 0x2E, ModifierKeys.None) => ConsoleAction.Edit,

            // Ctrl+U empties the line, as in a shell; in the panes it swaps them.
            (0x55, ModifierKeys.Control) => ConsoleAction.Edit,
            _ => ConsoleAction.None,
        };
        if (own != ConsoleAction.None)
        {
            return (own, null);
        }

        foreach (KeyCommand command in PaneCommands)
        {
            if (keys.Matches(command, virtualKey, modifiers))
            {
                return (ConsoleAction.PaneKey, command);
            }
        }

        return (ConsoleAction.None, null);
    }
}
