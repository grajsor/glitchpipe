using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace Ssh.App;

public partial class MainWindow : Window
{
    private const string MaximizeGlyphData = "M1,1 L9,1 L9,9 L1,9 Z";
    private const string RestoreGlyphData = "M3,1 L9,1 L9,7 M1,3 L7,3 L7,9 L1,9 Z";

    private readonly Overlay _drawer;
    private readonly SessionDrawer _drawerContent;
    private SessionView? _active;
    private Action? _onConfirm;
    private bool _closeConfirmed;
    private bool _sessionsOpen;
    private bool _settingsOpen;

    /// <summary>
    /// Every pill title's width, set from <see cref="TabStripLayout.TitleWidth"/>
    /// whenever the strip's width or the pills change (PLAN.md 7).
    /// </summary>
    public static readonly DependencyProperty PillTitleWidthProperty = DependencyProperty.Register(
        nameof(PillTitleWidth),
        typeof(double),
        typeof(MainWindow),
        new PropertyMetadata(TabStripLayout.MaxTitle));

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        _ = new TabStripDrag(TabStrip, MoveTab);
        TabStrip.LayoutUpdated += (_, _) => UpdateStripLayout();
        _drawerContent = new SessionDrawer();
        _drawer = new Overlay(this, ContentArea, _drawerContent, OverlayKind.Drawer)
        {
            Shortcuts = HandleAppKey,
            KeepOpenOn = IsInsideDrawerButton,
        };
        _drawer.Closed += OnDrawerClosed;
        _drawerContent.OpenRequested += OpenSaved;
        _drawerContent.OpenInNewTabRequested += OpenSavedInNewTab;
        _drawerContent.EditRequested += EditSaved;
        _drawerContent.NewSessionRequested += NewSessionHere;
        SessionsPage.CloseRequested += () => CloseSessionsPage();
        SessionsPage.OpenRequested += OpenSavedSession;
        SettingsPage.CloseRequested += () => SelectTab(_active is not null && Tabs.Contains(_active) ? _active : Tabs[^1]);
        SettingsPage.Saved += () =>
        {
            foreach (SessionView tab in Tabs)
            {
                tab.SettingsChanged();
            }
        };
        Loaded += async (_, _) => await OpenStartupTabsAsync();
    }

    // ---------------------------------------------------------------- drawer

    private void DrawerButton_Click(object sender, RoutedEventArgs e) => ToggleDrawer();

    /// <summary>The drawer's button and <c>Ctrl+Shift+O</c> toggle it (PLAN.md 4.2).</summary>
    private void ToggleDrawer()
    {
        if (_drawer.IsOpen)
        {
            _drawer.Close();
            return;
        }

        if (_sessionsOpen && !CloseSessionsPage())
        {
            return; // the page asked about unsaved edits and kept them
        }

        HideSettingsPage();
        _drawerContent.Reload();
        _drawer.Open();
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
    }

    /// <summary>
    /// A new tab made by `+`, `Ctrl+Shift+T`, app start or closing the last tab
    /// opens the drawer as a launcher when there are saved sessions (PLAN.md 7);
    /// otherwise the form's host field has the focus.
    /// </summary>
    private void OpenDrawerLauncher(SessionView view)
    {
        _drawerContent.Reload();
        if (!_drawerContent.HasSessions)
        {
            // Deferred: a tab never shown before has not been laid out yet.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, view.FocusTarget);
            return;
        }

        _drawer.Open();
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
    }

    private void OpenSaved(SavedSession session)
    {
        CloseDrawer();
        OpenSavedSession(session);
    }

    private void OpenSavedInNewTab(SavedSession session)
    {
        CloseDrawer();
        OpenInNewTab(session);
    }

    /// <summary>Edit fills the active tab when it is a new one, else a new tab; it does not connect.</summary>
    private void EditSaved(SavedSession session)
    {
        CloseDrawer();
        SessionView? view = _active is { IsNewTab: true } ? _active : AddTab();
        view?.EditSavedSession(session);
    }

    /// <summary>New Session fills the active tab when it is a new one, else a new tab, in the drawer's folder.</summary>
    private void NewSessionHere(string folder)
    {
        CloseDrawer();
        SessionView? view = _active is { IsNewTab: true } ? _active : AddTab();
        view?.StartNewSession(folder);
    }

    /// <summary>Closing drawer never changes a session; the keyboard goes back to the tab.</summary>
    private void OnDrawerClosed()
    {
        SetDrawerOpen(false);
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    private void CloseDrawer()
    {
        if (_drawer.IsOpen)
        {
            _drawer.Close();
        }
    }

    private void SetDrawerOpen(bool open)
    {
        DrawerButton.Tag = open ? "on" : "off";
        AutomationProperties.SetItemStatus(DrawerButton, open ? "on" : "off");
    }

    /// <summary>A press on the drawer's button toggles the drawer itself rather than light-dismissing it.</summary>
    private bool IsInsideDrawerButton(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, DrawerButton))
            {
                return true;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    public double PillTitleWidth
    {
        get => (double)GetValue(PillTitleWidthProperty);
        private set => SetValue(PillTitleWidthProperty, value);
    }

    /// <summary>
    /// Sizes the pill titles to the strip: they shrink evenly down to
    /// <see cref="TabStripLayout.MinTitle"/>, then the strip scrolls and
    /// <c>+</c> stays pinned at its right end (PLAN.md 7).
    /// </summary>
    private void UpdateStripLayout()
    {
        double available = StripArea.ActualWidth;
        if (available <= 0)
        {
            return;
        }


        double plus = NewTabButton.ActualWidth + NewTabButton.Margin.Left + NewTabButton.Margin.Right;
        if (plus <= 0)
        {
            plus = NewTabButton.DesiredSize.Width;
        }

        double forPills = Math.Max(0, available - plus);
        if (Math.Abs(TabStripScroller.MaxWidth - forPills) > 0.5)
        {
            TabStripScroller.MaxWidth = forPills;
        }

        var chrome = new List<double>(TabInfos.Count);
        foreach (TabInfo info in TabInfos)
        {
            if (TabStrip.ItemContainerGenerator.ContainerFromItem(info) is not FrameworkElement container ||
                FirstText(container) is not { } title ||
                container.ActualWidth <= 0 ||
                title.ActualWidth <= 0)
            {
                return; // not laid out yet: the next pass has the widths
            }

            chrome.Add(Math.Max(0, container.ActualWidth - title.ActualWidth));
        }

        double width = TabStripLayout.TitleWidth(forPills, chrome);
        if (Math.Abs(PillTitleWidth - width) > 0.01)
        {
            PillTitleWidth = width;
        }
    }

    /// <summary>The first text in a pill: its title (the badge's text comes after it).</summary>
    private static TextBlock? FirstText(DependencyObject parent)
    {
        if (parent is TextBlock text)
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

    private void TabStripScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer scroller && e.Delta != 0 && scroller.ScrollableWidth > 0)
        {
            scroller.ScrollToHorizontalOffset(
                Math.Clamp(scroller.HorizontalOffset - e.Delta, 0, scroller.ScrollableWidth));
            e.Handled = true;
        }
    }

    /// <summary>Scrolls the active tab's pill into view (PLAN.md 7: the wheel and a selection scroll).</summary>
    private void BringPillIntoView(SessionView view)
    {
        TabInfo? info = TabInfos.FirstOrDefault(candidate => ReferenceEquals(candidate.View, view));
        if (info is null)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (TabStrip.ItemContainerGenerator.ContainerFromItem(info) is FrameworkElement container)
            {
                container.BringIntoView();
            }
        });
    }

    /// <summary>
    /// Sessions marked "connect at startup" open in their own tabs, in folder
    /// and name order, and connect; a tab that needs the user asks in place
    /// and the next one carries on (PLAN.md 3.6). Without any, one new tab.
    /// </summary>
    private async Task OpenStartupTabsAsync()
    {
        List<SavedSession> startup = [.. new SavedSessionStore().Load().Sessions
            .Where(session => session.Startup)
            .OrderBy(session => session.Folder.Length == 0 ? 0 : 1)
            .ThenBy(session => session.Folder, StringComparer.OrdinalIgnoreCase)
            .ThenBy(session => session.Name, StringComparer.OrdinalIgnoreCase)];
        if (startup.Count == 0)
        {
            AddTab(focusTarget: true, launcher: true);
            return;
        }

        foreach (SavedSession session in startup)
        {
            if (AddTab() is { } view)
            {
                await view.OpenSavedSessionAsync(session);
            }
        }

        SelectTab(Tabs[0]);
    }

    public ObservableCollection<SessionView> Tabs { get; } = [];

    public ObservableCollection<TabInfo> TabInfos { get; } = [];

    /// <summary>Null when the sessions page has unsaved edits the user kept.</summary>
    private SessionView? AddTab(bool focusTarget = false, bool launcher = false)
    {
        CloseDrawer();
        if (_sessionsOpen && !CloseSessionsPage(() => AddTab(focusTarget, launcher)))
        {
            return null;
        }

        var view = new SessionView();
        Tabs.Add(view);
        TabInfos.Add(new TabInfo(view));
        TabHostsGrid.Children.Add(view);
        SelectTab(view);

        if (launcher)
        {
            OpenDrawerLauncher(view);
        }
        else if (focusTarget)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, view.FocusTarget);
        }

        return view;
    }

    private void SelectTab(SessionView view)
    {
        CloseDrawer();
        if (_sessionsOpen && !CloseSessionsPage(() => SelectTab(view)))
        {
            return;
        }

        HideSettingsPage();
        foreach (SessionView tab in Tabs)
        {
            tab.IsActive = ReferenceEquals(tab, view);
            tab.Visibility = tab.IsActive ? Visibility.Visible : Visibility.Collapsed;
        }

        _active = view;
        view.RefreshFocus();
        BringPillIntoView(view);
    }

    private void CycleTab(int delta)
    {
        if (Tabs.Count < 2 || _active is null)
        {
            return;
        }

        int index = Tabs.IndexOf(_active);
        int next = (index + delta + Tabs.Count) % Tabs.Count;
        SelectTab(Tabs[next]);
    }

    /// <summary>
    /// The window's own order follows the pills: closing, <c>Ctrl+Tab</c> and
    /// <c>Alt+1…9</c> all go by <see cref="Tabs"/> (PLAN.md 7). The active tab
    /// stays active, and only the order changes.
    /// </summary>
    private void MoveTab(int from, int to)
    {
        if (from == to)
        {
            return;
        }

        Tabs.Move(from, to);
        TabInfos.Move(from, to);
    }

    /// <summary>
    /// Closes a tab, asking first when it is connected. The last tab is
    /// replaced by a fresh one (<see cref="RemoveTab"/>): only the window's own
    /// close quits the app, as in SecureCRT.
    /// </summary>
    private void CloseTab(SessionView view)
    {
        if (view.IsConnected)
        {
            Ask("close this session?", "Close", () => RemoveTab(view));
            return;
        }

        RemoveTab(view);
    }

    private void RemoveTab(SessionView view)
    {
        CloseDrawer();
        int index = Tabs.IndexOf(view);
        if (index < 0)
        {
            return;
        }

        Tabs.Remove(view);
        TabInfos.Remove(TabInfos.First(info => ReferenceEquals(info.View, view)));
        TabHostsGrid.Children.Remove(view);
        view.DisposeSession();

        if (Tabs.Count == 0)
        {
            AddTab(focusTarget: true, launcher: true);
            return;
        }

        SelectTab(Tabs[Math.Min(index, Tabs.Count - 1)]);
    }

    /// <summary>
    /// Asks a question in the header bar instead of a system dialog.
    /// <paramref name="onYes"/> runs only for the action button; Cancel (the
    /// default, and Escape) drops it. A new question replaces a pending one.
    /// </summary>
    public void Ask(string question, string yes, Action onYes)
    {
        _onConfirm = onYes;
        ConfirmText.Text = question;
        ConfirmYesButton.Content = yes;
        ConfirmBar.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ConfirmCancelButton.Focus());
    }

    private void ConfirmYes_Click(object sender, RoutedEventArgs e)
    {
        Action? onYes = _onConfirm;
        HideConfirm();
        onYes?.Invoke();
    }

    private void ConfirmCancel_Click(object sender, RoutedEventArgs e)
    {
        HideConfirm();
        if (!_sessionsOpen)
        {
            _active?.RefreshFocus();
        }
    }

    private void HideConfirm()
    {
        _onConfirm = null;
        ConfirmBar.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- tabs

    private void TabPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TabInfo info })
        {
            SelectTab(info.View);
        }
    }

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

    private void NewTab_Click(object sender, RoutedEventArgs e) => AddTab(focusTarget: true, launcher: true);

    // ------------------------------------------------------------- sessions page

    private void SessionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sessionsOpen)
        {
            _ = CloseSessionsPage();
        }
        else
        {
            OpenSessionsPage();
        }
    }

    private async void OpenSavedSession(SavedSession session)
    {
        if (_sessionsOpen && !CloseSessionsPage(() => OpenSavedSession(session)))
        {
            return;
        }

        if ((_active is { IsNewTab: true } ? _active : AddTab()) is not { } view)
        {
            return;
        }

        SelectTab(view);
        await view.OpenSavedSessionAsync(session);
    }

    private async void OpenInNewTab(SavedSession session)
    {
        if (AddTab() is { } view)
        {
            await view.OpenSavedSessionAsync(session);
        }
    }


    // ------------------------------------------------------------- settings page

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsOpen)
        {
            SelectTab(_active is not null && Tabs.Contains(_active) ? _active : Tabs[^1]);
        }
        else
        {
            OpenSettingsPage();
        }
    }

    private void OpenSettingsPage()
    {
        CloseDrawer();
        if (_sessionsOpen && !CloseSessionsPage(OpenSettingsPage))
        {
            return;
        }

        _settingsOpen = true;
        SettingsPage.Visibility = Visibility.Visible;
        TabHostsGrid.Visibility = Visibility.Collapsed;
        foreach (SessionView tab in Tabs)
        {
            tab.IsActive = false;
            tab.Visibility = Visibility.Collapsed;
        }

        SettingsButton.Tag = "on";
        AutomationProperties.SetItemStatus(SettingsButton, "on");
        SettingsPage.Open();
    }

    /// <summary>Unsaved changes on the page are dropped; Save is the only way in.</summary>
    private void HideSettingsPage()
    {
        if (!_settingsOpen)
        {
            return;
        }

        _settingsOpen = false;
        SettingsPage.Visibility = Visibility.Collapsed;
        TabHostsGrid.Visibility = Visibility.Visible;
        SettingsButton.Tag = "off";
        AutomationProperties.SetItemStatus(SettingsButton, "off");
    }

    private void OpenSessionsPage()
    {
        CloseDrawer();
        HideSettingsPage();
        _sessionsOpen = true;
        SessionsPage.Visibility = Visibility.Visible;
        TabHostsGrid.Visibility = Visibility.Collapsed;
        foreach (SessionView tab in Tabs)
        {
            tab.IsActive = false;
            tab.Visibility = Visibility.Collapsed;
        }

        SessionsButton.Tag = "on";
        AutomationProperties.SetItemStatus(SessionsButton, "on");
        SessionsPage.Open();
    }

    /// <summary>
    /// False while the page asks about unsaved changes; its Save or Discard
    /// Changes then closes it and runs <paramref name="then"/>.
    /// </summary>
    private bool CloseSessionsPage(Action? then = null)
    {
        if (!_sessionsOpen)
        {
            return true;
        }

        if (!SessionsPage.TryLeave(() =>
            {
                if (CloseSessionsPage())
                {
                    then?.Invoke();
                }
            }))
        {
            return false;
        }

        _sessionsOpen = false;
        SessionsPage.Visibility = Visibility.Collapsed;
        TabHostsGrid.Visibility = Visibility.Visible;
        SessionsButton.Tag = "off";
        AutomationProperties.SetItemStatus(SessionsButton, "off");
        if (_active is not null && Tabs.Contains(_active))
        {
            SelectTab(_active);
        }
        else if (Tabs.Count > 0)
        {
            SelectTab(Tabs[^1]);
        }

        return true;
    }

    private static SessionView? ViewFromMenu(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        if (item.Parent is ContextMenu { PlacementTarget: FrameworkElement target } &&
            target.DataContext is TabInfo fromTarget)
        {
            return fromTarget.View;
        }

        return (item.DataContext as TabInfo)?.View;
    }

    private void CloseTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is { } view)
        {
            CloseTab(view);
        }
    }

    private async void DuplicateTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is not { } view)
        {
            return;
        }

        // A copy connects like the original: same target, auth, key and
        // terminal type (a password tab waits for its password).
        SavedSession? settings = view.DuplicateSettings();
        if (AddTab(focusTarget: settings is null) is { } copy && settings is not null)
        {
            await copy.OpenSavedSessionAsync(settings);
        }
    }

    // ------------------------------------------------------------- keyboard

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) => HandleAppKey(e);

    /// <summary>
    /// The app's own keys (PLAN.md 6, 7); false when the key belongs to whatever
    /// has the focus. The drawer's popup calls this too, so the shortcuts keep
    /// working while it holds the keyboard.
    /// </summary>
    private bool HandleAppKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ConfirmBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            ConfirmCancel_Click(this, e);
            return true;
        }

        // Alt+1…9 picks that tab, as SecureCRT; the keys are the app's even
        // without such a tab, so they never reach the remote as Esc+digit.
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.System && e.SystemKey is >= Key.D1 and <= Key.D9)
        {
            int index = e.SystemKey - Key.D1;
            if (index < Tabs.Count)
            {
                SelectTab(Tabs[index]);
            }

            e.Handled = true;
            return true;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (!ctrl)
        {
            return false;
        }

        if (e.Key == Key.Tab)
        {
            CycleTab(shift ? -1 : 1);
            e.Handled = true;
            return true;
        }

        if (shift && e.Key == Key.T)
        {
            AddTab(focusTarget: true, launcher: true);
            e.Handled = true;
            return true;
        }

        if (shift && e.Key == Key.W && _active is not null)
        {
            CloseTab(_active);
            e.Handled = true;
            return true;
        }

        if (shift && e.Key == Key.O)
        {
            ToggleDrawer();
            e.Handled = true;
            return true;
        }

        return false;
    }

    // -------------------------------------------------------------- caption

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2 && !IsInsideButton(e.OriginalSource))
        {
            ToggleMaximize();
        }
    }

    private static bool IsInsideButton(object source)
    {
        DependencyObject? current = source as DependencyObject;
        while (current is not null)
        {
            if (current is Button)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseCaption_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        Root.Margin = maximized ? new Thickness(8) : new Thickness(0);
        MaximizeGlyph.Data = Geometry.Parse(maximized ? RestoreGlyphData : MaximizeGlyphData);
        string name = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeButton, name);
        MaximizeButton.ToolTip = name;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CloseDrawer();
        if (_sessionsOpen && !SessionsPage.TryLeave(Close))
        {
            e.Cancel = true;
            return;
        }

        int connected = Tabs.Count(tab => tab.IsConnected);
        if (connected > 0 && !_closeConfirmed)
        {
            e.Cancel = true;
            Ask(
                connected == 1 ? "1 session open · close it?" : $"{connected} sessions open · close all?",
                connected == 1 ? "Close" : "Close All",
                () =>
                {
                    _closeConfirmed = true;
                    Close();
                });
            return;
        }

        foreach (SessionView tab in Tabs.ToArray())
        {
            tab.DisposeSession();
        }
    }
}
