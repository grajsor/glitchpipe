using System.Windows.Input;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class ConsoleKeysTests
{
    private static ConsoleAction For(int virtualKey, ModifierKeys modifiers) =>
        ConsoleKeys.For(virtualKey, modifiers, KeyMap.Defaults).Action;

    [TestMethod]
    public void Each_key_does_its_own()
    {
        Assert.AreEqual(ConsoleAction.None, For(0x56, ModifierKeys.Shift), "Shift+V is a capital V");
        Assert.AreEqual(ConsoleAction.None, For(0x56, ModifierKeys.Control), "Ctrl+V does nothing");
        Assert.AreEqual(ConsoleAction.Paste, For(0x56, ModifierKeys.Control | ModifierKeys.Shift), "Ctrl+Shift+V pastes");
        Assert.AreEqual(ConsoleAction.Paste, For(0x2D, ModifierKeys.Shift), "Shift+Insert pastes");
        Assert.AreEqual(ConsoleAction.Complete, For(0x09, ModifierKeys.None), "Tab completes");
        Assert.AreEqual(ConsoleAction.None, For(0x09, ModifierKeys.Control), "Ctrl+Tab is the window's");
        Assert.AreEqual(ConsoleAction.None, For(0x09, ModifierKeys.Shift), "Shift+Tab is not the command line's");
        Assert.AreEqual(ConsoleAction.Edit, For(0x26, ModifierKeys.None), "Up edits");
        Assert.AreEqual(ConsoleAction.Panes, For(0x26, ModifierKeys.Control), "Ctrl+Up goes to the panes");
        Assert.AreEqual(ConsoleAction.None, For(0x26, ModifierKeys.Alt), "Alt+Up is the window's");
        Assert.AreEqual(ConsoleAction.Console, For(0x28, ModifierKeys.Control), "Ctrl+Down goes to the console");
        Assert.AreEqual(ConsoleAction.Edit, For(0x24, ModifierKeys.None), "Home edits");
        Assert.AreEqual(ConsoleAction.Enter, For(0x0D, ModifierKeys.None), "Enter runs");
        Assert.AreEqual(ConsoleAction.PaneKey, For(0x71, ModifierKeys.None), "F2 renames");
        Assert.AreEqual(ConsoleAction.PaneKey, For(0x74, ModifierKeys.None), "F5 copies");
        Assert.AreEqual(ConsoleAction.PaneKey, For(0x75, ModifierKeys.None), "F6 moves");
        Assert.AreEqual(ConsoleAction.PaneKey, For(0x76, ModifierKeys.None), "F7 makes a folder");
        Assert.AreEqual(ConsoleAction.PaneKey, For(0x77, ModifierKeys.None), "F8 deletes");
        Assert.AreEqual(ConsoleAction.None, For(0x74, ModifierKeys.Control), "Ctrl+F5 is the window's");
        Assert.AreEqual(KeyCommand.FileCopy, ConsoleKeys.For(0x74, ModifierKeys.None, KeyMap.Defaults).Command, "F5 is copy's key");

        // A changed key: copy on F9 leaves F5 to nothing (F3 is view's key now).
        KeyMap moved = KeyMap.Read(new Dictionary<string, string> { ["fileCopy"] = "F9" });
        Assert.AreEqual((ConsoleAction.PaneKey, (KeyCommand?)KeyCommand.FileCopy), ConsoleKeys.For(0x78, ModifierKeys.None, moved), "F9 copies once copy's key is F9");
        Assert.AreEqual(ConsoleAction.None, ConsoleKeys.For(0x74, ModifierKeys.None, moved).Action, "F5 does nothing once copy's key is F9");
    }
}
