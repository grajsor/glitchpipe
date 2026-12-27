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

    /// <summary>On a session's place, not the app's: its own window, or one that was and has not been moved since (PLAN.md 7.2).</summary>
    private bool OnSessionPlace => _ownWindow || (_placeOfOwn is { } place && NormalPlacement.IsAt(place));

    private static readonly HashSet<SessionView> s_filesOpening = [];
    private readonly QuestionLine _questions = new();
    private bool _closeConfirmed;

    /// <summary>Restart Now's swap is running: a close waits for it (the process must not exit mid-swap).</summary>
    private static bool _updating;

    /// <summary>Why the last Restart Now failed, in every window's card until the next one.</summary>
    private static string? _updateFailed = UpdateSwap.TakeFailure();
    private bool _sendToAll;
    private LastWindowsFile? _reopenAfterCrash;

    /// <summary>Counts what makes a running build of recorded tabs stop: a layout opened in its place, or the window's end.</summary>
    private int _tabsBuild;

    /// <summary>
    /// What the last run left and this one has not opened: a notice is still up, or the saved sessions cannot be read. It
    /// stays in the record, behind the windows that are open (PLAN.md 3.6).
    /// </summary>
    private static LastWindowsFile? s_toReopen;

    /// <summary><c>Reopen</c> was answered while the saved sessions could not be read: the crash is told once the tabs are open.</summary>
    private static Action? s_crashTold;
    private static bool s_tabsRecordable;
    private static bool s_startGone;

    /// <summary>The start waits for the answer to the crash notice.</summary>
    private static bool s_startHeld;
    private bool _openingOverlay;
    private bool _cardWaits; // for this window to come forward: then the card gets the keyboard
    private Question? _cardKeyboardFor; // the question that has had it
    private bool _cardGuarded; // what is typed on does not answer it (PLAN.md 7)
    private long _cardKeyboardAt; // for a second from here,
    private long _cardKeyAt; // and until half a second without a key
    private bool _cardMoved; // a Tab among those keys was held back
    private bool _cardFollows; // the next question of the copy that _cardAnswered was about
    private Question? _cardAnswered; // and no key went elsewhere since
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

    /// <summary>Tabs whose Save and Close is running: a second close does nothing (T67-14).</summary>
    private readonly HashSet<IAppTab> _closingTabs = [];

    /// <summary>The window's Save and Close or the layout's Save and Open is running: a second one does nothing (F6-5).</summary>
    private bool _savingForWindow;
    private static bool _rdpClipboardNoticed;
    private readonly IReadOnlyList<CommandTarget> _commandTargets;

    /// <summary>The parsed command line at startup: the drawer or the new dialog (PLAN.md 7).</summary>
    internal ParsedCommandLine? StartupCommand { get; set; }

    /// <summary>
    /// Every pill title's width for one strip, set from
    /// <see cref="TabStripLayout.TitleWidth"/> on the strip's container; it is
    /// inheritable, so the strip's pills and their titles read their own
    /// value (PLAN.md 7: pill title width is worked out per strip).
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

    /// <summary>Done once the startup tabs are built, or wait for a notice; a handoff before that waits for it.</summary>
    private readonly TaskCompletionSource _startupBegun = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Done while no recorded tabs are being built: a tab in the middle would keep a terminal from loading.</summary>
    private static Task s_restoring = Task.CompletedTask;

    /// <summary>
    /// The window's first drawing: the key trace's <c>window-shown</c> phase.
    /// Only then the start's own work begins (PLAN.md 7): the crash notice,
    /// the settings notice, the startup tabs, and at idle the jump list, so the window is on screen
    /// before its first tab is built. <c>first-idle</c> is queued at the idle
    /// priority after it: the earliest moment the app is on screen and has no
    /// queued work left (nightly 259).
    /// </summary>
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

        // Only now, or a report the notice tells of could be gone before it is read (PLAN.md 7).
        string? told = crash is null ? null : CrashReport.Newest();
        _ = Task.Run(() => CrashReport.RemoveOld(TimeSpan.FromDays(30), told));
        _ = Task.Run(() => LastTabs.RemoveGone(TimeSpan.FromDays(30)));
        if (_updateFailed is { } failed)
        {
            AskNotice(failed, "OK", () => { }); // the old version, back after an update: it would look like the new one
        }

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

    /// <summary>
    /// The window's groups (PLAN.md 7): group 1's tabs are the title bar's
    /// strip (kept in <see cref="TabInfos"/>), every other group has its own
    /// strip in its rectangle. One group behaves exactly as before groups.
    /// </summary>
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

    /// <summary>A view becomes a tab: its pill, its host, selected, and the empty state goes.</summary>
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

    /// <summary>Unsubscribes what <see cref="Attach"/> hung on a tab and forgets it.</summary>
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

    /// <summary>
    /// Subscribes what this window hangs on a tab and records every removal,
    /// so moving the tab to another window hands the same handlers over.
    /// </summary>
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
            // Every session tab, the connection dialog's too (review F080).
            // Ctrl+Alt+Break in the remote desktop: the control asks to go or to
            // leave from its own idea of full screen, which is wrong when full
            // screen came from the menu or the app's key. Each press toggles the
            // app's own full screen instead (PLAN.md 3.13).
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

    /// <summary>Updates each tab's input mark and `input to N tabs` count.</summary>
    private void RecomputeInputTargets()
    {
        List<SessionView> receivers = _sendToAll
            ? [.. Tabs.OfType<SessionView>().Where(view => view.HasShell && !view.IsLocal && !view.LeftOut)]
            : [];
        foreach (SessionView view in Tabs.OfType<SessionView>())
        {
            bool receives = receivers.Contains(view);
            view.ShowsInputToggle = _sendToAll && view.HasShell && !view.IsLocal;
            view.ReceivesInput = receives;
            view.SetInputToTabs(receives ? receivers.Count : 0);
        }
    }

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
    ];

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
    /// The maximised window's margin (its frame lies past the screen's edges), grip and
    /// caption button. Also at the window's creation: a window that starts maximised
    /// raises no StateChanged, and its edges were drawn off screen.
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
            // The click's own screen position: WPF does not track the mouse
            // over the title bar, so after a menu has closed it no longer knows
            // where it is and "at the mouse" lands in the top-left corner.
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
