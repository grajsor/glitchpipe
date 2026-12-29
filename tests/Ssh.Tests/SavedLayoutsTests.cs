using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// <c>layouts.json</c> (spec 2026-12-11): named copies of the restart record,
/// in the shape <c>tabs.json</c> already has. No UI is involved.
/// </summary>
[TestClass]
public sealed class SavedLayoutsTests
{
    private string _directory = string.Empty;
    private string _path = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-layouts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "layouts.json");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The temp directory is the OS's to clean.
        }
    }

    [TestMethod]
    public void A_profile_import_adds_replaces_and_stops_at_50()
    {
        var store = new SavedLayouts(_path);
        var web = new LastTabsFile([LastTab.OfSession("web")], null, 0);
        for (int i = 1; i <= 48; i++)
        {
            store.Save(new SavedLayout($"l{i:00}", web));
        }

        store.Save(new SavedLayout("work", web));
        var incoming = new List<SavedLayout>
        {
            new("work", new LastTabsFile([LastTab.OfSession("db")], null, 0)),
            new("l01", web),
            new("a", web),
            new("b", web),
        };

        LayoutImportPlan plan = store.PlanImport(incoming);
        Assert.AreEqual("b", string.Join(",", plan.Skipped));
        Assert.AreEqual("work", string.Join(",", plan.Replaced));
        Assert.AreEqual("a", string.Join(",", plan.Added));
        Assert.IsFalse(plan.TooLarge);

        LayoutImportPlan imported = store.Import(incoming);
        CollectionAssert.AreEqual(plan.Added.ToArray(), imported.Added.ToArray());
        CollectionAssert.AreEqual(plan.Replaced.ToArray(), imported.Replaced.ToArray());
        CollectionAssert.AreEqual(plan.Skipped.ToArray(), imported.Skipped.ToArray());
        Assert.AreEqual(plan.TooLarge, imported.TooLarge);

        IReadOnlyList<SavedLayout> after = new SavedLayouts(_path).Read();
        Assert.AreEqual(50, after.Count);
        Assert.AreEqual("db", after.Single(layout => layout.Name == "work").Tabs.Tabs.Single().Session);

        // The same layout from a profile, which holds no places, does not take the places here away.
        var placed = new SavedLayouts(Path.Combine(_directory, "placed.json"));
        SavedLayout both = SavedLayout.OfWindows("both", new LastWindowsFile([new LastWindow(web, new WindowPlacement(10, 20, 1000, 700, false))], 0));
        placed.Save(both);
        Assert.AreEqual(0, placed.Import([both.WithoutPlaces()]).Replaced.Count, "only the places differ");
        Assert.AreEqual(10, placed.Read().Single().Windows!.Windows[0].Placement!.Left, "the place stays");
    }

    [TestMethod]
    public void A_profile_import_too_large_writes_nothing()
    {
        var store = new SavedLayouts(_path);
        store.Save(new SavedLayout("work", new LastTabsFile([LastTab.OfSession("web")], null, 0)));
        byte[] before = File.ReadAllBytes(_path);
        LastTab tab = LastTab.OfTarget("someone@a-rather-long-host-name.example.com", false);
        var big = new SavedLayout("big", new LastTabsFile([.. Enumerable.Repeat(tab, 20_000)], null, 0));

        Assert.IsTrue(store.PlanImport([big]).TooLarge);
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() => store.Import([big]));
        Assert.AreEqual("the layouts would be larger than layouts.json can be", error.Message);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(_path));
    }

    [TestMethod]
    public void Null_layouts_and_null_tabs_are_skipped_or_kept_in_place()
    {
        File.WriteAllText(_path, """{"version":1,"layouts":[null,{"name":"pair","tabs":[null,{"session":"s"}],"layout":{"tabs":[0,1],"front":1},"keyboard":1}]}""");
        SavedLayout layout = new SavedLayouts(_path).Read().Single();
        Assert.AreEqual("pair", layout.Name, "the null layout is skipped");
        Assert.AreEqual(2, layout.Tabs.Tabs.Count, "the null tab keeps its place");
        Assert.AreEqual(LastTab.Missing, layout.Tabs.Tabs[0]);
        Assert.AreEqual("s", layout.Tabs.Tabs[1].Session, "index 1 still names the tab it was written for");
    }

    [TestMethod]
    public void Save_replace_rename_delete_and_read_back()
    {
        var store = new SavedLayouts(_path);
        Assert.AreEqual(0, store.Read().Count, "no file is no layouts");
        Assert.AreEqual("layout 1", store.NextName());
        LastTabsFile two = new([LastTab.OfSession("a"), LastTab.OfSession("a") with { Duplicate = true }, LastTab.OfTarget("u@h", rdp: false), LastTab.OfLocal()],
            new LayoutRecord("columns", [0.4, 0.6], [new LayoutRecord(null, null, null, [0, 1], 1), new LayoutRecord(null, null, null, [2], 2)], null, null), 2);
        store.Save(new SavedLayout("pair", two));
        SavedLayout read = new SavedLayouts(_path).Read().Single();
        Assert.AreEqual("pair", read.Name);
        Assert.AreEqual("a|a|u@h|", string.Join('|', read.Tabs.Tabs.Select(tab => tab.Session.Length > 0 ? tab.Session : tab.Target)));
        Assert.IsTrue(read.Tabs.Tabs[1].Duplicate, "a Duplicate stays marked");
        Assert.AreEqual("local", read.Tabs.Tabs[3].Protocol, "an unsaved local tab comes back as local");
        Assert.AreEqual(0.4, read.Tabs.Layout!.Sizes![0], 1e-9, "the sizes come back");
        Assert.AreEqual(2, read.Tabs.Keyboard, "the keyboard tab comes back");
        Assert.AreEqual("layout 1", store.NextName(), "pair does not take a number");
        Assert.IsNull(read.Windows, "a layout from before has no windows");

        // In a file of its own: the counts below are pair's file.
        string windowsPath = Path.Combine(_directory, "windows.json");
        var windows = new SavedLayouts(windowsPath);
        LastTab copy(string name) => LastTab.OfSession(name) with { Duplicate = true };
        var first = new LastWindow(new LastTabsFile([copy("late"), copy("gone"), LastTab.OfSession("a")], null, 2), new WindowPlacement(10, 20, 1000, 700, false));
        var second = new LastWindow(new LastTabsFile([LastTab.OfSession("late"), copy("a")], null, 1), new WindowPlacement(1200, 30, 900, 600, true));
        windows.Save(SavedLayout.OfWindows("both", new LastWindowsFile([first, second], 1)));
        windows.SessionRenamed("late", "later");
        SavedLayout both = new SavedLayouts(windowsPath).Read().Single();
        Assert.AreEqual("later*|gone*|a/later|a*", Names(both.Windows!), "every window comes back, and a rename reaches each");
        Assert.AreEqual("later*|gone*|a", string.Join('|', both.Tabs.Tabs.Select(Name)), "the outer tabs are the first window's, for older versions");
        Assert.AreEqual((1, 1200.0, true), (both.Windows!.Active, both.Windows.Windows[1].Placement!.Left, both.Windows.Windows[1].Placement!.Maximized), "the one in front and the places");
        Assert.AreEqual("later*||a/later|a*", Names(both.ToOpen()!), "only a Duplicate whose original is nowhere in the layout is left out, and its place stays");
        Assert.IsTrue(both.WithoutPlaces().Windows!.Windows.All(window => window.Placement is null), "a profile holds no places");

        store.Save(new SavedLayout("PAIR", new LastTabsFile([LastTab.OfSession("b")], null, 0)));
        Assert.AreEqual("PAIR:b", string.Join(',', store.Read().Select(l => $"{l.Name}:{l.Tabs.Tabs[0].Session}")), "the same name, case ignored, replaces");
        store.Rename("PAIR", "quad");
        Assert.IsTrue(store.Contains("Quad") && !store.Contains("pair"), "renamed");
        Assert.ThrowsExactly<ArgumentException>(() => store.Save(new SavedLayout("  ", two)), "an empty name is refused");
        Assert.AreEqual(SavedLayouts.NameRule, SavedLayouts.NameError(new string('x', 41)));
        Assert.AreEqual(SavedLayouts.NameRule, SavedLayouts.NameError("a\tb"));
        Assert.IsNull(SavedLayouts.NameError(" layout 1 "), "a name is trimmed");
        for (int i = 0; i < 49; i++)
        {
            store.Save(new SavedLayout($"l{i}", two));
        }

        Assert.AreEqual(50, store.Read().Count);
        Assert.AreEqual(SavedLayouts.FullMessage, Assert.ThrowsExactly<InvalidOperationException>(() => store.Save(new SavedLayout("one more", two))).Message);
        store.Save(new SavedLayout("quad", two)); // replacing at 50 is allowed
        store.Delete("quad");
        Assert.IsFalse(store.Contains("quad"), "deleted");

        File.WriteAllText(_path, "{ not json");
        Assert.AreEqual(0, new SavedLayouts(_path).Read().Count, "an unreadable file is no layouts");
        store.Save(new SavedLayout("fresh", two));
        Assert.AreEqual("{ not json", File.ReadAllText(_path + ".bad"), "the bad file is kept aside before the save");
        Assert.AreEqual("fresh", new SavedLayouts(_path).Read().Single().Name);

        // A write that fails says so: the folder itself as the file cannot be written.
        var blocked = new SavedLayouts(_directory);
        Exception? failed = null;
        try
        {
            blocked.Save(new SavedLayout("nowhere", two));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failed = ex;
        }

        Assert.IsNotNull(failed, "a save that writes nothing throws, so the drawer can say so");
        static string Name(LastTab tab) => tab.Duplicate ? tab.Session + "*" : tab.Session;
        static string Names(LastWindowsFile file) => string.Join('/', file.Windows.Select(window => string.Join('|', window.Tabs.Tabs.Select(Name))));
    }
}
