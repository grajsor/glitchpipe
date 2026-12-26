using System.Windows;

namespace Ssh.App;

/// <summary>Which way a split lays its children out (PLAN.md 7, tab groups).</summary>
public enum SplitDirection
{
    /// <summary>Side by side.</summary>
    Columns,

    /// <summary>Stacked.</summary>
    Rows,
}

/// <summary>Where a dropped tab lands: in a group, or on one of its sides.</summary>
public enum DropSide
{
    Into,
    Left,
    Right,
    Top,
    Bottom,
}

/// <summary>The ready-made shapes the layout picker offers (PLAN.md 7).</summary>
public enum LayoutPreset
{
    OneStrip,
    TwoColumns,
    ThreeColumns,
    TwoRows,
    Grid,
    BigAndTwo,
}

/// <summary>
/// The layout as <c>tabs.json</c> stores it (spec 2026-12-11): a leaf is
/// <c>{ tabs, front }</c> holding tab indexes, a split is
/// <c>{ split, sizes, children }</c>. The record is what a restart reads back.
/// </summary>
public sealed record LayoutRecord(string? Split, double[]? Sizes, LayoutRecord[]? Children, int[]? Tabs, int? Front);

/// <summary>One group: a full tab strip, with its tabs in order and one in front.</summary>
public sealed class TabGroup<TTab> where TTab : class
{
    private readonly List<TTab> _tabs = [];

    internal TabGroup()
    {
    }

    internal TabGroup(TTab tab)
    {
        _tabs.Add(tab);
        Front = tab;
    }

    /// <summary>The group's tabs, in strip order.</summary>
    public IReadOnlyList<TTab> Tabs => _tabs;

    /// <summary>The tab in front: the shown one, and the active one while this group has the keyboard.</summary>
    public TTab? Front { get; internal set; }

    internal List<TTab> Items => _tabs;

    internal void Insert(TTab tab, int index)
    {
        _tabs.Insert(Math.Clamp(index, 0, _tabs.Count), tab);
        Front ??= tab;
    }

    internal void SetFront(TTab? tab) => Front = tab;

    /// <summary>The item if it is in this group, else -1.</summary>
    internal int IndexOf(TTab tab)
    {
        for (int i = 0; i < _tabs.Count; i++)
        {
            if (ReferenceEquals(_tabs[i], tab))
            {
                return i;
            }
        }

        return -1;
    }

    internal bool Remove(TTab tab)
    {
        int index = IndexOf(tab);
        if (index < 0)
        {
            return false;
        }

        _tabs.RemoveAt(index);
        if (ReferenceEquals(Front, tab))
        {
            // The front goes to the tab that took its place, else the last one.
            Front = _tabs.Count > 0 ? _tabs[Math.Min(index, _tabs.Count - 1)] : null;
        }

        return true;
    }
}

/// <summary>One draggable divider between two siblings of a split.</summary>
public sealed record LayoutDivider(object Split, int Index, SplitDirection Direction, Rect Bounds);

/// <summary>
/// The tab-group layout (PLAN.md 7, design 2026-12-11): a tree of splits whose
/// leaves are groups. It computes one rectangle per group — strip included —
/// and holds the rules a drop, a divider drag and a restart follow. No WPF
/// control is involved, so the whole model is unit-tested.
/// </summary>
public sealed class TabLayout<TTab> where TTab : class
{
    /// <summary>The gap between two groups; a divider's hit area.</summary>
    public const double Gap = 6;

    /// <summary>The smallest a group may be, strip included.</summary>
    public const double MinGroupWidth = 200;

    /// <inheritdoc cref="MinGroupWidth"/>
    public const double MinGroupHeight = 140;

    /// <summary>A group strip's height, in the title bar's tab style.</summary>
    public const double StripHeight = 32;

    private readonly List<TabGroup<TTab>> _groups = [];

    private Node _root;

    /// <summary>A layout starts as one empty group: the window as it is today.</summary>
    public TabLayout()
    {
        TabGroup<TTab> group = new();
        _root = new LeafNode(group);
        _groups.Add(group);
    }

    /// <summary>The groups in reading order: left to right, top to bottom.</summary>
    public IReadOnlyList<TabGroup<TTab>> Groups => _groups;

    /// <summary>The group holding <paramref name="tab"/>.</summary>
    public TabGroup<TTab> GroupOf(TTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        foreach (TabGroup<TTab> group in _groups)
        {
            if (group.IndexOf(tab) >= 0)
            {
                return group;
            }
        }

        throw new InvalidOperationException("the tab is not in the layout");
    }

    /// <summary>Add a tab to a group; <paramref name="index"/> null means the end.</summary>
    public void Add(TTab tab, TabGroup<TTab> group, int? index = null)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(group);
        group.Insert(tab, index ?? group.Tabs.Count);
        if (group.Front is null)
        {
            group.SetFront(tab);
        }
    }

    /// <summary>Give a group a different front tab.</summary>
    public void SetFront(TTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        TabGroup<TTab>? group = FindGroup(tab);
        group?.SetFront(tab);
    }

    /// <summary>
    /// Make the layout hold exactly the live tabs: one that is gone is removed,
    /// and one the layout does not hold joins the end of <paramref name="home"/>'s
    /// group (or of the first group when there is no placed home), in
    /// <paramref name="live"/>'s order.
    /// </summary>
    public void Reconcile(IReadOnlyList<TTab> live, TTab? home)
    {
        ArgumentNullException.ThrowIfNull(live);
        HashSet<TTab> alive = new(live);
        List<TTab> gone = _groups.SelectMany(group => group.Tabs).Where(tab => !alive.Contains(tab)).ToList();
        foreach (TTab tab in gone)
        {
            Remove(tab);
        }

        TabGroup<TTab> target = (home is not null ? FindGroup(home) : null) ?? _groups[0];
        foreach (TTab tab in live)
        {
            if (FindGroup(tab) is null)
            {
                Add(tab, target);
            }
        }

        Rebuild();
    }

    /// <summary>Remove a tab; a group left empty goes, a split left with one child collapses.</summary>
    public void Remove(TTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (FindLeaf(tab) is not LeafNode leaf)
        {
            return;
        }

        leaf.Group.Remove(tab);
        if (leaf.Group.Tabs.Count > 0)
        {
            return;
        }

        if (ReferenceEquals(_root, leaf))
        {
            TabGroup<TTab> empty = new();
            _root = new LeafNode(empty);
        }
        else
        {
            SplitNode? parent = FindParent(_root, leaf);
            if (parent is not null)
            {
                int index = parent.Children.IndexOf(leaf);
                parent.Children.RemoveAt(index);
                parent.Sizes.RemoveAt(index);
                Collapse(parent);
            }
        }

        Rebuild();
    }

    /// <summary>Move a tab into a group at <paramref name="index"/> (a drop in the group's strip).</summary>
    public void Move(TTab tab, TabGroup<TTab> target, int index)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(target);
        if (target.IndexOf(tab) >= 0)
        {
            // A reorder names the place the tab ends up in, as the strip's drag does.
            int at = target.IndexOf(tab);
            target.Items.RemoveAt(at);
            target.Insert(tab, index);
            return;
        }

        LeafNode? source = FindLeaf(tab);
        if (source is null)
        {
            return;
        }

        if (FindLeafIn(target) is null)
        {
            // The group left the tree during the drag (its last tab closed):
            // a move into it would lose the tab (vetting C-2).
            return;
        }

        source.Group.Remove(tab);
        if (source.Group.Tabs.Count == 0 && !ReferenceEquals(source.Group, target))
        {
            LeafNode leaf = source;
            if (ReferenceEquals(_root, leaf))
            {
                TabGroup<TTab> empty = new();
                _root = new LeafNode(empty);
            }
            else
            {
                SplitNode? parent = FindParent(_root, leaf);
                if (parent is not null)
                {
                    int at = parent.Children.IndexOf(leaf);
                    parent.Children.RemoveAt(at);
                    parent.Sizes.RemoveAt(at);
                    Collapse(parent);
                }
            }
        }

        target.Insert(tab, index);
        Rebuild();
    }

    /// <summary>
    /// Split <paramref name="tab"/> off <paramref name="target"/> on
    /// <paramref name="side"/>; side must not be <see cref="DropSide.Into"/>.
    /// A side along the parent's direction inserts a sibling and halves the
    /// target's share; a side against it nests a new split there.
    /// </summary>
    public TabGroup<TTab> SplitOff(TTab tab, TabGroup<TTab> target, DropSide side)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(target);
        if (side == DropSide.Into)
        {
            throw new ArgumentOutOfRangeException(nameof(side), "a split needs a side");
        }

        if (FindLeafIn(target) is null)
        {
            // The group left the tree during the drag: a split "beside" it
            // would wipe every other group (vetting C-2).
            return target;
        }

        LeafNode? source = FindLeaf(tab);
        if (source is not null && !ReferenceEquals(source.Group, target))
        {
            source.Group.Remove(tab);
            if (source.Group.Tabs.Count == 0)
            {
                LeafNode emptied = source;
                if (ReferenceEquals(_root, emptied))
                {
                    _root = new LeafNode(new TabGroup<TTab>());
                }
                else
                {
                    SplitNode? parent = FindParent(_root, emptied);
                    if (parent is not null)
                    {
                        int at = parent.Children.IndexOf(emptied);
                        parent.Children.RemoveAt(at);
                        parent.Sizes.RemoveAt(at);
                        Collapse(parent);
                    }
                }
            }
        }
        else
        {
            source?.Group.Remove(tab);
        }

        target.SetFront(target.Front ?? tab);
        TabGroup<TTab> group = new(tab);
        SplitDirection wanted = side is DropSide.Left or DropSide.Right ? SplitDirection.Columns : SplitDirection.Rows;
        bool before = side is DropSide.Left or DropSide.Top;
        LeafNode? targetLeaf = FindLeafIn(target);

        if (targetLeaf is null || target.Tabs.Count == 0)
        {
            // The target group was emptied by the move itself: its rectangle is
            // the new group's, and no empty group is left behind.
            if (targetLeaf is not null)
            {
                Replace(targetLeaf, new LeafNode(group));
                Rebuild();
                return group;
            }

            _root = new LeafNode(group);
            Rebuild();
            return group;
        }

        SplitNode? parentSplit = ReferenceEquals(_root, targetLeaf) ? null : FindParent(_root, targetLeaf);
        if (parentSplit is not null && parentSplit.Direction == wanted)
        {
            int at = parentSplit.Children.IndexOf(targetLeaf);
            double share = parentSplit.Sizes[at];
            parentSplit.Children.Insert(before ? at : at + 1, new LeafNode(group));
            parentSplit.Sizes.Insert(before ? at : at + 1, share / 2);
            parentSplit.Sizes[before ? at + 1 : at] = share / 2;
        }
        else
        {
            SplitNode split = new(wanted);
            split.Children.Add(before ? new LeafNode(group) : targetLeaf);
            split.Children.Add(before ? targetLeaf : new LeafNode(group));
            split.Sizes.Add(0.5);
            split.Sizes.Add(0.5);
            Replace(targetLeaf, split);
        }

        Rebuild();
        return group;
    }

    /// <summary>True when splitting <paramref name="target"/> on <paramref name="side"/> keeps every group usable.</summary>
    public bool CanSplit(TabGroup<TTab> target, DropSide side, Size area)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (side == DropSide.Into)
        {
            return false;
        }

        IReadOnlyDictionary<TabGroup<TTab>, Rect> rects = Arrange(area);
        if (!rects.TryGetValue(target, out Rect rect))
        {
            return false;
        }

        if (side is DropSide.Left or DropSide.Right)
        {
            return (rect.Width - Gap) / 2 >= MinGroupWidth && rect.Height >= MinGroupHeight;
        }

        return (rect.Height - Gap) / 2 >= MinGroupHeight && rect.Width >= MinGroupWidth;
    }

    /// <summary>Every tab back into one strip, in reading order, with <paramref name="front"/> in front.</summary>
    public void Join(TTab front)
    {
        ArgumentNullException.ThrowIfNull(front);
        TabGroup<TTab> joined = new();
        foreach (TabGroup<TTab> group in _groups)
        {
            foreach (TTab tab in group.Tabs)
            {
                joined.Items.Add(tab);
            }
        }

        if (joined.Tabs.Count == 0)
        {
            return;
        }

        joined.SetFront(joined.IndexOf(front) >= 0 ? front : joined.Items[0]);
        _root = new LeafNode(joined);
        Rebuild();
    }

    /// <summary>
    /// Arrange every open tab into a ready-made shape: the keyboard tab takes
    /// the first slot, the rest follow in <paramref name="tabsInOrder"/> order,
    /// extras go into the last slot, and a slot with no tab is not made.
    /// </summary>
    public void Apply(LayoutPreset preset, IReadOnlyList<TTab> tabsInOrder, TTab keyboardTab)
    {
        ArgumentNullException.ThrowIfNull(tabsInOrder);
        ArgumentNullException.ThrowIfNull(keyboardTab);

        Node template = Template(preset);
        List<TabGroup<TTab>> slots = [];
        CollectGroups(template, slots);
        if (slots.Count == 0)
        {
            slots.Add(new TabGroup<TTab>());
        }

        slots[0].Items.Add(keyboardTab);
        slots[0].SetFront(keyboardTab);

        int next = 1;
        foreach (TTab tab in tabsInOrder)
        {
            if (ReferenceEquals(tab, keyboardTab))
            {
                continue;
            }

            TabGroup<TTab> slot = slots[Math.Min(next, slots.Count - 1)];
            slot.Items.Add(tab);
            slot.SetFront(slot.Front ?? tab);
            next++;
        }

        _root = Prune(template) ?? new LeafNode(new TabGroup<TTab>());
        Rebuild();
    }

    /// <summary>One rectangle per group, strip included, with <see cref="Gap"/> between siblings.</summary>
    public IReadOnlyDictionary<TabGroup<TTab>, Rect> Arrange(Size area)
    {
        Dictionary<TabGroup<TTab>, Rect> rects = [];
        ArrangeNode(_root, new Rect(0, 0, Math.Max(0, area.Width), Math.Max(0, area.Height)), rects);
        return rects;
    }

    /// <summary>Every divider between two siblings, its hit area the gap between them.</summary>
    public IReadOnlyList<LayoutDivider> Dividers(Size area)
    {
        List<LayoutDivider> dividers = [];
        CollectDividers(_root, new Rect(0, 0, Math.Max(0, area.Width), Math.Max(0, area.Height)), dividers);
        return dividers;
    }

    /// <summary>
    /// Move one divider by <paramref name="delta"/> pixels, stopping at the
    /// group minimum either side, of every group there when the side is split
    /// itself; returns how far it moved. A side already under the minimum (a
    /// window made smaller) may only grow.
    /// </summary>
    public double DragDivider(LayoutDivider divider, double delta, Size area)
    {
        ArgumentNullException.ThrowIfNull(divider);
        if (divider.Split is not SplitNode split || divider.Index < 0 || divider.Index + 1 >= split.Children.Count)
        {
            return 0;
        }

        Rect rect = RectOf(split, new Rect(0, 0, Math.Max(0, area.Width), Math.Max(0, area.Height)));
        double extent = split.Direction == SplitDirection.Columns ? rect.Width : rect.Height;
        double usable = extent - (Gap * (split.Children.Count - 1));
        if (usable <= 0)
        {
            return 0;
        }

        int index = divider.Index;
        double first = split.Sizes[index] * usable;
        double second = split.Sizes[index + 1] * usable;
        double lowest = Math.Min(0, Least(split.Children[index], split.Direction) - first);
        double highest = Math.Max(0, second - Least(split.Children[index + 1], split.Direction));
        double moved = Math.Clamp(delta, lowest, highest);
        split.Sizes[index] = (first + moved) / usable;
        split.Sizes[index + 1] = (second - moved) / usable;
        return moved;
    }

    /// <summary>The least a node may measure along <paramref name="direction"/> with every group in it at the minimum or more; the shares in it stay.</summary>
    private static double Least(Node node, SplitDirection direction)
    {
        if (node is not SplitNode split)
        {
            return direction == SplitDirection.Columns ? MinGroupWidth : MinGroupHeight;
        }

        return split.Direction == direction
            ? split.Children.Select((child, i) => Least(child, direction) / split.Sizes[i]).Max() + (Gap * (split.Children.Count - 1))
            : split.Children.Max(child => Least(child, direction));
    }

    /// <summary>Make the two sides of <paramref name="divider"/> equal.</summary>
    public void Equalize(LayoutDivider divider)
    {
        ArgumentNullException.ThrowIfNull(divider);
        if (divider.Split is not SplitNode split || divider.Index < 0 || divider.Index + 1 >= split.Children.Count)
        {
            return;
        }

        double half = (split.Sizes[divider.Index] + split.Sizes[divider.Index + 1]) / 2;
        split.Sizes[divider.Index] = half;
        split.Sizes[divider.Index + 1] = half;
    }

    /// <summary>The group next to <paramref name="from"/> in <paramref name="direction"/>, or null.</summary>
    public TabGroup<TTab>? Neighbour(TabGroup<TTab> from, DropSide direction, Size area)
    {
        ArgumentNullException.ThrowIfNull(from);
        if (direction == DropSide.Into)
        {
            return null;
        }

        IReadOnlyDictionary<TabGroup<TTab>, Rect> rects = Arrange(area);
        if (!rects.TryGetValue(from, out Rect source))
        {
            return null;
        }

        TabGroup<TTab>? best = null;
        double bestDistance = double.MaxValue;
        double bestOverlap = 0;
        foreach (TabGroup<TTab> group in _groups)
        {
            if (ReferenceEquals(group, from))
            {
                continue;
            }

            Rect candidate = rects[group];
            double overlap;
            double distance;
            switch (direction)
            {
                case DropSide.Right:
                    distance = candidate.Left - source.Right;
                    overlap = Math.Min(candidate.Bottom, source.Bottom) - Math.Max(candidate.Top, source.Top);
                    break;
                case DropSide.Left:
                    distance = source.Left - candidate.Right;
                    overlap = Math.Min(candidate.Bottom, source.Bottom) - Math.Max(candidate.Top, source.Top);
                    break;
                case DropSide.Bottom:
                    distance = candidate.Top - source.Bottom;
                    overlap = Math.Min(candidate.Right, source.Right) - Math.Max(candidate.Left, source.Left);
                    break;
                default:
                    distance = source.Top - candidate.Bottom;
                    overlap = Math.Min(candidate.Right, source.Right) - Math.Max(candidate.Left, source.Left);
                    break;
            }

            // The nearest group on that side wins; among equally near ones,
            // the one sharing the most edge (a split's columns are all one gap away).
            if (distance < -0.001 || overlap <= 0)
            {
                continue;
            }

            bool nearer = distance < bestDistance - 0.5;
            bool asNear = Math.Abs(distance - bestDistance) <= 0.5;
            if (!nearer && !(asNear && overlap > bestOverlap))
            {
                continue;
            }

            best = group;
            bestDistance = distance;
            bestOverlap = overlap;
        }

        return best;
    }

    /// <summary>
    /// Where a drop at <paramref name="at"/> lands on <paramref name="group"/>:
    /// the strip and the middle are <see cref="DropSide.Into"/>, elsewhere the
    /// nearest edge (by distance over that axis' length) names the side.
    /// </summary>
#pragma warning disable CA1000 // the plan's interface: static helpers answer for the layout type (as FromRecord does)
    public static DropSide DropZone(Rect group, Point at)
    {
        if (group.Width <= 0 || group.Height <= 0)
        {
            return DropSide.Into;
        }

        if (at.Y <= group.Top + StripHeight)
        {
            return DropSide.Into;
        }

        Rect middle = new(
            group.X + (group.Width * 0.25),
            group.Y + (group.Height * 0.25),
            group.Width * 0.5,
            group.Height * 0.5);
        if (middle.Contains(at))
        {
            return DropSide.Into;
        }

        double left = (at.X - group.Left) / group.Width;
        double right = (group.Right - at.X) / group.Width;
        double top = (at.Y - group.Top) / group.Height;
        double bottom = (group.Bottom - at.Y) / group.Height;

        DropSide side = DropSide.Left;
        double nearest = left;
        if (right < nearest)
        {
            nearest = right;
            side = DropSide.Right;
        }

        if (top < nearest)
        {
            nearest = top;
            side = DropSide.Top;
        }

        if (bottom < nearest)
        {
            side = DropSide.Bottom;
        }

        return side;
    }
#pragma warning restore CA1000

    /// <summary>The layout as the record <c>tabs.json</c> keeps, tabs named by <paramref name="indexOf"/>.</summary>
    public LayoutRecord ToRecord(Func<TTab, int> indexOf)
    {
        ArgumentNullException.ThrowIfNull(indexOf);
        return Record(_root, indexOf);
    }

    /// <summary>
    /// Read a recorded layout back. A missing record, or one naming a tab that
    /// is no longer there, gives one strip holding every tab that still exists.
    /// </summary>
#pragma warning disable CA1000 // the plan's interface: a layout is read back as a static factory
    public static TabLayout<TTab> FromRecord(LayoutRecord? record, IReadOnlyList<TTab?> tabsByIndex)
    {
        ArgumentNullException.ThrowIfNull(tabsByIndex);
        TabLayout<TTab> layout = new();
        if (record is null || !IndicesExist(record, tabsByIndex))
        {
            layout.Fill(tabsByIndex);
            return layout;
        }

        Node? root = Build(record, tabsByIndex, []);
        layout._root = (Node?)root ?? new LeafNode(new TabGroup<TTab>());
        if (layout._root is LeafNode leaf && leaf.Group.Tabs.Count == 0)
        {
            layout.Fill(tabsByIndex);
        }

        layout.Rebuild();
        return layout;
    }
#pragma warning restore CA1000

    private void Fill(IReadOnlyList<TTab?> tabsByIndex)
    {
        TabGroup<TTab> group = new();
        foreach (TTab? tab in tabsByIndex)
        {
            if (tab is not null)
            {
                group.Items.Add(tab);
            }
        }

        group.SetFront(group.Items.Count > 0 ? group.Items[0] : null);
        _root = new LeafNode(group);
        _groups.Clear();
        _groups.Add(group);
    }

    // ---- the tree -------------------------------------------------------

    private abstract class Node;

    private sealed class LeafNode(TabGroup<TTab> group) : Node
    {
        public TabGroup<TTab> Group { get; } = group;
    }

    private sealed class SplitNode(SplitDirection direction) : Node
    {
        public SplitDirection Direction { get; } = direction;

        public List<Node> Children { get; } = [];

        public List<double> Sizes { get; } = [];
    }

    private TabGroup<TTab>? FindGroup(TTab tab)
    {
        foreach (TabGroup<TTab> group in _groups)
        {
            if (group.IndexOf(tab) >= 0)
            {
                return group;
            }
        }

        return null;
    }

    private LeafNode? FindLeaf(TTab tab)
    {
        TabGroup<TTab>? group = FindGroup(tab);
        return group is null ? null : FindLeafIn(group);
    }

    private LeafNode? FindLeafIn(TabGroup<TTab> group) => FindLeaf(_root, group);

    private static LeafNode? FindLeaf(Node node, TabGroup<TTab> group)
    {
        if (node is LeafNode leaf)
        {
            return ReferenceEquals(leaf.Group, group) ? leaf : null;
        }

        SplitNode split = (SplitNode)node;
        foreach (Node child in split.Children)
        {
            LeafNode? found = FindLeaf(child, group);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static SplitNode? FindParent(Node node, Node child)
    {
        if (node is SplitNode split)
        {
            foreach (Node candidate in split.Children)
            {
                if (ReferenceEquals(candidate, child))
                {
                    return split;
                }

                SplitNode? found = FindParent(candidate, child);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>Replace <paramref name="leaf"/> in the tree with <paramref name="replacement"/>.</summary>
    private void Replace(Node leaf, Node replacement)
    {
        if (ReferenceEquals(_root, leaf))
        {
            _root = replacement;
            return;
        }

        SplitNode? parent = FindParent(_root, leaf);
        if (parent is null)
        {
            return;
        }

        int index = parent.Children.IndexOf(leaf);
        parent.Children[index] = replacement;
    }

    /// <summary>A split left with one child is replaced by it; with none, by an empty group.</summary>
    private void Collapse(SplitNode split)
    {
        if (split.Children.Count == 1)
        {
            Replace(split, split.Children[0]);
        }
        else if (split.Children.Count == 0)
        {
            Replace(split, new LeafNode(new TabGroup<TTab>()));
        }
    }

    private void Rebuild()
    {
        Normalize(_root);
        _groups.Clear();
        CollectGroups(_root, _groups);
        if (_groups.Count == 0)
        {
            TabGroup<TTab> group = new();
            _root = new LeafNode(group);
            _groups.Add(group);
        }
    }

    private static void CollectGroups(Node node, List<TabGroup<TTab>> into)
    {
        if (node is LeafNode leaf)
        {
            into.Add(leaf.Group);
            return;
        }

        foreach (Node child in ((SplitNode)node).Children)
        {
            CollectGroups(child, into);
        }
    }

    /// <summary>
    /// Every split's sizes sum to one: a removed child's share goes to its
    /// siblings in proportion, and a size that is not a positive number (a
    /// hand-edited record) makes the split's children equal.
    /// </summary>
    private static void Normalize(Node node)
    {
        if (node is not SplitNode split)
        {
            return;
        }

        while (split.Sizes.Count < split.Children.Count)
        {
            split.Sizes.Add(1.0 / split.Children.Count);
        }

        if (split.Sizes.Count > split.Children.Count)
        {
            split.Sizes.RemoveRange(split.Children.Count, split.Sizes.Count - split.Children.Count);
        }

        double sum = 0;
        bool usable = true;
        foreach (double size in split.Sizes)
        {
            usable &= double.IsFinite(size) && size > 0;
            sum += size;
        }

        for (int i = 0; i < split.Sizes.Count; i++)
        {
            split.Sizes[i] = usable && sum > 0 ? split.Sizes[i] / sum : 1.0 / split.Sizes.Count;
        }

        foreach (Node child in split.Children)
        {
            Normalize(child);
        }
    }

    // ---- geometry -------------------------------------------------------

    private static void ArrangeNode(Node node, Rect rect, Dictionary<TabGroup<TTab>, Rect> into)
    {
        if (node is LeafNode leaf)
        {
            into[leaf.Group] = rect;
            return;
        }

        SplitNode split = (SplitNode)node;
        List<Rect> children = ChildRects(split, rect);
        for (int i = 0; i < split.Children.Count; i++)
        {
            ArrangeNode(split.Children[i], children[i], into);
        }
    }

    private static List<Rect> ChildRects(SplitNode split, Rect rect)
    {
        List<Rect> rects = [];
        int count = split.Children.Count;
        bool columns = split.Direction == SplitDirection.Columns;
        double extent = columns ? rect.Width : rect.Height;
        double usable = Math.Max(0, extent - (Gap * (count - 1)));
        double offset = columns ? rect.X : rect.Y;
        for (int i = 0; i < count; i++)
        {
            double share = i < split.Sizes.Count ? split.Sizes[i] : 1.0 / count;
            double length = share * usable;
            rects.Add(columns
                ? new Rect(offset, rect.Y, length, rect.Height)
                : new Rect(rect.X, offset, rect.Width, length));
            offset += length + Gap;
        }

        return rects;
    }

    private static void CollectDividers(Node node, Rect rect, List<LayoutDivider> into)
    {
        if (node is LeafNode)
        {
            return;
        }

        SplitNode split = (SplitNode)node;
        List<Rect> children = ChildRects(split, rect);
        for (int i = 0; i + 1 < children.Count; i++)
        {
            Rect bounds = split.Direction == SplitDirection.Columns
                ? new Rect(children[i].Right, rect.Y, Gap, rect.Height)
                : new Rect(rect.X, children[i].Bottom, rect.Width, Gap);
            into.Add(new LayoutDivider(split, i, split.Direction, bounds));
        }

        for (int i = 0; i < split.Children.Count; i++)
        {
            CollectDividers(split.Children[i], children[i], into);
        }
    }

    /// <summary>The rectangle the split <paramref name="wanted"/> occupies inside <paramref name="rect"/>.</summary>
    private Rect RectOf(Node wanted, Rect rect)
    {
        if (ReferenceEquals(_root, wanted))
        {
            return rect;
        }

        return FindRect(_root, wanted, rect) ?? rect;
    }

    private static Rect? FindRect(Node node, Node wanted, Rect rect)
    {
        if (node is LeafNode)
        {
            return null;
        }

        SplitNode split = (SplitNode)node;
        List<Rect> children = ChildRects(split, rect);
        for (int i = 0; i < split.Children.Count; i++)
        {
            if (ReferenceEquals(split.Children[i], wanted))
            {
                return children[i];
            }

            Rect? found = FindRect(split.Children[i], wanted, children[i]);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    // ---- presets --------------------------------------------------------

    private static Node Template(LayoutPreset preset)
    {
        LeafNode Slot() => new(new TabGroup<TTab>());

        SplitNode Split(SplitDirection direction, params Node[] children)
        {
            SplitNode split = new(direction);
            foreach (Node child in children)
            {
                split.Children.Add(child);
                split.Sizes.Add(1.0 / children.Length);
            }

            return split;
        }

        return preset switch
        {
            LayoutPreset.TwoColumns => Split(SplitDirection.Columns, Slot(), Slot()),
            LayoutPreset.ThreeColumns => Split(SplitDirection.Columns, Slot(), Slot(), Slot()),
            LayoutPreset.TwoRows => Split(SplitDirection.Rows, Slot(), Slot()),
            LayoutPreset.Grid => Split(
                SplitDirection.Rows,
                Split(SplitDirection.Columns, Slot(), Slot()),
                Split(SplitDirection.Columns, Slot(), Slot())),
            LayoutPreset.BigAndTwo => Split(
                SplitDirection.Columns,
                Slot(),
                Split(SplitDirection.Rows, Slot(), Slot())),
            _ => Slot(),
        };
    }

    /// <summary>Drop empty groups; a split left with one child is replaced by it.</summary>
    private static Node? Prune(Node node)
    {
        if (node is LeafNode leaf)
        {
            return leaf.Group.Tabs.Count > 0 ? leaf : null;
        }

        SplitNode split = (SplitNode)node;
        SplitNode kept = new(split.Direction);
        for (int i = 0; i < split.Children.Count; i++)
        {
            Node? child = Prune(split.Children[i]);
            if (child is null)
            {
                continue;
            }

            kept.Children.Add(child);
            kept.Sizes.Add(i < split.Sizes.Count ? split.Sizes[i] : 1.0 / split.Children.Count);
        }

        return kept.Children.Count switch
        {
            0 => null,
            1 => kept.Children[0],
            _ => kept,
        };
    }

    // ---- the record -----------------------------------------------------

    private static LayoutRecord Record(Node node, Func<TTab, int> indexOf)
    {
        if (node is LeafNode leaf)
        {
            // A negative index is a tab the record does not keep (a file tab):
            // it is left out, and a leaf left with nothing is dropped on reading.
            List<int> tabs = [];
            foreach (TTab tab in leaf.Group.Tabs)
            {
                int index = indexOf(tab);
                if (index >= 0)
                {
                    tabs.Add(index);
                }
            }

            int front = leaf.Group.Front is null ? -1 : indexOf(leaf.Group.Front);
            return new LayoutRecord(null, null, null, [.. tabs], tabs.Contains(front) ? front : null);
        }

        SplitNode split = (SplitNode)node;
        LayoutRecord[] children = new LayoutRecord[split.Children.Count];
        for (int i = 0; i < children.Length; i++)
        {
            children[i] = Record(split.Children[i], indexOf);
        }

        return new LayoutRecord(
            split.Direction == SplitDirection.Columns ? "columns" : "rows",
            [.. split.Sizes],
            children,
            null,
            null);
    }

    private static bool IndicesExist(LayoutRecord record, IReadOnlyList<TTab?> tabsByIndex)
    {
        if (record.Tabs is not null)
        {
            foreach (int index in record.Tabs)
            {
                if (index < 0 || index >= tabsByIndex.Count)
                {
                    return false;
                }
            }
        }

        if (record.Children is not null)
        {
            foreach (LayoutRecord? child in record.Children)
            {
                if (child is not null && !IndicesExist(child, tabsByIndex))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static Node? Build(LayoutRecord record, IReadOnlyList<TTab?> tabsByIndex, HashSet<int> placed)
    {
        if (record.Children is null || record.Children.Length == 0)
        {
            if (record.Tabs is null)
            {
                return null;
            }

            TabGroup<TTab> group = new();
            foreach (int index in record.Tabs)
            {
                if (index >= 0 && index < tabsByIndex.Count && tabsByIndex[index] is TTab tab && placed.Add(index))
                {
                    group.Items.Add(tab);
                }
            }

            if (group.Tabs.Count == 0)
            {
                return null;
            }

            TTab? front = record.Front is int at && at >= 0 && at < tabsByIndex.Count ? tabsByIndex[at] : null;
            group.SetFront(front is null || group.IndexOf(front) < 0 ? group.Tabs[0] : front);
            return new LeafNode(group);
        }

        SplitDirection direction = string.Equals(record.Split, "rows", StringComparison.Ordinal)
            ? SplitDirection.Rows
            : SplitDirection.Columns;
        SplitNode split = new(direction);
        for (int i = 0; i < record.Children.Length; i++)
        {
            Node? child = record.Children[i] is { } childRecord ? Build(childRecord, tabsByIndex, placed) : null;
            if (child is null)
            {
                continue;
            }

            split.Children.Add(child);
            split.Sizes.Add(record.Sizes is not null && i < record.Sizes.Length ? record.Sizes[i] : 1.0 / record.Children.Length);
        }

        return split.Children.Count switch
        {
            0 => null,
            1 => split.Children[0],
            _ => split,
        };
    }
}
