using System.Windows.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>Every command's key: the defaults, settings.json's <c>keys</c>, and the rules (PLAN.md 5).</summary>
[TestClass]
public sealed class KeyMapTests
{
    private static KeyChord Chord(string text) =>
        KeyChord.TryParse(text, out KeyChord chord) ? chord : throw new AssertFailedException($"{text} does not read");

    private static Dictionary<KeyCommand, KeyChord> Change(params (KeyCommand Command, string Key)[] changes) =>
        changes.ToDictionary(change => change.Command, change => Chord(change.Key));

    [TestMethod]
    public void Keys_are_read_written_and_checked()
    {
        // The defaults are today's keys; the drawer's is Shift+Tab.
        KeyMap defaults = KeyMap.Defaults;
        Assert.AreEqual(Chord("Shift+Tab"), defaults[KeyCommand.Sessions]);
        Assert.AreEqual(Chord("Ctrl+Shift+T"), defaults[KeyCommand.NewTab]);
        Assert.AreEqual(Chord("Ctrl+Shift+N"), defaults[KeyCommand.NewWindow]);
        Assert.AreEqual(Chord("F5"), defaults[KeyCommand.FileCopy]);
        Assert.AreEqual("F3", defaults.Text(KeyCommand.FileView));
        Assert.IsTrue(defaults[KeyCommand.FullScreen].IsNone, "full screen has no key by default");
        Assert.AreEqual(new KeyChord(ModifierKeys.Control, Key.OemPlus), defaults[KeyCommand.ZoomIn]);
        Assert.AreEqual("Alt+1…9", defaults.Text(KeyCommand.GoToTab));
        Assert.HasCount(53, KeyCommands.All);
        Assert.HasCount(53, KeyCommands.All.Select(info => info.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        Assert.HasCount(Enum.GetValues<KeyCommand>().Length, KeyCommands.All, "every command is listed once");
        Assert.IsTrue(KeyCommands.All.Select((info, at) => (int)info.Command == at).All(inOrder => inOrder), "listed in the enum's order");

        // Plus and Minus are the main row's keys, read and written by those names.
        Assert.AreEqual(new KeyChord(ModifierKeys.Control, Key.OemPlus), Chord("Ctrl+Plus"));
        Assert.AreEqual("Ctrl+Plus", Chord("Ctrl+OemPlus").ToString());
        Assert.AreEqual("Ctrl+Minus", Chord("Ctrl+Minus").ToString());

        // A command may have no key: none, read in any case and written back.
        Assert.IsTrue(KeyMap.Defaults[KeyCommand.Settings].IsNone, "settings has no key by default");
        Assert.AreEqual(string.Empty, KeyMap.Defaults.Text(KeyCommand.Settings), "a command without a key shows nothing");
        Assert.AreEqual(KeyChord.None, Chord("none"), "none reads as no key");
        Assert.AreEqual(KeyChord.None, Chord("None"), "in any case");
        Assert.AreEqual("none", KeyChord.None.ToString(), "and is written none");
        Assert.AreEqual(new KeyChord(ModifierKeys.Control, Key.Back), Chord("Ctrl+Backspace"), "Backspace is read by that name");
        Assert.AreEqual("Ctrl+Backspace", new KeyChord(ModifierKeys.Control, Key.Back).ToString(), "and written by it");

        KeyMap noSessions = KeyMap.Read(new Dictionary<string, string> { ["sessions"] = "none" });
        Assert.IsTrue(noSessions.IsChanged(KeyCommand.Sessions), "none is a change from Shift+Tab");
        Assert.AreEqual("none", noSessions.Write()["sessions"], "and is written as none");
        Assert.IsFalse(noSessions.Matches(KeyCommand.Sessions, 0x09, ModifierKeys.Shift), "Shift+Tab is no longer the drawer's");
        Assert.IsFalse(noSessions.IsEverywhere(0x09, ModifierKeys.Shift), "so a terminal keeps it");
        Assert.AreEqual(string.Empty, noSessions.Text(KeyCommand.Sessions), "the drawer's key shows nothing");
        KeyMap noGoTo = KeyMap.Read(new Dictionary<string, string> { ["goToTab"] = "none" });
        Assert.IsFalse(noGoTo.Matches(KeyCommand.GoToTab, 0x31, ModifierKeys.None), "a plain digit never switches tabs");
        Assert.IsFalse(noGoTo.Matches(KeyCommand.GoToTab, 0x31, ModifierKeys.Alt), "nor Alt with one, once go to tab has no key");
        Assert.AreEqual(string.Empty, noGoTo.Text(KeyCommand.GoToTab), "go to tab without a key shows nothing");

        // settings.json keeps only the changed keys.
        KeyMap changed = KeyMap.Read(new Dictionary<string, string> { ["closeTab"] = "Ctrl+Shift+Q" });
        Assert.AreEqual(Chord("Ctrl+Shift+Q"), changed[KeyCommand.CloseTab]);
        Assert.IsTrue(changed.IsChanged(KeyCommand.CloseTab));
        Assert.IsFalse(changed.IsChanged(KeyCommand.NewTab));
        Assert.AreEqual("closeTab", changed.Write().Keys.Single(), "only the change is written");

        // An unreadable key or an unknown name drops only itself.
        KeyMap partly = KeyMap.Read(new Dictionary<string, string>
        {
            ["closeTab"] = "Ctrl+NoSuchKey",
            ["nope"] = "F3",
            ["fileCopy"] = "F9",
        });
        Assert.AreEqual(Chord("Ctrl+Shift+W"), partly[KeyCommand.CloseTab], "the unreadable key keeps its default");
        Assert.AreEqual(Chord("F9"), partly[KeyCommand.FileCopy], "the good one is kept");

        // A default gives way to a changed key; its command has no key.
        KeyMap given = KeyMap.Read(new Dictionary<string, string> { ["closeTab"] = "Ctrl+Shift+T", ["find"] = "Ctrl+Shift+G" });
        Assert.AreEqual(Chord("Ctrl+Shift+T"), given[KeyCommand.CloseTab], "the changed key wins over new tab's default");
        Assert.IsTrue(given[KeyCommand.NewTab].IsNone, "new tab has no key");
        Assert.AreEqual(Chord("Ctrl+Shift+G"), given[KeyCommand.Find], "the other changed key stays");

        // Of two changed keys that meet, the one higher on the page goes back to its default.
        KeyMap two = KeyMap.Read(new Dictionary<string, string>
        {
            ["closeTab"] = "Ctrl+Shift+Q", ["duplicateTab"] = "Ctrl+Shift+Q", ["find"] = "Ctrl+Shift+G",
        });
        Assert.IsFalse(two.IsChanged(KeyCommand.CloseTab), "close tab goes back to its default");
        Assert.AreEqual(Chord("Ctrl+Shift+Q"), two[KeyCommand.DuplicateTab], "duplicate tab keeps the key");
        Assert.AreEqual(Chord("Ctrl+Shift+G"), two[KeyCommand.Find], "the third is not touched");

        // An entry that restates a default is not a change: the changed key still wins.
        KeyMap stated = KeyMap.Read(new Dictionary<string, string> { ["closeTab"] = "F5", ["fileCopy"] = "F5" });
        Assert.AreEqual(Chord("F5"), stated[KeyCommand.CloseTab], "a stated default gives way to the changed key");
        Assert.IsTrue(stated[KeyCommand.FileCopy].IsNone, "the command stated at its default has no key");

        // The rules, each with its message.
        Assert.AreEqual("close tab: needs Ctrl or Alt, or it would take typing", KeyMap.Problem(Change((KeyCommand.CloseTab, "K"))));
        Assert.AreEqual("close tab: needs Ctrl or Alt, or it would take typing", KeyMap.Problem(Change((KeyCommand.CloseTab, "Shift+K"))));
        Assert.AreEqual("close tab: Escape is never a command's key", KeyMap.Problem(Change((KeyCommand.CloseTab, "Escape"))));
        Assert.AreEqual("close tab: Ctrl+Shift+T is already new tab", KeyMap.Problem(Change((KeyCommand.CloseTab, "Ctrl+Shift+T"))));
        Assert.AreEqual("copy: Ctrl+Shift+T is already new tab", KeyMap.Problem(Change((KeyCommand.FileCopy, "Ctrl+Shift+T"))));
        Assert.AreEqual("copy: F2 is already rename", KeyMap.Problem(Change((KeyCommand.FileCopy, "F2"))));
        Assert.AreEqual("close tab: F5 is already copy in the file tab", KeyMap.Problem(Change((KeyCommand.CloseTab, "F5"))));
        Assert.IsNull(KeyMap.Problem(Change((KeyCommand.DrawerEdit, "F5"))), "the drawer and the file tab may share a key");
        Assert.IsNull(KeyMap.Problem(Change((KeyCommand.FileReload, "Delete"))), "a plain key that types nothing is fine in the file tab");
        Assert.AreEqual("read again: needs Ctrl or Alt, or it would take typing", KeyMap.Problem(Change((KeyCommand.FileReload, "A"))));
        Assert.IsNull(KeyMap.Problem(Change((KeyCommand.Paste, "Shift+Insert"), (KeyCommand.PasteAlso, "Ctrl+Shift+V"))), "a swap");
        Assert.IsNull(KeyMap.Problem(Change((KeyCommand.Sessions, "Ctrl+Shift+O"))));
        Assert.IsNull(KeyMap.Problem(Change((KeyCommand.GoToTab, "Ctrl"))), "go to tab with Ctrl and a digit");
        Assert.IsNotNull(KeyMap.Problem(Change((KeyCommand.GoToTab, "Shift"))), "Shift and a digit types");
        Assert.AreEqual("Ctrl+1…9", KeyMap.Read(new Dictionary<string, string> { ["goToTab"] = "Ctrl" }).Text(KeyCommand.GoToTab));
        Assert.AreEqual(
            "go to tab 1–9: Ctrl+5 is already zoom back",
            KeyMap.Problem(Change((KeyCommand.ZoomReset, "Ctrl+5"), (KeyCommand.GoToTab, "Ctrl"))),
            "Ctrl+5 for zoom back and Ctrl with a digit for the tabs clash");

        // No key is always allowed and clashes with nothing; Backspace alone is never a key.
        Assert.IsNull(KeyMap.Problem(new Dictionary<KeyCommand, KeyChord> { [KeyCommand.Sessions] = KeyChord.None }), "the drawer without a key");
        Assert.IsNull(
            KeyMap.Problem(new Dictionary<KeyCommand, KeyChord> { [KeyCommand.Sessions] = KeyChord.None, [KeyCommand.CloseTab] = KeyChord.None }),
            "two commands without a key do not clash");
        Assert.IsNull(KeyMap.Problem(new Dictionary<KeyCommand, KeyChord> { [KeyCommand.GoToTab] = KeyChord.None }), "go to tab without a key");
        Assert.AreEqual("copy: Backspace is never a command's key", KeyMap.Problem(Change((KeyCommand.FileCopy, "Backspace"))));
        Assert.IsNull(KeyMap.Problem(Change((KeyCommand.Settings, "Ctrl+Shift+S"))), "a key for a command that had none");
        Assert.AreEqual("settings: Ctrl+Shift+T is already new tab", KeyMap.Problem(Change((KeyCommand.Settings, "Ctrl+Shift+T"))));
        Assert.AreEqual("settings: needs Ctrl or Alt, or it would take typing", KeyMap.Problem(Change((KeyCommand.Settings, "S"))));
    }
}
