using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Media;
using System.Windows.Media.Media3D;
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
    private static bool _updateDismissed;
    private static bool _updateChecking;
    private static string? _updateDownloading; // the release the user clicked for in About, while it comes
    private static DispatcherTimer? _updateTimer;
    private static long _updateCountedFrom; // the start's check, or its time with none; then each one the timer made
    private static UpdateResult? _updateResult;
    private static DispatcherTimer? _buildAgeTimer;

    /// <summary>The local program's box, while it is open (PLAN.md 3.15).</summary>
    private ModalDialog? _localProgramDialog;
    private Overlay? _forwardsCard;
    private SettingsPage? _settingsContent;
    private static SettingsPage? _settingsCachePage;
    private Overlay? _importSheet;
    private ImportSheet? _importContent;
    private Overlay? _exportSheet;
    private ExportSheet? _exportContent;
    private IAppTab? _active;
    private bool _fullScreen;
    private SessionView? _fullScreenView;
    private WindowPlacement? _fullScreenRestore;

    /// <summary>The placement to save: in full screen the one from before it, never the monitor's size.</summary>
    private WindowPlacement NormalPlacement => _fullScreenRestore ?? WindowPlacement.FromWindow(this);

    private GridLength _fullScreenHeaderHeight;
    private Thickness _fullScreenResizeBorder;
    private double _fullScreenCaptionHeight;
    private DispatcherTimer? _fullScreenTimer;
    private RdpKeyHook? _rdpKeyHook;
    private Rect _fullScreenMonitor;
    private DateTime _fullScreenEnteredAt;
    private DateTime? _stripOnSince;
    private DateTime? _stripAwaySince;
    private bool _stripWasShown;
    private bool _rdpStripPinned;
    private WindowChrome? _fullScreenChrome;
    private SessionView? _pendingView;
    private SessionView? _ownTab;
    private bool _ownWindow;
    private WindowPlacement? _placeOfOwn; // where it stood when it stopped being a session's own

    /// <summary>On a session's place, not the app's: its own window, or one that was and has not been moved since (PLAN.md 7.2).</summary>
    private bool OnSessionPlace => _ownWindow || (_placeOfOwn is { } place && NormalPlacement.IsAt(place));

    private static readonly HashSet<SessionView> s_filesOpening = [];
    private readonly QuestionLine _questions = new();
    private Question? _shownQuestion;
    private bool _closeConfirmed;

    /// <summary>Restart Now's swap is running: a close waits for it (the process must not exit mid-swap).</summary>
    private static bool _updating;

    /// <summary>Why the last Restart Now failed, in every window's card until the next one.</summary>
    private static string? _updateFailed = UpdateSwap.TakeFailure();
    private bool _sendToAll;
    private LastWindowsFile? _reopenAfterCrash;

    /// <summary>The start's notice offered the last tabs: only its answer brings them back.</summary>
    private bool _askedToReopen;

    /// <summary>Counts what makes a running build of recorded tabs stop: a layout opened in its place, or the window's end.</summary>
    private int _tabsBuild;

    /// <summary>
    /// What the last run left and this one has not opened: a notice is still up, or the saved sessions cannot be read. It
    /// stays in the record, behind the windows that are open (PLAN.md 3.6).
    /// </summary>
    private static LastWindowsFile? s_toReopen;

    /// <summary>The start could not read the saved sessions: it goes on once a drawer can, in whichever window.</summary>
    private static bool s_startWaitsForSessions;

    /// <summary>The start was asked for something of its own: no startup sessions (PLAN.md 7.2).</summary>
    private static bool s_skipsStartup;

    /// <summary><c>Reopen</c> was answered while the saved sessions could not be read: the crash is told once the tabs are open.</summary>
    private static Action? s_crashTold;
    private static bool s_tabsRecordable;
    private static bool s_startGone;

    /// <summary>The start waits for the answer to the crash notice.</summary>
    private static bool s_startHeld;
    private bool _openingOverlay;
    private IInputElement? _focusBeforeAsk;
    private long _confirmShownAt;
    private bool _cardWaits; // for this window to come forward: then the card gets the keyboard
    private Question? _cardKeyboardFor; // the question that has had it
    private bool _cardGuarded; // what is typed on does not answer it (PLAN.md 7)
    private long _cardKeyboardAt; // for a second from here,
    private long _cardKeyAt; // and until half a second without a key
    private bool _cardMoved; // a Tab among those keys was held back
    private bool _cardFollows; // the next question of the copy that _cardAnswered was about
    private Question? _cardAnswered; // and no key went elsewhere since
    private long _cardAnsweredAt;
    private const int TypedOnMs = 1000;
    private const int TypingPauseMs = 500;
    private const int TypedOnMostMs = 3000;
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

    /// <summary>
    /// <c>SSH_KEY_TRACE=&lt;file&gt;</c> logs every key-down the app's UI thread
    /// sees, so a chord test that does nothing can say whether its key reached
    /// the app at all (2026-11-28). The driver's marker message is logged too,
    /// so a chord can end after the app has drained everything it posted.
    /// </summary>
    private static bool s_keyTraceInstalled;

    private static void TraceKeys()
    {
        string? path = Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } given ? given : null;
        if (path is null || s_keyTraceInstalled)
        {
            return;
        }

        s_keyTraceInstalled = true;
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

            // Keys typed at a hidden login question or into a password box are
            // secret: the trace leaves them out.
            if (LoginPrompt.HiddenOpen > 0 || Keyboard.FocusedElement is PasswordBox)
            {
                return;
            }

            AppendKeyTrace(path, $"key=0x{(long)msg.wParam:X2} hwnd=0x{msg.hwnd:X} time={msg.time}");
        };
    }

    /// <summary>The driver's no-op message; its trace line proves the posted keys ahead of it were drained.</summary>
    private const uint ChordMarkerMessage = 0x8001;

    private static void AppendKeyTrace(string path, string line) => KeyTraceFile.Append(path, line);

    // ---------------------------------------------------------------- drawer

    private void DrawerButton_Click(object sender, RoutedEventArgs e) => ToggleDrawer();

    /// <summary>The drawer button's tooltip names its key, as Settings has it (PLAN.md 4.2).</summary>
    /// <summary>The header buttons' tooltips name their keys, as the Keyboard page has them; a command with no key names none.</summary>
    private void ShowKeys()
    {
        KeyMap keys = AppSettings.Current.KeyMap;
        DrawerButton.ToolTip = WithKey("saved sessions", keys.Text(KeyCommand.Sessions));
        foreach (GroupStrip strip in _strips.Values)
        {
            strip.Plus.ToolTip = NewTabTip();
        }
    }

    private static string NewTabTip() => WithKey("new tab", AppSettings.Current.KeyMap.Text(KeyCommand.NewTab));

    /// <summary><c>what · key</c>, or just <c>what</c> when the key is none.</summary>
    internal static string WithKey(string what, string key) => key.Length > 0 ? $"{what} · {key}" : what;

    /// <summary>The drawer's button and its key (Settings, Shift+Tab by default) toggle it (PLAN.md 4.2).</summary>
    private void ToggleDrawer()
    {
        if (_drawer.IsOpen)
        {
            _drawer.Close();
            return;
        }

        _drawerContent.Reload();
        LeaveFullScreen();
        OpenDrawer();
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
        if (!_drawerContent.HasSessionsOrReason)
        {
            // Deferred: a tab never shown before has not been laid out yet.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, view.FocusTarget);
            return;
        }

        LeaveFullScreen();
        OpenDrawer(newTab: true);
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
    }

    private async void OpenSaved(SavedSession session)
    {
        CloseDrawer();
        await OpenSavedWhereItBelongsAsync(session, pending: null);
    }

    /// <summary>
    /// Enter on the drawer's filter with no matching session: a typed
    /// <c>user@host[:port]</c> opens as one command-line target does, in a new
    /// tab (PLAN.md 4.2). A refused target never reaches this: the drawer keeps
    /// it with its message.
    /// </summary>
    private void QuickConnect(CommandTarget target)
    {
        CloseDrawer();
        _ = OpenTargetsAsync([target]);
    }

    private void OpenSavedInNewTab(SavedSession session)
    {
        CloseDrawer();
        OpenInNewTab(session);
    }

    /// <summary>The drawer's local entry: a new tab runs the local program (PLAN.md 3.15).</summary>
    private async void OpenLocal()
    {
        CloseDrawer();
        if (AddTab() is { } view)
        {
            SelectTab(view);
            _ = await view.StartLocalTabAsync();
        }
    }

    /// <summary>
    /// A shell picked from the launch card's list (PLAN.md 3.15): saved as the
    /// local program, as the box saves it (its font is kept), and launched.
    /// </summary>
    private void PickLocalProgram(string program)
    {
        AppSettings before = AppSettings.Current;
        try
        {
            _ = AppSettings.Update(latest => latest with { LocalProgram = program }, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _drawerContent.ShowStatus($"settings could not be saved: {ex.Message}");
            return;
        }

        _drawerContent.RefreshLocalTip();
        AppSettings after = AppSettings.Current;
        SettingsChanged(before, after);

        OpenLocal();
    }

    /// <summary>
    /// The local program's box (PLAN.md 3.15): the local entry's Edit… and
    /// Edit Session… on a local tab. A running local tab keeps its program;
    /// the saved one is used at the next start or restart.
    /// </summary>
    private void EditLocalProgram()
    {
        LeaveFullScreen();
        if (_localProgramDialog is { } already)
        {
            already.Activate();
            return;
        }

        if (!CanOpenDialog())
        {
            BringForwardConnectionForm();
            return;
        }

        if (_settingsDialog is { } settings)
        {
            settings.Activate();
            return;
        }

        CloseDrawer();
        AppSettings before = AppSettings.Current;
        var content = new LocalProgramPage();
        var dialog = new ModalDialog(this, content, "local program", "LocalProgramDialog");
        content.CancelRequested += dialog.RequestCancel;
        content.Saved += closes =>
        {
            _drawerContent.RefreshLocalTip();

            // As Settings does on Save: every window's tabs take what changed (a local tab its font).
            AppSettings after = AppSettings.Current;
            SettingsChanged(before, after);

            before = after;
            if (closes)
            {
                CloseLocalProgram(dialog);
            }
        };
        dialog.Cancelled += () => CloseLocalProgram(dialog);
        _localProgramDialog = dialog;
        dialog.ShowOver();
    }

    /// <summary>Closes the local program's box; the keyboard goes back to the active tab.</summary>
    private void CloseLocalProgram(ModalDialog dialog)
    {
        if (!ReferenceEquals(_localProgramDialog, dialog))
        {
            return;
        }

        _localProgramDialog = null;
        dialog.CloseForm();
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>Edit fills the pending dialog, filled in; it does not connect.</summary>
    private void EditSaved(SavedSession session)
    {
        LeaveFullScreen();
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
        DrawerTargetPopup.IsOpen = false;
        SetDrawerOpen(false);
        if (!_openingOverlay && WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }

        if (_drawerContent.IsKeyboardFocusWithin && !QuestionCardOpen)
        {
            _ = Focus(); // it slides out for a moment yet, and a tab that opens now may have the keyboard
        }
    }

    private void CloseDrawer()
    {
        if (_drawer.IsOpen)
        {
            _drawer.Close();
        }
    }

    /// <summary>
    /// Opens the drawer where the current keyboard group's next tab goes
    /// (PLAN.md 7, drawerPlacement), with its under-the-+ border and, over two
    /// groups, the full-height drawer's landing mark.
    /// </summary>
    /// <param name="newTab">
    /// A new tab's launcher (<c>+</c>, <c>Ctrl+Shift+T</c>) follows
    /// <c>drawerPlacement</c>; every other opening (the drawer button among
    /// them) is the classic full-height drawer with no mark (the user,
    /// 2026-12-16).
    /// </param>
    private void OpenDrawer(bool newTab = false)
    {
        DrawerPlacement placement = newTab ? AppSettings.Current.DrawerPlacement : DrawerPlacement.Window;
        _drawerPlacement = placement;
        (_, _, Rect target, _, bool multiple) = DrawerGeometry();
        _drawerContent.SetDropDown(placement == DrawerPlacement.Plus);
        if (newTab && placement == DrawerPlacement.Window && multiple)
        {
            ShowDrawerTarget(target);
        }
        else
        {
            DrawerTargetPopup.IsOpen = false;
        }

        _drawer.Open();
    }

    /// <summary>
    /// The keyboard group's content rectangle and its strip's <c>+</c> left,
    /// in ContentArea's coordinates; with one group or no keyboard tab the
    /// group is the whole content area.
    /// </summary>
    private (Rect Area, Rect Group, Rect GroupInGrid, double PlusLeft, bool Multiple) DrawerGeometry()
    {
        Rect area = new(0, 0, Math.Max(0, ContentArea.ActualWidth), Math.Max(0, ContentArea.ActualHeight));
        TabGroup<IAppTab>? keyboard = _active is null ? null : TryGroupOf(_active);
        bool multiple = Layout.Groups.Count > 1 && keyboard is not null;
        Rect group;
        Rect inGrid;
        if (multiple)
        {
            Rect rect = Layout.Arrange(ContentSize)[keyboard!];
            Rect content = rect.Top <= 0.5
                ? rect
                : new Rect(rect.X, rect.Y + TabLayout<IAppTab>.StripHeight, rect.Width, Math.Max(0, rect.Height - TabLayout<IAppTab>.StripHeight));
            inGrid = content;
            Point at = TabHostsGrid.TranslatePoint(new Point(content.X, content.Y), ContentArea);
            group = new Rect(at.X, at.Y, content.Width, content.Height);
        }
        else
        {
            group = area;
            inGrid = new Rect(0, 0, ContentSize.Width, ContentSize.Height);
        }

        TabGroup<IAppTab>? stripGroup = multiple ? keyboard : Layout.Groups.Count > 0 ? Layout.Groups[0] : null;
        double plusLeft = 0;
        if (stripGroup is not null && _strips.TryGetValue(stripGroup, out GroupStrip? strip))
        {
            plusLeft = strip.Plus.TranslatePoint(new Point(0, 0), ContentArea).X;
        }

        return (area, group, inGrid, plusLeft, multiple);
    }

    /// <summary>The placement of the drawer's current opening (OpenDrawer).</summary>
    private DrawerPlacement _drawerPlacement = DrawerPlacement.Window;

    private (Rect Bounds, bool Slides, bool FitsContent) PlaceDrawer()
    {
        DrawerPlacement placement = _drawerPlacement;
        (Rect area, Rect group, _, double plusLeft, _) = DrawerGeometry();
        // Under the + the drawer sizes to its content; Bounds caps it at the
        // content area's bottom (the list scrolls inside). Other placements
        // still fill their group or the window.
        double desired = double.PositiveInfinity;
        Rect bounds = DrawerPlacing.Bounds(placement, area, group, plusLeft, desired);
        if (FocusTracePath is not null)
        {
            AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} drawer-place {placement} desired={desired:F0} group={group} bounds={bounds}"));
        }

        return (bounds, placement != DrawerPlacement.Plus, placement == DrawerPlacement.Plus);
    }

    /// <summary>Draws the landing mark over the keyboard group's content, as the drop highlight does.</summary>
    private void ShowDrawerTarget(Rect rect)
    {
        DrawerTargetBox.Width = Math.Max(1, rect.Width);
        DrawerTargetBox.Height = Math.Max(1, rect.Height);
        Point screen = TabHostsGrid.PointToScreen(new Point(rect.X, rect.Y));
        double scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        DrawerTargetPopup.HorizontalOffset = screen.X / scale;
        DrawerTargetPopup.VerticalOffset = screen.Y / scale;
        DrawerTargetPopup.IsOpen = true;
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
            if (ReferenceEquals(current, DrawerButton) || _strips.Values.Any(strip => ReferenceEquals(current, strip.Plus)))
            {
                return true;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }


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

    private bool _questionPlacementQueued;

    /// <summary>True while a placement runs: the layout it forces must not ask for another.</summary>
    private bool _placingQuestionCard;

    /// <summary>Set by a move: the card's offsets do not make WPF follow it, so it needs the nudge.</summary>
    private bool _questionCardMoved;

    /// <summary>
    /// Asks for one placement of the open card at the end of the current
    /// layout burst: a resize, move or scroll arrives many times while the
    /// window drags or the strip changes, and each placement runs
    /// <c>UpdateLayout</c> (nightly 259: 1 177 queued operations in one test).
    /// <c>Loaded</c> runs after layout and before render, so the card still
    /// lands in the same frame.
    /// </summary>
    private void RequestQuestionCardPlacement(bool moved = false)
    {
        // A move is remembered even while one of the others is queued: a size
        // and a move can arrive in one burst, and the placement that follows
        // must still nudge (or the Relative popup keeps its screen place).
        _questionCardMoved |= moved;

        // A placement runs UpdateLayout and BringIntoView, which raise the same
        // size and scroll events again; asking from inside one of them would
        // queue the next placement and keep the UI thread above Input in a loop
        // (VM diagnosis, run 262: 973 placements, all changed=False, while
        // ui-ms was 940 for ten seconds).
        if (!QuestionPopup.IsOpen || _questionPlacementQueued || _placingQuestionCard)
        {
            return;
        }

        _questionPlacementQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _questionPlacementQueued = false;
            bool nudge = _questionCardMoved;
            _questionCardMoved = false;
            PlaceQuestionCard(nudge);
        });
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

    /// <summary>
    /// Sessions marked "connect at startup" open in their own tabs, in folder
    /// and name order, and connect; a tab that needs the user asks in place
    /// and the next one carries on (PLAN.md 3.6). Without any, one new tab.
    /// </summary>
    private async Task OpenStartupTabsAsync()
    {
        try
        {
            await OpenStartupTabsCoreAsync();
        }
        finally
        {
            // Every way out (and an exception) turns recording on, so a window
            // with no startup tabs still writes tabs.json.
            s_tabsRecordable = true;
            _startupBegun.TrySetResult();
            RecordTabs();
        }
    }

    private async Task OpenStartupTabsCoreAsync()
    {
        LastWindowsFile recorded = _reopenAfterCrash ??
            (AppSettings.Current.ReopenTabs && !_askedToReopen ? s_toReopen ?? LastTabs.ReadAll() : LastWindowsFile.Empty);
        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        bool waits = loaded.Error is not null && recorded.NamesSessions;
        s_toReopen = waits || AnyOpenable(recorded, loaded.Sessions) ? recorded : null;
        s_startWaitsForSessions = loaded.Error is not null;
        s_skipsStartup = _commandTargets.Count > 0 || StartupCommand is { NewConnection: true } or { OpenDrawer: true } or { Link: not null };
        if (s_skipsStartup)
        {
            await WaitForNoticesAsync();
            await s_restoring;

            // A notice may have stood for hours: the sessions as they are now.
            loaded = SavedSessionStore.Shared.Read();
            s_startWaitsForSessions = loaded.Error is not null;
            waits = s_startWaitsForSessions && s_toReopen is { NamesSessions: true };
            if (!waits && !(s_toReopen is { } last && AnyOpenable(last, loaded.Sessions)))
            {
                Reopened();
            }

            _reopenAfterCrash = waits ? null : s_toReopen;
            bool connects = false;
            Task restored = Task.CompletedTask;
            if (_commandTargets.Count > 0)
            {
                await OpenCommandTargetsAsync(RestoreBesideAsync);
                if (s_startWaitsForSessions && !connects)
                {
                    OpenLauncherOrDialog(); // a session's name means nothing now: this says why
                }
            }
            else
            {
                await RestoreBesideAsync([]);
                if (StartupCommand is { Link: { } link })
                {
                    AskAboutLink(link);
                }
                else if (StartupCommand is { NewConnection: true })
                {
                    OpenNewConnection(null);
                }
                else
                {
                    OpenLauncherOrDialog();
                }
            }

            await restored;
            return;

            // The last tabs, up to where they connect; what the user asked for keeps the keyboard.
            async Task RestoreBesideAsync(IReadOnlyList<LastTab> asked)
            {
                connects = asked.Count > 0;
                if (_reopenAfterCrash is { } left)
                {
                    var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    restored = RestoreWindowsAsync(left.Without(OpenRecords().Concat(asked)), loaded.Sessions, [], front: FrontTab(), built: built);
                    _ = await Task.WhenAny(restored, built.Task);
                }
            }
        }

        List<SavedSession> startup = [.. SavedSessionStore.InStartupOrder(loaded.Sessions)];
        if (waits || (startup.Count == 0 && s_toReopen is null))
        {
            await WaitForNoticesAsync();
            await GoOnWithStartAsync(); // a notice may have stood for hours: perhaps they can be read by now
            if (Tabs.Count == 0)
            {
                OpenLauncherOrDialog();
            }

            return;
        }

        await RestoreWindowsAsync(recorded, loaded.Sessions, startup);
        if (s_startWaitsForSessions && Tabs.Count > 0)
        {
            OpenLauncherOrDialog(); // the typed targets are back; this says why the rest is not
        }
    }

    /// <summary>The saved sessions can be read after a start that could not: what that start could not open.</summary>
    private async Task GoOnWithStartAsync()
    {
        await s_restoring; // a tab that does not connect yet has no name in the record, and would come twice
        if (!s_startWaitsForSessions)
        {
            return;
        }

        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        if (loaded.Error is not null)
        {
            return; // gone again since: nothing of the last tabs could open, and they stay in the record
        }

        s_startWaitsForSessions = false;
        List<SavedSession> startup = s_skipsStartup ? [] : [.. SavedSessionStore.InStartupOrder(loaded.Sessions)];
        LastWindowsFile recorded = (s_toReopen ?? LastWindowsFile.Empty).Without(OpenRecords());
        if (startup.Count > 0 || AnyOpenable(recorded, loaded.Sessions))
        {
            bool drawer = _drawer.IsOpen;
            bool underPlus = _drawerPlacement != DrawerPlacement.Window;
            var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = await Task.WhenAny(RestoreWindowsAsync(recorded, loaded.Sessions, startup, front: FrontTab(), built: built), built.Task);
            if (drawer && IsEnabled && ReferenceEquals(AppWindows.Last, this))
            {
                ReopenDrawer(reload: false, underPlus); // the tabs closed it, and the user was in it: with its message
            }
        }
        else
        {
            Reopened();
            RecordTabs();
        }
    }

    /// <summary>Nothing of the last run waits any more; a crash whose tabs these were is told.</summary>
    private static void Reopened()
    {
        s_toReopen = null;
        s_crashTold?.Invoke();
        s_crashTold = null;
    }

    /// <summary>The tab in front in the window used last, or in another one when that has none.</summary>
    private static IAppTab? FrontTab() =>
        AppWindows.Last?._active ?? AppWindows.All.Select(window => window._active).FirstOrDefault(tab => tab is not null);

    /// <summary>The tabs that are open now, as the record names them.</summary>
    private static IEnumerable<LastTab> OpenRecords() => AppWindows.All.SelectMany(window => window.CurrentRecord().Tabs);

    /// <summary>The crash notice's openable rule plus the local tab: a session that still exists, a typed target, or local.</summary>
    internal static bool IsOpenable(LastTab tab, IReadOnlyList<SavedSession> sessions, bool includeLocal)
    {
        if (includeLocal &&
            string.Equals(tab.Protocol, "local", StringComparison.OrdinalIgnoreCase) &&
            tab.Session.Length == 0 &&
            tab.Target.Length == 0)
        {
            return true;
        }

        return tab.Session.Length > 0
            ? sessions.Any(session => string.Equals(session.Name, tab.Session, StringComparison.OrdinalIgnoreCase))
            : tab.Target.Length > 0;
    }

    private static bool AnyOpenable(LastWindowsFile recorded, IReadOnlyList<SavedSession> sessions) =>
        // Local tabs alone open the launcher, as before windows; beside a remote tab they come back too.
        recorded.Windows.Any(window => window.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: false)));

    /// <summary>
    /// Restores every recorded window (PLAN.md 7.2): window 0 into this one
    /// (startup sessions join it), each later one with at least one openable
    /// entry into an open window of its own, builds in reading order and all
    /// connects together; the window active last is brought forward at the end.
    /// </summary>
    /// <param name="front">The tab that keeps the keyboard, whatever the record says.</param>
    /// <param name="built">Done once every tab is there, before the connects.</param>
    private async Task RestoreWindowsAsync(
        LastWindowsFile recorded,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        IAppTab? front = null,
        TaskCompletionSource? built = null)
    {
        var reopened = new List<(LastTab Record, SessionView View)>();
        var starts = new Dictionary<SessionView, Task>();
        var openings = new List<Task>();
        var byRecord = new Dictionary<int, MainWindow>();
        IAppTab? inFront = front is null ? null : _active; // stays so here when the keyboard is for another window
        WindowPlacement firstBounds = WindowPlacement.FromWindow(this);
        // An unused first window in the record (no openable entry) does not take the first window.
        // Nor is a later one taken for it when it has tabs already.
        int first = Tabs.Count > 0 ? 0 : Math.Max(0, recorded.Windows.ToList().FindIndex(window => window.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true))));
        LastWindow firstRecord = recorded.Windows.Count > 0
            ? recorded.Windows[first]
            : new LastWindow(LastTabsFile.Empty, null);
        if (firstRecord.Placement is { } firstPlacement)
        {
            WindowPlacement.Put(this, WindowPlacement.OnScreens(firstPlacement));
        }

        bool firstRecordOpensNothing = !firstRecord.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true));
        static bool Records(LastWindow window, SavedSession session) => window.Tabs.Tabs.Any(tab =>
            string.Equals(tab.Session, session.Name, StringComparison.OrdinalIgnoreCase));
        List<SavedSession> unrecorded = [.. startup.Where(session => !recorded.Windows.Any(window => Records(window, session)))];
        List<SavedSession> ownStartup = [.. unrecorded.Where(session => session.OwnWindow)];
        // The ones it records itself too: the marked one gets the keyboard when the record names no tab.
        List<SavedSession> startupForFirst = [.. startup.Where(session =>
            Records(firstRecord, session) || (!session.OwnWindow && unrecorded.Contains(session)))];
        if (firstRecordOpensNothing && startupForFirst.Count == 0 && ownStartup.Count > 0 && Tabs.Count == 0)
        {
            SavedSession own = ownStartup[0];
            startupForFirst.Add(own);
            ownStartup.RemoveAt(0);
            if (SessionWindows.Find(own.Name) is { } ownPlace)
            {
                SaveWindowFile(this);
                WindowPlacement.Put(this, WindowPlacement.OnScreens(ownPlace));
            }
        }

        bool openedOwnWindows = false;
        // Every window's connects wait until the last window is built (PLAN.md 7.2).
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s_restoring = restoring.Task;
        Closed += (_, _) => restoring.TrySetResult(); // nobody waits for the rest of a closed window
        try
        {
            RestoreShare firstShare = new(reopened, starts) { Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Go = go.Task };
            openings.Add(OpenRecordedTabsAsync(firstRecord.Tabs, sessions, startupForFirst, share: firstShare));
            byRecord[first] = this;
            await firstShare.Built.Task;
            openedOwnWindows |= MarkOwnRestoredWindow(this, sessions);

            for (int index = first + 1; index < recorded.Windows.Count; index++)
            {
                LastWindow windowRecord = recorded.Windows[index];
                if (!windowRecord.Tabs.Tabs.Any(tab => IsOpenable(tab, sessions, includeLocal: true)))
                {
                    continue;
                }

                WindowPlacement place = firstBounds.Beside(index);
                if (windowRecord.Placement is { } kept)
                {
                    // Those of a monitor that is gone would all open centred, one exactly over the other.
                    place = WindowPlacement.IsOnScreens(kept) ? kept : place with { Maximized = kept.Maximized };
                }

                MainWindow window = OpenWindow(WindowPlacement.OnScreens(place), launcher: false);
                RestoreShare share = new(reopened, starts) { Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Go = go.Task };
                Task opening = window.OpenRecordedTabsAsync(windowRecord.Tabs, sessions, [], share: share);
                openings.Add(opening);
                await share.Built.Task;
                if (window.Tabs.Count == 0)
                {
                    window._closeConfirmed = true;
                    window.Close();
                }
                else
                {
                    byRecord[index] = window;
                    openedOwnWindows |= MarkOwnRestoredWindow(window, sessions);
                }
            }

            for (int offset = 0; offset < ownStartup.Count; offset++)
            {
                SavedSession session = ownStartup[offset];
                int index = AppWindows.All.Count;
                MainWindow window = OpenWindow(WindowPlacement.OnScreens(SessionWindows.Find(session.Name) ?? firstBounds.Beside(index)), launcher: false);
                RestoreShare share = new(reopened, starts) { Built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Go = go.Task };
                openings.Add(window.OpenRecordedTabsAsync(LastTabsFile.Empty, sessions, [session], share: share));
                await share.Built.Task;
                if (window.Tabs.Count == 0)
                {
                    window._closeConfirmed = true;
                    window.Close();
                }
                else
                {
                    openedOwnWindows |= MarkOwnRestoredWindow(window, sessions);
                }
            }

            MainWindow active = this;
            if (recorded.Windows.Count > 0 && byRecord.TryGetValue(recorded.Active, out MainWindow? recordedActive))
            {
                active = recordedActive;
            }
            else if (SavedSessionStore.ActiveStartup(startup) is { } activeStartup &&
                AppWindows.All.FirstOrDefault(window => window.Tabs.OfType<SessionView>().Any(tab =>
                    string.Equals(SessionNameOf(tab), activeStartup.Name, StringComparison.OrdinalIgnoreCase))) is { } startupWindow)
            {
                active = startupWindow;
            }

            if (inFront is not null && Tabs.Contains(inFront))
            {
                SelectTab(inFront);
            }

            if (front is not null && AppWindows.Holding(front) is { } holder)
            {
                holder.SelectTab(front);
                active = holder;
            }

            // Activate, not BringForward: its Focus() would take the keyboard from
            // the terminal a startup connect has just focused (gate 759).
            if (!ReferenceEquals(active, this) || openedOwnWindows)
            {
                _ = active.Activate();
            }
        }
        finally
        {
            StartupTrace.Mark("restore-built");
            go.TrySetResult();

            // Every restored tab exists now: recording starts here, not after
            // every connect and its questions, which may wait for good (review F026).
            // A second start's tab in the middle would keep a terminal from loading.
            Reopened();
            s_tabsRecordable = true;
            _startupBegun.TrySetResult();
            restoring.TrySetResult();
            built?.TrySetResult();
        }

        await Task.WhenAll(openings);
    }

    private static bool MarkOwnRestoredWindow(MainWindow window, IReadOnlyList<SavedSession> sessions)
    {
        if (window.Tabs.Count != 1 || window.Tabs[0] is not SessionView tab)
        {
            return false;
        }

        string name = SessionNameOf(tab);
        if (name.Length == 0 || !sessions.Any(session =>
            session.OwnWindow && string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        window._ownTab = tab;
        window._ownWindow = true;
        return true;
    }

    /// <summary>Connects one prepared startup tab; a failure is reported by the tab itself.</summary>
    private static async Task StartupTabAsync(SessionView view, SavedSession session)
    {
        StartupTrace.Mark("restore-connects");
        try
        {
            await view.OpenSavedSessionAsync(session);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // The tab's own connect path reports the failure; one bad startup
            // session must not become an observed task.
        }
    }

    /// <summary>The connection starts and duplicate waits shared across the windows of one restore (PLAN.md 7.2).</summary>
    internal sealed class RestoreShare
    {
        public RestoreShare(
            List<(LastTab Record, SessionView View)>? reopened = null,
            Dictionary<SessionView, Task>? starts = null)
        {
            Reopened = reopened ?? [];
            Starts = starts ?? [];
        }

        public List<(LastTab Record, SessionView View)> Reopened { get; }

        public Dictionary<SessionView, Task> Starts { get; }

        public TaskCompletionSource? Built { get; set; }

        /// <summary>Done once every window of the restore is built: only then do the connects start.</summary>
        public Task Go { get; init; } = Task.CompletedTask;
    }

    /// <summary>
    /// Builds the window's tabs in the record's order (PLAN.md 3.6): every
    /// recorded terminal tab where it was, a connect-at-startup session that is
    /// in the record in its recorded place and one that is not at the end of the
    /// keyboard group, then the recorded layout, then the keyboard's tab, and
    /// only then the connects, together. A layout's record (<paramref name="fromLayout"/>)
    /// adds no startup tabs and opens no launcher; the answer is how many tabs
    /// it made.
    /// </summary>
    private async Task<int> OpenRecordedTabsAsync(
        LastTabsFile recorded,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        bool fromLayout = false,
        RestoreShare? share = null)
    {
        share ??= new RestoreShare();
        try
        {
            return await OpenRecordedTabsCoreAsync(recorded, sessions, startup, fromLayout, share);
        }
        finally
        {
            _ = share.Built?.TrySetResult();
        }
    }

    private async Task<int> OpenRecordedTabsCoreAsync(
        LastTabsFile recorded,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> startup,
        bool fromLayout,
        RestoreShare share)
    {
        int build = _tabsBuild;
        List<(LastTab Record, SavedSession? Session)> opens = [];
        foreach (LastTab record in recorded.Tabs)
        {
            if (record.Session.Length == 0 && record.Target.Length == 0)
            {
                // A damaged entry's place: nothing opens, and the layout's
                // later indexes stay theirs (vetting C-4).
                opens.Add((record, null));
                continue;
            }

            SavedSession? session = record.Session.Length > 0
                ? sessions.FirstOrDefault(item => string.Equals(item.Name, record.Session, StringComparison.OrdinalIgnoreCase))
                : null;
            opens.Add((record, session));
        }

        // A connect-at-startup session that is not in the record joins at the end.
        if (!fromLayout)
        {
            foreach (SavedSession session in startup)
            {
                if (!opens.Exists(open => string.Equals(open.Record.Session, session.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    opens.Add((LastTab.OfSession(session.Name), session));
                }
            }
        }

        var pending = new List<(SessionView View, SavedSession Session)>();
        var locals = new List<SessionView>();
        var tabsByIndex = new List<IAppTab?>();
        var duplicates = new List<(SessionView Copy, SessionView Original)>();
        // The sessions met so far, by name: a Duplicate shares the nearest
        // earlier one's connection, and the tab has not adopted its session yet.
        // This window's entries feed the active-startup lookup; the shared list
        // spans every restored window.
        List<(string Name, SessionView View)> ownReopened = [];
        int created = Tabs.Count;
        foreach ((LastTab record, SavedSession? session) in opens)
        {
            if (build != _tabsBuild)
            {
                return 0;
            }

            if (record.Session.Length == 0 && string.Equals(record.Protocol, "local", StringComparison.Ordinal))
            {
                // A local tab comes back started: there is nothing to ask (PLAN.md 3.15).
                if (AddTab() is { } localView)
                {
                    localView.MakeLocal();
                    tabsByIndex.Add(localView);
                    try
                    {
                        await localView.PrepareTerminalAsync();
                        locals.Add(localView);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
                    {
                        localView.ShowStartupError($"terminal could not start: {ex.Message}");
                    }
                }
                else
                {
                    tabsByIndex.Add(null);
                }

                continue;
            }

            if (record.Session.Length == 0 && record.Target.Length == 0)
            {
                tabsByIndex.Add(null);
                continue;
            }

            if (record.Duplicate)
            {
                // A duplicate reopens after its original, once that tab is connected.
                SessionView? original = null;
                for (int i = share.Reopened.Count - 1; i >= 0; i--)
                {
                    if (share.Reopened[i].Record.NamesSame(record))
                    {
                        original = share.Reopened[i].View;
                        break;
                    }
                }

                if (original is not null)
                {
                    if (AddTab() is { } copy)
                    {
                        copy.WaitsAs = record;
                        tabsByIndex.Add(copy);
                        duplicates.Add((copy, original));
                        try
                        {
                            // While it is selected: a terminal made in the background never loads.
                            await copy.PrepareAsync(session?.Protocol ?? (record.Protocol == "rdp" ? SessionProtocol.Rdp : SessionProtocol.Ssh));
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
                        {
                            // It is tried once more when the original is connected, and says so then.
                        }
                    }
                    else
                    {
                        tabsByIndex.Add(null);
                    }

                    continue;
                }

                if (fromLayout && record.Session.Length > 0)
                {
                    tabsByIndex.Add(null); // a layout keeps today's "no tab" for a saved session's lone Duplicate
                    continue;
                }

                // Any other lone Duplicate opens as a plain tab below.
            }

            if ((record.Session.Length > 0 && session is null) || AddTab() is not { } view)
            {
                tabsByIndex.Add(null); // a session that no longer exists leaves its place empty
                continue;
            }

            tabsByIndex.Add(view);
            SavedSession opening;
            if (session is not null)
            {
                opening = session;
                view.OpeningSession = record.Session;
                ownReopened.Add((record.Session, view));
                share.Reopened.Add((record, view));
            }
            else if (record.ToSession(sessions, out string refusal) is { } typed)
            {
                // A typed target connects as it was.
                opening = typed;
                share.Reopened.Add((record, view));
            }
            else
            {
                view.ShowStartupError($"cannot reopen {record.Target}: {refusal}");
                continue;
            }

            try
            {
                await view.PrepareAsync(opening.Protocol);
                pending.Add((view, opening));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
            {
                view.ShowStartupError($"terminal could not start: {ex.Message}");
            }
        }

        if (build != _tabsBuild)
        {
            return 0; // the tabs here now are the other layout's
        }

        if (tabsByIndex.Count == 0 && Tabs.Count == created)
        {
            if (!fromLayout && Tabs.Count == 0)
            {
                OpenLauncherOrDialog();
            }

            _ = share.Built?.TrySetResult();
            return Tabs.Count - created;
        }

        // A tab that closed while the start awaited a terminal is not placed.
        for (int i = 0; i < tabsByIndex.Count; i++)
        {
            if (tabsByIndex[i] is { } tab && !Tabs.Contains(tab))
            {
                tabsByIndex[i] = null;
            }
        }

        // The recorded keyboard tab, else the marked startup session's, else the
        // last one: it has the keyboard, and a tab on its left that is asking
        // waits until it is shown (PLAN.md 3.6).
        IAppTab? keyboard = recorded.Keyboard is int at && at >= 0 && at < tabsByIndex.Count ? tabsByIndex[at] : null;
        if (keyboard is null && !fromLayout && SavedSessionStore.ActiveStartup(startup) is { } activeStartup)
        {
            foreach ((string name, SessionView view) in ownReopened)
            {
                if (string.Equals(name, activeStartup.Name, StringComparison.OrdinalIgnoreCase))
                {
                    keyboard = view;
                    break;
                }
            }
        }

        // The recorded groups, when the record's tabs are the whole window (a
        // command line's tabs opened first keep the one strip they are in; a
        // layout closes what was open first). Every tab of this start is placed,
        // those the record never named at the end of the keyboard's group.
        if (recorded.Layout is not null && created == 0)
        {
            Layout = TabLayout<IAppTab>.FromRecord(recorded.Layout, tabsByIndex);
            Layout.Reconcile([.. Tabs], keyboard);
            SyncGroups();
        }

        if (Tabs.Count > 0)
        {
            SelectTab(keyboard ?? Tabs[^1]);
        }

        _ = share.Built?.TrySetResult();
        await share.Go;
        Dictionary<SessionView, Task> starts = share.Starts;
        var ownStarts = new List<Task>();
        // A tab closed while the other windows were built does not connect; one moved to another window does.
        // The tabs on the screen first: at one server only eight log in at a time, and one more on the screen (PLAN.md 3.6).
        foreach ((SessionView view, SavedSession session) in pending.Where(pair => AppWindows.Holding(pair.View) is not null).OrderByDescending(pair => pair.View.IsShown))
        {
            Task start = StartupTabAsync(view, session);
            starts[view] = start;
            ownStarts.Add(start);
        }

        foreach (SessionView view in locals.Where(view => AppWindows.Holding(view) is not null))
        {
            Task start = view.StartLocalTabAsync();
            starts[view] = start;
            ownStarts.Add(start);
        }

        // A duplicate comes after its own original is connected, and shares the
        // connection when it allows it (PLAN.md 3.6). It waits for that tab
        // only: another tab still asking must not hold it (2026-12-11).
        List<Task> copies = [.. duplicates.Select(pair => FillAfterAsync(pair.Copy, pair.Original, starts.GetValueOrDefault(pair.Original)))];
        await Task.WhenAll(ownStarts.Concat(copies));

        return Tabs.Count - created;
    }

    /// <summary>
    /// Opens a saved layout in place of what is open (PLAN.md 4.5): one
    /// question when anything open would ask before closing, then every tab
    /// closes and the layout is the window's arrangement.
    /// </summary>
    private void OpenLayout(SavedLayout layout)
    {
        CloseDrawer();
        LeaveFullScreen();
        int connected = Tabs.OfType<SessionView>().Count(tab => tab.CloseQuestion is not null);
        int copies = OpenFileViews().Count(view => view.IsCopying);
        int edits = OpenFileViews().Sum(view => view.UnsentEditCount);
        if (CloseQuestions.ForLayout(connected, copies, layout.Name, edits, OpenFileViews().Sum(view => view.OpenEditCount)) is { } question)
        {
            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                // Looked at again: an editor may have saved while the question was up.
                OnYes = () => _ = OpenFileViews().Any(view => view.HasUnsentEdits) ? OpenLayoutWithSaveAsync(layout) : OpenLayoutAsync(layout),
                Source = QuestionSource.User,
                More = edits > 0 && OpenFileViews().Any(view => view.OffersCloseWithoutSaving)
                    ? [new QuestionChoice("Open Without Saving", () => _ = OpenLayoutWithoutSavingAsync(layout))]
                    : [],
            });
            return;
        }

        _ = OpenLayoutAsync(layout);
    }

    /// <summary>The file tabs, in the order they came to this window.</summary>
    private IEnumerable<FileView> OpenFileViews() => TabInfos.Select(info => info.View).OfType<FileView>();

    /// <summary>The layout's Save and Open: each file tab's edits first; one left keeps the layout closed (T67-7).</summary>
    private async Task OpenLayoutWithSaveAsync(SavedLayout layout)
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            if (!await SaveFileEditsAsync())
            {
                return;
            }

            await OpenLayoutAsync(layout);
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    /// <summary>
    /// The layout's Close Without Saving: the unsent edits stay as copies and
    /// are listed for the next start, as logoff lists them; then the layout
    /// opens (F6-1).
    /// </summary>
    private async Task OpenLayoutWithoutSavingAsync(SavedLayout layout)
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            UnsentEditStore.Add(OpenFileViews().SelectMany(view => view.UnsentEdits));
            await OpenLayoutAsync(layout);
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    /// <summary>
    /// An exception from a close that awaited a save goes the way a click's
    /// goes: App's dispatcher handler flushes the tabs, writes the crash report
    /// and exits (T67-22, F6-6).
    /// </summary>
    private void CrashOnDispatcher(Exception exception)
    {
        ExceptionDispatchInfo captured = ExceptionDispatchInfo.Capture(exception);
        _ = Dispatcher.BeginInvoke(() => captured.Throw());
    }

    /// <summary>Saves every file tab's unsent edits; false when one tab stays open, shown.</summary>
    private async Task<bool> SaveFileEditsAsync()
    {
        foreach (FileView files in OpenFileViews().Where(view => view.HasUnsentEdits).ToArray())
        {
            SelectTab(files);
            files.StopWork();
            if (!await files.SaveEditsBeforeCloseAsync())
            {
                SelectTab(files);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Closes every open tab, then opens the layout into the empty window. A
    /// layout none of whose tabs could open says so in the drawer's message line.
    /// </summary>
    private async Task OpenLayoutAsync(SavedLayout layout)
    {
        SavedSessionLoadResult saved = SavedSessionStore.Shared.Read();
        if (saved.Error is not null && layout.Tabs.Tabs.Any(tab => tab.Session.Length > 0))
        {
            OpenLauncherOrDialog(); // the drawer says why
            return;
        }

        int build = ++_tabsBuild;
        foreach (IAppTab tab in Tabs.ToArray())
        {
            RemoveTab(tab);
        }

        CloseDrawer();
        int created = await OpenRecordedTabsAsync(
            layout.Tabs,
            saved.Sessions,
            [],
            fromLayout: true);
        if (created == 0 && build == _tabsBuild)
        {
            _drawerContent.Reload();
            OpenDrawer();
            SetDrawerOpen(true);
            _drawerContent.ShowStatus($"nothing in {layout.Name} could open");
            _drawerContent.FocusFilter();
        }
    }

    /// <summary>A recorded Duplicate, once its own original's connect (<paramref name="start"/>) is done.</summary>
    private static async Task FillAfterAsync(SessionView copy, SessionView original, Task? start)
    {
        if (start is not null)
        {
            await start;
        }

        if (copy.HasConnected || copy.IsConnecting || copy.IsFormShown || copy.RecordTyped is not null || copy.RecordSessionName.Length > 0)
        {
            return; // the user did not wait: this tab is theirs, connected or with what they typed
        }

        try
        {
            await FillDuplicateAsync(copy, original);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // One tab that cannot open must not end the start of the others.
            copy.ShowSharedFailure(ex.Message);
        }
    }

    /// <summary>
    /// A recorded Duplicate takes the shell its original shares, or connects
    /// anew when the server refuses another (PLAN.md 3.6).
    /// </summary>
    private static async Task FillDuplicateAsync(SessionView copy, SessionView original)
    {
        (SavedSession? settings, LoginReuse? reuse) = original.DuplicateSettings();
        (Session? shared, _) = original.CanShareShell
            ? await original.TryShareShellAsync()
            : (null, "not connected");
        if (shared is not null)
        {
            try
            {
                await copy.PrepareTerminalAsync();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
            {
                await shared.DisposeAsync();
                copy.ShowSharedFailure(ex.Message);
                original.RefreshSharedStatus();
                return;
            }

            if (copy.IsClosed)
            {
                await shared.DisposeAsync();
                original.RefreshSharedStatus();
                return;
            }

            copy.AdoptSharedShell(shared, original.TabTitle, reuse, settings, original.TypedSecret);
            original.RefreshSharedStatus();
            return;
        }

        if (settings is not null)
        {
            await copy.OpenSavedSessionAsync(settings, reuse);
        }
    }

    /// <summary>One tab per command-line target, in order; startup sessions are skipped.</summary>
    /// <param name="beforeConnects">What else is to be built before any of them connects; gets those that will.</param>
    private async Task OpenCommandTargetsAsync(Func<IReadOnlyList<LastTab>, Task> beforeConnects)
    {
        IReadOnlyList<CommandTarget> targets = _commandTargets;
        if (_reopenAfterCrash is { } crash)
        {
            IReadOnlyList<SavedSession> sessions = SavedSessionStore.Shared.Read().Sessions;
            var remaining = new List<CommandTarget>();
            foreach (CommandTarget target in targets)
            {
                if (target.Session is { OwnWindow: true } own)
                {
                    int active = crash.Windows.ToList().FindIndex(window => window.Tabs.Tabs.Any(tab =>
                        IsOpenable(tab, sessions, includeLocal: false) &&
                        string.Equals(tab.Session, own.Name, StringComparison.OrdinalIgnoreCase)));
                    if (active >= 0)
                    {
                        crash = crash with { Active = active };
                        continue;
                    }
                }

                remaining.Add(target);
            }

            _reopenAfterCrash = crash;
            targets = remaining;
        }

        await OpenTargetsAsync(targets, beforeConnects);
    }

    /// <summary>A second start handed its arguments over: open them in this window (PLAN.md 7).</summary>
    internal void Handoff(IReadOnlyList<string> args)
    {
        try
        {
            Task first = _startupBegun.Task.IsCompleted ? s_restoring : _startupBegun.Task;
            if (!first.IsCompleted)
            {
                // The window is drawn before its own tabs are made: what a second
                // start hands over comes after them, as it always did.
                _ = first.ContinueWith(
                    _ => Dispatcher.BeginInvoke(() => AppWindows.Last?.Handoff(args)), // this window may have closed meanwhile
                    TaskScheduler.Default);
                return;
            }

            if (FocusTracePath is not null)
            {
                AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} handoff window={AppWindows.NumberOf(this)} of {AppWindows.All.Count}"));
            }

            ParsedCommandLine command = CommandLine.Parse(args, FindSavedSession);
            if (command.Link is { } link)
            {
                if (LinkAskedIn is { } asking)
                {
                    // The new link is dropped, and the click shows the card that waits; in front already, that keeps the keyboard.
                    if (asking.WindowState == WindowState.Minimized || !AppWindows.IsOf(asking, GetForegroundWindow()))
                    {
                        asking.BringForward();
                    }
                }
                else
                {
                    BringForward();
                    AskAboutLink(link);
                }

                return;
            }

            if (command.Targets.Count == 0 || TargetsOpenInThisWindow(command.Targets))
            {
                BringForward();
            }

            if (command.NewConnection)
            {
                // A connection dialog is already up: a second start waits instead
                // of stacking another modal on it (vetting J-2).
                if (!CanOpenDialog())
                {
                    BringForwardConnectionForm();
                    return;
                }

                OpenNewConnection(null);
                return;
            }

            if (command.OpenDrawer)
            {
                // Never over a dialog, which has come forward: New Session there would empty a half filled form.
                if (IsEnabled && CanOpenDialog())
                {
                    OpenLauncherOrDialog();
                }

                return;
            }

            if (command.Targets.Count > 0)
            {
                _ = OpenTargetsAsync(command.Targets);
            }
        }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException or InvalidOperationException or IOException or ObjectDisposedException or InvalidCastException)
        {
            // A handoff the window cannot use is dropped, and the next one is
            // listened for (vetting B-5/T45-7).
        }
    }

    /// <summary>The last card about a link, in whichever window it is.</summary>
    private static Question? s_linkQuestion;

    /// <summary>The window in which a card about a link stands or waits: links that come meanwhile are dropped (PLAN.md 3.17).</summary>
    private static MainWindow? LinkAskedIn => s_linkQuestion is not { } asked ? null :
        AppWindows.All.FirstOrDefault(window => ReferenceEquals(window._questions.Current, asked) || window._questions.Waiting.Contains(asked));

    /// <summary>
    /// Asks before a link opens anything; nothing is looked up or connected before the answer. The app's own question
    /// (<see cref="QuestionSource.App"/>), so that what is being typed does not answer it.
    /// </summary>
    private void AskAboutLink(SshLink link)
    {
        DropLinksQuestionIfUntrue(); // Windows may have been told at this very click: the link does not wait behind it
        SavedSession? session = link.Refusal is null ? link.SessionIn(SavedSessionStore.Shared.Read().Sessions) : null;
        s_linkQuestion = new Question
        {
            Text = link.Refusal ?? link.Question(session),
            Action = link.Refusal is null ? "Connect" : "OK",
            ShowCancel = link.Refusal is null,
            ButtonsBelow = true,
            AllowOverOverlay = true,
            Source = QuestionSource.App,
            OnYes = link.Refusal is null ? Open : null,
        };
        _ = Ask(s_linkQuestion);

        void Open()
        {
            // The card may have stood for hours: the session it named only while it still is that user, host and port.
            SavedSession? now = session is null ? null : link.SessionIn(SavedSessionStore.Shared.Read().Sessions);
            _ = OpenTargetsAsync([new CommandTarget(now?.Name == session?.Name ? now : null, (link.User, link.Host, link.Port), null)]);
        }
    }

    private void BringForward()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // Under a dialog this window is disabled, and the keyboard is the dialog's; under a sheet it is the sheet's.
        ModalDialog? dialog = IsEnabled ? null : OwnedWindows.OfType<ModalDialog>().LastOrDefault(open => open.IsVisible && open.IsEnabled);
        _ = (dialog ?? (Window)this).Activate();
        if (dialog is null)
        {
            OpenSheet?.ComeForward();
        }

        Topmost = true;
        Topmost = false;
    }

    private static SavedSession? FindSavedSession(string name)
    {
        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        return loaded.Sessions.FirstOrDefault(session =>
            string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private bool TargetsOpenInThisWindow(IReadOnlyList<CommandTarget> targets)
    {
        bool ownWindow = false;
        foreach (CommandTarget target in targets)
        {
            if (target.Session is not { } session)
            {
                return true;
            }

            SavedOpenDecision decision = DecideSavedOpen(session);
            if (decision.Kind == SavedOpenKind.NewTab)
            {
                return true;
            }

            if (decision.Kind is SavedOpenKind.OpenTab or SavedOpenKind.ReconnectTab &&
                ReferenceEquals(decision.Window, this))
            {
                return true;
            }

            ownWindow |= decision.Kind == SavedOpenKind.OwnWindow;
        }

        return ownWindow && CanTakeThisWindowForOwn();
    }

    private async Task OpenTargetsAsync(IReadOnlyList<CommandTarget> targets, Func<IReadOnlyList<LastTab>, Task>? beforeConnects = null)
    {
        var pending = new PendingOpens();
        var decisions = new SavedOpenDecision?[targets.Count];
        for (int index = 0; index < targets.Count; index++)
        {
            if (targets[index].Session is { } session)
            {
                decisions[index] = DecideSavedOpen(session);
            }
        }

        // First the tabs that stay in this window (rule 4, typed targets and
        // errors), in their order, each terminal prepared while its tab is
        // selected (PLAN.md 7.2).
        int firstOpened = Tabs.Count;
        for (int index = 0; index < targets.Count; index++)
        {
            CommandTarget target = targets[index];
            if (target.Session is { } session)
            {
                if (decisions[index] is { Kind: SavedOpenKind.NewTab })
                {
                    await OpenSavedWhereItBelongsAsync(session, pending);
                }

                continue;
            }

            (SessionView? view, SavedSession? targetSession) = await AddTargetTabAsync(target);
            if (view is not null && targetSession is not null)
            {
                pending.Connects.Add((view, targetSession));
            }
        }

        if (Tabs.Count > firstOpened)
        {
            SelectTab(Tabs[firstOpened]);
        }

        // Then the sessions of rules 1–3. Rule 2's connect starts where it is
        // placed and is not awaited here; every other connect starts after all
        // the tabs exist, and only then is a connect awaited.
        for (int index = 0; index < targets.Count; index++)
        {
            if (targets[index].Session is { } session &&
                decisions[index] is { } decision &&
                decision.Kind != SavedOpenKind.NewTab)
            {
                await OpenSavedWhereItBelongsAsync(session, pending);
            }
        }

        if (beforeConnects is not null)
        {
            // A tab has no name in the record before it connects.
            await beforeConnects([.. pending.Connects
                .Select(one => one.Session.Name.Length > 0 ? LastTab.OfSession(one.Session.Name) : LastTab.OfTyped(one.Session) ?? LastTab.Missing)]);
        }

        // The start's own targets are built: a second start's may come. Their logins may wait for the user.
        _startupBegun.TrySetResult();
        var starts = new List<Task>();
        foreach ((SessionView view, SavedSession session) in pending.Connects)
        {
            starts.Add(StartupTabAsync(view, session));
        }

        starts.AddRange(pending.Started);
        await Task.WhenAll(starts);
    }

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

    /// <summary>Sets one checkable item's state by the AutomationId its XAML carries.</summary>
    private static void SetTabItemCheck(ContextMenu menu, string automationId, bool isChecked)
    {
        if (TabItem(menu, automationId) is MenuItem item)
        {
            item.IsChecked = isChecked;
        }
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

    /// <summary>Writes the window's tabs, left to right, for the next start (PLAN.md 3.6).</summary>
    private void RecordTabs() => RecordAll();

    /// <summary>
    /// The app's tabs.json write (PLAN.md 7.2): every registered window except
    /// <paramref name="closing"/>, in open order, with its placement and the
    /// index of the window activated last among them. Gated on the first
    /// window's start having turned recording on.
    /// </summary>
    internal static void RecordAll(bool force = false, MainWindow? closing = null)
    {
        if (AppWindows.Quitting && !force)
        {
            return;
        }

        List<MainWindow> included = [.. AppWindows.All.Where(window => !ReferenceEquals(window, closing))];

        // The start waits for the crash notice, or went with it unanswered: a tab is recorded, before what the last run left; an empty window is not.
        s_tabsRecordable |= (s_startGone || s_startHeld) && included.Any(window => window.Tabs.Count > 0);
        if (!s_tabsRecordable)
        {
            return;
        }

        if (included.Count == 0)
        {
            return;
        }

        MainWindow? last = AppWindows.LastAmong(included);
        int active = last is null ? 0 : Math.Max(0, included.IndexOf(last));
        List<LastWindow> windows = [.. included.Select(window => new LastWindow(window.CurrentRecord(), window.NormalPlacement))];
        if (s_toReopen is { } left)
        {
            if (windows.TrueForAll(window => window.Tabs.Tabs.Count == 0))
            {
                (windows, active) = ([.. left.Windows], left.Active);
            }
            else
            {
                windows.AddRange(left.Without(windows.SelectMany(window => window.Tabs.Tabs)).Windows
                    .Where(window => window.Tabs.Tabs.Any(tab => tab != LastTab.Missing)));
            }
        }

        LastTabs.WriteLater(new LastWindowsFile(windows, active));
    }

    /// <summary>
    /// The window's tabs as the restart record would hold them now, whether or
    /// not recording is on: what a saved layout is (design 2026-12-11).
    /// </summary>
    private LastTabsFile CurrentRecord()
    {
        // The layout names tabs by their place in the record, so only a tab
        // that is recorded has one: a file tab, or a form with nothing typed,
        // is left out, and a leaf left with nothing is dropped on reading.
        List<LastTab> records = [];
        Dictionary<IAppTab, int> recorded = [];
        foreach (TabGroup<IAppTab> group in Layout.Groups)
        {
            foreach (IAppTab tab in group.Tabs)
            {
                if (tab is SessionView view && RecordOf(view) is { } record)
                {
                    recorded[tab] = records.Count;
                    records.Add(record);
                }
            }
        }

        int? keyboard = _active is not null && recorded.TryGetValue(_active, out int at) ? at : null;
        return new LastTabsFile(
            records,
            Layout.ToRecord(tab => recorded.TryGetValue(tab, out int index) ? index : -1),
            keyboard);

        static LastTab? RecordOf(SessionView view)
        {
            string name = view.RecordSessionName;
            if (name.Length > 0)
            {
                return LastTab.OfSession(name);
            }

            // A Duplicate's second shell is recorded, marked, right where it
            // sits: it comes back sharing its original's connection.
            if (view.IsSharedShell && view.LinkedSessionName is { Length: > 0 } shared)
            {
                return LastTab.OfSession(shared) with { Duplicate = true };
            }

            if (view.RecordLocal)
            {
                return LastTab.OfLocal();
            }

            return view.RecordTyped ?? (view.IsConnected ? null : view.WaitsAs);
        }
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

    /// <summary>
    /// No startup sessions, or a new tab (<paramref name="newTab"/>: <c>+</c>,
    /// <c>Ctrl+Shift+T</c>): the drawer launcher when there are saved sessions,
    /// else the dialog. Only a new tab's launcher follows drawerPlacement.
    /// </summary>
    private void OpenLauncherOrDialog(bool newTab = false)
    {
        ShowEmptyState();
        _drawerContent.Reload();
        if (_drawerContent.HasSessionsOrReason)
        {
            LeaveFullScreen();
            OpenDrawer(newTab);
            SetDrawerOpen(true);
            _drawerContent.FocusFilter();
            return;
        }

        if (!CanOpenDialog())
        {
            BringForwardConnectionForm();
            return;
        }

        OpenNewConnection(null);
    }

    /// <summary>The connection form is already up: bring it forward instead of stacking another modal (vetting J-2).</summary>
    private void BringForwardConnectionForm()
    {
        SessionView? form = _pendingView is { IsFormShown: true } pending
            ? pending
            : Tabs.OfType<SessionView>().FirstOrDefault(tab => tab.IsFormShown);

        // A form that stepped aside for a question stays aside: activating its
        // hidden window would take the keyboard from the question (F12-3).
        if (form is null || form.IsFormSuspended)
        {
            return;
        }

        form.ShowForm();
    }

    /// <summary>At most one connection dialog in a window: it is modal to that window alone.</summary>
    internal bool CanOpenDialog(SessionView? view = null)
    {
        if (_pendingView is { IsFormShown: true } pending && !ReferenceEquals(pending, view))
        {
            return false;
        }

        return !Tabs.OfType<SessionView>().Any(tab => !ReferenceEquals(tab, view) && tab.IsFormShown);
    }

    /// <summary>The pending form's dialog: a new empty one, or the drawer's filled-in Edit.</summary>
    internal void OpenNewConnection(SavedSession? fill)
    {
        LeaveFullScreen();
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
        Attach(view, new TabHooks(AddTab: false, Form: true));
        Action connect = () => OnPendingConnect(view);
        view.ConnectRequested += connect;
        _detach[view].Removals.Add(() => view.ConnectRequested -= connect);
        Action saved = () =>
        {
            if (ReferenceEquals(_pendingView, view))
            {
                _pendingView = null;
                DropHooks(view);
            }

            ShowEmptyState();
        };
        view.SavedPending += saved;
        _detach[view].Removals.Add(() => view.SavedPending -= saved);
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

        // The dialog gives the window back the button that opened it, + or the menu's.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, KeyboardBackToTab);
    }

    private async void OnPendingConnect(SessionView view)
    {
        if (!ReferenceEquals(_pendingView, view))
        {
            return;
        }

        bool ownWindow = !view.IsFormShown && view.WantsOwnWindow;
        if (ownWindow && FindSavedSession(view.LinkedSessionName) is { } saved &&
            DecideSavedOpen(saved) is { Tab: { } open, Window: { } holder } && ReferenceEquals(holder._ownTab, open))
        {
            _pendingView = null;
            DropHooks(view);
            ShowEmptyState();
            await OpenSavedWhereItBelongsAsync(saved, pending: null);
            return;
        }

        PromotePending(view);
        if (ownWindow)
        {
            GiveOwnWindow(view);
        }

        await view.StartConnectAsync();
    }

    private void EmptyNewConnection_Click(object sender, RoutedEventArgs e) => OpenNewConnection(null);

    private void EmptySavedSessions_Click(object sender, RoutedEventArgs e)
    {
        _drawerContent.Reload();
        LeaveFullScreen();
        OpenDrawer();
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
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

    /// <summary>
    /// A remote desktop's tab without its desktop has nothing that takes the keyboard, which would stay in the terminal
    /// that is now hidden: its shell would run what is typed.
    /// </summary>
    private void TakeKeyboardFromHidden(IAppTab view)
    {
        if (view is SessionView { RdpDesktopAway: true } && IsChild(_hwnd, GetFocus()))
        {
            KeyboardToPill(view);
        }
    }

    /// <summary>A press in another group's tab gives that group the keyboard.</summary>
    internal void KeyboardMovedTo(IAppTab tab) => KeyboardMovedTo(tab, "press");

    /// <summary>
    /// Makes <paramref name="tab"/>'s group the keyboard group when it is that
    /// group's front tab, as SelectTab's flags do, but without moving focus,
    /// changing a front tab, closing the drawer or a card, or refreshing focus.
    /// </summary>
    private void KeyboardMovedTo(IAppTab tab, string from)
    {
        if (ReferenceEquals(tab, _active) || TryGroupOf(tab) is not { } group || !ReferenceEquals(group.Front, tab))
        {
            return;
        }

        foreach (IAppTab other in Tabs)
        {
            TabGroup<IAppTab>? otherGroup = TryGroupOf(other);
            bool shown = otherGroup is not null && ReferenceEquals(otherGroup.Front, other);
            other.IsShown = shown;
            other.IsActive = shown && ReferenceEquals(otherGroup, group);
            other.Element.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }

        _active = tab;
        RequestStripLayout();
        if (FocusTracePath is not null)
        {
            AppendKeyTrace(FocusTracePath, string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.Now:O} keyboard-group {tab.TabTitle} from={from}"));
        }
    }

    private void Window_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (AppWindows.HoldFocus(this, e) || e.NewFocus is not DependencyObject focus)
        {
            return;
        }

        foreach (IAppTab tab in Tabs)
        {
            if (IsInsideElement(focus, tab.Element))
            {
                KeyboardMovedTo(tab, "focus");
                return;
            }
        }
    }

    private static bool IsInsideElement(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }

            DependencyObject? parent = null;
            if (node is Visual or Visual3D)
            {
                parent = VisualTreeHelper.GetParent(node);
            }

            node = parent ?? LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    internal bool DrawerIsOpen => _drawer.IsOpen;

    private void ToggleFullScreen()
    {
        if (_fullScreen)
        {
            LeaveFullScreen();
        }
        else
        {
            EnterFullScreen();
        }
    }

    private void TabMenuFullScreen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item &&
            ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu { DataContext: TabInfo info })
        {
            if (!ReferenceEquals(info.View, _active))
            {
                SelectTab(info.View);
            }
        }

        EnterFullScreen();
    }

    private void RdpExitFullScreen_Click(object sender, RoutedEventArgs e) => LeaveFullScreen();

    private void RdpStripPin_Click(object sender, RoutedEventArgs e)
    {
        _rdpStripPinned = !_rdpStripPinned;
        UpdatePinLook();
        try
        {
            WindowPlacement.Change(current =>
                (current ?? (OnSessionPlace ? WindowPlacement.Centered(SystemParameters.WorkArea) : NormalPlacement)) with { RdpStripPinned = _rdpStripPinned });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void UpdatePinLook()
    {
        RdpStripPin.Content = _rdpStripPinned ? "Unpin" : "Pin";
        AutomationProperties.SetName(RdpStripPin, _rdpStripPinned ? "Unpin the bar" : "Pin the bar");
    }

    internal void EnterFullScreen()
    {
        if (_fullScreen || _active is not SessionView { IsRdp: true, IsConnected: true } view)
        {
            return;
        }

        if (_drawer.IsOpen || _settingsDialog is not null || _forwardsCard?.IsOpen == true)
        {
            return;
        }

        if (_questions.Current is { } question)
        {
            if (!question.OnlySays || _questions.Waiting.Count > 0 || !QuestionPopup.IsOpen)
            {
                view.SayInPassing("answer the question first");
                return;
            }

            ConfirmYes_Click(this, new RoutedEventArgs());
        }

        if (_aboutDialog is { } about)
        {
            CloseAbout(about); // it would stay over the full-screen window
        }

        _fullScreen = true;
        Activate();
        _fullScreenView = view;
        _fullScreenRestore = WindowPlacement.FromWindow(this);
        _rdpStripPinned = WindowPlacement.Load()?.RdpStripPinned ?? false;
        UpdatePinLook();
        _fullScreenHeaderHeight = Root.RowDefinitions[0].Height;
        _fullScreenChrome = WindowChrome.GetWindowChrome(this);
        _fullScreenResizeBorder = _fullScreenChrome?.ResizeBorderThickness ?? new Thickness(0);
        _fullScreenCaptionHeight = _fullScreenChrome?.CaptionHeight ?? 0;
        WindowState = WindowState.Normal;
        Root.RowDefinitions[0].Height = new GridLength(0);
        HeaderBar.Visibility = Visibility.Collapsed;
        if (_fullScreenChrome is not null)
        {
            _fullScreenChrome.ResizeBorderThickness = new Thickness(0);
            _fullScreenChrome.CaptionHeight = 0;
        }
        ResizeGrip.Visibility = Visibility.Collapsed;
        view.StatusTextChanged += OnFullScreenStatus;
        CoverMonitor(MonitorPixels(new WindowInteropHelper(this).Handle));
        view.SetFullScreen(true);
        LayoutGroups();
        RdpStripTitle.Text = view.TabTitle;
        RdpStripStatus.Text = view.FullScreenStatus;
        _fullScreenEnteredAt = DateTime.UtcNow;
        _stripWasShown = false;
        _stripOnSince = null;
        _stripAwaySince = null;

        // Before the window's ordinary work, not after it as a timer is by default: the key hook takes a late one for a busy app.
        _fullScreenTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(100) };
        _fullScreenTimer.Tick += (_, _) => FullScreenTick();
        _fullScreenTimer.Start();
        view.FocusFullScreenDesktop();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateRdpKeyHook());
    }

    private void CoverMonitor(Rect monitor)
    {
        _fullScreenMonitor = monitor;
        _ = SetWindowPos(
            new WindowInteropHelper(this).Handle,
            IntPtr.Zero,
            (int)Math.Round(monitor.Left),
            (int)Math.Round(monitor.Top),
            (int)Math.Round(monitor.Width),
            (int)Math.Round(monitor.Height),
            SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    internal void LeaveFullScreen()
    {
        if (!_fullScreen)
        {
            return;
        }

        _fullScreen = false;
        UpdateRdpKeyHook("left full screen");
        _fullScreenTimer?.Stop();
        _fullScreenTimer = null;
        RdpStripPopup.IsOpen = false;
        if (_fullScreenView is { } view)
        {
            view.StatusTextChanged -= OnFullScreenStatus;
            view.SetFullScreen(false);
        }

        _fullScreenView = null;
        if (_fullScreenChrome is not null)
        {
            _fullScreenChrome.ResizeBorderThickness = _fullScreenResizeBorder;
            _fullScreenChrome.CaptionHeight = _fullScreenCaptionHeight;
        }
        Root.RowDefinitions[0].Height = _fullScreenHeaderHeight;
        HeaderBar.Visibility = Visibility.Visible;
        ResizeGrip.Visibility = WindowState == WindowState.Maximized ? Visibility.Collapsed : Visibility.Visible;
        if (_fullScreenRestore is { } restore)
        {
            WindowPlacement place = WindowPlacement.IsOnScreens(restore) ? restore : WindowPlacement.OnScreens(restore);
            if (WindowState == WindowState.Minimized)
            {
                WindowPlacement.PutMinimized(this, place);

                // Laid out at once as it will come back: the remote desktop would take the size of the whole monitor
                // less the bars first, and its own only then.
                Size back = place.ContentSize();
                Root.Width = back.Width;
                Root.Height = back.Height;
            }
            else
            {
                WindowPlacement.Put(this, place);
            }
        }

        _fullScreenRestore = null;

        // The other groups come back (the content's size change asks too); the
        // remote screen follows its surface through the resize debounce, as
        // before groups.
        RequestStripLayout();
    }

    private void OnFullScreenStatus()
    {
        if (_fullScreen && _fullScreenView is { } view)
        {
            RdpStripStatus.Text = view.FullScreenStatus;
        }

        UpdateRdpKeyHook();
    }

    /// <summary>
    /// Holds the app's low-level key hook for a full-screen RDP tab with
    /// <c>keys = fullScreen</c> while it is connected and has the keyboard;
    /// stops it with <paramref name="reason"/> (or the current condition's
    /// reason) otherwise.
    /// </summary>
    private void UpdateRdpKeyHook(string? reason = null)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (_fullScreen &&
            _fullScreenView is { } view &&
            ReferenceEquals(view, _active) &&
            view.RdpKeysFullScreen &&
            view.RdpDesktopConnected &&
            WindowState != WindowState.Minimized &&
            IsActive &&
            view.RdpControlHasKeyboard(hwnd) &&
            !RdpKeyHook.AnotherDesktopHasKeyboard())
        {
            if (_rdpKeyHook is not { IsActive: true })
            {
                _rdpKeyHook?.Close();
                _rdpKeyHook = new RdpKeyHook(this, ToggleFullScreen, keys => view.SendRdpKeys(keys), RdpKeyHook.LockThisPc);
                _rdpKeyHook.Start();
            }
        }
        else if (_rdpKeyHook is { IsActive: true })
        {
            _rdpKeyHook.Stop(reason ?? RdpKeyOffReason());
        }
    }

    private string RdpKeyOffReason()
    {
        if (!_fullScreen || _fullScreenView is not { } view || !ReferenceEquals(view, _active))
        {
            return "left full screen";
        }

        if (!view.RdpKeysFullScreen)
        {
            return "keys are not full screen only";
        }

        if (!view.RdpDesktopConnected)
        {
            return "tab disconnected";
        }

        if (WindowState == WindowState.Minimized || !IsActive)
        {
            return "window not in front";
        }

        if (RdpKeyHook.AnotherDesktopHasKeyboard())
        {
            return "another desktop has the keyboard";
        }

        return "control lost the keyboard";
    }

    private void FullScreenTick()
    {
        if (!_fullScreen)
        {
            return;
        }

        UpdateRdpKeyHook();
        _rdpKeyHook?.Tick();

        if (_active is not SessionView { IsRdp: true, IsConnected: true } || WindowState == WindowState.Minimized)
        {
            LeaveFullScreen();
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        Rect monitor = MonitorPixels(hwnd);
        if (monitor != _fullScreenMonitor || !WindowPixels(hwnd).Contains(monitor))
        {
            // Its monitor went, came back or has another size: Windows moves the window and does not fit it.
            RdpStripPopup.IsOpen = false;
            CoverMonitor(monitor);
            CoverMonitor(monitor); // on a monitor with another scaling WPF has resized it meanwhile
        }

        if (!IsActive)
        {
            RdpStripPopup.IsOpen = false;
            _stripWasShown = false;
            _stripOnSince = null;
            _stripAwaySince = null;
            return;
        }

        _ = GetCursorPos(out NativePoint cursor);
        var pointer = new Point(cursor.X, cursor.Y);
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        Rect strip = RdpStripPopup.IsOpen
            ? new Rect(
                RdpStripPopup.HorizontalOffset * scale,
                RdpStripPopup.VerticalOffset * scale,
                FullScreenStrip.Width * scale,
                FullScreenStrip.Height * scale)
            : Rect.Empty;
        DateTime now = DateTime.UtcNow;
        bool onBar = FullScreenStrip.InZone(pointer, _fullScreenMonitor) || (!strip.IsEmpty && strip.Contains(pointer));
        if (onBar)
        {
            _stripOnSince ??= now;
            _stripAwaySince = null;
        }
        else
        {
            _stripOnSince = null;
            if (_stripWasShown)
            {
                _stripAwaySince ??= now;
            }
        }

        bool shown = FullScreenStrip.Shown(
            _stripWasShown,
            _rdpStripPinned,
            now - _fullScreenEnteredAt,
            _stripOnSince is { } on ? now - on : null,
            _stripAwaySince is { } away ? now - away : null);
        if (shown)
        {
            if (!RdpStripPopup.IsOpen)
            {
                double width = FullScreenStrip.Width;
                RdpStripPopup.HorizontalOffset = (_fullScreenMonitor.Left / scale) + ((_fullScreenMonitor.Width / scale) - width) / 2;
                RdpStripPopup.VerticalOffset = _fullScreenMonitor.Top / scale;
                RdpStripPopup.Width = width;
                RdpStripPopup.Height = FullScreenStrip.Height;
                RdpStripPopup.IsOpen = true;
                RdpStripStatus.Text = _fullScreenView?.FullScreenStatus ?? string.Empty;

                // The strip's first paint can miss the screen (seen on the first
                // full screen after a split: only the parts that changed later
                // were drawn, the rest stayed black, VM 2026-12-11): once it is
                // laid out, its whole window is painted again.
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RepaintStrip);
            }
        }
        else if (RdpStripPopup.IsOpen)
        {
            RdpStripPopup.IsOpen = false;
        }

        _stripWasShown = shown;
        if (!shown)
        {
            _stripAwaySince = null;
        }
    }

    private static Rect MonitorPixels(IntPtr hwnd)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                return new Rect(
                    info.Monitor.Left,
                    info.Monitor.Top,
                    info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top);
            }
        }

        return WindowPixels(hwnd);
    }

    private static Rect WindowPixels(IntPtr hwnd) =>
        GetWindowRect(hwnd, out NativeRect rect) ? new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top) : Rect.Empty;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;
    private const uint RdwFrame = 0x0400;

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr update, IntPtr region, uint flags);

    /// <summary>Paints the whole full-screen strip again, its window included.</summary>
    private void RepaintStrip()
    {
        if (!RdpStripPopup.IsOpen || RdpStripPopup.Child is not { } strip)
        {
            return;
        }

        strip.InvalidateVisual();
        if (PresentationSource.FromVisual(strip) is HwndSource source)
        {
            _ = RedrawWindow(source.Handle, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwAllChildren | RdwUpdateNow | RdwFrame);
        }
    }

    private void CycleTab(int delta)
    {
        if (_active is null || TryGroupOf(_active) is not { } group || group.Tabs.Count < 2)
        {
            return;
        }

        int index = group.IndexOf(_active);
        int next = (index + delta + group.Tabs.Count) % group.Tabs.Count;
        SelectTab(group.Tabs[next]);
    }

    /// <summary>The file tab's command line asks to close its own tab.</summary>
    internal void CloseTabFromView(IAppTab view) => CloseTab(view);

    /// <summary>
    /// Closes a tab, asking first when it asks. The last tab is replaced by a
    /// fresh one (<see cref="RemoveTab"/>): only the window's own close quits
    /// the app, as in SecureCRT.
    /// </summary>
    private void CloseTab(IAppTab view)
    {
        bool saveEdits = view is FileView { HasUnsentEdits: true };
        if (view.CloseQuestion is { } question)
        {
            Ask(new Question
            {
                Text = question,
                Action = saveEdits ? "Save and Close" : "Close",
                // Read when answered: an edit saved meanwhile is saved too (review F081).
                OnYes = () => _ = AppWindows.Holding(view)?.CloseTabAsync(view, view is FileView { HasUnsentEdits: true }),
                Tab = view,
                Source = QuestionSource.User,
                ActionIsDefault = view is SessionView,
                CancelOnClickAway = view is SessionView,
                // An edit whose save already failed may never upload (a file
                // the user may not write, a server that is gone): the tab
                // must still be closable (F6-1).
                More = saveEdits && view is FileView { OffersCloseWithoutSaving: true }
                    ? [new QuestionChoice("Close Without Saving", () => AppWindows.Holding(view)?.CloseTabWithoutSaving(view))]
                    : [],
            });
            return;
        }

        if (saveEdits)
        {
            _ = CloseTabAsync(view, saveEdits: true);
        }
        else
        {
            // No save to await: a synchronous close, as before (T67-22).
            RemoveTab(view, closesEmptyWindow: true);
        }
    }

    /// <summary>Save and Close uploads the file tab's unsent edits; a failure keeps the tab open (F-7/T67-6).</summary>
    private async Task CloseTabAsync(IAppTab view, bool saveEdits)
    {
        if (!_closingTabs.Add(view))
        {
            return;
        }

        try
        {
            if (saveEdits && view is FileView files)
            {
                // The conflict question is shown on the tab that asks it (T67-16).
                SelectTab(view);
                // A running copy would otherwise hold the queue ahead of the save (T67-5).
                files.StopWork();
                if (!await files.SaveEditsBeforeCloseAsync())
                {
                    SelectTab(view);
                    TraceSaveAndClose("kept");
                    return;
                }
            }

            if (Tabs.Contains(view))
            {
                RemoveTab(view, closesEmptyWindow: true);
            }

            if (saveEdits)
            {
                TraceSaveAndClose("closed");
            }
        }
        catch (Exception ex)
        {
            // A close that used to be synchronous must still reach the crash
            // path, all of it (T67-22, F6-6).
            CrashOnDispatcher(ex);
        }
        finally
        {
            _ = _closingTabs.Remove(view);
        }
    }

    /// <summary>
    /// Close Without Saving: the edits stay as copies, are listed for the next
    /// start as logoff lists them, and the tab closes (F6-1).
    /// </summary>
    private void CloseTabWithoutSaving(IAppTab view)
    {
        if (_closingTabs.Contains(view) || !Tabs.Contains(view))
        {
            return;
        }

        if (view is FileView files)
        {
            UnsentEditStore.Add(files.UnsentEdits);
        }

        RemoveTab(view, closesEmptyWindow: true);
    }

    /// <summary>The key trace's <c>save-and-close</c> line: how a tab's Save and Close ended, for the tests (F6-2).</summary>
    private static void TraceSaveAndClose(string outcome)
    {
        if (FocusTracePath is { } path)
        {
            AppendKeyTrace(path, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} save-and-close {outcome}"));
        }
    }

    private void RemoveTab(IAppTab view, bool closesEmptyWindow = false)
    {
        (view as SessionView)?.LeaveAgentQuestions();
        foreach (Question removed in _questions.RemoveTab(view))
        {
            removed.OnCancel?.Invoke();
        }

        CloseDrawer();
        if (!Tabs.Contains(view))
        {
            return;
        }

        if (ReferenceEquals(view, _ownTab))
        {
            RememberOwnPlacement();
        }

        TabPlace place = DetachTab(view);
        view.DisposeSession();
        if (view is SessionView terminal)
        {
            TellFilesTerminalClosed(terminal);
        }

        AfterTabLeft(place, closesEmptyWindow);
    }

    /// <summary>
    /// Takes a tab out of this window's collections, layout and panel, and
    /// drops what the window subscribed to it; what it was before, for AfterTabLeft.
    /// </summary>
    private TabPlace DetachTab(IAppTab view)
    {
        bool hadKeyboard = ReferenceEquals(view, _active);
        TabGroup<IAppTab>? group = TryGroupOf(view);
        int groupIndex = group is null ? 0 : GroupNumber(group) - 1;
        int index = Tabs.IndexOf(view);
        DropHooks(view);
        Tabs.Remove(view);
        if (ReferenceEquals(view, _ownTab))
        {
            _ownTab = null;
        }

        if (ReferenceEquals(_active, view))
        {
            // No key may act on the disposed tab after the last one closes
            // (vetting B-3).
            _active = null;
            view.IsActive = false;
        }

        TabInfo? info = _infos.TryGetValue(view, out TabInfo? known) ? known : null;
        if (info is not null)
        {
            TabInfos.Remove(info);
            foreach (GroupStrip strip in _strips.Values)
            {
                strip.Infos.Remove(info);
            }
        }

        _infos.Remove(view);
        TabHostsGrid.Children.Remove(view.Element);
        Layout.Remove(view);
        TabGroupsPanel.SetBounds(view.Element, null);
        return new TabPlace(hadKeyboard, group, groupIndex, index);
    }

    /// <summary>The session's own place, in session-windows.json, for the tab this window was opened for (PLAN.md 7.2).</summary>
    private void RememberOwnPlacement()
    {
        if (_ownTab is { RecordSessionName.Length: > 0 } tab)
        {
            SessionWindows.Remember(tab.RecordSessionName, NormalPlacement);
        }
    }

    /// <summary>Its session's tab has gone and the window stays: an ordinary one again (PLAN.md 7.2).</summary>
    private void EndOwnWindow()
    {
        if (_ownWindow)
        {
            _placeOfOwn = NormalPlacement;
            _ownWindow = false;
        }
    }

    /// <summary>Strip layout, record, input marks, the empty state and the keyboard after a tab left.</summary>
    private void AfterTabLeft(TabPlace place, bool closesEmptyWindow = false)
    {
        RequestStripLayout();
        RecordTabs();
        RecomputeInputTargets();

        if (Tabs.Count == 0)
        {
            // A window with a question still open (an app notice) stays until it is answered (M-9).
            if (closesEmptyWindow && AppWindows.All.Count > 1 && _questions.Current is null)
            {
                _closeConfirmed = true;
                _ = Dispatcher.BeginInvoke(() => Close());
                return;
            }

            EndOwnWindow();
            ShowEmptyState();
            if (place.HadKeyboard && TabMayTakeKeyboard)
            {
                _ = Focus(); // the terminal took it along, and without it the app's own keys are dead
            }

            return;
        }

        if (_ownTab is null)
        {
            EndOwnWindow();
        }

        // The keyboard goes to the closed tab's group's next front tab, or, the
        // group gone, to the front tab of the group that took its place (PLAN.md 7).
        if (place.HadKeyboard)
        {
            IAppTab? next = place.Group is { Front: { } front }
                ? front
                : Layout.Groups[Math.Min(place.GroupIndex, Layout.Groups.Count - 1)].Front;
            SelectTab(next ?? Tabs[Math.Min(place.Index, Tabs.Count - 1)]);
            return;
        }

        // A tab that did not have the keyboard, in this group or another,
        // closes without moving it (PLAN.md 7).
        SelectTab(_active is { } active && Tabs.Contains(active) ? active : Tabs[Math.Min(place.Index, Tabs.Count - 1)]);
    }

    // --------------------------------------------------------------- groups

    /// <summary>1 for the first group, 2 for the next in reading order.</summary>
    private int GroupNumber(TabGroup<IAppTab> group)
    {
        for (int i = 0; i < Layout.Groups.Count; i++)
        {
            if (ReferenceEquals(Layout.Groups[i], group))
            {
                return i + 1;
            }
        }

        return 1;
    }

    /// <summary>The pill data of a tab, kept for whatever strip the tab lives in.</summary>
    private TabInfo InfoOf(IAppTab view) =>
        _infos.TryGetValue(view, out TabInfo? info) ? info : _infos[view] = new TabInfo(view);

    /// <summary>The group holding a tab, or null while it is not in the layout.</summary>
    private TabGroup<IAppTab>? TryGroupOf(IAppTab view)
    {
        foreach (TabGroup<IAppTab> group in Layout.Groups)
        {
            if (group.IndexOf(view) >= 0)
            {
                return group;
            }
        }

        return null;
    }

    /// <summary>What a split or a drop measures against: the content area's size.</summary>
    internal Size ContentSize => new(Math.Max(0, TabHostsGrid.ActualWidth), Math.Max(0, TabHostsGrid.ActualHeight));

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
    /// Keeps one strip per group, each with its own list of pills (every tab
    /// stays in <see cref="TabInfos"/>, whatever its group). A strip is created
    /// once and reused; a group that is gone takes its strip with it, and the
    /// first group's strip carries the ids the single strip always had.
    /// </summary>
    private void SyncGroups()
    {
        for (int index = 0; index < Layout.Groups.Count; index++)
        {
            TabGroup<IAppTab> group = Layout.Groups[index];
            if (!_strips.TryGetValue(group, out GroupStrip? strip))
            {
                strip = BuildStrip(group);
                _strips[group] = strip;
            }

            NameStrip(strip, index);
        }

        foreach ((TabGroup<IAppTab> group, GroupStrip strip) in _strips.ToList())
        {
            if (!Layout.Groups.Contains(group))
            {
                Detach(strip);
                _strips.Remove(group);
                continue;
            }

            for (int i = 0; i < group.Tabs.Count; i++)
            {
                TabInfo info = InfoOf(group.Tabs[i]);
                int at = strip.Infos.IndexOf(info);
                if (at < 0)
                {
                    strip.Infos.Insert(i, info);
                }
                else if (at != i)
                {
                    strip.Infos.Move(at, i);
                }
            }

            while (strip.Infos.Count > group.Tabs.Count)
            {
                strip.Infos.RemoveAt(strip.Infos.Count - 1);
            }
        }
    }

    /// <summary>Takes a strip out of whichever layer it is in, and lets go of its pills and its drag.</summary>
    private void Detach(GroupStrip strip)
    {
        TitleStripsLayer.Children.Remove(strip.Container);
        GroupStripsLayer.Children.Remove(strip.Container);
        strip.Items.ItemsSource = null;
        _ = _drags.Remove(strip.Drag);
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
    /// Places every group's front tab in its rectangle, and its strip where it
    /// belongs (PLAN.md 7): a group in the top row has its strip as a segment
    /// of the title bar and its whole rectangle for its tab; a group lower down
    /// keeps a 32 px strip inside its rectangle.
    /// </summary>
    internal void LayoutGroups()
    {
        if (TabHostsGrid.ActualWidth <= 0 || TabHostsGrid.ActualHeight <= 0)
        {
            return; // the panel's size change asks again
        }

        SyncGroups();
        Size area = ContentSize;

        // RDP full screen covers the monitor in a split too (PLAN.md 3.13): the
        // tab takes the whole area, the other groups' tabs are hidden without
        // being resized, and their strips and dividers go until it ends.
        if (_fullScreen && _fullScreenView is { } full)
        {
            foreach (IAppTab tab in Tabs)
            {
                if (ReferenceEquals(tab, full))
                {
                    TabGroupsPanel.SetBounds(tab.Element, new Rect(area));
                    tab.Element.Visibility = Visibility.Visible;
                }
                else if (tab.Element.Visibility == Visibility.Visible)
                {
                    tab.Element.Visibility = Visibility.Collapsed;
                }
            }

            GroupStripsLayer.Visibility = Visibility.Collapsed;
            TabHostsGrid.InvalidateArrange();
            return;
        }

        IReadOnlyDictionary<TabGroup<IAppTab>, Rect> rects = Layout.Arrange(area);
        bool oneGroup = Layout.Groups.Count == 1;
        JoinTabsButton.Visibility = oneGroup ? Visibility.Collapsed : Visibility.Visible;
        GroupStripsLayer.Visibility = oneGroup ? Visibility.Collapsed : Visibility.Visible;

        // The title bar's room, and how much ≡ ⊟ take at its right end.
        double barWidth = Math.Max(0, StripArea.ActualWidth);
        double buttons = StripButtons.ActualWidth > 0
            ? StripButtons.ActualWidth
            : StripButtons.DesiredSize.Width;
        buttons += StripButtons.Margin.Left + StripButtons.Margin.Right;

        List<(GroupStrip Strip, double Left, double Right)> segments = [];
        for (int index = 0; index < Layout.Groups.Count; index++)
        {
            TabGroup<IAppTab> group = Layout.Groups[index];
            Rect rect = rects[group];
            bool titleBar = rect.Top <= 0.5;
            Rect content = titleBar
                ? rect
                : new Rect(rect.X, rect.Y + TabLayout<IAppTab>.StripHeight, rect.Width, Math.Max(0, rect.Height - TabLayout<IAppTab>.StripHeight));
            foreach (IAppTab tab in group.Tabs)
            {
                if (ReferenceEquals(tab, group.Front))
                {
                    TabGroupsPanel.SetBounds(tab.Element, content);
                    tab.Element.Visibility = Visibility.Visible;
                }
                else
                {
                    TabGroupsPanel.SetBounds(tab.Element, null);
                }
            }

            if (!_strips.TryGetValue(group, out GroupStrip? strip))
            {
                continue;
            }

            strip.TitleBar = titleBar;
            if (titleBar)
            {
                // Placed below, once every top-row segment is known.
                double left = TabHostsGrid.TranslatePoint(new Point(rect.Left, 0), TitleStripsLayer).X;
                double right = TabHostsGrid.TranslatePoint(new Point(rect.Right, 0), TitleStripsLayer).X;
                segments.Add((strip, left, right));
                if (!TitleStripsLayer.Children.Contains(strip.Container))
                {
                    GroupStripsLayer.Children.Remove(strip.Container);
                    TitleStripsLayer.Children.Add(strip.Container);
                }

                // No background in the title bar: only the pills take the
                // pointer, and the rest of the bar still drags the window.
                strip.Container.Background = null;

                Canvas.SetTop(strip.Container, 0);
                strip.Container.Height = Math.Max(0, rect.Height > 0 ? Math.Min(StripArea.ActualHeight, rect.Height) : StripArea.ActualHeight);
            }
            else
            {
                if (!GroupStripsLayer.Children.Contains(strip.Container))
                {
                    TitleStripsLayer.Children.Remove(strip.Container);
                    GroupStripsLayer.Children.Add(strip.Container);
                }

                strip.Container.Background = (Brush)FindResource("Panel");

                Canvas.SetLeft(strip.Container, rect.X);
                Canvas.SetTop(strip.Container, rect.Y);
                strip.Container.Width = rect.Width;
                strip.Container.Height = TabLayout<IAppTab>.StripHeight;
                strip.Width = rect.Width;
            }
        }

        PlaceTitleSegments(segments, Math.Max(0, barWidth - buttons));
        DrawDividers();
        TabHostsGrid.InvalidateArrange();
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

    /// <summary>
    /// A 1 px line centred in each 6 px gap between groups, with the gap as its
    /// invisible hit area: a divider drags and a double-click equalizes its two
    /// sides (PLAN.md 7). The elements are reused, so a drag keeps its capture.
    /// </summary>
    private void DrawDividers()
    {
        IReadOnlyList<LayoutDivider> dividers = Layout.Dividers(ContentSize);
        while (_dividers.Count > dividers.Count)
        {
            GroupStripsLayer.Children.Remove(_dividers[^1]);
            _dividers.RemoveAt(_dividers.Count - 1);
        }

        for (int i = 0; i < dividers.Count; i++)
        {
            LayoutDivider divider = dividers[i];
            if (i >= _dividers.Count)
            {
                Grid hit = new() { Background = Brushes.Transparent };
                AutomationProperties.SetAutomationId(hit, "GroupDivider");
                hit.MouseLeftButtonDown += Divider_Pressed;
                hit.MouseMove += Divider_Moved;
                hit.MouseLeftButtonUp += Divider_Released;
                hit.LostMouseCapture += (_, _) => _dragging = null;
                _ = GroupStripsLayer.Children.Add(hit);
                _dividers.Add(hit);
            }

            if (_dividers[i] is not Grid area)
            {
                continue;
            }

            area.Tag = divider;
            area.Width = divider.Direction == SplitDirection.Columns ? TabLayout<IAppTab>.Gap : Math.Max(0, divider.Bounds.Width);
            area.Height = divider.Direction == SplitDirection.Rows ? TabLayout<IAppTab>.Gap : Math.Max(0, divider.Bounds.Height);
            Canvas.SetLeft(area, divider.Bounds.X);
            Canvas.SetTop(area, divider.Bounds.Y);
            area.Cursor = divider.Direction == SplitDirection.Columns ? Cursors.SizeWE : Cursors.SizeNS;
            if (area.Children.Count == 0)
            {
                _ = area.Children.Add(new System.Windows.Shapes.Line
                {
                    Stroke = (Brush)FindResource("Line"),
                    StrokeThickness = 1,
                    IsHitTestVisible = false,
                });
            }

            var line = (System.Windows.Shapes.Line)area.Children[0];
            if (divider.Direction == SplitDirection.Columns)
            {
                line.X1 = line.X2 = TabLayout<IAppTab>.Gap / 2;
                line.Y1 = 0;
                line.Y2 = Math.Max(0, divider.Bounds.Height);
            }
            else
            {
                line.Y1 = line.Y2 = TabLayout<IAppTab>.Gap / 2;
                line.X1 = 0;
                line.X2 = Math.Max(0, divider.Bounds.Width);
            }
        }
    }

    private Point _dividerStart;
    private LayoutDivider? _dragging;

    private void Divider_Pressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Grid area || area.Tag is not LayoutDivider divider)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            Layout.Equalize(divider);
            LayoutGroups();
            RecordTabs();
            e.Handled = true;
            return;
        }

        _dragging = divider;
        _dividerStart = e.GetPosition(TabHostsGrid);
        _ = area.CaptureMouse();
        e.Handled = true;
    }

    private void Divider_Moved(object sender, MouseEventArgs e)
    {
        if (_dragging is not { } divider)
        {
            return;
        }

        // Only the distance the divider moved is taken from the pointer, so past
        // a group's minimum the pointer has to come back before it moves again.
        Point now = e.GetPosition(TabHostsGrid);
        bool columns = divider.Direction == SplitDirection.Columns;
        double delta = columns ? now.X - _dividerStart.X : now.Y - _dividerStart.Y;
        double moved = Layout.DragDivider(divider, delta, ContentSize);
        if (moved == 0)
        {
            return;
        }

        _dividerStart = columns ? new Point(_dividerStart.X + moved, _dividerStart.Y) : new Point(_dividerStart.X, _dividerStart.Y + moved);
        LayoutGroups();
    }

    private void Divider_Released(object sender, MouseButtonEventArgs e)
    {
        _dragging = null;
        if (sender is Grid area)
        {
            area.ReleaseMouseCapture();
        }

        RecordTabs();
    }

    /// <summary>Reorders one group's tabs (a pill dragged along its strip).</summary>
    // ---------------------------------------------------- drops between groups

    private (TabGroup<IAppTab> Group, DropSide Side, int Index)? _dropTarget;

    /// <summary>
    /// The pointer left its strip: the group under it is the target, and
    /// <see cref="TabLayout{TTab}.DropZone"/> names the side or the middle
    /// (PLAN.md 7). A side the layout refuses shows nothing.
    /// </summary>
    private static bool Contains(FrameworkElement element, Point screenPoint)
    {
        Point local = element.PointFromScreen(screenPoint);
        return local.X >= 0 && local.Y >= 0 && local.X <= element.ActualWidth && local.Y <= element.ActualHeight;
    }

    /// <summary>
    /// The slot under the pointer in a strip: how many of its other pills lie
    /// left of it, which is the place the tab ends up in (a reorder's reading
    /// of <see cref="TabLayout{TTab}.Move"/>, and an insert for another group's).
    /// </summary>
    private static int PillSlot(GroupStrip strip, IAppTab dragged, Point screenPoint)
    {
        double x = strip.Items.PointFromScreen(screenPoint).X;
        int index = 0;
        foreach (TabInfo info in strip.Infos)
        {
            if (ReferenceEquals(info.View, dragged) ||
                strip.Items.ItemContainerGenerator.ContainerFromItem(info) is not FrameworkElement pill)
            {
                continue;
            }

            if (pill.TranslatePoint(new Point(pill.ActualWidth / 2, 0), strip.Items).X < x)
            {
                index++;
            }
        }

        return index;
    }

    /// <summary>Draws the landing place over the window: the group, or the half a side drop takes.</summary>
    private void ShowDropHighlight(Rect rect, DropSide side)
    {
        StripDropPopup.IsOpen = false;
        Rect shown = side switch
        {
            DropSide.Left => new Rect(rect.X, rect.Y, rect.Width / 2, rect.Height),
            DropSide.Right => new Rect(rect.X + (rect.Width / 2), rect.Y, rect.Width / 2, rect.Height),
            DropSide.Top => new Rect(rect.X, rect.Y, rect.Width, rect.Height / 2),
            DropSide.Bottom => new Rect(rect.X, rect.Y + (rect.Height / 2), rect.Width, rect.Height / 2),
            _ => rect,
        };

        DropHighlightBox.Width = Math.Max(1, shown.Width);
        DropHighlightBox.Height = Math.Max(1, shown.Height);
        Point screen = TabHostsGrid.PointToScreen(new Point(shown.X, shown.Y));
        double scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        DropHighlightPopup.HorizontalOffset = screen.X / scale;
        DropHighlightPopup.VerticalOffset = screen.Y / scale;
        DropHighlightPopup.IsOpen = true;
    }

    /// <summary>
    /// Marks a drop into <paramref name="strip"/> with a bar at
    /// <paramref name="slot"/> (<see cref="TabStripLayout.InsertX"/>), kept
    /// inside the strip's visible part when it scrolls.
    /// </summary>
    private void ShowStripMarker(GroupStrip strip, IAppTab dragged, int slot)
    {
        var others = new List<(double Left, double Right)>();
        foreach (TabInfo info in strip.Infos)
        {
            if (ReferenceEquals(info.View, dragged) ||
                strip.Items.ItemContainerGenerator.ContainerFromItem(info) is not FrameworkElement pill)
            {
                continue;
            }

            double left = pill.TranslatePoint(new Point(0, 0), strip.Items).X;
            others.Add((left, left + pill.ActualWidth));
        }

        double scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        Point at = strip.Items.PointToScreen(new Point(TabStripLayout.InsertX(others, slot), 0));
        double first = strip.Scroller.PointToScreen(new Point(0, 0)).X;
        double last = strip.Scroller.PointToScreen(new Point(strip.Scroller.ActualWidth, 0)).X;
        double x = Math.Clamp(at.X, first, Math.Max(first, last));
        StripDropBar.Height = Math.Max(1, strip.Items.ActualHeight);
        StripDropPopup.HorizontalOffset = (x / scale) - (StripDropBar.Width / 2);
        StripDropPopup.VerticalOffset = at.Y / scale;
        StripDropPopup.IsOpen = true;
    }

    private void MoveWithinGroup(TabGroup<IAppTab> group, int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= group.Tabs.Count || to >= group.Tabs.Count)
        {
            return;
        }

        Layout.Move(group.Tabs[from], group, to);
        SyncGroups();
        RequestStripLayout();
        RecordTabs();
    }

    /// <summary>The active tab one place to the left or the right in its strip; nothing at its end.</summary>
    private void MoveActiveTab(int by)
    {
        if (_active is not null && TryGroupOf(_active) is { } group)
        {
            int at = group.IndexOf(_active);
            MoveWithinGroup(group, at, at + by);
        }
    }

    /// <summary>Ctrl+Alt with an arrow: the neighbouring group takes the keyboard.</summary>
    private void FocusGroup(DropSide side)
    {
        if (_active is null || TryGroupOf(_active) is not { } from)
        {
            return;
        }

        if (Layout.Neighbour(from, side, ContentSize)?.Front is { } front)
        {
            SelectTab(front);
        }
    }

    /// <summary>
    /// The same keys in a remote desktop whose session has <c>leaveKeys</c>. They always leave it (PLAN.md 3.13): without
    /// a neighbour to the tab beside it, or else to its own pill, where the app's keys work and Enter goes back in.
    /// </summary>
    private void LeaveRemoteDesktop(SessionView tab, DropSide side)
    {
        if (!ReferenceEquals(tab, _active) || TryGroupOf(tab) is not { } from)
        {
            return;
        }

        if (Layout.Neighbour(from, side, ContentSize)?.Front is { } front)
        {
            SelectTab(front);
        }
        else if (side is DropSide.Left or DropSide.Right && from.Tabs.Count > 1)
        {
            CycleTab(side == DropSide.Left ? -1 : 1);
        }
        else
        {
            LeaveFullScreen();
            KeyboardToPill(tab);

            // Nothing on the pill shows it, so the line says it: until the keyboard is back, by Enter, a click or full screen.
            const string word = "the keyboard left the remote desktop · Enter goes back";
            tab.SayInPassing(word);
            if (PillOf(tab) is { } pill)
            {
                pill.IsKeyboardFocusWithinChanged += Changed;
                void Changed(object sender, DependencyPropertyChangedEventArgs e)
                {
                    if (!pill.IsKeyboardFocusWithin)
                    {
                        pill.IsKeyboardFocusWithinChanged -= Changed;
                        tab.EndPassingWord(word);
                    }
                }
            }

            return;
        }

        if (_active is { } shown && tab.RdpControlHasKeyboard(new WindowInteropHelper(this).Handle))
        {
            KeyboardToPill(shown); // a tab still connecting has nothing that takes it: it would stay in the desktop now hidden
        }
    }

    private void KeyboardToPill(IAppTab tab) => _ = PillOf(tab)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    /// <summary>
    /// Ctrl+Alt+Shift with an arrow: the keyboard tab moves to the neighbouring
    /// group's end, or splits its own group on that side when there is none and
    /// the result stays usable. It keeps the keyboard either way.
    /// </summary>
    private void MoveTabToGroup(DropSide side)
    {
        if (_active is null || TryGroupOf(_active) is not { } from)
        {
            return;
        }

        IAppTab active = _active;
        if (Layout.Neighbour(from, side, ContentSize) is { } neighbour)
        {
            Layout.Move(active, neighbour, neighbour.Tabs.Count);
        }
        else if (Layout.CanSplit(from, side, ContentSize))
        {
            _ = Layout.SplitOff(active, from, side);
        }
        else
        {
            return;
        }

        SelectTab(active);
        RequestStripLayout();
        RecordTabs();
    }

    /// <summary>Join All Tabs: every tab back into one strip, the keyboard tab in front.</summary>
    internal void JoinAllTabs()
    {
        if (_active is null || Layout.Groups.Count < 2 || TryGroupOf(_active) is null)
        {
            return;
        }

        Layout.Join(_active);
        SelectTab(_active);
        SyncGroups();
        RequestStripLayout();
        RecordTabs();
    }

    private void JoinTabsButton_Click(object sender, RoutedEventArgs e) => JoinAllTabs();

    private void TabMenuJoin_Click(object sender, RoutedEventArgs e) => JoinAllTabs();

    private void TabMenuImport_Click(object sender, RoutedEventArgs e) => OpenImport();

    private void TabMenuExport_Click(object sender, RoutedEventArgs e) => OpenExport();

    /// <summary>The window's tabs that show Reconnect (PLAN.md 3.7), in the order they came to it; one that waits with its rdp login goes on with that.</summary>
    private IEnumerable<SessionView> ReconnectableTabs() =>
        TabInfos.Select(info => info.View).OfType<SessionView>().Where(view => view.CanReconnect && !view.AsksRdpLogin);

    /// <summary>Reconnect All (PLAN.md 3.7): each such tab does what its own Reconnect does, those on the screen first.</summary>
    private void TabMenuReconnectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (SessionView view in ReconnectableTabs().OrderByDescending(view => view.IsShown).ToList())
        {
            view.ReconnectFromMenu();
        }
    }

    /// <summary>Arrange Tabs…: the layout picker under ≡ (PLAN.md 7).</summary>
    private void TabMenuArrange_Click(object sender, RoutedEventArgs e) => OpenArrangePicker();

    /// <summary>Save Layout… opens the drawer's name field with what tabs.json would record now.</summary>
    private void TabMenuSaveLayout_Click(object sender, RoutedEventArgs e)
    {
        LastTabsFile record = CurrentRecord();
        LeaveFullScreen();
        _drawerContent.Reload();
        OpenDrawer();
        SetDrawerOpen(true);
        _drawerContent.StartSaveLayout(record);
    }

    internal void OpenArrangePicker()
    {
        if (Tabs.Count == 0)
        {
            return;
        }

        // Opened once the tab menu that asked has closed, so its closing cannot
        // take the picker's capture; an outside click closes it, and the
        // keyboard is on its first shape, so Escape and the arrows reach it.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ArrangePopup.IsOpen = true;
            _ = ArrangeOneStrip.Focus();
        });
    }

    private void CloseArrangePicker()
    {
        ArrangePopup.IsOpen = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, KeyboardBackToTab);
    }

    /// <summary>
    /// Arranges every open tab into a ready-made shape: the tabs in reading
    /// order, the keyboard tab first, and the picker closes.
    /// </summary>
    private void ApplyPreset(LayoutPreset preset)
    {
        ArrangePopup.IsOpen = false;
        if (_active is null || TryGroupOf(_active) is null)
        {
            return;
        }

        List<IAppTab> inOrder = [.. Layout.Groups.SelectMany(group => group.Tabs)];
        Layout.Apply(preset, inOrder, _active);
        SelectTab(_active);
        SyncGroups();
        RequestStripLayout();
        RecordTabs();
    }

    private void ArrangeOneStrip_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.OneStrip);

    private void ArrangeTwoColumns_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.TwoColumns);

    private void ArrangeThreeColumns_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.ThreeColumns);

    private void ArrangeTwoRows_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.TwoRows);

    private void ArrangeGrid_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.Grid);

    private void ArrangeBigAndTwo_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.BigAndTwo);

    /// <summary>
    /// The arrow a group key takes its direction from; null for other keys.
    /// The chords are modifiers alone, as Go to tab's are (PLAN.md 5, 7).
    /// </summary>
    private static DropSide? ArrowSide(Key key) => key switch
    {
        Key.Left => DropSide.Left,
        Key.Right => DropSide.Right,
        Key.Up => DropSide.Top,
        Key.Down => DropSide.Bottom,
        _ => null,
    };

    /// <summary>Handles Ctrl+Alt(+Shift) with an arrow; true when the key was the app's.</summary>
    private bool HandleGroupKey(KeyEventArgs e)
    {
        // With Alt held WPF reports Key.System and keeps the real key in SystemKey.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is not (Key.Left or Key.Right or Key.Up or Key.Down) ||
            ArrowSide(key) is not { } side)
        {
            return false;
        }

        KeyMap keys = AppSettings.Current.KeyMap;
        ModifierKeys modifiers = Keyboard.Modifiers & KeyChord.Used;
        KeyChord move = keys[KeyCommand.MoveTabToGroup];
        KeyChord focus = keys[KeyCommand.FocusGroup];
        if (!move.IsNone && modifiers == move.Modifiers && move.Key == Key.None)
        {
            if (!e.IsRepeat)
            {
                MoveTabToGroup(side);
            }

            return true;
        }

        if (!focus.IsNone && modifiers == focus.Modifiers && focus.Key == Key.None)
        {
            if (!e.IsRepeat)
            {
                FocusGroup(side);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Asks a question in the card under <paramref name="near"/>'s pill, or at
    /// the window's right when it is about the window. <paramref name="onYes"/>
    /// runs only for the action button; Cancel (the default, and Escape) drops
    /// it. A question the user caused opens at once; the one on screen waits
    /// in line rather than being replaced.
    /// </summary>
    public bool Ask(string question, string yes, Action onYes, Action? onCancel = null, IAppTab? near = null, QuestionSource source = QuestionSource.User) =>
        Enqueue(new Question
        {
            Text = question,
            Action = yes,
            OnYes = onYes,
            OnCancel = onCancel,
            Tab = near,
            Source = source,
        });

    /// <summary>Adds a fully built question; false when the same tab and text is already asked.</summary>
    public bool Ask(Question question) => Enqueue(question);

    /// <summary>
    /// Removes a current or waiting question; the next one opens. Runs no callback. <paramref name="keepsKeyboard"/>: whoever
    /// has gone on in the tab meanwhile stays there, and only a keyboard still in the card goes back.
    /// </summary>
    public void RemoveQuestion(Question question, bool keepsKeyboard = false)
    {
        bool onScreen = QuestionPopup.IsOpen && ReferenceEquals(_shownQuestion, question) &&
            !(keepsKeyboard && QuestionPopup.Child is { IsKeyboardFocusWithin: false });
        _questions.Remove(question);
        if (onScreen)
        {
            RestoreAskFocus(Keyboard.FocusedElement);
        }
    }

    /// <summary>A notice has one action; Escape dismisses it without running the action.</summary>
    public void AskNotice(string question, string action, Action onAction, IAppTab? near = null, bool overModal = false, Action? onShown = null) =>
        Enqueue(new Question
        {
            Text = question,
            Action = action,
            ShowCancel = false,
            OnYes = onAction,
            Tab = near,
            Source = QuestionSource.App,
            AllowOverModal = overModal,
            OnShown = onShown,
        });

    /// <summary>
    /// Adds a question to the line. The before-focus is remembered when the
    /// line was empty, so answering the last one gives the keyboard back where
    /// it was before the first question.
    /// </summary>
    private bool Enqueue(Question question)
    {
        if (!AppWindows.All.Contains(this))
        {
            return false; // closed: a save that was still running found a conflict, and its card would belong to no window
        }

        if (_questions.Current is null || !QuestionPopup.IsOpen)
        {
            _focusBeforeAsk = Keyboard.FocusedElement;
        }

        if (question.Source == QuestionSource.User && AppWindows.AnotherInFront(this))
        {
            BringForward(); // the user's own doing: Exit in another window, or a close from the taskbar, minimised too
        }

        if (!_questions.Add(question))
        {
            ShowCurrentQuestion(); // it may have lost its window
            return false;
        }

        if (question.ShowCancel)
        {
            BellSignal.Attention(this); // it needs an answer, and this window may be behind (PLAN.md 7.2)
        }

        return true;
    }

    /// <summary>
    /// Shows the question on screen in the card, places it under the pill it
    /// is about (or at the window's right), and closes the card when the line
    /// is empty. Runs on every change of the line and after a window or strip
    /// move.
    /// </summary>
    private void ShowCurrentQuestion()
    {
        LeaveFullScreen();
        UpdatePillQuestions();
        Question? current = _questions.Current;
        if (current is null)
        {
            CloseQuestionCard();
            return;
        }

        if (WindowState == WindowState.Minimized || QuestionBlocked(current))
        {
            _shownQuestion = current;
            QuestionPopup.IsOpen = false;
            return;
        }

        if (QuestionPopup.IsOpen && PopupHandle() == IntPtr.Zero)
        {
            QuestionPopup.IsOpen = false; // its window is gone, which the Popup does not notice; opened again, it makes another
        }

        bool fresh = !ReferenceEquals(_shownQuestion, current) || !QuestionPopup.IsOpen;
        if (!fresh)
        {
            PlaceQuestionCard(nudge: false);
            return;
        }

        _shownQuestion = current;
        ConfirmText.Text = current.Text;
        AutomationProperties.SetHelpText(ConfirmText, current.Text);
        ConfirmYesButton.Content = current.Action;
        ConfirmCancelButton.Visibility = current.ShowCancel ? Visibility.Visible : Visibility.Collapsed;
        ConfirmYesButton.IsDefault = !current.ShowCancel || current.ActionIsDefault;
        ConfirmCancelButton.IsDefault = current.ShowCancel && !current.ActionIsDefault;
        MoreRow.Children.Clear();
        QuestionRow.Children.Clear();
        QuestionRow.Children.Add(ConfirmText);
        if (current.More.Count == 0 && !current.ButtonsBelow)
        {
            // As before: the action and Cancel stand beside the text.
            ConfirmYesButton.Margin = new Thickness(8, 0, 0, 0);
            ConfirmCancelButton.Margin = new Thickness(8, 0, 0, 0);
            QuestionRow.Children.Add(ConfirmYesButton);
            QuestionRow.Children.Add(ConfirmCancelButton);
            MoreRow.Visibility = Visibility.Collapsed;
        }
        else
        {
            // All the buttons share one row under the text, left-aligned.
            ConfirmYesButton.Margin = new Thickness(0);
            ConfirmCancelButton.Margin = new Thickness(8, 0, 0, 0);
            MoreRow.Children.Add(ConfirmYesButton);
            for (int i = 0; i < current.More.Count; i++)
            {
                QuestionChoice choice = current.More[i];
                var button = new Button
                {
                    Content = choice.Label,
                    Style = (Style)FindResource("Button.Small"),
                    Margin = new Thickness(8, 0, 0, 0),
                    Tag = choice,
                };
                AutomationProperties.SetAutomationId(button, $"ConfirmMore{i + 1}");
                button.Click += ConfirmMore_Click;
                MoreRow.Children.Add(button);
            }

            MoreRow.Children.Add(ConfirmCancelButton);
            MoreRow.Visibility = Visibility.Visible;
        }

        QuestionPopup.IsOpen = true;
        TraceFocus("queue", PopupHandle());
        BringQuestionCardToTop(); // at once: WPF opens a popup above every app
        _confirmShownAt = Environment.TickCount64;
        PlaceQuestionCard(nudge: false);
        // The popup's window exists by now, so the card takes the keyboard
        // right here instead of waiting for a queued step the UI thread can
        // starve while it answers UI Automation (nightly 249, run 253: queued,
        // never dispatched, with no key or mouse input waiting). Only
        // while this app is in front — its main window, or the card's own popup
        // when it already has the keyboard: at startup the window's own
        // activation is still pending, and taking the focus into the popup
        // first left the app in the background for the rest of the run
        // (Focus_returns_after_a_question_or_a_notice), while a question asked
        // with another app in front must not bring this one forward. The
        // queued step below is then the second try.
        IntPtr main = new WindowInteropHelper(this).Handle;
        IntPtr popup = PopupHandle();
        IntPtr foreground = GetForegroundWindow();
        if (foreground == main || foreground == popup)
        {
            TakeQuestionFocus(current, "question-open");
        }
        else
        {
            TraceFocus("question-open", popup, "skipped=not-foreground");
        }
        long queuedAt = Environment.TickCount64;
        bool ran = false;
        DispatcherTimer? stillQueued = null;
        if (FocusTracePath is not null)
        {
            // One shot, ticking once after a second, at a priority above the
            // focus step's own: it says the step was queued and still had not
            // run, which a question that never gets the keyboard needs to show
            // (nightly 249). A trace-only object: never created without it.
            var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(1000) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!ran)
                {
                    TraceFocus("still-queued", PopupHandle(), string.Create(
                        CultureInfo.InvariantCulture,
                        $"after={Environment.TickCount64 - queuedAt}"));
                }
            };
            timer.Start();
            stillQueued = timer;
        }

        try
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                ran = true;
                stillQueued?.Stop();
                // Before TakeQuestionFocus: this line says the queued focus step
                // ran at all, which is what a question that never gets the
                // keyboard has to show (nightly 249).
                TraceFocus("question-callback", PopupHandle(), string.Create(
                    CultureInfo.InvariantCulture,
                    $"waited={Environment.TickCount64 - queuedAt}"));
                // Second try only: a late run must not take the keyboard from a
                // later question, or from whatever the user went to after
                // answering this one.
                if (ReferenceEquals(_shownQuestion, current) && QuestionPopup.IsOpen)
                {
                    BringQuestionCardToTop();
                    if (!ReferenceEquals(_cardKeyboardFor, current) || GetFocus() != PopupHandle() || QuestionPopup.Child is not { IsKeyboardFocusWithin: true })
                    {
                        TakeQuestionFocus(current, "question"); // else a Tab pressed meanwhile would be undone, and Enter answer another button
                    }
                }

                // A field's tooltip that goes now takes its window, and the main one, above the card.
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    if (QuestionPopup.IsOpen)
                    {
                        BringQuestionCardToTop();
                    }
                });

                AutomationPeer? peer = UIElementAutomationPeer.FromElement(ConfirmText) ?? UIElementAutomationPeer.CreatePeerForElement(ConfirmText);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            });
        }
        catch (InvalidOperationException)
        {
            // The dispatcher is shutting down; nothing can take the keyboard then.
        }

        if (!current.WasShown)
        {
            current.WasShown = true;
            current.OnShown?.Invoke();
        }
    }

    /// <summary>Each pill's question state: open for the card's question, waiting for the rest of the line.</summary>
    private void UpdatePillQuestions()
    {
        Question? current = _questions.Current;
        foreach (TabInfo info in TabInfos)
        {
            string state = current is not null && ReferenceEquals(current.Tab, info.View)
                ? "question open"
                : _questions.Waiting.Any(waiting => ReferenceEquals(waiting.Tab, info.View))
                    ? "question waiting"
                    : string.Empty;
            info.View.PillQuestion = state;
        }
    }

    /// <summary>
    /// True while the card may not show the question: a modal dialog (the
    /// window disabled) is up, or an app question would take the keyboard
    /// from an overlay being typed in.
    /// </summary>
    private bool QuestionBlocked(Question question) =>
        (!IsEnabled && !question.AllowOverModal) ||
        (question.Source == QuestionSource.App && !question.AllowOverOverlay && !question.WasShown && AnyOverlayHasKeyboard());

    /// <summary>
    /// A tab may take the keyboard by itself: no dialog or question has it, no drawer, card, menu or sheet (to WPF
    /// each is a window of its own), nor another of the app's windows.
    /// </summary>
    internal bool TabMayTakeKeyboard =>
        !TabsCovered && !QuestionCardOpen &&
        _commandList is not { IsOpen: true } && // its field gets WPF's focus a moment after it opens
        (Keyboard.FocusedElement is not DependencyObject focused ||
            PresentationSource.FromDependencyObject(focused) is not { } source ||
            ReferenceEquals(source, PresentationSource.FromVisual(this))) &&
        (AppWindows.InFront() is not { } front || ReferenceEquals(front, this));

    /// <summary>A dialog has the window, or a sheet lies over the tabs: no terminal takes the keyboard, asked to or not.</summary>
    internal bool TabsCovered => !IsEnabled || OpenSheet is not null;

    /// <summary>The import or export sheet that covers the tabs.</summary>
    private Overlay? OpenSheet => _importSheet is { IsOpen: true } ? _importSheet : _exportSheet is { IsOpen: true } ? _exportSheet : null;

    /// <summary>
    /// The tab in front gets the keyboard when nothing in this window uses it. The menu's button does
    /// not: it only keeps the focus from the menu, or from a press that is still held.
    /// </summary>
    private void GiveTabKeyboard()
    {
        // A native window's host counts as nobody: the window in it may not have the keyboard that the host was given. Nor
        // does a remote desktop's surface, which holds it only until the desktop is back.
        if (Keyboard.FocusedElement is null or MainWindow or HwndHost or RdpView || (!TabMenuButton.IsPressed && ReferenceEquals(Keyboard.FocusedElement, TabMenuButton)))
        {
            KeyboardBackToTab();
        }
    }

    /// <summary>After a press on the header that selected no tab: its button has the keyboard, and nobody types there.</summary>
    private void KeyboardBackToTab()
    {
        if (TabMayTakeKeyboard)
        {
            _active?.RefreshFocus();
        }
    }

    void ITabDragSink.Ended() => KeyboardBackToTab();

    private bool AnyOverlayHasKeyboard() =>
        _drawer.HasKeyboard ||
        _forwardsCard?.HasKeyboard == true ||
        _commandList?.HasKeyboard == true ||
        _updateCard?.HasKeyboard == true ||
        _importSheet?.HasKeyboard == true ||
        _exportSheet?.HasKeyboard == true;

    /// <summary>
    /// The card is a popup above the app's own windows, and only those. WPF
    /// opens a popup as a topmost window, so a question asked while another app
    /// was in front lay over that app (2026-12-03: the clipboard notice, over
    /// Chrome).
    /// </summary>
    private void BringQuestionCardToTop()
    {
        if (PresentationSource.FromVisual(ConfirmText) is HwndSource source && source.Handle != IntPtr.Zero)
        {
            Overlay.PlaceAboveApp(source.Handle, new WindowInteropHelper(this).Handle);
        }
    }

    /// <summary>The card's own keys: Escape and the app's chords work while it has the keyboard.</summary>
    private void QuestionCard_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TypedOn(e) || (e.IsRepeat && (e.Key is Key.Enter or Key.Space || e.SystemKey == Key.F4)))
        {
            // Held since before the question came (an Alt+F4 that asked it, too), or typed on into it: only a press of its own answers it.
            e.Handled = true;
            return;
        }

        HandleFormKey(e);
    }

    private void GuardCard()
    {
        _cardGuarded = _questions.Current?.Source == QuestionSource.App;
        _cardKeyboardAt = Environment.TickCount64;
        _cardKeyAt = 0;
        _cardMoved = false;
    }

    /// <summary>
    /// The key belongs to what was being typed when the app's question came. Escape never does (it is Cancel), nor a
    /// chord of the app's.
    /// </summary>
    private bool TypedOn(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key; // with Alt
        if (!_cardGuarded || key == Key.Escape ||
            ((Keyboard.Modifiers & ~ModifierKeys.Shift) != 0 && key is not (Key.Enter or Key.Space)))
        {
            return false;
        }

        long now = Environment.TickCount64;
        bool answers = key is Key.Enter or Key.Space;
        bool moves = key is Key.Tab or Key.Left or Key.Right or Key.Up or Key.Down;
        if ((_cardFollows && moves) || (now - _cardKeyboardAt >= TypedOnMs && now - _cardKeyAt >= TypingPauseMs))
        {
            if (_cardMoved && answers)
            {
                // Meant for the button that Tab would have gone to, not for the one that has the keyboard.
                _cardMoved = false;
                _cardKeyAt = now;
                return true;
            }

            _cardGuarded = false;
            return false;
        }

        if (answers && !_cardMoved && now - _cardKeyboardAt >= TypedOnMostMs)
        {
            return false; // pressed again and again: for the button the card opened on, never for one a Tab went to
        }

        _cardMoved |= moves;
        _cardKeyAt = now;
        return true;
    }

    /// <summary>The card's window loses the front, and gets it back: to another window or program, not to this one.</summary>
    private IntPtr QuestionPopupMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0006 /* WM_ACTIVATE */)
        {
            if (((long)wParam & 0xFFFF) != 0)
            {
                _cardWaits = false;
                GuardCard();
            }
            else if (QuestionPopup.IsOpen && !AppWindows.IsOf(this, lParam))
            {
                _cardWaits = true;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Places the card: its top 4 DIP below the header, its left at the asking
    /// pill's left edge (scrolled into view first if the strip hid it), clamped
    /// inside the window; a question with no tab ends 10 DIP inside the
    /// window's right edge.
    /// </summary>
    private void PlaceQuestionCard(bool nudge)
    {
        Question? current = _questions.Current;
        if (!QuestionPopup.IsOpen || current is null || QuestionPopup.Child is not FrameworkElement card)
        {
            return;
        }

        _placingQuestionCard = true;
        try
        {
            PlaceQuestionCardCore(current, card, nudge);
        }
        finally
        {
            _placingQuestionCard = false;
        }
    }

    private void PlaceQuestionCardCore(Question current, FrameworkElement card, bool nudge)
    {
        card.UpdateLayout();
        double windowWidth = Root.ActualWidth;
        double maximum = windowWidth - 10 - card.ActualWidth;
        double left;
        double top = Root.RowDefinitions[0].ActualHeight;
        if (current.Tab is IAppTab view && PillOf(view) is { } pill)
        {
            // The pill scrolls into view in its own strip, only when it is out
            // of view: a scroll asks for this placement again, and the arrows
            // must still scroll the strip while a question is open.
            if (ScrollerOf(pill) is { } scroller)
            {
                double at = pill.TranslatePoint(new Point(0, 0), scroller).X;
                if (at < -0.5 || at + pill.ActualWidth > scroller.ViewportWidth + 0.5)
                {
                    pill.BringIntoView();
                    scroller.UpdateLayout();
                }
            }

            left = pill.TranslatePoint(new Point(0, 0), Root).X;

            // Under its pill in whichever strip it is: a lower group's strip is
            // below the title bar, and the card must not hang at the top.
            top = Math.Max(top, pill.TranslatePoint(new Point(0, pill.ActualHeight), Root).Y);
        }
        else
        {
            left = maximum;
        }

        double placed = Math.Clamp(left, 10, Math.Max(10, maximum));
        bool unchanged = Math.Abs(QuestionPopup.HorizontalOffset - placed) < 0.5;
        QuestionPopup.HorizontalOffset = placed;
        QuestionPopup.VerticalOffset = top + 4;

        // A Relative popup keeps its screen place when the window moves; the
        // same offsets do not make WPF re-position it, so nudge them once. Only
        // a move needs it: after a size or scroll change the place itself moved.
        // Compared with the clamped place: a card pushed in from the right
        // edge must follow the window too.
        if (nudge && unchanged)
        {
            QuestionPopup.HorizontalOffset = placed + 0.5;
            QuestionPopup.HorizontalOffset = placed;
        }
    }

    /// <summary>
    /// Takes the Win32 focus into the card (a popup is a window of its own)
    /// and then focuses its default control. <paramref name="label"/> names the
    /// attempt in the trace: <c>question-open</c> when the card opens, or
    /// <c>question</c> from the queued second try.
    /// </summary>
    private void TakeQuestionFocus(Question question, string label)
    {
        IntPtr popup = PopupHandle();
        _cardWaits = AppWindows.AnotherInFront(this);
        if (_cardWaits)
        {
            TraceFocus(label, popup, "skipped=another-window"); // it takes it when this window comes forward
            return;
        }

        if (PresentationSource.FromVisual(ConfirmText) is HwndSource card)
        {
            card.RemoveHook(QuestionPopupMessage);
            card.AddHook(QuestionPopupMessage);
        }

        if (!ReferenceEquals(_cardKeyboardFor, question))
        {
            _cardKeyboardFor = question;
            _cardFollows = question.Tab is FileView && _cardAnswered is { } answered && Environment.TickCount64 - _cardAnsweredAt < TypedOnMs &&
                ReferenceEquals(answered.Tab, question.Tab) && answered.Action == question.Action;
            GuardCard();
        }

        string setFocus = "setfocus=none";
        if (popup != IntPtr.Zero)
        {
            IntPtr previous = SetFocus(popup);
            int error = Marshal.GetLastWin32Error();
            // SetFocus returns the window that had the focus: NULL is still a
            // success when no window had it, and only an error is a failure.
            setFocus = previous != IntPtr.Zero || error == 0 ? "setfocus=ok" : $"setfocus=failed err={error}";
        }

        if (!question.ShowCancel || question.ActionIsDefault)
        {
            _ = ConfirmYesButton.Focus();
        }
        else
        {
            _ = ConfirmCancelButton.Focus();
        }

        _cardWaits = AppWindows.InFront() is null; // another program is, and the card may have to take it again
        TraceFocus(label, popup, setFocus);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => TraceFocus("question-idle", popup));
    }

    /// <summary>True while the question card is up, so the terminal must not take the keyboard.</summary>
    public bool QuestionCardOpen => QuestionPopup.IsOpen;

    /// <summary>The card's popup window, or zero while the popup has no window yet.</summary>
    private IntPtr PopupHandle() =>
        PresentationSource.FromVisual(ConfirmText) is HwndSource source ? source.Handle : IntPtr.Zero;

    private static readonly string? FocusTracePath =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } keyTrace ? keyTrace : null;

    /// <summary>
    /// One line for the focus trace: where the keyboard is (the Win32 focus, the
    /// active and foreground windows) and the card's own state, so a question
    /// that does not get the keyboard says who has it (nightly 249). Written
    /// only with <c>SSH_KEY_TRACE</c> set, and a trace that cannot be written
    /// never breaks the app.
    /// </summary>
    private void TraceFocus(string label, IntPtr popup, string? setFocus = null)
    {
        if (FocusTracePath is null)
        {
            return;
        }

        IntPtr main = new WindowInteropHelper(this).Handle;
        AppendKeyTrace(FocusTracePath, string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} focus {label} {(setFocus is null ? string.Empty : setFocus + " ")}" +
            $"focus=0x{GetFocus():X} input=0x{GetQueueStatus(QsInput):X} " +
            $"active=0x{GetActiveWindow():X} foreground=0x{GetForegroundWindow():X} " +
            $"popup=0x{popup:X} main=0x{main:X} cancel={ConfirmCancelButton.IsKeyboardFocused}"));
    }

    /// <summary>
    /// Closes the card and gives the Win32 focus back to the main window, so
    /// today's <see cref="RestoreAskFocus"/> can put it where it was.
    /// </summary>
    private void CloseQuestionCard()
    {
        if (_shownQuestion is null && !QuestionPopup.IsOpen)
        {
            return;
        }

        _shownQuestion = null;
        _cardKeyboardFor = null;
        _cardWaits = false;
        QuestionPopup.IsOpen = false;
        ConfirmYesButton.IsDefault = false;
        ConfirmCancelButton.IsDefault = false;
        ConfirmCancelButton.Visibility = Visibility.Visible;
        if (!AppWindows.AnotherInFront(this) &&
            PresentationSource.FromVisual(this) is HwndSource source && source.Handle != IntPtr.Zero)
        {
            _ = SetFocus(source.Handle);
        }
    }

    private void ConfirmYes_Click(object sender, RoutedEventArgs e)
    {
        Question? answered = _questions.Current;
        if (answered is null)
        {
            return;
        }

        _cardAnswered = answered;
        _cardAnsweredAt = Environment.TickCount64;
        _questions.Finish();
        IInputElement? before = Keyboard.FocusedElement;
        answered.OnYes?.Invoke();

        RestoreAskFocus(before);
    }

    private void ConfirmMore_Click(object sender, RoutedEventArgs e)
    {
        Question? answered = _questions.Current;
        if (answered is null || sender is not Button { Tag: QuestionChoice choice })
        {
            return;
        }

        if (!choice.Answers)
        {
            choice.Run();
            return;
        }

        _cardAnswered = answered;
        _cardAnsweredAt = Environment.TickCount64;
        _questions.Finish();
        IInputElement? before = Keyboard.FocusedElement;
        choice.Run();

        RestoreAskFocus(before);
    }

    private void ConfirmCancel_Click(object sender, RoutedEventArgs e)
    {
        Question? answered = _questions.Current;
        if (answered is null)
        {
            return;
        }

        _cardAnswered = null; // nothing follows a Cancel
        _questions.Finish();
        IInputElement? before = Keyboard.FocusedElement;
        answered.OnCancel?.Invoke();

        RestoreAskFocus(before);
    }

    /// <summary>
    /// The action keeps a focus it moved inside this window; otherwise the
    /// question's before-focus comes back. Never steals the keyboard from the
    /// next question in line.
    /// </summary>
    private void RestoreAskFocus(IInputElement? before)
    {
        if (_questions.Current is not null && QuestionPopup.IsOpen)
        {
            return;
        }

        IInputElement? after = Keyboard.FocusedElement;
        if (!ReferenceEquals(after, before) &&
            after is DependencyObject node &&
            ReferenceEquals(Window.GetWindow(node), this))
        {
            return;
        }

        // A question moved in from another window remembers that window's focus (M-8);
        // a dialog this window owns (the connection form, Settings) is its own.
        // The window itself is nobody's place to type, nor is a remote desktop's surface, which only holds the keyboard
        // until the desktop is back: then the tab has it. A pill has it only for its menu, where the question was asked.
        if (_focusBeforeAsk is UIElement { IsVisible: true, IsEnabled: true } element and not Window and not RdpView && ReferenceEquals(MainWindowOf(element), this) &&
            AutomationProperties.GetAutomationId(element) != "TabPill" &&
            !InAnotherTab(element)) // the action went to another tab
        {
            _ = element.Focus();
            return;
        }

        _active?.RefreshFocus();
    }

    /// <summary>The element is in a tab that is not the one with the keyboard.</summary>
    internal bool InAnotherTab(DependencyObject element) =>
        Tabs.Any(tab => !ReferenceEquals(tab, _active) && IsInsideElement(element, tab.Element));

    /// <summary>The app window an element belongs to: its own window, or the one owning its dialog.</summary>
    private static MainWindow? MainWindowOf(DependencyObject element)
    {
        Window? window = Window.GetWindow(element);
        while (window is not null and not MainWindow)
        {
            window = window.Owner;
        }

        return window as MainWindow;
    }

    /// <summary>
    /// For the system double-click time after a question appears, the card
    /// ignores mouse presses: a fast second click on the × that opened it
    /// answers nothing and reaches no button. The keyboard is never blocked.
    /// </summary>
    private bool ConfirmGuarded =>
        QuestionPopup.IsOpen &&
        Environment.TickCount64 - _confirmShownAt < GetDoubleClickTime();

    /// <summary>
    /// A press in any of the app's windows, the terminal's included, cancels a
    /// question that goes on a click elsewhere (PLAN.md 7). Not a press on the
    /// card or on its own pill (a drag moves it with the tab), and not within
    /// the double-click time, so the second click on a × keeps it.
    /// </summary>
    private void CancelOnPressElsewhere(ref MSG msg, ref bool handled)
    {
        // WM_LBUTTONDOWN, RBUTTONDOWN, MBUTTONDOWN, XBUTTONDOWN and their non-client forms.
        bool client = msg.message is 0x0201 or 0x0204 or 0x0207 or 0x020B;
        if (!(client || msg.message is 0x00A1 or 0x00A4 or 0x00A7 or 0x00AB) ||
            _questions.Current is not { CancelOnClickAway: true } question || !QuestionPopup.IsOpen || ConfirmGuarded)
        {
            return;
        }

        IntPtr popup = PopupHandle();
        if (popup != IntPtr.Zero && (msg.hwnd == popup || IsChild(popup, msg.hwnd)))
        {
            return;
        }

        // The press's own point (a posted press has one too), in screen pixels.
        long packed = (long)msg.lParam;
        var at = new NativePoint { X = (short)(packed & 0xFFFF), Y = (short)((packed >> 16) & 0xFFFF) };
        if (client)
        {
            _ = ClientToScreen(msg.hwnd, ref at);
        }

        if (question.Tab is IAppTab view && PillOf(view) is { IsVisible: true } pill &&
            PresentationSource.FromVisual(pill) is not null)
        {
            Point inPill = pill.PointFromScreen(new Point(at.X, at.Y));
            if (inPill.X >= 0 && inPill.Y >= 0 && inPill.X < pill.ActualWidth && inPill.Y < pill.ActualHeight)
            {
                return;
            }
        }

        ConfirmCancel_Click(this, new RoutedEventArgs());
    }

    private void CancelOnAppDeactivated(object? sender, EventArgs e)
    {
        if (_questions.Current is { CancelOnClickAway: true } && QuestionPopup.IsOpen)
        {
            ConfirmCancel_Click(this, new RoutedEventArgs());
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    private void QuestionCard_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ConfirmGuarded)
        {
            e.Handled = true;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    /// <summary>winuser.h <c>QS_INPUT</c> (Windows 8 and later): <c>QS_MOUSE | QS_KEY | QS_RAWINPUT | QS_TOUCH | QS_POINTER</c>.</summary>
    private const uint QsInput = 0x1C07;

    [DllImport("user32.dll")]
    private static extern uint GetQueueStatus(uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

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

    /// <summary>
    /// A strip's + (PLAN.md 7): the new tab opens in that strip's group, so the
    /// group takes the keyboard first, then the launcher opens as + always did.
    /// </summary>
    private void NewTabIn(TabGroup<IAppTab> group)
    {
        if (group.Front is { } front && !ReferenceEquals(front, _active))
        {
            SelectTab(front);
        }

        OpenLauncherOrDialog(newTab: true);
    }

    private enum SavedOpenKind
    {
        OpenTab,
        ReconnectTab,
        OwnWindow,
        NewTab,
    }

    private readonly record struct SavedOpenDecision(SavedOpenKind Kind, MainWindow? Window = null, SessionView? Tab = null);

    private sealed class PendingOpens
    {
        public List<(SessionView View, SavedSession Session)> Connects { get; } = [];

        public List<Task> Started { get; } = [];
    }

    private static string SessionNameOf(SessionView tab) =>
        tab.RecordSessionName.Length > 0 ? tab.RecordSessionName : tab.OpeningSession;

    private static bool IsSessionTab(SessionView tab, SavedSession session) =>
        string.Equals(SessionNameOf(tab), session.Name, StringComparison.OrdinalIgnoreCase) &&
        (tab.OpeningSession.Length > 0 || !tab.CanReconnect ||
         tab.RecordRdp == (session.Protocol == SessionProtocol.Rdp));

    private static bool Rule2WouldTake(SessionView tab) =>
        tab.CanReconnect && !tab.AsksRdpLogin && !tab.IsFormShown;

    /// <summary>The session's tabs: a window's own tab first, then this window's front tab, its others, the other windows'.</summary>
    private List<(MainWindow Window, SessionView Tab)> OrderedSessionTabs(SavedSession session) =>
    [
        .. AppWindows.All
            .SelectMany(window => window.Tabs.OfType<SessionView>().Select(tab => (Window: window, Tab: tab)))
            .Where(item => IsSessionTab(item.Tab, session))
            .OrderBy(item => ReferenceEquals(item.Window._ownTab, item.Tab) ? 0 :
                !ReferenceEquals(item.Window, this) ? 3 :
                ReferenceEquals(_active, item.Tab) ? 1 : 2),
    ];

    private SavedOpenDecision DecideSavedOpen(SavedSession session)
    {
        List<(MainWindow Window, SessionView Tab)> tabs = OrderedSessionTabs(session);
        foreach ((MainWindow window, SessionView tab) in tabs)
        {
            if (!Rule2WouldTake(tab) && (session.OwnWindow || tab.AsksRdpLogin))
            {
                return new SavedOpenDecision(SavedOpenKind.OpenTab, window, tab);
            }
        }

        foreach ((MainWindow window, SessionView tab) in tabs)
        {
            if (Rule2WouldTake(tab))
            {
                return new SavedOpenDecision(SavedOpenKind.ReconnectTab, window, tab);
            }
        }

        return new SavedOpenDecision(session.OwnWindow ? SavedOpenKind.OwnWindow : SavedOpenKind.NewTab);
    }

    private static void ShowOpenTab(MainWindow window, SessionView tab)
    {
        bool alreadyActive = ReferenceEquals(window._active, tab);
        window.BringForward();
        if (!alreadyActive)
        {
            window.SelectTab(tab);
        }

        if (tab.IsFormShown)
        {
            window.BringForwardConnectionForm();
        }
        else if (!tab.ActivateRdpLogin() && alreadyActive)
        {
            tab.RefreshFocus();
        }
    }

    private bool CanTakeThisWindowForOwn() =>
        s_toReopen is null && // this window is for the last tabs
        Tabs.Count == 0 &&
        _pendingView is not { IsFormShown: true } &&
        _questions.Current is null &&
        !_closeConfirmed;

    /// <summary>This window becomes a session's: the app's place is kept in window.json, then it goes to the session's, if it has one.</summary>
    private void MoveToOwnPlace(string session)
    {
        if (!OnSessionPlace && AppWindows.All.Count(window => !window.OnSessionPlace) == 1)
        {
            SaveWindowFile(this);
        }

        if (SessionWindows.Find(session) is { } place)
        {
            WindowPlacement.Put(this, WindowPlacement.OnScreens(place));
        }
    }

    /// <summary>
    /// A tab whose form says `open in its own window` goes there, live (PLAN.md 7.2):
    /// alone in its window it stays and the window is its own from now on, else it
    /// moves to a new one at the session's place.
    /// </summary>
    internal void GiveOwnWindow(SessionView tab)
    {
        if (ReferenceEquals(_ownTab, tab) || !Tabs.Contains(tab))
        {
            return;
        }

        MainWindow own = this;
        if (Tabs.Count == 1)
        {
            MoveToOwnPlace(tab.LinkedSessionName);
        }
        else
        {
            own = OpenWindow(WindowPlacement.OnScreens(SessionWindows.Find(tab.LinkedSessionName) ?? NewWindowPlacement()), launcher: false);
            if (!MoveTab(tab, this, own, (own.Layout.Groups[0], DropSide.Into, 0)))
            {
                own._closeConfirmed = true;
                own.Close();
                return;
            }
        }

        own._ownTab = tab;
        own._ownWindow = true;
    }

    private async Task<(SessionView? View, SavedSession? Session)> AddTargetTabAsync(
        CommandTarget target, Action<SessionView>? added = null)
    {
        if (AddTab(focusTarget: target.Error is not null) is not { } view)
        {
            return (null, null);
        }

        if (target.Error is { } error)
        {
            view.ShowStartupError(error);
            return (view, null);
        }

        SavedSession session = target.Session ?? new SavedSession
        {
            Host = target.Target!.Value.Host,
            Port = target.Target!.Value.Port,
            User = target.Target!.Value.User,
            AskUser = target.Target!.Value.User.Length == 0, // only a link can come without one
            Auth = SavedSessionAuth.Key,
            Terminal = TerminalTypes.Default,
        };
        if (target.Session is not null)
        {
            view.OpeningSession = session.Name;
        }

        added?.Invoke(view);
        try
        {
            await view.PrepareAsync(session.Protocol);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
        {
            view.ShowStartupError($"terminal could not start: {ex.Message}");
            return (view, null);
        }

        return (view, session);
    }

    /// <summary>
    /// Opens a saved session where PLAN.md 4.2 and 7.2 say: its open tab, its
    /// disconnected tab, its own window, or a new tab. With <paramref name="pending"/>
    /// (several targets) the terminal is prepared and the connect left to the
    /// caller; without it (the drawer) the tab connects at once, and a new one
    /// takes the place of an ended tab in front.
    /// </summary>
    private async Task OpenSavedWhereItBelongsAsync(SavedSession session, PendingOpens? pending)
    {
        SavedOpenDecision decision = DecideSavedOpen(session);
        if (decision.Kind == SavedOpenKind.OpenTab)
        {
            ShowOpenTab(decision.Window!, decision.Tab!);
            return;
        }

        if (decision.Kind == SavedOpenKind.ReconnectTab)
        {
            MainWindow window = decision.Window!;
            SessionView tab = decision.Tab!;
            window.BringForward();
            window.SelectTab(tab);
            Task again = tab.OpenAgainAsync(session);
            if (pending is null)
            {
                await again;
            }
            else
            {
                pending.Started.Add(again);
            }

            return;
        }

        if (decision.Kind == SavedOpenKind.OwnWindow)
        {
            MainWindow target;
            if (CanTakeThisWindowForOwn())
            {
                MoveToOwnPlace(session.Name);
                target = this;
            }
            else
            {
                WindowPlacement raw = SessionWindows.Find(session.Name) ?? NewWindowPlacement();
                target = OpenWindow(WindowPlacement.OnScreens(raw), launcher: false);
                target.BringForward();
            }

            if (pending is null)
            {
                if (target.AddTab() is { } own)
                {
                    target._ownTab = own;
                    target._ownWindow = true;
                    await own.OpenSavedSessionAsync(session);
                }

                return;
            }

            (SessionView? view, SavedSession? prepared) = await target.AddTargetTabAsync(
                new CommandTarget(session, null, null),
                added =>
                {
                    target._ownTab = added;
                    target._ownWindow = true;
                });
            if (view is not null && prepared is not null)
            {
                pending.Connects.Add((view, prepared));
            }

            return;
        }

        if (pending is not null)
        {
            (SessionView? view, SavedSession? prepared) = await AddTargetTabAsync(new CommandTarget(session, null, null));
            if (view is not null && prepared is not null)
            {
                pending.Connects.Add((view, prepared));
            }

            return;
        }

        SessionView? ended = _active is SessionView { IsEnded: true } active ? active : null;
        if (AddTab() is not { } added)
        {
            return;
        }

        if (ended is not null)
        {
            PlaceAfter(added, ended);
            RemoveTab(ended);
        }

        SelectTab(added);
        await added.OpenSavedSessionAsync(session);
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
    public void NoticeRdpClipboard(string host, SessionView tab)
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
            WindowPlacement.Change(current =>
                (current ?? (OnSessionPlace ? WindowPlacement.Centered(SystemParameters.WorkArea) : NormalPlacement)) with { RdpClipboardNoticed = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The notice is not worth failing the connect for.
        }

        AskNotice(
            $"clipboard shared with {host} · the remote desktop can read what you copy",
            "OK",
            () => { },
            near: tab);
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

    /// <summary>
    /// Logoff could not ask: the next start names the edits it left, once,
    /// with the copy folder (PLAN.md 7.1/T67-7).
    /// </summary>
    private void ShowUnsentEditsNotice()
    {
        IReadOnlyList<UnsentEdit> edits = UnsentEditStore.ReadToTell();
        if (edits.Count == 0)
        {
            return;
        }

        // Told only once it is on screen: another notice may stand before it, and the app may end first.
        AskNotice(
            UnsentEditStore.NoticeText(edits),
            "Open Folder",
            () => ExplorerOpener.SelectFile(UnsentEditStore.FileToShow(edits)),
            onShown: () => UnsentEditStore.Told(edits));
    }

    /// <summary>
    /// What the saved passwords still have to follow: a session that was deleted while its Undo was offered, and, once,
    /// the jump hosts in the remote desktops' names (PLAN.md 3.13, 4.1). Not while sessions.json cannot be read.
    /// </summary>
    private static void FollowSessionsAtStart(WindowPlacement? placement)
    {
        bool named = placement is { JumpHostsNamed: true };
        string forget = placement?.ForgetAtStart ?? string.Empty;
        if ((named && forget.Length == 0) || new SavedSessionStore().Load() is not { Error: null } stored)
        {
            return;
        }

        SavedSession? deleted = forget.Length > 0 ? SavedSessionStore.FromJson(forget) : null;
        if (deleted is not null && stored.Sessions.Any(session => string.Equals(session.Name, deleted.Name, StringComparison.OrdinalIgnoreCase)))
        {
            deleted = null;
        }

        try
        {
            // With the deleted one, or its password could be taken for another's.
            List<SavedSession> before = deleted is null ? [.. stored.Sessions] : [.. stored.Sessions, deleted];
            if (!named)
            {
                SavedPasswords.NameJumpHosts(before);
            }

            if (deleted is not null)
            {
                SavedPasswords.FollowJumpHosts(before, stored.Sessions);
                SavedPasswords.ForgetLeft(deleted, before, stored.Sessions);
                SavedPasswords.ForgetUnusedProxy(deleted, stored.Sessions);
            }

            if (placement is not null)
            {
                WindowPlacement.Change(current => (current ?? placement) with { ForgetAtStart = null, JumpHostsNamed = true });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // The next start tries again.
        }
    }

    private void ShowCrashNotice()
    {
        // Read before any return: closing writes it back.
        WindowPlacement? placement = WindowPlacement.Load();
        _rdpClipboardNoticed = placement?.RdpClipboardNoticed ?? false;
        FollowSessionsAtStart(placement);

        string? report = CrashReport.Newest();
        string name = Path.GetFileName(report) ?? string.Empty;
        if (placement?.CrashTold(name) == true)
        {
            report = null;
        }

        // With reopenTabs, or after an update that did not take, the tabs come back by themselves; not when the run that
        // did so ended without closing too: one of them may be why.
        bool comeBack = _reopenAfterCrash is not null || (AppSettings.Current.ReopenTabs && RunMark.Ended < 2);
        if (report is null && (RunMark.Ended == 0 || comeBack))
        {
            RunMark.Told();
            return;
        }

        if (comeBack && (_reopenAfterCrash ?? LastTabs.ReadAll()) is { Windows.Count: > 0 } left)
        {
            s_toReopen = left; // they come after the answer, and stay in the record until then
        }

        LastWindowsFile recorded = comeBack ? LastWindowsFile.Empty : LastTabs.ReadAll();
        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        List<LastWindow> kept = [];
        int total = 0;
        int active = 0;
        for (int index = 0; index < recorded.Windows.Count; index++)
        {
            LastWindow window = recorded.Windows[index];
            // While the saved sessions cannot be read, nobody knows which of them are gone: Reopen waits for them.
            LastTab[] openable = [.. window.Tabs.Tabs.Where(tab =>
                IsOpenable(tab, loaded.Sessions, includeLocal: true) || (loaded.Error is not null && tab.Session.Length > 0))];
            if (openable.Length == 0)
            {
                continue;
            }

            if (index == recorded.Active)
            {
                active = kept.Count;
            }

            total += openable.Length;
            // Only the tabs that can open are kept, so the layout's indexes
            // would point past them: a crashed window's tabs come back as one strip.
            kept.Add(new LastWindow(new LastTabsFile(openable, null, null), window.Placement));
        }

        if (!kept.Exists(window => window.Tabs.Tabs.Any(tab => tab.Session.Length > 0 || tab.Target.Length > 0)))
        {
            // Local tabs alone are not reopened (AnyOpenable).
            if (report is null)
            {
                RunMark.Told();
                return;
            }

            AskNotice(
                $"the last session ended with an error · report in {report}",
                "Open Folder",
                () => ExplorerOpener.SelectFile(report),
                onShown: Noticed);
            return;
        }

        s_toReopen = recorded;
        _askedToReopen = true;
        Ask(new Question
        {
            Text = report is null ? CrashNotice.WithoutReport(RunMark.Ended, total) : CrashNotice.Text(report, total),
            Action = CrashNotice.ReopenLabel(total),
            ShowCancel = false,
            Source = QuestionSource.App,
            More = report is null ? [] : [new QuestionChoice("Open Folder", () => ExplorerOpener.SelectFile(report), Answers: false)],
            OnYes = () =>
            {
                _reopenAfterCrash = new LastWindowsFile(kept, active);
                if (SavedSessionStore.Shared.Read().Error is null)
                {
                    Noticed();
                }
                else
                {
                    s_crashTold = Noticed;
                }
            },
            OnCancel = () =>
            {
                s_toReopen = null;
                Noticed();
            },
        });

        void Noticed()
        {
            RunMark.Told();
            if (report is null)
            {
                return;
            }

            _crashNoticed = name;
            try
            {
                WindowPlacement.Change(current => (current ?? placement ?? NormalPlacement).WithCrashTold(name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A notice is not worth failing the start for.
            }
        }
    }

    /// <summary>
    /// The first start with no sessions file offers what one of the three
    /// sources can import, once (PLAN.md 4.3). Scanned off the window's thread;
    /// a source that throws counts as nothing.
    /// </summary>
    private void ShowImportOffer()
    {
        WindowPlacement? placement = WindowPlacement.Load();
        if (placement?.ImportOffered == true || SavedSessionStore.Shared.Read() is { FileExists: true } or { Error: not null })
        {
            return;
        }

        _ = Task.Run(SessionImport.FirstOffer).ContinueWith(
            task =>
            {
                ImportOffer? offer = task.Result;
                if (offer is null)
                {
                    return;
                }

                _ = Dispatcher.BeginInvoke(
                    new Action(() =>
                    {
                        if (File.Exists(new SavedSessionStore().FilePath) || _importSheet is not null)
                        {
                            return;
                        }

                        try
                        {
                            WindowPlacement.Change(current => (current ?? placement ?? NormalPlacement) with { ImportOffered = true });
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // A notice is not worth failing the start for.
                        }

                        string sessions = offer.Count == 1 ? "session" : "sessions";
                        string them = offer.Count == 1 ? "it" : "them";
                        AskNotice(
                            $"{offer.Count} {sessions} found in {SessionImport.SourceName(offer.Source)} · import {them}?",
                            "Import…",
                            () => OpenImport(offer.Source),
                            overModal: true);
                    }),
                    System.Windows.Threading.DispatcherPriority.Background);
            },
            TaskScheduler.Default);
    }

    /// <summary>
    /// settings.json was not read whole (PLAN.md 5): one notice at every start
    /// until a save from Settings rewrites the file.
    /// </summary>
    private void ShowSettingsNotice()
    {
        if (AppSettings.LoadNotice is not { } notice)
        {
            return;
        }

        AskNotice(
            notice,
            "Open Folder",
            () => ExplorerOpener.SelectFile(File.Exists(AppSettings.BadFilePath) ? AppSettings.BadFilePath : AppSettings.FilePath));
    }

    /// <summary>
    /// The start has no recorded or startup tabs to open: the drawer, the form or a named session comes after the
    /// notices, which have the keyboard. What the user or a second start opens meanwhile is recorded: a notice may
    /// stand for hours. Not after Reopen or an update, whose tabs come next.
    /// </summary>
    private Task WaitForNoticesAsync()
    {
        // After an update there is always a record, and it may be empty.
        if (_reopenAfterCrash is { } tabs && AnyOpenable(tabs, SavedSessionStore.Shared.Read().Sessions))
        {
            return Task.CompletedTask;
        }

        s_tabsRecordable = true;
        if (_questions.Current is not null)
        {
            _startupBegun.TrySetResult();
        }

        return WaitForAsync(() => _questions.Current is not null);
    }

    private Task WaitForAsync(Func<bool> asks)
    {
        if (!asks())
        {
            return Task.CompletedTask;
        }

        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler()
        {
            if (!asks())
            {
                _questions.Changed -= Handler;
                answered.TrySetResult();
            }
        }

        _questions.Changed += Handler;
        return answered.Task;
    }



    private void EnsureImport()
    {
        if (_importSheet is not null)
        {
            return;
        }

        var content = new ImportSheet();
        var sheet = new Overlay(this, ContentArea, content, OverlayKind.Sheet) { Shortcuts = HandleFormKey };
        sheet.CancelRequested += content.Cancel;
        sheet.Closed += OnOverlayClosed;
        sheet.Closed += ShowCurrentQuestion;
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
        var sheet = new Overlay(this, ContentArea, content, OverlayKind.Sheet) { Shortcuts = HandleFormKey };
        sheet.CancelRequested += content.Cancel;
        sheet.Closed += OnOverlayClosed;
        sheet.Closed += ShowCurrentQuestion;
        sheet.Closed += () => RememberCloseReason(sheet);
        content.Done += () => FinishSheet(sheet, content.Result);
        _exportContent = content;
        _exportSheet = sheet;
    }

    /// <summary>
    /// The drawer's ⚙: Settings in the same modal window as the connection form
    /// (spec 6 and 10), the main window taking no input while it shows.
    /// </summary>
    private void OpenSettings(int? page = null)
    {
        LeaveFullScreen();
        if (_settingsDialog is { } already)
        {
            if (page is int shown)
            {
                _settingsContent?.ShowPageAt(shown);
            }

            already.Activate();
            return;
        }

        if (!CanOpenDialog())
        {
            // The connection form is up: Settings over it would stack two
            // modals on one owner (vetting J-2); bring the form forward instead.
            BringForwardConnectionForm();
            return;
        }

        CloseDrawer();

        // Only the first open builds the window and page (about 400 ms of window
        // creation and layout, 2026-12-10); later opens show the hidden pair.
        // Settings is one dialog for the whole app (PLAN.md 7.2): opening it from
        // another window moves it there.
        ModalDialog dialog;
        SettingsPage content;
        bool movedWhileShown = false;
        if (_settingsCache is { } cached && _settingsCachePage is { } cachedPage)
        {
            dialog = cached;
            content = cachedPage;
            if (!ReferenceEquals(dialog.Owner, this))
            {
                bool wasShown = dialog.IsVisible;
                if (dialog.Owner is MainWindow previous)
                {
                    previous._settingsDialog = null;
                    previous._settingsContent = null;
                }

                dialog.MoveTo(this);
                movedWhileShown = wasShown;
            }
        }
        else
        {
            content = new SettingsPage();
            content.Saved += (before, after) => SettingsChanged(before, after);
            dialog = new ModalDialog(this, content, "settings", "SettingsDialog");
            content.Host = dialog;
            dialog.Activated += (_, _) => content.ShowLinks(); // back from Windows' page, perhaps
            dialog.Width = FormMetrics.Width + SettingsPage.CategoriesWidth + SettingsPage.CategoriesGap;
            content.CloseRequested += dialog.RequestCancel;
            dialog.Cancelled += () => (dialog.Owner as MainWindow)?.CloseSettings(dialog);
            content.LinksNotChosen += () => (dialog.Owner as MainWindow)?.AskToChooseLinks();
            _settingsCache = dialog;
            _settingsCachePage = content;
        }

        _settingsDialog = dialog;
        _settingsContent = content;
        if (movedWhileShown)
        {
            // The page keeps its edits; MoveTo brought the shown dialog over.
            if (page is int shown)
            {
                content.ShowPageAt(shown);
            }

            dialog.Activate();
            return;
        }

        dialog.ShowOver();
        content.Open(page);
    }

    /// <summary>Settings were saved: every window's keys, tabs and strips take the change (PLAN.md 7.2).</summary>
    internal static void SettingsChanged(AppSettings before, AppSettings after)
    {
        if (!string.Equals(before.InterfaceFont, after.InterfaceFont, StringComparison.Ordinal))
        {
            after.ApplyInterfaceFont();
        }

        if (!string.Equals(before.TabFont, after.TabFont, StringComparison.Ordinal) ||
            before.TabFontWidth != after.TabFontWidth)
        {
            after.ApplyTabFont();
        }

        if (before.WindowColours != after.WindowColours || before.Theme != after.Theme)
        {
            after.ApplyTheme();
        }

        if (before.UpdatesEvery() != after.UpdatesEvery())
        {
            ScheduleUpdateCheck();
        }

        foreach (MainWindow window in AppWindows.All)
        {
            window.ShowKeys();
            foreach (IAppTab tab in window.Tabs)
            {
                tab.SettingsChanged(before, after);
            }

            window.RequestStripLayout();
        }
    }

    /// <summary>Closes Settings without saving; the keyboard goes back to the active terminal.</summary>
    private void CloseSettings(ModalDialog dialog)
    {
        if (!ReferenceEquals(_settingsDialog, dialog))
        {
            return;
        }

        _settingsDialog = null;
        _settingsContent?.ForgetPassphrase(); // the page is kept: its passphrase is not (review F056)
        _settingsContent = null;
        DropLinksQuestionIfUntrue(); // before the card can come back
        dialog.HideForm();
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>The last card of <see cref="AskToChooseLinks"/>, in whichever window it is.</summary>
    private static Question? s_chooseLinksQuestion;

    /// <summary>Settings is closed, and the line and button in it are out of sight: the card says that Windows does not open <c>ssh://</c> links here yet (PLAN.md 3.17).</summary>
    private void AskToChooseLinks()
    {
        s_chooseLinksQuestion = new Question
        {
            Text = "Windows does not open ssh:// links with GlitchPipe yet",
            Action = "Choose in Windows…",
            ButtonsBelow = true,
            OnYes = ChooseLinksInWindows,
        };
        _ = Ask(s_chooseLinksQuestion);
    }

    /// <summary>Takes that card away once Windows opens the links here, or this exe is no longer offered for them.</summary>
    private static void DropLinksQuestionIfUntrue()
    {
        if (s_chooseLinksQuestion is not { } asked || (LinkRegistration.IsThisExe(LinkRegistration.Exe()) && !LinkRegistration.IsChosen()))
        {
            return;
        }

        s_chooseLinksQuestion = null;
        foreach (MainWindow window in AppWindows.All)
        {
            window.RemoveQuestion(asked, keepsKeyboard: true);
        }
    }

    private async void ChooseLinksInWindows()
    {
        if (!await LinkRegistration.OpenWindowsPageAsync().ConfigureAwait(true))
        {
            AskNotice(LinkRegistration.NoWindowsPage, "OK", () => { });
        }
    }

    private void AboutMenu_Click(object sender, RoutedEventArgs e) => OpenAbout();

    private void SettingsMenu_Click(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>
    /// The tab menu's About: the box in the same window as Settings, but it
    /// leaves the main window taking input (PLAN.md 7, the tab menu).
    /// </summary>
    private void OpenAbout()
    {
        if (_aboutDialog is { } already)
        {
            already.Activate();
            return;
        }

        var content = new AboutPage();
        var dialog = new ModalDialog(this, content, "about", "AboutDialog", blocksOwner: false);
        dialog.Width = 440;
        content.CloseRequested += dialog.RequestCancel;
        content.UpdateRequested += () =>
        {
            if (_updateReady is null && _updateResult is UpdateResult.NotOffered { Kind: NotOfferedKind.Available, Tag: { } tag })
            {
                _ = RunUpdateCheckAsync(tag);
                return;
            }

            CloseAbout(dialog);
            OpenUpdateCard();
        };
        content.LicencesRequested += () => ShowLicences(dialog, content);
        dialog.Cancelled += () => CloseAbout(dialog);
        _aboutDialog = dialog;
        _aboutContent = content;
        SetAboutVersionNote(_updateResult, _updateChecking);
        dialog.ShowOver();
        _ = RunUpdateCheckAsync();
    }

    /// <summary>The notices of the parts others made, in About's window; wider, as their lines are 78 characters.</summary>
    private static void ShowLicences(ModalDialog dialog, AboutPage about)
    {
        double width = dialog.Width;
        var page = new NoticesPage();
        void Back()
        {
            dialog.PageBackRequested -= Back;
            dialog.ShowForm();
            dialog.SetWidth(width);
            _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.Background, about.FocusLicences); // after WPF has moved it off the page that went
        }

        page.BackRequested += Back;
        dialog.PageBackRequested += Back;
        dialog.SetWidth(680); // first: the long text is then laid out once
        dialog.ShowPage(page, "licences");
    }

    /// <summary>Closes About; the keyboard goes back to the active tab.</summary>
    private void CloseAbout(ModalDialog dialog)
    {
        if (!ReferenceEquals(_aboutDialog, dialog))
        {
            return;
        }

        _aboutDialog = null;
        _aboutContent = null;
        dialog.CloseForm();
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    // ----------------------------------------------------------------- update

    /// <summary>30 s after the window shows, when the start checks, then at the chosen interval while it runs (PLAN.md Updates).</summary>
    private static void StartUpdateTimer()
    {
        // A test's copy asks no server unasked: an answer from Forgejo would download an exe and show the pill in the middle of a test.
        if (_updateTimer is not null ||
            (UpdateCheck.ServerSwitch() is null && Environment.GetEnvironmentVariable(SingleInstance.NameVariable) is { Length: > 0 }))
        {
            return;
        }

        int delayMs = 30_000;
        if (UpdateCheck.ServerSwitch() is not null &&
            int.TryParse(
                Environment.GetEnvironmentVariable("SSH_UPDATE_DELAY_MS"),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int parsed) &&
            parsed >= 0)
        {
            delayMs = parsed;
        }

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        _updateTimer.Tick += async (_, _) =>
        {
            bool check = _updateCountedFrom != 0 || AppSettings.Current.CheckForUpdates;
            _updateCountedFrom = Environment.TickCount64;
            ScheduleUpdateCheck();
            if (check)
            {
                await RunUpdateCheckAsync();
                ScheduleUpdateCheck();
            }
        };
        _updateTimer.Start();
    }

    /// <summary>Sets the timer for the next check while the app runs: after each one, and when the interval was changed.</summary>
    private static void ScheduleUpdateCheck()
    {
        if (_updateTimer is null || _updateCountedFrom == 0)
        {
            return; // the start's comes first
        }

        _updateTimer.Stop();
        TimeSpan? every = AppSettings.Current.UpdatesEvery() switch
        {
            CheckEvery.Hour => TimeSpan.FromHours(1),
            CheckEvery.HalfDay => TimeSpan.FromHours(12),
            CheckEvery.Week => TimeSpan.FromDays(7),
            CheckEvery.Never => null,
            _ => TimeSpan.FromDays(1),
        };
        if (every is { } interval)
        {
            if (_updateResult is UpdateResult.Failed or UpdateResult.NotOffered { Kind: NotOfferedKind.NotSigned } &&
                interval > TimeSpan.FromHours(1))
            {
                interval = TimeSpan.FromHours(1); // the network may not have been up yet; a release is signed soon after it is out
            }

            double left = interval.TotalMilliseconds - (Environment.TickCount64 - _updateCountedFrom);
            _updateTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, left));
            _updateTimer.Start();
        }
    }

    /// <summary>A check, with its download when a setting allows one or the user clicked for <paramref name="clicked"/>.</summary>
    private static async Task RunUpdateCheckAsync(string? clicked = null)
    {
        if (_updateChecking)
        {
            return;
        }

        _updateChecking = true;
        _updateDownloading = clicked;
        SetAboutVersionNote(_updateResult, checking: true);
        try
        {
            AppSettings settings = AppSettings.Current;
            bool download = clicked is not null || settings.CheckForUpdates || settings.UpdatesEvery() != CheckEvery.Never;
            UpdateResult result = await UpdateCheck.RunAsync(download);
            ApplyUpdateResult(result is UpdateResult.Failed failed ? failed with { Download = clicked is not null } : result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            ApplyUpdateResult(new UpdateResult.Failed(ex.Message, clicked is not null));
        }
        finally
        {
            _updateChecking = false;
            _updateDownloading = null;
        }
    }

    private static void ApplyUpdateResult(UpdateResult result)
    {
        // Only an answer that this version is the latest withdraws the
        // downloaded, verified update; a check that fails or finds a release
        // without a good signature does not (review F084).
        if (result is UpdateResult.Failed or UpdateResult.NotOffered { Kind: not NotOfferedKind.UpToDate } &&
            _updateReady is { } keptReady)
        {
            SetAboutVersionNote(keptReady, checking: false);
            return;
        }

        _updateResult = result;
        switch (result)
        {
            case UpdateResult.Ready ready:
                _updateReady = ready;
                foreach (MainWindow window in AppWindows.All)
                {
                    window.ShowUpdatePill();
                }

                break;
            case UpdateResult.NotOffered:
            case UpdateResult.Failed:
                _updateReady = null;
                foreach (MainWindow window in AppWindows.All)
                {
                    window._updateCard?.Close(); // its Restart Now has nothing left to start
                    window.ShowUpdatePill();
                }

                break;
        }

        SetAboutVersionNote(result, checking: false);
    }

    /// <summary>Shows or hides this window's update pill from the app-wide update state (PLAN.md Updates).</summary>
    private void ShowUpdatePill()
    {
        if (_updateReady is { } ready && (_updating || !_updateDismissed))
        {
            UpdatePill.Content = _updating ? $"starting {ready.Tag}" : $"update {ready.Tag}";
            AutomationProperties.SetName(UpdatePill, $"GlitchPipe {ready.Tag} {(_updating ? "is starting" : "is ready")}: open the update card");
            UpdatePill.Visibility = Visibility.Visible;
        }
        else
        {
            UpdatePill.Visibility = Visibility.Collapsed;
        }

        RequestStripLayout();
    }

    /// <summary>
    /// A dev build never updates itself, so where the update pill would be it
    /// says how long ago it was built; one app-wide timer ticks only when that
    /// text changes (PLAN.md Updates).
    /// </summary>
    private void ShowBuildAge()
    {
        string version = AppVersion.Current();
        if (AppVersion.BuiltUtc() is not { } built ||
            !version.StartsWith("dev", StringComparison.Ordinal) ||
            Environment.GetEnvironmentVariable("SSH_UPDATE_VERSION") is { Length: > 0 })
        {
            return;
        }

        BuildAge.ToolTip = $"{version} · built {AppVersion.BuildTime()} · a dev build does not update itself";
        BuildAge.Visibility = Visibility.Visible;
        SetBuildAge(DateTimeOffset.UtcNow - built);
        if (_buildAgeTimer is null)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = AppVersion.UntilAgeChanges(DateTimeOffset.UtcNow - built),
            };
            timer.Tick += (_, _) =>
            {
                TimeSpan age = DateTimeOffset.UtcNow - built;
                foreach (MainWindow window in AppWindows.All)
                {
                    window.SetBuildAge(age);
                }

                timer.Interval = AppVersion.UntilAgeChanges(age);
            };
            _buildAgeTimer = timer;
            timer.Start();
        }
    }

    /// <summary>
    /// A right-click on the logo opens Windows' window menu under it, where an
    /// app's icon has always kept it: the title bar's own right-click opens
    /// the tab menu, and Alt+Space may belong to another program (PowerToys).
    /// </summary>
    private void DrawerButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Point device = DrawerButton.PointToScreen(new Point(0, DrawerButton.ActualHeight));
        Point screen = PresentationSource.FromVisual(this)?.CompositionTarget is { } target
            ? target.TransformFromDevice.Transform(device)
            : device;
        SystemCommands.ShowSystemMenu(this, screen);
    }

    // The badge takes the title bar's clicks so its tooltip can show; it hands
    // them back as the title bar would: drag, double-click and the tab menu.
    private void BuildAge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else
        {
            DragMove();
        }
    }

    private void BuildAge_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        // The title bar's right-click (WindowProc): the tab menu at the click,
        // in screen pixels as the title bar's message gives them.
        OpenTabMenuAt(PointToScreen(e.GetPosition(this)));
    }

    private void SetBuildAge(TimeSpan age)
    {
        string text = AppVersion.Age(age);
        if (BuildAge.Visibility != Visibility.Visible || Equals(BuildAge.Content, text))
        {
            return;
        }

        BuildAge.Content = text;
        AutomationProperties.SetName(BuildAge, text);
        RequestStripLayout();
    }

    private static void SetAboutVersionNote(UpdateResult? result, bool checking)
    {
        (string text, VersionNoteKind kind, string? detail) = UpdateCheck.VersionNote(result, checking, _updateDownloading);
        foreach (MainWindow window in AppWindows.All)
        {
            window._aboutContent?.SetVersionNote(text, kind, detail);
        }
    }

    private void UpdatePill_Click(object sender, RoutedEventArgs e) => OpenUpdateCard();

    private void OpenUpdateCard() => OpenUpdateCard(focus: true);

    /// <summary>With no click behind it the card opens without the keyboard, which may be in a terminal: an Enter meant for that would press Restart Now.</summary>
    private void OpenUpdateCard(bool focus)
    {
        if (_updateReady is not { } ready)
        {
            return;
        }

        FillUpdateCard(ready);
        _updateCard?.Open();
        if (!focus)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (UpdateRestartButton.IsVisible)
            {
                UpdateRestartButton.Focus();
            }
            else
            {
                UpdateNewsButton.Focus();
            }
        });
    }

    /// <summary>What the card says, and whether it has Restart Now; while an update starts, in every window that it does.</summary>
    private void FillUpdateCard(UpdateResult.Ready ready)
    {
        UpdateCardTitle.Text = $"GlitchPipe {ready.Tag} is ready";
        UpdateRestartButton.IsEnabled = !_updating;
        UpdateCardBad.Text = _updateFailed ?? string.Empty;
        UpdateCardBad.Visibility = _updateFailed is null ? Visibility.Collapsed : Visibility.Visible;
        if (_updating)
        {
            UpdateCardDetail.Text = $"starting {ready.Tag} · this copy closes once that one runs";
            return;
        }

        string currentExe = Environment.ProcessPath ?? string.Empty;
        string current = UpdateCheck.VersionSwitch() ?? AppVersion.Current();
        if (CanWriteBeside(currentExe))
        {
            UpdateCardDetail.Text =
                $"downloaded and signature checked · you have {current} · your tabs reconnect after the restart";
            UpdateRestartButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateCardDetail.Text = $"can't replace {currentExe}: no write access · download it from the releases page";
            UpdateRestartButton.Visibility = Visibility.Collapsed;
        }
    }

    private static bool CanWriteBeside(string exePath)
    {
        string? folder = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(folder))
        {
            return false;
        }

        string probe = Path.Combine(folder, $".update-write-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe))
            {
            }

            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private async void UpdateRestart_Click(object sender, RoutedEventArgs e)
    {
        if (_updateReady is not { } ready)
        {
            return;
        }

        if (Environment.ProcessPath is not { } currentExe)
        {
            _updateFailed = "the running exe's path is unknown";
            FillUpdateCard(ready);
            return;
        }

        _updateFailed = null;
        SetUpdating(true, ready);
        try
        {
            RecordTabs();
            LastTabs.Flush();
            IReadOnlyList<string> keys = UpdateCheck.PublicKeys();
            await Task.Run(() => UpdateSwap.Apply(ready.Tag, currentExe, ready.ExePath, ready.Signature, keys)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            _updateFailed = ex.Message;
            SetUpdating(false, ready);
            OpenUpdateCard(focus: _updateCard?.HasKeyboard == true);
            Live.Announce(UpdateCardBad);
            return;
        }
        finally
        {
            _updating = false;
        }

        // Restart Now asks nothing: an edit not yet on the server is listed for
        // the next start, as logoff lists it (review F024).
        foreach (MainWindow window in AppWindows.All)
        {
            window.SaveUnsentEdits();
        }

        QuitAll(false);
    }

    private static void SetUpdating(bool updating, UpdateResult.Ready ready)
    {
        _updating = updating;
        foreach (MainWindow window in AppWindows.All)
        {
            window.FillUpdateCard(ready);
            window.ShowUpdatePill();
        }
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        _updateDismissed = true;
        foreach (MainWindow window in AppWindows.All)
        {
            window._updateCard?.Close();
            window.ShowUpdatePill();
        }
    }

    private async void UpdateNews_Click(object sender, RoutedEventArgs e)
    {
        if (_updateReady?.PageUrl is { Length: > 0 } page && !await LinkOpener.OpenAsync(page))
        {
            UpdateCardBad.Text = "cannot open the link";
            UpdateCardBad.Visibility = Visibility.Visible;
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
            var card = new Overlay(this, ContentArea, content, OverlayKind.Card) { Shortcuts = HandleFormKey };
            card.Closed += OnOverlayClosed;
            card.Closed += ShowCurrentQuestion;
            card.Closed += () => RememberCloseReason(card);
            card.Closed += () =>
            {
                content.Detach();
                if (ReferenceEquals(_forwardsCard, card))
                {
                    _forwardsCard = null;
                }
            };
            content.CloseRequested += () => card.Close();
            _forwardsCard = card;
            card.Open();
            content.Open();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    private void OpenImport() => OpenImport(null);

    private void OpenImport(ImportSource? source)
    {
        _openingOverlay = true;
        try
        {
            CloseDrawer();
            EnsureImport();
            _importContent!.Start(source ?? ImportSource.SshConfig);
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
    private void FinishSheet(Overlay sheet, SheetResult? result)
    {
        // The drawer (or the result's message) takes the keyboard from here:
        // the tab's terminal must not grab it in between, or the drawer would
        // be open but unresponsive.
        _openingOverlay = true;
        try
        {
            sheet.Close();
        }
        finally
        {
            _openingOverlay = false;
        }

        if (result is null)
        {
            ReopenDrawer();
            return;
        }

        var openFolder = new MessageButton("_Open Folder", "MessageOpenFolder");
        var ok = new MessageButton("OK", "MessageOk", IsDefault: true, IsCancel: true);
        ShowMessage(result.Title, MessageIcon.Info, result.Heading, result.Text, result.File is null ? [ok] : [openFolder, ok], choice =>
        {
            if (ReferenceEquals(choice, openFolder) && result.File is { } file)
            {
                ExplorerOpener.SelectFile(file);
            }

            ReopenDrawer();
        });
    }

    /// <summary>
    /// The one modal dialog with a message page (DESIGNGUIDE.md 4); every
    /// button closes it, and Escape and × count as the cancel button (null
    /// when there is none).
    /// </summary>
    internal void ShowMessage(string title, MessageIcon icon, string heading, string text, IReadOnlyList<MessageButton> buttons, Action<MessageButton?> closed)
    {
        ArgumentNullException.ThrowIfNull(buttons);
        ArgumentNullException.ThrowIfNull(closed);
        var page = new MessagePage("Message", icon, heading, text, buttons);
        var dialog = new ModalDialog(this, page, title, "MessageDialog") { Width = 480 };
        bool answered = false;
        void Answer(MessageButton? choice)
        {
            if (answered)
            {
                return;
            }

            answered = true;
            dialog.CloseForm();
            closed(choice);
        }

        page.Chosen += Answer;
        dialog.Cancelled += () => Answer(buttons.FirstOrDefault(button => button.IsCancel));
        dialog.ShowOver();
    }

    private void ReopenDrawer(bool reload = true, bool newTab = false)
    {
        _openingOverlay = true;
        try
        {
            if (reload)
            {
                _drawerContent.Reload();
            }

            LeaveFullScreen();
            OpenDrawer(newTab);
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

    /// <summary>The tab menu, as the menu button opens it (the active tab, Settings and About), at a screen point in pixels.</summary>
    private void OpenTabMenuAt(Point screen)
    {
        if (FindResource("TabMenu") is not ContextMenu menu)
        {
            return;
        }

        // Placed relative to the menu button, so the menu is the button's own
        // (Settings and About), at the clicked point.
        Point offset = TabMenuButton.PointFromScreen(screen);
        menu.PlacementTarget = TabMenuButton;
        menu.Placement = PlacementMode.Relative;
        menu.HorizontalOffset = offset.X;
        menu.VerticalOffset = offset.Y;
        _ = TabMenuButton.Focus(); // as a press on it does: see TabPill_ContextMenuOpening
        menu.IsOpen = true;
    }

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
        if (sender is ContextMenu menu)
        {
            FillTabMenu(menu);
        }
    }

    /// <summary>
    /// What the tab menu shows for its tab, and each greyed item's reason in its tooltip. The list
    /// of all commands (PLAN.md 7) reads the filled menu without opening it.
    /// </summary>
    private void FillTabMenu(ContextMenu menu)
    {
        TabInfo? info = menu.PlacementTarget is FrameworkElement { DataContext: TabInfo fromPill }
            ? fromPill
            : _active is { } active && _infos.TryGetValue(active, out TabInfo? current) ? current : null;
        menu.DataContext = info;
        KeyMap keys = AppSettings.Current.KeyMap;
        SetTabItemKey(menu, "TabMenuCopy", keys.Text(KeyCommand.Copy));
        SetTabItemKey(menu, "TabMenuPaste", keys.Text(KeyCommand.Paste));
        SetTabItemKey(menu, "TabMenuFind", keys.Text(KeyCommand.Find));
        SetTabItemKey(menu, "TabMenuDuplicate", keys.Text(KeyCommand.DuplicateTab));
        SetTabItemKey(menu, "TabMenuClose", keys.Text(KeyCommand.CloseTab));
        SetTabItemKey(menu, "TabMenuSelectAll", keys.Text(KeyCommand.SelectAll));
        SetTabItemKey(menu, "TabMenuMarkText", keys.Text(KeyCommand.MarkText));
        SetTabItemKey(menu, "TabMenuForwards", keys.Text(KeyCommand.Forwards));
        SetTabItemKey(menu, "TabMenuFiles", keys.Text(KeyCommand.Files));
        SetTabItemKey(menu, "TabMenuLog", keys.Text(KeyCommand.LogToFile));
        SetTabItemKey(menu, "TabMenuScrollUp", keys.Text(KeyCommand.ScrollPageUp));
        SetTabItemKey(menu, "TabMenuScrollDown", keys.Text(KeyCommand.ScrollPageDown));
        SetTabItemKey(menu, "TabMenuReset", keys.Text(KeyCommand.ResetTerminal));
        SetTabItemKey(menu, "TabMenuEditSession", keys.Text(KeyCommand.EditSession));
        SetTabItemKey(menu, "TabMenuSendInput", keys.Text(KeyCommand.InputToAllTabs));
        SetTabItemKey(menu, "TabMenuJoin", keys.Text(KeyCommand.JoinAllTabs));
        SetTabItemKey(menu, "TabMenuArrange", keys.Text(KeyCommand.ArrangeTabs));
        SetTabItemKey(menu, "TabMenuSearchCommands", keys.Text(KeyCommand.SearchCommands));
        SetTabItemKey(menu, "TabMenuNewWindow", keys.Text(KeyCommand.NewWindow));
        SetTabItemKey(menu, "TabMenuSettings", keys.Text(KeyCommand.Settings));
        SetTabItemKey(menu, "TabMenuFullScreen", keys.Text(KeyCommand.FullScreen));
        SetTabItemKey(menu, "TabMenuSendCommand", keys.Text(KeyCommand.SendCommand));
        SessionView? view = info?.View as SessionView;
        bool copy = view?.TerminalHasSelection == true;
        bool paste = view is { HasShell: true, TerminalShowing: true };
        bool selectAll = view?.TerminalShowing == true;
        bool find = view?.TerminalShowing == true;
        bool forwards = view?.HasForwardsMenu == true;
        bool sharedForwards = view?.IsSharedShell == true;
        bool local = view?.IsLocal == true;
        bool ssh = view is { IsRdp: false };
        bool sshNoLocal = ssh && !local;
        bool sendsInput = view is { HasShell: true };
        bool canLog = sendsInput;
        bool reset = view?.TerminalShowing == true;
        bool files = view is { CanShareShell: true, TerminalShowing: true };
        bool tab = view is not null;
        bool fileTab = info?.View is FileView;
        string noShell = local ? "the program has ended" : view?.IsConnected == true ? "this account has no shell" : "not connected";
        BuildSendCommandMenu(menu, view);
        bool menuButton = ReferenceEquals(menu.PlacementTarget, TabMenuButton);
        // Join All Tabs joins groups: with one group it is greyed (rule 11).
        SetTabItem(menu, "TabMenuJoin", Layout.Groups.Count > 1, "already together");
        SetTabItem(menu, "TabMenuReconnectAll", ReconnectableTabs().Any(), "nothing to reconnect");
        SetTabItem(menu, "TabMenuSearchCommands", !QuestionCardOpen, "answer the question first");
        if (fileTab)
        {
            // A file tab's own menu has only what applies to it; ≡ also has what acts on the window (PLAN.md 7.1).
            ShowTabItem(menu, "TabMenuCopy", false);
            ShowTabItem(menu, "TabMenuPaste", false);
            ShowTabItem(menu, "TabMenuSelectAll", false);
            ShowTabItem(menu, "TabMenuMarkText", false);
            ShowTabItem(menu, "TabMenuFind", false);
            ShowTabItem(menu, "TabMenuForwards", false);
            ShowTabItem(menu, "TabMenuFiles", false);
            ShowTabItem(menu, "TabMenuInstallKey", false);
            ShowTabItem(menu, "TabMenuSavePassword", false);
            ShowTabItem(menu, "TabMenuLog", false);
            ShowTabItem(menu, "TabMenuScrollUp", false);
            ShowTabItem(menu, "TabMenuScrollDown", false);
            ShowTabItem(menu, "TabMenuReset", false);
            ShowTabItem(menu, "TabMenuDuplicate", false);
            ShowTabItem(menu, "TabMenuReconnect", false);
            ShowTabItem(menu, "TabMenuEditSession", false);
            ShowTabItem(menu, "TabMenuFullScreen", false);
            ShowTabItem(menu, "TabMenuSendCommand", false);
            ShowTabItem(menu, "TabMenuSendInput", false);
            ShowTabItem(menu, "TabMenuJoin", menuButton);
            ShowTabItem(menu, "TabMenuReconnectAll", menuButton);
            ShowTabItem(menu, "TabMenuArrange", menuButton);
            ShowTabItem(menu, "TabMenuSaveLayout", false);
            ShowTabItem(menu, "TabMenuLeaveOut", false);
            ShowTabItem(menu, "TabMenuClose", true);
            ShowTabItem(menu, "TabMenuTerminal", false);
            ShowTabItem(menu, "TabMenuAllTabs", menuButton);
            ShowTabItem(menu, "TabMenuLayouts", menuButton);
            ShowTabItem(menu, "TabMenuSessions", menuButton);
            ShowTabItem(menu, "TabMenuSearchCommands", menuButton);
            ShowTabItem(menu, "TabMenuNewWindow", menuButton);
            ShowTabItem(menu, "TabMenuSettings", menuButton);
            ShowTabItem(menu, "TabMenuAbout", menuButton);
            ShowTabItem(menu, "TabMenuExit", menuButton);
            FillLayoutItems(menu);
            TidySeparators(menu);
            return;
        }

        ShowTabItem(menu, "TabMenuCopy", ssh);
        SetTabItem(menu, "TabMenuCopy", copy, "nothing selected");
        ShowTabItem(menu, "TabMenuPaste", ssh);
        SetTabItem(menu, "TabMenuPaste", paste, noShell);
        ShowTabItem(menu, "TabMenuSelectAll", ssh && selectAll);
        ShowTabItem(menu, "TabMenuMarkText", ssh && selectAll);
        ShowTabItem(menu, "TabMenuFind", ssh && find);
        ShowTabItem(menu, "TabMenuForwards", sshNoLocal);
        SetTabItem(menu, "TabMenuForwards", forwards, sharedForwards ? view!.SharedForwardsOwner : "not connected");
        ShowTabItem(menu, "TabMenuFiles", sshNoLocal);
        SetTabItem(menu, "TabMenuFiles", files, "not connected");
        ShowTabItem(menu, "TabMenuInstallKey", sshNoLocal);
        SetTabItem(menu, "TabMenuInstallKey", view?.CanInstallPublicKey == true, noShell);
        ShowTabItem(menu, "TabMenuSavePassword", view?.OffersToSavePassword == true);
        ShowTabItem(menu, "TabMenuLog", ssh);
        SetTabItem(menu, "TabMenuLog", canLog, noShell);
        SetTabItemCheck(menu, "TabMenuLog", view?.IsLogging == true);
        ShowTabItem(menu, "TabMenuScrollUp", ssh && reset);
        SetTabItem(menu, "TabMenuScrollUp", view?.CanScrollHistory == true, "a program has the whole screen");
        ShowTabItem(menu, "TabMenuScrollDown", ssh && reset);
        SetTabItem(menu, "TabMenuScrollDown", view?.CanScrollHistory == true, "a program has the whole screen");
        ShowTabItem(menu, "TabMenuReset", ssh && reset);
        ShowTabItem(menu, "TabMenuDuplicate", tab);
        ShowTabItem(menu, "TabMenuReconnect", tab && !local);
        SetTabItem(menu, "TabMenuReconnect", view?.CanReconnectFromTabMenu == true, view switch
        {
            { IsConnecting: true } => "it is connecting",
            { AsksRdpLogin: true } => "it asks for its login",
            { IsFormShown: true } => "its form is open",
            _ => "not now",
        });
        ShowTabItem(menu, "TabMenuEditSession", tab);
        ShowTabItem(menu, "TabMenuFullScreen", view is { IsRdp: true, IsConnected: true });
        ShowTabItem(menu, "TabMenuSendCommand", view is { IsRdp: false });
        SetTabItem(menu, "TabMenuSendCommand", sendsInput, noShell);
        SetTabItem(menu, "TabMenuEditSession", view is not null && !(view.IsConnecting && !view.HasConnected), "it is connecting");
        ShowTabItem(menu, "TabMenuSendInput", sshNoLocal);
        SetTabItem(menu, "TabMenuSendInput", sendsInput, noShell);
        ShowTabItem(menu, "TabMenuJoin", tab);
        ShowTabItem(menu, "TabMenuReconnectAll", tab);
        ShowTabItem(menu, "TabMenuArrange", tab);
        SetTabItem(menu, "TabMenuArrange", tab, null);
        // Save Layout… needs a tab whose place and session can be recorded; a
        // file tab's menu above has already hidden it (PLAN.md 4.5).
        ShowTabItem(menu, "TabMenuSaveLayout", tab);
        SetTabItem(menu, "TabMenuSaveLayout", CurrentRecord().Tabs.Count > 0, "no tab can be saved");
        SetTabItemCheck(menu, "TabMenuSendInput", _sendToAll);
        ShowTabItem(menu, "TabMenuLeaveOut", sshNoLocal);
        SetTabItem(menu, "TabMenuLeaveOut", sendsInput && _sendToAll, sendsInput ? "not sending to all tabs" : noShell);
        SetTabItemCheck(menu, "TabMenuLeaveOut", view?.LeftOut == true);
        ShowTabItem(menu, "TabMenuClose", tab);
        ShowTabItem(menu, "TabMenuTerminal", ssh);
        ShowTabItem(menu, "TabMenuAllTabs", tab);
        ShowTabItem(menu, "TabMenuLayouts", tab || menuButton);
        ShowTabItem(menu, "TabMenuSessions", menuButton);
        ShowTabItem(menu, "TabMenuSearchCommands", menuButton);
        ShowTabItem(menu, "TabMenuNewWindow", menuButton);
        ShowTabItem(menu, "TabMenuSettings", menuButton);
        ShowTabItem(menu, "TabMenuAbout", menuButton);
        ShowTabItem(menu, "TabMenuExit", menuButton);
        FillLayoutItems(menu);
        TidySeparators(menu);
    }

    /// <summary>An item of the tab menu by its AutomationId, in a submenu too.</summary>
    private static FrameworkElement? TabItem(ItemsControl items, string automationId)
    {
        foreach (object entry in items.Items)
        {
            if (entry is FrameworkElement element && AutomationProperties.GetAutomationId(element) == automationId)
            {
                return element;
            }

            if (entry is MenuItem { HasItems: true } parent && TabItem(parent, automationId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>A separator shows only between two visible items, never two in a row.</summary>
    private static void TidySeparators(ItemsControl items)
    {
        Separator? pending = null;
        bool before = false;
        foreach (object entry in items.Items)
        {
            if (entry is Separator separator)
            {
                separator.Visibility = Visibility.Collapsed;
                if (before)
                {
                    pending = separator;
                }

                continue;
            }

            if (entry is UIElement { Visibility: Visibility.Visible })
            {
                if (pending is not null)
                {
                    pending.Visibility = Visibility.Visible;
                    pending = null;
                }

                before = true;
                if (entry is MenuItem { HasItems: true } submenu)
                {
                    TidySeparators(submenu);
                }
            }
        }
    }

    /// <summary>Layouts ▸ lists the saved layouts after its line, each opening its layout (PLAN.md 4.5).</summary>
    private void FillLayoutItems(ContextMenu menu)
    {
        if (TabItem(menu, "TabMenuLayouts") is not MenuItem layouts)
        {
            return;
        }

        for (int i = layouts.Items.Count - 1; i >= 0; i--)
        {
            if (layouts.Items[i] is MenuItem { Tag: "layout" })
            {
                layouts.Items.RemoveAt(i);
            }
        }

        IReadOnlyList<SavedLayout> saved = new SavedLayouts().TryRead() ?? [];
        if (saved.Count == 0)
        {
            layouts.Items.Add(new MenuItem { Header = "no saved layouts", Tag = "layout", IsEnabled = false });
            return;
        }

        foreach (SavedLayout layout in saved)
        {
            // An underscore in a name is text, not an access key.
            var item = new MenuItem { Header = layout.Name.Replace("_", "__", StringComparison.Ordinal), Tag = "layout" };
            item.Click += (_, _) => OpenLayout(layout);
            layouts.Items.Add(item);
        }
    }

    /// <summary>Shows or hides one item of the shared menu by the AutomationId its XAML carries.</summary>
    private static void ShowTabItem(ContextMenu menu, string automationId, bool visible)
    {
        if (TabItem(menu, automationId) is { } element)
        {
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>One item's key text, from the Keyboard page (PLAN.md 5).</summary>
    private static void SetTabItemKey(ContextMenu menu, string automationId, string key)
    {
        if (TabItem(menu, automationId) is MenuItem item)
        {
            item.InputGestureText = key;
        }
    }

    /// <summary>Enables or disables one item; a disabled one has the reason in its tooltip.</summary>
    private static void SetTabItem(ContextMenu menu, string automationId, bool enabled, string? why)
    {
        if (TabItem(menu, automationId) is MenuItem item)
        {
            item.IsEnabled = enabled;
            item.ToolTip = enabled ? null : why;
        }
    }

    private void TabMenu_Closed(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Keyboard.FocusedElement is Button pill && AutomationProperties.GetAutomationId(pill) == "TabPill")
            {
                KeyboardBackToTab(); // the menu key on a pill: Escape goes back to the tab, not to the pill
                return;
            }

            GiveTabKeyboard();
        });

    private void TabMenu_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (sender is ContextMenu menu)
        {
            menu.IsOpen = false; // its Closed says who has the keyboard then
        }

        e.Handled = true;
    }

    private void TabMenuCopy_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.CopySelectionFromMenu();

    private void TabMenuPaste_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.PasteFromMenu();

    private void TabMenuSelectAll_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.SelectAllFromMenu();

    private void TabMenuMarkText_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.MarkText();

    private void TabMenuFind_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.OpenFind();

    private void TabMenuForwards_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { HasForwardsMenu: true } view)
        {
            OpenForwards(view);
        }
    }

    private void TabMenuScrollUp_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ScrollPage(up: true);

    private void TabMenuScrollDown_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ScrollPage(up: false);

    private void TabMenuReset_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ResetScreen();

    private void TabMenuLog_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ToggleLog();

    private void TabMenuSendInput_Click(object sender, RoutedEventArgs e)
    {
        _sendToAll = !_sendToAll;
        RecomputeInputTargets();
    }

    /// <summary>
    /// The pill's input mark (PLAN.md 5): a click leaves that tab out of the
    /// input sent to all tabs, or takes it back, without selecting the tab.
    /// </summary>
    private void TabInputToggle_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // not a click on the pill itself
        if (sender is FrameworkElement { DataContext: TabInfo { View: SessionView view } })
        {
            view.LeftOut = !view.LeftOut;
            RecomputeInputTargets();
        }
    }

    private void TabMenuLeaveOut_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is { } view)
        {
            view.LeftOut = !view.LeftOut;
            RecomputeInputTargets();
        }
    }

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

    private static IAppTab? TabFromMenu(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        DependencyObject? owner = item.Parent;
        while (owner is MenuItem parentItem)
        {
            owner = parentItem.Parent;
        }

        if (owner is ContextMenu { PlacementTarget: FrameworkElement target } &&
            target.DataContext is TabInfo fromTarget)
        {
            return fromTarget.View;
        }

        return (item.DataContext as TabInfo)?.View;
    }

    private static SessionView? ViewFromMenu(object sender) => TabFromMenu(sender) as SessionView;

    /// <summary>Install Public Key… (PLAN.md 2.3): the install box for the menu's tab.</summary>
    private void TabMenuInstallKey_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } terminal)
        {
            terminal.InstallPublicKeyFromMenu();
        }
    }

    /// <summary>Save Password (PLAN.md 2.4): the save offer's own Save, for the menu's tab.</summary>
    private void TabMenuSavePassword_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.SavePasswordFromMenu();

    private void TabMenuFiles_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } terminal)
        {
            OpenFiles(terminal);
        }
    }

    /// <summary>Files for a terminal: its tab menu's item and its key (PLAN.md 5).</summary>
    private static async void OpenFiles(SessionView terminal) => await OpenFilesAsync(terminal);

    /// <summary>
    /// Opens the file tab beside a connected terminal (PLAN.md 7.1): the
    /// terminal's connection, no second login. A refusal opens no tab and says
    /// so under the terminal's pill.
    /// </summary>
    private static async Task OpenFilesAsync(SessionView terminal)
    {
        foreach (MainWindow window in AppWindows.All)
        {
            if (window.TabInfos.Select(info => info.View).OfType<FileView>().FirstOrDefault(view => view.IsFilesOf(terminal)) is { } open)
            {
                window.BringForward();
                window.SelectTab(open);
                return;
            }
        }

        if (!s_filesOpening.Add(terminal))
        {
            return;
        }

        try
        {
            string? refusal = null;
            RemoteFiles? files = await Task.Run(() => terminal.OpenFiles(out refusal));
            if (AppWindows.Holding(terminal) is not { } holder) // another window's by now, perhaps
            {
                // The tab was closed while Files opened: no file tab for a gone terminal.
                if (files is not null)
                {
                    await files.DisposeAsync().ConfigureAwait(true);
                }

                return;
            }

            if (files is null && FilesCommand.IsRefusal(refusal))
            {
                // Never the server's own SFTP in its place: those would be the user's files, not root's.
                _ = holder.Ask(
                    $"{terminal.TabTitle}: {refusal}",
                    "Edit Session…",
                    () =>
                    {
                        GoTo(terminal);
                        terminal.ShowFilesCommand();
                    },
                    near: terminal);
                return;
            }

            if (files is null)
            {
                holder.AskNotice($"{terminal.TabTitle}: {refusal}", "OK", () => { }, near: terminal);
                return;
            }

            var view = new FileView(terminal, files);
            holder.RegisterTab(view);
            terminal.RefreshSharedStatus();
        }
        finally
        {
            _ = s_filesOpening.Remove(terminal);
        }
    }

    /// <summary>Shows a tab in whichever window has it, and gives it the keyboard.</summary>
    internal static void GoTo(IAppTab tab)
    {
        if (AppWindows.Holding(tab) is { } window)
        {
            window.BringForward();
            window.SelectTab(tab);
        }
    }

    private void CloseTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (TabFromMenu(sender) is { } view)
        {
            CloseTab(view);
        }
    }

    private void DuplicateTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is { } view)
        {
            DuplicateTab(view);
        }
    }

    private void TabMenuReconnect_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } view)
        {
            view.ReconnectFromTabMenu();
        }
    }

    private void EditSessionMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } view)
        {
            view.ShowForm();
        }
    }

    private async void DuplicateTab(SessionView view)
    {
        if (view.IsLocal)
        {
            // A local tab's copy is another local tab, with the program as it is saved now (PLAN.md 3.15).
            if (AddTab() is { } local)
            {
                PlaceDuplicate(local, view);
                _ = await local.StartLocalTabAsync();
            }

            return;
        }

        // A copy connects like the original: same target, auth, key and
        // terminal type; a typed password or unlocked key is reused from
        // memory (never written), and an RDP copy asks again. A connected SSH
        // tab shares its connection: the copy gets a second shell on it.
        (SavedSession? settings, LoginReuse? reuse) = view.DuplicateSettings();
        if (view.CanShareShell)
        {
            (Session? shared, string? refusal) = await view.TryShareShellAsync();
            if (shared is not null && AddTab() is { } copy)
            {
                PlaceDuplicate(copy, view);
                try
                {
                    await copy.PrepareTerminalAsync();
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or TimeoutException)
                {
                    // TryShareShellAsync already counted this shell; without a
                    // reader it releases its count here, so the connection
                    // outlives every tab only if it is forgotten (V14).
                    await shared.DisposeAsync();
                    copy.ShowSharedFailure(ex.Message);
                    view.RefreshSharedStatus();
                    return;
                }

                if (copy.IsClosed)
                {
                    await shared.DisposeAsync();
                    view.RefreshSharedStatus();
                    return;
                }

                copy.AdoptSharedShell(shared, view.TabTitle, reuse, settings, view.TypedSecret);
                view.RefreshSharedStatus();
                return;
            }

            if (settings is not null && refusal is { Length: > 0 } && refusal != "not connected" && refusal != "the connection is gone")
            {
                if (AddTab(focusTarget: true) is { } fallback)
                {
                    PlaceDuplicate(fallback, view);
                    await fallback.OpenSavedSessionAsync(settings, reuse);
                    fallback.ShowSharedFallback(refusal);
                    return;
                }
            }
        }

        if (AddTab(focusTarget: settings is null) is { } fresh)
        {
            PlaceDuplicate(fresh, view);
            if (settings is not null)
            {
                await fresh.OpenSavedSessionAsync(settings, reuse);
            }
        }
    }

    /// <summary>A Duplicate opens right after its original, in its group (PLAN.md 7).</summary>
    private void PlaceDuplicate(IAppTab copy, IAppTab original)
    {
        if (!PlaceAfter(copy, original))
        {
            return;
        }

        SelectTab(copy);
        RequestStripLayout();
        RecordTabs();
    }

    /// <summary>Puts a new tab right after another, in that tab's group.</summary>
    private bool PlaceAfter(IAppTab tab, IAppTab after)
    {
        if (TryGroupOf(after) is not { } group || TryGroupOf(tab) is null)
        {
            return false;
        }

        int at = group.IndexOf(after) + 1;
        if (ReferenceEquals(TryGroupOf(tab), group) && group.IndexOf(tab) < at)
        {
            at--; // a reorder names the place the tab ends up in
        }

        Layout.Move(tab, group, at);
        SyncGroups();
        return true;
    }

    // ------------------------------------------------------------- keyboard

    /// <summary>The question card's keys come by here first, and Shift+Tab is the card's own.</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool inCard = QuestionPopup.Child is { IsKeyboardFocusWithin: true };
        if (!inCard)
        {
            _cardAnswered = null; // pressed before the copy's next question was there: its Tab is not in that card
        }

        HandleAppKey(e, inForm: inCard);
    }

    /// <summary>
    /// The app's own keys (PLAN.md 6, 7); false when the key belongs to whatever
    /// has the focus. The drawer's popup calls this too, so the shortcuts keep
    /// working while it holds the keyboard.
    /// </summary>
    private bool HandleAppKey(KeyEventArgs e) => HandleAppKey(e, inForm: false);

    /// <summary>
    /// The app's keys in a sheet, a card or the question card: all but the
    /// drawer's, since Shift+Tab (its default) moves back a field there.
    /// </summary>
    private bool HandleFormKey(KeyEventArgs e) => HandleAppKey(e, inForm: true);

    private bool HandleAppKey(KeyEventArgs e, bool inForm)
    {
        if (e.Key == Key.Escape && _drags.Exists(drag => drag.IsDragging))
        {
            foreach (TabStripDrag drag in _drags)
            {
                drag.Cancel();
            }

            e.Handled = true;
            return true;
        }

        if (e.Key == Key.Escape && ArrangePopup.IsOpen)
        {
            CloseArrangePicker();
            e.Handled = true;
            return true;
        }

        if (e.Key == Key.Escape && _questions.Current is not null && QuestionPopup.IsOpen)
        {
            e.Handled = true;
            ConfirmCancel_Click(this, e);
            return true;
        }

        if (e.Key == Key.Escape && _updateCard?.IsOpen == true)
        {
            e.Handled = true;
            _updateCard.Close();
            return true;
        }

        // Every key below is the Keyboard page's (PLAN.md 5); copy, paste, zoom
        // and scrolling are the terminal's to act on (SessionView).
        KeyMap keys = AppSettings.Current.KeyMap;

        // Go to tab 1–9 (Alt by default), as SecureCRT; the keys are the app's
        // even without such a tab, so they never reach the remote as Esc+digit.
        if (keys.GoToTabIndex(e) is int index)
        {
            if (_active is not null && TryGroupOf(_active) is { } group && index < group.Tabs.Count)
            {
                SelectTab(group.Tabs[index]);
            }

            e.Handled = true;
            return true;
        }

        // The drawer's key (Shift+Tab by default); a held key toggles it once.
        // Not in a form, where Shift+Tab moves back a field, nor on a button of the file tab's rows, where it goes back too.
        if (!inForm && keys.Matches(KeyCommand.Sessions, e) &&
            !(e.Key == Key.Tab && _active is FileView { RowButtonHasKeyboard: true }))
        {
            if (!e.IsRepeat)
            {
                ToggleDrawer();
            }

            e.Handled = true;
            return true;
        }

        // Not in a form either: the list opens over the tabs, never over what is being asked.
        if (!inForm && keys.Matches(KeyCommand.SearchCommands, e))
        {
            if (!e.IsRepeat)
            {
                OpenCommandList();
            }

            e.Handled = true;
            return true;
        }

        if (keys.Matches(KeyCommand.NextTab, e) || keys.Matches(KeyCommand.PreviousTab, e))
        {
            CycleTab(keys.Matches(KeyCommand.NextTab, e) ? 1 : -1);
            e.Handled = true;
            return true;
        }

        if (keys.Matches(KeyCommand.NewTab, e))
        {
            OpenLauncherOrDialog(newTab: true);
            e.Handled = true;
            return true;
        }

        if (keys.Matches(KeyCommand.NewWindow, e))
        {
            if (!e.IsRepeat)
            {
                OpenNewWindow();
            }

            e.Handled = true;
            return true;
        }

        if (_active is not null && keys.Matches(KeyCommand.CloseTab, e))
        {
            if (!e.IsRepeat)
            {
                CloseTab(_active);
            }

            e.Handled = true;
            return true;
        }

        // A held key repeats; it still makes one copy. A file tab has no Duplicate.
        if (keys.Matches(KeyCommand.DuplicateTab, e))
        {
            if (!e.IsRepeat && _active is SessionView view)
            {
                DuplicateTab(view);
            }

            e.Handled = true;
            return true;
        }

        if (_active is not null && keys.Matches(KeyCommand.Find, e))
        {
            (_active as SessionView)?.OpenFind();
            (_active as FileView)?.OpenFind();
            e.Handled = true;
            return true;
        }

        if (_active is not null && (keys.Matches(KeyCommand.MoveTabLeft, e) || keys.Matches(KeyCommand.MoveTabRight, e)))
        {
            MoveActiveTab(keys.Matches(KeyCommand.MoveTabLeft, e) ? -1 : 1);
            e.Handled = true;
            return true;
        }

        // Ctrl+Alt(+Shift) with an arrow: the group's keyboard and the tab's
        // group (PLAN.md 7); the keys are modifiers alone, as Go to tab's are.
        if (HandleGroupKey(e))
        {
            e.Handled = true;
            return true;
        }

        // The tab menu's commands, no key by default (PLAN.md 5); not in a
        // form. Each acts once per press on the active tab, when its menu item
        // would; a matched key is the app's either way, so it never reaches
        // the shell.
        if (!inForm && MenuCommandOf(keys, e) is { } command)
        {
            if (!e.IsRepeat)
            {
                RunMenuCommand(command);
            }

            e.Handled = true;
            return true;
        }

        return false;
    }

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

    /// <summary>The tab menu command whose key this press is; null for none.</summary>
    private static KeyCommand? MenuCommandOf(KeyMap keys, KeyEventArgs e)
    {
        foreach (KeyCommand command in MenuCommands)
        {
            if (keys.Matches(command, e))
            {
                return command;
            }
        }

        return null;
    }

    /// <summary>The tab menu's Send Command submenu: the session's, then the app's, then Edit Commands….</summary>
    private void BuildSendCommandMenu(ContextMenu menu, SessionView? view)
    {
        if (TabItem(menu, "TabMenuSendCommand") is not MenuItem parent)
        {
            return;
        }

        parent.Items.Clear();
        AppSettings current = AppSettings.Current;
        _ = SavedCommands.TryParse(current.Commands, out IReadOnlyList<SavedCommand> app, out _);
        IReadOnlyList<SavedCommand> all = view is null ? app : SavedCommands.Merge(view.SavedCommandList, app);
        foreach (SavedCommand command in all)
        {
            var item = new MenuItem { Header = command.Name.Replace("_", "__", StringComparison.Ordinal), Tag = (view, command.Text) };
            item.Click += SendCommandMenu_Click;
            _ = parent.Items.Add(item);
        }

        if (all.Count > 0)
        {
            _ = parent.Items.Add(new Separator());
        }

        var edit = new MenuItem { Header = "_Edit Commands…" };
        edit.Click += (_, _) => OpenSettings(SettingsPage.CommandsPage);
        _ = parent.Items.Add(edit);
    }

    private void SendCommandMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: (SessionView view, string text) })
        {
            view.SendSavedCommand(text);
        }
    }

    /// <summary>What the tab menu's item does for the active tab, under the condition that enables it there.</summary>
    private void RunMenuCommand(KeyCommand command)
    {
        switch (command)
        {
            case KeyCommand.SelectAll when _active is SessionView { IsRdp: false, TerminalShowing: true } view:
                view.SelectAllFromMenu();
                break;
            case KeyCommand.MarkText when _active is SessionView { IsRdp: false, TerminalShowing: true } view:
                view.MarkText();
                break;
            case KeyCommand.ArrangeTabs when _active is not null:
                OpenArrangePicker();
                break;
            case KeyCommand.Forwards when _active is SessionView { IsRdp: false, HasForwardsMenu: true } view:
                OpenForwards(view);
                break;
            case KeyCommand.Files when _active is SessionView { IsRdp: false, CanShareShell: true, TerminalShowing: true } view:
                OpenFiles(view);
                break;
            case KeyCommand.LogToFile when _active is SessionView { HasShell: true } view:
                view.ToggleLog();
                break;
            case KeyCommand.ResetTerminal when _active is SessionView { IsRdp: false, TerminalShowing: true } view:
                view.ResetScreen();
                break;
            case KeyCommand.EditSession when _active is SessionView view && !(view.IsConnecting && !view.HasConnected):
                view.ShowForm();
                break;
            case KeyCommand.InputToAllTabs when _active is SessionView { IsLocal: false, HasShell: true }:
                _sendToAll = !_sendToAll;
                RecomputeInputTargets();
                break;
            case KeyCommand.JoinAllTabs:
                JoinAllTabs(); // does nothing with one group
                break;
            case KeyCommand.Settings:
                OpenSettings();
                break;
            case KeyCommand.FullScreen:
                ToggleFullScreen();
                break;
            case KeyCommand.SendCommand when _active is SessionView { HasShell: true }:
                // The button has no ContextMenu of its own: the menu is the
                // window's resource, opened here as the button's click does,
                // and then its Send Command submenu (vetting B-4).
                if (FindResource("TabMenu") is ContextMenu sendMenu)
                {
                    sendMenu.PlacementTarget = TabMenuButton;
                    sendMenu.Placement = PlacementMode.Bottom;
                    _ = TabMenuButton.Focus(); // as a press on it does: see TabPill_ContextMenuOpening
                    sendMenu.IsOpen = true;
                    if (sendMenu.Items.OfType<MenuItem>()
                        .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "TabMenuSendCommand") is { } send)
                    {
                        send.IsSubmenuOpen = true;
                        send.UpdateLayout();
                        _ = (send.Items[0] as MenuItem)?.Focus(); // the arrows and the letters are the submenu's
                    }
                }

                break;
        }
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

    /// <summary>The window's Save and Close: file edits first; one left keeps the window open (T67-7).</summary>
    private async Task ConfirmWindowCloseAsync()
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            if (!await SaveFileEditsAsync())
            {
                return;
            }

            CloseConfirmed();
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    /// <summary>The window's close question was answered: the whole close runs.</summary>
    private void CloseConfirmed()
    {
        _closeConfirmed = true;
        Close();
    }

    /// <summary>
    /// The window's Close Without Saving: the unsent edits stay as copies and
    /// are listed for the next start, as logoff lists them (F6-1).
    /// </summary>
    private void CloseWindowWithoutSaving()
    {
        if (_savingForWindow)
        {
            return;
        }

        UnsentEditStore.Add(OpenFileViews().SelectMany(view => view.UnsentEdits));
        CloseConfirmed();
    }

    private void SaveUnsentEdits() => UnsentEditStore.Add(OpenFileViews().SelectMany(view => view.UnsentEdits));

    private void ExitMenu_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindows.All.Count == 1)
        {
            Close();
            return;
        }

        int connected = AppWindows.All.Sum(window => window.Tabs.OfType<SessionView>().Count(tab => tab.CloseQuestion is not null));
        int copies = AppWindows.All.Sum(window => window.OpenFileViews().Count(view => view.IsCopying));
        int edits = AppWindows.All.Sum(window => window.OpenFileViews().Sum(view => view.UnsentEditCount));
        int editing = AppWindows.All.Sum(window => window.OpenFileViews().Sum(view => view.OpenEditCount));
        if (CloseQuestions.ForExit(connected, copies, edits, AppWindows.All.Count, editing) is { } question)
        {
            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                OnYes = () =>
                {
                    if (AppWindows.All.Any(window => window.OpenFileViews().Any(view => view.UnsentEditCount > 0)))
                    {
                        _ = ConfirmExitWithSaveAsync();
                    }
                    else
                    {
                        QuitAll(false);
                    }
                },
                Source = QuestionSource.User,
                More = edits > 0 && AppWindows.All.Any(window => window.OpenFileViews().Any(view => view.OffersCloseWithoutSaving))
                    ? [new QuestionChoice("Exit Without Saving", ExitWithoutSaving)]
                    : [],
            });
            return;
        }

        QuitAll(false);
    }

    /// <summary>Save and Exit: every window's file edits first; a failure keeps the app (PLAN.md 7.2).</summary>
    private async Task ConfirmExitWithSaveAsync()
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            // A copy: a window opened or closed while an upload or its question
            // waits must not end the loop, or the app (review F025).
            foreach (MainWindow window in AppWindows.All.ToList())
            {
                if (!AppWindows.All.Contains(window))
                {
                    continue;
                }

                if (!await window.SaveFileEditsAsync())
                {
                    return;
                }
            }

            QuitAll(false);
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    private void ExitWithoutSaving()
    {
        if (_savingForWindow)
        {
            return;
        }

        foreach (MainWindow window in AppWindows.All)
        {
            window.SaveUnsentEdits();
        }

        QuitAll(false);
    }

    /// <summary>A terminal tab closed (its × or its window's): its file tabs in every window hear it.</summary>
    private static void TellFilesTerminalClosed(SessionView terminal)
    {
        foreach (FileView files in AppWindows.All
            .SelectMany(window => window.TabInfos.Select(info => info.View).OfType<FileView>())
            .Where(item => ReferenceEquals(item.Terminal, terminal))
            .ToList())
        {
            files.TerminalClosed();
        }
    }

    /// <summary>
    /// Exit, logoff and Restart Now: record and save the app once, then close
    /// every window without a question (PLAN.md 7.2). Only the first call does it.
    /// </summary>
    internal static void QuitAll(bool sessionEnd)
    {
        if (AppWindows.Quitting)
        {
            return;
        }

        AppWindows.Quitting = true;
        foreach (MainWindow window in AppWindows.All)
        {
            // The recorded place is the window's, not full screen's.
            window.LeaveFullScreen();
        }

        if (sessionEnd)
        {
            _updating = false; // Windows does not wait for an update: the tabs close as at any logoff
            foreach (MainWindow window in AppWindows.All)
            {
                window.SaveUnsentEdits();
            }
        }

        RecordAll(force: true);
        LastTabs.Flush();
        JumpListBuilder.FlushPending();
        if (AppWindows.All.Count > 0)
        {
            MainWindow first = AppWindows.All.FirstOrDefault(window => !window.OnSessionPlace) ?? AppWindows.All[0];
            SaveWindowFile(first);
        }

        foreach (MainWindow window in AppWindows.All.ToList())
        {
            window._closeConfirmed = true;
            window.Close();
        }
    }

    /// <summary>The app's window.json write: the first window's placement and the app-wide flags (PLAN.md 7.2).</summary>
    private static void SaveWindowFile(MainWindow first)
    {
        try
        {
            WindowPlacement.Change(current =>
            {
                WindowPlacement place = first.OnSessionPlace
                    ? current ?? WindowPlacement.Centered(SystemParameters.WorkArea)
                    : first.NormalPlacement;

                // All else the file holds stays: another build's window may have written it meanwhile.
                return ((current ?? place) with
                {
                    Left = place.Left,
                    Top = place.Top,
                    Width = place.Width,
                    Height = place.Height,
                    Maximized = place.Maximized,
                    RdpClipboardNoticed = _rdpClipboardNoticed || current?.RdpClipboardNoticed == true,
                }).WithCrashTold(_crashNoticed);
            });
            if (FocusTracePath is not null)
            {
                AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} window-saved {WindowPlacement.FilePath}"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A window position is a convenience; closing must not fail on it.
            // The key trace says why, for a test that missed the save (nightly 703).
            if (FocusTracePath is not null)
            {
                AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} window-save-failed {ex.GetType().Name}: {ex.Message}"));
            }
        }
    }

    /// <summary>Once a close is certain, never before its question: Cancel leaves Settings and a half filled form as they were.</summary>
    private void CloseOpenDialogs()
    {
        CloseDrawer();
        if (_settingsDialog is { } settings)
        {
            CloseSettings(settings);
        }

        if (_aboutDialog is { } about)
        {
            CloseAbout(about);
        }

        if (_localProgramDialog is { } localProgram)
        {
            CloseLocalProgram(localProgram);
        }

        _forwardsCard?.Close();
        _commandList?.Close();
        _updateCard?.Close();
        _pendingView?.HideForm();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_updating)
        {
            // This window stays: a quit that reached it did not happen, so Exit and × work again. The card says why.
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(() => OpenUpdateCard(focus: false));
            AppWindows.Quitting = false;
            _closeConfirmed = false;
            return;
        }

        bool quitting = AppWindows.Quitting;
        bool last = AppWindows.All.Count == 1;

        int connected = Tabs.OfType<SessionView>().Count(tab => tab.CloseQuestion is not null);
        int copies = OpenFileViews().Count(view => view.IsCopying);
        int edits = OpenFileViews().Sum(view => view.UnsentEditCount);
        (string Text, string Action)? close = CloseQuestions.ForWindow(connected, copies, edits, OpenFileViews().Sum(view => view.OpenEditCount));
        if (close is { } question && !_closeConfirmed)
        {
            e.Cancel = true;
            if (WindowState == WindowState.Minimized)
            {
                BringForward(); // closed from the taskbar: the question hides with the window
            }

            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                // Only edits need an awaited save; any other close runs at
                // once, so its exceptions reach the crash handler (F6-5).
                OnYes = () =>
                {
                    if (OpenFileViews().Any(view => view.UnsentEditCount > 0))
                    {
                        // A save may ask, and its question does not show under a dialog.
                        CloseOpenDialogs();
                        _ = ConfirmWindowCloseAsync();
                    }
                    else
                    {
                        CloseConfirmed();
                    }
                },
                Source = QuestionSource.User,
                AllowOverModal = true, // the taskbar's Close and Alt+F4 reach a window under its dialog
                More = edits > 0 && OpenFileViews().Any(view => view.OffersCloseWithoutSaving)
                    ? [new QuestionChoice("Close Without Saving", CloseWindowWithoutSaving)]
                    : [],
            });
            return;
        }

        CloseOpenDialogs();

        // The close really happens: the hidden Settings window must not outlive
        // its owner, or the app would never exit.
        if (_settingsCache is { } cache && ReferenceEquals(cache.Owner, this))
        {
            cache.CloseForm();
            _settingsCache = null;
            _settingsCachePage = null;
        }
        LeaveFullScreen();
        RememberOwnPlacement();
        if (!quitting && !last && !OnSessionPlace &&
            AppWindows.All.All(window => ReferenceEquals(window, this) || window.OnSessionPlace))
        {
            SaveWindowFile(this);
        }

        _rdpKeyHook?.Close();
        _rdpKeyHook = null;
        if (!quitting && last)
        {
            RecordAll(force: true);
            LastTabs.Flush();
            JumpListBuilder.FlushPending();
            SaveWindowFile(this);
        }

        foreach (IAppTab tab in Tabs.ToArray())
        {
            tab.DisposeSession();
            if (tab is SessionView terminal)
            {
                TellFilesTerminalClosed(terminal);
            }
        }

        if (!quitting && !last)
        {
            // Its own start may still wait for the crash notice, which goes with it: nobody else turns the recording on.
            s_startGone |= !_secondary && !_startupBegun.Task.IsCompleted;
            RecordAll(closing: this);
        }

        AppWindows.Unregister(this, _hwnd);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _tabsBuild++;
        AppWindows.Unregister(this, _hwnd);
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
