using System.Windows.Input;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class ConsoleKeysTests
{
    [TestMethod]
    public void Each_key_does_its_own()
    {
        Assert.AreEqual(ConsoleAction.None, ConsoleKeys.For(0x56, ModifierKeys.Shift), "Shift+V is a capital V");
        Assert.AreEqual(ConsoleAction.None, ConsoleKeys.For(0x56, ModifierKeys.Control), "Ctrl+V does nothing");
        Assert.AreEqual(ConsoleAction.Paste, ConsoleKeys.For(0x56, ModifierKeys.Control | ModifierKeys.Shift), "Ctrl+Shift+V pastes");
        Assert.AreEqual(ConsoleAction.Paste, ConsoleKeys.For(0x2D, ModifierKeys.Shift), "Shift+Insert pastes");
        Assert.AreEqual(ConsoleAction.Complete, ConsoleKeys.For(0x09, ModifierKeys.None), "Tab completes");
        Assert.AreEqual(ConsoleAction.None, ConsoleKeys.For(0x09, ModifierKeys.Control), "Ctrl+Tab is the window's");
        Assert.AreEqual(ConsoleAction.None, ConsoleKeys.For(0x09, ModifierKeys.Shift), "Shift+Tab is not the command line's");
        Assert.AreEqual(ConsoleAction.Edit, ConsoleKeys.For(0x26, ModifierKeys.None), "Up edits");
        Assert.AreEqual(ConsoleAction.Panes, ConsoleKeys.For(0x26, ModifierKeys.Control), "Ctrl+Up goes to the panes");
        Assert.AreEqual(ConsoleAction.None, ConsoleKeys.For(0x26, ModifierKeys.Alt), "Alt+Up is the window's");
        Assert.AreEqual(ConsoleAction.Console, ConsoleKeys.For(0x28, ModifierKeys.Control), "Ctrl+Down goes to the console");
        Assert.AreEqual(ConsoleAction.Edit, ConsoleKeys.For(0x24, ModifierKeys.None), "Home edits");
        Assert.AreEqual(ConsoleAction.Enter, ConsoleKeys.For(0x0D, ModifierKeys.None), "Enter runs");
        Assert.AreEqual(ConsoleAction.Copy, ConsoleKeys.For(0x74, ModifierKeys.None), "F5 copies");
        Assert.AreEqual(ConsoleAction.None, ConsoleKeys.For(0x74, ModifierKeys.Control), "Ctrl+F5 is the window's");
    }
}
