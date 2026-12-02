using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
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
    private ModalDialog? _settingsDialog;
    private Overlay? _forwardsCard;
    private ForwardsCard? _forwardsContent;
    private SettingsPage? _settingsContent;
    private Overlay? _importSheet;
    private ImportSheet? _importContent;
    private Overlay? _exportSheet;
    private ExportSheet? _exportContent;
    private SessionView? _active;
    private SessionView? _pendingView;
    private Action? _onConfirm;
    private Action? _onCancel;
    private Action<string?>? _onAnswer;
    private bool _closeConfirmed;
    private bool _openingOverlay;
    private string _announcedQuestion = string.Empty;
    private IInputElement? _focusBeforeAsk;
    private SessionView? _confirmNear;
    private long _confirmShownAt;
    private string _crashNoticed = string.Empty;
    private bool _rdpClipboardNoticed;
    private readonly IReadOnlyList<CommandTarget> _commandTargets;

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
        : this([])
    {
    }

    public MainWindow(IReadOnlyList<CommandTarget> commandTargets)
    {
        _commandTargets = commandTargets ?? [];
        InitializeComponent();
        DataContext = this;
        VersionLabel.Text = AppVersion.Current();
        TraceKeys();
        ClipboardWatch.Start(this);
        _ = new TabStripDrag(TabStrip, MoveTab);
        TabStrip.SizeChanged += (_, _) => RequestStripLayout();
        StripArea.SizeChanged += (_, _) => RequestStripLayout();
        _drawerContent = new SessionDrawer();
        _drawer = new Overlay(this, ContentArea, _drawerContent, OverlayKind.Drawer)
        {
            Shortcuts = HandleAppKey,
            KeepOpenOn = IsInsideDrawerToggle,
        };
        _drawer.Closed += OnDrawerClosed;
        _drawer.Closed += () => RememberCloseReason(_drawer);
        _drawerContent.OpenRequested += OpenSaved;
        _drawerContent.OpenInNewTabRequested += OpenSavedInNewTab;
        _drawerContent.EditRequested += EditSaved;
        _drawerContent.NewSessionRequested += NewSessionHere;
        _drawerContent.SettingsRequested += OpenSettings;
        _drawerContent.ImportRequested += OpenImport;
        _drawerContent.ExportRequested += OpenExport;

        Loaded += async (_, _) =>
        {
            ShowCrashNotice();
            await WaitForHeaderQuestionAsync();
            await OpenStartupTabsAsync();
        };
    }

    /// <summary>
    /// <c>SSH_KEY_TRACE=&lt;file&gt;</c> logs every key-down the app's UI thread
    /// sees, so a chord test that does nothing can say whether its key reached
    /// the app at all (2026-11-28). The driver's marker message is logged too,
    /// so a chord can end after the app has drained everything it posted.
    /// </summary>
    private static void TraceKeys()
    {
        string? path = Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } given ? given : null;
        if (path is null)
        {
            return;
        }

        ComponentDispatcher.ThreadFilterMessage += (ref MSG msg, ref bool handled) =>
        {
            if (msg.message == ChordMarkerMessage)
            {
                AppendKeyTrace(path, $"chord-marker {(long)msg.wParam}");
                return;
            }

            if (msg.message is not (0x0100 or 0x0104)) // WM_KEYDOWN, WM_SYSKEYDOWN
            {
                return;
            }

            AppendKeyTrace(path, $"key=0x{(long)msg.wParam:X2} hwnd=0x{msg.hwnd:X} time={msg.time}");
        };
    }

    /// <summary>The driver's no-op message; its trace line proves the posted keys ahead of it were drained.</summary>
    private const uint ChordMarkerMessage = 0x8001;

    private static void AppendKeyTrace(string path, string line)
    {
        try
        {
            File.AppendAllText(path, line + "\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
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

    /// <summary>Edit fills the pending dialog, filled in; it does not connect.</summary>
    private void EditSaved(SavedSession session)
    {
        CloseDrawer();
        OpenNewConnection(session);
    }

    /// <summary>New Session opens the dialog empty, in the drawer's folder.</summary>
    private void NewSessionHere(string folder)
    {
        CloseDrawer();
        _pendingView ??= NewPendingView();
        _pendingView.StartNewSession(folder);
    }

    /// <summary>Closing drawer never changes a session; the keyboard goes back to the tab.</summary>
    private void OnDrawerClosed()
    {
        SetDrawerOpen(false);
        if (!_openingOverlay && WindowState != WindowState.Minimized && IsActive)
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

    /// <summary>
    /// A press on the drawer's button toggles the drawer itself, and a press on
    /// + while it is open keeps it open (+ opens the same launcher), rather than
    /// light-dismissing it: + used to start the slide-out and reopen the drawer
    /// in the middle of it, which left the drawer off its edge.
    /// </summary>
    private bool IsInsideDrawerToggle(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, DrawerButton) || ReferenceEquals(current, NewTabButton))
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
    private bool _stripLayoutPending;

    private void RequestStripLayout()
    {
        if (_stripLayoutPending)
        {
            return;
        }

        _stripLayoutPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _stripLayoutPending = false;
            UpdateStripLayout();
        });
    }

    private void UpdateStripLayout()
    {
        double available = StripArea.ActualWidth;
        if (available <= 0)
        {
            RequestStripLayout();
            return;
        }


        // The fixed buttons at the strip's right end: the scroll arrows (while
        // shown), + and the tab menu.
        double plus = StripButtons.ActualWidth + StripButtons.Margin.Left + StripButtons.Margin.Right;
        if (plus <= 0)
        {
            plus = StripButtons.DesiredSize.Width + StripButtons.Margin.Left + StripButtons.Margin.Right;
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
                RequestStripLayout(); // not laid out yet: try again after this pass
                return;
            }

            // While a title scrolls it is arranged at its natural width
            // inside the clipping box; the pill's chrome is what the box
            // (not the overflowing text) leaves of the pill.
            chrome.Add(Math.Max(0, container.ActualWidth - TitleBoxWidth(title)));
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
    /// The scroll arrows show while the tabs overflow the strip and go once
    /// they would fit without them (so showing them never makes them go);
    /// each is dimmed while there is nowhere to scroll its way.
    /// </summary>
    private void TabStripScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        double arrows = TabScrollLeft.Width + TabScrollLeft.Margin.Left + TabScrollRight.Width + TabScrollRight.Margin.Left;
        bool shown = TabScrollLeft.Visibility == Visibility.Visible;
        bool overflow = shown
            ? TabStripScroller.ExtentWidth > TabStripScroller.ViewportWidth + arrows + 0.5
            : TabStripScroller.ScrollableWidth > 0.5;
        if (overflow != shown)
        {
            Visibility visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
            TabScrollLeft.Visibility = visibility;
            TabScrollRight.Visibility = visibility;
            RequestStripLayout();
        }

        SetArrowAtEnd(TabScrollLeft, TabStripScroller.HorizontalOffset <= 0.5);
        SetArrowAtEnd(TabScrollRight, TabStripScroller.HorizontalOffset >= TabStripScroller.ScrollableWidth - 0.5);
    }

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

    private void TabScrollLeft_Click(object sender, RoutedEventArgs e) =>
        TabStripScroller.ScrollToHorizontalOffset(Math.Max(0, TabStripScroller.HorizontalOffset - TabScrollStep));

    private void TabScrollRight_Click(object sender, RoutedEventArgs e) =>
        TabStripScroller.ScrollToHorizontalOffset(
            Math.Min(TabStripScroller.ScrollableWidth, TabStripScroller.HorizontalOffset + TabScrollStep));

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
        if (_commandTargets.Count > 0)
        {
            await OpenCommandTargetsAsync();
            return;
        }

        List<SavedSession> startup = [.. new SavedSessionStore().Load().Sessions
            .Where(session => session.Startup)
            .OrderBy(session => session.Folder.Length == 0 ? 0 : 1)
            .ThenBy(session => session.Folder, StringComparer.OrdinalIgnoreCase)
            .ThenBy(session => session.Name, StringComparer.OrdinalIgnoreCase)];
        if (startup.Count == 0)
        {
            OpenLauncherOrDialog();
            return;
        }

        // Prepare every terminal while its tab is selected; only then select the
        // first tab and start the connects together (PLAN.md 3.6).
        var pending = new List<(SessionView View, SavedSession Session)>();
        foreach (SavedSession session in startup)
        {
            if (AddTab() is { } view)
            {
                try
                {
                    await view.PrepareTerminalAsync();
                    pending.Add((view, session));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
                {
                    view.ShowStartupError($"terminal could not start: {ex.Message}");
                }
            }
        }

        SelectTab(Tabs[0]);
        var starts = pending.Select(pair => StartupTabAsync(pair.View, pair.Session)).ToList();
        await Task.WhenAll(starts);

        static async Task StartupTabAsync(SessionView view, SavedSession session)
        {
            try
            {
                await view.OpenSavedSessionAsync(session);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // The tab's own connect path reports the failure; one bad
                // startup session must not become an unobserved task.
            }
        }
    }

    /// <summary>One tab per command-line target, in order; startup sessions are skipped.</summary>
    private async Task OpenCommandTargetsAsync()
    {
        // Prepare every terminal while its tab is selected; only then select the
        // first tab and start the connects together (PLAN.md 3.6).
        var pending = new List<(SessionView View, SavedSession Session)>();
        foreach (CommandTarget target in _commandTargets)
        {
            if (AddTab(focusTarget: target.Error is not null) is not { } view)
            {
                continue;
            }

            if (target.Error is { } error)
            {
                view.ShowStartupError(error);
                continue;
            }

            SavedSession session = target.Session ?? new SavedSession
            {
                Host = target.Target!.Value.Host,
                Port = target.Target.Value.Port,
                User = target.Target.Value.User,
                Auth = SavedSessionAuth.Key,
                Terminal = TerminalTypes.Default,
            };
            try
            {
                await view.PrepareTerminalAsync();
                pending.Add((view, session));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
            {
                view.ShowStartupError($"terminal could not start: {ex.Message}");
            }
        }

        if (Tabs.Count > 0)
        {
            SelectTab(Tabs[0]);
        }

        var starts = pending.Select(pair => StartupTabAsync(pair.View, pair.Session)).ToList();
        await Task.WhenAll(starts);

        static async Task StartupTabAsync(SessionView view, SavedSession session)
        {
            try
            {
                await view.OpenSavedSessionAsync(session);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // The tab's own connect path reports the failure.
            }
        }
    }

    public ObservableCollection<SessionView> Tabs { get; } = [];

    public ObservableCollection<TabInfo> TabInfos { get; } = [];

    private SessionView? AddTab(bool focusTarget = false, bool launcher = false)
    {
        CloseDrawer();
        var view = new SessionView { OwnerWindow = this };
        RegisterTab(view);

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

    /// <summary>A view becomes a tab: its pill, its host, selected, and the empty state goes.</summary>
    private void RegisterTab(SessionView view)
    {
        Tabs.Add(view);
        TabInfos.Add(new TabInfo(view));
        TabHostsGrid.Children.Add(view);
        view.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionView.TabTitle))
            {
                RequestStripLayout();
            }
        };
        SelectTab(view);
        RequestStripLayout();
        ShowEmptyState();
    }

    /// <summary>Tabs appear on Connect: the pending form's view becomes a tab, then connects.</summary>
    private void PromotePending(SessionView view)
    {
        if (!ReferenceEquals(_pendingView, view))
        {
            return;
        }

        _pendingView = null;
        view.IsPending = false;
        RegisterTab(view);
    }

    /// <summary>No tabs: the quiet empty state with the two ways back in (design 10).</summary>
    private void ShowEmptyState() =>
        EmptyState.Visibility = Tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>No startup sessions: the drawer launcher when there are saved sessions, else the dialog.</summary>
    private void OpenLauncherOrDialog()
    {
        ShowEmptyState();
        _drawerContent.Reload();
        if (_drawerContent.HasSessions)
        {
            _drawer.Open();
            SetDrawerOpen(true);
            _drawerContent.FocusFilter();
            return;
        }

        OpenNewConnection(null);
    }

    /// <summary>At most one connection dialog exists in the app.</summary>
    internal bool CanOpenDialog(SessionView view)
    {
        if (_pendingView is { IsFormShown: true } pending && !ReferenceEquals(pending, view))
        {
            return false;
        }

        return !Tabs.Any(tab => !ReferenceEquals(tab, view) && tab.IsFormShown);
    }

    /// <summary>The pending form's dialog: a new empty one, or the drawer's filled-in Edit.</summary>
    internal void OpenNewConnection(SavedSession? fill)
    {
        ShowEmptyState();
        _pendingView ??= NewPendingView();
        if (fill is null)
        {
            _pendingView.StartNewSession(string.Empty);
        }
        else
        {
            _pendingView.EditSavedSession(fill);
        }
    }

    private SessionView NewPendingView()
    {
        var view = new SessionView { OwnerWindow = this, IsPending = true };
        view.FormCancelled += () => OnFormCancelled(view);
        view.ConnectRequested += () => OnPendingConnect(view);
        view.SavedPending += () =>
        {
            if (ReferenceEquals(_pendingView, view))
            {
                _pendingView = null;
            }

            ShowEmptyState();
        };
        return view;
    }

    /// <summary>
    /// Cancel closes the dialog. A tab this dialog added but never connected
    /// goes with it; an ended tab (it has connected before) stays.
    /// </summary>
    private void OnFormCancelled(SessionView view)
    {
        if (!view.IsPending && !view.HasConnected && Tabs.Contains(view))
        {
            RemoveTab(view);
        }

        ShowEmptyState();
    }

    private async void OnPendingConnect(SessionView view)
    {
        if (!ReferenceEquals(_pendingView, view))
        {
            return;
        }

        PromotePending(view);
        await view.StartConnectAsync();
    }

    private void EmptyNewConnection_Click(object sender, RoutedEventArgs e) => OpenNewConnection(null);

    private void EmptySavedSessions_Click(object sender, RoutedEventArgs e)
    {
        _drawerContent.Reload();
        _drawer.Open();
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
    }

    private void SelectTab(SessionView view)
    {
        CloseDrawer();
        _forwardsCard?.Close();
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
        RequestStripLayout();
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
            Ask("close this session?", "Close", () => RemoveTab(view), near: view);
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
        RequestStripLayout();

        if (Tabs.Count == 0)
        {
            ShowEmptyState();
            return;
        }

        SelectTab(Tabs[Math.Min(index, Tabs.Count - 1)]);
    }

    /// <summary>
    /// Asks a question in the header bar instead of a system dialog.
    /// <paramref name="onYes"/> runs only for the action button; Cancel (the
    /// default, and Escape) drops it. A new question replaces a pending one.
    /// <paramref name="near"/> is the tab whose pill the question sits by; the
    /// window's own questions pass none and stay at the bar's right end.
    /// </summary>
    public void Ask(string question, string yes, Action onYes, Action? onCancel = null, SessionView? near = null) =>
        ShowAsk(question, yes, onYes, onCancel, showCancel: true, near);

    /// <summary>A notice has one action; Escape dismisses it like the action.</summary>
    public void AskNotice(string question, string action, Action onAction) =>
        ShowAsk(question, action, onAction, onCancel: null, showCancel: false);

    /// <summary>
    /// A hidden keyboard-interactive prompt: an answer field in the header,
    /// Cancel (the default) and Send; <paramref name="onAnswer"/> gets null on
    /// Cancel or Escape.
    /// </summary>
    public void AskKeyboard(string tab, string prompt, Action<string?> onAnswer)
    {
        _onAnswer?.Invoke(null);
        _onAnswer = onAnswer;
        _onConfirm = null;
        _onCancel = null;
        if (ConfirmBar.Visibility != Visibility.Visible)
        {
            _focusBeforeAsk = Keyboard.FocusedElement;
        }

        ConfirmText.Text = $"{tab} asks: {prompt}";
        AutomationProperties.SetHelpText(ConfirmText, ConfirmText.Text);
        ConfirmYesButton.Content = "Send";
        ConfirmAnswer.Password = string.Empty;
        ConfirmAnswer.Visibility = Visibility.Visible;
        ConfirmCancelButton.Visibility = Visibility.Visible;
        ConfirmYesButton.IsDefault = true;
        ConfirmCancelButton.IsDefault = false;
        ConfirmBar.Visibility = Visibility.Visible;
        _confirmShownAt = Environment.TickCount64;
        PlaceConfirmRow(near: null);
        _announcedQuestion = ConfirmText.Text;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            AutomationPeer? peer = UIElementAutomationPeer.FromElement(ConfirmText) ?? UIElementAutomationPeer.CreatePeerForElement(ConfirmText);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            _ = ConfirmAnswer.Focus();
        });
    }

    /// <summary>Closes the header's keyboard-interactive question without an answer.</summary>
    public void CancelKeyboardQuestion()
    {
        if (ConfirmBar.Visibility == Visibility.Visible)
        {
            ConfirmCancel_Click(this, new RoutedEventArgs());
        }
    }

    private void ShowAsk(string question, string yes, Action onYes, Action? onCancel, bool showCancel, SessionView? near = null)
    {
        Action? replaced = _onCancel;
        _onAnswer?.Invoke(null);
        _onAnswer = null;
        _onConfirm = onYes;
        _onCancel = onCancel;
        replaced?.Invoke();
        ConfirmAnswer.Password = string.Empty;
        ConfirmAnswer.Visibility = Visibility.Collapsed;
        ConfirmCancelButton.IsDefault = false;
        if (ConfirmBar.Visibility != Visibility.Visible)
        {
            _focusBeforeAsk = Keyboard.FocusedElement;
        }
        ConfirmText.Text = question;
        AutomationProperties.SetHelpText(ConfirmText, question);
        ConfirmYesButton.Content = yes;
        ConfirmCancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        ConfirmBar.Visibility = Visibility.Visible;
        _confirmShownAt = Environment.TickCount64;
        PlaceConfirmRow(near);
        bool announce = question != _announcedQuestion;
        _announcedQuestion = question;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (announce)
            {
                AutomationPeer? peer = UIElementAutomationPeer.FromElement(ConfirmText) ?? UIElementAutomationPeer.CreatePeerForElement(ConfirmText);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }

            if (showCancel)
            {
                ConfirmCancelButton.Focus();
            }
            else
            {
                ConfirmYesButton.Focus();
            }
        });
    }

    /// <summary>
    /// Places the question's row by <paramref name="near"/>'s pill's ×: the
    /// clicked × lies over the question's text, never over the action or
    /// Cancel; when that does not fit near either end of the bar the whole row
    /// moves to the side of the ×, clear of it. With no tab (or no ×) it goes
    /// to the bar's right end, by the caption buttons, as today.
    /// </summary>
    private void PlaceConfirmRow(SessionView? near)
    {
        _confirmNear = near;
        TabInfo? info = near is null
            ? null
            : TabInfos.FirstOrDefault(candidate => ReferenceEquals(candidate.View, near));
        if (info is null ||
            TabStrip.ItemContainerGenerator.ContainerFromItem(info) is not FrameworkElement pill ||
            CloseButton(pill) is not { } close)
        {
            ConfirmRow.HorizontalAlignment = HorizontalAlignment.Right;
            ConfirmRow.Margin = new Thickness(0, 0, 10, 0);
            return;
        }

        // The row has to be measured before its width is known: the bar was
        // laid out while the question was still collapsed. Its own margin
        // would constrain that measure on a re-place, so measure without it.
        ConfirmRow.Margin = new Thickness(0);
        ConfirmBar.UpdateLayout();
        double row = ConfirmRow.DesiredSize.Width;
        double text = ConfirmText.DesiredSize.Width;
        double xc = close.TranslatePoint(new Point(close.ActualWidth / 2, 0), ConfirmBar).X;
        double xl = close.TranslatePoint(new Point(0, 0), ConfirmBar).X;
        double xr = close.TranslatePoint(new Point(close.ActualWidth, 0), ConfirmBar).X;
        double right = ConfirmBar.ActualWidth - 10;

        // Centred over the × when both ends fit; otherwise end the whole row
        // 8 DIP left of the × (near the right end) or start it 8 DIP right of
        // the × (near the left end).
        double x = xc - (text / 2);
        if (x < 0 || x + row > right)
        {
            x = x + row > right
                ? Math.Max(0, xl - 8 - row)
                : Math.Min(xr + 8, right - row);
        }

        ConfirmRow.HorizontalAlignment = HorizontalAlignment.Left;
        ConfirmRow.Margin = new Thickness(Math.Max(0, x), 0, 0, 0);
    }

    /// <summary>The pill's × button: the element <c>CloseTabButtons()</c> returns.</summary>
    private static Button? CloseButton(DependencyObject pill)
    {
        if (pill is Button button &&
            AutomationProperties.GetAutomationId(button) == "TabCloseButton")
        {
            return button;
        }

        int count = VisualTreeHelper.GetChildrenCount(pill);
        for (int child = 0; child < count; child++)
        {
            if (CloseButton(VisualTreeHelper.GetChild(pill, child)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Keeps an open question inside the bar when the window is resized.</summary>
    private void ConfirmBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ConfirmBar.Visibility == Visibility.Visible)
        {
            PlaceConfirmRow(_confirmNear);
        }
    }

    private void ConfirmYes_Click(object sender, RoutedEventArgs e)
    {
        if (_onAnswer is { } answer)
        {
            string typed = ConfirmAnswer.Password;
            HideConfirm();
            answer(typed);
            RestoreAskFocus(Keyboard.FocusedElement);
            return;
        }

        Action? onYes = _onConfirm;
        _onConfirm = null;
        _onCancel = null;
        HideConfirm();
        IInputElement? before = Keyboard.FocusedElement;
        onYes?.Invoke();
        RestoreAskFocus(before);
    }

    private void ConfirmCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_onAnswer is { } answer)
        {
            HideConfirm();
            answer(null);
            RestoreAskFocus(Keyboard.FocusedElement);
            return;
        }

        Action? onCancel = _onCancel;
        _onConfirm = null;
        _onCancel = null;
        HideConfirm();
        IInputElement? before = Keyboard.FocusedElement;
        onCancel?.Invoke();
        RestoreAskFocus(before);
    }

    /// <summary>The action keeps a focus it moved inside this window; otherwise the question's before-focus comes back.</summary>
    private void RestoreAskFocus(IInputElement? before)
    {
        IInputElement? after = Keyboard.FocusedElement;
        if (!ReferenceEquals(after, before) &&
            after is DependencyObject node &&
            ReferenceEquals(Window.GetWindow(node), this))
        {
            return;
        }

        if (_focusBeforeAsk is UIElement { IsVisible: true, IsEnabled: true } element)
        {
            _ = element.Focus();
            return;
        }

        _active?.RefreshFocus();
    }

    private void HideConfirm()
    {
        _onConfirm = null;
        _onCancel = null;
        _onAnswer = null;
        _confirmNear = null;
        _announcedQuestion = string.Empty;
        ConfirmAnswer.Clear();
        ConfirmAnswer.Visibility = Visibility.Collapsed;
        ConfirmYesButton.IsDefault = false;
        ConfirmCancelButton.IsDefault = false;
        ConfirmCancelButton.Visibility = Visibility.Visible;
        ConfirmBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// For the system double-click time after a question opens, the bar
    /// ignores mouse presses: the fast second click on the × that opened it
    /// answers nothing and reaches neither the question's buttons nor the
    /// caption beneath. The keyboard is never blocked.
    /// </summary>
    private bool ConfirmGuarded =>
        ConfirmBar.IsVisible &&
        Environment.TickCount64 - _confirmShownAt < GetDoubleClickTime();

    private void ConfirmBar_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ConfirmGuarded)
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// A caption press over the question while the guard runs is dropped, so
    /// the double-click maximize sees nothing; outside the bar the caption
    /// buttons and dragging the title are untouched.
    /// </summary>
    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!ConfirmGuarded || message is not (WmNcLButtonDown or WmNcLButtonDblClk))
        {
            return IntPtr.Zero;
        }

        int x = unchecked((short)((long)lParam & 0xFFFF));
        int y = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
        // Both corners through PointToScreen: lParam is in physical pixels,
        // the bar's size in DIP.
        var bounds = new Rect(
            ConfirmBar.PointToScreen(new Point(0, 0)),
            ConfirmBar.PointToScreen(new Point(ConfirmBar.ActualWidth, ConfirmBar.ActualHeight)));
        if (!bounds.Contains(x, y))
        {
            return IntPtr.Zero;
        }

        handled = true;
        return IntPtr.Zero;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WindowMessage);
        }
    }

    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcLButtonDblClk = 0x00A3;

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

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

    private void NewTab_Click(object sender, RoutedEventArgs e) => OpenLauncherOrDialog();

    private async void OpenSavedSession(SavedSession session)
    {
        if (AddTab() is not { } view)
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

    // -------------------------------------------------- settings, import, export

    /// <summary>The first RDP connect with clipboard sharing says what that means.</summary>
    public void NoticeRdpClipboard(string host)
    {
        WindowPlacement? saved = WindowPlacement.Load();
        _rdpClipboardNoticed = saved?.RdpClipboardNoticed ?? _rdpClipboardNoticed;
        if (_rdpClipboardNoticed)
        {
            return;
        }

        _rdpClipboardNoticed = true;
        try
        {
            WindowPlacement placement = WindowPlacement.Load() ?? WindowPlacement.FromWindow(this);
            WindowPlacement.Save(placement with { RdpClipboardNoticed = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The notice is not worth failing the connect for.
        }

        AskNotice(
            $"clipboard shared with {host} · the remote desktop can read what you copy",
            "OK",
            () => { });
    }

    private void ShowCrashNotice()
    {
        string? report = CrashReport.Newest();
        if (report is null)
        {
            return;
        }

        WindowPlacement? placement = WindowPlacement.Load();
        _crashNoticed = placement?.CrashNoticed ?? string.Empty;
        _rdpClipboardNoticed = placement?.RdpClipboardNoticed ?? false;
        string name = Path.GetFileName(report);
        if (string.Equals(name, _crashNoticed, StringComparison.Ordinal))
        {
            return;
        }

        _crashNoticed = name;
        try
        {
            WindowPlacement.Save((placement ?? WindowPlacement.FromWindow(this)) with { CrashNoticed = name });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A notice is not worth failing the start for.
        }

        AskNotice(
            $"the last session ended with an error · report in {report}",
            "Open Folder",
            () => ExplorerOpener.SelectFile(report));
    }

    /// <summary>The crash notice owns the header first; the connection dialog opens after it is answered.</summary>
    private Task WaitForHeaderQuestionAsync()
    {
        if (ConfirmBar.Visibility != Visibility.Visible)
        {
            return Task.CompletedTask;
        }

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DependencyPropertyChangedEventHandler? handler = null;
        handler = (_, _) =>
        {
            if (ConfirmBar.Visibility != Visibility.Visible)
            {
                ConfirmBar.IsVisibleChanged -= handler;
                closed.TrySetResult();
            }
        };
        ConfirmBar.IsVisibleChanged += handler;
        return closed.Task;
    }



    private void EnsureImport()
    {
        if (_importSheet is not null)
        {
            return;
        }

        var content = new ImportSheet();
        var sheet = new Overlay(this, ContentArea, content, OverlayKind.Sheet) { Shortcuts = HandleAppKey };
        sheet.Closed += OnOverlayClosed;
        sheet.Closed += () => RememberCloseReason(sheet);
        content.Done += () => FinishSheet(sheet, content.Result);
        _importContent = content;
        _importSheet = sheet;
    }

    private void EnsureExport()
    {
        if (_exportSheet is not null)
        {
            return;
        }

        var content = new ExportSheet();
        var sheet = new Overlay(this, ContentArea, content, OverlayKind.Sheet) { Shortcuts = HandleAppKey };
        sheet.Closed += OnOverlayClosed;
        sheet.Closed += () => RememberCloseReason(sheet);
        content.Done += () => FinishSheet(sheet, content.Result);
        _exportContent = content;
        _exportSheet = sheet;
    }

    /// <summary>
    /// The drawer's ⚙: Settings in the same modal window as the connection form
    /// (spec 6 and 10), the main window taking no input while it shows.
    /// </summary>
    private void OpenSettings()
    {
        if (_settingsDialog is { } already)
        {
            already.Activate();
            return;
        }

        CloseDrawer();
        var content = new SettingsPage();
        content.Saved += () =>
        {
            foreach (SessionView tab in Tabs)
            {
                tab.SettingsChanged();
            }

            RequestStripLayout();
        };
        var dialog = new ModalDialog(this, content, "settings", "SettingsDialog");
        content.CloseRequested += dialog.RequestCancel;
        dialog.Cancelled += () => CloseSettings(dialog);
        _settingsDialog = dialog;
        _settingsContent = content;
        dialog.ShowOver();
        content.Open();
    }

    /// <summary>Closes Settings without saving; the keyboard goes back to the active terminal.</summary>
    private void CloseSettings(ModalDialog dialog)
    {
        if (!ReferenceEquals(_settingsDialog, dialog))
        {
            return;
        }

        _settingsDialog = null;
        _settingsContent = null;
        dialog.CloseForm();
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>The tab menu's Forwards…: the connected tab's live set, over that tab.</summary>
    private void OpenForwards(SessionView view)
    {
        _openingOverlay = true;
        try
        {
            _forwardsCard?.Close();
            var content = new ForwardsCard(view.LiveForwards)
            {
                Width = FormMetrics.Width,
            };
            var card = new Overlay(this, ContentArea, content, OverlayKind.Card) { Shortcuts = HandleAppKey };
            card.Closed += OnOverlayClosed;
            card.Closed += () => RememberCloseReason(card);
            card.Closed += () =>
            {
                content.Detach();
                if (ReferenceEquals(_forwardsCard, card))
                {
                    _forwardsCard = null;
                    _forwardsContent = null;
                }
            };
            content.CloseRequested += () => card.Close();
            _forwardsCard = card;
            _forwardsContent = content;
            card.Open();
            content.Open();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    private void OpenImport()
    {
        _openingOverlay = true;
        try
        {
            CloseDrawer();
            EnsureImport();
            _importContent!.Start();
            _importSheet!.Open();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    private void OpenExport()
    {
        _openingOverlay = true;
        try
        {
            CloseDrawer();
            EnsureExport();
            _exportContent!.Start();
            _exportSheet!.Open();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    /// <summary>A sheet closed: back to its place in the drawer, with what it did.</summary>
    private void FinishSheet(Overlay sheet, string? result)
    {
        // The drawer takes the keyboard from here: the tab's terminal must not
        // grab it in between, or the drawer would be open but unresponsive.
        _openingOverlay = true;
        try
        {
            sheet.Close();
            _drawerContent.Reload();
            if (result is { Length: > 0 })
            {
                _drawerContent.ShowStatus(result);
            }

            _drawer.Open();
            SetDrawerOpen(true);
            _drawerContent.FocusFilter();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    /// <summary>The keyboard goes back to the tab when a card or sheet closes.</summary>
    private void OnOverlayClosed()
    {
        if (!_openingOverlay && WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>Why an overlay closed, on a control UI Automation always sees: a test's timeout names it.</summary>
    private void RememberCloseReason(Overlay overlay) =>
        AutomationProperties.SetHelpText(DrawerButton, overlay.LastCloseReason);

    private void TabMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (FindResource("TabMenu") is not ContextMenu menu)
        {
            return;
        }

        menu.PlacementTarget = TabMenuButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// The window's one tab menu, for the tab it was opened on: ▾ opens it for the
    /// active tab, a pill's right-click or menu key for that pill's tab.
    /// </summary>
    private void TabMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            return;
        }

        TabInfo? info = menu.PlacementTarget is FrameworkElement { DataContext: TabInfo fromPill }
            ? fromPill
            : TabInfos.FirstOrDefault(candidate => ReferenceEquals(candidate.View, _active));
        menu.DataContext = info;
        SessionView? view = info?.View;
        bool copy = view?.TerminalHasSelection == true;
        bool paste = view?.IsConnected == true && view.TerminalShowing;
        bool selectAll = view?.TerminalShowing == true;
        bool find = view?.TerminalShowing == true;
        bool forwards = view?.HasForwardsMenu == true;
        bool reset = view?.TerminalShowing == true;
        bool tab = view is not null;

        ShowTabItem(menu, "TabMenuCopy", copy);
        ShowTabItem(menu, "TabMenuPaste", paste);
        ShowTabItem(menu, "TabMenuSelectAll", selectAll);
        ShowTabItem(menu, "TabMenuFind", find);
        ShowTabItem(menu, "TabMenuForwards", forwards);
        ShowTabItem(menu, "TabMenuReset", reset);
        ShowTabItem(menu, "TabMenuSeparator1", (copy || paste || selectAll || find || forwards) && reset);
        ShowTabItem(menu, "TabMenuSeparator2", copy || paste || selectAll || find || forwards || reset);
        ShowTabItem(menu, "TabMenuDuplicate", tab);
        ShowTabItem(menu, "TabMenuClose", tab);
    }

    /// <summary>Shows or hides one item of the shared menu by the AutomationId its XAML carries.</summary>
    private static void ShowTabItem(ContextMenu menu, string automationId, bool visible)
    {
        if (menu.Items
            .OfType<FrameworkElement>()
            .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == automationId) is { } element)
        {
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void TabMenu_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (sender is ContextMenu menu)
        {
            menu.IsOpen = false;
        }

        _active?.RefreshFocus();
        e.Handled = true;
    }

    private void TabMenuCopy_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.CopySelectionFromMenu();

    private void TabMenuPaste_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.PasteFromMenu();

    private void TabMenuSelectAll_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.SelectAllFromMenu();

    private void TabMenuFind_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.OpenFind();

    private void TabMenuForwards_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { HasForwardsMenu: true } view)
        {
            OpenForwards(view);
        }
    }

    private void TabMenuReset_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ResetScreen();

    /// <summary>
    /// The menu's tab, made active first: the items about what a tab shows act on
    /// the tab the menu came from, and a pill's menu can come from a tab that is
    /// not the active one (spec 5).
    /// </summary>
    private SessionView? ActivateFromMenu(object sender)
    {
        SessionView? view = ViewFromMenu(sender);
        if (view is not null && !ReferenceEquals(view, _active))
        {
            SelectTab(view);
        }

        return view;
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
            OpenLauncherOrDialog();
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

        if (shift && e.Key == Key.F && _active is not null)
        {
            _active.OpenFind();
            e.Handled = true;
            return true;
        }

        if (shift && e.Key is Key.PageUp or Key.PageDown && _active is not null)
        {
            int index = Tabs.IndexOf(_active);
            int target = e.Key == Key.PageUp ? index - 1 : index + 1;
            if (target >= 0 && target < Tabs.Count)
            {
                MoveTab(index, target);
            }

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
        if (_settingsDialog is { } settings)
        {
            CloseSettings(settings);
        }

        _forwardsCard?.Close();
        _pendingView?.HideForm();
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

        try
        {
            WindowPlacement.Save(WindowPlacement.FromWindow(this) with
            {
                CrashNoticed = _crashNoticed,
                RdpClipboardNoticed = _rdpClipboardNoticed,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A window position is a convenience; closing must not fail on it.
        }

        foreach (SessionView tab in Tabs.ToArray())
        {
            tab.DisposeSession();
        }
    }
}
