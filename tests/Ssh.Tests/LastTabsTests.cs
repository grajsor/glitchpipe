using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>tabs.json version 3 (PLAN.md 3.6, 7.2).</summary>
[TestClass]
public sealed class LastTabsTests
{
    [TestMethod]
    public void Version_3_keeps_every_window_and_the_version_2_fields()
    {
        var first = new LastWindow(new LastTabsFile([LastTab.OfSession("a"), LastTab.OfSession("a") with { Duplicate = true }], null, 1), new WindowPlacement(10, 20, 1000, 700, false));
        var second = new LastWindow(new LastTabsFile([LastTab.OfTarget("u@h", rdp: true)], null, 0), new WindowPlacement(1200, 30, 900, 600, true));
        string json = LastTabs.Serialize(new LastWindowsFile([first, second], 1));
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.AreEqual(3, root.GetProperty("version").GetInt32(), "version 3");
        Assert.AreEqual("a|a", string.Join('|', root.GetProperty("tabs").EnumerateArray().Select(tab => tab.GetProperty("session").GetString())), "the version 2 fields hold the first window");
        Assert.AreEqual(1, root.GetProperty("keyboard").GetInt32(), "and its keyboard tab");
        Assert.AreEqual(2, root.GetProperty("windows").GetArrayLength(), "every window");
        LastWindowsFile read = LastTabs.Parse(json);
        Assert.AreEqual(1, read.Active, "the window active last");
        Assert.AreEqual("a|a*", Names(read.Windows[0].Tabs), "the first window's tabs");
        Assert.AreEqual("u@h rdp", $"{read.Windows[1].Tabs.Tabs[0].Target} {read.Windows[1].Tabs.Tabs[0].Protocol}", "the second window's tab");
        Assert.AreEqual(new WindowPlacement(1200, 30, 900, 600, true), read.Windows[1].Placement, "the second window's placement");
        LastWindowsFile old = LastTabs.Parse("""{"version":2,"tabs":[{"session":"x"}],"keyboard":0}""");
        Assert.AreEqual(1, old.Windows.Count, "version 2 reads as one window");
        Assert.IsNull(old.Windows[0].Placement, "with no placement of its own");
        Assert.AreEqual(0, LastTabs.Parse(json.Replace("\"active\": 1", "\"active\": 5", StringComparison.Ordinal)).Active, "an active index past the windows is the first");

        // A typed tab comes back the way it was connected, and never with a password in the file.
        SavedSession bastion = new() { Name = "bastion", Host = "b", User = "u" };
        SavedSession typed = new() { Host = "10.0.0.5", User = "me", Jump = "bastion", Auth = SavedSessionAuth.Password };
        SavedSession? again = Reopened(LastTab.OfTyped(typed)!, bastion);
        Assert.AreEqual("me@10.0.0.5 bastion Password", $"{again?.Target} {again?.Jump} {again?.Auth}", "through its jump host, not directly");
        SavedSession rdp = new() { Host = "win", User = "me", Protocol = SessionProtocol.Rdp, Auth = SavedSessionAuth.Password, Rdp = new RdpSettings { Clipboard = false } };
        Assert.IsFalse(Reopened(LastTab.OfTyped(rdp)!, bastion)!.Rdp.Clipboard, "a clipboard turned off stays off");
        Assert.AreEqual("@h", LastTab.OfTyped(new SavedSession { Host = "h", User = "me:secret" })?.Target, "a password typed with the user is not written");
        Assert.IsNull(LastTab.OfTyped(typed with { Jump = string.Empty, Proxy = "http://me:secret@proxy:8080" }), "nor a proxy's");
    }

    /// <summary>The session <paramref name="tab"/> connects with after a write and a read of the file.</summary>
    private static SavedSession? Reopened(LastTab tab, SavedSession saved) =>
        LastTabs.Parse(LastTabs.Serialize(new LastWindowsFile([new LastWindow(new LastTabsFile([tab], null, 0), null)], 0)))
            .Windows[0].Tabs.Tabs[0].ToSession([saved], out _);

    private static string Names(LastTabsFile file) => string.Join('|', file.Tabs.Select(tab => tab.Duplicate ? tab.Session + "*" : tab.Session));
}
