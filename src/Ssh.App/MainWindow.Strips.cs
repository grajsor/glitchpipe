using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// The tab strips and their pills: building them, the widths of pills and titles, the arrows, and presses on a pill.
public partial class MainWindow
{
    /// <summary>
    /// Gives every strip one pass in the layout burst: each pill's title is
    /// sized from its own strip (PLAN.md 7, one strip per group), and a strip
    /// scrolls, with its own ‹ ›, once its pills cannot fit at the minimum.
    /// </summary>
    private bool _stripLayoutPending;
    private int _stripLayoutRetries;

    /// <summary>How many "not laid out yet" passes one strip layout may queue (V15).</summary>
    private const int MaxStripLayoutRetries = 10;

    /// <summary>An event (a tab added, removed or moved, a resize, a title, the font) asks for a pass.</summary>
    private void RequestStripLayout()
    {
        _stripLayoutRetries = 0;
        QueueStripLayout();
    }

    /// <summary>
    /// One more pass for a strip that was not laid out yet. A pill that never gets
    /// a width would re-queue itself for ever, so the retries since the last
    /// complete pass are capped (V15).
    /// </summary>
    private void RetryStripLayout()
    {
        if (_stripLayoutRetries >= MaxStripLayoutRetries)
        {
            return;
        }

        _stripLayoutRetries++;
        QueueStripLayout();
    }

    private void QueueStripLayout()
    {
        if (_stripLayoutPending)
        {
            return;
        }

        _stripLayoutPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _stripLayoutPending = false;
            LayoutGroups();
            UpdateStrips();
        });
    }

    /// <summary>The strips on screen: the top row's in the title bar, the rest in their groups.</summary>
    private IEnumerable<GroupStrip> AllStrips() =>
        Layout.Groups.Select(group => _strips.TryGetValue(group, out GroupStrip? strip) ? strip : null).OfType<GroupStrip>();

    /// <summary>One pass over every strip: sizes its titles and decides its arrows.</summary>
    private void UpdateStrips()
    {
        int retried = 0;
        foreach (GroupStrip strip in AllStrips())
        {
            if (LayoutStrip(strip, Math.Max(0, strip.Width)) == StripFit.NotYet)
            {
                retried++;
            }
        }

        if (retried > 0)
        {
            RetryStripLayout();
            return;
        }

        _stripLayoutRetries = 0;
    }

    private enum StripFit
    {
        Fits,
        NotYet,
    }

    /// <summary>
    /// Sizes one strip's pill titles and shows its arrows only while they cannot
    /// fit at <see cref="TabStripLayout.MinTitle"/>; <c>+</c> and the tab menu
    /// never scroll (PLAN.md 7).
    /// </summary>
    private static StripFit LayoutStrip(GroupStrip strip, double available)
    {
        if (available <= 0)
        {
            return StripFit.NotYet;
        }

        // The room the pills would have without the arrows. It is the same in
        // both arrow states, so the arrows' own visibility cannot change the
        // decision that shows them (VM run 265: the two states each chose the
        // other and the strip re-laid itself out ~100 times a second).
        // + always follows the pills (4 px after them), so it is not room for pills.
        // Each button's own margin counts too, or the strip's edge cuts + off.
        double arrowSpace = strip.Left.Width + MarginOf(strip.Left) + strip.Right.Width + MarginOf(strip.Right);
        double plus = (strip.Plus.ActualWidth > 0 ? strip.Plus.ActualWidth : strip.Plus.Width) + MarginOf(strip.Plus);
        double withoutArrows = Math.Max(0, available - plus - 4);

        var chrome = new List<double>(strip.Infos.Count);
        foreach (TabInfo info in strip.Infos)
        {
            if (strip.Items.ItemContainerGenerator.ContainerFromItem(info) is not FrameworkElement container ||
                FirstText(container) is not { } title ||
                container.ActualWidth <= 0 ||
                title.ActualWidth <= 0)
            {
                return StripFit.NotYet;
            }

            // While a title scrolls it is arranged at its natural width
            // inside the clipping box; the pill's chrome is what the box
            // (not the overflowing text) leaves of the pill.
            chrome.Add(Math.Max(0, container.ActualWidth - TitleBoxWidth(title)));
        }

        // The arrows show only while the titles cannot fit at MinTitle
        // (PLAN.md 7): below that the pills fill the space they are given, and a
        // couple of pixels of rounding were enough to make "scrollable" true.
        bool scrolls = TabStripLayout.Overflows(withoutArrows, chrome);
        Visibility arrows = scrolls ? Visibility.Visible : Visibility.Collapsed;
        if (strip.Left.Visibility != arrows)
        {
            strip.Left.Visibility = arrows;
            strip.Right.Visibility = arrows;
        }

        double forPills = scrolls ? Math.Max(0, withoutArrows - arrowSpace) : withoutArrows;
        if (Math.Abs(strip.Scroller.MaxWidth - forPills) > 0.5)
        {
            strip.Scroller.MaxWidth = forPills;
        }

        double titleWidth = TabStripLayout.TitleWidth(
            forPills,
            chrome,
            AppSettings.Current.TabTitle == TabTitleMode.NameShellTitle ? TabStripLayout.MaxShellTitle : TabStripLayout.MaxTitle);
        if (Math.Abs(GetPillTitleWidth(strip.Container) - titleWidth) > 0.01)
        {
            SetPillTitleWidth(strip.Container, titleWidth);
        }

        return StripFit.Fits;
    }

    private static double MarginOf(Button button) => button.Margin.Left + button.Margin.Right;

    /// <summary>
    /// The title text in a pill. It is looked up by its automation id: the
    /// pill's question mark is a TextBlock too and comes before the title, and
    /// a collapsed, empty-width "title" would keep the strip relayouting.
    /// </summary>
    private static TextBlock? FirstText(DependencyObject parent)
    {
        if (parent is TextBlock text &&
            AutomationProperties.GetAutomationId(text) == "TabTitleText")
        {
            return text;
        }

        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int child = 0; child < count; child++)
        {
            if (FirstText(VisualTreeHelper.GetChild(parent, child)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The clipping box around a pill's title: the width the title may use.</summary>
    private static double TitleBoxWidth(TextBlock title)
    {
        DependencyObject? current = VisualTreeHelper.GetParent(title);
        while (current is not null)
        {
            if (current is FrameworkElement { ClipToBounds: true } box)
            {
                return box.ActualWidth;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return title.ActualWidth;
    }

    /// <summary>One press of a scroll arrow moves the tabs this far: a full-width title.</summary>
    private const double TabScrollStep = 120;

    /// <summary>
    /// An arrow at its end is dimmed (Tag "end", ItemStatus "end") but stays
    /// enabled: a disabled button passes its clicks to the header, whose
    /// double-click maximizes the window (the user's look). A press there
    /// scrolls nowhere.
    /// </summary>
    private static void SetArrowAtEnd(Button arrow, bool atEnd)
    {
        string state = atEnd ? "end" : string.Empty;
        arrow.Tag = state;
        AutomationProperties.SetItemStatus(arrow, state);
    }

    /// <summary>The wheel over a strip scrolls it (PLAN.md 7).</summary>
    private static void StripWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer scroller && e.Delta != 0 && scroller.ScrollableWidth > 0)
        {
            scroller.ScrollToHorizontalOffset(
                Math.Clamp(scroller.HorizontalOffset - e.Delta, 0, scroller.ScrollableWidth));
            e.Handled = true;
        }
    }

    /// <summary>Scrolls the active tab's pill into view (PLAN.md 7: the wheel and a selection scroll).</summary>
    private void BringPillIntoView(IAppTab view)
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => PillOf(view)?.BringIntoView());
    }


    /// <summary>One group's strip: its pills, its scroller, its own ‹ › and where it sits.</summary>
    private sealed class GroupStrip
    {
        public required TabGroup<IAppTab> Group { get; init; }

        public required ObservableCollection<TabInfo> Infos { get; init; }

        public required Grid Container { get; init; }

        public required ItemsControl Items { get; init; }

        public required ScrollViewer Scroller { get; init; }

        public required Button Left { get; init; }

        public required Button Right { get; init; }

        /// <summary>True while the strip is a segment in the title bar (its group is in the top row).</summary>
        public bool TitleBar { get; set; }

        /// <summary>The width the strip is given in this pass.</summary>
        public double Width { get; set; }

        public required Button Plus { get; init; }

        public required TabStripDrag Drag { get; init; }

        /// <summary>True while the strip is the first group's (it carries <c>TabStrip</c>).</summary>
        public bool IsFirst { get; set; }

        /// <summary>The group's number in reading order, as its name says.</summary>
        public int Number { get; set; }
    }

    /// <summary>The strip scroller a pill sits in.</summary>
    private ScrollViewer? ScrollerOf(FrameworkElement pill) =>
        _strips.Values.FirstOrDefault(strip => strip.Items.IsAncestorOf(pill))?.Scroller;

    /// <summary>The pill of a tab, in whatever strip it lives in (PLAN.md 7).</summary>
    internal FrameworkElement? PillOf(IAppTab view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (!_infos.TryGetValue(view, out TabInfo? info))
        {
            return null;
        }

        TabGroup<IAppTab>? group = TryGroupOf(view);
        return group is not null && _strips.TryGetValue(group, out GroupStrip? strip)
            ? strip.Items.ItemContainerGenerator.ContainerFromItem(info) as FrameworkElement
            : null;
    }

    /// <summary>
    /// The first group's strip is the one the window always had: <c>TabStrip</c>
    /// and its arrows; every other strip is <c>group n tabs</c> in reading order.
    /// </summary>
    private static void NameStrip(GroupStrip strip, int index)
    {
        bool first = index == 0;
        if (strip.IsFirst == first && strip.Number == index + 1)
        {
            return;
        }

        strip.IsFirst = first;
        strip.Number = index + 1;
        AutomationProperties.SetAutomationId(strip.Scroller, first ? "TabStrip" : "GroupTabStrip");
        AutomationProperties.SetName(strip.Scroller, first ? "tab strip" : $"group {index + 1} tabs");
        AutomationProperties.SetAutomationId(strip.Left, first ? "TabScrollLeft" : "GroupScrollLeft");
        AutomationProperties.SetAutomationId(strip.Right, first ? "TabScrollRight" : "GroupScrollRight");
        AutomationProperties.SetAutomationId(strip.Plus, first ? "NewTabButton" : "GroupNewTabButton");
    }

    /// <summary>One group's strip: its pills, its scroller and its own ‹ › arrows; no bottom line (SCREENS.md 7.1: the header has none).</summary>
    private GroupStrip BuildStrip(TabGroup<IAppTab> group)
    {
        ObservableCollection<TabInfo> infos = new(group.Tabs.Select(InfoOf));
        var items = new ItemsControl
        {
            ItemsSource = infos,
            ItemTemplate = (DataTemplate)FindResource("TabPillTemplate"),
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        items.ItemsPanel = new ItemsPanelTemplate(panel);

        var scroller = new ScrollViewer
        {
            Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = items,

            // As wide as its pills: a ScrollViewer takes the pointer over its
            // whole area, and the title bar beside the pills must drag the window.
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        scroller.PreviewMouseWheel += StripWheel;

        Button left = StripArrow("M4,0 L0,4 L4,8", "scroll the tabs left");
        left.Click += (_, _) => scroller.ScrollToHorizontalOffset(Math.Max(0, scroller.HorizontalOffset - TabScrollStep));

        Button right = StripArrow("M0,0 L4,4 L0,8", "scroll the tabs right");
        right.Click += (_, _) => scroller.ScrollToHorizontalOffset(Math.Min(scroller.ScrollableWidth, scroller.HorizontalOffset + TabScrollStep));

        scroller.ScrollChanged += (_, _) =>
        {
            SetArrowAtEnd(left, scroller.HorizontalOffset <= 0.5);
            SetArrowAtEnd(right, scroller.HorizontalOffset >= scroller.ScrollableWidth - 0.5);
            RequestQuestionCardPlacement();
        };

        AutomationProperties.SetName(left, "Scroll tabs left");
        AutomationProperties.SetName(right, "Scroll tabs right");

        // + right after the pills, as before groups: after the arrows while the
        // pills overflow, so it never scrolls away (PLAN.md 7).
        var plus = new Button
        {
            Style = (Style)FindResource("HeaderButton"),
            Content = "+",
            ToolTip = NewTabTip(),
        };
        WindowChrome.SetIsHitTestVisibleInChrome(plus, true);
        AutomationProperties.SetName(plus, "New tab");
        plus.Click += (_, _) => NewTabIn(group);

        // The pills, then ‹ › and +, then empty room.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 0) };
        buttons.Children.Add(left);
        buttons.Children.Add(right);
        buttons.Children.Add(plus);
        var grid = new Grid { ClipToBounds = true };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(scroller);
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);

        var drag = new TabStripDrag(items, (from, to) => MoveWithinGroup(group, from, to), index => group.Tabs[index], this);
        _drags.Add(drag);

        return new GroupStrip
        {
            Group = group,
            Infos = infos,
            Container = grid,
            Items = items,
            Scroller = scroller,
            Left = left,
            Right = right,
            Plus = plus,
            Drag = drag,
        };
    }

    /// <summary>
    /// A strip's scroll arrow, as the single strip's were: its glyph takes the
    /// button's foreground, so the "end" dimming and the hover show (PLAN.md 7).
    /// </summary>
    private Button StripArrow(string glyph, string tip)
    {
        var path = new System.Windows.Shapes.Path { Data = Geometry.Parse(glyph), StrokeThickness = 1.2 };
        var button = new Button
        {
            Style = (Style)FindResource("HeaderButton"),
            Width = 24,
            Visibility = Visibility.Collapsed,
            ToolTip = tip,
            Content = path,
            Focusable = false, // for the mouse only: the press would take the keyboard from the tab
        };
        _ = path.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = button });
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        return button;
    }

    /// <summary>
    /// A title-bar segment's least width: one pill at its narrowest (about 135
    /// with its marks and ×), ‹ ›, + and their margins, with room to spare.
    /// </summary>
    private const double MinTitleSegment = 260;

    /// <summary>
    /// Puts each top-row segment right over its group's columns, 4 px short of
    /// its right edge, inside the bar's room (after the mark, before the fixed
    /// buttons). A segment the buttons would leave narrower than
    /// <see cref="MinTitleSegment"/> moves left to keep that width, so it can always show a pill;
    /// the segments never overlap (PLAN.md 7).
    /// </summary>
    private static void PlaceTitleSegments(List<(GroupStrip Strip, double Left, double Right)> segments, double usable)
    {
        if (segments.Count == 0)
        {
            return;
        }

        segments.Sort((a, b) => a.Left.CompareTo(b.Left));
        double least = Math.Min(MinTitleSegment, usable / segments.Count);
        double limit = usable;
        for (int i = segments.Count - 1; i >= 0; i--)
        {
            (GroupStrip strip, double left, double right) = segments[i];
            double end = Math.Min(right, limit);
            double start = Math.Max(0, Math.Min(Math.Max(0, left), end - least));
            double width = Math.Max(0, end - start - 4);
            Canvas.SetLeft(strip.Container, start);
            strip.Container.Width = width;
            strip.Width = width;
            limit = start;
        }
    }

    // ---------------------------------------------------------------- tabs

    private void TabPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TabInfo info })
        {
            SelectTab(info.View);
        }
    }

    /// <summary>
    /// The pill has the keyboard before its menu opens, as with the menu key: Windows' keyboard would stay with a
    /// terminal or a command line, which then takes the menu's keys. The menu's Closed gives it back.
    /// </summary>
    private void TabPill_ContextMenuOpening(object sender, ContextMenuEventArgs e) => _ = ((Button)sender).Focus();

    private void TabPill_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle &&
            sender is FrameworkElement { DataContext: TabInfo info })
        {
            e.Handled = true;
            CloseTab(info.View);
        }
    }

    private void TabClose_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // not a click on the pill itself
        if (sender is FrameworkElement { DataContext: TabInfo info })
        {
            CloseTab(info.View);
        }
    }

    /// <summary>The saved sessions changed: every tab of every window takes its session's colour, title and terminal colours from them.</summary>
    internal static void RefreshColours()
    {
        // One read for every tab: the shared reader hands the drawer's own parse on (H-1).
        SavedSessionLoadResult current = SavedSessionStore.Shared.Read();
        foreach (MainWindow window in AppWindows.All)
        {
            foreach (IAppTab tab in window.Tabs)
            {
                // A file tab can outlive its terminal tab, and shows its session's colours all the same.
                (tab as SessionView ?? (tab as FileView)?.Terminal)?.RefreshColour(current);
            }
        }
    }
}
