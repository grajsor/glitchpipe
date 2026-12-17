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
    }

    private static string Names(LastTabsFile file) => string.Join('|', file.Tabs.Select(tab => tab.Duplicate ? tab.Session + "*" : tab.Session));
}
