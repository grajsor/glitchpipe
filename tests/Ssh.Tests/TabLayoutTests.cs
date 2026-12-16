using System.Text.Json;
using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The tab-group layout model (PLAN.md 7, design 2026-12-11): the tree of
/// splits whose leaves are groups, the rectangles it gives them, the dividers
/// between them, the ready-made shapes and the record a restart reads back.
/// No WPF control is involved.
/// </summary>
[TestClass]
public sealed class TabLayoutTests
{
    private const double Delta = 0.001;

    private static TabLayout<string> LayoutOf(params string[] tabs)
    {
        TabLayout<string> layout = new();
        foreach (string tab in tabs)
        {
            layout.Add(tab, layout.Groups[0]);
        }

        return layout;
    }

    private static int IndexOf(string[] order, string tab)
    {
        for (int i = 0; i < order.Length; i++)
        {
            if (string.Equals(order[i], tab, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [TestMethod]
    public void A_null_child_in_a_recorded_layout_is_skipped()
    {
        LayoutRecord record = JsonSerializer.Deserialize<LayoutRecord>("""{"split":"columns","sizes":[0.5,0.5],"children":[null,{"tabs":[0,1],"front":1}]}""", CamelCase)!;
        TabLayout<string> layout = TabLayout<string>.FromRecord(record, ["a", "b"]);
        Assert.AreEqual(1, layout.Groups.Count, "the null child is skipped; its sibling is the layout");
        AssertTabs(["a", "b"], layout.Groups[0]);
        Assert.AreEqual("b", layout.Groups[0].Front, "the sibling's recorded front comes back");
    }

    private static void AssertTabs(IReadOnlyList<string> expected, TabGroup<string> group)
    {
        Assert.AreEqual(expected.Count, group.Tabs.Count, "tab count of [" + string.Join(",", group.Tabs) + "]");
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.AreEqual(expected[i], group.Tabs[i], "tab " + i);
        }
    }

    private static void AssertRect(Rect expected, Rect actual, string what)
    {
        Assert.AreEqual(expected.X, actual.X, Delta, what + ".X");
        Assert.AreEqual(expected.Y, actual.Y, Delta, what + ".Y");
        Assert.AreEqual(expected.Width, actual.Width, Delta, what + ".Width");
        Assert.AreEqual(expected.Height, actual.Height, Delta, what + ".Height");
    }

    private static void AssertSizes(double[] expected, double[]? actual, string what)
    {
        Assert.IsNotNull(actual, what + " sizes");
        Assert.AreEqual(expected.Length, actual.Length, what + " size count");
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.AreEqual(expected[i], actual[i], Delta, what + " size " + i);
        }
    }

    [TestMethod]
    public void Groups_split_join_and_take_presets()
    {
        TabLayout<string> layout = LayoutOf("a", "b", "c", "d");
        string[] order = ["a", "b", "c", "d"];
        Assert.AreEqual(1, layout.Groups.Count, "a new layout holds one group");

        TabGroup<string> first = layout.Groups[0];
        TabGroup<string> d = layout.SplitOff("d", first, DropSide.Right);

        Assert.AreEqual(2, layout.Groups.Count, "splitting d off right makes a second group");
        AssertTabs(["a", "b", "c"], layout.Groups[0]);
        AssertTabs(["d"], layout.Groups[1]);

        LayoutRecord split = layout.ToRecord(tab => IndexOf(order, tab));
        Assert.AreEqual("columns", split.Split, "the two groups sit side by side");
        AssertSizes([0.5, 0.5], split.Sizes, "the split halves its area");
        Assert.AreEqual(2, split.Children!.Length);

        TabGroup<string> c = layout.SplitOff("c", d, DropSide.Bottom);

        Assert.AreEqual(3, layout.Groups.Count, "splitting c off below d nests a rows split");
        AssertTabs(["a", "b"], layout.Groups[0]);
        AssertTabs(["d"], layout.Groups[1]);
        AssertTabs(["c"], layout.Groups[2]);
        Assert.AreEqual(c, layout.GroupOf("c"));
        Assert.AreEqual(d, layout.GroupOf("d"));

        split = layout.ToRecord(tab => IndexOf(order, tab));
        Assert.AreEqual("columns", split.Split, "the outer split is still columns");
        LayoutRecord rows = split.Children![1];
        Assert.AreEqual("rows", rows.Split, "d and c are stacked");
        AssertSizes([0.5, 0.5], rows.Sizes, "the rows split halves its area");
        Assert.AreEqual(IndexOf(order, "d"), rows.Children![0].Tabs![0], "d is the top row");
        Assert.AreEqual(IndexOf(order, "c"), rows.Children[1].Tabs![0], "c is the bottom row");

        layout.Remove("c");

        Assert.AreEqual(2, layout.Groups.Count, "removing the last tab of a group removes the group");
        split = layout.ToRecord(tab => IndexOf(order, tab));
        Assert.AreEqual(IndexOf(order, "d"), split.Children![1].Tabs![0], "a split left with one child is replaced by it");

        layout.Join("d");

        Assert.AreEqual(1, layout.Groups.Count, "joining puts every tab back in one group");
        AssertTabs(["a", "b", "d"], layout.Groups[0]);
        Assert.AreEqual("d", layout.Groups[0].Front, "the joined group's front is the tab it was asked to front");

        layout.Apply(LayoutPreset.Grid, ["a", "b", "c"], "c");

        Assert.AreEqual(3, layout.Groups.Count, "three tabs in a grid make three groups");
        AssertTabs(["c"], layout.Groups[0]);
        AssertTabs(["a"], layout.Groups[1]);
        AssertTabs(["b"], layout.Groups[2]);
        Assert.AreEqual("c", layout.Groups[0].Front, "the keyboard tab takes the first slot");
        Assert.AreEqual("b", layout.Groups[2].Front, "the bottom row is one group");

        layout.Apply(LayoutPreset.BigAndTwo, ["a", "b", "c", "d", "e"], "a");

        Assert.AreEqual(3, layout.Groups.Count, "one big slot and two small ones");
        AssertTabs(["a"], layout.Groups[0]);
        AssertTabs(["b"], layout.Groups[1]);
        AssertTabs(["c", "d", "e"], layout.Groups[2]);
        Assert.AreEqual("c", layout.Groups[2].Front, "the first extra tab fronts the last slot");

        // A shape with an unmade slot, and a closed column, leave no blank space:
        // the shares that are left fill the area.
        Size area = new(1000, 600);
        layout.Apply(LayoutPreset.ThreeColumns, ["a", "b"], "a");
        Assert.AreEqual(497, layout.Arrange(area)[layout.GroupOf("b")].Width, Delta, "two tabs in three columns fill the width");
        layout.Apply(LayoutPreset.ThreeColumns, ["a", "b", "c"], "a");
        layout.Remove("b");
        Assert.AreEqual(503, layout.Arrange(area)[layout.GroupOf("c")].X, Delta, "a closed column's share goes to the others");
        Assert.AreEqual(497, layout.Arrange(area)[layout.GroupOf("c")].Width, Delta, "the columns left fill the width");

        // A group that left the tree during a drag is refused: the split and
        // the move change nothing (vetting C-2).
        TabLayout<string> guarded = LayoutOf("a", "b", "c");
        TabGroup<string> gone = guarded.SplitOff("c", guarded.Groups[0], DropSide.Right);
        guarded.Remove("c");
        guarded.SplitOff("b", gone, DropSide.Right);
        Assert.AreEqual(2, guarded.Groups[0].Tabs.Count, "a split onto a group that is gone changes nothing");
        AssertTabs(["a", "b"], guarded.Groups[0]);
        guarded.Move("b", gone, 0);
        Assert.AreEqual(2, guarded.Groups[0].Tabs.Count, "a move into a group that is gone changes nothing");
        AssertTabs(["a", "b"], guarded.Groups[0]);
        Assert.AreEqual(1, guarded.Groups.Count, "neither a split nor a move adds a group");

        // A damaged record that lists one index twice places the tab once
        // (vetting C-4).
        TabLayout<string> once = TabLayout<string>.FromRecord(new LayoutRecord(null, null, null, [1, 1], 1), ["a", "b"]);
        Assert.AreEqual(1, once.Groups[0].Tabs.Count, "a repeated index places the tab once");
        AssertTabs(["b"], once.Groups[0]);
    }

    [TestMethod]
    public void Rectangles_neighbours_and_drop_zones()
    {
        Size area = new(1000, 600);
        TabLayout<string> layout = LayoutOf("a", "b", "c");
        layout.SplitOff("c", layout.Groups[0], DropSide.Right);
        layout.SplitOff("b", layout.GroupOf("c"), DropSide.Top);

        IReadOnlyDictionary<TabGroup<string>, Rect> rects = layout.Arrange(area);
        TabGroup<string> a = layout.GroupOf("a");
        TabGroup<string> b = layout.GroupOf("b");
        TabGroup<string> c = layout.GroupOf("c");

        AssertRect(new Rect(0, 0, 497, 600), rects[a], "a");
        AssertRect(new Rect(503, 0, 497, 297), rects[b], "b");
        AssertRect(new Rect(503, 303, 497, 297), rects[c], "c");

        Assert.AreEqual(b, layout.Neighbour(a, DropSide.Right, area), "right of a is b");
        Assert.AreEqual(a, layout.Neighbour(c, DropSide.Left, area), "left of c is a");
        Assert.IsNull(layout.Neighbour(a, DropSide.Left, area), "nothing is left of a");

        // The nearest group wins over a farther one that shares more edge.
        TabLayout<string> four = LayoutOf("p", "q", "r", "s");
        four.SplitOff("s", four.Groups[0], DropSide.Right);
        four.SplitOff("q", four.GroupOf("p"), DropSide.Right);
        four.SplitOff("r", four.GroupOf("q"), DropSide.Bottom);
        Assert.AreEqual(four.GroupOf("q"), four.Neighbour(four.GroupOf("p"), DropSide.Right, area), "right of p is the stacked pair, not s beyond it");

        // A divider whose sides are both under the minimum (a window made
        // smaller) does not move, and does not fail.
        TabLayout<string> narrow = LayoutOf("x", "y");
        narrow.SplitOff("y", narrow.Groups[0], DropSide.Right);
        Size small = new(300, 600);
        Assert.AreEqual(0, narrow.DragDivider(narrow.Dividers(small)[0], 50, small), Delta, "a divider between two too-small groups stays");

        LayoutDivider between = layout.Dividers(area).Single(divider => divider.Direction == SplitDirection.Columns);
        Assert.AreEqual(497, between.Bounds.Left, Delta, "the divider sits in the gap between the columns");
        Assert.AreEqual(TabLayout<string>.Gap, between.Bounds.Width, Delta, "the divider's hit area is the gap");

        layout.DragDivider(between, -400, area);

        rects = layout.Arrange(area);
        Assert.AreEqual(TabLayout<string>.MinGroupWidth, rects[a].Width, Delta, "a divider drag stops at the group minimum");
        Assert.AreEqual(206, rects[b].X, Delta, "b moves with the divider");
        Assert.IsFalse(layout.CanSplit(a, DropSide.Right, area), "a group at the minimum cannot be split again");

        Assert.AreEqual(DropSide.Into, TabLayout<string>.DropZone(new Rect(0, 0, 400, 300), new Point(200, 10)), "the top 32 px is the strip, a drop into the group");
        Assert.AreEqual(DropSide.Into, TabLayout<string>.DropZone(new Rect(0, 0, 400, 300), new Point(200, 150)), "the middle is a drop into the group");
        Assert.AreEqual(DropSide.Right, TabLayout<string>.DropZone(new Rect(0, 0, 400, 300), new Point(390, 150)), "near the right edge is a drop on that side");
        Assert.AreEqual(DropSide.Bottom, TabLayout<string>.DropZone(new Rect(0, 0, 400, 300), new Point(200, 290)), "near the bottom edge is a drop on that side");
    }

    [TestMethod]
    public void The_layout_round_trips_through_its_record()
    {
        string[] order = ["a", "b", "c", "d"];
        LayoutRecord record = new(
            "columns",
            [0.3, 0.7],
            [
                new LayoutRecord(null, null, null, [0], 0),
                new LayoutRecord(
                    "rows",
                    [0.5, 0.5],
                    [
                        new LayoutRecord(null, null, null, [1], 1),
                        // c is in front of the pair but not first in it, so the front is a value the record has to carry.
                        new LayoutRecord(null, null, null, [3, 2], 2),
                    ],
                    null,
                    null),
            ],
            null,
            null);

        TabLayout<string> layout = TabLayout<string>.FromRecord(record, ["a", "b", "c", "d"]);

        Assert.AreEqual(3, layout.Groups.Count, "two slotted groups and one pair");
        AssertTabs(["a"], layout.Groups[0]);
        AssertTabs(["b"], layout.Groups[1]);
        AssertTabs(["d", "c"], layout.Groups[2]);
        Assert.AreEqual("a", layout.Groups[0].Front);
        Assert.AreEqual("b", layout.Groups[1].Front);
        Assert.AreEqual("c", layout.Groups[2].Front, "the recorded front tab comes back in front");

        Size area = new(1000, 600);
        Assert.AreEqual(0.3 * 994, layout.Arrange(area)[layout.GroupOf("a")].Width, Delta, "the recorded sizes come back");

        JsonSerializerOptions options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        LayoutRecord written = layout.ToRecord(tab => IndexOf(order, tab));
        string json = JsonSerializer.Serialize(written, options);
        LayoutRecord read = JsonSerializer.Deserialize<LayoutRecord>(json, options)!;
        TabLayout<string> roundTripped = TabLayout<string>.FromRecord(read, ["a", "b", "c", "d"]);

        Assert.AreEqual(layout.Groups.Count, roundTripped.Groups.Count, "the same groups come back");
        for (int i = 0; i < layout.Groups.Count; i++)
        {
            AssertTabs([.. layout.Groups[i].Tabs], roundTripped.Groups[i]);
            Assert.AreEqual(layout.Groups[i].Front, roundTripped.Groups[i].Front, "front of group " + i);
        }

        LayoutRecord? writtenAgain = roundTripped.ToRecord(tab => IndexOf(order, tab));
        AssertSizes(written.Sizes!, writtenAgain.Sizes, "the outer split");
        AssertSizes(written.Children![1].Sizes!, writtenAgain.Children![1].Sizes, "the rows split");
        Assert.AreEqual(0.7 * 994, roundTripped.Arrange(area)[roundTripped.GroupOf("c")].Width, Delta, "the recorded 0.7 share comes back");

        TabLayout<string> empty = TabLayout<string>.FromRecord(null, ["a", "b"]);
        Assert.AreEqual(1, empty.Groups.Count, "no record is one strip");
        AssertTabs(["a", "b"], empty.Groups[0]);

        LayoutRecord missing = new(null, null, null, [0, 5], 0);
        TabLayout<string> kept = TabLayout<string>.FromRecord(missing, ["a", "b"]);
        Assert.AreEqual(1, kept.Groups.Count, "a record naming a missing tab falls back to one strip");
        AssertTabs(["a", "b"], kept.Groups[0]);

        // A start adds a tab the record never named (a new connect-at-startup
        // session) and loses one (its session was deleted): every live tab is placed.
        TabLayout<string> grown = TabLayout<string>.FromRecord(record, ["a", "b", "c", "d", "e"]);
        grown.Reconcile(["a", "b", "c", "e"], home: "c");
        Assert.AreEqual(3, grown.Groups.Count, "the recorded groups stay");
        AssertTabs(["c", "e"], grown.GroupOf("c"));   // d left, e joined c's group at the end
        Assert.IsTrue(grown.Groups.All(g => !g.Tabs.Contains("d")), "a tab that is gone is not placed");
        TabLayout<string> homeless = TabLayout<string>.FromRecord(record, ["a", "b", "c", "d", "e"]);
        homeless.Reconcile(["a", "b", "c", "d", "e"], home: null);
        CollectionAssert.Contains(homeless.Groups[0].Tabs.ToList(), "e", "with no keyboard tab, the first group");
    }
}
