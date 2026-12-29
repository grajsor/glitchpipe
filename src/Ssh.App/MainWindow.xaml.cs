using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

public partial class MainWindow : Window, ITabDragSink
{
    private const string MaximizeGlyphData = "M1,1 L9,1 L9,9 L1,9 Z";
    private const string RestoreGlyphData = "M3,1 L9,1 L9,7 M1,3 L7,3 L7,9 L1,9 Z";

    private readonly Overlay _drawer;
    private readonly SessionDrawer _drawerContent;
    private ModalDialog? _settingsDialog;
    private static ModalDialog? _settingsCache;
    private ModalDialog? _aboutDialog;
    private AboutPage? _aboutContent;
    private Overlay? _updateCard;
    private static UpdateResult.Ready? _updateReady;
    private static bool _updateChecking;
    private static UpdateResult? _updateResult;

    /// <summary>The local program's box, while it is open (PLAN.md 3.15).</summary>
    private ModalDialog? _localProgramDialog;
    private Overlay? _forwardsCard;
    private static SettingsPage? _settingsCachePage;
    private Overlay? _importSheet;
    private Overlay? _exportSheet;
    private IAppTab? _active;
    private bool _fullScreen;
    private SessionView? _fullScreenView;
    private WindowPlacement? _fullScreenRestore;

    /// <summary>The placement to save: in full screen the one from before it, never the monitor's size.</summary>
    private WindowPlacement NormalPlacement => _fullScreenRestore ?? WindowPlacement.FromWindow(this);

    private RdpKeyHook? _rdpKeyHook;
    private SessionView? _pendingView;
    private SessionView? _ownTab;
    private bool _ownWindow;
    private WindowPlacement? _placeOfOwn; // where it stood when it stopped being a session's own

    /// <summary>True for a session's own window, or one that was and has not moved since (PLAN.md 7.2).</summary>
    private bool OnSessionPlace => _ownWindow || (_placeOfOwn is { } place && NormalPlacement.IsAt(place));

    private static readonly HashSet<SessionView> s_filesOpening = [];
    private readonly QuestionLine _questions = new();
    private bool _closeConfirmed;

    /// <summary>While true, a close waits, as the process must not exit mid-swap.</summary>
    private static bool _updating;

    /// <summary>Why Restart Now failed. Every window's card shows it until the next try.</summary>
    private static string? _updateFailed = UpdateSwap.TakeFailure();
    private bool _sendToAll;
    private bool _recomputingInput;
    private LastWindowsFile? _reopenAfterCrash;

    /// <summary>A change stops a running build of recorded tabs: a layout opened instead, or the window's end.</summary>
    private int _tabsBuild;

    /// <summary>
    /// What the last run left, unopened: a notice is up or the sessions are unreadable. It stays in the record (PLAN.md
    /// 3.6).
    /// </summary>
    private static LastWindowsFile? s_toReopen;

    /// <summary>The last run's tabs, offered and not opened by themselves (PLAN.md 3.6); null once they are used.</summary>
    private static LastWindowsFile? s_lastTime;

    /// <summary><c>Reopen</c> was answered with sessions unreadable: the crash is told once the tabs open.</summary>
    private static Action? s_crashTold;
    private static bool s_tabsRecordable;
    private static bool s_startGone;

    /// <summary>The start waits for the answer to the crash notice.</summary>
    private static bool s_startHeld;
    private bool _openingOverlay;
    private bool _cardWaits; // waits for this window to come forward, then gets the keyboard
    private Question? _cardKeyboardFor; // the question whose card has had the keyboard
    private bool _cardGuarded; // keys still being typed do not answer it (PLAN.md 7)
    private long _cardKeyboardAt; // such keys are held back for 1 s from here,
    private long _cardKeyAt; // and until 500 ms pass without one
    private bool _cardMoved; // a Tab or arrow among them was held back
    private bool _cardFollows; // the next question of the copy just answered
    private Question? _cardAnswered; // the last question answered; null once it was cancelled or a key went elsewhere
    private long _cardAnsweredAt;
    private IntPtr _hwnd;
    private static string _crashNoticed = string.Empty;

    private sealed record TabHooks(bool AddTab, bool Form);

    private sealed record TabPlace(
        bool HadKeyboard,
        TabGroup<IAppTab>? Group,
        int GroupIndex,
        int Index);

    /// <summary>What this window subscribed to each tab, so a move can hand it to the new window.</summary>
    private readonly Dictionary<IAppTab, (TabHooks Hooks, List<Action> Removals)> _detach = [];

    /// <summary>Their Save and Close is running, and a second close does nothing.</summary>
    private readonly HashSet<IAppTab> _closingTabs = [];

    /// <summary>True during the window's Save and Close or a layout's Save and Open; a second one does nothing.</summary>
    private bool _savingForWindow;
    private static bool _rdpClipboardNoticed;
    private readonly IReadOnlyList<CommandTarget> _commandTargets;

    /// <summary>The parsed command line at startup: the drawer or the new dialog (PLAN.md 7).</summary>
    internal ParsedCommandLine? StartupCommand { get; set; }

    /// <summary>
    /// This property is inherited. It is set on each strip's container, so the pills read their own strip's width
    /// (PLAN.md 7).
    /// </summary>
    public static readonly DependencyProperty PillTitleWidthProperty = DependencyProperty.RegisterAttached(
        "PillTitleWidth",
        typeof(double),
        typeof(MainWindow),
        new FrameworkPropertyMetadata(TabStripLayout.MaxTitle, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetPillTitleWidth(DependencyObject element) =>
        (double)element.GetValue(PillTitleWidthProperty);

    public static void SetPillTitleWidth(DependencyObject element, double value) =>
        element.SetValue(PillTitleWidthProperty, value);

    public MainWindow()
        : this([])
    {
    }

    public MainWindow(IReadOnlyList<CommandTarget> commandTargets)
    {
        _commandTargets = commandTargets ?? [];
        InitializeComponent();
        StartupTrace.Mark("xaml-done");
        DataContext = this;
        TraceKeys();
        ClipboardWatch.Start(this);
        _questions.Changed += ShowCurrentQuestion;
        IsEnabledChanged += (_, _) => ShowCurrentQuestion();
        ContentRendered += OnFirstContentRendered;
        TabHostsGrid.SizeChanged += (_, _) => LayoutGroups();
        StripArea.SizeChanged += (_, _) => { RequestStripLayout(); RequestQuestionCardPlacement(); };
        LocationChanged += (_, _) => RequestQuestionCardPlacement(moved: true);
        SizeChanged += (_, _) => { RequestStripLayout(); RequestQuestionCardPlacement(); };
        ContentArea.SizeChanged += (_, _) => RequestStripLayout();
        PreviewGotKeyboardFocus += Window_PreviewGotKeyboardFocus;
        ShowKeys();
        _drawerContent = new SessionDrawer();
        _drawer = new Overlay(this, ContentArea, _drawerContent, OverlayKind.Drawer)
        {
            Shortcuts = HandleAppKey,
            KeepOpenOn = IsInsideDrawerToggle,
            DrawerPlace = PlaceDrawer,
        };
        _drawer.Closed += OnDrawerClosed;
        _drawer.Closed += ShowCurrentQuestion;
        _drawer.Closed += () => RememberCloseReason(_drawer);
        _drawerContent.OpenRequested += OpenSaved;
        _drawerContent.LayoutOpenRequested += OpenLayout;
        _drawerContent.QuickConnectRequested += QuickConnect;
        _drawerContent.OpenInNewTabRequested += OpenSavedInNewTab;
        _drawerContent.EditRequested += EditSaved;
        _drawerContent.LocalOpenRequested += OpenLocal;
        _drawerContent.LocalEditRequested += EditLocalProgram;
        _drawerContent.LocalProgramPicked += PickLocalProgram;
        _drawerContent.SessionsChanged += RefreshColours;
        _drawerContent.SessionsRead += () => _ = GoOnWithStartAsync();
        _drawerContent.NewSessionRequested += NewSessionHere;
        _drawerContent.SettingsRequested += () => OpenSettings();
        _drawerContent.NoticeRequested += notice => AskNotice(notice, "OK", () => { });
        _drawerContent.ImportRequested += OpenImport;
        _drawerContent.ExportRequested += OpenExport;

        // The update card lives in a popup of its own: take its XAML out of the
        // window's tree and hand it to the overlay (PLAN.md Updates).
        Root.Children.Remove(UpdateCardContent);
        _updateCard = new Overlay(this, ContentArea, UpdateCardContent, OverlayKind.Card)
        {
            Shortcuts = HandleFormKey,
            // Under the pill, right edges lined up (mock-up A).
            CardLeft = () => UpdatePill.IsVisible
                ? UpdatePill.TranslatePoint(new Point(UpdatePill.ActualWidth, 0), ContentArea).X - UpdateCardContent.Width
                : 0,
        };
        _updateCard.Closed += OnOverlayClosed;
        _updateCard.Closed += ShowCurrentQuestion;
        Overlay.OnWindowsClose(QuestionPopup, () => _ = Dispatcher.BeginInvoke(Close)); // Alt+F4 there is the window's, no answer to the card
        Overlay.OnWindowsClose(ArrangePopup, CloseArrangePicker);
        Overlay.OnWindowsClose(RdpStripPopup, () => RdpStripPopup.IsOpen = false);

        Loaded += (_, _) => StartupTrace.Mark("loaded");
        Deactivated += (_, _) => UpdateRdpKeyHook("window not in front");
        ComponentDispatcher.ThreadFilterMessage += CancelOnPressElsewhere;
        Application.Current.Deactivated += CancelOnAppDeactivated;
        Closed += (_, _) =>
        {
            ComponentDispatcher.ThreadFilterMessage -= CancelOnPressElsewhere;
            Application.Current.Deactivated -= CancelOnAppDeactivated;
        };
        Activated += (_, _) =>
        {
            AppWindows.Activated(this);
            if (_active is not null)
            {
                TabUse.Raised(_active);
            }

            UpdateRdpKeyHook();
            DropLinksQuestionIfUntrue(); // back from Windows' page, perhaps

            // What arrived while something else was in front did not get the keyboard, and what asks waited.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                (_active as SessionView)?.ShowWaitingPages();
                if (_cardWaits && _questions.Current is { } question && QuestionPopup.IsOpen)
                {
                    TakeQuestionFocus(question, "window-in-front");
                }

                GiveTabKeyboard();
            });
        };
    }

    /// <summary>Done once the startup tabs are built or wait for a notice; an earlier handoff waits for it.</summary>
    private readonly TaskCompletionSource _startupBegun = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Done while no recorded tabs are being built: a tab added then would keep a terminal from loading.</summary>
    private static Task s_restoring = Task.CompletedTask;

    /// <summary>
    /// The start's work waits for the first drawing (<c>window-shown</c>), so the window shows before any tab is built
    /// (PLAN.md 7). <c>first-idle</c> is the earliest moment with no queued work left.
    /// </summary>
    // A fault here ends the app: the recorded tabs may not be there yet (PLAN.md, When the app fails).
    private async void OnFirstContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstContentRendered;
        StartupTrace.Mark("window-shown");
        ShowBuildAge();
        if (_secondary)
        {
            ShowUpdatePill();
            if (_launcherOnFirstRender)
            {
                OpenLauncherOrDialog();
            }

            _startupBegun.TrySetResult();
            return;
        }

        ShowUpdatePill();
        if (StartupCommand is { AfterUpdate: true })
        {
            UpdateSwap.SayShown();
            if (Environment.ProcessPath is { } updatedExe)
            {
                _ = Task.Run(() => UpdateSwap.DeleteOld(updatedExe));
            }

            _reopenAfterCrash = LastTabs.ReadAll();
        }

        StartUpdateTimer();
        ShowCrashNotice();
        Question? crash = _questions.Current;
        s_startHeld = crash is not null;

        // Only now, or the report the notice tells of could be gone before it is read (PLAN.md 7).
        string? told = crash is null ? null : CrashReport.Newest();
        _ = Task.Run(() => CrashReport.RemoveOld(TimeSpan.FromDays(30), told));
        _ = Task.Run(() => LastTabs.RemoveGone(TimeSpan.FromDays(30)));
        if (_updateFailed is { } failed)
        {
            AskNotice(failed, "OK", () => { }); // unsaid, the old version would look like the new one
        }

        ForgetLeftAtStart(); // after the crash card is noted: the startup tabs wait for that one only
        ShowOtherSettingsNotice();
        ShowUnsentEditsNotice();
        ShowSettingsNotice();
        ShowImportOffer();
        StartupTrace.Mark("crash-notice-done");
        await WaitForAsync(() => crash is not null && (ReferenceEquals(_questions.Current, crash) || _questions.Waiting.Contains(crash)));
        s_startHeld = false;
        StartupTrace.Mark("questions-waited");
        Task tabs = OpenStartupTabsAsync();
        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            () =>
            {
                JumpListBuilder.Refresh();
                StartupTrace.Mark("jumplist-done");
                StartupTrace.Mark("first-idle");
            });
        await tabs;
        StartupTrace.Mark("startup-tabs-done");
    }

    /// <summary>The placement of the drawer's current opening (OpenDrawer).</summary>
    private DrawerPlacement _drawerPlacement = DrawerPlacement.Window;

    public ObservableCollection<IAppTab> Tabs { get; } = [];

    public ObservableCollection<TabInfo> TabInfos { get; } = [];

    /// <summary>A top-row group's strip is in the title bar, a lower group's in its rectangle (PLAN.md 7).</summary>
    internal TabLayout<IAppTab> Layout { get; private set; } = new();

    private readonly Dictionary<IAppTab, TabInfo> _infos = [];

    private readonly Dictionary<TabGroup<IAppTab>, GroupStrip> _strips = [];

    private readonly List<UIElement> _dividers = [];

    /// <summary>Every strip's drag, so Escape can end one (PLAN.md 7).</summary>
    private readonly List<TabStripDrag> _drags = [];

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

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1859:Use concrete types when possible for improved performance",
        Justification = "A file tab is not a SessionView (Task 7).")]
    private void RegisterTab(IAppTab view)
    {
        Tabs.Add(view);
        TabInfo info = InfoOf(view);
        TabInfos.Add(info);

        // New tabs open in the keyboard group (PLAN.md 7); a Duplicate is placed
        // right after its original once it exists.
        TabGroup<IAppTab> group = _active is { } active && TryGroupOf(active) is { } keyboard
            ? keyboard
            : Layout.Groups[0];
        Layout.Add(view, group);
        TabHostsGrid.Children.Add(view.Element);
        if (!_detach.ContainsKey(view))
        {
            Attach(view, new TabHooks(AddTab: true, Form: false));
        }

        SelectTab(view);
        RequestStripLayout();
        ShowEmptyState();
        RecordTabs();
        RecomputeInputTargets();
    }

    private void DropHooks(IAppTab view)
    {
        if (_detach.Remove(view, out (TabHooks Hooks, List<Action> Removals) entry))
        {
            foreach (Action removal in entry.Removals)
            {
                removal();
            }
        }
    }

    /// <summary>Records every removal, so a moved tab gets the same handlers in its new window.</summary>
    private void Attach(IAppTab view, TabHooks hooks)
    {
        var removals = new List<Action>();
        PropertyChangedEventHandler layout = (_, e) =>
        {
            // The colour mark takes 8 px of the pill, so it lays the strip out again too.
            if (e.PropertyName is nameof(IAppTab.TabTitle) or nameof(IAppTab.HasColour))
            {
                RequestStripLayout();
            }

            if (e.PropertyName is nameof(IAppTab.TabTitle) && ReferenceEquals(view, _active))
            {
                ShowWindowTitle();
            }

            if (e.PropertyName is nameof(IAppTab.PillStatus) or nameof(IAppTab.ShowsAsksMark) or nameof(IAppTab.ShowsQuestionMark) or nameof(IAppTab.ShowsBellMark))
            {
                ShowArrowsFor(view);
            }
        };
        view.PropertyChanged += layout;
        removals.Add(() => view.PropertyChanged -= layout);
        PropertyChangedEventHandler targets = (_, _) => RecomputeInputTargets();
        view.PropertyChanged += targets;
        removals.Add(() => view.PropertyChanged -= targets);
        if (view is SessionView terminal)
        {
            Action<string, InputKind> typed = (text, kind) => RelayUserInput(terminal, text, kind);
            terminal.UserTyped += typed;
            removals.Add(() => terminal.UserTyped -= typed);
            Action record = RecordTabs;
            terminal.RecordChanged += record;
            removals.Add(() => terminal.RecordChanged -= record);
            Action keyboard = () => KeyboardMovedTo(terminal);
            terminal.KeyboardWanted += keyboard;
            removals.Add(() => terminal.KeyboardWanted -= keyboard);
        }

        if (view is SessionView anyTab)
        {
            // Ctrl+Alt+Break: the control's own idea of full screen is wrong after the menu or app key entered it, so
            // each press toggles the app's (PLAN.md 3.13). The dialog's tab too.
            Action<bool> full = _ =>
            {
                if (ReferenceEquals(anyTab, _active))
                {
                    ToggleFullScreen();
                }
            };
            anyTab.FullScreenRequested += full;
            removals.Add(() => anyTab.FullScreenRequested -= full);
            Action<DropSide> leave = side => LeaveRemoteDesktop(anyTab, side);
            anyTab.LeaveRequested += leave;
            removals.Add(() => anyTab.LeaveRequested -= leave);
        }

        if (hooks.AddTab && view is SessionView addTab)
        {
            Action edit = EditLocalProgram;
            addTab.LocalEditRequested += edit;
            removals.Add(() => addTab.LocalEditRequested -= edit);
        }

        if (hooks.Form && view is SessionView form)
        {
            Action cancelled = () => OnFormCancelled(form);
            form.FormCancelled += cancelled;
            removals.Add(() => form.FormCancelled -= cancelled);
        }

        _detach[view] = (hooks, removals);
    }

    /// <summary>Relays one tab's typed input to the other connected SSH tabs not left out.</summary>
    private void RelayUserInput(SessionView source, string text, InputKind kind)
    {
        if (!_sendToAll || source.LeftOut || !source.HasShell || source.IsLocal)
        {
            return;
        }

        foreach (IAppTab tab in Tabs)
        {
            if (tab is SessionView target && !ReferenceEquals(target, source) &&
                target.HasShell && !target.IsLocal && !target.LeftOut)
            {
                target.ReceiveOtherInput(text, kind);
            }
        }
    }

    /// <summary>Whether every tab that gets a paste of <paramref name="source"/> too takes it as one block.</summary>
    internal bool ReceiversTakeBlocks(SessionView source) =>
        !source.ReceivesInput || Tabs.OfType<SessionView>().All(view => !view.ReceivesInput || view.TakesPasteAsBlock);

    private void SwitchSendToAll()
    {
        _sendToAll = !_sendToAll;
        RecomputeInputTargets(switched: true);
    }

    /// <summary>
    /// Updates each tab's input mark and `input to N tabs` count. A tab that can take part now and could not before is
    /// left out, unless sending was <paramref name="switched"/> just now: then all that only the app left out are in.
    /// </summary>
    private void RecomputeInputTargets(bool switched = false)
    {
        if (_recomputingInput)
        {
            return; // the tabs' own changes, made below: a run in between would take the tabs not reached yet for new ones
        }

        _recomputingInput = true;
        try
        {
            bool TakesPart(SessionView view) => _sendToAll && view.HasShell && !view.IsLocal;
            foreach (SessionView view in Tabs.OfType<SessionView>())
            {
                if (switched)
                {
                    view.TakeInAfterArrival();
                }
                else if (TakesPart(view) && !view.ShowsInputToggle)
                {
                    view.LeaveOutOnArrival();
                }
            }

            List<SessionView> receivers = [.. Tabs.OfType<SessionView>().Where(view => TakesPart(view) && !view.LeftOut)];
            foreach (SessionView view in Tabs.OfType<SessionView>())
            {
                bool receives = receivers.Contains(view);
                view.ShowsInputToggle = TakesPart(view);
                view.ReceivesInput = receives;
                view.SetInputToTabs(receives ? receivers.Count : 0);
            }
        }
        finally
        {
            _recomputingInput = false;
        }
    }

    /// <summary>For the taskbar and Alt+Tab (PLAN.md 4.2). Not the pill's title, as a server wrote part of that.</summary>
    private void ShowWindowTitle() =>
        Title = _active?.TabTitle is { } name and not SessionView.NoName ? $"{name} · GLPi" : "GLPi";

    private void SelectTab(IAppTab view)
    {
        if (_fullScreen)
        {
            LeaveFullScreen();
        }

        CloseDrawer();
        _forwardsCard?.Close();
        _commandList?.Close();
        if (TryGroupOf(view) is not null)
        {
            Layout.SetFront(view);
        }

        TabGroup<IAppTab>? keyboard = TryGroupOf(view);
        foreach (IAppTab tab in Tabs)
        {
            TabGroup<IAppTab>? group = TryGroupOf(tab);
            bool shown = group is not null && ReferenceEquals(group.Front, tab);
            tab.IsShown = shown;
            tab.IsActive = shown && ReferenceEquals(group, keyboard);
            tab.Element.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }

        _active = view;
        ShowWindowTitle();
        if (!AppWindows.AnotherInFront(this))
        {
            TabUse.Now(view);
        }

        LayoutGroups();
        view.RefreshFocus();
        TakeKeyboardFromHidden(view);
        BringPillIntoView(view);
        RequestStripLayout();
    }

    private static readonly string? FocusTracePath =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } keyTrace ? keyTrace : null;

    private static readonly KeyCommand[] MenuCommands =
    [
        KeyCommand.SelectAll,
        KeyCommand.MarkText,
        KeyCommand.ArrangeTabs,
        KeyCommand.Forwards,
        KeyCommand.Files,
        KeyCommand.LogToFile,
        KeyCommand.ResetTerminal,
        KeyCommand.EditSession,
        KeyCommand.InputToAllTabs,
        KeyCommand.JoinAllTabs,
        KeyCommand.Settings,
        KeyCommand.FullScreen,
        KeyCommand.SendCommand,
        KeyCommand.ReopenClosed,
        KeyCommand.TabList,
    ];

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
        ApplyStateLook();
        if (WindowState == WindowState.Minimized)
        {
            QuestionPopup.IsOpen = false;
            LeaveFullScreen();
            return;
        }

        Root.ClearValue(WidthProperty); // minimised out of full screen it had one
        Root.ClearValue(HeightProperty);
        if (_questions.Current is not null)
        {
            ShowCurrentQuestion();
        }
    }

    /// <summary>
    /// A maximised window's frame lies off screen, so add a margin. Also at creation: a window starting maximised
    /// raises no StateChanged.
    /// </summary>
    private void ApplyStateLook()
    {
        bool maximized = WindowState == WindowState.Maximized;
        double border = System.Windows.Shell.WindowChrome.GetWindowChrome(this)?.ResizeBorderThickness.Left ?? 6;
        Root.Margin = maximized ? new Thickness(border) : new Thickness(0);
        ResizeGrip.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        MaximizeGlyph.Data = Geometry.Parse(maximized ? RestoreGlyphData : MaximizeGlyphData);
        string name = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeButton, name);
        MaximizeButton.ToolTip = name;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyStateLook();
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            _hwnd = source.Handle;
            source.AddHook(WindowProc);
            AppWindows.Register(this, source.Handle);
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmNcRButtonUp && wParam == HtCaption)
        {
            // A right-click on the title bar's free space opens the tab menu, as
            // the menu button does, instead of Windows' window menu (PLAN.md 7);
            // Alt+Space still opens that one.
            handled = true;
            // WPF does not track the mouse over the title bar, so "at the mouse" would be the top-left corner.
            long position = lParam.ToInt64();
            OpenTabMenuAt(new Point((short)(position & 0xFFFF), (short)((position >> 16) & 0xFFFF)));
            return IntPtr.Zero;
        }

        if (msg == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    MinMaxInfo mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                    double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                    double chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this)?.ResizeBorderThickness.Left ?? 6;
                    int border = (int)Math.Round(chrome * scale);
                    mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left - border;
                    mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top - border;
                    mmi.MaxSize.X = info.Work.Right - info.Work.Left + (border * 2);
                    mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top + (border * 2);
                    Marshal.StructureToPtr(mmi, lParam, false);
                }
            }
        }

        return IntPtr.Zero;
    }

    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmNcRButtonUp = 0x00A5;
    private static readonly IntPtr HtCaption = 2;
    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }
}
