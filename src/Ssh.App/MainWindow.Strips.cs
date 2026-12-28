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
    /// True while a pass is queued. It sizes each strip's titles from that strip's width, and a strip scrolls once its
    /// pills cannot fit at the minimum (PLAN.md 7).
    /// </summary>
    private bool _stripLayoutPending;
    private int _stripLayoutRetries;

    /// <summary>Caps the passes for a strip not yet laid out.</summary>
    private const int MaxStripLayoutRetries = 10;

    /// <summary>Asks for a pass when a tab is added, removed or moved, or a size, title or font changes.</summary>
    private void RequestStripLayout()
    {
        _stripLayoutRetries = 0;
        QueueStripLayout();
    }

    /// <summary>A pill that never gets a width would requeue for ever, so retries are capped.</summary>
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

    private IEnumerable<GroupStrip> AllStrips() =>
        Layout.Groups.Select(group => _strips.TryGetValue(group, out GroupStrip? strip) ? strip : null).OfType<GroupStrip>();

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
    /// Arrows show only while titles cannot fit at <see cref="TabStripLayout.MinTitle"/>; <c>+</c> and the tab menu
    /// never scroll (PLAN.md 7).
    /// </summary>
    private static StripFit LayoutStrip(GroupStrip strip, double available)
    {
        if (available <= 0)
        {
            return StripFit.NotYet;
        }

        // This room is the same with or without arrows. Otherwise each state picks the other and the strip re-lays out
        // ~100 times a second. + follows the pills, so it is not their room. Margins count, or the edge cuts + off.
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

            // A scrolling title is arranged at natural width, so measure the clipping box, not the text.
            chrome.Add(Math.Max(0, container.ActualWidth - TitleBoxWidth(title)));
        }

        // A couple of pixels of rounding must not make it scroll (PLAN.md 7).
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

        if (scrolls)
        {
            ShowArrows(strip); // a tab moved or got another name: neither scrolls
        }

        return StripFit.Fits;
    }

    private static double MarginOf(Button button) => button.Margin.Left + button.Margin.Right;

    /// <summary>
    /// Found by id: the question mark is also a TextBlock and comes first, and a zero-width "title" would keep the
    /// strip re-laying out.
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
    /// At its end an arrow is dimmed (Tag and ItemStatus "end") but still enabled: a disabled button passes clicks to
    /// the header, whose double-click maximizes. Else it has the colour of what the pills out of sight on its side
    /// want: "asks" is Warn, "bell" is Acc (PLAN.md 7).
    /// </summary>
    private static void ShowArrows(GroupStrip strip)
    {
        double from = strip.Scroller.HorizontalOffset;
        double to = from + strip.Scroller.ViewportWidth;
        var left = new List<(string Title, string Wants)>();
        var right = new List<(string Title, string Wants)>();
        foreach (TabInfo info in strip.Infos)
        {
            if (WantsOf(info.View) is { } wants &&
                strip.Items.ItemContainerGenerator.ContainerFromItem(info) is FrameworkElement { IsLoaded: true } pill)
            {
                // The mark is what must be in sight: 10 px wide, 10 px from the pill's edge, 8 more after a colour.
                double at = pill.TranslatePoint(new Point(info.View.HasColour ? 18 : 10, 0), strip.Items).X;
                if (at < from - 0.5)
                {
                    left.Add((info.View.TabTitle, wants));
                }
                else if (at + 10 > to + 0.5)
                {
                    right.Add((info.View.TabTitle, wants));
                }
            }
        }

        Show(strip.Left, from <= 0.5, left, "scroll the tabs left");
        Show(strip.Right, from >= strip.Scroller.ScrollableWidth - 0.5, right, "scroll the tabs right");

        static void Show(Button arrow, bool atEnd, List<(string Title, string Wants)> hidden, string tip)
        {
            string state = atEnd ? "end" : hidden.Count == 0 ? string.Empty : hidden.Exists(tab => tab.Wants != "bell") ? "asks" : "bell";
            arrow.Tag = state;
            arrow.ToolTip = string.Join('\n', hidden.Select(tab => $"{tab.Title} · {tab.Wants}").Prepend(tip));
            AutomationProperties.SetItemStatus(arrow, state);
        }
    }

    /// <summary>What a tab's mark says when the user should look at it; null for a quiet tab or one with new output only.</summary>
    private static string? WantsOf(IAppTab tab) =>
        tab.ShowsAsksMark || tab.ShowsQuestionMark ? "asks"
        : tab.ShowsFailedMark ? "not saved"
        : tab is SessionView { ServerSilent: true } ? "no answer"
        : tab.ShowsBellMark ? "bell"
        : null;

    private void ShowArrowsFor(IAppTab tab)
    {
        if (TryGroupOf(tab) is { } group && _strips.TryGetValue(group, out GroupStrip? strip) && strip.Left.IsVisible)
        {
            ShowArrows(strip);
        }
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

    /// <summary>The first strip has the single strip's ids; others are <c>group n tabs</c>.</summary>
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

    /// <summary>No bottom line: the header has none (SCREENS.md 7.1).</summary>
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

            // Only as wide as its pills, or the ScrollViewer keeps the title bar beside them from dragging the window.
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        scroller.PreviewMouseWheel += StripWheel;

        Button left = StripArrow("M4,0 L0,4 L4,8", "scroll the tabs left");
        left.Click += (_, _) => scroller.ScrollToHorizontalOffset(Math.Max(0, scroller.HorizontalOffset - TabScrollStep));

        Button right = StripArrow("M0,0 L4,4 L0,8", "scroll the tabs right");
        right.Click += (_, _) => scroller.ScrollToHorizontalOffset(Math.Min(scroller.ScrollableWidth, scroller.HorizontalOffset + TabScrollStep));

        AutomationProperties.SetName(left, "Scroll tabs left");
        AutomationProperties.SetName(right, "Scroll tabs right");

        // After the arrows while the pills overflow, so it never scrolls away (PLAN.md 7).
        var plus = new Button
        {
            Style = (Style)FindResource("HeaderButton"),
            Content = "+",
            ToolTip = NewTabTip(),
        };
        WindowChrome.SetIsHitTestVisibleInChrome(plus, true);
        AutomationProperties.SetName(plus, "New tab");
        plus.Click += (_, _) => NewTabIn(group);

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

        var strip = new GroupStrip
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
        scroller.ScrollChanged += (_, _) =>
        {
            ShowArrows(strip);
            RequestQuestionCardPlacement();
        };
        return strip;
    }

    /// <summary>The glyph takes the button's foreground, so dimming and hover show (PLAN.md 7).</summary>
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
    /// Puts each segment over its group's columns, 4 px short on the right, within the bar's room. One under
    /// <see cref="MinTitleSegment"/> moves left, so a pill always shows; segments never overlap (PLAN.md 7).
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

    private void TabPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TabInfo info })
        {
            SelectTab(info.View);
        }
    }

    /// <summary>
    /// The pill takes the keyboard first, as with the menu key, or a terminal or command line would get the menu's
    /// keys. The menu's Closed gives it back.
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

    /// <summary>The saved sessions changed, so every tab takes its session's colour, title and terminal colours.</summary>
    internal static void RefreshColours()
    {
        // One read, shared with the drawer.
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
