using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>What the user sent in a tab, for the tabs that get it too: key records are the keys as Windows' console has them (mode 9001).</summary>
public enum InputKind
{
    Text,
    KeyRecords,
    Paste,
}

/// <summary>
/// What a duplicated SSH tab reuses for its first connect: the target and the
/// passphrase or password that logged its original on, encrypted in memory
/// (PLAN.md 7). Each tab owns a copy and disposes it.
/// </summary>
public sealed class LoginReuse : IDisposable
{
    public LoginReuse(
        string target,
        ProtectedSecret? passphrase,
        ProtectedSecret? password,
        string? jumpTarget = null,
        ProtectedSecret? jumpPassphrase = null,
        ProtectedSecret? jumpPassword = null)
    {
        Target = target;
        Passphrase = passphrase;
        Password = password;
        JumpTarget = jumpTarget;
        JumpPassphrase = jumpPassphrase;
        JumpPassword = jumpPassword;
    }

    public string Target { get; }

    public ProtectedSecret? Passphrase { get; }

    public ProtectedSecret? Password { get; }

    public string? JumpTarget { get; }

    public ProtectedSecret? JumpPassphrase { get; }

    public ProtectedSecret? JumpPassword { get; }

    /// <summary>A copy the receiver owns: disposing one tab never empties another's.</summary>
    public LoginReuse Copy() => new(
        Target,
        CopyOf(Passphrase),
        CopyOf(Password),
        JumpTarget,
        CopyOf(JumpPassphrase),
        CopyOf(JumpPassword));

    public void Dispose()
    {
        Passphrase?.Dispose();
        Password?.Dispose();
        JumpPassphrase?.Dispose();
        JumpPassword?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A Duplicate's own copy of one secret. The original tab can close while
    /// the copy is being prepared, which disposes its secrets: the copy then
    /// goes without (and asks again) instead of throwing.
    /// </summary>
    internal static ProtectedSecret? CopyOf(ProtectedSecret? secret)
    {
        if (secret is null)
        {
            return null;
        }

        try
        {
            return new ProtectedSecret(secret.Reveal());
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }
}

/// <summary>
/// Mouse messages the app posts itself: <c>PostPick</c>'s synthetic
/// double-click (a Shift+click's pick). An overlay ignores these, so a
/// terminal gesture still in flight cannot close a drawer or card it opened.
/// An external mouse message clears the list, so a real click is never
/// mistaken for one.
/// </summary>
internal static class PostedMouse
{
    private static readonly object Gate = new();
    private static readonly List<(IntPtr Hwnd, int Message, IntPtr WParam, IntPtr LParam)> Recent = [];

    public static void Posted(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam)
    {
        lock (Gate)
        {
            Recent.Add((hwnd, message, wParam, lParam));
            if (Recent.Count > 16)
            {
                Recent.RemoveAt(0);
            }
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Recent.Clear();
        }
    }

    public static bool IsPosted(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam)
    {
        lock (Gate)
        {
            foreach ((IntPtr Hwnd, int Message, IntPtr WParam, IntPtr LParam) entry in Recent)
            {
                if (entry.Hwnd == hwnd && entry.Message == message &&
                    entry.WParam == wParam && entry.LParam == lParam)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>One tab: connect row, message line, terminal card and status line.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "SessionView is disposed through DisposeSession by its owning tab.")]
public partial class SessionView : UserControl, INotifyPropertyChanged, IAppTab
{
    private readonly ObservableCollection<string> _recent = [];
    private readonly ObservableCollection<string> _keys = [];
    private readonly ObservableCollection<SavedSession> _savedSessions = [];
    private readonly SavedSessionStore _savedStore = new();

    /// <summary>The load this tab's lists show: an unchanged file does not refill them.</summary>
    private SavedSessionLoadResult? _shownSaved;
    private bool _savedReadOnly;
    private string _savedError = string.Empty;

    // Output goes from the session straight into the native control; it parses
    // synchronously on the session's reader thread, which is the backpressure.
    private readonly TerminalBridge _bridge = new();
    private readonly LoginPrompt _login;

    private string _tabTitle = "new";
    private string _shellTitle = string.Empty;
    private string _titleTaken = string.Empty;

    // While titles come: the next one is shown when this has passed (TakeTitle).
    private readonly DispatcherTimer _titleTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private string _badgeText = string.Empty;
    private Brush _badgeBrush = Brushes.Gray;
    private bool _hasBadge;
    private bool _hasActivity;
    private bool _serverSilent;
    private bool _hasBell;
    private bool _showsQuestionMark;
    private string _pillQuestion = string.Empty;
    private bool _isActive;

    private bool _isShown;
    private string _stateWord = string.Empty;
    private string _announcedState = string.Empty;
    /// <summary>What this tab is doing: connected, connecting, waiting and ended are all asked of it.</summary>
    private readonly TabLifecycle _life = new();
    internal enum TypedSecretKind
    {
        None,
        Password,
        Passphrase,
        ProxyPassword,
    }

    private bool _forwardsUpdatePending;
    private readonly object _agentStatusGate = new();
    private bool _agentStatusPending;
    private DateTime _agentStatusShown;
    private CancellationTokenSource? _connectCancel;
    private bool _passphraseMode;
    private string _passphraseChoice = string.Empty; // the key the list showed when its passphrase was asked for
    private ModalDialog? _dialog;

    /// <summary>The window the form's dialog is owned by; set before a pending view is shown.</summary>
    internal Window? OwnerWindow { get; set; }

    /// <summary>True while the form is in its modal dialog (not in the tab).</summary>
    internal bool IsFormShown => _dialog is not null;

    /// <summary>The tab is closed: nothing given to it now would be let go again.</summary>
    internal bool IsClosed => _life.Phase == TabPhase.Closed;

    /// <summary>The saved session a new tab is about to open, empty otherwise (PLAN.md 7.2).</summary>
    internal string OpeningSession { get; set; } = string.Empty;

    /// <summary>A Duplicate that came back and waits for its original is recorded as it was.</summary>
    internal LastTab? WaitsAs { get; set; }

    /// <summary>True while this tab's RDP login dialog is open or waiting for its turn.</summary>
    internal bool AsksRdpLogin => _rdpLoginDialog is not null || _pendingRdpLogin is not null;

    /// <summary>The form's `open in its own window`, as it stands (PLAN.md 7.2).</summary>
    internal bool WantsOwnWindow => OwnWindowCheck.IsChecked == true;

    /// <summary>The form's dialog stepped aside (hidden) while a header question has the window.</summary>
    internal bool IsFormSuspended => _dialog is { IsSuspended: true };

    /// <summary>The dialog was closed by Escape, × or Cancel; the owner decides what that means.</summary>
    internal event Action? FormCancelled;

    /// <summary>The pending form's Connect: the owner makes the tab, then calls <see cref="StartConnectAsync"/>.</summary>
    internal event Action? ConnectRequested;

    /// <summary>The pending form's Save succeeded and the dialog closed; no tab was made.</summary>
    internal event Action? SavedPending;

    /// <summary>True for the form before it becomes a tab.</summary>
    internal bool IsPending { get; set; }

    /// <summary>True once this tab has had a live session; an ended tab is not discarded by Cancel.</summary>
    internal bool HasConnected { get; private set; }

    // The RDP password waiting for the server to confirm the logon before it
    // is written to Credential Manager (PLAN.md 3.13).
    private sealed record RdpPendingSave(string Target, ProtectedSecret Password);
    private RdpPendingSave? _rdpPendingSave;
    private bool _connectFromForm;
    private bool _editsSaved; // the drawer's Edit opened the form, and its Connect was not pressed

    /// <summary>The field the form is waiting for (<see cref="AskIn"/>); it keeps the focus when the tab comes back.</summary>
    private Control? _askedField;
    private string _keyPath = string.Empty;
    private const string DefaultFontItem = "default";

    // PLAN.md 3.7: the settings say the schedule; SSH_RECONNECT_INTERVAL /
    // SSH_RECONNECT_GIVEUP (seconds) are for tests and replace every delay and
    // the give-up time.
    private static readonly TimeSpan? RetryInterval = SecondsFromEnvironment("SSH_RECONNECT_INTERVAL");
    private static readonly TimeSpan? RetryGiveUp = SecondsFromEnvironment("SSH_RECONNECT_GIVEUP");
    private IReadOnlyList<int> _retryDelays = ReconnectSchedule.DefaultDelays;
    private TimeSpan _retryGiveUp = TimeSpan.FromMinutes(ReconnectSchedule.DefaultGiveUpMinutes);
    private DispatcherTimer? _retryTimer;

    // The status line's round-trip figure: every 5 s for every connected SSH
    // tab (PLAN.md 3.1, the status line).
    private DispatcherTimer? _latencyTimer;
    private readonly DispatcherTimer _findTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    // While the find bar is open its matches follow the text (FollowFind).
    private readonly DispatcherTimer _findFollowTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _findTextChanged;
    private long _findFollowed;
    private TimeSpan _findFollowCost;
    private readonly DispatcherTimer _linkTipTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _passingTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(5) };
    private bool _findOpen;
    private bool _findForward; // the way Enter goes on: the last arrow's

    // Marking with the keyboard (MarkText). What a program does can end it in the control, which does not say so.
    private readonly DispatcherTimer _markingTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _marking;
    private int _markingEndedBy; // the key that ended it, while it may still be held
    private bool _linkPressSwallowed;
    private bool _takingPasteBoxFocus;
    private HwndSource? _pasteBoxSource;

    // The window each Deactivated handler was added to. The tab is removed from
    // TabHostsGrid before DisposeSession runs, so Window.GetWindow(this) is null
    // there and could not remove the handler: the closed view stayed alive.
    private Window? _pasteBoxWindow;
    private Window? _linkTipWindow;
    private (int Column, int Row)? _hoverCell;
    private HoveredLink _hoverLink;
    private bool _hoverOpenable;
    private string? _hoverTipAddress;
    private IntPtr _hoverPoint;

    /// <summary>The waits and attempts since the loss, added up (PLAN.md 3.7): not the clock's time, which runs on while the PC sleeps.</summary>
    private TimeSpan _retrySpent;
    private int _retryAttempt;

    /// <summary>When this tab's connection was made (<see cref="Stopwatch"/>): one that is soon lost again goes on with the count above.</summary>
    private long _connectedAt;

    /// <summary>What ends or reconnects this tab says so itself: <see cref="EndWithoutDialog"/> adds no line in the terminal.</summary>
    private bool _endSaid;
    private TypedSecretKind _typedSecret;

    /// <summary>Why a shell ended that the running connect had just opened; null when none did.</summary>
    private string? _closedInConnect;

    /// <summary>What is still asked for once this tab's password is saved: the status line's Save leaves that.</summary>
    private TypedSecretKind _typedOnceSaved;

    /// <summary>
    /// The logins, this tab's own, its jump hosts' and its RD Gateway's, whose saved password the server refused, by target, and
    /// <see cref="SavedPasswords.Writes"/> then: this tab asks for it from now on, until one works that is saved or
    /// a password is saved. Written on the connect's thread too.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _refusedSaved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The logins at which the connection was lost right after their saved password was sent, or after a key was
    /// refused. Twice in a row counts as refused.
    /// </summary>
    private readonly HashSet<string> _lostAtLogin = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One login of one connect, the tab's own or that of <paramref name="hop"/>, and its saved password.</summary>
    private sealed class SavedLogin(string target, JumpHost? hop = null)
    {
        public string Target { get; } = target;

        public JumpHost? Hop { get; } = hop;

        /// <summary>The lines above a question for this login's password (<see cref="LoginPrompt.Ask"/>).</summary>
        public string Lines { get; init; } = string.Empty;

        /// <summary>The saved password was the last one sent: nobody was asked for one since.</summary>
        public volatile bool Sent;

        /// <summary>The server asked for something more: what it refuses then is not the password alone.</summary>
        public volatile bool StepAsked;
    }

    /// <summary>The running attempt has asked the user something: it is not tried again on its own.</summary>
    private volatile bool _attemptAsked;

    /// <summary>The original's reconnect rule, handed to a Duplicate (T-1).</summary>
    internal TypedSecretKind TypedSecret => _typedSecret;
    private SshConnectException? _retryFailure;

    /// <summary>Why the last connect was refused when `allow older algorithms` would end that: the form then opens at the box. Empty otherwise.</summary>
    private string _olderRefusal = string.Empty;

    /// <summary>
    /// What the form held right after the app filled it, with what the app itself
    /// put into it since: Save writes only what differs from it (PLAN.md 3.1).
    /// </summary>
    private SavedSession _formFilled = new();

    /// <summary>
    /// The same without the user and the method the app put there: once the user
    /// sets one of them, also to the same value, it is an edit.
    /// </summary>
    private SavedSession _formLogin = new();

    /// <summary>
    /// The form, what it was filled with, its linked session and what an RDP tab
    /// connected with last, as Edit Session… opened them; Cancel puts them back
    /// (review F007).
    /// </summary>
    private (SavedSession Form, (SavedSession Form, SavedSession Login) Filled, SavedSession? Linked, SavedSession? Rdp)? _formSnapshot;

    /// <summary>Beside the settings <see cref="DuplicateSettings"/> hands out: what their form was filled with, and whose the forwards are.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SavedSession, CopiedTab> s_copied = [];

    private sealed record CopiedTab(SavedSession Filled, SavedSession Login, ForwardsGroup Group);

    /// <summary>
    /// A tab and its Duplicates on one connection: one of them has the forwards
    /// (PLAN.md 3.5). Empty once that tab is closed, until another takes them.
    /// </summary>
    private sealed class ForwardsGroup
    {
        public SessionView? Owner { get; set; }
    }

    private ForwardsGroup? _forwardsGroup;

    /// <summary>What a Duplicate leaves to the tab that has the group's forwards.</summary>
    private IReadOnlyList<PortForward> _groupForwards = [];
    private string? _saveOfferTarget;
    private ProtectedSecret? _saveOfferPassword;
    private string _passwordStateTarget = string.Empty;

    /// <summary>The session the form was filled with: whose password the state line is about.</summary>
    private SavedSession _passwordStateOf = new();

    /// <summary>A password is saved for the form's password session, and the form shows another method.</summary>
    private bool _leavesPassword;

    /// <summary>The target whose saved password made the app tick <c>save password</c>; empty when it did not.</summary>
    private string _tickedTarget = string.Empty;
    private RdpLoginPage? _rdpLoginPage;
    private ModalDialog? _rdpLoginDialog;
    private RdpLoginRequest? _pendingRdpLogin;

    /// <summary>The login page that is open, kept so it can wait again (PLAN.md 7, tab groups).</summary>
    private RdpLoginRequest? _shownRdpLogin;
    private bool _rdpLoginSave;
    private Window? _rdpLoginWaitOwner;
    /// <summary><c>Gateway</c>: the RD Gateway's login, not the computer's.</summary>
    private sealed record RdpLoginRequest(SavedSession Session, string? Message, bool Save, bool Gateway);

    /// <summary>
    /// The gateway's password typed in the dialog (PLAN.md 3.13): it waits there while the computer's is asked, and goes
    /// once the desktop is there or the attempt has ended.
    /// </summary>
    private sealed record RdpGatewayLogin(string Target, ProtectedSecret Password, bool Save);
    private RdpGatewayLogin? _rdpGatewayLogin;
    private ModalDialog? _rdpHostKeyDialog;
    private RdpHostKeyRequest? _rdpHostKeyRequest;
    private Window? _rdpHostKeyWaitOwner;
    private sealed record RdpHostKeyRequest(HostKeyQuestion Question, ManualResetEventSlim Done);
    private ModalDialog? _rdpJumpLoginDialog;
    private RdpJumpLoginRequest? _rdpJumpLoginRequest;
    private bool _rdpJumpMayAsk;
    private Window? _rdpJumpLoginWaitOwner;
    private sealed record RdpJumpLoginRequest(JumpHost Jump, int Attempt, ManualResetEventSlim Done)
    {
        public string? Key { get; init; }

        /// <summary>The server's own words, for a keyboard-interactive question; null when the password method or a key asks.</summary>
        public string? Question { get; init; }
        public bool Echoed { get; init; }

        /// <summary>What the server refused before it asks this, in words; null when nothing was.</summary>
        public string? Refused { get; init; }

        /// <summary>What the server says above its question.</summary>
        public string Instruction { get; } = Jump.Auth.Instruction;

        public string? Answer { get; set; }
    }
    private LoginReuse? _loginReuse;
    private LoginReuse? _pendingReuse;
    private string _font = string.Empty;
    private int _fontSize;

    /// <summary>The terminal's scheme as its session has it; empty, and a word not known here, is the settings'.</summary>
    private string _terminalColours = string.Empty;

    /// <summary>A word not known here that filled the form: kept until a scheme is chosen.</summary>
    private string _unknownTerminalColours = string.Empty;

    /// <summary>Ctrl+plus/minus and Ctrl+wheel, in points on top of the tab's size; per tab, never saved.</summary>
    private int _zoom;
    private (string Family, int Size) _appliedFont;
    private ColorScheme _appliedScheme;
    private uint _columns = 120;
    private uint _rows = 40;
    private SavedSession? _linkedSession;
    private List<PortForward>? _tabForwards;

    /// <summary>
    /// The forwards saved in the form of a connected tab, with what the card
    /// changed since: the tab's set once the connection ends (PLAN.md 3.5).
    /// </summary>
    private List<PortForward>? _savedForwards;
    private readonly List<PortForward> _formForwards = [];
    private ForwardsCard? _editorCard;
    private SavedForwardsTarget? _editorTarget;
    private Action _editorBack = static () => { };
    private Action _editorDone = static () => { };
    private string _forwardsBaseline = string.Empty;
    private bool _forwardsBaselineSet;
    private string _titleUser = string.Empty;
    private string _titleHost = string.Empty;
    private string _titleName = string.Empty;
    private int _titlePort;
    private SessionLog? _log;

    /// <summary>Which log start is current; a stale one closes what it opened (vetting I-5).</summary>
    private int _logGeneration;

    /// <summary>The generation of the log being opened off the window's thread; 0 when none (vetting R45-2).</summary>
    private int _logOpening;

    /// <summary>1 while a bell item is queued for this tab (vetting I-6).</summary>
    private int _bellPending;
    private string _logFailure = string.Empty;

    /// <summary>The server tried to set the clipboard on this connection and was refused (PLAN.md 6).</summary>
    private bool _clipboardBlocked;
    private bool _logWanted;
    private bool _relayingPaste;
    private bool _leftOut;
    private bool _receivesInput;
    private bool _showsInputToggle;
    private int _inputToTabs;
    private string _terminalType = TerminalTypes.Default;
    private bool _openingSaved;
    private bool _usedSavedPassword;

    private Session? _session;

    /// <summary>The local program running in this tab, if any (PLAN.md 3.15).</summary>
    private LocalShell? _local;

    /// <summary>The tab was made for the drawer's local entry: it runs the local program (PLAN.md 3.15).</summary>
    private bool _localTab;

    /// <summary>The shell's first output, so AFTER LOGIN can wait for the prompt (PLAN.md 3.4).</summary>
    private TaskCompletionSource? _firstOutput;

    /// <summary>What this tab's next shell types after login, from the form or the saved session.</summary>
    private string _loginCommands = string.Empty;

    /// <summary>The running AFTER LOGIN sequence; a new shell or a closed tab cancels it.</summary>
    private CancellationTokenSource? _loginCommandsRun;
    private RdpView? _rdpView;
    private Session? _rdpTunnel;
    private Action<string>? _rdpTunnelLost;
    private string _rdpJumpName = string.Empty;
    private RdpTunnelFor? _rdpTunnelFor;
    private int _rdpConnectPort;
    private string _rdpVia = string.Empty;
    private bool _rdpCertificatePinned;
    private bool _rdpClipboard;
    private SavedSession? _rdpSession;

    /// <summary>What the tab last connected as, or tried to; null before that. The form may say the other protocol by now.</summary>
    private bool? _ranRdp;
    private bool? _ranRdpBeforeForm; // as Edit Session… opened the form: a Connect in it may have tried the other one

    /// <summary>This view's connection is in the taskbar's Recent list: one connection counts once.</summary>
    private bool _rdpRecorded;

    /// <summary>The ended RDP attempt's own message, for the card's text (not the status line's).</summary>
    private string _rdpEndReason = string.Empty;
    private bool _rdpEndFromControl;

    /// <summary>Takes the open certificate question away, unanswered: the attempt it belongs to has ended, or is cancelled.</summary>
    private Action? _dropRdpCertificateQuestion;

    /// <summary>The ended card's port check, cancelled by Reconnect, Edit Session…, a new connect and disposal.</summary>
    private CancellationTokenSource? _rdpCauseCheck;
    private string _sharedWith = string.Empty;
    private string _rdpConnectedStatus = string.Empty;
    private Brush _rdpConnectedBrush = Brushes.Gray;
    /// <summary>The tab's session wants its agent forwarded; the status line says what came of it, in Warn.</summary>
    private bool _agentWanted;
    private TerminalControl? _terminal;
    private HwndHost? _terminalHost;
    private IntPtr _terminalHwnd;
    private IDisposable? _scrollChangedSubscription;

    /// <summary>
    /// True while a queued <see cref="UpdateScrollHelp"/> is waiting to run: a
    /// burst of scroll changes then queues one update, not one per change, and
    /// the queued update reads the position that is current when it runs.
    /// </summary>
    private bool _scrollHelpQueued;
    private ThreadMessageEventHandler? _mouseFilter;

    // Mouse state for the terminal window (UI thread only).
    private int _buttonsDown; // the program saw these go down
    private int _ownButtons; // these went down for the app or the control
    private int _wheelTurned; // what the wheel has turned of its next whole notch, up above 0
    private int _wheelTurnedSideways; // the same of a turn sideways, right above 0
    private bool _rightPressShift;
    private (int Column, int Row) _lastMotionCell = (-1, -1);
    private bool _selectionGesture;
    private bool _rightPressTookSelection;
    // Generated Shift+click messages: only these pass through untouched.
    private readonly Queue<(int Message, IntPtr WParam, IntPtr LParam)> _pickMessages = new();
    private DispatcherTimer? _singleShiftClick;
    private int _gestureClicks;
    private bool _gestureDragged;
    private int _lastDownTime;
    private IntPtr _firstDownPoint;
    private IntPtr _lastDownPoint;
    private bool _lastGestureWasClick;
    private IntPtr _gestureStart;

    public SessionView()
    {
        InitializeComponent();
        FillColours();
        TerminalSurface.Background = ThemeBackgroundBrush(AppSettings.Current.ColorScheme); // until the terminal is made
        LiveForwards = new LiveForwardsTarget(this);
        _findTimer.Tick += (_, _) =>
        {
            _findTimer.Stop();
            RunFind(step: false, forward: false);
        };
        _findFollowTimer.Tick += (_, _) => FollowFindTick();
        _markingTimer.Tick += (_, _) => FollowMarking();
        _linkTipTimer.Tick += (_, _) => ShowLinkTip();
        Overlay.OnWindowsClose(PasteBox, () => PasteBox.IsOpen = false);
        _passingTimer.Tick += (_, _) => EndPassingWord();
        WindowsUserItem.Content = $"Windows user ({Environment.UserName})";
        FillTerminalColours();
        ShowDefaults();
        ApplyAuthVisibility(); // AuthCombo's first SelectionChanged runs before the rows below it exist
        ApplyProtocolVisibility();
        FontCombo.Items.Add(DefaultFontItem);
        if (!string.Equals(AppSettings.Current.TerminalFont, DefaultFontItem, StringComparison.Ordinal))
        {
            FontCombo.Items.Add(AppSettings.Current.TerminalFont);
        }

        FontCombo.DropDownOpened += (_, _) => FillFonts();

        _bridge.Resized += OnTerminalResized;
        _login = new LoginPrompt(_bridge.Show);
        _bridge.InputWithoutSession += OnInputWithoutSession;
        _bridge.ActivityArrived += OnActivityArrived;
        _bridge.TitleArrived += OnTitleArrived;
        _titleTimer.Tick += (_, _) => NextTitle();
        _bridge.Shown += () => _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, FollowFind);
        _bridge.BellRang += OnBellRang;
        _bridge.ClipboardBlocked += OnClipboardBlocked;
        _bridge.ServerSetsClipboard = AppSettings.Current.ServerSetsClipboard;
        _bridge.UserInput += OnUserInput;

        LoadRecent();
        RefreshKeys();
        KeyPathField.SelectedIndex = 0;
        TargetField.ItemsSource = _recent;
        TargetField.SelectionChanged += (_, _) =>
        {
            bool picked = TargetField.SelectedItem is not null; // typing selects nothing: the list has no text search
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => SplitTargetField(picked));
        };
        TargetField.DropDownOpened += (_, _) => ForgetPick(TargetField);
        FormFolder.DropDownOpened += (_, _) => ForgetPick(FormFolder);
        TargetField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => RenderFormForwards()));
        UserField.TextChanged += (_, _) => _formFilled = _formFilled with { User = _formLogin.User, AskUser = _formLogin.AskUser };
        TargetField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => AddressChanged()));
        PortField.TextChanged += (_, _) => AddressChanged();
        UserField.TextChanged += (_, _) => AddressChanged();
        UserModeCombo.SelectionChanged += (_, _) => AddressChanged();
        AuthCombo.SelectionChanged += (_, _) => MethodIsTheUsers();
        JumpCombo.SelectionChanged += (_, _) => UpdateHostKeyState(); // a certificate is pinned per jump host
        AuthCombo.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && AuthCombo.IsDropDownOpen)
            {
                MethodIsTheUsers();
            }
        };
        foreach (ComboBoxItem method in AuthCombo.Items)
        {
            // The method that is there already, picked again, changes no selection.
            method.PreviewMouseLeftButtonUp += (_, _) => MethodIsTheUsers();
        }

        KeyPathField.ItemsSource = _keys;
        KeyPathField.DropDownOpened += (_, _) => RefreshKeys();
        KeyChoices.WatchNewKey(KeyPathField, OpenNewKey);
        KeyPathField.SelectionChanged += (_, _) =>
        {
            if (_passphraseMode && ChosenKey(KeyPathField) != _passphraseChoice)
            {
                LeavePassphraseMode(); // the passphrase was for the key picked before
                ShowMessage(string.Empty, "Dim");
            }
        };
        ConnectScreen.Visibility = Visibility.Collapsed;
        TerminalCard.Visibility = Visibility.Collapsed;
        RdpCard.Visibility = Visibility.Collapsed;
        UpdateAgentForwardingState();
    }

    /// <summary>The entry picked before, whose text is no longer in the box, can be picked again: the same one twice is no change.</summary>
    private static void ForgetPick(ComboBox box)
    {
        string text = box.Text;
        if (box.SelectedItem is string picked && picked != text)
        {
            box.SelectedIndex = -1;
            box.Text = text;
        }
    }

    private void MethodIsTheUsers()
    {
        _formFilled = _formFilled with { Auth = _formLogin.Auth, KeyPath = _formLogin.KeyPath };
        if (!_openingSaved)
        {
            UpdatePasswordState(_linkedSession ?? new SavedSession(), resetSaveChoice: false);
            ApplyAuthVisibility();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The tab's saved session or target is now known, or changed: tabs.json should follow.</summary>
    public event Action? RecordChanged;

    /// <summary>A press landed on this shown tab while its group did not have the keyboard.</summary>
    internal event Action? KeyboardWanted;

    /// <summary>Edit Session… on a local tab: the window opens the local program's box (PLAN.md 3.15).</summary>
    public event Action? LocalEditRequested;

    public UIElement Element => this;

    /// <summary>A connected terminal asks before closing; an ended or pending one does not.</summary>
    public string? CloseQuestion => IsConnected ? $"close {TabTitle}?" : null;

    public string TabTitle
    {
        get => _tabTitle;
        private set
        {
            if (Set(ref _tabTitle, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TabAutomationName)));
                PillTitleChanged();
            }
        }
    }

    public string PillTitle =>
        _shellTitle.Length == 0 ? TabTitle : TabTitles.WithShellTitle(TabTitle, _titleUser, _titleHost, _shellTitle);

    public string? PillTip
    {
        get
        {
            if (_shellTitle.Length == 0)
            {
                return null;
            }

            string host = _titlePort == 22 ? _titleHost : Session.DisplayHost(_titleHost, _titlePort);
            return $"{TabTitle} · {_titleUser}@{host}\n{_shellTitle}";
        }
    }

    private void PillTitleChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillTitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillTip)));
    }

    public string BadgeText
    {
        get => _badgeText;
        private set => Set(ref _badgeText, value);
    }

    public Brush BadgeBrush
    {
        get => _badgeBrush;
        private set => Set(ref _badgeBrush, value);
    }

    public bool HasBadge
    {
        get => _hasBadge;
        private set => Set(ref _hasBadge, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (Set(ref _isActive, value))
            {
                if (!value)
                {
                    PasteBox.IsOpen = false;
                    ClearHover();
                    DeferRdpLogin();
                }
                else
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, ShowPendingRdpLogin);
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, ShowPendingRdpHostKey);
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, ShowPendingRdpJumpLogin);
                }

                // Watched, its output is seen as it arrives and raises nothing;
                // left, the next output lights it (PLAN.md 6 "Output path").
                ResetActivity();

                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillLook)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
            }
        }
    }

    /// <summary>
    /// Its group's front tab, so it is on screen (PLAN.md 7, tab groups).
    /// Becoming shown clears its marks, as becoming active does: a tab being
    /// looked at raises nothing. Gone behind, its next output lights it, whether
    /// or not it had the keyboard.
    /// </summary>
    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (!Set(ref _isShown, value))
            {
                return;
            }

            ResetActivity();
            if (value)
            {
                FollowFind();
                SayUnseenRefusal();
                LoginTurns.LookAgain();
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillLook)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
        }
    }

    /// <summary>The pill's look: "on" with the keyboard, "shown" without it, else "off".</summary>
    public string PillLook => IsActive ? "on" : IsShown ? "shown" : "off";

    public bool IsConnected => _life.Phase == TabPhase.Connected;

    /// <summary>True while a connect runs; a tab's first connect has no Edit Session….</summary>
    internal bool IsConnecting => _life.Phase == TabPhase.Connecting;

    /// <summary>The SSH terminal is showing, connected or after the connection was lost.</summary>
    internal bool TerminalShowing => _terminal is not null;

    /// <summary>Forwards can be changed while the SSH session is connected.</summary>
    internal bool CanEditForwards => IsConnected && TerminalShowing;

    /// <summary>The tab menu's Forwards… is only for a connected SSH tab.</summary>
    internal bool HasForwardsMenu => IsConnected && TerminalShowing && _sharedWith.Length == 0 && !IsLocal;

    /// <summary>True for a tab that adopted a shell on another tab's connection.</summary>
    internal bool IsSharedShell => _sharedWith.Length > 0;

    internal string SharedForwardsOwner => $"forwards belong to {_sharedWith}";

    /// <summary>The card's rows: the live set, or the tab's set with no session.</summary>
    internal IReadOnlyList<ForwardState> CardForwards =>
        IsConnected && _session is { } session
            ? session.Forwards
            : [.. (_tabForwards ?? []).Select(forward => new ForwardState(forward, ForwardStatus.NotConnected, string.Empty, null))];

    /// <summary>The server's name in the card's sentences: the connected host, else the form's.</summary>
    internal string ForwardsServer => _session?.Host is { Length: > 0 } host ? host : ForwardsServerName();

    /// <summary>
    /// True when something of the tab's set is not saved in its session (or, with no
    /// session, not in the form's first set). Not while a change is being saved.
    /// </summary>
    internal bool ForwardsDifferFromSaved =>
        _forwardsBaselineSet && _forwardsSaving == 0 && CurrentForwardsText != _forwardsBaseline;

    /// <summary>Save to Session is offered only for a tab opened from a saved session with unsaved changes.</summary>
    internal bool CanSaveForwards => _linkedSession is { Name.Length: > 0 } && ForwardsDifferFromSaved;

    /// <summary>Raised after the tab's forward set or a forward's state changes.</summary>
    internal event Action? TabForwardsChanged;

    /// <summary>The live tab as the Forwards card's target: one editor, this target.</summary>
    internal IForwardsTarget LiveForwards { get; }

    /// <summary>The one editor's live half: states, Open and Save to Session belong to the tab.</summary>
    private sealed class LiveForwardsTarget(SessionView view) : IForwardsTarget
    {
        public IReadOnlyList<ForwardState> Forwards => view.CardForwards;

        public string Server => view.ForwardsServer;

        public bool CanEdit => view.CanEditForwards;

        public bool IsLive => true;

        public bool CanSave => view.CanSaveForwards;

        public bool DiffersFromSaved => view.ForwardsDifferFromSaved;

        public event Action? Changed
        {
            add => view.TabForwardsChanged += value;
            remove => view.TabForwardsChanged -= value;
        }

        public Task<string?> AddAsync(PortForward forward) => view.AddForwardAsync(forward);

        public Task<bool> RemoveAsync(PortForward forward) => view.RemoveForwardAsync(forward);

        public Task<string?> SaveAsync() => view.SaveForwardsToSessionAsync();
    }

    /// <summary>The tab's set, or the one saved in its form that is its set once the connection ends.</summary>
    private string CurrentForwardsText =>
        string.Join('\n', (_savedForwards ?? _tabForwards ?? []).Select(forward => forward.ToLine()));

    /// <summary>
    /// Adds a forward to the live session, then to the tab's set and its saved
    /// session; null means it listens, saved or not.
    /// </summary>
    internal async Task<string?> AddForwardAsync(PortForward forward)
    {
        if (_session is not { } session)
        {
            return "not connected";
        }

        string? reason = await Task.Run(() => session.AddForward(forward));
        if (reason is null)
        {
            _tabForwards ??= [];
            if (_groupForwards.Contains(forward))
            {
                // Left to the first tab until now; this tab has it from here on.
                _groupForwards = [.. _groupForwards.Where(left => left != forward)];
                _ = _tabForwards.Remove(forward);
            }

            _tabForwards.Add(forward);
            if (_savedForwards is { Count: < PortForward.MaxForwards } saved && !saved.Contains(forward))
            {
                saved.Add(forward);
            }

            _ = SaveForwardChangeAsync(forward, added: true);
            RaiseForwardsChanged();
        }

        return reason;
    }

    /// <summary>Removes a forward from the live session, the tab's set and its saved session.</summary>
    internal async Task<bool> RemoveForwardAsync(PortForward forward)
    {
        Session? session = _session;
        bool removed = await Task.Run(() => session?.RemoveForward(forward) ?? false);
        if (removed)
        {
            _tabForwards?.Remove(forward);
            _savedForwards?.Remove(forward);
            _ = SaveForwardChangeAsync(forward, added: false);
            RaiseForwardsChanged();
        }

        return removed;
    }

    /// <summary>The card's changes on their way to sessions.json.</summary>
    private int _forwardsSaving;

    /// <summary>
    /// The writes of every tab's card, one after another in the order they were
    /// made: a forward added and removed at once must not end up saved.
    /// </summary>
    private static Task s_forwardWrites = Task.CompletedTask;

    /// <summary>
    /// Add and Remove in the card are saved at once (PLAN.md 3.5): only that one
    /// forward, since another tab of the session may have saved others meanwhile.
    /// A change that could not be saved leaves the card's note and Save to Session.
    /// </summary>
    private async Task SaveForwardChangeAsync(PortForward forward, bool added)
    {
        if (_linkedSession is not { Name.Length: > 0 } linked)
        {
            return;
        }

        string? error;
        _forwardsSaving++;
        try
        {
            error = await WriteForwardsAsync(linked.Name, text => WithForward(text, forward, added));
        }
        finally
        {
            _forwardsSaving--;
        }

        if (IsClosed)
        {
            return;
        }

        if (error is null)
        {
            // Not the file's whole list: what another tab saved there is not this tab's difference.
            _forwardsBaseline = WithForward(_forwardsBaseline, forward, added);
        }

        TabForwardsChanged?.Invoke();
    }

    /// <summary>The lines with one forward's line added, if it is not there, or taken out; the others as they are.</summary>
    private static string WithForward(string text, PortForward forward, bool added)
    {
        List<string> lines = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        int at = lines.FindIndex(line => PortForward.TryParse(line, out PortForward? there) && there == forward);
        if (added && at < 0)
        {
            lines.Add(forward.ToLine());
        }
        else if (!added && at >= 0)
        {
            lines.RemoveAt(at);
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Changes the forwards of the saved session <paramref name="name"/> as they
    /// are on disk by then, off the window's thread; every other session and
    /// field stays as on disk. The reason when it could not, else null.
    /// </summary>
    private static async Task<string?> WriteForwardsAsync(string name, Func<string, string> change)
    {
        Task<string?> write = s_forwardWrites.ContinueWith(
            _ => WriteForwards(name, change), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        s_forwardWrites = write;
        return await write;
    }

    /// <summary>The app exits: waits a moment for the card's changes that are not in the file yet.</summary>
    internal static void FinishForwardWrites() => Task.WaitAny([s_forwardWrites], TimeSpan.FromSeconds(2));

    private static string? WriteForwards(string name, Func<string, string> change)
    {
        try
        {
            var store = new SavedSessionStore();

            // Held from the read to the write: another window's save in between
            // would make this one refuse.
            using IDisposable held = AppFile.Sessions.Lock();
            SavedSessionLoadResult loaded = store.Load();
            if (loaded.Error is { Length: > 0 } problem)
            {
                return problem;
            }

            var sessions = loaded.Sessions.ToList();
            int index = sessions.FindIndex(session => string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return $"saved session {name} is gone";
            }

            string before = sessions[index].Forwards;
            string after = change(before);
            if (after != before)
            {
                sessions[index] = sessions[index] with { Forwards = after };
                store.Save(sessions);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"could not save: {ex.Message}";
        }
    }

    /// <summary>
    /// Writes the tab's set into its saved session, replacing only that
    /// session's forwards; every other session and field stays as on disk.
    /// </summary>
    internal async Task<string?> SaveForwardsToSessionAsync()
    {
        if (_linkedSession is not { Name.Length: > 0 } linked)
        {
            return "not linked to a saved session";
        }

        string text = CurrentForwardsText;
        if (await WriteForwardsAsync(linked.Name, _ => text) is { } error)
        {
            return error;
        }

        // Saving forwards does not change the colour: the pill keeps what it shows (vetting R126-2).
        SetLinkedSession(linked with { Forwards = text }, _colourName);
        RecordChanged?.Invoke();
        _forwardsBaseline = text;
        _forwardsBaselineSet = true;
        _formFilled = _formFilled with { Forwards = text };
        _ = _savedStore.LoadIfChanged();
        RaiseForwardsChanged();
        return null;
    }

    private void RaiseForwardsChanged()
    {
        SyncFormForwards();
        TabForwardsChanged?.Invoke();
        UpdateConnectedStatus();
    }

    /// <summary>
    /// The form shows the tab's current set, so a later Connect starts what it
    /// displays. A tab with no set of its own (a Duplicate on the first tab's
    /// connection) keeps the form's. The app put the set there: Save does not
    /// take it for an edit.
    /// </summary>
    private void SyncFormForwards()
    {
        if ((_savedForwards ?? _tabForwards) is null || CurrentForwardsText == FormForwardsText)
        {
            return;
        }

        SetFormForwards(CurrentForwardsText);
        _formFilled = _formFilled with { Forwards = FormForwardsText };
    }

    /// <summary>True when another open tab of the group has the forwards; a closed one's are taken by the first that asks.</summary>
    private bool GroupForwardsAreElsewhere()
    {
        if (_forwardsGroup is not { } group)
        {
            return false;
        }

        group.Owner ??= this;
        return !ReferenceEquals(group.Owner, this);
    }

    /// <summary>A connect with the form's forwards: they are this Duplicate's own from now on.</summary>
    private void LeaveForwardsGroup()
    {
        if (_forwardsGroup is { } group && !ReferenceEquals(group.Owner, this))
        {
            _forwardsGroup = null;
            _groupForwards = [];
        }
    }

    /// <summary>The connection ended or a new one starts: the forwards saved in the form meanwhile are the tab's set now.</summary>
    private void TakeSavedForwards()
    {
        if (_savedForwards is { } saved && _tabForwards is not null)
        {
            _tabForwards = saved;
        }

        _savedForwards = null;
    }

    /// <summary>
    /// The form's list from a saved value. Both callers pass what the store or
    /// the tab already validated; a value the parse refuses here is a bug, never
    /// a value to drop quietly (stage 4, Task 1).
    /// </summary>
    private void SetFormForwards(string text)
    {
        if (!PortForward.TryParseAll(text, out IReadOnlyList<PortForward> forwards, out string error))
        {
            throw new InvalidOperationException($"forwards were validated on load: {error}");
        }

        _formForwards.Clear();
        _formForwards.AddRange(forwards);
        RenderFormForwards();
    }

    /// <summary>The form's list: the rows, "none" and the exposure warning.</summary>
    private void RenderFormForwards()
    {
        if (FormForwardsList is null)
        {
            return;
        }

        string server = ForwardsServerName();
        FormForwardsList.Items.Clear();
        for (int i = 0; i < _formForwards.Count; i++)
        {
            _ = FormForwardsList.Items.Add(FormForwardRowElement(_formForwards[i], server, ruleAbove: i > 0));
        }

        FormForwardsNone.Visibility = _formForwards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        string[] exposed = [.. _formForwards
            .Where(forward => !PortForward.IsLoopback(forward.BindHost))
            .Select(forward => forward.Display)];
        ForwardsExposure.Text = exposed.Length == 0 ? string.Empty : $"exposed beyond this machine: {string.Join(", ", exposed)}";
        ForwardsExposure.Visibility = exposed.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>One form row: the sentence in 13 px Fg over the OpenSSH line in 11 px Dim.</summary>
    private FormForwardRow FormForwardRowElement(PortForward forward, string server, bool ruleAbove)
    {
        var row = new FormForwardRow
        {
            Margin = new Thickness(0, 0, 0, 6),
        };
        AutomationProperties.SetAutomationId(row, "FormForwardRow");
        if (ruleAbove)
        {
            row.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)FindResource("Line"),
                Margin = new Thickness(0, 0, 0, 6),
            });
        }

        row.Children.Add(new TextBlock
        {
            Text = forward.Describe(server),
            FontSize = 13,
            Foreground = (Brush)FindResource("Fg"),
            TextWrapping = TextWrapping.Wrap,
        });
        string line = forward.ToLine();
        row.Children.Add(new TextBlock
        {
            Text = line,
            FontSize = 11,
            Foreground = (Brush)FindResource("Dim"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });
        AutomationProperties.SetName(row, line);
        return row;
    }

    /// <summary>A stack panel has no automation element; a layout test reads each row's id and name.</summary>
    private sealed class FormForwardRow : StackPanel
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    /// <summary>The lines the form would save.</summary>
    private string FormForwardsText => string.Join('\n', _formForwards.Select(forward => forward.ToLine()));

    /// <summary>
    /// Edit Forwards…: the one editor as a page of the connection dialog, on a
    /// working copy of the form's list (UI redo design 9, stage 3).
    /// </summary>
    private void EditForwardsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dialog is not { } dialog || _editorCard is not null)
        {
            return;
        }

        var target = new SavedForwardsTarget(_formForwards, ForwardsServerName());
        var card = new ForwardsCard(target);
        _editorTarget = target;
        _editorCard = card;
        _editorBack = () => EndForwardsEditor(dialog, card, done: false);
        _editorDone = () => EndForwardsEditor(dialog, card, done: true);
        dialog.PageBackRequested += _editorBack;
        card.CloseRequested += _editorBack;
        card.DoneRequested += _editorDone;
        dialog.ShowPage(card, $"forwards · {FormTitle.Text}");
        card.Open();
    }

    /// <summary>Done takes the working list; Cancel and Escape go back with the form's list unchanged.</summary>
    private void EndForwardsEditor(ModalDialog dialog, ForwardsCard card, bool done)
    {
        if (!ReferenceEquals(_editorCard, card))
        {
            return;
        }

        if (done && _editorTarget is { } target)
        {
            _formForwards.Clear();
            _formForwards.AddRange(target.Lines);
            RenderFormForwards();
        }

        dialog.PageBackRequested -= _editorBack;
        card.CloseRequested -= _editorBack;
        card.DoneRequested -= _editorDone;
        _editorCard = null;
        _editorTarget = null;
        dialog.ShowForm();
        EditForwardsButton.Focus();
    }

    private static string CanonicalForwards(string text) =>
        PortForward.TryParseAll(text, out IReadOnlyList<PortForward> forwards, out _)
            ? string.Join('\n', forwards.Select(forward => forward.ToLine()))
            : text.Trim();

    /// <summary>The terminal has a selection the Copy item can take.</summary>
    internal bool TerminalHasSelection => _terminal is not null && TerminalNative.IsSelectionActive(_terminal);

    internal void CopySelectionFromMenu() => CopySelection("tab-menu");

    internal void PasteFromMenu() => Paste();

    /// <summary>Selects the whole buffer, history included, and gives the keyboard back.</summary>
    internal void SelectAllFromMenu()
    {
        if (_terminal is null)
        {
            return;
        }

        _ = TerminalCall(() => TerminalNative.SelectAll(_terminal));
        FocusTerminal();
    }

    // ---------------------------------------------------- mark text

    /// <summary>Mark Text: the terminal's text is marked with the keyboard until Enter copies it or Escape ends it (PLAN.md 6); again, it ends too.</summary>
    internal void MarkText()
    {
        if (_marking)
        {
            EndMarking();
            return;
        }

        if (_terminal is null || !TerminalCall(() => TerminalNative.MarkText(_terminal, on: true)))
        {
            return;
        }

        CloseFind(); // after it: the marking starts at find's current match
        _marking = true;
        _markingEndedBy = 0;
        StatusText.Visibility = Visibility.Collapsed;
        MarkingText.Visibility = Visibility.Visible;
        Live.Announce(MarkingText);
        _markingTimer.Start();
        FocusTerminal();
    }

    private void EndMarking()
    {
        if (!_marking)
        {
            return;
        }

        _marking = false;
        _markingTimer.Stop();
        Live.Announce(MarkingText, routine: true);
        MarkingText.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Visible;
        if (_terminal is not null)
        {
            _ = TerminalCall(() => TerminalNative.MarkText(_terminal, on: false));
        }
    }

    private void FollowMarking()
    {
        if (_terminal is null || !TerminalNative.MarkKey(_terminal).Marking)
        {
            EndMarking();
        }
    }

    /// <summary>
    /// A key pressed in the terminal while marking. False for a modifier and the window's keys, which do what they
    /// always do; any other goes no further, also one that found the marking just ended by the program.
    /// </summary>
    private bool MarkingKey(MSG msg)
    {
        int key = (int)(long)msg.wParam;
        if (IsModifierKey(key))
        {
            return false;
        }

        if (key == VkEscape || (key == VkReturn && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.None))
        {
            string? text = key == VkReturn ? TerminalNative.GetSelection(_terminal!) : null;
            if (CopyText(text, "marking"))
            {
                EndMarking();
                _markingEndedBy = key;
                if (key == VkReturn && string.IsNullOrEmpty(text))
                {
                    SayInPassing("no text was marked · nothing was copied"); // the place is drawn like a marked letter
                }
            }

            return true;
        }

        (bool marking, bool taken) = TerminalNative.MarkKey(_terminal!, key);
        if (!marking)
        {
            EndMarking();
            return true;
        }

        // Alt with a key is no text here (the control drops it), but may be Windows' (Alt+F4).
        return taken || (msg.message == WmKeyDown && !AppSettings.Current.KeyMap.IsEverywhere(key, Keyboard.Modifiers));
    }

    // ------------------------------------------------------------- find

    internal void OpenFind()
    {
        if (_terminal is null)
        {
            return;
        }

        // Marked text on one line is what to find, as in Windows Terminal. Read before the marking ends, which takes it away.
        string marked = (TerminalNative.GetSelection(_terminal) ?? string.Empty).TrimEnd();
        EndMarking();
        if (marked.Length > 0 && !marked.Contains('\n'))
        {
            FindField.Text = marked;
        }

        _findOpen = true;
        ShowFindDirection();
        StatusText.Visibility = Visibility.Collapsed;
        FindBar.Visibility = Visibility.Visible;
        FitStatusLinks();
        _ = FindField.Focus();
        FindField.SelectAll();
        if (FindField.Text.Trim().Length > 0)
        {
            RunFind(step: false, forward: false);
        }
        else
        {
            ClearFind();
        }
    }

    /// <summary>The arrow of the direction looks switched on, and has the key that goes on that way.</summary>
    private void ShowFindDirection()
    {
        KeyMap keys = AppSettings.Current.KeyMap;
        (string onward, string back) = (keys.Text(KeyCommand.FindNext), keys.Text(KeyCommand.FindPrevious));
        FindPrev.ToolTip = MainWindow.WithKey("older match", _findForward ? back : onward); // up the scrollback
        FindNext.ToolTip = MainWindow.WithKey("newer match", _findForward ? onward : back);
        FindPrev.Style = (Style)FindResource(_findForward ? "Button.Bar" : "Button.BarOn");
        FindNext.Style = (Style)FindResource(_findForward ? "Button.BarOn" : "Button.Bar");
    }

    private void CloseFind()
    {
        if (!_findOpen)
        {
            return;
        }

        _findOpen = false;
        ClearFind();
        FindBar.Visibility = Visibility.Collapsed;
        FitStatusLinks();
        StatusText.Visibility = Visibility.Visible;
        FocusTerminal();
    }

    /// <summary>No word to find: no highlight, no count, no marks, and nothing follows the output.</summary>
    private void ClearFind()
    {
        _findTimer.Stop();
        _findFollowTimer.Stop();
        _bridge.WatchShown = false;
        if (_terminal is not null)
        {
            _ = TerminalCall(() => TerminalNative.ClearFind(_terminal));
        }

        FindResult.Text = string.Empty;
        FindMarks.Clear();
    }

    /// <summary>
    /// Runs one of the terminal's own find or select-all calls. They turn the
    /// control's HRESULT into an exception, which used to reach the dispatcher
    /// and end the app; a failure is reported in the bar or ignored (V21).
    /// </summary>
    private static bool TerminalCall(Action call)
    {
        try
        {
            call();
            return true;
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private void RunFind(bool step, bool forward, bool scroll = true)
    {
        if (!_findOpen || _terminal is null)
        {
            return;
        }

        string text = FindField.Text;
        if (text.Length == 0)
        {
            ClearFind();
            return;
        }

        // One press is one search, as in the viewer's bar: what was just typed, or else the next match of it.
        if (_findTimer.IsEnabled)
        {
            _findTimer.Stop();
            step = forward = false;
        }

        _bridge.WatchShown = true; // before the search: what is printed after it is told
        (int total, int current, FindAnswer answer) = (0, 0, FindAnswer.Found);
        int[] rows = [];
        bool searched = TerminalCall(() =>
        {
            (total, current, answer) = TerminalNative.Find(
                _terminal, text, forward, caseSensitive: FindCaseToggle.IsChecked == true, pattern: FindPatternToggle.IsChecked == true, step, scroll);
            rows = total > 0 ? TerminalNative.FindRows(_terminal) : [];
        });
        string? problem = !searched ? "find failed"
            : answer == FindAnswer.Invalid ? "invalid"
            : answer == FindAnswer.TooSlow ? "too slow"
            : total == 0 ? "no match"
            : null;
        FindResult.Foreground = (Brush)FindResource(problem is null ? "Dim" : "Bad");
        FindResult.Text = problem ?? $"{total - current} of {total}"; // from the newest, whichever way the step went
        FindMarks.Show(rows, TerminalNative.ScrollRows(_terminal), TerminalScheme);
    }

    /// <summary>
    /// The text the matches stand in changed (output, a reset, the alternate
    /// screen, a new size), or the tab is on screen again: search again soon.
    /// </summary>
    private void FollowFind()
    {
        if (_findOpen && FindField.Text.Length > 0)
        {
            _findTextChanged = true;
            _findFollowTimer.Start(); // a running one goes on: its next tick looks
        }
    }

    /// <summary>
    /// Searches again, without moving the view, once nothing was printed for
    /// 100 ms, or once a second while output does not pause. The search holds the
    /// terminal's lock, so output and this thread wait for it (up to 30 ms with
    /// 10,000 lines, 90 with 32,000): the next one comes at the soonest after
    /// twenty times as long.
    /// </summary>
    private void FollowFindTick()
    {
        if (!IsShown)
        {
            _findFollowTimer.Stop(); // nobody sees it; IsShown starts it again
            return;
        }

        bool printing = _findTextChanged;
        _findTextChanged = false;
        TimeSpan since = Stopwatch.GetElapsedTime(_findFollowed);
        if (_findTimer.IsEnabled || since < 20 * _findFollowCost || (printing && since < TimeSpan.FromSeconds(1)))
        {
            _bridge.WatchShown = true;
            return;
        }

        _findFollowTimer.Stop();
        long from = Stopwatch.GetTimestamp();
        RunFind(step: false, forward: false, scroll: false);
        _findFollowed = Stopwatch.GetTimestamp();
        _findFollowCost = Stopwatch.GetElapsedTime(from, _findFollowed);
    }

    private void FindField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_findOpen)
        {
            return;
        }

        if (FindField.Text.Length == 0)
        {
            ClearFind();
            return;
        }

        _findTimer.Stop();
        _findTimer.Start();
    }

    private void FindBar_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseFind();
            return;
        }

        // Alt+C toggles the case option and Alt+R the pattern while the bar has the
        // keyboard (PLAN.md 5); WPF reports an Alt chord's key as Key.System.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.C or Key.R && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            ToggleButton toggle = key == Key.C ? FindCaseToggle : FindPatternToggle;
            toggle.IsChecked = toggle.IsChecked != true;
            return;
        }

        // Find next goes on the last arrow's way, up the scrollback at first; find previous the other.
        // Only from the field: Enter on a focused bar button still presses it (D31).
        if (!FindField.IsKeyboardFocusWithin)
        {
            return;
        }

        KeyMap keys = AppSettings.Current.KeyMap;
        if (keys.Matches(KeyCommand.FindNext, e) || keys.Matches(KeyCommand.FindPrevious, e))
        {
            e.Handled = true;
            RunFind(step: true, forward: keys.Matches(KeyCommand.FindNext, e) == _findForward);
        }
    }

    /// <summary>The case and pattern toggles re-run the current search, as typing does (PLAN.md 5).</summary>
    private void FindToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_findOpen || FindField.Text.Length == 0)
        {
            return;
        }

        _findTimer.Stop();
        RunFind(step: false, forward: false);
    }

    // The arrows go the way they point, and Enter goes on that way.
    private void FindPrev_Click(object sender, RoutedEventArgs e) => FindArrow(forward: false);

    private void FindNext_Click(object sender, RoutedEventArgs e) => FindArrow(forward: true);

    private void FindArrow(bool forward)
    {
        _findForward = forward;
        ShowFindDirection();
        RunFind(step: true, forward);
    }

    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFind();

    /// <summary>
    /// A keyboard-interactive question in this tab's terminal: the connection
    /// dialog steps aside, the terminal takes the keyboard when this tab is
    /// active, and the question's own timer ends it. A timer timeout is a
    /// <see cref="TimeoutException"/>; Cancel/Escape returns null.
    /// </summary>
    private string? AskTimed(string text, bool hidden, CancellationToken connectToken)
    {
        SuspendDialogForPrompt();
        FocusTerminalOnUi();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(connectToken);
        timer.CancelAfter(TimeSpan.FromSeconds(LoginPrompt.TimeoutSeconds));
        try
        {
            string? answer = AskLogin(TerminalQuestion(text), hidden, timer.Token, serversWords: true);
            if (answer is null && timer.IsCancellationRequested && !connectToken.IsCancellationRequested)
            {
                throw new TimeoutException();
            }

            return answer;
        }
        finally
        {
            ResumeDialogAfterPrompt();
        }
    }

    private void FocusTerminalOnUi()
    {
        if (IsClosed)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            FocusTerminalByItself();
            return;
        }

        InvokeUnlessClosing(FocusTerminalByItself);
    }

    /// <summary>Runs it on the window's thread for the connect's thread, which goes on when the app is ending.</summary>
    private void InvokeUnlessClosing(Action action)
    {
        try
        {
            Dispatcher.Invoke(action);
        }
        catch (TaskCanceledException)
        {
            // The window is closing.
        }
    }

    /// <summary>A command-line target that cannot be used shows in this tab's form.</summary>
    internal void ShowStartupError(string text) => EndWithoutDialog(text);

    /// <summary>The terminal shows its history: the alternate screen has none, and there the scroll keys are the program's.</summary>
    internal bool CanScrollHistory => _terminal is not null && !_bridge.Modes.AlternateScreen;

    /// <summary>Moves the view a page up or down the history (PLAN.md 6).</summary>
    internal void ScrollPage(bool up)
    {
        if (CanScrollHistory)
        {
            TerminalNative.ScrollPage(_terminal!, up);
        }
    }

    /// <summary>Repairs a garbled screen and empties the scrollback; nothing goes to the server.</summary>
    internal void ResetScreen()
    {
        if (_terminal is null)
        {
            return;
        }

        _bridge.Reset();
        SayInPassing("screen reset", OkBrush); // then why the tab ended, or its connection, again
        FocusTerminal();
    }

    /// <summary>New normal-screen output arrived while this tab was not active.</summary>
    public bool HasActivity
    {
        get => _hasActivity;
        private set
        {
            if (Set(ref _hasActivity, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
            }
        }
    }

    /// <summary>The mark is for a connected SSH tab; RDP and every other state show their word.</summary>
    public bool ShowsActivityMark => IsConnected && _rdpView is null;

    /// <summary>A bell rang while this tab was not active; looking at the tab clears it.</summary>
    public bool HasBell
    {
        get => _hasBell;
        private set
        {
            if (Set(ref _hasBell, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
            }
        }
    }

    /// <summary>The bell mark shows on a background connected SSH tab that rang.</summary>
    public bool ShowsBellMark => ShowsActivityMark && HasBell && !IsShown && !ShowsAsksMark && !ServerSilent;

    /// <summary>The tab's server has not answered for a while: the activity mark is a Warn "?" until it does (PLAN.md 7).</summary>
    public bool ServerSilent
    {
        get => _serverSilent;
        private set
        {
            if (Set(ref _serverSilent, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
            }
        }
    }

    /// <summary>The tab asks: a Warn "!" in the mark's slot, over the other marks, and no badge (PLAN.md 7).</summary>
    public bool ShowsAsksMark => _stateWord == "asks";

    public bool ShowsFailedMark => false;

    private string _colourName = string.Empty;

    public string ColourName => IsOneOff ? string.Empty : _colourName;

    public System.Windows.Media.Brush? ColourBrush => SessionColours.BrushFor(ColourName);

    public bool HasColour => ColourName.Length > 0;

    /// <summary>
    /// The tab is connected to another host or port than its session's (Connect with
    /// unsaved edits): it is titled as a typed target (PLAN.md 3.1).
    /// </summary>
    private bool IsOneOff =>
        _linkedSession is { Name.Length: > 0 } linked && _titleHost.Length > 0 && !IsAt(linked, _titleHost, _titlePort);

    private static bool IsAt(SavedSession session, string host, int port) =>
        session.Port == port && string.Equals(session.Host.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>One place that links a tab to a saved session, and tells its pill the colour it has on screen.</summary>
    private void SetLinkedSession(SavedSession? session, string? colourOnScreen = null)
    {
        _linkedSession = session;
        _colourName = session is null ? string.Empty : colourOnScreen ?? _savedStore.ColourOf(session);
        RefreshTitle();
    }

    /// <summary>The sessions file or a folder's colour changed: take the colour of the read the caller made.</summary>
    public void RefreshColour(SavedSessionLoadResult current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (_linkedSession is not { Name.Length: > 0 } linked)
        {
            return;
        }

        SavedSession? fresh = current.Sessions.FirstOrDefault(session => string.Equals(session.Name, linked.Name, StringComparison.OrdinalIgnoreCase));

        // A session renamed or deleted meanwhile keeps the tab's link, coloured
        // as the read in hand says, not as this tab's own older read (vetting R126-2).
        string freshColour = fresh is not null
            ? fresh.Colour.Length > 0
                ? fresh.Colour
                : current.FolderColours.TryGetValue(fresh.Folder, out string? folderColour) ? folderColour : string.Empty
            : linked.Colour.Length > 0
                ? linked.Colour
                : current.FolderColours.TryGetValue(linked.Folder.Trim(), out string? linkedFolderColour) ? linkedFolderColour : string.Empty;
        SetLinkedSession(fresh ?? linked, freshColour);
        if (fresh is { Protocol: SessionProtocol.Ssh })
        {
            FollowTerminalColours(fresh.TerminalColours);
        }
    }

    /// <summary>
    /// The session was saved with other terminal colours, in another tab or by
    /// the drawer: this tab shows them at once, and its form has them for the
    /// next connect. Others chosen in this tab and not saved stay.
    /// </summary>
    private void FollowTerminalColours(string colours)
    {
        string before = _formFilled.TerminalColours;
        if (string.Equals(before, colours, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _formFilled = _formFilled with { TerminalColours = colours };
        if (_formSnapshot is { } snapshot)
        {
            _formSnapshot = snapshot with
            {
                Form = snapshot.Form.TerminalColours == before ? snapshot.Form with { TerminalColours = colours } : snapshot.Form,
                Filled = (snapshot.Filled.Form with { TerminalColours = colours }, snapshot.Filled.Login),
            };
        }

        if (FormTerminalColours() == before)
        {
            ShowTerminalColours(colours);
        }

        if (_terminalColours == before)
        {
            UseTerminalColours(colours);
        }
    }

    private void FillColours()
    {
        AddColour(string.Empty);
        foreach (string name in SessionColours.Names)
        {
            AddColour(name);
        }

        void AddColour(string name)
        {
            var item = new ComboBoxItem { Content = ColourItem(name), Tag = name };
            System.Windows.Automation.AutomationProperties.SetName(item, name.Length == 0 ? "none" : name);
            _ = FormColour.Items.Add(item);
        }

        static StackPanel ColourItem(string name)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = SessionColours.BrushFor(name),
                Visibility = name.Length == 0 ? Visibility.Hidden : Visibility.Visible,
            });
            row.Children.Add(new TextBlock { Text = name.Length == 0 ? "none" : name, VerticalAlignment = VerticalAlignment.Center });
            return row;
        }
    }

    /// <summary>The activity mark is hidden while the bell mark takes its 10 px slot.</summary>
    public bool ShowsActivityMarkNow => ShowsActivityMark && !ShowsBellMark && !ShowsAsksMark;

    /// <summary>The area a bell's flash covers: the terminal's own surface.</summary>
    internal FrameworkElement BellArea => TerminalHost;

    /// <summary>
    /// This tab's question state (PLAN.md 7): "" when none, "question open"
    /// when its question is on the card, "question waiting" when another
    /// question is on screen first.
    /// </summary>
    public string PillQuestion
    {
        get => _pillQuestion;
        set
        {
            if (Set(ref _pillQuestion, value))
            {
                ShowsQuestionMark = value == "question waiting";
            }
        }
    }

    /// <summary>True while this tab's question waits behind the one on screen.</summary>
    public bool ShowsQuestionMark
    {
        get => _showsQuestionMark;
        private set => Set(ref _showsQuestionMark, value);
    }

    /// <summary>The pill's UI Automation status (PLAN.md 7): on/shown/off, a state word, then the mark.</summary>
    public string PillStatus
    {
        get
        {
            string status = PillLook;
            if (_stateWord.Length > 0)
            {
                status += $" · {_stateWord}";
            }

            if (ServerSilent)
            {
                status += " · no answer";
            }
            else if (!IsShown && HasBell)
            {
                status += " · bell";
            }
            else if (!IsShown && HasActivity)
            {
                status += " · new output";
            }

            return status;
        }
    }

    /// <summary>An ended tab: it tries nothing by itself any more, and its form is closed.</summary>
    internal bool IsEnded => _life.Phase == TabPhase.Ended && !IsFormShown;

    public string TabAutomationName => $"{TabTitle} tab";

    /// <summary>
    /// The target whose saved password this tab may use: only a linked
    /// password session's, while the form still has that session's target.
    /// </summary>
    private string? SavedPasswordTarget()
    {
        if (_linkedSession is not { Auth: SavedSessionAuth.Password, Name.Length: > 0 } linked ||
            !TryFormTarget(out string target, out _, split: false))
        {
            return null;
        }

        if (linked.Protocol == SessionProtocol.Rdp)
        {
            return SavedRdpPasswordTarget(FormAsItStands(linked.Name));
        }

        return string.Equals(target, linked.Target, StringComparison.OrdinalIgnoreCase) ? linked.Target : null;
    }

    /// <summary>
    /// The credential target whose saved password this tab may use for an RDP
    /// connect: only the linked password session's, and only while
    /// <paramref name="session"/>, the form, still has that session's user
    /// (domain included), host and port, through the same jump host.
    /// </summary>
    private string? SavedRdpPasswordTarget(SavedSession session)
    {
        if (_linkedSession is not { Protocol: SessionProtocol.Rdp, Auth: SavedSessionAuth.Password, Name.Length: > 0 } linked)
        {
            return null;
        }

        string target = CredentialTargetOf(linked);
        return string.Equals(CredentialTargetOf(session), target, StringComparison.OrdinalIgnoreCase) ? target : null;
    }

    /// <summary>The user <see cref="SavedRdpPasswordTarget"/> is for at this address, whoever logs in; null when it has none.</summary>
    private string? SavedRdpPasswordUser(SavedSession session) =>
        _linkedSession is { User.Length: > 0 } linked && SavedRdpPasswordTarget(session with { User = linked.User }) is not null ? linked.User : null;

    private string CredentialTargetOf(SavedSession session) => SavedPasswords.CredentialTargetOf(session, _savedSessions);

    /// <summary>
    /// Whether the linked remote desktop, as its file has it now, still looks for its password under this name. A file
    /// that cannot be read just now says nothing against it.
    /// </summary>
    private bool IsStillSavedAs(string target)
    {
        SavedSessionLoadResult now = _savedStore.Read();
        return target.Length > 0 && (now.Error is not null ||
            (now.Sessions.FirstOrDefault(item => string.Equals(item.Name, _linkedSession?.Name, StringComparison.OrdinalIgnoreCase))
                is { Protocol: SessionProtocol.Rdp, Auth: SavedSessionAuth.Password } saved &&
            string.Equals(SavedPasswords.CredentialTargetOf(saved, now.Sessions), target, StringComparison.OrdinalIgnoreCase)));
    }

    public void FocusTarget()
    {
        TargetField.Focus();
    }

    /// <summary>
    /// The keys on a share this tab may open, as they are opened: Open holds for
    /// the tab, so a reconnect with nobody there does not wait for an answer.
    /// </summary>
    private readonly HashSet<string> _openedShareKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// PLAN.md 2.3 for every key a connect opens, its jump hosts' too (review
    /// F011): a device path is refused, a network share is opened only when the
    /// user says so. False (with the message shown) when the connect must stop.
    /// </summary>
    private async Task<bool> KeyPathsAllowedAsync(AuthRequest? target, JumpHost? jump)
    {
        var paths = new List<string>();
        if (target is { Kind: AuthKind.Key, KeyPath.Length: > 0 })
        {
            paths.Add(target.KeyPath);
        }

        for (JumpHost? hop = jump; hop is not null; hop = hop.Via)
        {
            if (hop.Auth is { Kind: AuthKind.Key, KeyPath.Length: > 0 })
            {
                paths.Add(hop.Auth.KeyPath);
            }
        }

        foreach (string keyPath in paths)
        {
            PathKind kind = Session.KindOfKey(keyPath, out string path);
            if (kind == PathKind.Device)
            {
                ShowMessage($"key path not supported: {path}", "Bad");
                return false;
            }

            // The question is part of the attempt: Connect is out of reach while
            // it waits, and a cancelled answer leaves the tab connectable (V7).
            BeginConnect();
            if (kind == PathKind.Network && !_openedShareKeys.Contains(path))
            {
                if (!await AskNetworkKeyAsync(path))
                {
                    ShowMessage("connect cancelled", "Dim");
                    return false;
                }

                _ = _openedShareKeys.Add(path);
            }
        }

        return true;
    }

    /// <summary>A network key is opened only when the user says so; Cancel is the default.</summary>
    private Task<bool> AskNetworkKeyAsync(string path)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return Task.FromResult(false);
        }

        SuspendDialogForPrompt();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(bool opened)
        {
            ResumeDialogAfterPrompt();
            answer.TrySetResult(opened);
        }

        if (!window.Ask(
                $"{TabTitle}: the key is on a network share ({path}) · open it?",
                "Open",
                () => Done(true),
                () => Done(false),
                near: this,
                source: QuestionSource.App))
        {
            // The same question is already waiting for this tab: it answers for
            // both, so this attempt ends now instead of waiting for ever (V7).
            Done(false);
        }

        return answer.Task;
    }

    /// <summary>The waiting field keeps the keyboard; otherwise Connect gets it.</summary>
    private void AfterFailure()
    {
        if (_askedField is { } field && FocusAsked(field))
        {
            return;
        }

        _ = ConnectButton.Focus();
    }

    /// <summary>
    /// Puts the cursor in a field the app is asking the user to fill (a
    /// password, passphrase or user name). Deferred to input priority: the
    /// connect screen may still be hidden behind the terminal, or a queued
    /// <see cref="RefreshFocus"/> may be about to move focus to the target,
    /// and WPF cannot focus a control that is not shown.
    /// </summary>
    private void AskIn(Control field)
    {
        _askedField = field;
        if (_stateWord.Length == 0)
        {
            SetBadge("asks", WarnBrush);
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsClosed || !IsActive || IsConnected || IsConnecting || !ReferenceEquals(_askedField, field))
            {
                return;
            }

            FocusAsked(field);
        });
    }

    private static bool FocusAsked(Control field)
    {
        if (!field.IsVisible || !field.IsEnabled)
        {
            return false;
        }

        field.Focus();
        _ = Keyboard.Focus(field);
        return true;
    }

    /// <summary>
    /// What Duplicate tab copies: the form, keeping the saved session's name
    /// (so its saved password applies) while the target is unchanged. Null
    /// when the form has no valid connection.
    /// </summary>
    public (SavedSession? Settings, LoginReuse? Reuse) DuplicateSettings()
    {
        if (!TryReadForm("tab", out SavedSession session, out _))
        {
            // As in ShowForm: a user with an @ cannot be saved, but it connects.
            if (FormIsRdp || !TryFormTarget(out _, out _))
            {
                return (null, null);
            }

            session = FormAsItStands("tab");
        }

        if (session.Protocol == SessionProtocol.Rdp)
        {
            // A copy asks for the rdp password again; the saved one is per session.
            return (session with { Name = string.Empty }, null);
        }

        if (_tabForwards is { } tabForwards)
        {
            // The copy starts with the tab's live set, not the saved session's.
            session = session with { Forwards = string.Join('\n', tabForwards.Select(forward => forward.ToLine())) };
        }

        bool same = _linkedSession is { } linked &&
            string.Equals(linked.Target, session.Target, StringComparison.OrdinalIgnoreCase);
        session = session with { Name = same ? _linkedSession!.Name : string.Empty };

        // What was edited in this form and not saved is an edit in the copy's too.
        SavedSession filled = session.Forwards == FormForwardsText ? _formFilled : _formFilled with { Forwards = session.Forwards };
        _forwardsGroup ??= new ForwardsGroup { Owner = this };
        s_copied.Add(session, new CopiedTab(filled, _formLogin, _forwardsGroup));
        return (session, _loginReuse);
    }

    /// <summary>A connected SSH tab can give Duplicate a second shell on its connection; a shared tab falls back.</summary>
    // A shared tab shares too: every tab on the connection can open one more
    // shell, so a copy of a copy never logs in again (login-prompts goal 11).
    internal bool CanShareShell => !IsRdp && IsConnected && _session is { IsConnected: true };

    internal async Task<(Session? Shared, string? Refusal)> TryShareShellAsync()
    {
        if (!CanShareShell || _session is not { } session)
        {
            return (null, "not connected");
        }

        // Only the channel work runs off the UI thread (A-10/D-2): the members
        // above are read here, on the UI thread.
        uint columns = _columns;
        uint rows = _rows;
        return await Task.Run(() =>
        {
            Session? shared = session.OpenSharedShell(columns, rows, out string? refusal);
            return (shared, refusal);
        }).ConfigureAwait(true);
    }

    /// <summary>A Duplicate on the shared connection: its own terminal, no login.</summary>
    internal void AdoptSharedShell(Session shared, string firstTitle, LoginReuse? reuse, SavedSession? settings, TypedSecretKind typedSecret)
    {
        ArgumentNullException.ThrowIfNull(shared);
        _sharedWith = firstTitle;
        // The window's record marks a Duplicate: it now shares a connection.
        RecordChanged?.Invoke();
        // The copy's form holds the original's settings, as a Duplicate's
        // does: its own Duplicate, Reconnect and Edit Session need them.
        if (settings is not null)
        {
            ApplySavedSession(settings);
            _rdpSession = settings.Protocol == SessionProtocol.Rdp ? settings : null; // saved as rdp since: Reconnect connects that
            if (settings.Name.Length == 0)
            {
                SetLinkedSession(null);
                RecordChanged?.Invoke();
            }

            if (s_copied.TryGetValue(settings, out CopiedTab? from))
            {
                _forwardsGroup = from.Group;
                _groupForwards = [.. _formForwards];
                _tabForwards = [.. _formForwards];
            }
        }

        // The copy keeps what logged its connection on, in memory, so its own
        // Duplicate never asks even when it must fall back to a new connection.
        _loginReuse?.Dispose();
        _loginReuse = reuse?.Copy();
        _session = shared;
        _ranRdp = false;
        // The copy's sign question is registered on the connection: the one
        // agent handler asks the newest live tab, not the first one forever
        // (A-9).
        shared.AgentSignQuestion = question => AskAgentSign(shared, question);
        // A copy takes the original's own typed-secret rule, not the shared
        // session's stored password (T-1): a saved-password original retries
        // alone; a typed jump/proxy secret keeps asking.
        _typedSecret = typedSecret;
        shared.AgentSignatureUsed += OnAgentSignatureUsed;
        shared.ChannelRefused += OnChannelRefused;
        shared.SharedLeft += OnSharedLeft;
        _loginCommands = settings?.LoginCommands ?? string.Empty;

        // What a connect takes from the form, the copy takes too: its font, its
        // colours, its log and the X11 line on its status (review F102).
        _font = FormFont();
        _fontSize = FormFontSize();
        UseTerminalColours(FormTerminalColours());
        _logWanted = LogCheck.IsChecked == true;
        _x11Asked = (settings ?? new SavedSession()).OptionsWith(AppSettings.Current).X11;
        _agentWanted = ForwardAgentCheck.IsChecked == true;
        ApplyTerminalFont();
        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(_logWanted);
        shared.DataReceived += _bridge.Output;
        shared.DataReceived += NoteShellFirstOutput;
        shared.Closed += reason => OnSessionClosed(shared, reason);
        shared.ShellEndedAtOnce += OnShellEndedAtOnce;
        shared.Backlog.Full += OnBacklogFull;
        _bridge.Shell = shared;
        // The shell has waited for these subscriptions: start its reader now (A-11).
        shared.StartSharedShell();
        SendSize(shared);
        _life.Paused(); // a connect from the copy's own form may have failed while the shell was on its way
        _life.Connected();
        HasConnected = true;
        StartLatencyTimer();
        ShowPhase();
        ClearBadge();
        ShowMessage(string.Empty, "Dim");
        SetTitleParts(shared.User, shared.Host, shared.Port);
        _clipboardBlocked = false;
        StartLogIfWanted();
        UpdateConnectedStatus();
        NoteMissingShell(shared);
        StartLoginCommands(shared, _loginCommands);
        // The view was added and selected a moment ago; showing the terminal
        // before its first layout leaves the native control hidden.
        UpdateLayout();
        HideForm();
        FocusTerminal();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (IsClosed)
            {
                return;
            }

            UpdateLayout();
            HideForm();
            FocusTerminal();
        });
    }

    /// <summary>The server refused another shell: the copy connected anew, and says so.</summary>
    internal void ShowSharedFallback(string reason)
    {
        if (IsConnected) // else the line says why that one failed
        {
            SetStatus($"new connection: {reason}", WarnBrush);
        }
    }

    /// <summary>A diagnostic line when a shared copy cannot adopt its shell.</summary>
    internal void ShowSharedFailure(string message) => ShowMessage($"shared copy failed: {message}", "Bad");

    /// <summary>An account without a shell (PLAN.md 3.16): the terminal, which has at most what the shell printed as it ended, says why.</summary>
    private void NoteMissingShell(Session session)
    {
        if (!session.HasShell && !session.MissingShellNoted)
        {
            session.MissingShellNoted = true;
            if (session.ShellFailedAtOnce)
            {
                ResetTerminalModes(); // it may have printed some
            }

            ShowNotice(session.ShellFailedAtOnce
                ? "\r\n[the server ended the shell at once · the tab's menu has Files (SFTP) and Reconnect]\r\n"
                : "[the server gives this account no shell · Files (SFTP) in the tab's menu may work]\r\n");
        }
    }

    /// <summary>
    /// The server ended the shell at once and the connection goes on: the tab is one whose account has no shell
    /// (PLAN.md 3.16). A tab that is still connecting sees that itself when it takes its session.
    /// </summary>
    private void OnShellEndedAtOnce() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (IsClosed || IsConnecting || _session is not { HasShell: false } session)
        {
            return;
        }

        _loginCommandsRun?.Cancel();
        StopLog(update: false);
        NoteMissingShell(session);
        UpdateConnectedStatus();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasShell))); // the window's input to all tabs
    });

    /// <summary>
    /// A shell of this tab started: its AFTER LOGIN lines are typed once the
    /// shell has printed something (or 2 s after it started, for a slow login
    /// banner), one at a time, 200 ms apart, queued like typed keys
    /// (PLAN.md 3.4). The first waits 200 ms too: a server that gives no shell
    /// prints that and has ended it by then (3.16). Once per shell.
    /// </summary>
    private void StartLoginCommands(Session session, string commands)
    {
        if (!session.HasShell || !SavedSession.TryParseLoginCommands(commands, out IReadOnlyList<string> lines, out _) || lines.Count == 0)
        {
            return;
        }

        _loginCommandsRun?.Cancel();
        var run = new CancellationTokenSource();
        _loginCommandsRun = run;
        Task firstOutput = _firstOutput?.Task ?? Task.CompletedTask;
        _ = Task.Run(async () =>
        {
            try
            {
                using var window = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                Task fallback = Task.Delay(TimeSpan.FromSeconds(2), window.Token);
                await Task.WhenAny(firstOutput, fallback).ConfigureAwait(false);
                window.Cancel();
                for (int i = 0; i < lines.Count && !run.Token.IsCancellationRequested; i++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), run.Token).ConfigureAwait(false);
                    session.Write(System.Text.Encoding.UTF8.GetBytes(lines[i] + "\r"), takeOwnership: true);
                }
            }
            catch (OperationCanceledException)
            {
                // The tab closed, or a new shell replaced this one.
            }
            catch (ObjectDisposedException)
            {
                // The session went away while the lines were waiting.
            }
        });
    }

    /// <summary>The shell printed: AFTER LOGIN need not wait out its 2 s window.</summary>
    private void NoteShellFirstOutput(ReadOnlySpan<byte> data) => _firstOutput?.TrySetResult();

    /// <summary>The first tab's status counts its shared copies again.</summary>
    internal void RefreshSharedStatus() => UpdateConnectedStatus();

    /// <summary>Another tab on the connection closed: this one no longer says it is shared with it.</summary>
    private void OnSharedLeft() => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (!IsClosed && IsConnected)
        {
            UpdateConnectedStatus(keepPassingWord: true);
        }
    });

    /// <summary>Whether the live connection is to the server a file tab's files are of.</summary>
    internal bool IsOnServerOf(RemoteFiles files) => files.IsServerOf(_session);

    /// <summary>The same server, and the command the session has for its files is the one they were opened with.</summary>
    internal bool OpensFilesOf(RemoteFiles files) => IsOnServerOf(files) && _session?.FilesCommand == files.Command;

    /// <summary>The server's files on this tab's connection, for the file tab (PLAN.md 7.1).</summary>
    internal RemoteFiles? OpenFiles(out string? refusal) => OpenFiles(_session?.FilesCommand ?? string.Empty, out refusal);

    /// <summary>The same with a given command, for a file tab that opens its files again.</summary>
    internal RemoteFiles? OpenFiles(string command, out string? refusal)
    {
        if (_session is not { } session)
        {
            refusal = "the connection is gone";
            return null;
        }

        return session.OpenFiles(command, out refusal);
    }

    /// <summary>Fills the form from a session and connects; a named one links the tab to it.</summary>
    public async Task OpenSavedSessionAsync(SavedSession session, LoginReuse? reuse = null)
    {
        _connectFromForm = false;
        _pendingReuse?.Dispose();
        _pendingReuse = reuse?.Copy();
        ApplySavedSession(session);
        if (session.Name.Length == 0)
        {
            SetLinkedSession(null);
            RecordChanged?.Invoke();
        }

        if (session.Protocol == SessionProtocol.Rdp)
        {
            _ = await ConnectRdpAsync(session);
            return;
        }

        _ = await ConnectAsync();
    }

    /// <summary>
    /// A disconnected tab of this session opens again with the session as it is
    /// saved now, keeping the tab and its scrollback (PLAN.md 4.2, 7.2).
    /// </summary>
    internal async Task OpenAgainAsync(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _retryTimer?.Stop();
        _connectFromForm = false;
        _typedSecret = TypedSecretKind.None;
        _refusedSaved.Clear();
        _lostAtLogin.Clear();
        _loginReuse?.Dispose();
        _loginReuse = null;
        _pendingReuse?.Dispose();
        _pendingReuse = null;
        if (session.Protocol == SessionProtocol.Rdp)
        {
            _life.Paused();
            ShowPhase();
            _endSaid = true;
            await OpenSavedSessionAsync(session);
            return;
        }

        ApplySavedSession(session);
        _tabForwards = [.. _formForwards]; // the saved ones, but for what a Duplicate leaves to the first tab
        _forwardsBaselineSet = false;
        _logWanted = session.Log;
        _bridge.Show("[reconnecting]\r\n");
        _life.Paused();
        ShowPhase();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    /// <summary>
    /// Makes this tab the drawer's local entry and starts the local program in
    /// it (PLAN.md 3.15): the entry, a Duplicate of a local tab and a reopened
    /// one come here. False when the program did not start.
    /// </summary>
    public Task<bool> StartLocalTabAsync()
    {
        MakeLocal();
        return StartLocalAsync();
    }

    /// <summary>
    /// Marks this tab local before its program starts, so tabs.json records it
    /// as local even while it waits or if the program does not start.
    /// </summary>
    internal void MakeLocal()
    {
        _connectFromForm = false;
        if (!_localTab)
        {
            _localTab = true;
            RecordChanged?.Invoke();
        }
    }

    /// <summary>
    /// Starts the settings' local program under a pseudo console in this tab
    /// (PLAN.md 3.15), read again at every start so r and Restart use an
    /// edited one. <c>%VAR%</c> is expanded; empty is pwsh.exe, else
    /// powershell.exe, else cmd.exe. It starts in the user's profile folder.
    /// </summary>
    private async Task<bool> StartLocalAsync()
    {
        StopReconnect();
        HideSaveOffer();
        _loginCommandsRun?.Cancel();
        _loginCommands = string.Empty;
        _font = AppSettings.Current.LocalFont;
        _fontSize = AppSettings.Current.LocalFontSize;
        UseTerminalColours(string.Empty);

        string commandLine = LocalShell.Expand(AppSettings.Current.LocalProgram);
        if (commandLine.Length == 0)
        {
            commandLine = LocalShell.DefaultProgram(LocalShell.IsOnPath);
        }

        string folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _titleUser = string.Empty;
        _titleHost = LocalShell.ProgramNameOf(commandLine);
        _titleName = string.Empty;
        RefreshTitle();

        ShowTerminalSurface();
        BeginConnect();
        _askedField = null;
        SetBadge("connecting", AccBrush);
        ShowMessage(string.Empty, "Dim");
        SetStatus($"starting {LocalShell.ProgramNameOf(commandLine)}", DimBrush);
        StartBusy();
        try
        {
            await PrepareTerminalAsync();
            ApplyTerminalFont();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or COMException or TimeoutException)
        {
            _life.Ended();
            StopBusy();
            SetBadge("failed", BadBrush);
            ShowMessage($"terminal could not start: {ex.Message}", "Bad");
            ShowConnectScreen();
            return false;
        }

        if (IsClosed)
        {
            // The tab closed while its terminal was being made: start nothing.
            return false;
        }

        LocalShell shell;
        uint columns = _columns;
        uint rows = _rows;
        try
        {
            shell = await Task.Run(() => LocalShell.Open(commandLine, folder, [], columns, rows));
        }
        catch (LocalShellException ex)
        {
            if (IsClosed)
            {
                return false;
            }

            // A local tab has no form to go back to: it ends as an exit does,
            // with the reason in the terminal, Restart, r, and Edit Session…
            // for the program's box (PLAN.md 3.15).
            StopBusy();
            ShowNotice($"\r\n[{ex.Message} · press r to restart]\r\n");
            ShowEnded(ex.Message, "failed", BadBrush);
            return false;
        }

        if (IsClosed)
        {
            // The tab closed while the program started: DisposeSession found no
            // shell to close, so this one is closed here, or it would run on.
            _ = shell.DisposeAsync().AsTask();
            return false;
        }

        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(_logWanted);
        shell.DataReceived += _bridge.Output;
        shell.DataReceived += NoteShellFirstOutput;
        shell.Exited += code => OnLocalExited(shell, code);
        shell.Backlog.Full += OnBacklogFull;
        _local = shell;
        _bridge.Shell = shell;
        if (columns != _columns || rows != _rows)
        {
            shell.Resize(_columns, _rows); // the window changed while the program started
        }

        _life.Connected();
        HasConnected = true;
        ShowPhase();
        StopBusy();
        shell.StartReading();

        // The tab is titled by the program's name, whatever the title mode.
        _titleUser = string.Empty;
        _titleHost = shell.ProgramName;
        _titleName = string.Empty;
        RefreshTitle();

        // The log is the tab's own Log to File: a start keeps what this tab chose.
        _logFailure = string.Empty;
        _clipboardBlocked = false;
        StartLogIfWanted();
        ClearBadge();
        ResetActivity();
        RefreshActivityMark();
        UpdateConnectedStatus();
        RecordChanged?.Invoke();
        ShowMessage(string.Empty, "Dim");
        HideForm();
        FocusTerminal();
        return true;
    }

    /// <summary>
    /// The local program ended: the terminal keeps its text, the tab says how it
    /// ended, and r or Restart starts it again (PLAN.md 3.15).
    /// </summary>
    private void OnLocalExited(LocalShell shell, int code)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnLocalExited(shell, code));
            return;
        }

        if (IsClosed || !ReferenceEquals(_local, shell))
        {
            return;
        }

        StopLog(update: false);
        shell.DataReceived -= _bridge.Output;
        shell.Backlog.Full -= OnBacklogFull;
        shell.DataReceived -= NoteShellFirstOutput;
        _bridge.Shell = null;
        _local = null;
        _life.Ended();
        ResetActivity();
        RefreshActivityMark();
        _ = shell.DisposeAsync().AsTask();
        ResetTerminalModes();
        string name = shell.ProgramName;
        string text = LocalShell.ExitCodeText(code);
        ShowNotice($"\r\n[{name} exited with code {text} · press r to restart]\r\n");
        ShowEnded($"{name} exited with code {text}", "closed", code == 0 ? DimBrush : BadBrush);
    }

    /// <summary>
    /// The tab moved to another window: its forms and questions follow it
    /// (OwnerWindow), and the paste box and link tip, which belong to the old
    /// window, let go of it.
    /// </summary>
    public void MovedTo(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        OwnerWindow = window;
        PasteBox.IsOpen = false;
        DetachPasteBoxWindow();
        HideLinkTip();
    }

    public void RefreshFocus()
    {
        if (!IsActive)
        {
            return;
        }

        if (IsConnected && _rdpView is not null)
        {
            if (MayAsk)
            {
                _rdpView.FocusDesktop();
            }

            return;
        }

        if (IsConnected && _terminal is not null)
        {
            FocusTerminal();
            return;
        }

        if (RdpEndedCard.Visibility == Visibility.Visible)
        {
            RdpEndedReconnect.Focus();
            return;
        }

        if (_terminal is not null && (_login.IsAsking || (!IsFormShown && !IsRdp)))
        {
            FocusTerminal();
            return;
        }

        if (!IsConnecting)
        {
            LoadSavedSessions();
        }

        TargetField.Focus();

        // A tab that asked for a password while in the background still waits
        // for it. Deferred: a tab never shown before has not been laid out yet.
        if (_askedField is { } asked && !IsConnecting)
        {
            AskIn(asked);
        }
    }

    // ------------------------------------------------ connect screen (PLAN.md 3.1)

    /// <summary>The connect form, in its modal dialog whenever the tab is not connected.</summary>
    private void ShowConnectScreen()
    {
        if (IsConnected || IsConnecting)
        {
            return;
        }

        if (_dialog is null)
        {
            // Nothing typed is kept for the next attempt to send (PLAN.md 2.4).
            PasswordField.Clear();
            ProxyPasswordField.Clear();
            GatewayPasswordField.Clear();
            ForgetRdpGatewayLogin();
            EndWithoutDialog();
            return;
        }

        TerminalCard.Visibility = Visibility.Collapsed;
        RdpCard.Visibility = Visibility.Collapsed;
        ShowForm();
    }

    /// <summary>A failure outside the dialog ends the tab: failed pill, the reason on the status line and the two ways on.</summary>
    private void EndWithoutDialog(string? message = null)
    {
        string text = message ?? MessageText.Text;
        if (text.Length == 0)
        {
            text = "connection failed";
        }

        _life.Ended();
        ConnectScreen.Visibility = Visibility.Collapsed;
        TerminalCard.Visibility = Visibility.Visible;
        RdpCard.Visibility = Visibility.Collapsed;
        SetBadge("failed", BadBrush);
        SetStatus(text, BadBrush);
        ShowPhase();
        if (!_endSaid)
        {
            _endSaid = true;
            if (_terminal is not null && !IsRdp)
            {
                ShowNotice($"[{text} · press r to retry]\r\n");
                FocusTerminalByItself();
            }
        }
    }

    private bool _dialogSuspendedForPrompt;

    /// <summary>The modal form steps aside while a header prompt needs the main window.</summary>
    private void SuspendDialogForPrompt()
    {
        if (!Dispatcher.CheckAccess())
        {
            InvokeUnlessClosing(SuspendDialogForPrompt);
            return;
        }

        if (_dialog is { IsLoaded: true } dialog && !dialog.IsSuspended)
        {
            _dialogSuspendedForPrompt = true;
            dialog.SuspendForPrompt();
        }
    }

    private void ResumeDialogAfterPrompt()
    {
        if (!Dispatcher.CheckAccess())
        {
            InvokeUnlessClosing(ResumeDialogAfterPrompt);
            return;
        }

        if (_dialogSuspendedForPrompt)
        {
            _dialogSuspendedForPrompt = false;
            _dialog?.ResumeAfterPrompt();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _dialog?.ComeForward());
        }
    }

    /// <summary>
    /// Re-parents the tab's existing form into a modal dialog over the window
    /// (design 10). The fields and handlers stay valid: they are the same
    /// elements, with a different parent.
    /// </summary>
    internal void ShowForm()
    {
        if (IsLocal)
        {
            // A local tab has no form: its one setting is the program's box (PLAN.md 3.15).
            LocalEditRequested?.Invoke();
            return;
        }

        if (_dialog is { } already)
        {
            ShowPhase(); // a connect from it has just ended: it can be used again
            already.ComeForward();
            return;
        }

        Window? owner = OwnerWindow ?? Window.GetWindow(this);
        if (owner is null)
        {
            ShowPhase();
            ConnectScreen.Visibility = Visibility.Visible;
            return;
        }

        LoadSavedSessions();
        RefreshKeys();

        // A password, a host key or a certificate may have been saved or forgotten since the form was filled.
        UpdatePasswordState(_linkedSession ?? new SavedSession());
        ProxyPasswordRow.Look();
        GatewayPasswordRow.Look();
        UpdateHostKeyState();
        ApplyAuthVisibility();
        if (ConnectScreen.Parent is Panel parent)
        {
            parent.Children.Remove(ConnectScreen);
        }

        // A tab reconnects from the form's fields: Cancel must leave them as they
        // were, not as half typed. A typed tab has no name, and the check wants
        // one; what the check refuses (a user with an @ connects too) is kept as is.
        _connectFromForm = false; // nothing has been connected from this form yet
        _ranRdpBeforeForm = _ranRdp;
        string name = FormName.Text.Trim();
        _formSnapshot = IsPending ? null
            : TryReadForm(name.Length > 0 ? name : "tab", out SavedSession before, out _)
                ? (before with { Name = name }, (_formFilled, _formLogin), _linkedSession, _rdpSession)
                : (FormAsItStands(name), (_formFilled, _formLogin), _linkedSession, _rdpSession);
        bool atOlder = _olderRefusal.Length > 0 && !IsConnected && !FormIsRdp && OlderAlgorithmsCheck.IsChecked != true;
        if (atOlder)
        {
            ShowAdvanced(true);
            ShowMessage(_olderRefusal, "Bad");
        }

        ConnectScreen.Visibility = Visibility.Visible;
        FormTitle.Visibility = Visibility.Collapsed;
        var dialog = new ModalDialog(owner, ConnectScreen, FormTitle.Text, "ConnectDialog") { SkipsHeldKey = true }; // Enter may have opened it
        dialog.Cancelled += OnDialogCancelled;
        _dialog = dialog;
        ShowPhase(); // the ways on go behind the form
        if (_savedReadOnly)
        {
            ShowMessage(SessionsUnread + _savedError, "Bad"); // why Save is off
        }

        dialog.ShowOver();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsFormShown && !IsClosed)
            {
                (atOlder ? OlderAlgorithmsCheck : FormName.Text.Trim().Length == 0 ? (Control)TargetField : FormName).Focus();
            }
        });
    }

    /// <summary>Takes the form back out of the dialog and hides it in the tab's surface.</summary>
    internal void HideForm()
    {
        ModalDialog? dialog = _dialog;
        _dialog = null;
        _formSnapshot = null;
        if (dialog is not null)
        {
            if (_editorCard is { } card)
            {
                EndForwardsEditor(dialog, card, done: false);
            }

            dialog.Cancelled -= OnDialogCancelled;
            dialog.CloseForm();
        }

        if (ConnectScreen.Parent is null)
        {
            Surface.Children.Insert(0, ConnectScreen);
        }

        FormTitle.Visibility = Visibility.Visible;
        ConnectScreen.Visibility = Visibility.Collapsed;
    }

    private void OnDialogCancelled()
    {
        if (IsConnecting)
        {
            CancelConnect();
        }

        if (_reconnectQuestion is { } question && Window.GetWindow(this) is MainWindow window)
        {
            window.RemoveQuestion(question);
        }

        _reconnectQuestion = null;
        (SavedSession Form, (SavedSession, SavedSession) Filled, SavedSession? Linked, SavedSession? Rdp)? snapshot = _formSnapshot;
        HideForm();
        if (snapshot is { } before)
        {
            PutFormBack(before.Form, before.Filled, before.Linked);
            _rdpSession = before.Rdp; // a Connect that failed in the form had put its own there
            if (!IsConnected)
            {
                // And its font and colours into the terminal.
                _font = FormFont();
                _fontSize = FormFontSize();
                UseTerminalColours(FormTerminalColours());
                ApplyTerminalFont();
            }

            RecordChanged?.Invoke(); // the one it raised came before the fields were back
        }

        // Nothing typed before Cancel is sent later, and no passphrase question stays open.
        _passphraseMode = false;
        PasswordField.Clear();
        ProxyPasswordField.Clear();
        GatewayPasswordField.Clear();
        if (!IsConnected && !IsPending)
        {
            _ranRdp = _ranRdpBeforeForm;
            if (_life.Phase == TabPhase.Idle)
            {
                _life.Ended(); // a tab that never connected has the two ways on as well
            }

            ShowPhase(cancelled: IsConnecting);
            _endSaid = true;
            if (!IsRdp)
            {
                RefreshFocus(); // the terminal says press r: r works after Cancel too (PLAN.md 3.7)
            }
        }

        FormCancelled?.Invoke();
    }

    /// <summary>The form as Edit Session… opened it: what the tab connects with.</summary>
    private void PutFormBack(SavedSession form, (SavedSession Form, SavedSession Login) filled, SavedSession? linked)
    {
        ApplySavedSession(form);
        (_formFilled, _formLogin) = filled; // an edit used once with Connect is still an edit
        SetLinkedSession(linked);
    }

    /// <summary>The form is open, and the connect that runs did not come from it: it stays, with what was typed (PLAN.md 3.1).</summary>
    private bool FormStays => IsFormShown && !_connectFromForm;

    private void CancelDialog_Click(object sender, RoutedEventArgs e) => _dialog?.RequestCancel();

    /// <summary>
    /// Shows what the tab is doing: Cancel while it connects, and an ended tab's Reconnect and Edit Session… (design 10),
    /// with Stop while it waits for the next try. Called after the texts: a remote desktop's card takes its reason from them.
    /// </summary>
    /// <param name="cancelled">The connect that runs was cancelled in the form: the tab has its ways on while that ends.</param>
    private void ShowPhase(bool cancelled = false)
    {
        CancelConnectButton.Visibility = IsConnecting ? Visibility.Visible : Visibility.Collapsed;
        RefreshFormButtons();
        bool show = !IsFormShown && (cancelled || _life.Phase is TabPhase.Waiting or TabPhase.Ended);
        if (!show)
        {
            CancelRdpCauseCheck();
        }

        StatusLinks.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        StatusStop.Visibility = _life.Phase == TabPhase.Waiting ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            // A local program starts again; a connection reconnects (PLAN.md 3.15).
            string wayOn = IsLocal ? "Restart" : "Reconnect";
            StatusReconnect.Content = wayOn;
            AutomationProperties.SetName(StatusReconnect, wayOn);
        }

        FitStatusLinks();

        // An ended RDP tab says why in the middle of its area too (PLAN.md 3.13).
        bool card = show && IsRdp;
        RdpEndedCard.Visibility = card ? Visibility.Visible : Visibility.Collapsed;
        if (card)
        {
            RdpEndedTitle.Text = TabTitle;
            ShowRdpEndedText(_rdpEndReason.Length > 0 ? _rdpEndReason : StatusText.Text, _rdpEndReason.Length > 0 && _rdpEndFromControl);
            if (IsActive && (!MayAsk || Window.GetWindow(this) is not MainWindow { TabMayTakeKeyboard: false }))
            {
                RdpEndedReconnect.Focus();
            }
        }
    }

    /// <summary>
    /// Where a waiting tab is too narrow for its three buttons, and for the find bar beside them, Edit Session…
    /// goes, then Reconnect: Stop stays. The tab's menu has both, and r retries.
    /// </summary>
    private void FitStatusLinks()
    {
        StatusEditSession.Visibility = Visibility.Visible;
        StatusReconnect.Visibility = Visibility.Visible;
        if (StatusLinks.Visibility != Visibility.Visible || StatusStop.Visibility != Visibility.Visible)
        {
            return;
        }

        // The tab's width, not the bar's: the bar grows with what does not fit in it.
        double room = Surface.ActualWidth - StatusBar.Margin.Left - StatusBar.Margin.Right - (_findOpen ? FindBar.LeastWidth : 0);
        foreach (Button button in new[] { StatusEditSession, StatusReconnect })
        {
            StatusLinks.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (StatusLinks.DesiredSize.Width <= room)
            {
                return;
            }

            button.Visibility = Visibility.Collapsed;
        }
    }

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SaveOffer_Room(sender, e);
        FitStatusLinks();
    }

    /// <summary>The find bar's own width is known only once it was laid out.</summary>
    private void FindBar_SizeChanged(object sender, SizeChangedEventArgs e) => FitStatusLinks();

    /// <summary>
    /// The card's text as runs: plain text in the card's own colour, and in Windows' text each
    /// list item's digits in white and its <c>)</c> in the accent (PLAN.md 3.13).
    /// </summary>
    private void ShowRdpEndedText(string text, bool fromControl)
    {
        RdpEndedText.Inlines.Clear();
        foreach ((string run, ReasonPart part) in fromControl ? ReasonText.Parts(ReasonText.ForCard(text)) : [(text, ReasonPart.Plain)])
        {
            if (part != ReasonPart.Plain)
            {
                RdpEndedText.Inlines.Add(new Run(run)
                {
                    Foreground = (Brush)FindResource(part == ReasonPart.Number ? "Bright" : "Acc"),
                });
                continue;
            }

            string[] lines = run.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    RdpEndedText.Inlines.Add(new LineBreak());
                }

                string line = lines[i].TrimEnd('\r');
                if (line.Length > 0)
                {
                    RdpEndedText.Inlines.Add(new Run(line));
                }
            }
        }
    }

    /// <summary>
    /// The direct RDP tab's port check after a failed end: its result is the
    /// card's cause line. A late result never lands on another attempt's card.
    /// </summary>
    private async void StartRdpCauseCheck(string host, int port)
    {
        CancelRdpCauseCheck();
        var check = new CancellationTokenSource();
        _rdpCauseCheck = check;
        string? cause = await Session.ProbeAsync(host, port, Session.ProbeTimeout, check.Token);
        if (cause is null || !ReferenceEquals(_rdpCauseCheck, check) || _life.Phase != TabPhase.Ended)
        {
            return;
        }

        RdpEndedCause.Text = cause;
        RdpEndedCause.Visibility = Visibility.Visible;
    }

    private void CancelRdpCauseCheck()
    {
        _rdpCauseCheck?.Cancel();
        _rdpCauseCheck?.Dispose();
        _rdpCauseCheck = null;
        RdpEndedCause.Text = string.Empty;
        RdpEndedCause.Visibility = Visibility.Collapsed;
    }

    /// <summary>Escape leaves the card; the status line's buttons stay (PLAN.md 3.13).</summary>
    private void RdpEndedCard_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        RdpEndedCard.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    /// <summary>The session ended but the surface stays: the status says why and offers the two ways on.</summary>
    private void ShowEnded(string reason, string badge, Brush brush, bool gaveUp = false)
    {
        StopReconnect();
        _life.Ended(gaveUp);
        HideSaveOffer();
        _connectFromForm = false;
        _endSaid = true;
        SetBadge(badge, brush);
        SetStatus($"{(IsLocal ? "ended" : "disconnected")} · {reason}", brush);
        ShowPhase();
        if (_terminal is not null && !IsRdp) // an ended remote desktop's card has the keyboard
        {
            FocusTerminalByItself();
        }
    }

    private async void StatusReconnect_Click(object sender, RoutedEventArgs e)
    {
        if (IsConnecting || IsConnected)
        {
            return;
        }

        _retryTimer?.Stop(); // its wait is not the new count's
        _connectFromForm = false; // what is missing is asked for in the tab, not in a form
        _life.Paused();
        ShowPhase();
        _endSaid = true;
        if (_typedSecret != TypedSecretKind.None)
        {
            await RetryAnewAsync("reconnecting");
            return;
        }

        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        if (FormIsRdp)
        {
            // An RDP tab reconnects once; its control owns any retry policy.
            if (_rdpSession is { } rdpSession)
            {
                _ = await ConnectRdpAsync(rdpSession);
            }

            return;
        }

        await RetryAsync();
    }

    /// <summary>Reconnect All takes this tab (PLAN.md 3.7): a connection's tab that shows Reconnect.</summary>
    internal bool CanReconnect => !IsLocal && !IsFormShown && _life.Phase is TabPhase.Waiting or TabPhase.Ended;

    /// <summary>Reconnect All: what this tab's own Reconnect does.</summary>
    internal void ReconnectFromMenu()
    {
        if (CanReconnect)
        {
            StatusReconnect_Click(this, new RoutedEventArgs());
        }
    }

    /// <summary>Whether the tab menu's Reconnect can act on this tab (PLAN.md 3.7).</summary>
    internal bool CanReconnectFromTabMenu =>
        !IsLocal && !IsConnecting && !IsFormShown && !AsksRdpLogin && (CanReconnect || IsConnected);

    /// <summary>The tab menu's Reconnect: reconnect an ended tab, or drop and connect a live one.</summary>
    internal void ReconnectFromTabMenu()
    {
        if (!CanReconnectFromTabMenu)
        {
            return;
        }

        if (CanReconnect)
        {
            ReconnectFromMenu();
            return;
        }

        if (IsRdp)
        {
            _ = DropAndReconnectFromTabMenuAsync();
            return;
        }

        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        _ = window.Ask(new Question
        {
            Text = $"reconnect {TabTitle}? what runs in it ends",
            Action = "Reconnect",
            OnYes = () => _ = DropAndReconnectFromTabMenuAsync(),
            Tab = this,
            Source = QuestionSource.User,
        });
    }

    private async Task DropAndReconnectFromTabMenuAsync()
    {
        if (IsClosed)
        {
            return;
        }

        if (IsConnected)
        {
            _connectFromForm = false;
            await DropLiveConnectionAsync();
        }

        if (!IsClosed)
        {
            StatusReconnect_Click(this, new RoutedEventArgs());
        }
    }

    private void StatusEditSession_Click(object sender, RoutedEventArgs e) => ShowForm();

    private void StatusStop_Click(object sender, RoutedEventArgs e) => StopWaitingToReconnect();

    /// <summary>
    /// A changed host key, after its failure line: the stored and the new
    /// fingerprint, Replace or Cancel (the default, as every question). Replace
    /// forgets that host's stored key of that type, saves the new one and
    /// connects again (PLAN.md 2.1).
    /// </summary>
    private void AskReplaceChangedHostKey(ChangedHostKey changed)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        string display = Session.DisplayHost(changed.Host, changed.Port);
        window.Ask(
            $"{TabTitle}: the host key of {display} changed · stored {changed.Stored}, now {Session.FriendlyKeyType(changed.KeyType)} {changed.Offered} · expected only if the server's keys were changed on purpose, else someone may be in between · replace the stored key?",
            "Replace",
            () => ReplaceChangedHostKeyAsync(changed),
            onCancel: () =>
            {
                if (!IsFormShown)
                {
                    // Kept for Replace alone.
                    PasswordField.Clear();
                    ProxyPasswordField.Clear();
                }
            },
            near: this,
            source: QuestionSource.App);
    }

    /// <summary>Replace: the stored key of that type becomes the server's, then connect again.</summary>
    private async void ReplaceChangedHostKeyAsync(ChangedHostKey changed)
    {
        string path = KnownHostsPath;
        try
        {
            // Off the window's thread: the write waits a moment for a program that has the file open.
            await Task.Run(() => KnownHosts.For(path).Replace(changed.Host, changed.Port, changed.KeyType, changed.KeyBlob));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string failed = $"known_hosts could not be written: {ex.Message}";
            if (IsClosed || IsConnecting || IsConnected || IsFormShown)
            {
                ShowMessage(failed, "Bad");
            }
            else
            {
                EndWithoutDialog(failed); // the form is closed: its message line is not on screen
            }

            return;
        }

        if (IsClosed || IsConnecting || IsConnected || IsFormShown)
        {
            return; // the tab went on meanwhile
        }

        // Connects again as Reconnect does from the status line.
        _life.Paused();
        ShowPhase();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    private void ShowTerminalSurface()
    {
        _rdpEndReason = string.Empty;
        if (_dialog is null)
        {
            ConnectScreen.Visibility = Visibility.Collapsed;
        }

        RdpCard.Visibility = Visibility.Collapsed;
        TerminalCard.Visibility = Visibility.Visible;
    }

    private void ShowRdpSurface(RdpView view)
    {
        if (_dialog is null)
        {
            ConnectScreen.Visibility = Visibility.Collapsed;
        }

        TerminalCard.Visibility = Visibility.Collapsed;
        RdpHost.Content = view;
        RdpCard.Visibility = Visibility.Visible;
        RdpCard.UpdateLayout();
    }

    private const string SessionsUnread = "saved sessions could not be read · ";

    /// <summary>
    /// Reads the sessions for the form's folder list, the jump hosts and the
    /// name checks; a file that cannot be read leaves Save off (PLAN.md 4.1),
    /// and the drawer shows its sentence.
    /// </summary>
    private void LoadSavedSessions()
    {
        SavedSessionLoadResult result = _savedStore.LoadIfChanged();
        if (!ReferenceEquals(result, _shownSaved))
        {
            // The cache hands back the same result while the file is unchanged:
            // then the list already shows it (2,000 sessions cost about 40 ms to refill).
            _shownSaved = result;
            _savedSessions.Clear();
            foreach (SavedSession session in result.Sessions
                         .OrderBy(session => session.Folder.Length == 0 ? 0 : 1)
                         .ThenBy(session => session.Folder, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(session => session.Name, StringComparer.OrdinalIgnoreCase))
            {
                _savedSessions.Add(session);
            }
        }

        if (_savedReadOnly && result.Error is null && MessageText.Text.StartsWith(SessionsUnread, StringComparison.Ordinal))
        {
            ShowMessage(string.Empty, "Dim");
        }

        _savedReadOnly = result.Error is not null;
        _savedError = result.Error ?? string.Empty;

        string folder = FormFolder.Text;
        FormFolder.ItemsSource = result.Folders;
        FormFolder.Text = folder;

        RefreshFormButtons();
        ShowJumpChoices(FormName.Text.Trim(), FormJump());
    }

    /// <summary>Fills the form from a saved session and links the tab to it.</summary>
    private void ApplySavedSession(SavedSession session)
    {
        _openingSaved = true;
        OpeningSession = string.Empty;
        _passphraseMode = false;
        _askedField = null;
        PasswordField.Clear();
        if (!IsConnected)
        {
            _titleUser = SavedSession.EffectiveUserOf(session.User, session.AskUser);
            _titleHost = session.Host;
            _titlePort = session.Port;
        }

        _titleName = session.Name;
        SetLinkedSession(session);
        if (_titleHost.Length == 0)
        {
            TabTitle = "new";
        }

        ProtocolCombo.SelectedIndex = (int)session.Protocol;
        _sshMethod = null;
        RdpClipboardCheck.IsChecked = session.Rdp.Clipboard;
        RdpDrivesCheck.IsChecked = session.Rdp.Drives;
        RdpPrintersCheck.IsChecked = session.Rdp.Printers;
        RdpSmartCardsCheck.IsChecked = session.Rdp.SmartCards;
        RdpAudioCombo.SelectedIndex = (int)session.Rdp.Audio;
        RdpKeysCombo.SelectedIndex = (int)session.Rdp.Keys;
        RdpLeaveKeysCheck.IsChecked = session.Rdp.LeaveKeys;
        GatewayField.Text = session.Rdp.Gateway;
        GatewayUserField.Text = session.Rdp.GatewayUser;
        GatewayPasswordField.Clear();
        FormTitle.Text = session.Name.Length > 0 ? session.CardName : "new connection";
        _dialog?.SetTitle(FormTitle.Text);
        FormName.Text = session.Name;
        FormFolder.Text = session.Folder;
        FormColour.SelectedIndex = session.Colour.Length == 0 ? 0 : SessionColours.Names.ToList().IndexOf(session.Colour) + 1;
        TargetField.Text = session.Host;
        PortField.Text = session.Port.ToString(CultureInfo.InvariantCulture);
        UserField.Text = session.User;
        UserModeCombo.SelectedIndex = session.AskUser ? 1 : 0;
        AuthCombo.SelectedIndex = (int)session.Auth;
        RefreshKeys();
        ChooseKey(KeyPathField, _keys, session.KeyPath);
        _keyPath = session.KeyPath;
        TerminalCombo.SelectedIndex = Math.Max(0, Array.IndexOf(TerminalTypes.All, session.Terminal));
        _terminalType = session.Terminal;
        if (session.Font.Length > 0 && !FontCombo.Items.Contains(session.Font))
        {
            FontCombo.Items.Add(session.Font); // not installed here: kept, the terminal falls back
        }

        FontCombo.SelectedItem = session.Font.Length > 0 ? session.Font : DefaultFontItem;
        FontSizeField.Text = session.FontSize > 0 ? session.FontSize.ToString(CultureInfo.InvariantCulture) : string.Empty;
        ShowTerminalColours(session.TerminalColours);
        KeepAliveField.Text = session.KeepAlive?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        CompressionCombo.SelectedIndex = session.Compression switch { null => 0, true => 1, false => 2 };
        OlderAlgorithmsCheck.IsChecked = session.OlderAlgorithms;
        EnvironmentField.Text = session.Environment;
        LoginCommandsField.Text = session.LoginCommands;
        FilesCommandField.Text = session.FilesCommand;
        SessionCommandsField.Text = session.Commands;
        SetFormForwards(session.Forwards);
        ProxyField.Text = session.Proxy;
        ProxyPasswordField.Clear();
        ShowJumpChoices(session.Name, session.Jump);
        WakeMacField.Text = session.WakeMac;
        WakeWaitField.Text = session.WakeWait?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        ForwardAgentCheck.IsChecked = session.ForwardAgent;
        AgentAllKeysCheck.IsChecked = session.ForwardAllAgentKeys;
        LogCheck.IsChecked = session.Log;
        UpdateAgentForwardingState();
        X11Field.Text = session.X11;
        DelegateKerberosCheck.IsChecked = session.DelegateKerberos;
        ShowAdvanced(session.Protocol == SessionProtocol.Rdp ||
            session.DelegateKerberos || session.KeepAlive is not null || session.Compression is not null || session.OlderAlgorithms || session.Environment.Length > 0 ||
            session.LoginCommands.Length > 0 || session.FilesCommand.Length > 0 || session.Commands.Length > 0 ||
            session.Forwards.Length > 0 || session.Proxy.Length > 0 || session.Jump.Length > 0 || session.ForwardAgent ||
            session.X11.Length > 0 || session.WakeMac.Length > 0 || session.WakeWait is not null);
        StartupCheck.IsChecked = session.Startup;
        OwnWindowCheck.IsChecked = session.OwnWindow;
        _passwordStateOf = session;
        UpdatePasswordState(session);
        ProxyPasswordRow.Look(); // also when the proxy is the same: Save may have kept a password for it
        GatewayPasswordRow.Look();
        UpdateHostKeyState();
        ApplyAuthVisibility();
        ApplyProtocolVisibility();
        _openingSaved = false;
        _formFilled = FormAsItStands(session.Name); // read back, so that it is written as Save reads the form
        _formLogin = _formFilled;
        if (s_copied.TryGetValue(session, out CopiedTab? from))
        {
            (_formFilled, _formLogin) = (from.Filled, from.Login);
        }

        RecordChanged?.Invoke(); // last: whether the tab is its session's is read from the fields
    }

    /// <summary>An empty form, on <c>key</c> when there is a default key file, else on <c>password</c> (PLAN.md 2.3).</summary>
    private void ClearForm()
    {
        ApplySavedSession(new SavedSession { Auth = Session.DefaultKeyFiles().Count > 0 ? SavedSessionAuth.Key : SavedSessionAuth.Password });
        SetLinkedSession(null);
        RecordChanged?.Invoke();
        _tabForwards = null;
        _forwardsBaseline = string.Empty;
        _forwardsBaselineSet = false;
        ShowMessage(string.Empty, "Dim");
    }

    /// <summary>The drawer's Edit: fills the form from a saved session, without connecting.</summary>
    public void EditSavedSession(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _editsSaved = true;
        _olderRefusal = string.Empty;
        LoadSavedSessions();
        ApplySavedSession(_savedSessions.FirstOrDefault(item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase))
            ?? session);
        ShowMessage(string.Empty, "Dim"); // the form before this one may have left its own
        ShowForm();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            FormName.Focus();
            FormName.SelectAll();
        });
    }

    /// <summary>Edit Session… on a files command that failed: the form, at its field.</summary>
    internal void ShowFilesCommand()
    {
        ShowForm();
        ShowAdvanced(true);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            FilesCommandField.Focus();
            FilesCommandNote.BringIntoView(); // the row under it, so that the field is not cut
        });
    }

    /// <summary>
    /// A closed drop-down with the keyboard would take its next entry at a turn of the wheel, and here that
    /// is another command, for root: the wheel scrolls the form instead.
    /// </summary>
    private void FilesCommandField_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!FilesCommandField.IsDropDownOpen)
        {
            e.Handled = true;
            ((UIElement)FilesCommandField.Parent).RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        }
    }

    /// <summary>The drawer's New Session: an empty form, in that folder, host field first.</summary>
    public void StartNewSession(string folder)
    {
        _editsSaved = false;
        _olderRefusal = string.Empty;
        LoadSavedSessions();
        ClearForm();
        FormFolder.Text = folder;
        ShowForm();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => TargetField.Focus());
    }

    private void TargetField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SplitTargetField();
        UpdateHostKeyState();
    }

    private void PortField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateHostKeyState();

    /// <summary>
    /// The host row's state line: which key types <c>known_hosts</c> holds for
    /// the form's host and port, or that a remote desktop's certificate is pinned
    /// through the form's jump host, with Forget (PLAN.md 3.1). Hidden when there is none.
    /// </summary>
    private void UpdateHostKeyState()
    {
        if (HostKeyStateRow is null)
        {
            return;
        }

        string known = string.Empty;
        try
        {
            if (TryPinnedTarget(out string rdpHost, out int rdpPort, out string jumpHost, out int jumpPort))
            {
                known = new RdpPins(RdpPins.DefaultPath).Find(rdpHost, rdpPort, jumpHost, jumpPort, wait: TimeSpan.Zero) is null ? string.Empty : "certificate known";
            }
            else if (TryHostKeyTarget(out string host, out int port) &&
                KnownHosts.For(KnownHostsPath).KnownTypes(host, port, wait: false) is { Count: > 0 } types)
            {
                known = "host keys known · " + string.Join(", ", types.Select(Session.FriendlyKeyType).Order(StringComparer.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not to be read just now: nothing is said, as with no entries.
        }

        string forget = FormIsRdp ? ForgetCertificate : "Forget Host Keys";
        ForgetHostKeysButton.Content = forget.Replace("get", "_get", StringComparison.Ordinal);
        AutomationProperties.SetName(ForgetHostKeysButton, forget);
        HostKeyState.Text = known;
        HostKeyStateRow.Visibility = known.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private const string ForgetCertificate = "Forget Certificate";

    /// <summary>The form's remote desktop and its jump host's address, as a certificate is pinned for them (PLAN.md 3.13).</summary>
    private bool TryPinnedTarget(out string host, out int port, out string jumpHost, out int jumpPort)
    {
        host = jumpHost = string.Empty;
        port = jumpPort = 0;
        string name = FormJump();
        if (!FormIsRdp || !TryFormTarget(out string target, out _, split: false) ||
            _savedSessions.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } jump)
        {
            return false;
        }

        try
        {
            (_, host, port) = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]);
            (_, jumpHost, jumpPort) = Session.ParseTarget("user" + jump.Target[jump.Target.LastIndexOf('@')..]);
            return true;
        }
        catch (SshConnectException)
        {
            return false;
        }
    }

    /// <summary>The form's host and port, when it names one.</summary>
    private bool TryHostKeyTarget(out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (FormIsRdp || !TryFormTarget(out string target, out _, split: false))
        {
            return false;
        }

        try
        {
            (_, host, port) = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]); // a user that is asked for is empty here
            return true;
        }
        catch (SshConnectException)
        {
            return false;
        }
    }

    /// <summary>Forget: every entry for the host and port, or the certificate, goes at once, as Forget saved password does.</summary>
    private async void ForgetHostKeysButton_Click(object sender, RoutedEventArgs e)
    {
        string path = KnownHostsPath;
        Action forget;
        if (TryPinnedTarget(out string rdpHost, out int rdpPort, out string jumpHost, out int jumpPort))
        {
            path = RdpPins.DefaultPath;
            forget = () => new RdpPins(path).Remove(rdpHost, rdpPort, jumpHost, jumpPort);
        }
        else if (TryHostKeyTarget(out string host, out int port))
        {
            forget = () => KnownHosts.For(path).Remove(host, port);
        }
        else
        {
            return;
        }

        try
        {
            await Task.Run(forget); // as Replace: it may wait for the file
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"{(FormIsRdp ? "rdp_known_hosts" : "known_hosts")} could not be written: {ex.Message}", "Bad");
            return;
        }

        UpdateHostKeyState();
    }

    private void TerminalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _terminalType = (TerminalCombo.SelectedItem as ComboBoxItem)?.Content as string ?? TerminalTypes.Default;

    /// <summary>
    /// <c>user@host[:port]</c> (or <c>host:port</c>), typed or picked from the
    /// recent targets in the host field, goes into host, user and port.
    /// </summary>
    private string? SplitTargetField(bool picked = false)
    {
        string text = TargetField.Text.Trim();
        if (text.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            text = text["ssh://".Length..];
            TargetField.Text = text;
        }

        int at = text.LastIndexOf('@');
        string rest = text[(at + 1)..];
        bool hasPort = rest.Count(c => c == ':') == 1 || rest.Contains("]:", StringComparison.Ordinal);
        if (at < 0 && !hasPort && !rest.StartsWith('['))
        {
            return null;
        }

        if (at > 0 && text[..at].Contains(':', StringComparison.Ordinal))
        {
            return "a password cannot go in the host field · type it in the password box";
        }

        try
        {
            (string user, string host, int port) = Session.ParseTarget(at < 0 ? "user@" + text : text);
            if (at >= 0)
            {
                UserField.Text = user;
            }

            TargetField.Text = host;
            if (hasPort || (picked && !FormIsRdp))
            {
                PortField.Text = port.ToString(CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            // Left as typed; connecting says what is wrong.
        }

        return null;
    }

    /// <summary>
    /// The form's <c>user@host[:port]</c>. An empty user is the Windows user,
    /// as in ssh, or (asking) stays empty: <c>@host[:port]</c>.
    /// </summary>
    private bool TryFormTarget(out string target, out string error, bool split = true)
    {
        target = string.Empty;
        if (split && SplitTargetField() is { } refused)
        {
            error = refused;
            return false;
        }

        string host = TargetField.Text.Trim();
        if (host.Length == 0)
        {
            error = "host is empty";
            return false;
        }

        if (!int.TryParse(PortField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535)
        {
            error = "port must be 1–65535";
            return false;
        }

        string user = SavedSession.EffectiveUserOf(UserField.Text, UserModeCombo.SelectedIndex == 1);
        target = SavedSession.TargetOf(user, host, port);

        // Every caller parses the target later, outside a catch: a URL or a
        // name with a space or slash is refused here, not by ending the app.
        try
        {
            _ = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]);
        }
        catch (SshConnectException)
        {
            target = string.Empty;
            error = "host is not a valid name or address";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>The form as a saved session named <paramref name="name"/>.</summary>
    private bool TryReadForm(string name, out SavedSession session, out string error) =>
        TryReadFields(name, out session, out error) &&
        SavedSession.TryValidate(session, _savedSessions.ToList(), out error);

    /// <summary>The same with only the host and the port checked.</summary>
    private bool TryReadFields(string name, out SavedSession session, out string error)
    {
        session = new SavedSession();
        if (!TryFormTarget(out string target, out error))
        {
            return false;
        }

        (_, string host, int port) = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]);
        session = FormSession(name, host, port);
        return true;
    }

    /// <summary>The form's fields as they stand, its port field read here; 0 is no port.</summary>
    private SavedSession FormAsItStands(string name)
    {
        _ = int.TryParse(PortField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port);
        return FormSession(name, TargetField.Text, port);
    }

    /// <summary>The form's fields as they stand, unchecked; the user as typed: an empty one is saved empty (PLAN.md 3.2).</summary>
    private SavedSession FormSession(string name, string host, int port)
    {
        bool rdp = FormIsRdp;
        var auth = rdp ? SavedSessionAuth.Password : (SavedSessionAuth)AuthCombo.SelectedIndex;
        return new SavedSession
        {
            Name = name,
            Folder = FormFolder.Text,
            Colour = FormColour.SelectedIndex <= 0 ? string.Empty : SessionColours.Names[FormColour.SelectedIndex - 1],
            Host = host,
            Port = port,
            User = UserField.Text,
            AskUser = UserModeCombo.SelectedIndex == 1,
            Auth = auth,
            KeyPath = auth == SavedSessionAuth.Key ? ChosenKey(KeyPathField) : string.Empty,
            Terminal = rdp ? TerminalTypes.Default : _terminalType,
            Protocol = rdp ? SessionProtocol.Rdp : SessionProtocol.Ssh,
            Rdp = rdp ? FormRdpSettings() : new RdpSettings(),
            Startup = StartupCheck.IsChecked == true,
            OwnWindow = OwnWindowCheck.IsChecked == true,
            Font = rdp ? string.Empty : FormFont(),
            FontSize = rdp ? 0 : FormFontSize(),
            TerminalColours = rdp ? string.Empty : FormTerminalColours(),
            KeepAlive = rdp ? null : FormKeepAlive(),
            Compression = rdp ? null : FormCompression(),
            OlderAlgorithms = !rdp && OlderAlgorithmsCheck.IsChecked == true,
            Environment = rdp ? string.Empty : EnvironmentField.Text,
            LoginCommands = rdp ? string.Empty : LoginCommandsField.Text,
            FilesCommand = rdp ? string.Empty : FilesCommandField.Text,
            Commands = rdp ? string.Empty : SessionCommandsField.Text,
            Forwards = rdp ? string.Empty : FormForwardsText,
            Proxy = rdp ? string.Empty : ProxyField.Text,
            Jump = FormJump(),
            WakeMac = WakeMacField.Text.Trim(),
            WakeWait = FormWakeWait(),
            ForwardAgent = !rdp && ForwardAgentCheck.IsChecked == true,
            ForwardAllAgentKeys = !rdp && ForwardAgentCheck.IsChecked == true && AgentAllKeysCheck.IsChecked == true,
            X11 = rdp ? string.Empty : X11Field.Text,
            DelegateKerberos = !rdp && DelegateKerberosCheck.IsChecked == true,
            Log = !rdp && LogCheck.IsChecked == true,
        }.Normalized();
    }

    private RdpSettings FormRdpSettings() => new()
    {
        Clipboard = RdpClipboardCheck.IsChecked == true,
        Drives = RdpDrivesCheck.IsChecked == true,
        Printers = RdpPrintersCheck.IsChecked == true,
        SmartCards = RdpSmartCardsCheck.IsChecked == true,
        Audio = (RdpAudio)Math.Clamp(RdpAudioCombo.SelectedIndex, 0, 2),
        Keys = (RdpKeys)Math.Clamp(RdpKeysCombo.SelectedIndex, 0, 2),
        LeaveKeys = RdpLeaveKeysCheck.IsChecked == true,
        Gateway = FormGateway(),
        GatewayUser = FormGateway().Length > 0 ? GatewayUserField.Text : string.Empty,
    };

    /// <summary>The gateway in the form; empty also with a jump host, which leaves it out (PLAN.md 3.13).</summary>
    private string FormGateway() => FormJump().Length > 0 ? string.Empty : GatewayField.Text.Trim();

    private void JumpCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowGatewayRows();

    private void GatewayField_TextChanged(object sender, TextChangedEventArgs e)
    {
        ShowGatewayRows();
        GatewayPasswordRow.Look();
    }

    /// <summary>The gateway's box, or why there is none, and its login once one is typed.</summary>
    private void ShowGatewayRows()
    {
        if (GatewayLoginRows is null || GatewayNotUsed is null)
        {
            return; // the form is being made
        }

        bool jump = FormJump().Length > 0;
        GatewayField.Visibility = jump ? Visibility.Collapsed : Visibility.Visible;
        GatewayNotUsed.Visibility = jump ? Visibility.Visible : Visibility.Collapsed;
        GatewayLoginRows.Visibility = FormGateway().Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Empty is null (the default); anything not a number is -1, which validation refuses.</summary>
    private int? FormKeepAlive() =>
        KeepAliveField.Text.Trim() is not { Length: > 0 } text ? null :
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ? seconds : -1;

    private bool? FormCompression() => CompressionCombo.SelectedIndex switch { 1 => true, 2 => false, _ => null };

    /// <summary>Empty is null (the default); anything not a number is -1, which validation refuses.</summary>
    private int? FormWakeWait() =>
        WakeWaitField.Text.Trim() is not { Length: > 0 } text ? null :
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ? seconds : -1;

    /// <summary>Fills the wake MAC from Windows' ARP table while the host is awake (PLAN.md 3.14).</summary>
    private async void WakeLookupButton_Click(object sender, RoutedEventArgs e)
    {
        SplitTargetField();
        string host = TargetField.Text.Trim();
        if (host.Length == 0)
        {
            ShowMessage("wake MAC needs a host to look up", "Bad");
            return;
        }

        string? mac = await Task.Run(() => Wake.MacFromArp(host));
        if (!IsFormShown || TargetField.Text.Trim() != host)
        {
            return; // the form has closed, or shows another host by now
        }

        if (mac is null)
        {
            ShowMessage("not in the ARP table; connect once while it is awake", "Warn");
            return;
        }

        WakeMacField.Text = mac;
    }

    /// <summary>
    /// Wakes a direct session's host when its port does not answer (PLAN.md
    /// 3.14): null when there is nothing to do or the port answered, else the
    /// reason the attempt must end with.
    /// </summary>
    private async Task<string?> WakeIfAsleepAsync(SavedSession session, string host, int port, CancellationToken cancellationToken)
    {
        if (session.WakeMac.Length == 0 || !session.IsDirect)
        {
            return null;
        }

        string? firstProbe = await Session.ProbeAsync(host, port, Session.ProbeTimeout, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (firstProbe is null)
        {
            return null;
        }

        SetStatus($"waking {host}…", DimBrush);
        if (!IsRdp)
        {
            ShowNotice($"waking {host}…\r\n");
        }

        string? sent = await Wake.SendAsync(session.WakeMac, host, port, cancellationToken);
        if (sent is not null)
        {
            return sent;
        }

        // The wait counts down once a second (PLAN.md 3.14), on the status
        // line an SSH tab and the RDP card both show.
        int seconds = session.WakeWait ?? Wake.DefaultWaitSeconds;
        DateTime until = DateTime.UtcNow.AddSeconds(seconds);
        void ShowLeft()
        {
            int left = Math.Max(0, (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds));
            SetStatus($"waking {host} · {left} s left", DimBrush);
        }

        ShowLeft();
        var countdown = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        countdown.Tick += (_, _) => ShowLeft();
        countdown.Start();
        try
        {
            return await Wake.WaitForPortAsync(host, port, seconds, cancellationToken);
        }
        finally
        {
            countdown.Stop();
        }
    }

    /// <summary>The jump list's first entry: not a string, as a session may be called none.</summary>
    private readonly ComboBoxItem _noJump = new() { Content = "none" };

    /// <summary>What the jump list was filled from, and the session it leaves out.</summary>
    private SavedSessionLoadResult? _jumpsOf;
    private string? _jumpsWithout;

    /// <summary>The X server the tab's connection asked to forward X11 to, or null.</summary>
    private X11Display? _x11Asked;

    /// <summary>The tab's connection asked SSPI to delegate the Kerberos ticket.</summary>
    private bool _delegationAsked;

    /// <summary>The jump list: none, then every other saved ssh session; a name that is none of these stays, so it can be seen.</summary>
    private void ShowJumpChoices(string own, string selected)
    {
        if (!ReferenceEquals(_jumpsOf, _shownSaved) || !string.Equals(_jumpsWithout, own, StringComparison.OrdinalIgnoreCase))
        {
            // As the sessions themselves: not filled again while the file is unchanged.
            (_jumpsOf, _jumpsWithout) = (_shownSaved, own);
            JumpCombo.Items.Clear();
            _ = JumpCombo.Items.Add(_noJump);
            foreach (SavedSession session in _savedSessions.Where(item => item.Protocol == SessionProtocol.Ssh && !string.Equals(item.Name, own, StringComparison.OrdinalIgnoreCase)))
            {
                _ = JumpCombo.Items.Add(session.Name);
            }
        }

        if (selected.Length > 0 && !JumpCombo.Items.Contains(selected))
        {
            _ = JumpCombo.Items.Add(selected);
        }

        JumpCombo.SelectedItem = selected.Length > 0 ? selected : _noJump;
    }

    private string FormJump() => JumpCombo.SelectedItem as string ?? string.Empty;

    private void AdvancedButton_Click(object sender, RoutedEventArgs e) => ShowAdvanced(AdvancedPanel.Visibility != Visibility.Visible);

    private void ShowAdvanced(bool show)
    {
        AdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AdvancedButton.Content = show ? "Hide _Advanced" : "Show _Advanced";
    }

    /// <summary>What "default" means here, from the settings.</summary>
    private bool _fontsFilled;

    /// <summary>The full monospace list is filled on first use, not for every new tab.</summary>
    private void FillFonts()
    {
        if (_fontsFilled)
        {
            return;
        }

        _fontsFilled = true;
        object? selected = FontCombo.SelectedItem;
        foreach (string family in MonospaceFonts.All)
        {
            if (!FontCombo.Items.Contains(family))
            {
                FontCombo.Items.Add(family);
            }
        }

        if (selected is not null)
        {
            FontCombo.SelectedItem = selected;
        }
    }

    private void ShowDefaults()
    {
        CompressionDefaultItem.Content = $"default ({(AppSettings.Current.Compression ? "zlib" : "off")})";
        KeepAliveHint.Text = AppSettings.Current.KeepAliveSeconds > 0
            ? $"seconds, empty for {AppSettings.Current.KeepAliveSeconds}"
            : "seconds, empty is off";
    }

    private void FillTerminalColours()
    {
        TerminalColoursCombo.Items.Add(DefaultSchemeChoice());
        foreach (ColorScheme scheme in Enum.GetValues<ColorScheme>())
        {
            TerminalColoursCombo.Items.Add(new SchemeChoice(scheme));
        }

        TerminalColoursCombo.SelectedIndex = 0;
        TerminalColoursCombo.SelectionChanged += (_, _) =>
        {
            if (TerminalColoursCombo.SelectedIndex > 0)
            {
                _unknownTerminalColours = string.Empty;
            }
        };
    }

    private static SchemeChoice DefaultSchemeChoice() =>
        new(AppSettings.Current.ColorScheme, $"default ({ColorSchemes.DisplayName(AppSettings.Current.ColorScheme)})");

    private void ShowTerminalColours(string colours)
    {
        ColorScheme? scheme = ColorSchemes.Named(colours);
        TerminalColoursCombo.SelectedIndex = scheme is { } named ? (int)named + 1 : 0;
        _unknownTerminalColours = scheme is null ? colours : string.Empty;
    }

    private string FormTerminalColours() => TerminalColoursCombo.SelectedIndex > 0
        ? ColorSchemes.Word((ColorScheme)(TerminalColoursCombo.SelectedIndex - 1))
        : _unknownTerminalColours;

    /// <summary>The settings saved: only what changed is applied again (vetting J-4).</summary>
    public void SettingsChanged(AppSettings before, AppSettings after)
    {
        if (before.ColorScheme != after.ColorScheme)
        {
            bool chosen = TerminalColoursCombo.SelectedIndex <= 0;
            TerminalColoursCombo.Items[0] = DefaultSchemeChoice();
            if (chosen)
            {
                TerminalColoursCombo.SelectedIndex = 0;
            }
        }

        if (before.Compression != after.Compression || before.KeepAliveSeconds != after.KeepAliveSeconds)
        {
            ShowDefaults();
        }

        if (!FontCombo.Items.Contains(AppSettings.Current.TerminalFont))
        {
            FontCombo.Items.Add(AppSettings.Current.TerminalFont);
        }

        if (_terminal is not null &&
            (before.WordDelimiters != after.WordDelimiters || before.ScrollToBottomOnInput != after.ScrollToBottomOnInput))
        {
            string delimiters = AppSettings.Current.WordDelimiters.Contains(' ')
                ? AppSettings.Current.WordDelimiters
                : AppSettings.Current.WordDelimiters + " ";
            _ = TerminalNative.SetWordDelimiters(_terminal, delimiters);
            _ = TerminalNative.SetSnapOnInput(_terminal, AppSettings.Current.ScrollToBottomOnInput);
        }

        if (_terminal is not null && KeywordHighlight.Spec(before, _appliedScheme) != KeywordHighlight.Spec(after, _appliedScheme))
        {
            TerminalNative.SetKeywords(_terminal, KeywordHighlight.Spec(after, _appliedScheme));
        }

        _bridge.ServerSetsClipboard = AppSettings.Current.ServerSetsClipboard;
        if (AppSettings.Current.ServerSetsClipboard && _clipboardBlocked)
        {
            _clipboardBlocked = false;
            UpdateConnectedStatus();
        }

        UpdateAgentForwardingState();
        if (IsConnected && before.AgentForwarding != after.AgentForwarding)
        {
            UpdateConnectedStatus();
        }

        if (IsLocal)
        {
            // A local tab's font is the settings' own pair (PLAN.md 3.15): an edit in its box shows at once.
            _font = AppSettings.Current.LocalFont;
            _fontSize = AppSettings.Current.LocalFontSize;
        }

        ApplyTerminalFont();
        if (_terminal is not null && (before.CursorShape != after.CursorShape || before.CursorBlink != after.CursorBlink))
        {
            // After the theme (which carries the shape): the VT sequence is
            // what a running tab follows (PLAN.md 5).
            ShowSettingsCursor();
        }

        if (before.TabTitle != after.TabTitle)
        {
            RefreshTitle();
            TakeTitle();
        }
    }

    /// <summary>
    /// What the tab's title is made of once it connects: the user, the host and
    /// the saved session's name (none for a target typed into the form).
    /// </summary>
    private void SetTitleParts(string user, string host, int port)
    {
        _titleUser = user;
        _titleHost = host;
        _titlePort = port;
        _titleName = _linkedSession?.Name ?? string.Empty;
        RefreshTitle();
    }

    /// <summary>The title in the settings' tab title mode (PLAN.md 5) and its colour; a tab that never connected stays "new".</summary>
    private void RefreshTitle()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColourName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColourBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasColour)));
        if (_titleHost.Length > 0)
        {
            // A local tab is its program's name in every title mode (PLAN.md 3.15).
            TabTitle = IsLocal
                ? _titleHost
                : TabTitles.For(AppSettings.Current.TabTitle, _titleUser, _titleHost, IsOneOff ? string.Empty : _titleName);
        }

        ShowShellTitle();
        PillTitleChanged(); // the user@host it leaves out may be another
    }

    /// <summary>
    /// A saved session was renamed from <paramref name="from"/> to
    /// <paramref name="to"/>: this tab's jump host, and, when it is linked to the
    /// session, its name, form, title and record follow (PLAN.md 3.1). The tab's
    /// other fields stay: they are its connection.
    /// </summary>
    internal void SessionRenamed(string from, SavedSession to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.Length == 0 || to.Name.Length == 0)
        {
            return;
        }

        // Every tab, linked or not: a jump host by the old name is the new name now.
        bool jumps = string.Equals(FormJump(), from, StringComparison.OrdinalIgnoreCase);
        if (jumps)
        {
            ShowJumpChoices(FormName.Text.Trim(), to.Name);
        }

        _rdpSession = _rdpSession is { } rdp ? Follow(rdp) : null;
        _formFilled = Follow(_formFilled);
        _passwordStateOf = Follow(_passwordStateOf);
        _linkedSession = _linkedSession is { } own ? Follow(own) : null;
        if (_formSnapshot is { } snapshot)
        {
            _formSnapshot = snapshot with
            {
                Form = Follow(snapshot.Form),
                Filled = (Follow(snapshot.Filled.Form), snapshot.Filled.Login),
                Linked = snapshot.Linked is { } tab ? Follow(tab) : null,
                Rdp = snapshot.Rdp is { } last ? Follow(last) : null,
            };
        }

        SavedSession Follow(SavedSession session)
        {
            if (!string.Equals(session.Jump, from, StringComparison.OrdinalIgnoreCase))
            {
                return session;
            }

            jumps = true;
            return session with { Jump = to.Name };
        }

        if (_linkedSession is not { Name.Length: > 0 } linked ||
            !string.Equals(linked.Name, from, StringComparison.OrdinalIgnoreCase))
        {
            if (jumps)
            {
                RecordChanged?.Invoke(); // a typed tab records its jump host
            }

            return;
        }

        SetLinkedSession(to);
        if (string.Equals(FormName.Text.Trim(), from, StringComparison.OrdinalIgnoreCase))
        {
            FormName.Text = to.Name;
        }

        if (_formSnapshot is { } before)
        {
            SavedSession form = string.Equals(before.Form.Name, from, StringComparison.OrdinalIgnoreCase)
                ? before.Form with { Name = to.Name }
                : before.Form;
            SavedSession? linkedBefore = before.Linked is { Name.Length: > 0 } old &&
                string.Equals(old.Name, from, StringComparison.OrdinalIgnoreCase)
                ? to
                : before.Linked;
            _formSnapshot = before with { Form = form, Linked = linkedBefore };
        }

        FormTitle.Text = to.CardName;
        _dialog?.SetTitle(FormTitle.Text);
        if (string.Equals(_titleName, from, StringComparison.OrdinalIgnoreCase))
        {
            _titleName = to.Name;
        }

        RefreshTitle();
        RecordChanged?.Invoke();
    }

    private string FormFont() => FontCombo.SelectedItem is string family && family != DefaultFontItem ? family : string.Empty;

    /// <summary>Empty is 0 (the default size); anything not a number is -1, which validation refuses.</summary>
    private int FormFontSize() =>
        FontSizeField.Text.Trim() is not { Length: > 0 } text ? 0 :
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int size) ? size : -1;

    /// <summary>The terminal's colours: its session's, else the settings' (PLAN.md 3.3).</summary>
    internal ColorScheme TerminalScheme => ColorSchemes.Named(_terminalColours) ?? AppSettings.Current.ColorScheme;

    private void UseTerminalColours(string colours)
    {
        if (_terminalColours == colours)
        {
            return;
        }

        _terminalColours = colours;
        if (_terminal is null)
        {
            TerminalSurface.Background = ThemeBackgroundBrush(TerminalScheme); // until the terminal is made
        }

        ApplyTerminalFont();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TerminalScheme)));
    }

    /// <summary>
    /// The tab's terminal font and colours: its session's, else the settings'
    /// default. Called on connect and when the default changes.
    /// </summary>
    public void ApplyTerminalFont()
    {
        if (_terminal is null)
        {
            return;
        }

        (string Family, int Size) font = TerminalFont();
        ColorScheme scheme = TerminalScheme;
        if (font != _appliedFont || scheme != _appliedScheme)
        {
            if (scheme == _appliedScheme)
            {
                // The font alone: the colours and the cursor that a program has set stay.
                _terminal.SetFont(font.Family, (short)font.Size);
            }
            else
            {
                _bridge.ChangeTheme(() => _terminal.SetTheme(MakeTheme(scheme), font.Family, (short)font.Size, ThemeBackground(scheme)));
                TerminalNative.SetKeywords(_terminal, KeywordHighlight.Spec(AppSettings.Current, scheme));
                FollowFind(); // its marks on the scroll bar have the scheme's yellow
            }

            _cellPixelsKey = default; // a new font can leave the pixels, rows and columns as they were
            TerminalSurface.Background = ThemeBackgroundBrush(scheme);
            _appliedFont = font;
            _appliedScheme = scheme;
        }
    }

    /// <summary>The session's font, else the settings', with the tab's zoom.</summary>
    private (string Family, int Size) TerminalFont()
    {
        int size = _fontSize > 0 ? _fontSize : AppSettings.Current.TerminalFontSize;
        return (_font.Length > 0 ? _font : AppSettings.Current.TerminalFont,
            Math.Clamp(size + _zoom, AppSettings.MinFontSize, AppSettings.MaxFontSize));
    }

    /// <summary>That many points bigger (above 0) or smaller (below), or back to the tab's size (0).</summary>
    internal void Zoom(int step)
    {
        int size = _fontSize > 0 ? _fontSize : AppSettings.Current.TerminalFontSize;
        _zoom = step == 0 ? 0 : Math.Clamp(_zoom + step, AppSettings.MinFontSize - size, AppSettings.MaxFontSize - size);
        ApplyTerminalFont();
    }

    private void FormSave_Click(object sender, RoutedEventArgs e)
    {
        if (SaveForm(keepPassword: false) && IsPending)
        {
            HideForm();
            SavedPending?.Invoke();
        }
    }

    private async void FormSaveConnect_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveForm(keepPassword: true))
        {
            return;
        }

        if (IsConnected)
        {
            // The save is done; replacing a live connection is asked first.
            AskReconnect();
            return;
        }

        // Save & Connect connects as Open does: the form closes at once, and
        // the tab carries progress, questions and failure (_connectFromForm is
        // also what decides where a question is asked).
        _connectFromForm = false;
        HideForm();
        if (IsPending)
        {
            ConnectRequested?.Invoke();
            return;
        }

        GoToOwnWindow();
        _ = await ConnectAsync();
    }

    /// <summary>A connect from the form takes a tab whose box is ticked to its own window (PLAN.md 7.2).</summary>
    private void GoToOwnWindow()
    {
        if (WantsOwnWindow && Window.GetWindow(this) is MainWindow window)
        {
            window.GiveOwnWindow(this);
        }
    }

    /// <summary>
    /// Writes what was changed in the form into the tab's session (renamed if the
    /// name changed) or, after New, the form as a new one, then the password
    /// (PLAN.md 3.1). The form then shows what was written. With
    /// <paramref name="keepPassword"/> the typed password stays for a connect.
    /// </summary>
    private bool SaveForm(bool keepPassword)
    {
        if (_savedReadOnly)
        {
            ShowMessage(SessionsUnread + _savedError, "Bad");
            return false;
        }

        string? originalName = _linkedSession is { Name.Length: > 0 } linked ? linked.Name : null;
        string name = FormName.Text.Trim();
        if (name.Length == 0)
        {
            if (!TryFormTarget(out string target, out string targetError))
            {
                ShowMessage(targetError, "Bad");
                return false;
            }

            name = UniqueName(SuggestedName(target));
            FormName.Text = name;
        }

        if (!TryReadFields(name, out SavedSession form, out string error))
        {
            ShowMessage(error, "Bad");
            return false;
        }

        LoadSavedSessions(); // the page or another tab may have changed the file
        // The file's own order is the drawer's order; _savedSessions is sorted
        // for the form's lists (PLAN.md 4.2).
        IReadOnlyList<SavedSession> before = _savedStore.LoadIfChanged().Sessions;
        var sessions = before.ToList();
        int index = originalName is null
            ? -1
            : sessions.FindIndex(item => string.Equals(item.Name, originalName, StringComparison.OrdinalIgnoreCase));
        bool savesPassword = form.Auth == SavedSessionAuth.Password &&
            SavePasswordCheck.IsChecked == true && PasswordField.Password.Length > 0;
        SavedSession session = form;
        if (index >= 0)
        {
            session = SessionMerge.Merge(sessions[index], _formFilled, form);
            if (savesPassword)
            {
                // A password typed to be saved is for the login the form shows,
                // whoever put it there and wherever the session went meanwhile.
                session = session with
                {
                    Host = form.Host,
                    Port = form.Port,
                    User = form.User,
                    AskUser = form.AskUser,
                    Auth = form.Auth,
                    KeyPath = form.KeyPath,
                    Jump = form.Protocol == SessionProtocol.Rdp ? form.Jump : session.Jump, // part of its password's name, as the gateway is
                    Rdp = session.Rdp with { Gateway = form.Rdp.Gateway, GatewayUser = form.Rdp.GatewayUser },
                };
            }
        }

        if (!SavedSession.TryValidate(session, _savedSessions.ToList(), out error))
        {
            if (FormCanConnect()) // if not, it has named the field and gone to it
            {
                ShowMessage(error, "Bad");
            }

            return false;
        }

        if (savesPassword &&
            (session.Protocol == SessionProtocol.Rdp ? session.User.Trim().Length == 0 : session.EffectiveUser.Length == 0))
        {
            // Saved passwords are kept per user@host; asking leaves no user.
            ShowMessage("a saved password needs a user", "Bad");
            UserField.Focus();
            return false;
        }

        (IReadOnlyList<SavedSession> ordered, int startupOrder) =
            SavedSessionStore.StartupForForm(sessions, originalName, session.Startup);
        sessions = [.. ordered];
        if (sessions.Where((_, i) => i != index).Any(item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowMessage($"a saved session named '{session.Name}' already exists", "Bad");
            return false;
        }

        if (index < 0 && sessions.Count >= SavedSessionStore.MaxSessions)
        {
            ShowMessage("2,000 saved sessions is the limit", "Bad");
            return false;
        }

        SavedSession? original = index >= 0 ? sessions[index] : null;
        session = session with
        {
            StartupOrder = startupOrder,
            StartupActive = original is { StartupActive: true } && session.Startup,
        };

        if (index >= 0)
        {
            sessions[index] = session;
        }
        else
        {
            sessions.Add(session);
        }

        // A renamed jump host is renamed where it is used, in the same write
        // (V25): import already does that, and nothing else would say so until
        // the session through it failed to connect.
        if (originalName is { } previous && !string.Equals(previous, session.Name, StringComparison.OrdinalIgnoreCase))
        {
            for (int at = 0; at < sessions.Count; at++)
            {
                if (at != index && string.Equals(sessions[at].Jump, previous, StringComparison.OrdinalIgnoreCase))
                {
                    sessions[at] = sessions[at] with { Jump = session.Name };
                }
            }
        }

        try
        {
            _savedStore.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowMessage($"saved sessions could not be written · {ex.Message}", "Bad");
            return false;
        }

        string? layoutsError = null;
        if (originalName is { } previousName && !string.Equals(previousName, session.Name, StringComparison.OrdinalIgnoreCase))
        {
            SessionWindows.Renamed(previousName, session.Name);

            // The open tabs follow the new name: their jump hosts, forms, pills
            // and records; a Duplicate has the link too, so it follows.
            foreach (MainWindow window in AppWindows.All)
            {
                HashSet<SessionView> views = [];
                foreach (IAppTab tab in window.Tabs.ToArray())
                {
                    if (tab is SessionView view)
                    {
                        views.Add(view);
                    }
                    else if (tab is FileView file)
                    {
                        // A file tab can outlive its terminal tab: the terminal is
                        // then no longer in Tabs, so follow it through the file tab.
                        views.Add(file.Terminal);
                    }
                }

                foreach (SessionView view in views)
                {
                    view.SessionRenamed(previousName, session);
                }
            }

            try
            {
                new SavedLayouts().SessionRenamed(previousName, session.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                layoutsError = ex.Message;
            }
        }

        string message = $"saved {session.Name}";
        try
        {
            SaveFormPassword(original, session, before, sessions);
        }
        catch (Win32Exception ex)
        {
            message = $"saved {session.Name}, but {ex.Message}";
        }

        if (session.Protocol == SessionProtocol.Ssh && _rdpView is null)
        {
            UseTerminalColours(session.TerminalColours); // as the session's other tabs do
        }

        if (IsConnected)
        {
            if (session.Protocol == SessionProtocol.Rdp || _rdpView is not null)
            {
                message += " · in use at the next connect"; // a remote desktop has no font
            }
            else
            {
                // As the message says (review F044).
                _font = session.Font;
                _fontSize = session.FontSize;
                ApplyTerminalFont();
                bool newCommand = _session is { } live && live.FilesCommand != session.FilesCommand;
                if (newCommand)
                {
                    // Files (SFTP) opens a channel of its own: no reason to end the shell for it. An open file tab keeps the old one's.
                    _session!.FilesCommand = session.FilesCommand;
                }

                message += $" · the font{(newCommand ? ", colours and the files command" : " and colours")} change now, the rest at the next connect";
            }
        }

        if (layoutsError is not null)
        {
            // The session is saved all the same; only its layouts keep the old name.
            message += message.Contains(", but ", StringComparison.Ordinal)
                ? $" · the layouts keep the old name · {layoutsError}"
                : $", but the layouts keep the old name · {layoutsError}";
        }

        bool forwardsEdited = session.Protocol == SessionProtocol.Ssh && form.Forwards != _formFilled.Forwards;
        if (_forwardsBaselineSet && (forwardsEdited || original is null))
        {
            _forwardsBaseline = form.Forwards;
        }

        if (forwardsEdited)
        {
            _savedForwards = [.. _formForwards];
            if (!IsConnected && !IsConnecting)
            {
                TakeSavedForwards();
            }
        }

        LoadSavedSessions();
        ShowSaved(
            _savedSessions.FirstOrDefault(item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase)) ?? session,
            form,
            keepPassword);
        if (_formSnapshot is not null)
        {
            // Cancel after Save keeps what was saved.
            _formSnapshot = (_formFilled, (_formFilled, _formLogin), _linkedSession, session.Protocol == SessionProtocol.Rdp ? session : null);
            RecordChanged?.Invoke(); // the one that filling the form raised came before this
        }

        TabForwardsChanged?.Invoke();
        MainWindow.RefreshColours(); // the session's other tabs too

        FormTitle.Text = session.CardName;
        ShowMessage(message, message.Contains(", but ", StringComparison.Ordinal) ? "Bad" : "Dim");
        return true;
    }

    /// <summary>
    /// The form after Save: the session as it was written, with the tab's own
    /// forwards and the user typed in its terminal. For Save &amp; Connect the typed
    /// passwords stay, when they are for the login that <paramref name="form"/> showed.
    /// </summary>
    private void ShowSaved(SavedSession session, SavedSession form, bool keepPassword)
    {
        string typed = PasswordField.Password;
        string proxyTyped = ProxyPasswordField.Password;
        string gatewayTyped = GatewayPasswordField.Password;
        (bool passphrase, string keyPath) = (_passphraseMode, _keyPath);
        ApplySavedSession(session);
        SyncFormForwards();
        if (session is { Protocol: SessionProtocol.Ssh, AskUser: true, User.Length: 0 } && form.User.Length > 0)
        {
            // Not asked for again when this tab reconnects.
            UserField.Text = form.User;
            _formFilled = _formFilled with { User = form.User };
            if (!IsConnected)
            {
                _titleUser = form.User;
                RefreshTitle();
            }
        }

        if (!keepPassword)
        {
            return;
        }

        if (typed.Length > 0 &&
            string.Equals(CredentialTargetOf(_formFilled), CredentialTargetOf(form), StringComparison.OrdinalIgnoreCase))
        {
            if ((_formFilled.Auth, _formFilled.KeyPath) != (form.Auth, form.KeyPath))
            {
                // This connect logs in with what was typed, so with the method it was typed for.
                AuthCombo.SelectedIndex = (int)form.Auth;
                ChooseKey(KeyPathField, _keys, form.KeyPath);
                _formFilled = _formFilled with { Auth = form.Auth, KeyPath = form.KeyPath };
            }

            if (passphrase)
            {
                (_passphraseMode, _keyPath) = (true, keyPath);
                ApplyAuthVisibility();
            }

            PasswordField.Password = typed;
        }

        if (_formFilled.Proxy == form.Proxy)
        {
            ProxyPasswordField.Password = proxyTyped;
        }

        if (string.Equals(_formFilled.GatewayCredentialTarget, form.GatewayCredentialTarget, StringComparison.OrdinalIgnoreCase))
        {
            GatewayPasswordField.Password = gatewayTyped;
        }
    }

    /// <summary>
    /// The password half of Save: ticked with a typed password saves it; a tick
    /// the app set for a saved password and the user took away forgets it; else
    /// it stays, and a changed target takes it along unless the new target has
    /// one of its own.
    /// </summary>
    private void SaveFormPassword(SavedSession? original, SavedSession session, IReadOnlyList<SavedSession> before, List<SavedSession> sessions)
    {
        // The others first: this session may be their jump host. One of them refused does not keep this one's back.
        Win32Exception? refused = null;
        try
        {
            SavedPasswords.FollowJumpHosts(before, sessions, except: session.Name);
        }
        catch (Win32Exception ex)
        {
            refused = ex;
        }

        // A typed proxy password is kept with the session's proxy; one no
        // saved session uses any more is forgotten.
        if (session.ParsedProxy is { User.Length: > 0 } proxy && ProxyPasswordField.Password.Length > 0)
        {
            SavedPasswords.Write(proxy.CredentialTarget, ProxyPasswordField.Password);
        }

        // A gateway's likewise.
        if (session.GatewayCredentialTarget is { Length: > 0 } gateway && GatewayPasswordField.Password.Length > 0)
        {
            SavedPasswords.Write(gateway, GatewayPasswordField.Password);
        }

        if (original is not null)
        {
            SavedPasswords.ForgetUnusedProxy(original, sessions);
        }

        string typed = PasswordField.Password;
        bool save = SavePasswordCheck.IsChecked == true;
        string target = SavedPasswords.CredentialTargetOf(session, sessions);

        // The target whose password was this session's; a session with another method has none, only an address.
        string leftTarget = original is null ? string.Empty : SavedPasswords.CredentialTargetOf(original, before);
        string originalTarget = original is { Auth: SavedSessionAuth.Password } ? leftTarget : string.Empty;
        string filledTarget = SavedPasswords.CredentialTargetOf(_formFilled, before);
        if (session.Auth == SavedSessionAuth.Password)
        {
            if (save && typed.Length > 0)
            {
                SavedPasswords.Write(target, typed);
            }
            else if (!save && _tickedTarget.Length > 0)
            {
                SavedPasswords.Delete(_tickedTarget);
                if (Same(target, originalTarget))
                {
                    // Another tab may have moved the session, and its password, meanwhile.
                    SavedPasswords.Delete(target);
                }
            }
            else if (originalTarget.Length > 0 && !string.Equals(originalTarget, target, StringComparison.Ordinal) &&
                     // Capitals alone: the same one, by its new name, unless another session logs in by the old one.
                     (Same(originalTarget, target)
                         ? !sessions.Any(other => string.Equals(SavedPasswords.CredentialTargetOf(other, sessions), originalTarget, StringComparison.Ordinal))
                         : !SavedPasswords.Exists(target)) &&
                     SavedPasswords.Read(originalTarget) is { } kept)
            {
                SavedPasswords.Write(target, kept);
            }
        }

        // Back at the target the form was filled with, from one it never showed:
        // the password saved there meanwhile is not this Save's to forget.
        bool wentBack = Same(target, filledTarget) && !Same(leftTarget, filledTarget);

        // Capitals alone move a session that finds its password by its login (ME is not me there), not one that has its own.
        bool moved = original is not null && !(original.Auth == SavedSessionAuth.Password || session.Auth == SavedSessionAuth.Password
            ? Same(leftTarget, target)
            : string.Equals(leftTarget, target, StringComparison.Ordinal));
        if (original is not null && moved && !wentBack)
        {
            SavedPasswords.ForgetLeft(original, before, sessions);
        }
        else if (originalTarget.Length > 0 && session.Auth != SavedSessionAuth.Password)
        {
            SavedPasswords.ForgetUnused(originalTarget, sessions);
        }

        if (refused is not null)
        {
            throw refused;
        }

        static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The key list's first entry: the keys OpenSSH tries without -i.</summary>
    public const string DefaultKey = "default";

    /// <summary>
    /// Keys are picked, never typed: <c>default</c>, the <c>~/.ssh/id_*</c>
    /// files, or a file chosen with Browse… (PLAN.md 3.1). A saved path not
    /// in the list yet is added so it shows.
    /// </summary>
    public static void ChooseKey(ComboBox combo, ObservableCollection<string> choices, string path)
    {
        ArgumentNullException.ThrowIfNull(combo);
        ArgumentNullException.ThrowIfNull(choices);
        string value = string.IsNullOrWhiteSpace(path) ? DefaultKey : path.Trim();
        if (!choices.Contains(value))
        {
            // Above New Key…, which stays last (PLAN.md 2.3).
            int newKey = choices.IndexOf(KeyChoices.NewKey);
            choices.Insert(newKey >= 0 ? newKey : choices.Count, value);
        }

        combo.SelectedItem = value;
    }

    /// <summary>The picked key path; empty for <c>default</c>.</summary>
    public static string ChosenKey(ComboBox combo) =>
        combo?.SelectedItem is string value && value != DefaultKey ? value : string.Empty;

    /// <summary>
    /// The key list's New Key… (PLAN.md 2.3): the new key box as a page of
    /// the connection dialog; a made key is picked in the list, nothing saved.
    /// </summary>
    private void OpenNewKey()
    {
        if (_dialog is not { } dialog || dialog.Page is NewKeyPage)
        {
            return;
        }

        var page = new NewKeyPage();
        _newKeyPage = page;
        Action back = () => { };
        back = () =>
        {
            if (!ReferenceEquals(_newKeyPage, page))
            {
                return;
            }

            dialog.PageBackRequested -= back;
            _newKeyPage = null;
            dialog.ShowForm();
            KeyPathField.Focus();
        };
        page.CancelRequested += back;
        page.Made += path =>
        {
            KeyChoices.Remember(path);
            RefreshKeys();
            ChooseKey(KeyPathField, _keys, Session.DisplayKey(path));
            back();
        };
        dialog.PageBackRequested += back;
        dialog.ShowPage(page, $"new key · {FormTitle.Text}");
    }

    private NewKeyPage? _newKeyPage;

    /// <summary>Install Public Key… (PLAN.md 2.3) is offered: a connected SSH tab whose account has a shell, which runs its command.</summary>
    internal bool CanInstallPublicKey => IsConnected && !IsRdp && !IsLocal && _session is { HasShell: true };

    /// <summary>
    /// Install Public Key… from the tab menu (PLAN.md 2.3): the install box
    /// over the window, the key list with New Key… as a page of it.
    /// </summary>
    internal void InstallPublicKeyFromMenu()
    {
        if (!CanInstallPublicKey || _session is not { } session || Window.GetWindow(this) is not { } owner || _installDialog is not null)
        {
            return;
        }

        SavedSession? linked = _linkedSession is { Name.Length: > 0 } saved && !IsSharedShell ? saved : null;
        string startKey = linked is { Auth: SavedSessionAuth.Key } ? linked.KeyPath : AuthCombo.SelectedIndex == (int)SavedSessionAuth.Key ? ChosenKey(KeyPathField) : string.Empty;
        string where = $"{session.User}@{session.Host}";
        var page = new InstallKeyPage(
            where,
            startKey,
            () => _savedSessions,
            line => (session.InstallPublicKey(line, out string? refusal), refusal),
            linked?.Name,
            linked is null ? null : path => UseKeyFor(linked.Name, path),
            path => linked is { Auth: SavedSessionAuth.Key } && string.Equals(Session.ResolveKeyPath(linked.KeyPath), path, StringComparison.OrdinalIgnoreCase));
        var dialog = new ModalDialog(owner, page, $"install public key · {TabTitle}", "InstallKeyDialog");
        _installDialog = dialog;
        void Close()
        {
            if (!ReferenceEquals(_installDialog, dialog))
            {
                return;
            }

            _installDialog = null;
            dialog.CloseForm();
            FocusTerminal();
        }

        page.CloseRequested += Close;
        dialog.Cancelled += Close;
        page.NewKeyRequested += () =>
        {
            var keyPage = new NewKeyPage();
            Action back = () => { };
            back = () =>
            {
                dialog.PageBackRequested -= back;
                dialog.ShowForm();
            };
            keyPage.CancelRequested += back;
            keyPage.Made += path =>
            {
                back();
                page.KeyMade(path);
            };
            dialog.PageBackRequested += back;
            dialog.ShowPage(keyPage, $"new key · {TabTitle}");
        };
        dialog.ShowOver();
    }

    private ModalDialog? _installDialog;

    /// <summary>Use key for <paramref name="name"/>: the saved session logs in with the key file from now on.</summary>
    private string? UseKeyFor(string name, string path)
    {
        List<SavedSession> sessions = [.. _savedStore.Read().Sessions];
        int index = sessions.FindIndex(session => string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return $"{name} is no longer a saved session";
        }

        SavedSession original = sessions[index];
        SavedSession changed = original with { Auth = SavedSessionAuth.Key, KeyPath = Session.DisplayKey(path) };
        sessions[index] = changed;
        try
        {
            _savedStore.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"saved sessions could not be written · {ex.Message}";
        }

        // As the form's Save: a password no saved session uses any more is forgotten.
        if (original.Auth == SavedSessionAuth.Password)
        {
            try
            {
                SavedPasswords.ForgetUnused(original.Target, sessions);
            }
            catch (Win32Exception)
            {
                // Credential Manager refused; the key is in use either way.
            }
        }

        _linkedSession = changed;
        AuthCombo.SelectedIndex = (int)SavedSessionAuth.Key;
        ChooseKey(KeyPathField, _keys, changed.KeyPath);
        _formFilled = _formFilled with { Auth = SavedSessionAuth.Key, KeyPath = ChosenKey(KeyPathField) };
        _formLogin = _formLogin with { Auth = _formFilled.Auth, KeyPath = _formFilled.KeyPath }; // the file has it too
        LoadSavedSessions();
        return null;
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            RestoreDirectory = true,
            InitialDirectory = Session.KeyDirectory,
            CheckFileExists = true,
            Filter = "All files|*.*",
        };
        Window? owner = Window.GetWindow(ConnectScreen); // the form's dialog, not the window under it
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
        {
            KeyChoices.Remember(dialog.FileName);
            ChooseKey(KeyPathField, _keys, Session.DisplayKey(dialog.FileName));
        }
    }


    private static string SuggestedName(string target)
    {
        string name;
        try
        {
            (string user, string host, _) = Session.ParseTarget(target);
            name = $"{user}@{host}";
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            name = target.Trim().TrimStart('@');
        }

        name = name.Length == 0 ? "session" : name;
        return name.Length > 60 ? name[..60] : name;
    }

    private string UniqueName(string name)
    {
        string baseName = name.Length > 55 ? name[..55] : name;
        string candidate = baseName;
        for (int suffix = 2; _savedSessions.Any(
                 session => string.Equals(session.Name, candidate, StringComparison.OrdinalIgnoreCase));
             suffix++)
        {
            candidate = $"{baseName} ({suffix})";
        }

        return candidate;
    }
    public void DisposeSession()
    {
        _life.Closed();
        LeaveAgentQuestions();
        if (_forwardsGroup is { } group && ReferenceEquals(group.Owner, this))
        {
            group.Owner = null; // its Duplicates may start the forwards now
        }

        // A closed tab stops its sweep: an active Forever clock keeps the
        // render loop and the whole view alive (A-4).
        StopBusy();
        _passingTimer.Stop();
        _findFollowTimer.Stop();
        _markingTimer.Stop();
        PasteBox.IsOpen = false;
        DetachPasteBoxWindow();
        // A closed tab stops its AFTER LOGIN lines: nothing more is written (PLAN.md 3.4).
        _loginCommandsRun?.Cancel();
        _loginCommandsRun = null;
        _loginReuse?.Dispose();
        _loginReuse = null;
        _pendingReuse?.Dispose();
        _pendingReuse = null;
        _pendingRdpLogin = null;
        if (_rdpHostKeyRequest is { } hostKeyRequest)
        {
            // The connect thread is waiting on the jump host's key: release it
            // with a decline so closing the tab leaves nothing blocked.
            AnswerRdpHostKey(hostKeyRequest, accepted: false);
        }

        if (_rdpJumpLoginRequest is { } jumpLoginRequest)
        {
            // Likewise for the jump host's password page.
            AnswerRdpJumpLogin(jumpLoginRequest, null);
        }

        StopWaitingForRdpLoginOwner();
        StopWaitingForRdpHostKeyOwner();
        StopWaitingForRdpJumpLoginOwner();
        CloseRdpLogin();
        HideForm();
        ForgetRdpPendingSave();
        ForgetRdpGatewayLogin();

        // First, before anything is destroyed: the session's reader thread
        // stops delivering here. The network teardown below runs in the
        // background and a session that is still receiving (a tab closed
        // mid-flood) kept feeding a terminal whose window was gone, which
        // ended the app.
        _bridge.Detach();
        if (_session is { } live)
        {
            live.DataReceived -= _bridge.Output;
            live.DataReceived -= NoteShellFirstOutput;
            live.ShellEndedAtOnce -= OnShellEndedAtOnce;
            live.ForwardsChanged -= OnForwardsChanged;
            live.AgentSignatureUsed -= OnAgentSignatureUsed;
            live.ChannelRefused -= OnChannelRefused;
            live.SharedLeft -= OnSharedLeft;
            live.Backlog.Full -= OnBacklogFull;
        }

        // Not Cancel: the connect would go on, and close a jump host's connection, on this thread.
        _ = _connectCancel?.CancelAsync();
        _connectCancel = null;
        CancelConnectButton.Visibility = Visibility.Collapsed;
        StopReconnect();
        _titleTimer.Stop();
        ResetActivity();

        // The log's own thread writes its tail and the stopped line; the end of
        // the app waits for that (App.OnExit, vetting R45-1).
        StopLog(update: false);
        _bridge.Shell = null;
        if (_local is { } localShell)
        {
            _local = null;
            _ = localShell.DisposeAsync().AsTask();
        }
        if (_mouseFilter is not null)
        {
            ComponentDispatcher.ThreadFilterMessage -= _mouseFilter;
            _mouseFilter = null;
        }

        Session? session = _session;
        _session = null;
        StopLatencyTimer();
        CancelRdpCauseCheck();

        // The tunnel goes first, then the control, before its host is removed.
        DisposeRdpTunnel();
        RdpView? rdp = _rdpView;
        _rdpView = null;
        if (rdp is not null)
        {
            LeaveRdpView(rdp);
            rdp.Dispose();
            RdpHost.Content = null;
        }

        _scrollChangedSubscription?.Dispose();
        _scrollChangedSubscription = null;
        _scrollHelpQueued = false;
        ClearHover();
        if (_terminalHost is not null)
        {
            _terminalHost.MessageHook -= TerminalMessageHook;
        }

        if (_terminal is not null)
        {
            HwndHost? host = _terminalHost;
            _terminal = null;
            _terminalHost = null;
            _terminalHwnd = IntPtr.Zero;
            TerminalHost.Content = null;
            host?.Dispose();
        }

        // The UI side is detached; the network teardown may block on the
        // channel-close timeout, so it runs on the thread pool and the tab (or
        // the window) does not wait for it.
        if (session is not null)
        {
            _ = DisposeSessionAsync(session);
        }
    }

    private static async Task DisposeSessionAsync(Session session)
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or IOException)
        {
            // Closing the tab does not need a reason.
        }
    }

    // ------------------------------------------------------------------ connect

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsPending)
        {
            if (!FormCanConnect())
            {
                return; // no tab for a form that cannot connect
            }

            _connectFromForm = true;
            ConnectRequested?.Invoke();
            return;
        }

        if (IsConnected)
        {
            // A live connection is only replaced once the user agrees, and by a form that can connect.
            if (FormCanConnect())
            {
                AskReconnect();
            }

            return;
        }

        _connectFromForm = true;
        _ = await ConnectAsync();
    }

    /// <summary>
    /// Connect or Save &amp; Connect on a connected tab: the tab's question asks
    /// before the live connection is replaced. Cancel changes nothing; Reconnect
    /// closes the form and connects again in this tab as Reconnect does.
    /// </summary>
    private void AskReconnect()
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        var question = new Question
        {
            Text = $"reconnect {TabTitle} with these settings?",
            Action = "Reconnect",
            OnYes = () => _ = ReconnectNowAsync(),
            Tab = this,
            Source = QuestionSource.User,
            AllowOverModal = true,
        };
        if (window.Ask(question))
        {
            _reconnectQuestion = question;
        }
    }

    /// <summary>The form's question before it replaces a live connection: it goes with the form.</summary>
    private Question? _reconnectQuestion;

    /// <summary>Reconnect on demand: drop the live session, then connect again in this tab.</summary>
    private async Task ReconnectNowAsync()
    {
        if (!FormCanConnect())
        {
            return; // changed since the question was asked
        }

        _connectFromForm = false;
        HideForm();
        if (FormIsRdp)
        {
            // The question says "with these settings": read the form as Connect does.
            string formName = FormName.Text.Trim() is { Length: > 0 } typed ? typed : "tab";
            _ = TryReadForm(formName, out SavedSession rdpSession, out _);
            await DropLiveConnectionAsync();
            GoToOwnWindow();
            _ = await ConnectRdpAsync(rdpSession);
            return;
        }

        await DropLiveConnectionAsync();
        _tabForwards = [.. _formForwards]; // "with these settings": they are the tab's set from here on
        _savedForwards = null;
        LeaveForwardsGroup();
        GoToOwnWindow();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    /// <summary>The connect is through: the form it came from closes, and its tab goes where the box says once this has run.</summary>
    private void CloseConnectedForm()
    {
        if (FormStays)
        {
            return;
        }

        bool fromForm = IsFormShown;
        HideForm();
        if (fromForm)
        {
            RecordChanged?.Invoke(); // until now the record was the tab's from before the form
            _ = Dispatcher.BeginInvoke(GoToOwnWindow);
        }
    }

    /// <summary>Drops the tab's live connection without ending the tab (PLAN.md 3.7).</summary>
    private async Task DropLiveConnectionAsync()
    {
        if (_rdpView is not null) // what is connected: the form may say the other protocol by now
        {
            DisposeRdpView();
            _life.Paused();
            ResetActivity();
            RefreshActivityMark();
            ShowPhase();
            return;
        }

        Session? old = _session;
        if (old is not null)
        {
            old.ShellEndedAtOnce -= OnShellEndedAtOnce;
            old.DataReceived -= _bridge.Output; // its shell may print until it has closed
            old.DataReceived -= NoteShellFirstOutput;
            old.ForwardsChanged -= OnForwardsChanged;
            old.AgentSignatureUsed -= OnAgentSignatureUsed;
            old.ChannelRefused -= OnChannelRefused;
            old.SharedLeft -= OnSharedLeft;
            old.Backlog.Full -= OnBacklogFull;
        }

        StopLog(update: false); // one file per connection (PLAN.md 4.1)
        _session = null; // from here on its end is not the tab's: OnSessionClosed
        _bridge.Shell = null;
        _life.Paused();
        StopLatencyTimer();
        if (old is not null)
        {
            SetStatus("closing the old connection…", DimBrush); // some seconds on a line that is dead
            StartBusy();
            await DisposeSessionAsync(old);
            StopBusy();
        }

        ResetActivity();
        RefreshActivityMark();
        ResetTerminalModes();
    }

    /// <summary>The owner made this view a tab: connect now, as the form's Connect does while the dialog stays open.</summary>
    internal Task StartConnectAsync()
    {
        // Save & Connect has already closed the form; its connect runs as Open's.
        _connectFromForm = IsFormShown;
        _editsSaved = false;
        RefreshFormButtons();
        return ConnectAsync();
    }

    private void CancelConnect_Click(object sender, RoutedEventArgs e)
    {
        if (IsConnecting)
        {
            CancelConnect();
        }
    }

    /// <summary>
    /// Cancel and Escape while connecting. An RDP control that is dialling
    /// hears no token: the tab ends it itself, as any other end (review F039).
    /// </summary>
    private void CancelConnect()
    {
        // Not Cancel: the connect would go on, and close a jump host's connection, on this thread.
        _ = _connectCancel?.CancelAsync();
        _dropRdpCertificateQuestion?.Invoke(); // the attempt waits for its answer, not for the token
        if (IsRdp && _rdpView is not null)
        {
            OnRdpEnded(new RdpEnd("connect cancelled", Failed: false));
        }
    }

    /// <summary>An RDP connect cancelled before its control started: the tab ends, and its tunnel with it.</summary>
    private bool EndCancelledRdp()
    {
        if (!IsClosed)
        {
            _life.Ended();
            ClearBadge();
            ShowMessage("connect cancelled", "Dim");
            SetStatus("not connected", DimBrush);
            ShowConnectScreen();
            DisposeRdpTunnel();
        }

        return false;
    }

    /// <summary>
    /// Says on the status line that the login waits for its turn at a server (PLAN.md 3.6), and
    /// once it has come what stands there now.
    /// </summary>
    private Action<string?> LoginTurnLine(CancellationToken connect)
    {
        (string text, Brush brush) = _underPassingWord is { } under ? (under.Text, under.Brush) : (StatusText.Text, StatusText.Foreground);
        return host => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed || !IsConnecting || connect.IsCancellationRequested)
            {
                return;
            }

            if (host is null)
            {
                SetStatus(text, brush);
            }
            else
            {
                SetStatus($"waiting · {LoginTurns.AtOnce} other tabs are logging in to {host}", DimBrush);
            }
        });
    }

    /// <summary>A connect begins, or goes on after a question of its own: Cancel replaces Connect.</summary>
    private void BeginConnect()
    {
        _life.ConnectStarted();
        ShowPhase();
    }

    /// <summary>
    /// What of the form can be used now, and what Enter does in it (PLAN.md 3.1): a connect
    /// from the form locks it, so that the fields stay what the tab connects with; Enter
    /// connects, or saves in the drawer's Edit.
    /// </summary>
    private void RefreshFormButtons()
    {
        bool locked = IsConnecting && _connectFromForm;
        FormPanel.IsEnabled = !locked;
        ConnectButton.IsEnabled = !IsConnecting;
        SaveSessionButton.IsEnabled = !locked && !_savedReadOnly;
        SaveConnectButton.IsEnabled = !IsConnecting && !_savedReadOnly;
        SaveSessionButton.IsDefault = _editsSaved;
        ConnectButton.IsDefault = !_editsSaved;
    }

    /// <summary>
    /// The form's fields as an SSH connect takes them. One that is wrong is named on the
    /// message line and gets the keyboard; nothing of the tab is changed.
    /// </summary>
    private bool TryReadConnect(out string target, out SavedSession advanced, out ProxySetting? proxy, out JumpHost? jump)
    {
        advanced = new SavedSession();
        proxy = null;
        jump = null;
        if (!TryFormTarget(out target, out string targetError))
        {
            ShowMessage(targetError, "Bad");
            TargetField.Focus();
            return false;
        }

        int fontSize = FormFontSize();
        if (fontSize != 0 && fontSize is < AppSettings.MinFontSize or > AppSettings.MaxFontSize)
        {
            ShowMessage($"font size must be {AppSettings.MinFontSize}–{AppSettings.MaxFontSize}", "Bad");
            FontSizeField.Focus();
            return false;
        }

        advanced = new SavedSession
        {
            Jump = FormJump(),
            WakeMac = WakeMacField.Text.Trim(),
            WakeWait = FormWakeWait(),
            KeepAlive = FormKeepAlive(),
            Compression = FormCompression(),
            OlderAlgorithms = OlderAlgorithmsCheck.IsChecked == true,
            Environment = EnvironmentField.Text,
            LoginCommands = LoginCommandsField.Text,
            FilesCommand = FilesCommandField.Text.Trim(),
            Commands = SessionCommandsField.Text,
            Forwards = FormForwardsText,
            Proxy = ProxyField.Text,
            ForwardAgent = AppSettings.Current.AgentForwarding && ForwardAgentCheck.IsChecked == true,
            ForwardAllAgentKeys = AppSettings.Current.AgentForwarding && ForwardAgentCheck.IsChecked == true && AgentAllKeysCheck.IsChecked == true,
            X11 = X11Field.Text,
        };

        if (advanced.KeepAlive is < 0 or > AppSettings.MaxKeepAlive)
        {
            ShowAdvanced(true);
            ShowMessage($"keepalive must be 0–{AppSettings.MaxKeepAlive} seconds", "Bad");
            KeepAliveField.Focus();
            return false;
        }

        // A typed form's wake fields get the checks a saved session gets (PLAN.md 3.14).
        if (advanced.WakeMac.Length > 0 && !Wake.TryParseMac(advanced.WakeMac, out _))
        {
            ShowAdvanced(true);
            ShowMessage("wake MAC is not a MAC address (aa:bb:cc:dd:ee:ff)", "Bad");
            WakeMacField.Focus();
            return false;
        }

        if (advanced.WakeWait is < 5 or > 600)
        {
            ShowAdvanced(true);
            ShowMessage("wake wait is 5 to 600 seconds", "Bad");
            WakeWaitField.Focus();
            return false;
        }

        if (!SavedSession.TryParseEnvironment(advanced.Environment, out _, out string environmentError))
        {
            ShowAdvanced(true);
            ShowMessage(environmentError, "Bad");
            EnvironmentField.Focus();
            return false;
        }

        if (!SavedSession.TryParseLoginCommands(advanced.LoginCommands, out _, out string loginCommandsError))
        {
            ShowAdvanced(true);
            ShowMessage(loginCommandsError, "Bad");
            LoginCommandsField.Focus();
            return false;
        }

        if (!FilesCommand.IsValid(advanced.FilesCommand))
        {
            ShowAdvanced(true);
            ShowMessage(FilesCommand.Rule, "Bad");
            FilesCommandField.Focus();
            return false;
        }

        if (!PortForward.TryParseAll(advanced.Forwards, out _, out string forwardError))
        {
            ShowAdvanced(true);
            ShowMessage(forwardError, "Bad");
            EditForwardsButton.Focus();
            return false;
        }

        if (!X11Display.TryParse(advanced.X11, out _, out string x11Error))
        {
            ShowAdvanced(true);
            ShowMessage(x11Error, "Bad");
            X11Field.Focus();
            return false;
        }

        if (!ProxySetting.TryParse(advanced.Proxy, out proxy, out string proxyError))
        {
            ShowAdvanced(true);
            ShowMessage(proxyError, "Bad");
            ProxyField.Focus();
            return false;
        }

        return TryReadJump(out jump);
    }

    /// <summary>The form's jump host as it is saved now; null when there is none. One that cannot be used is named, as a wrong field is.</summary>
    private bool TryReadJump(out JumpHost? jump)
    {
        jump = null;
        if (FormJump() is { Length: > 0 } jumpName)
        {
            LoadSavedSessions();
            string jumpError;
            if (_savedSessions.FirstOrDefault(item => string.Equals(item.Name, jumpName, StringComparison.OrdinalIgnoreCase)) is not { } jumpSession)
            {
                jumpError = $"jump host {jumpName} is not a saved session";
            }
            else if (!new SavedSession { Name = _linkedSession?.Name ?? string.Empty, Jump = jumpName }.TryAsJump(_savedSessions, out jump, out jumpError))
            {
                jump = null;
            }

            if (jump is null)
            {
                ShowAdvanced(true);
                ShowMessage(jumpError, "Bad");
                JumpCombo.Focus();
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether Connect would take the form as it stands; if not, it says why.</summary>
    private bool FormCanConnect()
    {
        if (!FormIsRdp)
        {
            return TryReadConnect(out _, out _, out _, out _);
        }

        if (TryReadForm(FormName.Text.Trim() is { Length: > 0 } typed ? typed : "tab", out _, out string error))
        {
            return TryReadJump(out _);
        }

        ShowMessage(error, "Bad");
        return false;
    }

    /// <summary>A connect that a field refused before it began: with no form open to show it, the tab ends with the reason.</summary>
    private bool RefuseConnect()
    {
        if (!IsFormShown)
        {
            EndWithoutDialog();
        }

        return false;
    }

    private async Task<bool> ConnectAsync(bool retrying = false)
    {
        if (IsConnecting)
        {
            return false;
        }

        using LoginReuse? pendingReuse = _pendingReuse;
        _pendingReuse = null;

        if (FormIsRdp)
        {
            string formName = FormName.Text.Trim() is { Length: > 0 } typed ? typed : "tab";
            if (!TryReadForm(formName, out SavedSession rdpSession, out string rdpError))
            {
                ShowMessage(rdpError, "Bad");
                return RefuseConnect();
            }

            return await ConnectRdpAsync(rdpSession);
        }

        // An SSH connect in this tab needs no RDP tunnel.
        DisposeRdpTunnel();
        _ranRdp = false;

        if (!TryReadConnect(out string target, out SavedSession advanced, out ProxySetting? proxy, out JumpHost? jump))
        {
            if (!retrying && !IsFormShown)
            {
                StopReconnect(); // the tab ends with what is wrong; with the form open its reconnect goes on
            }

            return RefuseConnect();
        }

        _font = FormFont();
        _fontSize = FormFontSize();
        UseTerminalColours(FormTerminalColours());
        bool logWanted = retrying ? _logWanted : LogCheck.IsChecked == true;

        // A new shell replaces any AFTER LOGIN sequence still waiting on the old one.
        _loginCommandsRun?.Cancel();
        _loginCommands = advanced.LoginCommands;

        // A proxy with a user needs its password: typed, else the saved one.
        string? proxyPassword = null;
        bool typedProxyPassword = false;
        bool askProxyInTerminal = false;
        if (proxy is { User.Length: > 0 })
        {
            typedProxyPassword = ProxyPasswordField.Password.Length > 0;
            proxyPassword = typedProxyPassword ? ProxyPasswordField.Password : SavedPasswords.Read(proxy.CredentialTarget);
            if (string.IsNullOrEmpty(proxyPassword))
            {
                if (!_connectFromForm)
                {
                    askProxyInTerminal = true;
                }
                else
                {
                    ShowAdvanced(true);
                    ShowMessage($"enter the password for proxy {proxy.Display}", "Warn");
                    AskIn(ProxyPasswordField);
                    return false;
                }
            }
        }

        _agentWanted = ForwardAgentCheck.IsChecked == true;
        ConnectOptions options = advanced.OptionsWith(AppSettings.Current) with { Jump = jump };
        TakeSavedForwards();
        List<PortForward> forwards = [.. options.Forwards];
        if (retrying && _tabForwards is { } tabForwards)
        {
            // An automatic retry has no form to ask: it restarts the tab's live
            // set, but for what a Duplicate leaves to the first tab.
            forwards = tabForwards;
            options = options with
            {
                Forwards = [.. GroupForwardsAreElsewhere() ? tabForwards.Except(_groupForwards) : tabForwards],
            };
        }
        _x11Asked = options.X11;

        if (target.StartsWith('@') && _connectFromForm)
        {
            // PuTTY's "login as:", in the form: Enter connects with the name.
            ShowMessage("login as: enter the user name", "Warn");
            AskIn(UserField);
            return false;
        }

        AuthRequest auth;
        _usedSavedPassword = false;
        if (_passphraseMode)
        {
            string passphrase = PasswordField.Password;
            if (passphrase.Length == 0)
            {
                ShowMessage("key is encrypted — enter passphrase", "Warn");
                AskIn(PasswordField);
                return false;
            }

            auth = new AuthRequest
            {
                Kind = AuthKind.Key,
                KeyPath = _keyPath,
                Passphrase = passphrase,
                PasswordAfterKeyOnly = _connectFromForm,
            };
        }
        else if (AuthCombo.SelectedIndex == (int)SavedSessionAuth.Kerberos)
        {
            auth = new AuthRequest { Kind = AuthKind.Kerberos, DelegateKerberos = DelegateKerberosCheck.IsChecked == true };
        }
        else if (AuthCombo.SelectedIndex == (int)SavedSessionAuth.Agent)
        {
            auth = new AuthRequest { Kind = AuthKind.Agent };
        }
        else if (AuthCombo.SelectedIndex == 1)
        {
            // A typed password wins; otherwise a linked password session uses
            // its saved one (PLAN.md 2.4): here for the form, which asks when
            // there is none; any other connect takes it when the server asks.
            string password = PasswordField.Password;
            if (password.Length == 0 && _connectFromForm && SavedPasswordTarget() is { } saved &&
                SavedPasswords.Read(saved) is { } stored)
            {
                password = stored;
                _usedSavedPassword = true;
            }

            if (password.Length == 0 && _connectFromForm)
            {
                ShowMessage("password is empty", "Warn");
                AskIn(PasswordField);
                return false;
            }

            auth = new AuthRequest
            {
                Kind = AuthKind.Password,
                Password = password,
            };
        }
        else
        {
            string keyPath = ChosenKey(KeyPathField);
            _keyPath = keyPath;
            auth = new AuthRequest
            {
                Kind = AuthKind.Key,
                KeyPath = keyPath,
                PasswordAfterKeyOnly = _connectFromForm,
            };
        }

        // Only now: a question of the form's own above leaves the tab's reconnect running.
        if (!retrying)
        {
            StopReconnect();
        }

        HideSaveOffer();
        if (!await KeyPathsAllowedAsync(auth, jump))
        {
            _life.Ended();
            ShowConnectScreen();
            AfterFailure();
            return false;
        }

        _ = _connectCancel?.CancelAsync();
        var thisConnect = new CancellationTokenSource();
        _connectCancel = thisConnect;
        CancellationToken cancellationToken = thisConnect.Token;

        // Every SSH connect asks the server's keyboard-interactive prompts in
        // this tab's terminal, whether the form or the drawer started it.
        auth.AskKeyboardPrompt = text => AskTimed(text, hidden: true, cancellationToken);
        auth.AskEchoedPrompt = text => AskTimed(text, hidden: false, cancellationToken);

        auth.ShowLoginText = ShowServerText;
        auth.LoggedIn = _login.End;

        ShowTerminalSurface();
        BeginConnect();
        _askedField = null;
        _olderRefusal = string.Empty;
        SetBadge("connecting", AccBrush);
        ShowMessage(string.Empty, "Dim");
        SetStatus($"connecting to {(target.StartsWith('@') ? target[1..] : target)}", DimBrush);
        StartBusy();

        try
        {
            await PrepareTerminalAsync();
            ApplyTerminalFont();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or COMException or TimeoutException)
        {
            _life.Ended();
            StopBusy();
            SetBadge("failed", BadBrush);
            ShowMessage($"terminal could not start: {ex.Message}", "Bad");
            ShowConnectScreen();
            AfterFailure();
            return false;
        }

        if (IsClosed || cancellationToken.IsCancellationRequested)
        {
            _life.Ended();
            StopBusy();
            if (!IsClosed)
            {
                ShowMessage("connect cancelled", "Dim");
                ShowConnectScreen();
            }

            return false;
        }

        string hostForLogin = TargetField.Text.Trim();
        string loginUser = target.StartsWith('@') ? string.Empty : target[..target.IndexOf('@')];
        bool passwordAsked = false;
        bool jumpTypedPassword = false;
        bool jumpTypedPassphrase = false;
        SavedLogin own = new(target) { Lines = LoginLines(hostForLogin, loginUser) };
        List<SavedLogin> logins = [own]; // in the order they are made, the tab's own last
        FocusTerminalByItself();

        // What is saved for this login: its session's own, else one for exactly its user, host and port.
        string? savedTarget = SavedPasswordTarget();
        string? SavedPassword()
        {
            if (string.Equals(savedTarget, target, StringComparison.OrdinalIgnoreCase))
            {
                return SavedPasswords.Read(target);
            }

            (string user, string host, int port) = Session.ParseTarget(target);
            return SavedPasswords.ReadForLogin(user, host, port);
        }

        // A question that is still open ends with its connection: it would take the next key, and the next
        // connect could not ask. Not left as this tab's cancel, which would read as the user's.
        void EndQuestion()
        {
            if (!thisConnect.IsCancellationRequested && ReferenceEquals(_connectCancel, thisConnect))
            {
                _connectCancel = null;
            }

            _ = thisConnect.CancelAsync();
        }

        async Task<bool> ConnectFailedAsync(SshConnectException ex, Session? session)
        {
            EndQuestion();
            if (session is not null)
            {
                await session.DisposeAsync();
            }

            if (ex.Retryable && !passwordAsked && !IsClosed)
            {
                _pendingReuse = pendingReuse?.Copy(); // nothing refused the original's secrets: the next try has them too
            }

            // No form is open to show it: a typed password is not kept for the
            // next attempt to send again (review F055). A changed host key is
            // the exception: Replace connects again with what was just typed.
            if (!IsFormShown && ex.ChangedHostKey is null)
            {
                PasswordField.Clear();
                ProxyPasswordField.Clear();
            }

            if (!retrying) // else RetryAsync decides: the next try, or the end
            {
                _life.Ended();
            }

            StopBusy();
            ForgetRdpPendingSave();
            _olderRefusal = ex.OlderWouldHelp ? ex.Message : string.Empty;

            if (JudgeSavedPasswords(logins, ex) is { StepAsked: false } failed &&
                ex.Failure is ConnectFailure.Refused or ConnectFailure.PasswordRefused or ConnectFailure.StepRefused or
                    ConnectFailure.NotOffered or ConnectFailure.ClosedOverLogin)
            {
                _bridge.Show($"{(failed.Hop is { } hop ? $"jump host {hop.Name}: " : string.Empty)}the server refused the saved password\r\n");
            }

            // A changed key ends the tab the way every other failed connect
            // does — failed pill, the reason on the status line, Reconnect and
            // Edit Session — and then asks; a Reconnect asks again from
            // RetryAsync, once its own ending has run (PLAN.md 2.1). It never
            // leaves the form in the tab. An RDP tab's jump host never reaches
            // this path: it keeps its hard failure.
            if (ex.ChangedHostKey is { } changed)
            {
                _askedField = null;
                _retryFailure = ex;
                if (FormStays && _formSnapshot is { } opened)
                {
                    // Replace connects again with the form's fields: not with what was only being typed there.
                    PutFormBack(opened.Form, opened.Filled, opened.Linked);
                    _rdpSession = opened.Rdp;
                    PasswordField.Clear();
                    ProxyPasswordField.Clear();
                }

                HideForm();
                RecordChanged?.Invoke();
                if (!retrying)
                {
                    EndWithoutDialog(ex.Message);
                    AskReplaceChangedHostKey(changed);
                }

                return false;
            }

            if (retrying)
            {
                _retryFailure = ex;
                return false;
            }

            if (ex.Cancelled)
            {
                ShowEnded("login cancelled", "failed", BadBrush);
                return false;
            }

            if (!_connectFromForm &&
                (auth.Kind == AuthKind.Password || passwordAsked || ex.Hop is not null) &&
                ex.Failure is ConnectFailure.Refused or ConnectFailure.PasswordRefused)
            {
                // Three refused passwords end the
                // tab, including a refused key's password fallback and a jump
                // host's refused login, which is named. A question that timed
                // out or was cancelled, and a step after an accepted one, keep
                // their own message on the status line.
                string reason = ex.Hop is null ? "login failed" : ex.Message;
                ShowNotice($"[{reason} · press r to retry]\r\n");
                ShowEnded(reason, "failed", BadBrush);
                return false;
            }

            if (!IsFormShown)
            {
                // No dialog was open: the tab ends with the reason on the status line.
                EndWithoutDialog(ex.Message);
                return false;
            }

            // The connect screen comes back first: the field asked for must be
            // shown before it can take the focus.
            ShowConnectScreen();

            if (auth.Kind == AuthKind.Key && ex.PasswordAllowed)
            {
                // Like ssh(1): the key was refused, so ask for the password in place.
                AuthCombo.SelectedIndex = 1;
                _formFilled = _formFilled with { Auth = SavedSessionAuth.Password, KeyPath = string.Empty };
                SetBadge("failed", BadBrush);
                ShowMessage($"{ex.Message} · enter the password", "Warn");
                SetStatus("not connected", DimBrush);
                AskIn(PasswordField);
            }
            else if (auth.Kind == AuthKind.Key && ex.KeyPath is { Length: > 0 } barKey)
            {
                _keyPath = barKey;
                EnterPassphraseMode();
                ShowMessage(ex.Message, "Warn");
                SetBadge("failed", BadBrush);
            }
            else
            {
                SetBadge("failed", BadBrush);
                ShowMessage(
                    _usedSavedPassword && ex is { Failure: ConnectFailure.PasswordRefused, Hop: null }
                        ? "authentication failed: the server refused the saved password"
                        : ex.Message,
                    "Bad");
                if (ex.OlderWouldHelp)
                {
                    // At the box, which stays the user's to tick.
                    ShowAdvanced(true);
                    ConnectScreen.UpdateLayout(); // the keyboard brings it into view, which needs its place
                    AskIn(OlderAlgorithmsCheck);
                }
                else if (_passphraseMode || auth.Kind == AuthKind.Password)
                {
                    // A refused password or a wrong passphrase is typed again right away.
                    PasswordField.SelectAll();
                    AskIn(PasswordField);
                }

                SetStatus("not connected", DimBrush);
            }

            AfterFailure();
            return false;
        }

        // A sleeping host is woken before anything is asked (PLAN.md 3.14).
        string? awake = null;
        try
        {
            (_, string wakeHost, int wakePort) = Session.ParseTarget("probe" + target);
            awake = await WakeIfAsleepAsync(advanced, wakeHost, wakePort, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _life.Ended();
            StopBusy();
            if (!IsClosed)
            {
                ClearBadge();
                SetStatus("not connected", DimBrush);
                ShowMessage("connect cancelled", "Dim");
                ShowConnectScreen();
                AfterFailure();
            }

            return false;
        }

        if (awake is not null)
        {
            return await ConnectFailedAsync(new SshConnectException(awake) { Retryable = true }, null);
        }

        if (askProxyInTerminal)
        {
            proxyPassword = await Task.Run(
                () => AskLogin($"Password for proxy {proxy!.User}@{proxy.Host}: ", hidden: true, cancellationToken));
            if (proxyPassword is null)
            {
                return CancelLogin();
            }

            typedProxyPassword = true;
        }

        // The only question asked before the connection opens is the user
        // name; a plain TCP connect first settles whether the port answers.
        if (!_connectFromForm && loginUser.Length == 0 && jump is null && proxy is null)
        {
            var (_, probeHost, probePort) = Session.ParseTarget("probe" + target);
            string? unreachable = await Session.ProbeAsync(probeHost, probePort, Session.ProbeTimeout, cancellationToken);
            if (unreachable is not null)
            {
                return await ConnectFailedAsync(new SshConnectException(unreachable) { Retryable = true }, null);
            }
        }

        if (!_connectFromForm && loginUser.Length == 0)
        {
            _bridge.Show(LoginLines(hostForLogin, string.Empty));
            do
            {
                string? asked = await Task.Run(() => AskLogin("Username: ", hidden: false, cancellationToken));
                if (asked is null)
                {
                    return CancelLogin();
                }

                loginUser = asked.Trim();
            }
            while (loginUser.Length == 0);

            UserField.Text = loginUser;
            _formFilled = _formFilled with { User = loginUser };
            target = loginUser + target[target.IndexOf('@')..];
            logins[0] = own = new(target) { Lines = LoginLines(hostForLogin, loginUser) };
            _login.Named(own.Lines);
        }

        bool reusedPassword = false;
        if (pendingReuse is { } reuse && string.Equals(reuse.Target, target, StringComparison.OrdinalIgnoreCase))
        {
            if (reuse.Passphrase?.Reveal() is { Length: > 0 } passphrase && auth.Kind == AuthKind.Key &&
                string.IsNullOrEmpty(auth.Passphrase)) // one typed since wins
            {
                auth.Passphrase = passphrase;
            }

            if (reuse.Password?.Reveal() is { Length: > 0 } password && auth.Kind is AuthKind.Key or AuthKind.Password &&
                string.IsNullOrEmpty(auth.Password))
            {
                auth.Password = password;
                reusedPassword = true;
                _usedSavedPassword = false;
            }
        }

        if (pendingReuse is { } jumpReuse && jump is not null &&
            jumpReuse.JumpTarget is { Length: > 0 } reusedJumpTarget &&
            string.Equals(reusedJumpTarget, jump.Target, StringComparison.OrdinalIgnoreCase))
        {
            // A duplicate reuses the jump's typed secret too (spec goal 11).
            if (jumpReuse.JumpPassphrase?.Reveal() is { Length: > 0 } reusedJumpPassphrase && jump.Auth.Kind == AuthKind.Key)
            {
                jump.Auth.Passphrase = reusedJumpPassphrase;
            }

            if (jumpReuse.JumpPassword?.Reveal() is { Length: > 0 } reusedJumpPassword && jump.Auth.Kind == AuthKind.Password)
            {
                jump.Auth.Password = reusedJumpPassword;
            }
        }

        if (!_connectFromForm && auth.Kind == AuthKind.Password &&
            !string.IsNullOrEmpty(auth.Password) && !reusedPassword)
        {
            _login.Say("Password: \r\n", own.Lines);
        }

        if (!_connectFromForm)
        {
            auth.AskPassphrase = (name, attempt) => AskLogin(
                attempt == 0
                    ? $"Enter passphrase for {name}: "
                    : $"Bad passphrase, try again for {name}: ",
                hidden: true,
                cancellationToken);
        }

        // From the dialog too, for a server that wants a password after it accepted the key: it steps aside.
        if (!_connectFromForm || auth.Kind != AuthKind.Password)
        {
            // The password saved for this user, host and port answers first (PLAN.md 2.4).
            auth.AskPassword = _ => AskThePassword("Password: ");
            auth.AskPasswordPrompt = text => AskThePassword(TerminalQuestion(text), serversWords: true);
            auth.SavedPassword = SavedPassword;
            KeepSavedPasswordRules(own, auth, () =>
            {
                _usedSavedPassword = true;
                _login.Say((auth.WhySavedPassword is { Length: > 0 } why ? why : "Password: ") + "\r\n", own.Lines);
            });

            string? AskThePassword(string question, bool serversWords = false)
            {
                passwordAsked = true;
                SuspendDialogForPrompt();
                if (_dialogSuspendedForPrompt)
                {
                    FocusTerminalOnUi();
                }

                try
                {
                    return AskLogin(question, hidden: true, cancellationToken, own.Lines, serversWords);
                }
                finally
                {
                    ResumeDialogAfterPrompt();
                }
            }
        }

        // Every hop of a chain asks its own login, nearest first (PLAN.md 3.9, D16).
        for (JumpHost? hop = jump; hop is not null; hop = hop.Via)
        {
            AskJumpInTerminal(hop);
        }

        void AskJumpInTerminal(JumpHost hop)
        {
            // The jump host is a saved session too: its own login asks in this
            // terminal first, before the target's (PLAN.md 3.9, spec goal 2).
            // It has no form of its own, so this is set for a form connect as
            // well; a saved password is used without asking.
            (string jumpLoginUser, string jumpLoginHost, _) = Session.ParseTarget(hop.Target);
            var login = new SavedLogin(hop.Target, hop) { Lines = LoginLines(jumpLoginHost, jumpLoginUser) };
            logins.Insert(0, login);

            hop.Auth.AskPassphrase = (name, attempt) =>
            {
                jumpTypedPassphrase = true;
                SuspendDialogForPrompt();
                FocusTerminalOnUi();
                try
                {
                    return AskLogin(
                        attempt == 0
                            ? $"Enter passphrase for {name}: "
                            : $"Bad passphrase, try again for {name}: ",
                        hidden: true,
                        cancellationToken);
                }
                finally
                {
                    ResumeDialogAfterPrompt();
                }
            };
            hop.Auth.AskPassword = _ => AskThePassword("Password: ");
            hop.Auth.AskPasswordPrompt = text => AskThePassword(TerminalQuestion(text), serversWords: true);
            hop.Auth.AskKeyboardPrompt = text => AskTimed(text, hidden: true, cancellationToken);
            hop.Auth.AskEchoedPrompt = text => AskTimed(text, hidden: false, cancellationToken);
            hop.Auth.ShowLoginText = ShowServerText;
            hop.Auth.LoggedIn = _login.End;
            KeepSavedPasswordRules(login, hop.Auth);

            string? AskThePassword(string question, bool serversWords = false)
            {
                jumpTypedPassword = true;
                SuspendDialogForPrompt();
                FocusTerminalOnUi();
                try
                {
                    return AskLogin(question, hidden: true, cancellationToken, login.Lines, serversWords);
                }
                finally
                {
                    ResumeDialogAfterPrompt();
                }
            }
        }

        auth.ProxyPassword = proxyPassword;
        _delegationAsked = auth is { Kind: AuthKind.Kerberos, DelegateKerberos: true };
        var session = new Session();
        session.AgentSignQuestion = question => AskAgentSign(session, question);
        session.AsksBeforeAgentSigns = () => AppSettings.Current.AskBeforeAgentSigns;
        session.MayForwardAgent = () => AppSettings.Current.AgentForwarding;
        session.IsOnScreen = () => _isShown;
        session.LoginWaits = LoginTurnLine(cancellationToken);
        _firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.HoldForLog(logWanted);
        session.DataReceived += _bridge.Output;
        session.DataReceived += NoteShellFirstOutput;
        session.ShellStarting += () => _bridge.Shell = session;
        _closedInConnect = null;
        session.Closed += reason => OnSessionClosed(session, reason);
        session.ShellEndedAtOnce += OnShellEndedAtOnce;
        session.Backlog.Full += OnBacklogFull;

        try
        {
            await session.ConnectAsync(
                target,
                auth,
                _columns,
                _rows,
                KnownHostsPath,
                question => AskHostKeyInTerminal(question, cancellationToken),
                terminal: _terminalType,
                options: options,
                cancellationToken: cancellationToken);
            _login.End(); // one that was only just being printed as the login went through

            if (IsClosed || cancellationToken.IsCancellationRequested)
            {
                _bridge.Shell = null;
                await session.DisposeAsync();
                _life.Ended();
                StopBusy();
                if (!IsClosed)
                {
                    ShowMessage("connect cancelled", "Dim");
                    ShowConnectScreen();
                    AfterFailure();
                }

                return false;
            }
        }
        catch (OperationCanceledException)
        {
            await session.DisposeAsync();
            _life.Ended();
            StopBusy();
            if (IsClosed)
            {
                return false;
            }

            ClearBadge();
            SetStatus("not connected", DimBrush);
            ShowMessage("connect cancelled", "Dim");
            ShowConnectScreen();
            AfterFailure();
            return false;
        }
        catch (SshConnectException ex)
        {
            return await ConnectFailedAsync(ex, session);
        }
        catch (Exception ex)
        {
            // One that nobody expected ends this tab, not the app with every other one.
            bool expected = ex is InvalidOperationException or IOException or System.Net.Sockets.SocketException;
            if (!expected)
            {
                ReportFault(ex);
            }

            EndQuestion();
            await session.DisposeAsync();
            StopBusy();
            ForgetRdpPendingSave();
            if (retrying)
            {
                _retryFailure = new SshConnectException(ex.Message, ex) { Retryable = expected };
                return false;
            }

            _life.Ended();
            SetBadge("failed", BadBrush);
            ShowMessage(ex.Message, "Bad");
            ShowConnectScreen();
            AfterFailure();
            return false;
        }

        _sharedWith = string.Empty;
        _session = session;
        session.AgentSignatureUsed += OnAgentSignatureUsed;
        session.ChannelRefused += OnChannelRefused;
        session.SharedLeft += OnSharedLeft;
        session.ForwardsChanged += OnForwardsChanged;
        _tabForwards = forwards;
        _connectedAt = Stopwatch.GetTimestamp();
        if (!retrying)
        {
            LeaveForwardsGroup();
            _retrySpent = TimeSpan.Zero;
            _retryAttempt = 0;
        }

        if (!_forwardsBaselineSet)
        {
            // A linked tab's baseline is what the saved session holds on disk;
            // a Duplicate carries a modified copy in memory but must still see
            // its live changes as unsaved.
            string baselineText = _linkedSession is { Name.Length: > 0 } linked
                ? _savedSessions.FirstOrDefault(saved => string.Equals(saved.Name, linked.Name, StringComparison.OrdinalIgnoreCase))?.Forwards
                    ?? linked.Forwards
                : CurrentForwardsText;
            _forwardsBaseline = CanonicalForwards(baselineText);
            _forwardsBaselineSet = true;
        }

        SendSize(session);
        _life.Connected();
        HasConnected = true;
        StartLatencyTimer();
        ShowPhase();
        ResetActivity();
        RefreshActivityMark();
        StopBusy();
        NoteMissingShell(session);
        StartLoginCommands(session, _loginCommands);
        if (!FormStays)
        {
            PasswordField.Clear();
            _passphraseMode = false;
            ApplyAuthVisibility();
            _formSnapshot = null; // the form is what the tab is connected with now: Cancel has nothing to put back
        }

        SetTitleParts(session.User, session.Host, session.Port);
        RecordChanged?.Invoke();
        ClearBadge();
        ShowMessage(string.Empty, "Dim");
        AddRecent(target);
        // A reconnect keeps the tab's own Log to File choice; only a fresh
        // connect takes the form's (the user, 2026-12-18; review F101).
        if (!retrying)
        {
            _logWanted = logWanted;
        }
        _logFailure = string.Empty;
        _clipboardBlocked = false;
        StartLogIfWanted();
        UpdateConnectedStatus();
        TabForwardsChanged?.Invoke();
        CloseConnectedForm();
        if (!IsFormShown)
        {
            FocusTerminalByItself();
        }

        // What a lost connection must ask for before it can retry (PLAN.md 3.7). One typed and saved in the same go is a saved one.
        bool passwordSaved = session.PasswordUsed is { } used && (passwordAsked || !_usedSavedPassword) &&
            string.Equals(SavedPassword(), used.Reveal(), StringComparison.Ordinal);
        bool proxyPasswordSaved = typedProxyPassword &&
            string.Equals(SavedPasswords.Read(proxy!.CredentialTarget), proxyPassword, StringComparison.Ordinal);
        _typedOnceSaved = session.PassphraseUsed is not null || jumpTypedPassphrase ? TypedSecretKind.Passphrase
            : jumpTypedPassword ? TypedSecretKind.Password
            : typedProxyPassword && !proxyPasswordSaved ? TypedSecretKind.ProxyPassword : TypedSecretKind.None;
        _typedSecret = session.PassphraseUsed is null && session.PasswordUsed is not null &&
                       (passwordAsked || !_usedSavedPassword) && !passwordSaved
            ? TypedSecretKind.Password
            : _typedOnceSaved;
        _ = JudgeSavedPasswords(logins, null);
        if (!passwordAsked || passwordSaved)
        {
            _ = _refusedSaved.TryRemove(target, out _);
        }

        ShowSaveOfferIfNeeded(session, passwordAsked && !passwordSaved);
        _loginReuse?.Dispose();
        _loginReuse = session.PassphraseUsed is not null || session.PasswordUsed is not null ||
                      session.JumpPassphraseUsed is not null || session.JumpPasswordUsed is not null
            ? new LoginReuse(
                SavedSession.TargetOf(session.User, session.Host, session.Port),
                LoginReuse.CopyOf(session.PassphraseUsed),
                LoginReuse.CopyOf(session.PasswordUsed),
                jump?.Target,
                LoginReuse.CopyOf(session.JumpPassphraseUsed),
                LoginReuse.CopyOf(session.JumpPasswordUsed))
            : null;
        if (!IsFormShown)
        {
            ProxyPasswordField.Clear();
        }

        // Not when it was the connection before this one that ended late.
        if (_closedInConnect is { } ended && session.HasClosed)
        {
            _closedInConnect = null;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => OnSessionClosed(session, ended)); // once what waits for this connect has run
        }

        return true;
    }

    /// <summary>
    /// A login's saved password as its server gets it (PLAN.md 2.4): once, and not when this tab asks for it since
    /// one was refused. <paramref name="taken"/> runs when it is sent. The request's questions must be set already. The
    /// terminal says a refusal, unless the request has another place for it.
    /// </summary>
    private void KeepSavedPasswordRules(SavedLogin login, AuthRequest auth, Action? taken = null)
    {
        if (auth.SavedPassword is { } read)
        {
            auth.SavedPassword = () =>
            {
                if (login.Sent || (_refusedSaved.TryGetValue(login.Target, out int writes) && writes == SavedPasswords.Writes) ||
                    read() is not { } stored)
                {
                    return null;
                }

                login.Sent = true;
                taken?.Invoke();
                return stored;
            };
        }

        auth.AskKeyboardPrompt = Noted(auth.AskKeyboardPrompt);
        auth.AskEchoedPrompt = Noted(auth.AskEchoedPrompt);
        auth.TryRefused ??= _ => _login.Say(SavedPasswordRefused(login) ? "the server refused the saved password\r\n" : "Access denied\r\n", login.Lines);

        auth.AskPassword = Typed(auth.AskPassword);
        auth.AskPasswordPrompt = Typed(auth.AskPasswordPrompt);

        Func<string, string?>? Noted(Func<string, string?>? ask) => ask is null ? null : text =>
        {
            login.StepAsked = true;
            return ask(text);
        };

        Func<T, string?>? Typed<T>(Func<T, string?>? ask) => ask is null ? null : asked =>
        {
            login.Sent = false;
            return ask(asked);
        };
    }

    /// <summary>
    /// The server refused what it had and asks once more: a saved password this tab sends no more by itself.
    /// True when that is what was refused; with a code beside it either may have been the wrong one.
    /// </summary>
    private bool SavedPasswordRefused(SavedLogin login)
    {
        if (!login.Sent)
        {
            return false;
        }

        login.Sent = false;
        _refusedSaved[login.Target] = SavedPasswords.Writes;
        return !login.StepAsked;
    }

    /// <summary>The lines above a question for a password: whose login asks.</summary>
    private static string LoginLines(string host, string user) =>
        $"Please enter login information for {host}.\r\n" + (user.Length > 0 ? $"Username: {user}\r\n" : string.Empty);

    /// <summary>A question in the server's words, as the terminal prints it.</summary>
    private static string TerminalQuestion(string text) =>
        (text.EndsWith(' ') ? text : text + " ").Replace("\n", "\r\n", StringComparison.Ordinal);

    private void ShowServerText(string text) =>
        _login.ShowServerText(text.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n");

    /// <summary>
    /// A connect is over; <paramref name="logins"/> are in the order they were made. The login that
    /// <paramref name="ex"/> says failed is returned when its saved password was the last thing its server got: the
    /// next connect asks, or it would be sent for good. A line that is only lost may be the network's doing, once;
    /// after a refused key too, and the second time <paramref name="ex"/> is not retried.
    /// The logins before it went through, and with no failure all did.
    /// </summary>
    private SavedLogin? JudgeSavedPasswords(IReadOnlyList<SavedLogin> logins, SshConnectException? ex)
    {
        foreach (SavedLogin login in logins)
        {
            bool lostBefore = _lostAtLogin.Remove(login.Target);
            if (ex is null || !ReferenceEquals(login.Hop, ex.Hop))
            {
                if (login.Sent)
                {
                    _ = _refusedSaved.TryRemove(login.Target, out _);
                }

                continue;
            }

            if (ex.CutAfterKey)
            {
                ex.Retryable &= !lostBefore;
                _ = _lostAtLogin.Add(login.Target);
                return null;
            }

            if (!login.Sent || ex is not { LoginFailed: true, Cancelled: false, PasswordNotRefused: false })
            {
                return null;
            }

            if (!ex.Retryable || lostBefore)
            {
                _refusedSaved[login.Target] = SavedPasswords.Writes;
            }

            _ = _lostAtLogin.Add(login.Target);
            return login;
        }

        return null;
    }

    /// <summary>The login question was cancelled: the terminal stays, the tab ends as any cancel does.</summary>
    private bool CancelLogin()
    {
        if (IsClosed)
        {
            return false;
        }

        StopBusy();
        DisposeRdpTunnel();
        if (IsRdp)
        {
            // Save & Connect may have typed the computer's before the gateway's was asked.
            PasswordField.Clear();
            GatewayPasswordField.Clear();
            ForgetRdpGatewayLogin();
        }

        ShowEnded("login cancelled", "failed", BadBrush);
        return false;
    }

    /// <summary>
    /// A question in the terminal: the tab's pill says <c>asks</c> while the
    /// connect thread waits, then it is connecting again.
    /// </summary>
    private string? AskLogin(string question, bool hidden, CancellationToken cancel, string? login = null, bool serversWords = false)
    {
        _attemptAsked = true;
        SetBadgeOnUi("asks", WarnBrush);
        try
        {
            return _login.Ask(question, hidden, cancel, login, serversWords);
        }
        finally
        {
            if (!_login.IsAsking) // one that the next question ended leaves the badge to it
            {
                SetBadgeOnUi("connecting", AccBrush);
            }
        }
    }

    /// <summary>A connecting tab's badge, from the thread that asks; one whose connect has ended meanwhile keeps what that said.</summary>
    private void SetBadgeOnUi(string text, Brush brush)
    {
        if (IsClosed)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            SetBadge(text, brush);
            return;
        }

        try
        {
            Dispatcher.Invoke(() =>
            {
                if (!IsClosed && IsConnecting)
                {
                    SetBadge(text, brush);
                }
            });
        }
        catch (TaskCanceledException)
        {
            // The window is closing.
        }
    }

    /// <summary>
    /// A password typed in the terminal, for a session with a user, is
    /// offered for Credential Manager on the status line. Never a passphrase,
    /// a proxy password, a saved one or a form one.
    /// </summary>
    private void ShowSaveOfferIfNeeded(Session session, bool passwordAsked)
    {
        if (!passwordAsked || session.PasswordUsed is null || session.User.Length == 0)
        {
            return;
        }

        string password = session.PasswordUsed.Reveal();
        if (password.Length == 0)
        {
            return;
        }

        string target = SavedSession.TargetOf(session.User, session.Host, session.Port);
        if (session.User.Contains(':') || AppSettings.Current.NeverOffers(target))
        {
            return;
        }

        _saveOfferTarget = target;
        _saveOfferPassword?.Dispose();
        _saveOfferPassword = new ProtectedSecret(password);
        SaveOfferText.Text = $"save the password for {session.User}@{session.Host}?";
        ProgressNotice.TipWhenCut(SaveOfferText);
        SaveOffer.Visibility = Visibility.Visible;
        Live.Announce(SaveOfferText);
        StatusLinks.Visibility = Visibility.Collapsed;
    }

    /// <summary>In a narrow tab the offer's text gives way, at most 320 px of it, so its buttons stay in the bar.</summary>
    private void SaveOffer_Room(object sender, SizeChangedEventArgs e)
    {
        double rest = SaveOffer.DesiredSize.Width - SaveOfferText.DesiredSize.Width + StatusLatency.DesiredSize.Width;
        // The bar itself grows with what does not fit in it; the tab does not.
        double room = Surface.ActualWidth - StatusBar.Margin.Left - StatusBar.Margin.Right;
        SaveOfferText.MaxWidth = Math.Clamp(room - rest, 0, 320);
    }

    private void HideSaveOffer()
    {
        _saveOfferTarget = null;
        _saveOfferPassword?.Dispose();
        _saveOfferPassword = null;
        SaveOffer.Visibility = Visibility.Collapsed;
        Live.Announce(SaveOfferText, routine: true); // the next offer may have the same words
    }

    private void SaveOfferSave_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_saveOfferTarget is { Length: > 0 } target && _saveOfferPassword is { } secret)
            {
                SavedPasswords.Write(target, secret.Reveal());
                _typedSecret = _typedOnceSaved;
            }
        }
        catch (Win32Exception ex)
        {
            ShowMessage($"the password could not be saved: {ex.Message}", "Bad");
            return;
        }

        HideSaveOffer();
        FocusTerminal();
    }

    /// <summary>The offer stands and can be answered: not while its Never is being written.</summary>
    internal bool OffersToSavePassword => SaveOffer is { Visibility: Visibility.Visible, IsEnabled: true };

    internal void SavePasswordFromMenu()
    {
        if (OffersToSavePassword) // it may have gone while the menu was open
        {
            SaveOfferSave_Click(SaveOfferSave, new RoutedEventArgs());
        }
    }

    private void SaveOfferNotNow_Click(object sender, RoutedEventArgs e)
    {
        HideSaveOffer();
        FocusTerminal();
    }

    private async void SaveOfferNever_Click(object sender, RoutedEventArgs e)
    {
        string? target = _saveOfferTarget is { Length: > 0 } offered ? offered : null;
        if (target is null)
        {
            HideSaveOffer();
            FocusTerminal();
            return;
        }

        // The offer's Never is one click, not a settings page: its write goes
        // to the pool instead of holding the window on the file's lock (vetting
        // J-7), and it changes the settings in force at the write, not at the
        // click, so another tab's Never or a Settings Apply is kept (vetting R126-4).
        // The offer stays, its buttons off, until the write is done: a failed
        // write stored nothing, so the offer is still there to answer (nightly 520).
        SaveOffer.IsEnabled = false;
        try
        {
            await Task.Run(() => AppSettings.Update(settings => settings.WithNeverOffer(target, true), out _)).ConfigureAwait(true);
            if (!IsClosed && _saveOfferTarget == target)
            {
                HideSaveOffer();
                FocusTerminal();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!IsClosed)
            {
                ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
            }
        }
        finally
        {
            if (!IsClosed)
            {
                SaveOffer.IsEnabled = true;
            }
        }
    }

    /// <summary>
    /// Asks for an RDP user and password in the modal dialog, or waits for the
    /// tab to be shown when it is in the background (PLAN.md 3.13, goal 10).
    /// </summary>
    private void AskRdpLogin(SavedSession session, string? message, bool save = false, bool gateway = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (IsClosed)
        {
            return;
        }

        _rdpSession = session;
        if (!MayAsk)
        {
            _pendingRdpLogin = new RdpLoginRequest(session, message, save, gateway);
            SetBadge("asks", WarnBrush);
            return;
        }

        ShowRdpLogin(new RdpLoginRequest(session, message, save, gateway));
    }

    /// <summary>This tab has the keyboard, or gets it from Windows: it is active, and no other window of the app is in front.</summary>
    private bool MayAsk => IsActive && !(Window.GetWindow(this) is { } window && AppWindows.AnotherInFront(window));

    /// <summary>The window came forward: what waited for that opens.</summary>
    internal void ShowWaitingPages()
    {
        ShowPendingRdpLogin();
        ShowPendingRdpHostKey();
        ShowPendingRdpJumpLogin();
    }

    /// <summary>The tab was shown: open the question that waited for it.</summary>
    private void ShowPendingRdpLogin()
    {
        if (IsClosed || !MayAsk || _pendingRdpLogin is not { } pending)
        {
            return;
        }

        _pendingRdpLogin = null;
        ShowRdpLogin(pending);
    }

    private void ShowRdpLogin(RdpLoginRequest request)
    {
        (SavedSession session, string? message, bool save, bool gateway) = request;
        if (IsClosed || _rdpLoginDialog is not null)
        {
            return;
        }

        Window? owner = OwnerWindow ?? Window.GetWindow(this);
        if (owner is null)
        {
            CancelLogin();
            return;
        }

        // Another modal (Settings, the connection form) owns the window: keep
        // the request and open the dialog when that modal closes, rather than
        // stacking a second ModalDialog and re-enabling the owner early.
        if (!owner.IsEnabled)
        {
            _pendingRdpLogin = request;
            SetBadge("asks", WarnBrush);
            WaitForRdpLoginOwner(owner);
            return;
        }

        StopWaitingForRdpLoginOwner();
        _shownRdpLogin = request;
        var page = gateway
            ? new RdpLoginPage($"gateway {session.Rdp.Gateway} · for {session.Host}", session.Rdp.GatewayUser, SavedGatewayUser(session), message, save)
            : new RdpLoginPage(
                SavedSession.TargetOf(session.User, session.Host, session.Port),
                session.User,
                SavedRdpPasswordUser(session with { Jump = _rdpSession?.Jump ?? session.Jump }),
                message,
                save);
        var dialog = new ModalDialog(owner, page, "rdp login", "RdpLoginDialog");
        _rdpLoginPage = page;
        _rdpLoginDialog = dialog;
        SetBadge("asks", WarnBrush);

        // Escape, the caption × and the page's Cancel all end the tab the
        // same way (the user, 2026-12-02); Edit Session… on the status line
        // still opens the form.
        dialog.Cancelled += () =>
        {
            CloseRdpLogin();
            if (!IsClosed)
            {
                CancelLogin();
            }
        };
        page.Answered += answered =>
        {
            string user = page.User;
            string password = page.Password;
            bool save = page.Save;
            CloseRdpLogin();
            if (!answered || IsClosed)
            {
                CancelLogin();
                return;
            }

            _life.Paused(); // after a refused password it was ended, with its buttons and the card
            ShowPhase();
            if (gateway)
            {
                SavedSession through = session with { Rdp = session.Rdp with { GatewayUser = user } };
                ForgetRdpGatewayLogin();
                _rdpGatewayLogin = new RdpGatewayLogin(through.GatewayCredentialTarget, new ProtectedSecret(password), save);
                _ = ConnectRdpAsync(through);
                return;
            }

            _rdpLoginSave = save;
            // A login that waited through a rename still held the old jump host.
            _ = ConnectRdpAsync(session with { User = user, Jump = _rdpSession?.Jump ?? session.Jump }, password);
        };
        dialog.ShowOver();
    }

    /// <summary>The user whose password at <paramref name="session"/>'s gateway the linked session can keep; null when it can keep none.</summary>
    private string? SavedGatewayUser(SavedSession session) =>
        _linkedSession is { Name.Length: > 0, Rdp.GatewayUser.Length: > 0 } linked &&
        string.Equals(linked.Rdp.GatewayAddress, session.Rdp.GatewayAddress, StringComparison.OrdinalIgnoreCase) ? linked.Rdp.GatewayUser : null;

    /// <summary>The name of the password that <paramref name="session"/>'s gateway gets: its own user's, else the computer's.</summary>
    private string GatewayLoginTarget(SavedSession session) =>
        session.GatewayCredentialTarget is { Length: > 0 } own ? own : CredentialTargetOf(session);

    private void ForgetRdpGatewayLogin()
    {
        _rdpGatewayLogin?.Password.Dispose();
        _rdpGatewayLogin = null;
    }

    /// <summary>
    /// The desktop is there, so the gateway took its login: a ticked password is saved, unless it was another login that
    /// it took, from Windows' own window. What the connected line says when it was not saved; empty when it was or there
    /// was nothing to save.
    /// </summary>
    private string SaveRdpGatewayPassword()
    {
        try
        {
            bool refused = _rdpView is { GatewayRefusedLogin: true };
            if (_rdpSession is { } session)
            {
                // The computer's own login, when the gateway gets that one, may still be right for the computer.
                if (refused && session.GatewayCredentialTarget.Length > 0)
                {
                    _refusedSaved[session.GatewayCredentialTarget] = SavedPasswords.Writes;
                }
                else
                {
                    _ = _refusedSaved.TryRemove(GatewayLoginTarget(session), out _);
                }
            }

            if (_rdpGatewayLogin is not { Save: true } login)
            {
                return string.Empty;
            }

            if (refused)
            {
                return " · gateway password not saved: the gateway refused it";
            }

            SavedSessionLoadResult now = _savedStore.Read(); // one that cannot be read just now says nothing against it
            if (now.Error is null && !now.Sessions.Any(item => string.Equals(item.GatewayCredentialTarget, login.Target, StringComparison.OrdinalIgnoreCase)))
            {
                return " · gateway password not saved: the saved session was changed meanwhile";
            }

            SavedPasswords.Write(login.Target, login.Password.Reveal());
            return string.Empty;
        }
        catch (Win32Exception ex)
        {
            return $" · gateway password not saved: {ex.Message}";
        }
        finally
        {
            ForgetRdpGatewayLogin();
        }
    }

    /// <summary>
    /// The tab lost the keyboard: its login page waits again, so a dialog never
    /// takes the keyboard from the group being typed in (PLAN.md 7).
    /// </summary>
    private void DeferRdpLogin()
    {
        if (_rdpLoginDialog is null || _shownRdpLogin is not { } request)
        {
            return;
        }

        _pendingRdpLogin = request;
        CloseRdpLogin();
        SetBadge("asks", WarnBrush);
    }

    private void CloseRdpLogin()
    {
        ModalDialog? dialog = _rdpLoginDialog;
        _rdpLoginDialog = null;
        _rdpLoginPage?.ClearSecret();
        _rdpLoginPage = null;
        dialog?.CloseForm();
    }

    /// <summary>Activates an open RDP login dialog instead of the disabled window under it.</summary>
    internal bool ActivateRdpLogin()
    {
        if (_rdpLoginDialog is not { } dialog)
        {
            return false;
        }

        _ = dialog.Activate();
        return true;
    }

    private void WaitForRdpLoginOwner(Window owner)
    {
        if (ReferenceEquals(_rdpLoginWaitOwner, owner))
        {
            return;
        }

        StopWaitingForRdpLoginOwner();
        _rdpLoginWaitOwner = owner;
        owner.IsEnabledChanged += OnRdpLoginOwnerEnabled;
    }

    private void StopWaitingForRdpLoginOwner()
    {
        if (_rdpLoginWaitOwner is { } owner)
        {
            owner.IsEnabledChanged -= OnRdpLoginOwnerEnabled;
            _rdpLoginWaitOwner = null;
        }
    }

    private void OnRdpLoginOwnerEnabled(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            StopWaitingForRdpLoginOwner();
            ShowPendingRdpLogin();
        }
    }

    /// <summary>
    /// Not a crash any more, but still a report: the next unknown
    /// thrower must be found from the user's machine (B-7, F345-3).
    /// </summary>
    private static void ReportFault(Exception fault)
    {
        try
        {
            _ = CrashReport.WriteFault(fault);
        }
        catch (Exception report) when (report is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A report that cannot be written must not end the tab's cleanup.
        }
    }

    /// <summary>
    /// An RDP connect that threw must not leave the tab "connecting" for good:
    /// the guard inside refuses every later attempt then, with no way out but
    /// closing the tab (vetting A-8).
    /// </summary>
    private async Task<bool> ConnectRdpAsync(SavedSession session, string? typedPassword = null)
    {
        try
        {
            return await ConnectRdpAsyncCore(session, typedPassword).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ReportFault(ex);
            if (IsConnected)
            {
                return false;
            }

            // End it as a failed connect does: status line, tunnel and badge,
            // and "connecting" cleared; nothing is rethrown (T-10).
            OnRdpEnded(new RdpEnd(ex.Message.ReplaceLineEndings(" "), Failed: true));
            return false;
        }
    }

    /// <summary>
    /// Opens an rdp session in this tab. It uses the session's saved password;
    /// the form's user/password asking is added with the rdp form fields.
    /// </summary>
    private async Task<bool> ConnectRdpAsyncCore(SavedSession session, string? typedPassword)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (IsConnecting || IsConnected)
        {
            return false;
        }

        // Every connect decides this for itself: the same tab may be handed a
        // direct session after a pinned one through a jump host, and level 0
        // must never carry over to a connection the app did not check.
        _rdpCertificatePinned = false;
        _rdpSession = session;
        _ranRdp = true;
        (string user, string domain) = RdpDisplay.SplitUser(session.User);
        if (user.Length == 0 && _connectFromForm)
        {
            // No save choice from a dialog is carried into a later connect under a
            // different user.
            _rdpLoginSave = false;
            ShowMessage("login as: enter the user name", "Warn");
            ShowConnectScreen();
            AskIn(UserField);
            DisposeRdpTunnel();
            return false;
        }

        // The jump host's address is in the name of the saved password (PLAN.md 3.13):
        // both from the same reading of the file.
        if (session.Jump.Length > 0)
        {
            LoadSavedSessions();
        }

        // A login that the gateway refused is asked for, not sent again: its own, or the computer's when it gets that one.
        string gatewayTarget = session.GatewayCredentialTarget;
        bool gatewayRefused = session.Rdp.Gateway.Length > 0 &&
            _refusedSaved.TryGetValue(GatewayLoginTarget(session), out int writes) && writes == SavedPasswords.Writes;
        bool sameRefused = gatewayRefused && gatewayTarget.Length == 0;

        // A typed password wins; otherwise only a linked saved session's
        // password is used, and only while the form has its target.
        string? credentialTarget = SavedRdpPasswordTarget(session);
        string password = PasswordField.Password.Length > 0
            ? PasswordField.Password
            : typedPassword ?? string.Empty;
        if (password.Length == 0 && credentialTarget is not null && !sameRefused)
        {
            password = SavedPasswords.Read(credentialTarget) ?? string.Empty;
        }

        // A saved session without a user asks in the login dialog, never fails
        // (PLAN.md 3.13, review F043): no password means the dialog comes.
        if (user.Length == 0)
        {
            password = string.Empty;
        }

        // The form's own password question comes before anything is opened.
        if (password.Length == 0 && _connectFromForm)
        {
            ShowMessage("enter password", "Warn");
            ShowConnectScreen();
            AskIn(PasswordField);
            DisposeRdpTunnel();
            return false;
        }

        // A gateway with a user of its own needs that one's password: typed, else the saved one, as a proxy does.
        string gatewayPassword = string.Empty;
        if (gatewayTarget.Length > 0)
        {
            gatewayPassword = GatewayPasswordField.Password.Length > 0 ? GatewayPasswordField.Password
                : _rdpGatewayLogin is { } typed && string.Equals(typed.Target, gatewayTarget, StringComparison.OrdinalIgnoreCase) ? typed.Password.Reveal()
                : gatewayRefused ? string.Empty
                : SavedPasswords.Read(gatewayTarget) ?? string.Empty;
            if (gatewayPassword.Length == 0 && _connectFromForm)
            {
                ShowAdvanced(true);
                ShowMessage($"enter the password for gateway {session.Rdp.Gateway}", "Warn");
                ShowConnectScreen();
                AskIn(GatewayPasswordField);
                DisposeRdpTunnel();
                return false;
            }
        }

        bool savePassword = _rdpLoginSave && session.Name.Length > 0 && user.Length > 0;
        _rdpLoginSave = false;

        // The attempt begins: an end it comes to is shown with its own reason, not
        // the last one's. Its token is a fresh one: Cancel in the tab, and Escape,
        // end it wherever it is (V13).
        _rdpEndReason = string.Empty;
        _connectCancel?.Dispose();
        _connectCancel = new CancellationTokenSource();
        CancellationToken cancel = _connectCancel.Token;

        // The jump host is looked up before the tab says it is connecting: a
        // missing or non-ssh jump is an answer, not a connection attempt.
        JumpHost? jump = null;
        var logins = new List<SavedLogin>(); // the jump hosts', nearest first
        if (session.Jump.Length > 0)
        {
            if (_savedSessions.FirstOrDefault(item => string.Equals(item.Name, session.Jump, StringComparison.OrdinalIgnoreCase)) is not { } jumpSession)
            {
                ShowMessage($"jump host {session.Jump} is not a saved session", "Bad");
                ShowConnectScreen();
                DisposeRdpTunnel();
                return false;
            }

            if (!session.TryAsJump(_savedSessions, out jump, out string jumpError) || jump is null)
            {
                ShowMessage(jumpError, "Bad");
                ShowConnectScreen();
                DisposeRdpTunnel();
                return false;
            }

            if (!await KeyPathsAllowedAsync(null, jump))
            {
                _life.Ended();
                ShowConnectScreen();
                DisposeRdpTunnel();
                return false;
            }

            // Every hop of a chain asks in this dialog, nearest first (D16):
            // the jump host has no form and no terminal, so its password, an
            // encrypted key's passphrase and what its server asks besides (a
            // code) are asked in this tab's dialog, before the target's own
            // (PLAN.md 3.9, spec goal 2).
            for (JumpHost? next = jump; next is not null; next = next.Via)
            {
                JumpHost hop = next;
                var login = new SavedLogin(hop.Target, hop);
                logins.Insert(0, login);
                string? refused = null;
                hop.Auth.AskPassword = _ => AskServersQuestion(null);
                hop.Auth.AskPasswordPrompt = text => AskServersQuestion(text);
                hop.Auth.AskPassphrase = (name, attempt) => AskRdpJumpInRdpDialog(done => new(hop, attempt, done) { Key = name }, cancel);
                hop.Auth.AskKeyboardPrompt = text => AskServersQuestion(text);
                hop.Auth.AskEchoedPrompt = text => AskServersQuestion(text, echoed: true);
                hop.Auth.LoggedIn = () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, EndObsoleteRdpJumpLogin);
                hop.Auth.TryRefused = what => refused = SavedPasswordRefused(login) ? "the server refused the saved password" : $"the server refused {what}";
                KeepSavedPasswordRules(login, hop.Auth);

                // The first page after a refusal says it.
                string? AskServersQuestion(string? question, bool echoed = false)
                {
                    string? said = refused;
                    refused = null;
                    return AskRdpJumpInRdpDialog(done => new(hop, 0, done) { Refused = said, Question = question, Echoed = echoed }, cancel);
                }
            }
        }

        // A sleeping direct host is woken before its login is asked (PLAN.md 3.14).
        if (session.IsDirect && session.WakeMac.Length > 0)
        {
            ShowConnecting(); // the look whether it is awake takes seconds
            string? awake;
            try
            {
                awake = await WakeIfAsleepAsync(session, session.Host, session.Port, cancel);
                cancel.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                return EndCancelledRdp();
            }

            if (awake is not null)
            {
                OnRdpEnded(new RdpEnd(awake, Failed: true));
                return false;
            }
        }

        // The gateway comes first on the way, so its login is asked first.
        if (gatewayTarget.Length > 0 && gatewayPassword.Length == 0)
        {
            _life.Paused();
            ShowPhase();
            ClearBadge();
            DisposeRdpTunnel();
            AskRdpLogin(session, gatewayRefused ? RdpLifecycle.GatewayRefused : null, gateway: true);
            return false;
        }

        // Without a jump host and without a password there is nothing to
        // contact: ask the target's login before the tab says it is connecting.
        if (jump is null && password.Length == 0)
        {
            _life.Paused(); // the wake step had begun the connect
            ShowPhase();
            ClearBadge();
            DisposeRdpTunnel();
            AskRdpLogin(session, sameRefused ? RdpLifecycle.GatewayRefused : null);
            return false;
        }

        // The user and jump checks passed. The tunnel can take seconds, so the
        // tab shows the attempt now: a second click cannot start a second
        // tunnel, and a closed tab is caught after the await.
        ShowConnecting();
        void ShowConnecting()
        {
            BeginConnect();
            _askedField = null;
            SetBadge("connecting", AccBrush);
            ShowMessage(string.Empty, "Dim");
            SetStatus(
                jump is not null ? $"connecting to {session.Host} via {session.Jump}"
                    : session.Rdp.Gateway.Length > 0 ? $"connecting to {session.Host} via gateway {session.Rdp.Gateway}"
                    : $"connecting to {session.Host}",
                DimBrush);
        }

        string connectHost = session.Host;
        int connectPort = session.Port;
        Session? tunnel = null;
        string via = string.Empty;
        if (jump is not null)
        {
            RdpTunnelFor wanted = RdpTunnelFor.Of(session, jump);
            if (_rdpTunnel is { TunnelConnected: true } kept && _rdpTunnelFor == wanted)
            {
                // The target's login was answered after the tunnel opened: keep it.
                tunnel = kept;
                connectHost = "127.0.0.1";
                connectPort = _rdpConnectPort;
                via = _rdpVia;
            }
            else
            {
                DisposeRdpTunnel();
                tunnel = new Session { IsOnScreen = () => _isShown, LoginWaits = LoginTurnLine(cancel) };
                try
                {
                    // Off the UI thread: the passphrase page waits for an answer, and
                    // a blocked UI thread could never open it (Review Focus 1).
                    _rdpJumpMayAsk = true;
                    try
                    {
                        connectPort = await Task.Run(() => tunnel.OpenTunnelAsync(
                            jump,
                            session.Host,
                            session.Port,
                            KnownHostsPath,
                            question => AskHostKeyInRdpDialog(question, cancel),
                            new ConnectOptions { KeepAlive = session.OptionsWith(AppSettings.Current).KeepAlive },
                            cancel));
                    }
                    finally
                    {
                        // A question that is still open ends with its connection.
                        _rdpJumpMayAsk = false;
                        if (_rdpJumpLoginRequest is { } open)
                        {
                            AnswerRdpJumpLogin(open, null);
                        }

                        if (_rdpHostKeyRequest is { } openKey)
                        {
                            AnswerRdpHostKey(openKey, accepted: false);
                        }
                    }

                    connectHost = "127.0.0.1";
                    via = $"{jump.Name} (:{connectPort})";
                    _ = JudgeSavedPasswords(logins, null);
                }
                catch (OperationCanceledException)
                {
                    await DisposeSessionAsync(tunnel);
                    if (IsClosed)
                    {
                        return false; // the tab was closed meanwhile: nothing of it is shown or opened again
                    }

                    _life.Ended();
                    ClearBadge();
                    ShowMessage("connect cancelled", "Dim");
                    SetStatus("not connected", DimBrush);
                    ShowConnectScreen();
                    return false;
                }
                catch (SshConnectException ex)
                {
                    await DisposeSessionAsync(tunnel);
                    if (IsClosed)
                    {
                        return false;
                    }

                    _life.Ended();
                    ClearBadge();
                    _ = JudgeSavedPasswords(logins, ex);
                    if (ex.Cancelled)
                    {
                        // Cancel/Escape at the jump host's password page ends the
                        // tab as any cancelled login (PLAN.md 3.9).
                        CancelLogin();
                        return false;
                    }

                    if (cancel.IsCancellationRequested && ex.InnerException is OperationCanceledException)
                    {
                        // The connect was cancelled underneath an exception that
                        // wrapped it: same answer as the direct case.
                        ShowMessage("connect cancelled", "Dim");
                        SetStatus("not connected", DimBrush);
                        ShowConnectScreen();
                        return false;
                    }

                    SetStatus("not connected", DimBrush);
                    ShowMessage(ex.Message, "Bad");
                    ShowConnectScreen();
                    return false;
                }
                catch (Exception)
                {
                    // Anything else (a bug's NullReferenceException, an
                    // ObjectDisposedException) still closes the half-built
                    // tunnel and its jump connections; ConnectRdpAsync then
                    // ends the attempt (F345-2).
                    await DisposeSessionAsync(tunnel);
                    throw;
                }
            }
        }
        else
        {
            DisposeRdpTunnel();
        }

        if (IsClosed)
        {
            // The tab closed while the jump host connected: the tunnel is
            // stored nowhere, so it is disposed and the dead tab's UI is left alone.
            if (tunnel is not null)
            {
                await DisposeSessionAsync(tunnel);
            }

            return false;
        }

        if (tunnel is not null && jump is not null && !ReferenceEquals(tunnel, _rdpTunnel))
        {
            _rdpTunnel = tunnel;
            _rdpJumpName = session.Jump;
            _rdpTunnelFor = RdpTunnelFor.Of(session, jump);
            _rdpConnectPort = connectPort;
            _rdpVia = via;
            Session watched = tunnel;
            _rdpTunnelLost = reason => OnRdpTunnelLost(watched, reason);
            tunnel.TunnelLost += _rdpTunnelLost;
        }

        if (cancel.IsCancellationRequested)
        {
            return EndCancelledRdp(); // just as the tunnel was there
        }

        if (password.Length == 0)
        {
            // The target's login waits with the tab free and its tunnel kept.
            _life.Paused();
            ShowPhase();
            ClearBadge();
            AskRdpLogin(session, message: null);
            return false;
        }

        _rdpClipboard = session.Rdp.Clipboard;
        bool credSsp = false;

        if (jump is not null)
        {
            // The control would check 127.0.0.1, so the tab checks the real
            // target itself through the tunnel while the control is not
            // connected (PLAN.md 3.13).
            RdpProbeResult read = await RdpProbe.ReadAsync(connectPort, session.Host, cancel);
            credSsp = read.CredSsp;

            // With its tunnel gone the attempt has ended, and the tab may be in its next one.
            if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
            {
                return false;
            }

            if (cancel.IsCancellationRequested)
            {
                return EndCancelledRdp();
            }

            (_, string jumpAddress, int jumpPort) = Session.ParseTarget(jump.Target);
            var pins = new RdpPins(RdpPins.DefaultPath);
            bool TryPin(out RdpServerCertificate? pin)
            {
                try
                {
                    pin = pins.Find(session.Host, session.Port, jumpAddress, jumpPort);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    pin = null;
                    OnRdpEnded(new RdpEnd($"rdp_known_hosts could not be read: {ex.Message}", Failed: true));
                    return false;
                }
            }

            if (!TryPin(out RdpServerCertificate? stored))
            {
                return false;
            }

            if (read.Certificate is null && stored is not null)
            {
                // A pinned server whose certificate could not be read is not
                // treated as never pinned: breaking the probe must not skip the
                // pin (PLAN.md 3.13, review F015).
                string server = $"{session.Host}:{session.Port}";
                OnRdpEnded(new RdpEnd(
                    read.Answer switch
                    {
                        RdpProbeAnswer.None => $"{server} did not answer through {jump.Name}",
                        RdpProbeAnswer.NoTls => $"{server} offers no TLS any more · the password could be read on the way · not connecting · {ForgetCertificate} in Edit Session… lets it connect all the same",
                        _ => $"the certificate of {server} could not be read · it is pinned · not connecting",
                    },
                    Failed: true));
                return false;
            }

            if (read.Certificate is { } certificate)
            {
                string server = $"{session.Host}:{session.Port} through {jump.Name}";

                // The handshake has shown that the server holds its certificate's key: with
                // the pinned one it is the same server, with a renewed certificate.
                bool IsSame() => stored?.Fingerprint == certificate.Fingerprint;
                bool IsKnown() => IsSame() || stored?.KeyFingerprint == certificate.KeyFingerprint;

                // The choice is made before the handshake, so nothing vouches for it: less
                // than the pin remembers is for the user to take.
                bool IsLess() => stored is { CredSsp: true } && !certificate.CredSsp;
                bool lost = IsLess();
                while (!IsKnown() || lost)
                {
                    (string question, string action, string declined) =
                        stored is null
                            ? ($"first connection to {server} · certificate {certificate.Fingerprint} · trust it?",
                                "Trust",
                                "certificate not trusted")
                        : IsKnown()
                            ? ($"{server} offers no protected login (CredSSP) any more · the password could be read on the way · connect without it?",
                                "Connect",
                                "the login is not protected any more · not connecting")
                            : ($"the certificate of {server} changed · stored {stored.Fingerprint}, now {certificate.Fingerprint}"
                                + (lost ? " · it offers no protected login (CredSSP) any more, the password could be read on the way" : string.Empty)
                                + " · replace the stored certificate?",
                                "Replace",
                                "certificate changed · not connecting");
                    bool accepted = await AskRdpCertificateAsync($"{TabTitle}: {question}", action);
                    if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
                    {
                        return false; // as above: its end took the question away
                    }

                    if (cancel.IsCancellationRequested)
                    {
                        return EndCancelledRdp();
                    }

                    if (!accepted)
                    {
                        OnRdpEnded(new RdpEnd(declined, Failed: true));
                        return false;
                    }

                    // Another tab may have pinned it while this question was up: then the answer was
                    // to another pin than the one there is now.
                    RdpServerCertificate? asked = stored;
                    if (!TryPin(out stored))
                    {
                        return false;
                    }

                    if (stored == asked)
                    {
                        break;
                    }

                    lost = IsLess();
                }

                if (certificate != stored)
                {
                    string? unsaved = null;
                    try
                    {
                        await Task.Run(() => pins.Save(session.Host, session.Port, jumpAddress, jumpPort, certificate)); // it may wait for the file
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        unsaved = ex.Message;
                    }

                    if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
                    {
                        return false; // as above
                    }

                    if (cancel.IsCancellationRequested)
                    {
                        return EndCancelledRdp();
                    }

                    // The pinned certificate itself, only its CredSSP not noted: the pin holds as it did.
                    if (unsaved is not null && (!IsSame() || lost))
                    {
                        OnRdpEnded(new RdpEnd($"the certificate pin could not be saved: {unsaved}", Failed: true));
                        return false;
                    }
                }

                _rdpCertificatePinned = true;
            }

            // The probe and the question wait: the jump may have dropped
            // meanwhile, and its loopback port gone to anything. The password
            // never goes to it (review F014).
            if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
            {
                return false;
            }

            if (tunnel is not { TunnelConnected: true })
            {
                OnRdpEnded(new RdpEnd("the jump host's connection closed", Failed: true));
                return false;
            }
        }

        (string gatewayUser, string gatewayDomain) = gatewayTarget.Length > 0 ? RdpDisplay.SplitUser(session.Rdp.GatewayUser) : (user, domain);
        var connection = new RdpConnection(connectHost, connectPort, user, domain, password, session.Rdp, default)
        {
            CertificateVerified = _rdpCertificatePinned,
            CredSspOnly = credSsp,
            GatewayUser = gatewayUser,
            GatewayDomain = gatewayDomain,
            GatewayPassword = gatewayTarget.Length > 0 ? gatewayPassword : password,
        };
        if (RdpControl.RdpServerProblem() is { } controlProblem)
        {
            _life.Ended();
            ClearBadge();
            ShowMessage(controlProblem, "Bad");
            ShowConnectScreen();
            DisposeRdpTunnel();
            return false;
        }

        _rdpSession = session;
        RecordChanged?.Invoke(); // with the user its login asked for
        var view = new RdpView();
        view.StatusChanged += OnRdpStatus;
        view.RoundTripMeasured += OnRdpRoundTrip;
        view.Ended += OnRdpControlEnded;
        view.LoggedOn += OnRdpLoggedOn;
        view.LogonAssumed += OnRdpLogonAssumed;
        view.DesktopShown += GiveDesktopKeyboard;
        view.DesktopLeft += HoldDesktopKeyboard;
        RdpView? previous = _rdpView;
        _rdpView = view;
        _rdpRecorded = false;
        view.FullScreenRequested += on => FullScreenRequested?.Invoke(on);
        view.LeaveRequested += side => LeaveRequested?.Invoke(side);
        ShowRdpSurface(view);
        previous?.Dispose();
        if (!FormStays)
        {
            PasswordField.Clear();
            GatewayPasswordField.Clear();
        }

        SetTitleParts(user, session.Host, session.Port);

        // Made only now, so no earlier end of this attempt can leave it for a
        // later logon to save (D2).
        ForgetRdpPendingSave();
        if (savePassword)
        {
            _rdpPendingSave = new RdpPendingSave(credentialTarget ?? string.Empty, new ProtectedSecret(password));
        }

        try
        {
            await view.ConnectAsync(connection);
            if (!ReferenceEquals(view, _rdpView))
            {
                return false; // cancelled while it started: the end has run
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or Win32Exception)
        {
            ForgetRdpPendingSave();
            _life.Ended();
            SetBadge("failed", BadBrush);
            ShowMessage($"rdp could not start: {ex.Message}", "Bad");
            ShowConnectScreen();
            DisposeRdpTunnel();
            DisposeRdpView();
            return false;
        }

        if (session.IsDirect)
        {
            _ = CheckRdpRefusalAsync(view, connectHost, connectPort);
        }

        return true;
    }

    /// <summary>
    /// A direct RDP connect whose control has no connection to the port 2 s
    /// after the start checks the port (5 s): a refusal, an unreachable
    /// network or an unknown host ends the tab at once with that line, where
    /// the control retried a refused port by itself for about 17 s (PLAN.md
    /// 3.13; the 2026-12-14 slow-test findings, E1). A server that answers is
    /// never checked, so it sees no extra connection; a check that times out
    /// leaves the end to the control.
    /// </summary>
    private async Task CheckRdpRefusalAsync(RdpView view, string host, int port)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        if (IsClosed || !ReferenceEquals(_rdpView, view) || IsConnected)
        {
            return;
        }

        if (await Task.Run(async () =>
            {
                System.Net.IPAddress[] addresses;
                try
                {
                    addresses = System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? literal) ? [literal] : await System.Net.Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                }
                catch (System.Net.Sockets.SocketException)
                {
                    addresses = [];
                }

                return LoopbackOwner.HasEstablishedTo(port, addresses);
            }).ConfigureAwait(true))
        {
            return;
        }

        string? cause = await Session.ProbeAsync(host, port, Session.ProbeTimeout, CancellationToken.None).ConfigureAwait(true);
        if (cause is null || cause.StartsWith(Session.TimedOutConnecting, StringComparison.Ordinal) ||
            IsClosed || !ReferenceEquals(_rdpView, view) || IsConnected)
        {
            return;
        }

        // The end the control would have reached after its retries: Windows'
        // text, and the card's cause check puts the refusal on its first line.
        OnRdpControlEnded(new RdpEnd(view.CouldNotConnectText(), Failed: true));
    }

    private void OnRdpStatus(string text)
    {
        if (IsClosed)
        {
            return;
        }

        if (text.StartsWith("connected · rdp", StringComparison.Ordinal))
        {
            bool resumed = IsConnected; // the control says it again after a resize or its own reconnect
            _life.Connected();
            HasConnected = true;
            if (!resumed)
            {
                CloseConnectedForm();
            }

            ResetActivity();
            RefreshActivityMark();
            ShowPhase();
            StopBusy();
            ClearBadge();
            string status = text;
            if (_rdpClipboard)
            {
                status += " · clipboard shared";
            }

            if (_rdpView is { SharesDrives: true })
            {
                status += " · drives shared";
            }

            if (_rdpVia.Length > 0 && !_rdpCertificatePinned)
            {
                status += " · certificate not verified";
            }

            string older = _rdpTunnel?.OlderWarning ?? string.Empty; // the jump hosts', the desktop itself has none
            status += older;
            string gateway = _rdpSession?.Rdp.Gateway ?? string.Empty;
            string notSaved = resumed ? string.Empty : SaveRdpGatewayPassword();
            _rdpConnectedStatus = (_rdpVia.Length > 0 ? $"{status} · via {_rdpVia}" : gateway.Length > 0 ? $"{status} · via gateway {gateway}" : status) + notSaved;
            _rdpConnectedBrush = older.Length > 0 || (_rdpVia.Length > 0 && !_rdpCertificatePinned) || notSaved.Length > 0 ? WarnBrush : DimBrush;
            ShowRdpConnected();
            if (_latencyTimer is not { IsEnabled: true })
            {
                StartLatencyTimer();
            }

            if (_rdpClipboard && Window.GetWindow(this) is MainWindow window)
            {
                window.NoticeRdpClipboard(TargetField.Text.Trim(), this);
            }

            return;
        }

        if (text.StartsWith("reconnecting", StringComparison.Ordinal))
        {
            SetBadge("reconnecting", AccBrush);
            SetStatus(text, WarnBrush);
            StopLatencyTimer();
            return;
        }

        SetStatus(text, WarnBrush);
    }

    /// <summary>
    /// The desktop is there, at the connect or again after a reconnect: it gets the keyboard, unless that is somewhere
    /// else. The control would take it wherever the user is typing (PLAN.md 3.13). A surface that held it gives it back,
    /// also beside an open question card.
    /// </summary>
    private void GiveDesktopKeyboard()
    {
        if (!IsClosed && (_rdpView is { IsKeyboardFocused: true } || Window.GetWindow(this) is MainWindow { TabMayTakeKeyboard: true }))
        {
            RefreshFocus();
        }
    }

    /// <summary>
    /// The desktop had the keyboard and reconnects: its surface holds it meanwhile, a question card open or not. Typing on
    /// does nothing there, the app's own keys work (PLAN.md 3.13).
    /// </summary>
    private void HoldDesktopKeyboard()
    {
        if (IsActive && Window.GetWindow(this) is MainWindow { TabsCovered: false })
        {
            _rdpView?.HoldKeyboard();
        }
    }

    /// <summary>The control's own measurement, shown when nothing better answers.</summary>
    private void OnRdpRoundTrip(int milliseconds) => _rdpReported = (milliseconds, DateTime.Now);

    /// <summary>
    /// Saves the RDP password the login page was told to keep; the reason when it
    /// could not be saved, null when it was or there was nothing to save (V20).
    /// </summary>
    private string? SaveRdpPasswordIfConfirmed()
    {
        if (_rdpPendingSave is not { } pending)
        {
            return null;
        }

        _rdpPendingSave = null;
        try
        {
            if (!IsStillSavedAs(pending.Target))
            {
                return "the saved session was changed meanwhile"; // or deleted, in another tab or window, while the login was asked
            }

            string password = pending.Password.Reveal();
            if (password.Length > 0)
            {
                SavedPasswords.Write(pending.Target, password);
            }

            return null;
        }
        catch (Win32Exception ex)
        {
            // A password over Credential Manager's limit, or a policy that
            // refuses saving: the logon itself goes on.
            return ex.Message;
        }
        finally
        {
            pending.Password.Dispose();
        }
    }

    private void ForgetRdpPendingSave()
    {
        _rdpPendingSave?.Password.Dispose();
        _rdpPendingSave = null;
    }

    private void OnRdpLoggedOn()
    {
        if (IsClosed)
        {
            return;
        }

        RecordRdpConnected();
        if (SaveRdpPasswordIfConfirmed() is { } notSaved)
        {
            // The logon worked; only the password was not kept.
            SetStatus($"password not saved: {notSaved}", WarnBrush);
            return;
        }

        if (_rdpConnectedStatus.Length > 0)
        {
            ShowRdpConnected();
        }
    }

    /// <summary>
    /// The connected line. Once the logon is only assumed, a password that still
    /// waits for the server's confirmation is named at its end, for as long as it waits.
    /// </summary>
    private void ShowRdpConnected()
    {
        bool waits = _rdpRecorded && _rdpPendingSave is not null;
        string line = waits ? $"{_rdpConnectedStatus} · password not saved yet: the server has not confirmed the logon" : _rdpConnectedStatus;
        Brush brush = waits ? WarnBrush : _rdpConnectedBrush;
        string full = line + _rdpTunnel?.OlderDetails;
        if (_underPassingWord is not null)
        {
            _underPassingWord = (line, brush, full); // the word has its few seconds, also when full screen ended with it and the size changes
            return;
        }

        SetStatus(line, brush, full);
    }

    private void OnRdpLogonAssumed()
    {
        if (IsClosed)
        {
            return;
        }

        RecordRdpConnected();
        if (_rdpPendingSave is not null)
        {
            ShowRdpConnected();
        }
    }

    /// <summary>
    /// The desktop is there: the server confirmed the logon, or (xrdp, which never
    /// does) nothing refused it in the logon wait. Not at the control's
    /// "connected", which comes before the logon. A confirmation after the wait, or
    /// the logon of the control's own reconnect, is the same connection.
    /// </summary>
    private void RecordRdpConnected()
    {
        if (!_rdpRecorded)
        {
            _rdpRecorded = true;
            RecordSavedSessionConnected();
        }
    }

    private void OnRdpControlEnded(RdpEnd end) => OnRdpEnded(end with { FromControl = true });

    private void OnRdpEnded(RdpEnd end)
    {
        if (IsClosed)
        {
            return;
        }

        bool fromForm = IsConnecting && _connectFromForm;
        bool refused = end.Failed && string.Equals(end.Message, RdpLifecycle.LoginRefused, StringComparison.Ordinal);
        bool saveRefused = _rdpPendingSave is not null;
        SavedSession? refusedSession = _rdpSession;
        ForgetRdpPendingSave();
        // The tab asks for the password again only when the server refused it
        // and nothing else will ask first. That is the one end that keeps the
        // jump host's tunnel: the login goes back to the same host.
        // Any refused password asks again, a save ticked or not; the save
        // choice goes on with it (review F061).
        bool askAgain = refused && refusedSession is not null && !_connectFromForm;
        if (!askAgain)
        {
            ForgetRdpGatewayLogin(); // else only the computer's is asked again
        }

        if (end.Failed && end.Message == RdpLifecycle.GatewayRefused && refusedSession is not null)
        {
            _refusedSaved[GatewayLoginTarget(refusedSession)] = SavedPasswords.Writes;
        }

        // The tunnel is the tab's only way to the host. When the control ends
        // the tab because the local tunnel died, its generic network message
        // blames the remote computer; the jump host is what went away. Only a
        // failed end is the tunnel's: a normal end (log-off, stopped
        // reconnecting) keeps its own wording.
        if (end.Failed && _rdpTunnel is { } tunnel && _rdpJumpName.Length > 0 && !tunnel.TunnelConnected)
        {
            end = new RdpEnd($"jump host {_rdpJumpName}: {tunnel.TunnelLostReason}", Failed: true);
        }
        else if (end.Failed && _rdpTunnel is { } refusing && _rdpJumpName.Length > 0 &&
                 refusing.TunnelRefusal is { Length: > 0 } refusal && _rdpSession is { } through)
        {
            // The jump host is up but would not open the way on (forwarding
            // off, the target unreachable from it): say so, not the control's
            // "can't connect to the remote computer" (2026-12-03, a Synology
            // jump host with AllowTcpForwarding off).
            end = new RdpEnd(
                $"jump host {_rdpJumpName} refused the tunnel to {Session.DisplayHost(through.Host, through.Port)}: {refusal}",
                Failed: true);
        }

        bool wasConnected = IsConnected;
        _life.Ended();
        ResetActivity();
        RefreshActivityMark();
        StopBusy();
        if (end.Failed)
        {
            SetBadge("failed", BadBrush);
            ShowMessage(end.Message, "Bad");
        }
        else
        {
            SetBadge("closed", DimBrush);
            ShowMessage(end.Message, "Dim");
        }

        _rdpEndReason = end.Message;
        _rdpEndFromControl = end.FromControl;
        SetStatus($"disconnected · {end.Message}", end.Failed ? BadBrush : DimBrush);
        _endSaid = true;
        ShowPhase();
        if (end.Failed && !wasConnected && _rdpJumpName.Length == 0 && _rdpSession is { } ended && ended.Proxy.Length == 0)
        {
            // Behind a gateway that one is looked for: the computer need not be reached from here.
            (string host, int port) = RdpSettings.TryParseGateway(ended.Rdp.Gateway, out string gateway, out int gatewayPort)
                ? (gateway, gatewayPort) : (ended.Host, ended.Port);
            StartRdpCauseCheck(host, port);
        }

        if (!askAgain || _rdpTunnel is not { TunnelConnected: true })
        {
            DisposeRdpTunnel();
        }

        DisposeRdpView();
        if (askAgain && refusedSession is { } session)
        {
            AskRdpLogin(session, "the server refused the password", save: saveRefused);
            return;
        }

        if (fromForm && IsFormShown)
        {
            AfterFailure();
        }
    }

    /// <summary>
    /// The jump connection under this tab's tunnel died. Raised on a
    /// thread-pool thread, so the tab work is dispatched to the UI thread; the
    /// event names the tunnel it belongs to, and a tab whose tunnel has been
    /// replaced or disposed ignores it. Ending goes through
    /// <see cref="OnRdpEnded"/>, which disposes the surface and the tunnel and
    /// closes the local port.
    /// </summary>
    private void OnRdpTunnelLost(Session tunnel, string reason)
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed || !ReferenceEquals(tunnel, _rdpTunnel))
            {
                return;
            }

            OnRdpEnded(new RdpEnd($"jump host {_rdpJumpName}: {reason}", Failed: true));
        });
    }

    /// <summary>The tunnel lives exactly as long as the tab's rdp connection.</summary>
    private void DisposeRdpTunnel()
    {
        Session? tunnel = _rdpTunnel;
        Action<string>? lost = _rdpTunnelLost;
        _rdpTunnel = null;
        _rdpTunnelLost = null;
        _rdpJumpName = string.Empty;
        _rdpTunnelFor = null;
        _rdpConnectPort = 0;
        _rdpVia = string.Empty;
        _dropRdpCertificateQuestion?.Invoke(); // what it asks about can no longer be reached
        if (tunnel is not null)
        {
            if (lost is not null)
            {
                tunnel.TunnelLost -= lost;
            }

            _ = DisposeSessionAsync(tunnel);
        }
    }

    /// <summary>The tab hears nothing more of this surface: a late logon would count for an attempt that has ended.</summary>
    private void LeaveRdpView(RdpView view)
    {
        view.StatusChanged -= OnRdpStatus;
        view.RoundTripMeasured -= OnRdpRoundTrip;
        view.Ended -= OnRdpControlEnded;
        view.LoggedOn -= OnRdpLoggedOn;
        view.LogonAssumed -= OnRdpLogonAssumed;
        view.DesktopShown -= GiveDesktopKeyboard;
        view.DesktopLeft -= HoldDesktopKeyboard;
    }

    /// <summary>Detaches and disposes the tab's RDP surface; safe to call from its own event.</summary>
    private void DisposeRdpView()
    {
        RdpView? view = _rdpView;
        _rdpView = null;
        if (view is null)
        {
            return;
        }

        LeaveRdpView(view);
        StopLatencyTimer();
        RdpHost.Content = null;
        // Only this event-path deferral stays: disposing inline would re-enter
        // the RDP control from inside its own event.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => view.Dispose());
    }

    /// <summary>
    /// The tunnel certificate question in the tab's card: true for Trust,
    /// Replace or Connect, false for Cancel, Escape, a closed tab or no window, and when
    /// the tab's own Cancel or a lost tunnel takes it away.
    /// </summary>
    private async Task<bool> AskRdpCertificateAsync(string question, string action)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return false;
        }

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(bool accepted)
        {
            _dropRdpCertificateQuestion = null;

            // A connect started from this tab's form keeps the form modal (and
            // the window disabled) until it ends; step it aside so the card
            // can open, and give it back once the question is answered.
            ResumeDialogAfterPrompt();
            answer.TrySetResult(accepted);
        }

        var asked = new Question
        {
            Text = question,
            Action = action,
            OnYes = () => Done(true),
            OnCancel = () => Done(false),
            Tab = this,
            Source = QuestionSource.App,
        };
        _dropRdpCertificateQuestion = () =>
        {
            // Its window now: a tab that moves takes its question along.
            (Window.GetWindow(this) as MainWindow)?.RemoveQuestion(asked, keepsKeyboard: true);
            Done(false);
        };
        SuspendDialogForPrompt();
        if (!window.Ask(asked))
        {
            Done(false);
        }

        return await answer.Task;
    }

    /// <summary>
    /// An RDP tab's jump host asks its unknown key in the tab's own dialog, as
    /// an SSH tab asks in its terminal (PLAN.md 3.13). Runs on the connect
    /// thread: the page opens on the UI thread when the tab is shown and no
    /// other modal is up, and this thread waits for the answer. Closing the
    /// tab declines and releases it.
    /// </summary>
    private bool AskHostKeyInRdpDialog(HostKeyQuestion question, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (IsClosed)
        {
            return false;
        }

        using var done = new ManualResetEventSlim(false);
        var request = new RdpHostKeyRequest(question, done);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ShowRdpHostKeyWhenReady(request, cancel));
        done.Wait(CancellationToken.None); // a cancel answers it too
        return !IsClosed && question.Accept;
    }

    /// <summary>The request reached the UI thread: wait for the tab, then open the page.</summary>
    private void ShowRdpHostKeyWhenReady(RdpHostKeyRequest request, CancellationToken cancel)
    {
        // A cancelled connect may still come to its question, also when the next one runs.
        if (IsClosed || !_rdpJumpMayAsk || cancel.IsCancellationRequested)
        {
            AnswerRdpHostKey(request, accepted: false);
            return;
        }

        _rdpHostKeyRequest = request;
        if (!MayAsk)
        {
            StepOwnFormAsideFor(OwnerWindow ?? Window.GetWindow(this)!); // it holds the window, which could not come forward to ask
            SetBadge("asks", WarnBrush);
            return;
        }

        ShowRdpHostKey(request);
    }

    /// <summary>The tab was shown: open the key page that waited for it.</summary>
    private void ShowPendingRdpHostKey()
    {
        if (IsClosed || !MayAsk || _rdpHostKeyRequest is not { } request || _rdpHostKeyDialog is not null)
        {
            return;
        }

        ShowRdpHostKey(request);
    }

    private void ShowRdpHostKey(RdpHostKeyRequest request)
    {
        if (IsClosed || _rdpHostKeyDialog is not null)
        {
            return;
        }

        Window? owner = OwnerWindow ?? Window.GetWindow(this);
        if (owner is null)
        {
            AnswerRdpHostKey(request, accepted: false);
            return;
        }

        // This tab's own connection form steps aside, as it does for a
        // terminal question; another modal (Settings) owns the window: keep
        // the request and open the page when that modal closes, rather than
        // stacking a second ModalDialog and re-enabling the owner early.
        StepOwnFormAsideFor(owner);
        if (!owner.IsEnabled)
        {
            SetBadge("asks", WarnBrush);
            WaitForRdpHostKeyOwner(owner);
            return;
        }

        StopWaitingForRdpHostKeyOwner();
        // The SSH tab's terminal words (stage 2); Cancel is the default, as the
        // native box's No was (PLAN.md 3.13).
        HostKeyQuestion question = request.Question;
        string display = Session.DisplayHost(question.Host, question.Port);
        string text = question.OtherKnownTypes.Count == 0
            ? $"The authenticity of host '{display}' can't be established.\r\n" +
              $"{question.KeyType} key fingerprint is {question.Fingerprint}."
            : $"known_hosts has {string.Join(", ", question.OtherKnownTypes)} for {display}, " +
              $"but the server sent a new {question.KeyType} key {question.Fingerprint}.\r\n" +
              "This is expected only if the server's keys were changed on purpose.";
        text += question.PuttyLine is { } putty ? "\r\n" + putty : string.Empty;
        text += question.NotSaved ? "\r\n" + KeyNotSaved : string.Empty;
        var accept = new MessageButton(question.NotSaved ? "Accept" : "Accept and Save", "RdpHostKeyAccept");
        var page = new MessagePage("RdpHostKey", MessageIcon.None, string.Empty, text,
            [accept, new MessageButton("Cancel", "RdpHostKeyCancel", IsDefault: true, IsCancel: true)]);
        var dialog = new ModalDialog(owner, page, "rdp host key", "RdpHostKeyDialog");
        _rdpHostKeyDialog = dialog;
        SetBadge("asks", WarnBrush);

        // Accept, Cancel, Escape and the caption × all close the page; only
        // Accept trusts the key. A declined key keeps the box's ending.
        dialog.Cancelled += () => AnswerRdpHostKey(request, accepted: false);
        page.Chosen += choice => AnswerRdpHostKey(request, ReferenceEquals(choice, accept));
        dialog.ShowOver();
    }

    private void AnswerRdpHostKey(RdpHostKeyRequest request, bool accepted)
    {
        // A page event can arrive after the tab closed and declined already:
        // the first answer is the only one.
        if (request.Done.IsSet && !ReferenceEquals(_rdpHostKeyRequest, request))
        {
            return;
        }

        request.Question.Accept = accepted;
        if (ReferenceEquals(_rdpHostKeyRequest, request))
        {
            _rdpHostKeyRequest = null;
            StopWaitingForRdpHostKeyOwner();
            ModalDialog? dialog = _rdpHostKeyDialog;
            _rdpHostKeyDialog = null;
            dialog?.CloseForm();
            ResumeDialogAfterPrompt();
            if (accepted && !IsClosed)
            {
                SetBadge("connecting", AccBrush);
            }
        }

        request.Done.Set();
    }

    private void WaitForRdpHostKeyOwner(Window owner)
    {
        if (ReferenceEquals(_rdpHostKeyWaitOwner, owner))
        {
            return;
        }

        StopWaitingForRdpHostKeyOwner();
        _rdpHostKeyWaitOwner = owner;
        owner.IsEnabledChanged += OnRdpHostKeyOwnerEnabled;
    }

    private void StopWaitingForRdpHostKeyOwner()
    {
        if (_rdpHostKeyWaitOwner is { } owner)
        {
            owner.IsEnabledChanged -= OnRdpHostKeyOwnerEnabled;
            _rdpHostKeyWaitOwner = null;
        }
    }

    private void OnRdpHostKeyOwnerEnabled(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            StopWaitingForRdpHostKeyOwner();
            ShowPendingRdpHostKey();
        }
    }

    /// <summary>
    /// A connect started from this tab's own connection form keeps that form
    /// open (and the window disabled) while it connects. An RDP page asked
    /// meanwhile (the jump host's key or password) must not wait for that
    /// form to close, which it never does while the connect waits: the form
    /// steps aside as it does for a terminal question (SuspendDialogForPrompt)
    /// and comes back when the page is answered (2026-12-03: an RDP tab via a
    /// jump host, connected from its form, hung at `asks`).
    /// </summary>
    private void StepOwnFormAsideFor(Window owner)
    {
        if (!owner.IsEnabled && _dialog is { IsLoaded: true, IsSuspended: false } dialog &&
            ReferenceEquals(dialog.Owner, owner))
        {
            SuspendDialogForPrompt();
        }
    }

    /// <summary>
    /// An RDP tab's jump host asks its password, a passphrase or what its server
    /// asks besides in the tab's dialog: there is
    /// no terminal, and the jump has no form. Runs on the connect thread and
    /// waits for the answer; the page waits for the tab to be shown and for
    /// another modal to close, as the host-key page does (PLAN.md 3.9).
    /// </summary>
    private string? AskRdpJumpInRdpDialog(Func<ManualResetEventSlim, RdpJumpLoginRequest> ask, CancellationToken cancel)
    {
        if (IsClosed)
        {
            return null;
        }

        using var done = new ManualResetEventSlim(false);
        RdpJumpLoginRequest request = ask(done);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ShowRdpJumpLoginWhenReady(request, cancel));
        done.Wait(CancellationToken.None);
        return IsClosed ? null : request.Answer;
    }

    private void ShowRdpJumpLoginWhenReady(RdpJumpLoginRequest request, CancellationToken cancel)
    {
        if (IsClosed || !_rdpJumpMayAsk || cancel.IsCancellationRequested)
        {
            AnswerRdpJumpLogin(request, null);
            return;
        }

        _attemptAsked = true;
        EndObsoleteRdpJumpLogin();
        _rdpJumpLoginRequest = request;
        if (!MayAsk)
        {
            StepOwnFormAsideFor(OwnerWindow ?? Window.GetWindow(this)!); // it holds the window, which could not come forward to ask
            SetBadge("asks", WarnBrush);
            return;
        }

        ShowRdpJumpLogin(request);
    }

    private void ShowPendingRdpJumpLogin()
    {
        if (IsClosed || !MayAsk || _rdpJumpLoginRequest is not { } request || _rdpJumpLoginDialog is not null)
        {
            return;
        }

        ShowRdpJumpLogin(request);
    }

    private void ShowRdpJumpLogin(RdpJumpLoginRequest request)
    {
        if (IsClosed || _rdpJumpLoginDialog is not null)
        {
            return;
        }

        Window? owner = OwnerWindow ?? Window.GetWindow(this);
        if (owner is null)
        {
            AnswerRdpJumpLogin(request, null);
            return;
        }

        StepOwnFormAsideFor(owner);
        if (!owner.IsEnabled)
        {
            SetBadge("asks", WarnBrush);
            WaitForRdpJumpLoginOwner(owner);
            return;
        }

        StopWaitingForRdpJumpLoginOwner();
        (string jumpUser, _, _) = Session.ParseTarget(request.Jump.Target);
        string? message = request.Key is { } key
            ? (request.Attempt == 0 ? $"the key {key} is encrypted" : $"wrong passphrase for the key {key}")
            : request.Refused ?? "jump host";
        var page = new RdpLoginPage(
            $"jump host {request.Jump.Name} · {request.Jump.Target}",
            jumpUser,
            savedFor: null,
            message,
            save: false,
            lockUser: true,
            passphrase: request.Key is not null,
            question: request.Question,
            echoed: request.Echoed,
            instruction: request.Instruction);
        var dialog = new ModalDialog(owner, page, "rdp login", "RdpLoginDialog");
        _rdpJumpLoginDialog = dialog;
        SetBadge("asks", WarnBrush);

        dialog.Cancelled += () => AnswerRdpJumpLogin(request, null);
        dialog.Closed += (_, _) => page.ClearSecret(); // half typed, when the connection took the question with it
        page.Answered += answered =>
        {
            string? password = answered ? page.Password : null;
            page.ClearSecret();
            AnswerRdpJumpLogin(request, password);
        };
        dialog.ShowOver();
    }

    /// <summary>The login went on without the answer to the page that is open, which ends as a terminal's question does.</summary>
    private void EndObsoleteRdpJumpLogin()
    {
        if (_rdpJumpLoginRequest is { } obsolete)
        {
            AnswerRdpJumpLogin(obsolete, null);
            _rdpJumpMayAsk = true;
            SetBadgeOnUi("connecting", AccBrush);
        }
    }

    private void AnswerRdpJumpLogin(RdpJumpLoginRequest request, string? answer)
    {
        if (request.Done.IsSet && !ReferenceEquals(_rdpJumpLoginRequest, request))
        {
            return;
        }

        request.Answer = answer;
        if (ReferenceEquals(_rdpJumpLoginRequest, request))
        {
            if (answer is null)
            {
                _rdpJumpMayAsk = false; // a cancel ends the login: its server may have more to ask
            }

            _rdpJumpLoginRequest = null;
            StopWaitingForRdpJumpLoginOwner();
            ModalDialog? dialog = _rdpJumpLoginDialog;
            _rdpJumpLoginDialog = null;
            dialog?.CloseForm();
            ResumeDialogAfterPrompt();
            if (answer is not null && !IsClosed)
            {
                SetBadge("connecting", AccBrush);
            }
        }

        request.Done.Set();
    }

    private void WaitForRdpJumpLoginOwner(Window owner)
    {
        if (ReferenceEquals(_rdpJumpLoginWaitOwner, owner))
        {
            return;
        }

        StopWaitingForRdpJumpLoginOwner();
        _rdpJumpLoginWaitOwner = owner;
        owner.IsEnabledChanged += OnRdpJumpLoginOwnerEnabled;
    }

    private void StopWaitingForRdpJumpLoginOwner()
    {
        if (_rdpJumpLoginWaitOwner is { } owner)
        {
            owner.IsEnabledChanged -= OnRdpJumpLoginOwnerEnabled;
            _rdpJumpLoginWaitOwner = null;
        }
    }

    private void OnRdpJumpLoginOwnerEnabled(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            StopWaitingForRdpJumpLoginOwner();
            ShowPendingRdpJumpLogin();
        }
    }

    /// <summary>
    /// An SSH tab asks its host-key question in its terminal, as OpenSSH does:
    /// the answer is echoed, <c>y</c>/<c>yes</c> accepts, <c>n</c>/<c>no</c>
    /// declines, anything else asks again, and Escape/Ctrl+C declines. There
    /// is no timer: the server's own grace time applies.
    /// </summary>
    private bool AskHostKeyInTerminal(HostKeyQuestion question, CancellationToken cancel)
    {
        if (IsClosed)
        {
            return false;
        }

        string display = Session.DisplayHost(question.Host, question.Port);
        SuspendDialogForPrompt();
        FocusTerminalOnUi();
        try
        {
            if (question.OtherKnownTypes.Count == 0)
            {
                _bridge.Show($"The authenticity of host '{display}' can't be established.\r\n");
                _bridge.Show($"{question.KeyType} key fingerprint is {question.Fingerprint}.\r\n");
            }
            else
            {
                _bridge.Show(
                    $"known_hosts has {string.Join(", ", question.OtherKnownTypes)} for {display}, " +
                    $"but the server sent a new {question.KeyType} key {question.Fingerprint}.\r\n");
                _bridge.Show("This is expected only if the server's keys were changed on purpose.\r\n");
            }

            if (question.PuttyLine is { } putty)
            {
                _bridge.Show(putty + "\r\n");
            }

            if (question.NotSaved)
            {
                _bridge.Show(KeyNotSaved + "\r\n");
            }

            while (!IsClosed)
            {
                string? answer = AskLogin(question.NotSaved ? "Accept? (y/n): " : "Accept and save? (y/n): ", hidden: false, cancel);
                if (answer is null)
                {
                    break;
                }

                string choice = answer.Trim();
                if (choice.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                    choice.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    question.Accept = true;
                    return true;
                }

                if (choice.Equals("n", StringComparison.OrdinalIgnoreCase) ||
                    choice.Equals("no", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                _bridge.Show("Please type y or n: \r\n");
            }

            question.Accept = false;
            return false;
        }
        finally
        {
            ResumeDialogAfterPrompt();
        }
    }

    private const string KeyNotSaved = "known_hosts is UTF-16, which ssh cannot read: the key is not saved until you save the file as UTF-8.";

    private void EnterPassphraseMode()
    {
        _passphraseMode = true;
        _passphraseChoice = ChosenKey(KeyPathField);
        PasswordField.Clear();
        ApplyAuthVisibility();
        AskIn(PasswordField);
    }

    private void LeavePassphraseMode()
    {
        _passphraseMode = false;
        PasswordField.Clear();
        ApplyAuthVisibility();
    }

    /// <summary>
    /// One place decides which of the key-path and password controls is in the
    /// field: key, password, or the in-place passphrase for an encrypted key.
    /// </summary>
    private void ApplyAuthVisibility()
    {
        if (PasswordRow is null || KeyRow is null || AuthCombo is null)
        {
            return;
        }

        bool password = AuthCombo.SelectedIndex == (int)SavedSessionAuth.Password;
        bool key = AuthCombo.SelectedIndex == (int)SavedSessionAuth.Key;
        Visibility passwordRow = password || _passphraseMode ? Visibility.Visible : Visibility.Collapsed;
        PasswordLabel.Text = _passphraseMode ? "passphrase" : "password";
        AutomationProperties.SetName(PasswordField, _passphraseMode ? "Passphrase" : "Password");
        PasswordLabel.Visibility = passwordRow;
        PasswordRow.Visibility = passwordRow;
        Visibility saveBox = password && !_passphraseMode ? Visibility.Visible : Visibility.Collapsed;
        SavePasswordCheck.Visibility = saveBox;
        PasswordStateRow.Visibility =
            !_passphraseMode &&
            (PasswordState.Text.Length > 0 || ForgetPasswordButton.Visibility == Visibility.Visible ||
             AskAgainButton.Visibility == Visibility.Visible)
                ? Visibility.Visible
                : Visibility.Collapsed;
        KeyLabel.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        KeyRow.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The password state under the row for a named session:
    /// <c>saved · leave empty to use it</c> with Forget, or
    /// <c>never offered</c> with Ask Again. Never is independent of the auth
    /// method, so a mark made by a key session's password fallback still has
    /// its undo. Both buttons show when a password is saved and the target is
    /// also marked never. An ssh session with another method says so when a
    /// password is saved that its login would go on to (PLAN.md 2.4).
    /// </summary>
    private void UpdatePasswordState(SavedSession session, bool resetSaveChoice = true)
    {
        bool named = session.Name.Length > 0;
        _passwordStateTarget = CredentialTargetOf(_passwordStateOf);
        bool saved = named && session.Auth == SavedSessionAuth.Password &&
            SavedPasswords.Exists(_passwordStateTarget);
        bool fallback = named && session is { Protocol: SessionProtocol.Ssh, Auth: not SavedSessionAuth.Password } &&
            _passwordStateOf.EffectiveUser is { Length: > 0 } user &&
            SavedPasswords.ReadForLogin(user, _passwordStateOf.Host, _passwordStateOf.Port) is not null;
        bool never = named && AppSettings.Current.NeverOffers(_passwordStateTarget);
        if (resetSaveChoice)
        {
            SavePasswordCheck.IsChecked = saved;
            _tickedTarget = saved ? _passwordStateTarget : string.Empty;
        }

        PasswordState.Text = saved ? "saved · leave empty to use it"
            : fallback ? "a password is saved for this address"
            : never ? "never offered" : string.Empty;
        ForgetPasswordButton.Visibility = saved || fallback ? Visibility.Visible : Visibility.Collapsed;
        AskAgainButton.Visibility = never ? Visibility.Visible : Visibility.Collapsed;
        _leavesPassword = saved && AuthCombo.SelectedIndex != (int)SavedSessionAuth.Password;
        if (_leavesPassword)
        {
            ShowLeftPassword(session);
        }
    }

    /// <summary>
    /// The state of a password session that the form shows with another method: what Save would do with its saved
    /// password. Nothing once the address is another one too: whether it goes then depends on more (<see cref="SavedPasswords.ForgetLeft"/>).
    /// </summary>
    private void ShowLeftPassword(SavedSession session)
    {
        SavedSession after = SessionMerge.Merge(session, _formFilled, FormAsItStands(session.Name));
        bool here = IsItsAddress(session) && IsItsAddress(after); // the form a cancelled edit put back may have another than its session
        PasswordState.Text = !here ? string.Empty
            : SavedPasswords.IsUsed(_passwordStateTarget, [.. _savedSessions.Select(item =>
                string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase) ? after : item)])
                ? "a password is saved for this address"
                : "the saved password is forgotten on Save";
        ForgetPasswordButton.Visibility = here ? Visibility.Visible : Visibility.Collapsed;

        bool IsItsAddress(SavedSession one) => string.Equals(CredentialTargetOf(one), _passwordStateTarget, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>At every key typed there, so without a look in Credential Manager.</summary>
    private void AddressChanged()
    {
        if (_leavesPassword && !_openingSaved && _linkedSession is { } session)
        {
            ShowLeftPassword(session);
            ApplyAuthVisibility();
        }
    }

    private void ForgetPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_passwordStateTarget.Length > 0)
        {
            try
            {
                SavedPasswords.Delete(_passwordStateTarget);
            }
            catch (Win32Exception ex)
            {
                ShowMessage($"the saved password could not be forgotten: {ex.Message}", "Bad");
                return;
            }
        }

        SavePasswordCheck.IsChecked = false;
        UpdatePasswordState(_linkedSession ?? new SavedSession());
    }

    /// <summary>The Credential Manager name of the password of the proxy in the form; null when it has no user.</summary>
    private string? FormProxyTarget() =>
        ProxySetting.TryParse(ProxyField.Text, out ProxySetting? proxy, out _) && proxy is { User.Length: > 0 } ? proxy.CredentialTarget : null;

    /// <summary>The same for the gateway in the form (PLAN.md 3.13).</summary>
    private string? FormGatewayTarget() =>
        new SavedSession { Rdp = new RdpSettings { Gateway = FormGateway(), GatewayUser = GatewayUserField.Text.Trim() } }.GatewayCredentialTarget is { Length: > 0 } target ? target : null;

    private WayPassword ProxyPasswordRow =>
        field ??= new WayPassword(ProxyPasswordField, ProxyPasswordHint, ForgetProxyPasswordButton, FormProxyTarget);

    private WayPassword GatewayPasswordRow =>
        field ??= new WayPassword(GatewayPasswordField, GatewayPasswordHint, ForgetGatewayPasswordButton, FormGatewayTarget);

    private void ProxyField_TextChanged(object sender, TextChangedEventArgs e) => ProxyPasswordRow.Look();

    private void ProxyPasswordField_PasswordChanged(object sender, RoutedEventArgs e) => ProxyPasswordRow.Show();

    private void ForgetProxyPasswordButton_Click(object sender, RoutedEventArgs e) => ForgetWayPassword(ProxyPasswordRow);

    private void GatewayPasswordField_PasswordChanged(object sender, RoutedEventArgs e) => GatewayPasswordRow.Show();

    private void ForgetGatewayPasswordButton_Click(object sender, RoutedEventArgs e) => ForgetWayPassword(GatewayPasswordRow);

    private void ForgetWayPassword(WayPassword row)
    {
        try
        {
            row.Forget();
        }
        catch (Win32Exception ex)
        {
            ShowMessage($"the saved password could not be forgotten: {ex.Message}", "Bad");
        }
    }

    /// <summary>
    /// The password row of a proxy or a gateway: whether one is saved for what stands in the form (PLAN.md 3.8). Asked
    /// beside the window's thread, since it is asked at every key typed there; only the last answer counts.
    /// </summary>
    private sealed class WayPassword(PasswordBox box, TextBlock hint, Button forget, Func<string?> target)
    {
        private bool _saved;
        private int _look;

        public async void Look()
        {
            int look = ++_look;
            _saved = false; // what was found was for another one, or from before
            Show();
            if (target() is not { } name)
            {
                return;
            }

            bool saved = await Task.Run(() => SavedPasswords.Exists(name));
            if (look == _look)
            {
                _saved = saved;
                Show();
            }
        }

        /// <summary>The words in the empty box, for a screen reader the box's help, and Forget.</summary>
        public void Show()
        {
            using SecureString typed = box.SecurePassword; // not Password: only its length is asked
            bool shown = _saved && typed.Length == 0;
            hint.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetHelpText(box, shown ? hint.Text : string.Empty); // empty: its tooltip
            forget.Visibility = _saved ? Visibility.Visible : Visibility.Collapsed;
        }

        public void Forget()
        {
            if (target() is { } name)
            {
                SavedPasswords.Delete(name);
            }

            Look();
        }
    }

    private void AskAgainButton_Click(object sender, RoutedEventArgs e)
    {
        if (_passwordStateTarget.Length > 0)
        {
            try
            {
                string target = _passwordStateTarget;
                AppSettings.Update(settings => settings.WithNeverOffer(target, false), out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
                return;
            }
        }

        UpdatePasswordState(_linkedSession ?? new SavedSession(), resetSaveChoice: false);
    }

    /// <summary>
    /// Makes a tab ready that connects later, perhaps in the background; call it while the tab is selected. A
    /// remote desktop needs no terminal, but its view laid out once: nothing in one that never was takes the keyboard.
    /// </summary>
    internal async Task PrepareAsync(SessionProtocol protocol)
    {
        if (protocol == SessionProtocol.Rdp)
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            return;
        }

        await PrepareTerminalAsync();
    }

    /// <summary>Starts the native terminal; call it while the tab is selected, so a background startup tab can load it.</summary>
    internal async Task PrepareTerminalAsync()
    {
        ShowTerminalSurface();
        if (_terminal is not null)
        {
            return;
        }

        if (!TerminalNative.SetHistorySize(AppSettings.Current.ScrollbackLines))
        {
            throw new InvalidOperationException($"the terminal refused a history of {AppSettings.Current.ScrollbackLines} lines");
        }

        var terminal = new TerminalControl();
        AutomationProperties.SetAutomationId(terminal, "TerminalControl");
        AutomationProperties.SetName(terminal, "Terminal");
        TerminalHost.Content = terminal;
        TerminalHost.Visibility = Visibility.Visible;

        if (!terminal.IsLoaded)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs e) => loaded.TrySetResult();
            terminal.Loaded += OnLoaded;
            try
            {
                await loaded.Task.WaitAsync(TerminalLoadDeadline);
            }
            catch (TimeoutException) when (IsClosed)
            {
                // Closed before it was shown: it goes below.
            }
            catch (TimeoutException)
            {
                // The next connect makes a new one.
                FindHwndHost(terminal)?.Dispose();
                if (ReferenceEquals(TerminalHost.Content, terminal))
                {
                    TerminalHost.Content = null;
                }

                throw;
            }
            finally
            {
                terminal.Loaded -= OnLoaded;
            }

            if (DropIfClosed(terminal))
            {
                return;
            }
        }

        // SCREENS.md 2, 3: Cascadia Mono at 13 px (10 pt) unless the session or
        // the settings say otherwise; colours are the scheme's real ANSI.
        _appliedFont = TerminalFont();
        _appliedScheme = TerminalScheme;
        terminal.SetTheme(MakeTheme(_appliedScheme), _appliedFont.Family, (short)_appliedFont.Size, ThemeBackground(_appliedScheme));
        TerminalSurface.Background = ThemeBackgroundBrush(_appliedScheme);
        terminal.Connection = _bridge;
        ShowSettingsCursor();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (DropIfClosed(terminal))
        {
            return;
        }

        _terminal = terminal;
        if (!TerminalNative.SetSnapOnInput(terminal, AppSettings.Current.ScrollToBottomOnInput))
        {
            throw new InvalidOperationException("the terminal refused the snap-on-input setting");
        }

        _scrollChangedSubscription = TerminalNative.ScrollChanged(
            terminal,
            () =>
            {
                ClearHover();
                if (_scrollHelpQueued)
                {
                    // A burst of scroll changes: the queued update reads the
                    // position that is current when it runs, so only the last
                    // one of the burst matters.
                    return;
                }

                _scrollHelpQueued = true;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    _scrollHelpQueued = false;
                    UpdateScrollHelp();
                });
            });
        string delimiters = AppSettings.Current.WordDelimiters.Contains(' ')
            ? AppSettings.Current.WordDelimiters
            : AppSettings.Current.WordDelimiters + " ";
        if (!TerminalNative.SetWordDelimiters(terminal, delimiters))
        {
            throw new InvalidOperationException("the terminal refused the word delimiters");
        }

        TerminalNative.SetUrlDetection(terminal, true);
        TerminalNative.SetKeywords(terminal, KeywordHighlight.Spec(AppSettings.Current, _appliedScheme));

        _terminalHost = FindHwndHost(terminal);
        _terminalHwnd = _terminalHost?.Handle ?? IntPtr.Zero;
        if (_terminalHost is not null)
        {
            StartupTrace.Mark("first-terminal");
            _terminalHost.MessageHook += TerminalMessageHook;
        }

        _columns = (uint)Math.Max(terminal.Columns, 1);
        _rows = (uint)Math.Max(terminal.Rows, 1);
        if (_terminalHwnd != IntPtr.Zero)
        {
            _mouseFilter = FilterTerminalMessage;
            ComponentDispatcher.ThreadFilterMessage += _mouseFilter;
        }
    }

    /// <summary>The tab was closed while its terminal was being made: DisposeSession found none, so it goes here.</summary>
    private bool DropIfClosed(TerminalControl terminal)
    {
        if (IsClosed)
        {
            FindHwndHost(terminal)?.Dispose();
            TerminalHost.Content = null;
        }

        return IsClosed;
    }

    /// <summary>The scheme's background, foreground, selection and ANSI colours 0–15, not design tokens (PLAN.md 6).</summary>
    internal static TerminalTheme MakeTheme(ColorScheme scheme)
    {
        (int background, int foreground, int selection, int[] colors) = ColorSchemes.Palette(scheme);
        return new TerminalTheme
        {
            DefaultBackground = Rgb(background),
            DefaultForeground = Rgb(foreground),
            DefaultSelectionBackground = Rgb(selection),
            // Reduced motion: no blinking cursor when Windows animations are off.
            CursorStyle = CursorStyles.ThemeStyle(
                AppSettings.Current.CursorShape,
                AppSettings.Current.CursorBlink,
                SystemParameters.ClientAreaAnimation),
            ColorTable = [.. colors.Select(Rgb)],
        };
    }

    /// <summary>The scheme's background as a WPF colour, for <c>SetTheme</c>'s backdrop.</summary>
    internal static Color ThemeBackground(ColorScheme scheme) => ToColor(ColorSchemes.Palette(scheme).Background);

    /// <summary>
    /// The scheme's background as a brush, for the padding around a terminal:
    /// with any other colour there the terminal has a frame (PLAN.md 6).
    /// </summary>
    internal static Brush ThemeBackgroundBrush(ColorScheme scheme)
    {
        var brush = new SolidColorBrush(ThemeBackground(scheme));
        brush.Freeze();
        return brush;
    }

    /// <summary>0xRRGGBB as a WPF colour.</summary>
    private static Color ToColor(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>
    /// DECSCUSR for the cursor the settings ask for; reduced motion (Windows
    /// animation effects off) asks for the steady one whatever the setting
    /// says. The control blinks whatever the theme says, so the sequence is
    /// sent too. A program may still change it.
    /// </summary>
    internal static string CursorStyleSequence => CursorStyles.CursorSequence(
        AppSettings.Current.CursorShape,
        AppSettings.Current.CursorBlink,
        SystemParameters.ClientAreaAnimation);

    /// <summary>
    /// The settings cursor as both the sequence to show now and the one a
    /// server's cursor reset brings back (PLAN.md 5).
    /// </summary>
    private void ShowSettingsCursor()
    {
        _bridge.SettingsCursor = CursorStyleSequence;
        _bridge.Show(CursorStyleSequence);
    }

    /// <summary>
    /// How long the native terminal's Loaded event may take.
    /// </summary>
    private static readonly TimeSpan TerminalLoadDeadline = TimeSpan.FromSeconds(15);

    /// <summary>0xRRGGBB as a Win32 COLORREF (0x00BBGGRR).</summary>
    private static uint Rgb(int rgb) => (uint)(((rgb >> 16) & 0xFF) | (rgb & 0xFF00) | ((rgb & 0xFF) << 16));

    internal static HwndHost? FindHwndHost(DependencyObject root)
    {
        if (root is HwndHost host)
        {
            return host;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindHwndHost(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The window may have got another size while the tab logged in: only now is there a shell to tell.</summary>
    private void SendSize(Session session)
    {
        if (session.Columns != _columns || session.Rows != _rows)
        {
            session.Resize(_columns, _rows);
        }
    }

    private void OnTerminalResized(uint columns, uint rows)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnTerminalResized(columns, rows));
            return;
        }

        // A dragged edge says it for every pixel, mostly with the same grid.
        (columns, rows) = (Math.Max(columns, 1), Math.Max(rows, 1));
        if (columns == _columns && rows == _rows)
        {
            return;
        }

        _columns = columns;
        _rows = rows;
        FollowFind(); // the text is wrapped anew
        _session?.Resize(_columns, _rows);
        _local?.Resize(_columns, _rows);
        if (IsConnected)
        {
            UpdateConnectedStatus();
        }
    }

    /// <summary>For a connection, which arrives when it does: not from the find bar, the drawer, a card, a menu, a question or a dialog (PLAN.md 3.7).</summary>
    private void FocusTerminalByItself()
    {
        if (!FindBar.IsKeyboardFocusWithin && Window.GetWindow(this) is not MainWindow { TabMayTakeKeyboard: false })
        {
            FocusTerminal();
        }
    }

    private void FocusTerminal([CallerMemberName] string caller = "")
    {
        if (KeyTracePath is not null)
        {
            bool card = Window.GetWindow(this) is MainWindow window && window.QuestionCardOpen;
            AppendKeyTrace(string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.Now:O} focus terminal caller={caller} active={IsActive} card={card} front={AppWindows.NumberOf(AppWindows.InFront())} own={AppWindows.NumberOf(Window.GetWindow(this) as MainWindow)}"));
        }

        if (_terminal is null || !IsActive)
        {
            return;
        }

        if (Window.GetWindow(this) is MainWindow own && (own.TabsCovered || AppWindows.AnotherInFront(own)))
        {
            // Another of the app's windows is in front (Windows' view: WPF's IsActive lags):
            // any focus here, WPF's too (it still thinks this window holds the keyboard),
            // activates this window and takes the front (gates 765, 770).
            return;
        }

        _terminal.Focus();
        if (_terminalHwnd != IntPtr.Zero)
        {
            _ = SetFocus(_terminalHwnd);
        }
    }

    // ------------------------------------------------------- copy and paste

    /// <summary>
    /// A single Shift+click needs two presses: the control's first click starts
    /// a selection, the second expands it to the word. The posted messages are
    /// let through the filter untouched and then the selection is read without
    /// clearing it.
    /// </summary>
    private void DoubleClickAt(IntPtr point)
    {
        if (_terminalHwnd == IntPtr.Zero)
        {
            return;
        }

        int keys = MkLButton | (_bridge.Modes.Mouse != MouseTracking.None ? MkShift : 0);
        PostPick(WmLButtonDown, (IntPtr)keys, point);
        PostPick(WmLButtonUp, (IntPtr)(keys & ~MkLButton), point);
        PostPick(WmLButtonDown, (IntPtr)keys, point);
        PostPick(WmLButtonUp, (IntPtr)(keys & ~MkLButton), point);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => CopySelection("double-click-pick"));
    }

    private void PostPick(int message, IntPtr wParam, IntPtr lParam)
    {
        PostedMouse.Posted(_terminalHwnd, message, wParam, lParam);
        if (PostMessage(_terminalHwnd, message, wParam, lParam))
        {
            _pickMessages.Enqueue((message, wParam, lParam)); // one that never comes would hold up those after it
        }
    }

    /// <summary>Reads the on-screen selection without clearing it.</summary>
    private void CopySelection(string why)
    {
        if (_terminal is not null)
        {
            _ = CopyText(TerminalNative.GetSelection(_terminal), why);
        }
    }

    /// <summary>
    /// A right press with the marked text still on screen copies it once more
    /// and clears it: the marker's disappearance confirms the text is on the
    /// clipboard (PLAN.md 6), so it stays when the copy failed. True when the
    /// press was spent on that and must not paste.
    /// </summary>
    private bool ConfirmSelectionCopy()
    {
        if (_terminal is null || !TerminalNative.IsSelectionActive(_terminal))
        {
            return false;
        }

        if (CopyText(TerminalNative.GetSelection(_terminal), "right-press-selection"))
        {
            _ = TerminalNative.TakeSelection(_terminal);
            EndMarking();
        }

        return true;
    }

    /// <summary>False when another program holds the clipboard; the status line has said so then.</summary>
    private bool CopyText(string? text, string why)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        TraceClipboardWrite(text.Length, why);
        if (!ClipboardWatch.TryCopy(text))
        {
            SayInPassing("another program holds the clipboard · nothing was copied");
            return false;
        }

        TraceGesture($"copy-done why={why}");
        EndPassingWord();
        return true;
    }

    private static void TraceClipboardWrite(int length, string why)
    {
        if (Environment.GetEnvironmentVariable("SSH_CLIPBOARD_TRACE") is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            File.AppendAllText(path, $"{DateTime.UtcNow:O} length={length} why={why}\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Pastes the clipboard as typed input, inside bracketed-paste markers when
    /// the program asked for them (the native control's own paste does not).
    /// Text with a line break, unless it is so long that it is only asked
    /// about, opens the paste box first, at
    /// <paramref name="point"/> (terminal client pixels) or the top left.
    /// </summary>
    private void Paste(IntPtr point = default)
    {
        bool asking = _login.IsAsking;
        if (!asking && !HasShell)
        {
            TracePaste("no-session", 0);
            return;
        }

        if (!ClipboardWatch.TryRead(out string text))
        {
            TracePaste("clipboard-locked", 0);
            SayInPassing("another program holds the clipboard · nothing was pasted");
            return;
        }

        EndPassingWord();
        if (text.Length == 0)
        {
            TracePaste("no-text", 0);
            return;
        }

        EndMarking();

        if (asking)
        {
            // A login question takes the clipboard as one line, filtered like
            // the server's paste: LF becomes CR, controls are dropped, and a
            // trailing newline submits the answer.
            string filteredLogin = PasteFilter.Filter(text);
            TracePaste("login", filteredLogin.Length);
            _ = _login.Feed(filteredLogin);
            return;
        }

        string filtered = PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste);
        TracePaste("text", filtered.Length);
        if (PasteFilter.NeedsConfirmation(filtered))
        {
            (double mib, int lines) = PasteFilter.SizeOf(filtered);
            double most = (_session?.Backlog ?? _local!.Backlog).Limit / (1024.0 * 1024.0);
            if (mib > most)
            {
                // It goes out as one piece, which the input's queue would refuse after the question.
                SayInPassing(string.Create(CultureInfo.InvariantCulture, $"too big to paste · {most:0} MiB at most"));
                return;
            }

            string question = string.Create(
                CultureInfo.InvariantCulture,
                $"paste {mib:0.0} MiB ({lines:N0} lines) into {TabTitle}?");
            if (Window.GetWindow(this) is MainWindow window)
            {
                // Answered later: the tab may have lost its shell or the program
                // its paste mode meanwhile (review F105).
                window.Ask(
                    question,
                    "Paste",
                    () =>
                    {
                        if (HasShell)
                        {
                            SendPasteNow(PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste), text);
                        }
                        else
                        {
                            SayInPassing(NotPasted);
                        }
                    },
                    near: this);
            }
            else
            {
                SendPasteNow(filtered, text);
            }

            return;
        }

        if (AppSettings.Current.EditMultiLinePaste && text.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            ShowPasteBox(text, point);
            return;
        }

        SendPaste(text);
    }

    private const string NotPasted = "not connected · nothing was pasted";

    /// <summary>
    /// Match Windows Terminal's paste filter: drop C0/C1 controls (which
    /// includes every escape character), fold LF to CR, then bracket the
    /// whole payload when the program asked for bracketed paste. With ESC
    /// gone, pasted text cannot forge an end-of-paste marker.
    /// </summary>
    private void SendPaste(string text)
    {
        SendPasteNow(PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste), text);
    }

    private async Task OpenLinkAsync(string link)
    {
        if (!await LinkOpener.OpenAsync(link).ConfigureAwait(true) && !IsClosed)
        {
            SayInPassing("cannot open the link", BadBrush);
        }
    }

    private void SendPasteNow(string filtered, string raw)
    {
        ScrollToBottomIfNeeded();
        _relayingPaste = true;
        try
        {
            _bridge.SendUserText(filtered);
        }
        finally
        {
            _relayingPaste = false;
        }

        UserTyped?.Invoke(raw, InputKind.Paste);
    }

    /// <summary>Pastes bypass the control's own snap, so jump before sending.</summary>
    private void ScrollToBottomIfNeeded()
    {
        if (!AppSettings.Current.ScrollToBottomOnInput || _terminal is null)
        {
            return;
        }

        if (TerminalNative.ScrolledBack(_terminal) > 0)
        {
            TerminalNative.ScrollToBottom(_terminal);
        }

        UpdateScrollHelp();
    }

    private void UpdateScrollHelp()
    {
        if (_terminal is null)
        {
            return;
        }

        int back = TerminalNative.ScrolledBack(_terminal);
        string text = back > 0 ? $"terminal · scrolled back {back}" : "terminal";
        ScrollSeam.Text = text;
        AutomationProperties.SetHelpText(ScrollSeam, text);
    }

    private void ShowPasteBox(string text, IntPtr point)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double x = (short)((long)point & 0xFFFF) / scale;
        double y = (short)(((long)point >> 16) & 0xFFFF) / scale;
        PasteBox.HorizontalOffset = Math.Max(0, Math.Min(x, TerminalHost.ActualWidth - 560));
        PasteBox.VerticalOffset = Math.Max(0, Math.Min(y + 12, TerminalHost.ActualHeight - 320));
        string normalized = text.ReplaceLineEndings("\n");
        int lines = normalized.TrimEnd('\n').Split('\n').Length;
        PasteBoxTitle.Text = $"paste {lines} line{(lines == 1 ? string.Empty : "s")} · Enter pastes · click the text to edit";
        PasteBoxText.IsUndoEnabled = false;
        PasteBoxText.Text = normalized.ReplaceLineEndings(Environment.NewLine);
        PasteBoxText.IsUndoEnabled = true; // from here on: Ctrl+Z takes back the user's edits only
        DetachPasteBoxWindow();
        _pasteBoxWindow = Window.GetWindow(this);
        if (_pasteBoxWindow is { } window)
        {
            window.Deactivated -= ClosePasteBox;
            window.Deactivated += ClosePasteBox;
        }

        PasteBox.IsOpen = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            // A popup is a window of its own: without the Win32 focus the
            // keyboard stays with the native terminal behind it. Taking that
            // focus deactivates the main window first, which is not a reason
            // to close the box; the popup's own deactivation is.
            if (PresentationSource.FromVisual(PasteBox.Child) is HwndSource source && source.Handle != IntPtr.Zero)
            {
                _pasteBoxSource?.RemoveHook(PasteBoxWindowMessage);
                source.AddHook(PasteBoxWindowMessage);
                _pasteBoxSource = source;
                _takingPasteBoxFocus = true;
                try
                {
                    _ = SetFocus(source.Handle);
                }
                finally
                {
                    _takingPasteBoxFocus = false;
                }
            }

            PasteBoxPaste.Focus();
            PasteBoxText.CaretIndex = PasteBoxText.Text.Length;
        });
    }

    private void PasteBoxPaste_Click(object sender, RoutedEventArgs e)
    {
        string text = PasteBoxText.Text;
        if (text.Length > 0 && !HasShell)
        {
            SayInPassing(NotPasted); // the box keeps the text and what was edited in it
            return;
        }

        PasteBox.IsOpen = false;
        if (text.Length > 0)
        {
            SendPaste(text);
        }
    }

    private void PasteBoxCancel_Click(object sender, RoutedEventArgs e) => PasteBox.IsOpen = false;

    private void ClosePasteBox(object? sender, EventArgs e)
    {
        if (_takingPasteBoxFocus || !PasteBox.IsOpen)
        {
            return;
        }

        PasteBox.IsOpen = false;
    }

    private const int WmActivate = 0x0006;
    private const int WaInactive = 0;

    /// <summary>
    /// The popup is the app's foreground window while the box is open: when it
    /// goes inactive (another app, another window), the box closes as any
    /// losing window does.
    /// </summary>
    private IntPtr PasteBoxWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmActivate && ((long)wParam & 0xFFFF) == WaInactive && PasteBox.IsOpen)
        {
            PasteBox.IsOpen = false;
        }

        return IntPtr.Zero;
    }

    private void PasteBoxText_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (AppSettings.Current.KeyMap.Matches(KeyCommand.PasteBoxPaste, e))
        {
            e.Handled = true;
            PasteBoxPaste_Click(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            PasteBox.IsOpen = false;
        }
    }

    private void PasteBox_Closed(object? sender, EventArgs e)
    {
        DetachPasteBoxWindow();
        if (_pasteBoxSource is { } source)
        {
            source.RemoveHook(PasteBoxWindowMessage);
            _pasteBoxSource = null;
        }

        PasteBoxText.IsUndoEnabled = false; // clipboard text does not linger in the box, nor in its Ctrl+Z
        PasteBoxText.Clear();
        if (IsConnected && IsActive)
        {
            FocusTerminalByItself(); // a question or another box may have closed it
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>The hovered cell and link are gone: no underline, no hand, no OSC 8 tip.</summary>
    private void ClearHover()
    {
        if (_hoverCell is not null && _terminal is not null)
        {
            TerminalNative.ClearHoveredCell(_terminal);
        }

        _hoverCell = null;
        _hoverLink = HoveredLink.None;
        _hoverOpenable = false;
        HideLinkTip();
    }

    private void HideLinkTip()
    {
        DetachLinkTipWindow();
        _linkTipTimer.Stop();
        LinkTip.IsOpen = false;
    }

    private void DetachLinkTipWindow()
    {
        if (_linkTipWindow is { } window)
        {
            window.Deactivated -= HideLinkTipOnDeactivated;
            _linkTipWindow = null;
        }
    }

    private void HideLinkTipOnDeactivated(object? sender, EventArgs e) => HideLinkTip();

    private void DetachPasteBoxWindow()
    {
        if (_pasteBoxWindow is { } window)
        {
            window.Deactivated -= ClosePasteBox;
            _pasteBoxWindow = null;
        }
    }

    private void ShowLinkTip()
    {
        _linkTipTimer.Stop();
        if (_hoverLink != HoveredLink.Osc8 || !_hoverOpenable ||
            _hoverCell is not { } cell || _terminal is null)
        {
            return;
        }

        string? address = TerminalNative.HyperlinkAt(_terminal, cell.Column, cell.Row);
        if (address is null || !LinkOpener.IsOpenable(address))
        {
            return;
        }

        // What the tip says, not what the cell held when the pointer came onto
        // it: a program may have written another link there since.
        _hoverTipAddress = address;
        string text = $"{LinkOpener.Shown(address)} · Ctrl+click to open";
        LinkTipText.Text = text;
        AutomationProperties.SetName(LinkTipText, text);
        LinkTipText.Measure(new Size(560, double.PositiveInfinity));
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double pointerX = (short)((long)_hoverPoint & 0xFFFF) / scale;
        double pointerY = (short)(((long)_hoverPoint >> 16) & 0xFFFF) / scale;
        double width = Math.Min(560, LinkTipText.DesiredSize.Width) + 16 + 2;
        double height = LinkTipText.DesiredSize.Height + 16 + 2;
        double left = Math.Clamp(pointerX, 0, Math.Max(0, TerminalHost.ActualWidth - width));

        // Never over the link's own row: the pointer moves along it, and the
        // tip is a window of its own that would take the mouse. 2 clear of it,
        // since the tip's size is rounded up to whole pixels.
        double below = pointerY + 20;
        double above = pointerY - 8;
        if (_cellPixels is { } size)
        {
            below = Math.Max(below, ((cell.Row + 1) * size.Height / scale) + 2);
            above = Math.Min(above, (cell.Row * size.Height / scale) - 2);
        }

        double top = below + height > TerminalHost.ActualHeight ? above - height : below;
        LinkTip.HorizontalOffset = left;
        LinkTip.VerticalOffset = Math.Max(0, top);
        LinkTip.IsOpen = true;
        DetachLinkTipWindow();
        _linkTipWindow = Window.GetWindow(this);
        if (_linkTipWindow is { } window)
        {
            window.Deactivated -= HideLinkTipOnDeactivated;
            window.Deactivated += HideLinkTipOnDeactivated;
        }
    }

    private static bool IsModifierKey(int virtualKey) =>
        virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);

    /// <summary>
    /// What must be seen in every message loop, and the terminal host's
    /// WM_SETCURSOR: a hand over a link, the control's own cursor everywhere else. The trace is how a posted-message test sees the
    /// choice; no real pointer is involved.
    /// </summary>
    private IntPtr TerminalMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // The mouse went to another window in the middle of a gesture (Alt+Tab, a menu): its release may never come.
        // Sent, not posted, so the filter below does not see it.
        if (msg == WmCaptureChanged && lParam != _terminalHwnd)
        {
            _selectionGesture = false;
            _ownButtons &= ~1; // the right one never has the mouse
            ReleaseProgramsButtons();
        }

        // The control puts what a program set (OSC 52) on the clipboard when this message reaches it, right after this
        // hook, and does not say whether it could.
        if (msg == WmFkshhCopy && !IsLocal)
        {
            uint before = ClipboardWatch.Changes;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
            {
                if (!IsClosed && ClipboardWatch.Changes != before && ClipboardWatch.IsFrom(hwnd))
                {
                    SayInPassing("clipboard set by the server");
                }
            });
        }

        // The control's own right press pastes the clipboard as it is. The filter below takes every one, but it hangs on
        // WPF's message loop, and an open Windows file dialog has a loop of its own.
        if (msg == WmRButtonDown)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != WmSetCursor || ((long)lParam & 0xFFFF) != HtClient)
        {
            return IntPtr.Zero;
        }

        if (_hoverLink != HoveredLink.None && _hoverOpenable)
        {
            _ = SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)IdcHand));
            TraceHover("cursor hand");
            handled = true;
            return new IntPtr(1);
        }

        TraceHover("cursor default");
        return IntPtr.Zero;
    }

    /// <summary>
    /// Sees every input message for the terminal window before the native
    /// control does (it runs in WPF's message loop). The control renders and
    /// selects but neither reports the mouse to programs nor brackets pastes,
    /// so those are done here:
    /// <list type="bullet">
    /// <item>a program that enabled mouse reporting gets the events (Shift
    /// bypasses it to select, as in xterm);</item>
    /// <item>Shift+right-click (or a plain one, by the settings) and the native
    /// paste shortcuts paste through <see cref="Paste"/> instead of the
    /// control's unfiltered paste; a right press while the marked text is on
    /// screen copies it once more and clears the marker instead, so the press
    /// confirms the copy rather than pasting (<see cref="ConfirmSelectionCopy"/>);</item>
    /// <item>Tab and Shift+Tab go to the server, never to WPF's focus
    /// navigation;</item>
    /// <item>so do the arrow keys, Home, End, Page Up and Page Down, handed
    /// straight to the control so its own encoding is kept; Shift with a Page
    /// key scrolls the history instead, but not on the alternate screen;</item>
    /// <item>double-click and Shift+click copy the word at the settings' word
    /// delimiters; a drag (Shift+drag in a program that takes the mouse) copies
    /// a fresh selection, never an extension of an earlier one.</item>
    /// </list>
    /// </summary>
    private void FilterTerminalMessage(ref MSG msg, ref bool handled)
    {
        bool keyMessage = msg.message is WmKeyDown or WmKeyUp or WmChar or WmSysKeyDown or WmSysKeyUp or WmSysChar;
        int before = keyMessage && KeyTracePath is not null ? ScrolledBack() : 0;
        if (handled || msg.hwnd != _terminalHwnd)
        {
            if (keyMessage)
            {
                TraceTerminalKey("filter", msg, handled ? "handled-elsewhere" : "other-window", before, before);
            }

            return;
        }

        // WPF's focus is in a popup of the app (the drawer, a card, a menu)
        // while Windows' keyboard is still with the terminal: Shift+Tab opened
        // the drawer from here, and WPF moves only its own focus. The keys are
        // that popup's, so they go to the popup's own window, where WPF gives
        // them to what is focused in it (sent to the main window, WPF hands
        // them to the terminal's element; run 382). Escape closes the drawer,
        // its filter takes the text, and the shell gets neither.
        if (keyMessage && Keyboard.FocusedElement is DependencyObject focused &&
            PresentationSource.FromVisual(this) is HwndSource own &&
            PresentationSource.FromDependencyObject(focused) is HwndSource other && !ReferenceEquals(other, own))
        {
            handled = true;
            _ = PostMessage(other.Handle, msg.message, msg.wParam, msg.lParam);
            TraceTerminalKey("filter", msg, "to-popup", before, before);
            return;
        }

        // The pointer left the terminal: the underline and the OSC 8 tip go
        // with it. A leave message is outside the mouse range below.
        if (msg.message == WmMouseLeave)
        {
            ClearHover();
            return;
        }

        if (msg.message == WmPaste)
        {
            handled = true;
            Paste();
            return;
        }

        if (msg.message is WmKeyDown or WmSysKeyDown)
        {
            // The Enter or Escape that ended the marking, still held, is not for the shell either.
            if ((int)(long)msg.wParam != _markingEndedBy || ((long)msg.lParam & KeyRepeated) == 0)
            {
                _markingEndedBy = 0;
            }

            if (_markingEndedBy != 0 || (_marking && MarkingKey(msg)))
            {
                handled = true;
                TraceTerminalKey("filter", msg, "handled-marking", before, ScrolledBack());
                return;
            }

            // A key other than a modifier takes the hover away: the user is
            // typing, not pointing. Ctrl must keep it for a Ctrl+click.
            if (!IsModifierKey((int)(long)msg.wParam))
            {
                ClearHover();
            }

            KeyMap map = AppSettings.Current.KeyMap;
            int virtualKey = (int)(long)msg.wParam;
            bool scrollUp = map.Matches(KeyCommand.ScrollPageUp, virtualKey, Keyboard.Modifiers);
            bool scrolls = scrollUp || map.Matches(KeyCommand.ScrollPageDown, virtualKey, Keyboard.Modifiers);

            // The native control also handles Shift+Insert and Ctrl+Shift+V;
            // send paste's keys (the Keyboard page's) through the filtered app
            // paste instead.
            if (IsConnected && (map.Matches(KeyCommand.Paste, virtualKey, Keyboard.Modifiers) ||
                map.Matches(KeyCommand.PasteAlso, virtualKey, Keyboard.Modifiers)))
            {
                handled = true;
                Paste();
                TraceTerminalKey("filter", msg, "handled-paste", before, ScrolledBack());
            }

            // The history a page up or down. On the alternate screen the key is
            // the program's, as any other below.
            else if (scrolls && CanScrollHistory)
            {
                handled = true;
                ScrollPage(scrollUp);
                TraceTerminalKey("filter", msg, "handled-scroll", before, ScrolledBack());
            }

            // The window's keys (the Keyboard page's, PLAN.md 5) are the app's:
            // left unhandled, WPF gives them to the window, never the shell.
            // Before Tab and the arrows, which a changed key may use.
            else if (!scrolls && map.IsEverywhere(virtualKey, Keyboard.Modifiers))
            {
                TraceTerminalKey("filter", msg, "pass-app-key", before, ScrolledBack());
            }

            // Tab is the shell's (completion). Left to WPF, it is focus
            // navigation and moves the focus to the next control in the window,
            // so send it here as a terminal does: HT, and CSI Z with Shift.
            // Ctrl+Tab stays with the window (switch tabs). Ctrl+I is the same
            // character, and the control drops it, taking it for a Tab it has sent.
            else if (IsConnected && msg.message == WmKeyDown &&
                ((virtualKey == VkTab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None) ||
                    (virtualKey == VkI && Keyboard.Modifiers == ModifierKeys.Control)))
            {
                handled = true;
                ScrollToBottomIfNeeded(); // the control's own jump never sees this key
                _bridge.SendUserText(Keyboard.Modifiers == ModifierKeys.Shift ? "\u001b[Z" : "\t");
                TraceTerminalKey("filter", msg, "handled-tab", before, ScrolledBack());
            }

            // The arrows and the navigation cluster are the shell's too. Left
            // to WPF, they are directional focus navigation (Up went to the
            // header's Settings) and never reach the control. Dispatched here,
            // the control encodes them itself (ESC O A in application cursor
            // mode, the modifiers). Not only while connected: the terminal has
            // the focus only while it is shown, and an arrow never moves it.
            else if (msg.message == WmKeyDown && (int)(long)msg.wParam is >= VkPrior and <= VkDown)
            {
                handled = true;
                _ = TranslateMessage(ref msg);
                _ = DispatchMessage(ref msg);
                TraceTerminalKey("filter", msg, "handled-arrow", before, ScrolledBack());
            }

            else
            {
                TraceTerminalKey("filter", msg, "pass", before, ScrolledBack());
            }

            return;
        }

        if (msg.message == WmKeyUp && _markingEndedBy != 0 && (int)(long)msg.wParam == _markingEndedBy)
        {
            _markingEndedBy = 0;
            handled = true;
            return;
        }

        if (_marking && msg.message is WmChar or WmSysChar)
        {
            handled = true; // a character that came without its key
            return;
        }

        // The control keeps an Escape that takes away marked text for itself, and a copy leaves its text marked:
        // with the mark gone first, the program gets the Escape as any other key.
        if (msg.message == WmChar && (long)msg.wParam == '\u001b' && _terminal is not null && TerminalNative.IsSelectionActive(_terminal))
        {
            _ = TerminalNative.TakeSelection(_terminal);
        }

        if (keyMessage)
        {
            TraceTerminalKey("filter", msg, "pass", before, ScrolledBack());
        }

        if (msg.message == WmMouseHWheel)
        {
            DispatchWheel(ref msg, ref handled);
            return;
        }

        if (msg.message < WmMouseMove || msg.message > WmMouseWheel)
        {
            return;
        }

        // Hovering is passive: it never handles the move, so a selection drag
        // or a program that tracks the mouse still gets it.
        if (msg.message == WmMouseMove && _terminal is not null)
        {
            (int column, int row) = CellAt(msg, out bool inGrid);
            _hoverPoint = msg.lParam;
            if (!inGrid)
            {
                ClearHover();
            }
            else if (_hoverCell != (column, row))
            {
                bool sameRow = _hoverCell?.Row == row;
                _hoverCell = (column, row);
                _hoverLink = TerminalNative.SetHoveredCell(_terminal, column, row);
                string? address = _hoverLink == HoveredLink.None ? null : TerminalNative.HyperlinkAt(_terminal, column, row);
                _hoverOpenable = LinkOpener.IsOpenable(address);

                // The tip is the link's, not the cell's: open or on its way, it
                // stays while the pointer is on the same link in the same row.
                // On the link's next row it would lie over what is pointed at.
                // With a button held the pointer selects: no tip then.
                string? tip = _hoverLink == HoveredLink.Osc8 && _hoverOpenable ? address : null;
                if (tip is null || !sameRow || tip != _hoverTipAddress || !(LinkTip.IsOpen || _linkTipTimer.IsEnabled))
                {
                    HideLinkTip();
                    if (tip is not null && ((long)msg.wParam & MkAnyButton) == 0)
                    {
                        _linkTipTimer.Start();
                    }
                }

                _hoverTipAddress = tip;
                if (_hoverLink != HoveredLink.None && PointerOverTerminal())
                {
                    var track = new TrackMouseEventStruct
                    {
                        Size = Marshal.SizeOf<TrackMouseEventStruct>(),
                        Flags = TmeLeave,
                        Track = _terminalHwnd,
                    };
                    _ = TrackMouseEvent(ref track);
                }
            }
        }

        bool picked = _pickMessages.TryPeek(out var pick) &&
            msg.message == pick.Message && msg.wParam == pick.WParam && msg.lParam == pick.LParam;
        if (!picked)
        {
            PostedMouse.Clear(); // a real press must never match our own posted pick
        }

        TracePress(msg, picked);
        if (picked)
        {
            _ = _pickMessages.Dequeue();
            return; // a generated click pair, let through
        }

        // A press in a shown tab of another group gives that group the keyboard
        // before FocusTerminal below, which needs the tab active.
        if ((msg.message is WmLButtonDown or WmLButtonDblClk or WmMButtonDown or WmMButtonDblClk or WmRButtonDown or WmRButtonDblClk) &&
            IsShown && !IsActive)
        {
            KeyboardWanted?.Invoke();
        }

        // The paste box stays open until Paste, Cancel, Escape, a click in the
        // terminal, another tab, or the window losing focus.
        if (PasteBox.IsOpen && msg.message is WmLButtonDown or WmRButtonDown or WmMButtonDown)
        {
            PasteBox.IsOpen = false;
        }

        if (msg.message is WmLButtonDown or WmRButtonDown or WmMButtonDown)
        {
            HideLinkTip();
        }

        if (_findOpen && msg.message is WmLButtonDown or WmRButtonDown or WmMButtonDown)
        {
            CloseFind();
        }

        // A press begins something else; a right one takes the marked text along (ConfirmSelectionCopy), also from
        // a program that has the mouse.
        bool confirms = _marking && msg.message is WmRButtonDown or WmRButtonDblClk;
        if (msg.message is WmLButtonDown or WmLButtonDblClk or WmMButtonDown or WmMButtonDblClk)
        {
            EndMarking();
        }

        // A new press ends what an earlier one left open: its release went elsewhere.
        if (msg.message is WmLButtonDown or WmLButtonDblClk)
        {
            _selectionGesture = false;
            _linkPressSwallowed = false;
        }

        if (_linkPressSwallowed && msg.message == WmLButtonUp)
        {
            _linkPressSwallowed = false;
            handled = true;
            return;
        }

        int keys = (int)((long)msg.wParam & 0xFFFF);
        bool shift = (keys & MkShift) != 0;
        MouseTracking tracking = _bridge.Modes.Mouse;

        // Ctrl+click on a link opens it even while a program tracks the mouse:
        // it is the one click such a program never sees. Anywhere else the
        // click is the program's, as before.
        if (msg.message == WmLButtonDown && (keys & MkControl) != 0 && !shift && _terminal is not null)
        {
            (int column, int row) = CellAt(msg, out bool inGrid);
            string? link = inGrid ? TerminalNative.HyperlinkAt(_terminal, column, row) : null;
            if (LinkOpener.IsOpenable(link))
            {
                handled = true;
                _linkPressSwallowed = true;
                _ = OpenLinkAsync(link!);
                return;
            }
        }

        // Whoever got a button's press gets its release, whatever Shift and the
        // program's modes are by then; a move is theirs whose button is down.
        int button = msg.message is >= WmLButtonDown and <= WmMButtonDblClk ? 1 << ButtonOf(msg.message) : 0;
        bool release = msg.message is WmLButtonUp or WmMButtonUp or WmRButtonUp;
        bool pressedHere = release && (_ownButtons & button) != 0;
        // Shift makes the wheel fast (PLAN.md 6). Not in a selection, whose Shift it is, and not where a
        // program takes the mouse beside the history: there Shift is what scrolls the history.
        int turns = msg.message == WmMouseWheel && shift && (keys & MkControl) == 0 &&
            !_selectionGesture && (_ownButtons & 1) == 0 &&
            (tracking == MouseTracking.None || _bridge.Modes.AlternateScreen)
            ? FastWheelTurns
            : 1;
        bool programs = (!shift || turns > 1) && !_selectionGesture && !confirms;
        if (release)
        {
            _ownButtons &= ~button;
            programs = (_buttonsDown & button) != 0;
            if (programs && (tracking == MouseTracking.None || !HasShell))
            {
                // The program takes the mouse no more (review F106): nobody's.
                _buttonsDown &= ~button;
                if (_buttonsDown == 0)
                {
                    _ = ReleaseCapture();
                }

                handled = true;
                return;
            }
        }
        else if (msg.message == WmMouseMove)
        {
            if (_buttonsDown != 0 && (keys & MkAnyButton) == 0)
            {
                // The move says that no button is down: the release never came here.
                ReleaseProgramsButtons();
                _ = ReleaseCapture();
            }

            programs = !_selectionGesture && (_ownButtons & 1) == 0 && (!shift || _buttonsDown != 0);
        }

        if (tracking != MouseTracking.None && HasShell && programs)
        {
            if (button != 0 && !release)
            {
                _ownButtons &= ~button;
                _singleShiftClick?.Stop(); // its pick would take the mouse in the middle of this press
            }

            handled = true;
            int reports = msg.message == WmMouseWheel ? Math.Abs(WheelNotches(msg)) * turns : 1;
            for (int sent = 0; sent < reports; sent++)
            {
                ReportMouse(msg, keys, tracking);
            }

            return;
        }

        if (button != 0 && !release)
        {
            _ownButtons |= button;
            _buttonsDown &= ~button; // an earlier press whose release went elsewhere
        }

        bool doubleClick = msg.message == WmLButtonDblClk;
        if (doubleClick)
        {
            // The control counts its own clicks on WM_LBUTTONDOWN, not on the
            // WM_LBUTTONDBLCLK the system would send.
            msg.message = WmLButtonDown;
        }

        switch (msg.message)
        {
            // After mouse reporting, as Windows Terminal: a program that asked gets Ctrl+wheel.
            case WmMouseWheel when (keys & MkControl) != 0:
                handled = true;
                if (WheelNotches(msg) is int points and not 0)
                {
                    Zoom(points);
                }

                return;

            case WmMouseWheel:
                if (_selectionGesture)
                {
                    GestureShift(ref msg, tracking);
                }

                DispatchWheel(ref msg, ref handled, turns);
                return;

            case WmRButtonDown or WmRButtonDblClk:
                handled = true;
                FocusTerminal();
                // A right press on the marked text confirms its copy by
                // clearing the marker; it does not paste as well. Its release
                // is spent with it, and the next right press pastes.
                _rightPressTookSelection = ConfirmSelectionCopy();
                _rightPressShift = shift;
                return;

            case WmRButtonUp:
                // Shift+right-click pastes; a plain one only if the settings
                // say so (PLAN.md 6), and never the press that just cleared a
                // selection.
                handled = true;
                bool paste = pressedHere && !_rightPressTookSelection &&
                    (shift || _rightPressShift || AppSettings.Current.RightClickPastes);
                _rightPressTookSelection = false;
                if (paste)
                {
                    Paste(msg.lParam);
                }

                return;

            case WmMButtonDown or WmMButtonDblClk or WmMButtonUp:
                // Nothing here is done with it, and the control would end a drag at its release.
                handled = true;
                return;

            case WmLButtonDown:
                FocusTerminal();
                _singleShiftClick?.Stop(); // a second click: not a single Shift+click after all
                _gestureClicks = CountClicks(msg, doubleClick);
                _gestureStart = msg.lParam;
                _gestureDragged = false;
                if (_gestureClicks >= 2)
                {
                    // The control selects the word and its drag snaps word by
                    // word; let both presses through. It counts presses on one
                    // pixel only, so each gets the first one's place.
                    msg.lParam = _firstDownPoint;
                    _selectionGesture = true;
                    GestureShift(ref msg, tracking);
                    return;
                }

                if (shift)
                {
                    _selectionGesture = true;
                    GestureShift(ref msg, tracking);
                }

                return;

            case WmMouseMove:
                if (_selectionGesture || (_ownButtons & 1) != 0)
                {
                    GestureShift(ref msg, tracking);

                    // A click marks nothing: the control would mark the letter from a quarter of its width on.
                    _gestureDragged |= Distance(msg.lParam, _gestureStart) > AppSettings.Current.ClickDriftPixels;
                    handled = _gestureClicks == 1 && !_gestureDragged;
                }

                return;

            case WmLButtonUp:
                if (!pressedHere)
                {
                    // Pressed somewhere else: no mark of an earlier gesture is
                    // copied, and the control does not report it either.
                    handled = tracking != MouseTracking.None;
                    return;
                }

                bool shiftGesture = _selectionGesture;
                GestureShift(ref msg, tracking);
                _selectionGesture = false;

                IntPtr point = msg.lParam;
                int drift = AppSettings.Current.ClickDriftPixels;
                bool copy = _gestureClicks >= 2 || Distance(point, _gestureStart) > drift;
                if (copy)
                {
                    string why = $"mouse-up copy=True clicks={_gestureClicks} drift={drift} distance={Distance(point, _gestureStart)}";
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => CopySelection(why));
                }
                else if (_gestureDragged && _terminal is not null)
                {
                    _ = TerminalNative.TakeSelection(_terminal); // dragged out and back: a click after all
                }

                TraceGesture(
                    $"mouse-up copy={copy} clicks={_gestureClicks} drift={drift} " +
                    $"distance={Distance(point, _gestureStart)} shift={shiftGesture}");

                if (shiftGesture && _gestureClicks == 1 && Distance(point, _gestureStart) <= drift)
                {
                    // A single Shift+click picks the word, once it is clear no
                    // second click (a Shift+double-click) follows. A double-click
                    // has already picked its word; a second pick would mark the
                    // text again later and copy over the clipboard.
                    _singleShiftClick?.Stop();
                    _singleShiftClick = new DispatcherTimer(
                        // past the control's own double-click window, so our pick starts fresh
                        TimeSpan.FromMilliseconds(GetDoubleClickTime() + 100),
                        DispatcherPriority.Input,
                        (timer, _) =>
                        {
                            ((DispatcherTimer)timer!).Stop();
                            DoubleClickAt(point);
                        },
                        Dispatcher);
                }

                _lastGestureWasClick = Distance(point, _gestureStart) <= drift;
                return;
        }
    }

    /// <summary>
    /// A selection's message for the control. With mouse reporting on, Shift is
    /// what makes the control select at all, so the whole gesture has it, also
    /// when the key was let go first. Without, it is a plain one: a fresh
    /// selection at the pointer.
    /// </summary>
    private static void GestureShift(ref MSG msg, MouseTracking tracking) =>
        msg.wParam = tracking == MouseTracking.None ? msg.wParam & ~MkShift : msg.wParam | MkShift;

    /// <summary>How far a wheel message turns, in 120ths of a notch: up (or right) above 0, down (or left) below.</summary>
    private static int WheelTurn(MSG msg) => (short)(((long)msg.wParam >> 16) & 0xFFFF);

    /// <summary>
    /// The whole notches the wheel has turned with this message, down below 0. A
    /// touchpad and a fine wheel send a notch in many small steps: what is not a
    /// whole one yet waits for the next, and a turn the other way starts over.
    /// </summary>
    private int WheelNotches(MSG msg)
    {
        int turn = WheelTurn(msg);
        ref int turned = ref (msg.message == WmMouseHWheel ? ref _wheelTurnedSideways : ref _wheelTurned);
        if (Math.Sign(turn) == -Math.Sign(turned))
        {
            turned = 0;
        }

        (int notches, turned) = Math.DivRem(turned + turn, WheelNotch);
        return notches;
    }

    /// <summary>
    /// Hands the control a turn of the wheel. In a program that has the whole
    /// screen it makes arrow keys of it (PLAN.md 6), which nobody typed: they
    /// are this tab's only. The control makes one key (or sideways report) of a
    /// message, however far it turns, so it gets a message for each notch.
    /// </summary>
    private void DispatchWheel(ref MSG msg, ref bool handled, int turns = 1)
    {
        handled = true;
        MSG wheel = msg;

        // The control drops what is over a notch at each key or report it makes, so for those it gets whole ones only.
        // For the history it collects the small steps itself.
        int whole = msg.message == WmMouseHWheel || _bridge.Modes is { AlternateScreen: true, Mouse: MouseTracking.None }
            ? WheelNotches(msg) * WheelNotch
            : WheelTurn(msg);
        void Turn()
        {
            for (int left = whole; left != 0;)
            {
                int step = Math.Clamp(left, -WheelNotch, WheelNotch);
                left -= step;
                wheel.wParam = (step << 16) | (int)((long)wheel.wParam & 0xFFFF);
                _ = DispatchMessage(ref wheel);
            }
        }

        if (turns == 1)
        {
            TerminalBridge.NotTyped(Turn);
            return;
        }

        // The control makes no arrow key while Shift is held: it looks at this
        // thread's keys, so they say no for a moment.
        wheel.wParam &= ~MkShift;
        byte[] held = new byte[256];
        if (!GetKeyboardState(held))
        {
            TerminalBridge.NotTyped(Turn); // what was not read cannot be put back
            return;
        }

        byte[] plain = [.. held];
        plain[VkShift] = 0;
        _ = SetKeyboardState(plain);
        try
        {
            TerminalBridge.NotTyped(() =>
            {
                for (int turn = 0; turn < turns; turn++)
                {
                    Turn();
                }
            });
        }
        finally
        {
            _ = SetKeyboardState(held);
        }
    }

    private int CountClicks(MSG msg, bool doubleClick)
    {
        // A double-click needs a previous click, not just a second press within
        // the interval: a drag may end where it began and must not turn the
        // next press into a double-click (it would copy at the new drift).
        int clicks = doubleClick ||
            (_lastGestureWasClick &&
             unchecked(msg.time - _lastDownTime) <= GetDoubleClickTime() &&
             Distance(msg.lParam, _lastDownPoint) <= AppSettings.Current.ClickDriftPixels)
            ? _gestureClicks + 1
            : 1;
        _lastDownTime = msg.time;
        _lastDownPoint = msg.lParam;
        if (clicks == 1)
        {
            _firstDownPoint = msg.lParam;
        }

        return clicks;
    }

    private void ReportMouse(MSG msg, int keys, MouseTracking tracking)
    {
        bool control = (keys & MkControl) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        (int column, int row) = CellAt(msg, out _);
        bool sgr = _bridge.Modes.SgrMouse;
        string? report = null;

        switch (msg.message)
        {
            case WmLButtonDown or WmLButtonDblClk or WmMButtonDown or WmMButtonDblClk or WmRButtonDown or WmRButtonDblClk:
                int pressed = ButtonOf(msg.message);
                _buttonsDown |= 1 << pressed;
                _ = SetCapture(_terminalHwnd);
                FocusTerminal();
                report = MouseReport.Encode(pressed, false, false, column, row, alt && tracking != MouseTracking.X10, control && tracking != MouseTracking.X10, sgr);
                break;

            case WmLButtonUp or WmMButtonUp or WmRButtonUp:
                int released = ButtonOf(msg.message);
                _buttonsDown &= ~(1 << released);
                if (_buttonsDown == 0)
                {
                    _ = ReleaseCapture();
                }

                if (tracking != MouseTracking.X10)
                {
                    report = MouseReport.Encode(released, true, false, column, row, alt, control, sgr);
                }

                break;

            case WmMouseMove:
                bool held = _buttonsDown != 0;
                if ((tracking == MouseTracking.AnyEvent || (tracking == MouseTracking.ButtonEvent && held)) &&
                    (column, row) != _lastMotionCell)
                {
                    int button = (_buttonsDown & 1) != 0 ? MouseReport.Left : (_buttonsDown & 2) != 0 ? MouseReport.Middle : held ? MouseReport.Right : -1;
                    report = MouseReport.Encode(button, false, true, column, row, alt, control, sgr);
                }

                break;

            case WmMouseWheel:
                if (tracking != MouseTracking.X10)
                {
                    int wheel = WheelTurn(msg) > 0 ? MouseReport.WheelUp : MouseReport.WheelDown;
                    report = MouseReport.Encode(wheel, false, false, column, row, alt, control, sgr);
                }

                break;
        }

        _lastMotionCell = (column, row);
        SendMouseReport(report, column, row, sgr);
    }

    private void SendMouseReport(string? report, int column, int row, bool sgr)
    {
        // ConPTY reads UTF-8: a legacy report past its column/row limit
        // would become two bytes and type stray keys, so it is not sent.
        if (report is not null && !(IsLocal && !sgr && (column > 94 || row > 94)))
        {
            _bridge.SendMouse(report);
        }
    }

    /// <summary>
    /// Another window took the mouse with a button down that the program saw
    /// pressed: its release may never come here, so the program hears it now.
    /// </summary>
    private void ReleaseProgramsButtons()
    {
        int buttons = _buttonsDown;
        _buttonsDown = 0;
        if (buttons == 0 || !HasShell || _bridge.Modes.Mouse is MouseTracking.None or MouseTracking.X10)
        {
            return;
        }

        (int column, int row) = _lastMotionCell;
        bool sgr = _bridge.Modes.SgrMouse;
        for (int button = MouseReport.Left; button <= MouseReport.Right; button++)
        {
            if ((buttons & (1 << button)) != 0)
            {
                SendMouseReport(MouseReport.Encode(button, true, false, column, row, false, false, sgr), column, row, sgr);
            }
        }
    }

    private static int ButtonOf(int message) => message switch
    {
        WmLButtonDown or WmLButtonUp or WmLButtonDblClk => MouseReport.Left,
        WmMButtonDown or WmMButtonUp or WmMButtonDblClk => MouseReport.Middle,
        _ => MouseReport.Right,
    };

    /// <summary>
    /// The zero-based cell under the pointer, clamped to the grid;
    /// <paramref name="inGrid"/> is false when the pointer is beside the grid.
    /// </summary>
    private (int Column, int Row) CellAt(MSG msg, out bool inGrid)
    {
        var point = new NativePoint { X = (short)((long)msg.lParam & 0xFFFF), Y = (short)(((long)msg.lParam >> 16) & 0xFFFF) };
        if (msg.message == WmMouseWheel)
        {
            // Wheel messages carry screen coordinates.
            _ = ScreenToClient(_terminalHwnd, ref point);
        }

        _ = GetClientRect(_terminalHwnd, out NativeRect client);
        int width = Math.Max(client.Right - client.Left, 1);
        int height = Math.Max(client.Bottom - client.Top, 1);
        int columns = (int)Math.Max(_columns, 1);
        int rows = (int)Math.Max(_rows, 1);

        // The renderer's own cell (PLAN.md, Links): the strip under the
        // last row holds no whole cell and is not spread over the rows.
        (int column, int row) = CellPixels(width, height) is { } cell
            ? (point.X / cell.Width, point.Y / cell.Height)
            : (point.X * columns / width, point.Y * rows / height);
        inGrid = point.X >= 0 && point.Y >= 0 && column < columns && row < rows;
        return (Math.Clamp(column, 0, columns - 1), Math.Clamp(row, 0, rows - 1));
    }

    /// <summary>
    /// The renderer's cell in pixels, asked again only when the terminal's
    /// pixel size or its rows and columns change (a font, zoom or DPI change
    /// changes those); null when the control cannot say.
    /// </summary>
    private (int Width, int Height)? CellPixels(int width, int height)
    {
        var key = (width, height, _columns, _rows);
        if (_cellPixelsKey != key && _terminal is not null)
        {
            _cellPixelsKey = key;
            try
            {
                _cellPixels = TerminalNative.CellSize(_terminal) is { Width: > 0, Height: > 0 } size ? size : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
            {
                _cellPixels = null;
            }
        }

        return _cellPixels;
    }

    private (int Width, int Height)? _cellPixels;
    private (int, int, uint, uint) _cellPixelsKey;

    /// <summary>
    /// Whether the real pointer is over the terminal. A move posted by a test
    /// (or any message without the real pointer) must not ask for a leave: the
    /// real pointer is elsewhere, so Windows would answer the request at once.
    /// </summary>
    private bool PointerOverTerminal()
    {
        if (!GetCursorPos(out NativePoint point))
        {
            return false;
        }

        _ = ScreenToClient(_terminalHwnd, ref point);
        _ = GetClientRect(_terminalHwnd, out NativeRect client);
        return point.X >= client.Left && point.X < client.Right &&
               point.Y >= client.Top && point.Y < client.Bottom;
    }

    /// <summary>How far apart two mouse messages' points are, in pixels.</summary>
    internal static int Distance(IntPtr a, IntPtr b)
    {
        int ax = (short)((long)a & 0xFFFF), ay = (short)(((long)a >> 16) & 0xFFFF);
        int bx = (short)((long)b & 0xFFFF), by = (short)(((long)b >> 16) & 0xFFFF);
        return Math.Abs(ax - bx) + Math.Abs(ay - by);
    }

    private const int WmKeyDown = 0x100;
    private const int WmKeyUp = 0x101;
    private const int WmChar = 0x102;
    private const int WmSysKeyDown = 0x104;
    private const int WmSysKeyUp = 0x105;
    private const int WmSysChar = 0x106;
    private const long KeyRepeated = 1L << 30; // in a key message's lParam: it was down already
    private const int WmPaste = 0x302;
    private const int WmMouseMove = 0x200;
    private const int WmLButtonDown = 0x201;
    private const int WmLButtonUp = 0x202;
    private const int WmLButtonDblClk = 0x203;
    private const int WmRButtonDown = 0x204;
    private const int WmRButtonUp = 0x205;
    private const int WmRButtonDblClk = 0x206;
    private const int WmMButtonDown = 0x207;
    private const int WmMButtonUp = 0x208;
    private const int WmMButtonDblClk = 0x209;
    private const int WmMouseWheel = 0x20A;
    private const int WmMouseHWheel = 0x20E;
    private const int WheelNotch = 120;
    private const int FastWheelTurns = 5;
    private const int WmCaptureChanged = 0x215;
    private const int WmFkshhCopy = 0x401; // the terminal patch's WM_FKSHH_COPY
    private const int WmSetCursor = 0x20;
    private const int WmMouseLeave = 0x2A3;
    private const int HtClient = 1;
    private const int IdcHand = 32649;
    private const uint TmeLeave = 0x00000002;
    private const int MkLButton = 0x1;
    private const int MkShift = 0x4;
    private const int MkControl = 0x8;
    private const int MkAnyButton = 0x1 | 0x2 | 0x10;
    private const int VkTab = 0x09;
    private const int VkI = 0x49;
    private const int VkReturn = 0x0D;
    private const int VkEscape = 0x1B;
    private const int VkShift = 0x10;
    private const int VkPrior = 0x21;
    private const int VkDown = 0x28;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventStruct
    {
        public int Size;
        public uint Flags;
        public IntPtr Track;
        public uint HoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TrackMouseEventStruct track);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] keys);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] keys);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern int GetDoubleClickTime();

    private static readonly string? PressTracePath =
        Environment.GetEnvironmentVariable("SSH_PRESS_TRACE") is { Length: > 0 } path ? path : null;

    /// <summary>
    /// One line for every mouse message the terminal filter sees when
    /// <c>SSH_PRESS_TRACE</c> is set: the window class and parent chain that
    /// produced it, message times, extra info, and whether our own PostPick
    /// claimed it. It names the producer of a late press (2026-11-28).
    /// </summary>
    private static void TracePress(MSG msg, bool picked)
    {
        if (PressTracePath is null)
        {
            return;
        }

        var chain = new System.Text.StringBuilder();
        for (IntPtr hwnd = msg.hwnd; hwnd != IntPtr.Zero; hwnd = GetParent(hwnd))
        {
            if (chain.Length > 0)
            {
                chain.Append(" <- ");
            }

            chain.Append(CultureInfo.InvariantCulture, $"0x{hwnd:X} '{ClassName(hwnd)}'");
        }

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} win={GetTickCount()} time={msg.time} msg=0x{msg.message:X4} w={(long)msg.wParam} l={(long)msg.lParam} extra=0x{(long)GetMessageExtraInfo():X} picked={picked} pid={Environment.ProcessId} chain={chain}");
        try
        {
            File.AppendAllText(PressTracePath, line + "\n");
        }
        catch (IOException)
        {
            // A trace that cannot be written must not break the terminal.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static readonly string? HoverTracePath =
        Environment.GetEnvironmentVariable("SSH_HOVER_TRACE") is { Length: > 0 } path ? path : null;

    /// <summary>One line for each WM_SETCURSOR decision, so a posted-message test can read it.</summary>
    private static void TraceHover(string line)
    {
        if (HoverTracePath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(HoverTracePath, line + "\n");
        }
        catch (IOException)
        {
            // A trace that cannot be written must not break the terminal.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static readonly string? KeyTracePath =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } keyTrace ? keyTrace : null;

    /// <summary>
    /// One line for each key or char message the terminal filter sees, with the
    /// app's decision and the control's scroll position before and after it.
    /// Text is never logged; a char is a code point only when it is a control
    /// character.
    /// </summary>
    private static void TraceTerminalKey(string source, MSG msg, string decision, int before, int after)
    {
        if (KeyTracePath is null || LoginPrompt.HiddenOpen > 0)
        {
            return;
        }

        string kind = msg.message switch
        {
            WmKeyDown => "keydown",
            WmKeyUp => "keyup",
            WmChar => "char",
            WmSysKeyDown => "syskeydown",
            WmSysKeyUp => "syskeyup",
            WmSysChar => "syschar",
            _ => $"msg=0x{msg.message:X4}",
        };
        string what = kind is "char" or "syschar"
            ? ((int)(long)msg.wParam) switch
            {
                int c when c < 0x20 => $"char=0x{c:X2}",
                _ => "char=printable",
            }
            : $"key=0x{(long)msg.wParam:X2}";
        AppendKeyTrace(string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} {source} {kind} {what} decision={decision} scrolled={before}->{after} hwnd=0x{msg.hwnd:X}"));
    }

    private static void TraceWpfKey(KeyEventArgs e, string decision, int before, int after)
    {
        if (KeyTracePath is null || LoginPrompt.HiddenOpen > 0)
        {
            return;
        }

        AppendKeyTrace(string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} wpf key={e.Key} decision={decision} scrolled={before}->{after}"));
    }

    private void TracePaste(string decision, int length)
    {
        // A paste into a hidden question is a password: not even its length (review F060).
        if (KeyTracePath is null || LoginPrompt.HiddenOpen > 0)
        {
            return;
        }

        AppendKeyTrace(string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} paste decision={decision} length={length} scrolled={ScrolledBack()}"));
    }

    private static void AppendKeyTrace(string line) => KeyTraceFile.Append(KeyTracePath!, line);

    private int ScrolledBack() => _terminal is null ? 0 : TerminalNative.ScrolledBack(_terminal);

    private static string ClassName(IntPtr hwnd)
    {
        var name = new char[256];
        int length = GetClassName(hwnd, name, name.Length);
        return new string(name, 0, Math.Max(0, length));
    }

    /// <summary>The mouse-up decision, after the copy if any; the click-drift test waits for it.</summary>
    private static void TraceGesture(string text)
    {
        if (PressTracePath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(PressTracePath, $"{DateTime.Now:O} gesture {text}\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int count);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    /// <summary>
    /// A program that was running when the connection ended never undoes what it
    /// switched on in the terminal, so nothing of it is left here for the next
    /// shell (PLAN.md 6): what the control's own Terminal::HardResetWithoutErase
    /// undoes, as sequences, so that <see cref="VtModes"/> follows. The text, the
    /// scrollback and the cursor's place stay: a reconnect's output goes below
    /// the old.
    /// </summary>
    private void ResetTerminalModes()
    {
        _bridge.Show(
            // Leaves VT52 mode, where the rest would be text. Its ESC also ends a
            // sequence that was cut off, which would swallow what follows.
            "\u001b<" +
            // The normal screen. Always, as the control can be on the other one
            // without the app's parser knowing (8-bit controls, a macro). It restores
            // the cursor saved on entering; on the normal screen that is this one.
            "\u001b7\u001b[?1049l" +
            // The first page, and the page written to is the one shown.
            "\u001b[1 P\u001b[?64h" +
            // UTF-8, with C1 controls neither read nor sent.
            "\u001b%G\u001b F" +
            // DECSTR: cursor shown, insert, origin and application modes, margins,
            // wrapping, character sets and the text's attributes. It leaves the
            // cursor where it is.
            "\u001b[!p" +
            // Reversed screen (5), X10 mouse (9, the app's own), 132 columns allowed
            // (40), Backspace's code (67), sixel placement (80), erase colour (117),
            // mouse (1000 to 1003, 1005, 1006), focus (1004), bracketed paste (2004),
            // held drawing (2026), Win32 keys (9001); keys repeat (8), the wheel's
            // arrow keys (1007); Enter without a line feed (20).
            "\u001b[?5;9;40;67;80;117;1000;1002;1003;1004;1005;1006;2004;2026;9001l\u001b[?8;1007h\u001b[20l" +
            // The kitty keyboard protocol's whole stack (it holds eight), tab stops,
            // DECSACE, macros, an open link.
            "\u001b[<8u\u001b[?5W\u001b[*x\u001bP0;1!z\u001b\\\u001b]8;;\u001b\\" +
            TerminalBridge.OwnColours +
            // Double-width and double-height lines, from the cursor's down: what
            // stands above keeps its look.
            "\u001b7" + string.Concat(Enumerable.Repeat("\u001b#5\u001b[B", (int)_rows)) + "\u001b8" +
            CursorStyleSequence);
    }

    // ------------------------------------------------------------------- state

    /// <summary>
    /// The session's reader thread says normal-screen output arrived in a tab
    /// that was not being watched. Only the first chunk after the tab was left
    /// reaches here, and it queues one UI item (PLAN.md 6 "Output path").
    /// </summary>
    private void OnActivityArrived()
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed)
            {
                return;
            }

            // Raised just before the tab became active: it is seen now, and
            // stays seen (no further events) while it is watched.
            if (IsShown)
            {
                _bridge.MarkActivitySeen();
            }
            else
            {
                HasActivity = true;
            }
        });
    }

    /// <summary>
    /// The bridge says the title is another one, on the reader thread or at a reset. It says so
    /// once until <see cref="NextTitle"/> listens again, so titles queue one UI
    /// item at a time however many come (PLAN.md 6 "Output path").
    /// </summary>
    private void OnTitleArrived()
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!_titleTimer.IsEnabled)
            {
                TakeTitle();
            }
        });
    }

    /// <summary>Shows the title that is set now, and the next one no sooner than the timer. Not wanted, nothing listens until Settings ask for it.</summary>
    private void TakeTitle()
    {
        if (IsClosed || AppSettings.Current.TabTitle != TabTitleMode.NameShellTitle)
        {
            _titleTimer.Stop();
            return;
        }

        _titleTaken = _bridge.Modes.Title;
        ShowShellTitle();
        _titleTimer.Start();
    }

    private void NextTitle()
    {
        if (_bridge.Modes.Title == _titleTaken)
        {
            _titleTimer.Stop();
            _bridge.ListenForTitle();
            if (_bridge.Modes.Title == _titleTaken) // one that came just before raised nothing
            {
                return;
            }
        }

        TakeTitle();
    }

    /// <summary>The shell's title on the pill: only while an SSH shell is connected, never a local program's.</summary>
    private void ShowShellTitle()
    {
        bool wanted = AppSettings.Current.TabTitle == TabTitleMode.NameShellTitle && ShowsActivityMark && !IsLocal;
        string title = wanted ? TabTitles.Clean(_bridge.Modes.Title) : string.Empty;
        if (title != _shellTitle)
        {
            _shellTitle = title;
            PillTitleChanged();
        }
    }

    /// <summary>
    /// The session's reader thread says a chunk carried an OSC 52 that was
    /// cancelled: the status line says so once per connection (PLAN.md 6).
    /// </summary>
    private void OnClipboardBlocked()
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed || _clipboardBlocked)
            {
                return;
            }

            _clipboardBlocked = true;
            UpdateConnectedStatus();
        });
    }

    /// <summary>
    /// The session's reader thread says a chunk carried a bell. The setting's
    /// actions and the mark run on the UI thread; the reader thread queues at
    /// most one item per tab until it has run (PLAN.md 6 "Output path", vetting I-6).
    /// </summary>
    private void OnBellRang()
    {
        if (IsClosed)
        {
            return;
        }

        // At most one bell item is queued per tab: a flood of chunks rings
        // thousands of times a second and the flash and tone are throttled
        // anyway (vetting I-6).
        if (Interlocked.Exchange(ref _bellPending, 1) == 1)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            Interlocked.Exchange(ref _bellPending, 0);
            if (IsClosed)
            {
                return;
            }

            if (!IsShown)
            {
                HasBell = true;
            }

            if ((Window.GetWindow(this) ?? OwnerWindow) is { } window)
            {
                BellSignal.Ring(window, this, IsShown);
            }
        });
    }

    /// <summary>
    /// No news on the tab. An active tab marks its output seen, so a flood in
    /// the tab being watched raises nothing; any other tab is cleared, so its
    /// next normal-screen output lights it.
    /// </summary>
    private void ResetActivity()
    {
        HasActivity = false;
        HasBell = false;
        if (IsShown)
        {
            _bridge.MarkActivitySeen();
        }
        else
        {
            _bridge.ClearActivity();
        }
    }

    /// <summary>The mark, and the shell's title, follow connecting, disconnecting and the RDP surface.</summary>
    private void RefreshActivityMark()
    {
        ShowShellTitle();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
    }

    /// <summary>A connection ended; one that is not the tab's any more, or never came to be, ends nothing here.</summary>
    private void OnSessionClosed(Session session, string reason)
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed)
            {
                return;
            }

            if (IsConnecting)
            {
                // The shell ended before the tab had its session: the connect takes it as its next step.
                _closedInConnect = reason;
                return;
            }

            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            StopLog(update: false);
            _session = null;
            StopLatencyTimer();
            session.ForwardsChanged -= OnForwardsChanged;
            session.AgentSignatureUsed -= OnAgentSignatureUsed;
            session.ChannelRefused -= OnChannelRefused;
            session.SharedLeft -= OnSharedLeft;

            _bridge.Shell = null;
            _life.Paused(); // whether it tries again or has ended is settled below
            TakeSavedForwards();
            if (!IsFormShown || FormForwardsText == _formFilled.Forwards)
            {
                SyncFormForwards(); // not over forwards being edited just now
            }

            TabForwardsChanged?.Invoke();
            ResetActivity();
            RefreshActivityMark();
            _ = DisposeSessionAsync(session);
            ResetTerminalModes();
            if (session.ConnectionLost)
            {
                StartReconnect(reason);
                return;
            }

            bool localFailure = reason.StartsWith("terminal handler failed:", StringComparison.Ordinal) ||
                reason.StartsWith("cannot send to the server:", StringComparison.Ordinal);
            Brush brush = !localFailure && reason.Contains("closed", StringComparison.OrdinalIgnoreCase) ? DimBrush : BadBrush;
            ShowEnded(reason, localFailure ? "failed" : "closed", brush);

            // An ending (exit, logout) is never retried on its own; the terminal
            // and the status line say how to come back (PLAN.md 3.7).
            ShowNotice($"\r\n[{reason} · press r to reconnect]\r\n");
            SetStatus($"disconnected · {reason} · press r to reconnect", brush);
            ShowMessage(string.Empty, "Dim");
        });
    }

    // ---------------------------------------------------------------- reconnect

    private static TimeSpan? SecondsFromEnvironment(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static string Describe(TimeSpan span) =>
        span.TotalMinutes >= 1 && span.Seconds == 0
            ? span.TotalMinutes == 1 ? "1 minute" : $"{span.TotalMinutes:0} minutes"
            : $"{span.TotalSeconds:0} s";

    /// <summary>The reconnect settings, read wherever a reconnect starts: after `exit` too (review F103).</summary>
    private void ReadRetrySettings()
    {
        AppSettings settings = AppSettings.Current;
        _retryDelays = settings.ReconnectDelaysSeconds;
        _retryGiveUp = RetryGiveUp ?? TimeSpan.FromMinutes(settings.ReconnectGiveUpMinutes);
    }

    /// <summary>
    /// The connection broke (not exit, not Disconnect): the terminal stays with
    /// its scrollback and says so. Without a typed secret, and with automatic
    /// reconnect on, it retries on its own; the delays and the give-up time are
    /// the settings' at this loss (PLAN.md 3.7).
    /// </summary>
    private void StartReconnect(string reason)
    {
        HideSaveOffer();
        _retryTimer?.Stop();
        _retryTimer = null; // the attempt that just connected left it: a tab that waits for r has none
        _endSaid = true;
        _connectFromForm = false;
        if (Stopwatch.GetElapsedTime(_connectedAt) >= ReconnectSchedule.LastingConnection)
        {
            // Not before: a server that drops the connection after every login would never be given up.
            _retrySpent = TimeSpan.Zero;
            _retryAttempt = 0;
        }

        FocusTerminalByItself(); // the save offer's button may have had the keyboard
        AppSettings settings = AppSettings.Current;
        ReadRetrySettings();
        if (_typedSecret != TypedSecretKind.None || !settings.ReconnectAutomatically)
        {
            _life.Ended();
            SetBadge("closed", BadBrush);
            ShowNotice($"\r\n[connection lost: {reason} · press r to reconnect]\r\n");
            SetStatus($"disconnected · {reason} · press r to reconnect", BadBrush);
            ShowPhase();
            return;
        }

        if (ReconnectSchedule.GiveUpReached(_retrySpent, _retryGiveUp))
        {
            // It did reconnect, and lost it again.
            ShowNotice($"\r\n[connection lost: {reason} · given up after {Describe(_retryGiveUp)} · press r to retry]\r\n");
            ShowEnded(reason, "closed", BadBrush, gaveUp: true);
            return;
        }

        TimeSpan first = RetryInterval ?? ReconnectSchedule.DelayFor(_retryAttempt + 1, _retryDelays);
        SetBadge("retrying", AccBrush);
        ShowNotice($"\r\n[connection lost: {reason} · reconnecting in {Describe(first)} · r retries now · Escape stops]\r\n");
        SetStatus($"disconnected · {reason} · reconnecting in {Describe(first)}", BadBrush);
        ScheduleRetry();
    }

    private void ScheduleRetry()
    {
        _retryTimer?.Stop();
        TimeSpan delay = RetryInterval ?? ReconnectSchedule.DelayFor(_retryAttempt + 1, _retryDelays);
        _retryTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = delay };
        _retryTimer.Tick += async (_, _) =>
        {
            _retryTimer?.Stop();
            if (_life.Phase != TabPhase.Waiting)
            {
                return; // another connect took the tab: a remote desktop's from the form, say
            }

            if (IsFormShown)
            {
                // Never a try with a half-edited form: the next tick looks again, and this wait was not an attempt's.
                ScheduleRetry();
                return;
            }

            _retrySpent += delay; // its own length, not the time that passed: the PC may have slept

            await RetryAsync();
        };
        _retryTimer.Start();
        _life.WaitsForNextTry();
        ShowPhase();
    }

    private async Task RetryAsync()
    {
        if (IsClosed || IsConnecting || IsConnected)
        {
            return;
        }

        if (IsLocal)
        {
            StopReconnect();
            _ = await StartLocalAsync();
            return;
        }

        _retryAttempt++;
        _retryFailure = null;
        _attemptAsked = false;
        _connectFromForm = false; // r and the timer: what is missing is asked for in the terminal
        _connectCancel?.Dispose();
        _connectCancel = null; // an earlier attempt's cancel is not this one's
        SetStatus($"reconnecting · attempt {_retryAttempt}", WarnBrush);
        long started = Stopwatch.GetTimestamp();
        if (await ConnectAsync(retrying: true))
        {
            CountAttempt(started); // for a connection that does not last
            if (!IsConnected)
            {
                return; // lost again at once: that end has started its own reconnect
            }

            _bridge.Show($"[reconnected after {_retryAttempt} {(_retryAttempt == 1 ? "attempt" : "attempts")}]\r\n");
            StopReconnect();
            return;
        }

        if (IsClosed)
        {
            return;
        }

        // Cancel or Escape while it connects ends the reconnect (PLAN.md 2.3, 3.7);
        // r or Reconnect starts it again (review F009).
        if (_retryFailure is { Cancelled: true } || _connectCancel?.IsCancellationRequested == true)
        {
            _bridge.Show("[reconnect cancelled · press r to retry]\r\n");
            ShowEnded("connect cancelled", "failed", BadBrush);
            return;
        }

        if (_retryFailure is null)
        {
            // Escape at Username:, a declined network-key question or a jump
            // host that is no longer saved ends ConnectAsync without a
            // connection failure. Leave the tab as it ended, waiting for the
            // user's Reconnect, and do not schedule another attempt (PLAN.md 3.7).
            _retryTimer?.Stop();
            _retryTimer = null;
            _life.Ended();
            _endSaid = true;
            ShowPhase();
            return;
        }

        string why = _retryFailure?.Message ?? StatusText.Text;
        if (_retryFailure is { Retryable: false } refusedRetry)
        {
            // Refused (auth, host key): another try would only fail again.
            StopReconnect();
            ShowNotice($"[reconnect refused: {why} · press r to retry]\r\n");
            ShowEnded(why, "failed", BadBrush);
            if (refusedRetry.ChangedHostKey is { } changedKey)
            {
                // A Reconnect asks again, after the ending has taken its focus.
                AskReplaceChangedHostKey(changedKey);
            }

            return;
        }

        if (_attemptAsked)
        {
            // The connection went with the question. Nobody may be there: on its own
            // it would ask again and again (PLAN.md 3.7).
            ShowNotice($"[could not reconnect: {why} · press r to retry]\r\n");
            ShowEnded(why, "closed", BadBrush);
            return;
        }

        // Every other failure above has ended the reconnect, and the next one starts at zero.
        CountAttempt(started);
        if (ReconnectSchedule.GiveUpReached(_retrySpent, _retryGiveUp))
        {
            ShowNotice($"[could not reconnect for {Describe(_retryGiveUp)}: {why} · press r to retry]\r\n");
            ShowEnded(why, "closed", BadBrush, gaveUp: true);
            return; // waits for r, or the network
        }

        TimeSpan next = RetryInterval ?? ReconnectSchedule.DelayFor(_retryAttempt + 1, _retryDelays);
        SetStatus($"disconnected · {why} · attempt {_retryAttempt} · next in {Describe(next)}", BadBrush);
        ScheduleRetry();
    }

    private void CountAttempt(long started)
    {
        TimeSpan wakeWait = WakeMacField.Text.Trim().Length > 0
            ? TimeSpan.FromSeconds(FormWakeWait() ?? Wake.DefaultWaitSeconds)
            : TimeSpan.Zero;
        _retrySpent = ReconnectSchedule.AddAttempt(_retrySpent, Stopwatch.GetElapsedTime(started), wakeWait);
    }

    private void StopReconnect()
    {
        _retryTimer?.Stop();
        _retryTimer = null;
        _endSaid = false;
    }

    /// <summary>Escape and Stop while the tab waits for its next attempt: it ends, and r and Reconnect still work.</summary>
    private void StopWaitingToReconnect()
    {
        if (_life.Phase != TabPhase.Waiting)
        {
            return;
        }

        ShowNotice("[reconnect stopped · press r to retry]\r\n");
        ShowEnded("reconnect stopped · press r to reconnect", "closed", DimBrush);
    }

    /// <summary><c>r</c> reconnects now (and starts the schedule and the give-up time again); Escape gives up.</summary>
    private void OnInputWithoutSession(string text)
    {
        if (_login.Feed(text))
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, async () =>
        {
            if (_life.Phase is not (TabPhase.Waiting or TabPhase.Ended))
            {
                return;
            }

            if (text == "\u001b")
            {
                StopWaitingToReconnect();
            }
            else if (text is "r" or "R")
            {
                await RetryAnewAsync(IsLocal ? "restarting" : "reconnecting");
            }
        });
    }

    /// <summary>Tries now, with the schedule and the give-up time from their start.</summary>
    private async Task RetryAnewAsync(string says)
    {
        _retryTimer?.Stop();
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        _bridge.Show($"[{says}]\r\n");
        await RetryAsync();
    }

    /// <summary>
    /// The network is back or the PC has woken (<paramref name="why"/>): a tab that waits for its next attempt, or gave up
    /// after the give-up time, does what <c>r</c> does. No other does, nor one whose form is open (PLAN.md 3.7).
    /// </summary>
    internal async void ReconnectByItself(string why)
    {
        bool waits = _life.Phase == TabPhase.Waiting;
        if ((waits || _life.GaveUp) && !IsFormShown && !FormIsRdp &&
            AppSettings.Current.ReconnectAutomatically)
        {
            await RetryAnewAsync(waits ? "reconnecting" : $"{why} · reconnecting");
        }
    }

    /// <summary>Whether this tab is writing a log now (PLAN.md 5).</summary>
    public bool IsLogging => _log is not null;

    /// <summary>Typed keys, a saved command or a paste (its raw text), for relay to the other tabs.</summary>
    public event Action<string, InputKind>? UserTyped;

    /// <summary>Left out of Send Input to All Tabs (PLAN.md 5).</summary>
    public bool LeftOut
    {
        get => _leftOut;
        set
        {
            if (Set(ref _leftOut, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsLeftOutMark)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InputToggleTip)));
                UpdateConnectedStatus();
            }
        }
    }

    /// <summary>Whether this tab receives the input sent to all tabs (the pill's mark).</summary>
    public bool ReceivesInput
    {
        get => _receivesInput;
        set => Set(ref _receivesInput, value);
    }

    /// <summary>
    /// The pill's input mark is a button while sending is on and this tab can
    /// take part: a click leaves it out or takes it back (PLAN.md 5).
    /// </summary>
    public bool ShowsInputToggle
    {
        get => _showsInputToggle;
        set
        {
            if (Set(ref _showsInputToggle, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsLeftOutMark)));
            }
        }
    }

    /// <summary>The dimmed mark of a tab left out while sending is on.</summary>
    public bool ShowsLeftOutMark => _showsInputToggle && _leftOut;

    /// <summary>The input mark's tooltip says what a click does.</summary>
    public string InputToggleTip => _leftOut
        ? "left out of the input sent to all tabs · click to take it back"
        : "receives the input sent to all tabs · click to leave it out";

    /// <summary>How many tabs receive the typed input, this one included; 0 when sending is off.</summary>
    public void SetInputToTabs(int count)
    {
        if (_inputToTabs != count)
        {
            _inputToTabs = count;
            UpdateConnectedStatus();
        }
    }

    /// <summary>The session's own commands, parsed; empty when it has none.</summary>
    public IReadOnlyList<SavedCommand> SavedCommandList =>
        SavedCommands.TryParse(_linkedSession?.Commands ?? string.Empty, out IReadOnlyList<SavedCommand> commands, out _)
            ? commands
            : [];

    /// <summary>Sends a saved command as typed input, then Enter; the relay carries it when on.</summary>
    public void SendSavedCommand(string text)
    {
        if (!HasShell || text.Length == 0)
        {
            return;
        }

        ScrollToBottomIfNeeded();
        string line = text + "\r";
        _bridge.Send(line);
        UserTyped?.Invoke(line, InputKind.Text);
    }

    internal const string NoShell = "the terminal is not connected";

    /// <summary>
    /// Puts text on this tab's line as a paste of it would, for the user to send. This tab alone gets it, whatever goes
    /// to all tabs. Returns why it did not: a full-screen program takes letters for commands.
    /// </summary>
    internal string? TypeForUser(string text)
    {
        if (!HasShell)
        {
            return NoShell;
        }

        if (_bridge.Modes.AlternateScreen)
        {
            return "a program fills the terminal";
        }

        EndMarking();
        ScrollToBottomIfNeeded();
        _bridge.Send(PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste));
        return null;
    }

    /// <summary>
    /// Input relayed from another tab; a paste goes through this tab's own filter,
    /// and Windows key records only to a shell that asked for them too.
    /// </summary>
    public void ReceiveOtherInput(string text, InputKind kind)
    {
        if (text.Length == 0 || !HasShell || (kind == InputKind.KeyRecords && !_bridge.Modes.Win32Keys))
        {
            return;
        }

        ScrollToBottomIfNeeded();
        _bridge.Send(kind == InputKind.Paste ? PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste) : text);
    }

    private void OnUserInput(string text)
    {
        if (!_relayingPaste)
        {
            UserTyped?.Invoke(text, _bridge.Modes.Win32Keys ? InputKind.KeyRecords : InputKind.Text);
        }
    }

    /// <summary>
    /// The saved session's name for tabs.json; empty for a typed tab, a shared shell, or a tab
    /// whose unsaved edits go to another host or port than the session's (PLAN.md 3.1).
    /// </summary>
    public string RecordSessionName
    {
        get
        {
            if (IsSharedShell || _linkedSession is not { Name.Length: > 0 } linked)
            {
                return string.Empty;
            }

            (SavedSession form, SavedSession login) = _formSnapshot is { } before
                ? (before.Form, before.Filled.Login)
                : (FormAsItStands(string.Empty), _formLogin);
            return IsAt(login, form.Host, form.Port) ? linked.Name : string.Empty;
        }
    }

    /// <summary>
    /// The saved session a tab is linked to, a shared shell too: the record
    /// marks a Duplicate with it (PLAN.md 3.6).
    /// </summary>
    internal string LinkedSessionName =>
        _linkedSession is { Name.Length: > 0 } linked ? linked.Name : string.Empty;

    /// <summary>
    /// A typed tab's entry for tabs.json, marked on a shared shell; null for a saved session
    /// or a form that could not connect as it stands. While Edit Session…
    /// is open the tab is still what it was before.
    /// </summary>
    public LastTab? RecordTyped
    {
        get
        {
            if (RecordSessionName.Length > 0)
            {
                return null;
            }

            // An RDP tab reconnects with what it connected with last, the user
            // its login dialog asked for included, not with the form.
            (SavedSession tab, SavedSession? last) = _formSnapshot is { } before
                ? (before.Form, before.Rdp)
                : (FormAsItStands(string.Empty), _rdpSession);
            LastTab? typed = LastTab.OfTyped(tab.Protocol == SessionProtocol.Rdp && last is not null ? last : tab);
            return typed is null ? null : typed with { Duplicate = IsSharedShell };
        }
    }

    /// <summary>Whether the tab's form is RDP: what it connects as next.</summary>
    public bool RecordRdp => FormIsRdp;

    /// <summary>Whether this tab's record is the local program (PLAN.md 3.15).</summary>
    public bool RecordLocal => IsLocal;

    /// <summary>The tab menu's Log to File.</summary>
    public void ToggleLog()
    {
        if (LogOpening)
        {
            // The first click's log is still being opened: a second click does
            // not start another (vetting R45-2).
            return;
        }

        if (_log is not null)
        {
            _logWanted = false;
            StopLog();
            return;
        }

        _logWanted = true;
        _logFailure = string.Empty;
        StartLog();
    }

    private void StartLogIfWanted()
    {
        if (_logWanted)
        {
            StartLog();
        }
    }

    /// <summary>A log is being opened for this tab, and no stop came since (vetting R45-2).</summary>
    private bool LogOpening => _logOpening != 0 && _logOpening == _logGeneration;

    private async void StartLog()
    {
        if (_log is not null || LogOpening || IsRdp)
        {
            return;
        }

        Session? session = _session;
        LocalShell? local = _local;
        if (!HasShell)
        {
            return;
        }

        string name = _titleName.Length > 0 && !IsOneOff ? _titleName : _titleHost;
        if (name.Length == 0)
        {
            name = local?.ProgramName ?? session?.Host ?? string.Empty;
        }

        string header = local is { } localShell
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"== local · {localShell.CommandLine} · in {localShell.Folder} · started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"== {session!.User}@{session.Host}:{session.Port} · started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==");
        int generation = ++_logGeneration;
        _logOpening = generation;
        try
        {
            _ = LogSweep.SweepAsync(AppSettings.Current.EffectiveLogFolder, AppSettings.Current.LogKeepDays);
            string folder = AppSettings.Current.EffectiveLogFolder;
            bool timestamps = AppSettings.Current.LogTimestamps;

            // Opening a log makes and reads its folder; on an unreachable share
            // that waits out the SMB timeout, so it is done off the window's
            // thread (vetting I-5).
            SessionLog log = await Task.Run(() => SessionLog.Start(folder, name, header, timestamps)).ConfigureAwait(true);
            if (generation != _logGeneration || _log is not null || IsRdp || !HasShell)
            {
                // The tab stopped wanting a log meanwhile: close what it made.
                log.Close();
                return;
            }

            log.Failed += reason => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                if (!ReferenceEquals(_log, log))
                {
                    return;
                }

                _bridge.Log = null;
                _log = null;
                _logFailure = reason;
                UpdateConnectedStatus();
            });
            _log = log;
            _logFailure = string.Empty;
            _bridge.Log = log;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation == _logGeneration)
            {
                _logFailure = $"log not written: {ex.Message}";
                _bridge.HoldForLog(false); // a log turned on later starts there
            }
        }
        finally
        {
            if (_logOpening == generation)
            {
                _logOpening = 0;
            }
        }

        UpdateConnectedStatus();
    }

    /// <summary>Stops the log, whose own thread writes its last text and the stopped line (vetting I-5).</summary>
    private void StopLog(bool update = true)
    {
        // A start still in flight must not attach to a tab that stopped wanting
        // a log (vetting I-5).
        _logGeneration++;
        _bridge.Log = null; // with what is held for a log that is not open yet
        _log?.Close();
        _log = null;
        if (update)
        {
            UpdateConnectedStatus();
        }
    }

    /// <param name="keepPassingWord">A passing word stays for its time; the new line stands under it.</param>
    private void UpdateConnectedStatus(bool keepPassingWord = false)
    {
        if (_local is { } local)
        {
            string localWarnings =
                (_logFailure.Length > 0 ? $" · {_logFailure}" : string.Empty) +
                (_clipboardBlocked ? " · clipboard write blocked" : string.Empty);
            string localDetails = _log is not null ? " · logging" : string.Empty;
            string localVisible = $"running · {local.ProgramName}{localWarnings}{localDetails}";
            string localFull =
                $"{localVisible} · {local.CommandLine} · in {local.Folder} · {_columns}×{_rows} · " +
                $"{(local.Bundled ? "bundled ConPTY" : "Windows' ConPTY")}" +
                (_log is not null ? $" · logging to {_log.Path}" : string.Empty);
            SetStatus(localVisible, localWarnings.Length > 0 ? WarnBrush : DimBrush, localFull);
            return;
        }

        if (_session is not { } session)
        {
            return;
        }

        string hostKey = string.IsNullOrEmpty(session.HostKeyAlgorithm) ? "host key" : session.HostKeyAlgorithm;
        bool agentForwarded = session.AgentForwarded && AppSettings.Current.AgentForwarding;
        string warnings =
            session.OlderWarning +
            (session.RefusedEnvironment.Count > 0 ? $" · env not accepted: {string.Join(", ", session.RefusedEnvironment)}" : string.Empty) +
            (session.FailedForwards.Count > 0 ? $" · fwd failed: {string.Join(", ", session.FailedForwards)}" : string.Empty) +
            string.Concat(session.Forwards
                .Where(forward => forward.Status == ForwardStatus.Refused)
                .Select(forward => $" · fwd {forward.Forward.Display}: target refused")) +
            (session.ExposedForwards.Count > 0 ? $" · exposed beyond this machine: {string.Join(", ", session.ExposedForwards)}" : string.Empty) +
            (agentForwarded && session.AgentForwardedAllKeys ? " · agent forwarded · every key" : string.Empty) +
            (!_agentWanted || !session.HasShell || agentForwarded ? string.Empty
                : !AppSettings.Current.AgentForwarding ? " · agent forwarding off in settings"
                : session.AgentForwardingAsked ? " · agent forwarding refused"
                : " · agent forwarding after a reconnect") +
            (_x11Asked is not null && session.HasShell && !session.X11Forwarded ? " · X11 forwarding refused" : string.Empty) +
            (_inputToTabs > 0 ? $" · input to {_inputToTabs} tabs" : string.Empty) +
            (_logFailure.Length > 0 ? $" · {_logFailure}" : string.Empty) +
            (_clipboardBlocked ? " · clipboard write blocked" : string.Empty);
        string details =
            (agentForwarded && !session.AgentForwardedAllKeys
                ? session.AgentForwardedHasKey ? " · agent forwarded · 1 key" : " · agent forwarded · no key"
                : string.Empty) +
            (session.X11Forwarded ? $" · X11 to {_x11Asked}" : string.Empty) +
            (_delegationAsked ? " · kerberos ticket delegated" : string.Empty) +
            (session.JumpDisplay.Length > 0 ? $" · via jump {session.JumpDisplay}" : string.Empty) +
            (session.ProxyDisplay.Length > 0 ? $" · via {session.ProxyDisplay}" : string.Empty) +
            (session.CompressionAlgorithm == "zlib@openssh.com" ? " · zlib" : string.Empty) +
            (_log is not null ? " · logging" : string.Empty) +
            (session.ActiveForwards.Count > 0 ? $" · fwd {string.Join(", ", session.ActiveForwards)}" : string.Empty) +
            (session.AgentSignatures > 0 ? $" · agent used {session.AgentSignatures.ToString(CultureInfo.InvariantCulture)}×" : string.Empty);

        string shared = !session.IsShared ? string.Empty
            : _sharedWith.Length > 0 ? $" · shared with {_sharedWith}"
            : $" · shared with {session.SharedCount - 1} more";
        // The connecting line's own form, without its user prefix: one formatter.
        string hostDisplay = SavedSession.TargetOf(string.Empty, session.Host, session.Port)[1..];
        string visible = $"connected{(session.HasShell ? string.Empty : " · no shell")} · {hostDisplay}{shared}{warnings}{details}";
        string terminal = session.HasShell ? $" · {session.TerminalType} · {_columns}×{_rows}" : string.Empty;
        string refusalReasons = string.Concat(session.Forwards
            .Where(forward => forward.Status == ForwardStatus.Refused)
            .Select(forward => $" · fwd {forward.Forward.Display}: target refused ({forward.Reason})"));
        string full =
            $"{visible} · {session.KeyExchangeAlgorithm} · {session.CipherAlgorithm} · " +
            $"{hostKey} {session.HostKeyFingerprint}{session.OlderDetails}{terminal}{refusalReasons}" +
            (_log is not null ? $" · logging to {_log.Path}" : string.Empty);
        Brush brush = warnings.Length > 0 || (session.HasShell && (session.AgentForwardingAsked || _x11Asked is not null)) || _delegationAsked
            ? WarnBrush
            : DimBrush;
        if (keepPassingWord && _underPassingWord is not null)
        {
            _underPassingWord = (visible, brush, full);
            return;
        }

        SetStatus(visible, brush, full);
    }

    /// <summary>
    /// Asks before a forwarded signature (PLAN.md 3.10): the question is posted
    /// in this tab's card from the agent channel's thread, which waits for the
    /// answer; 60 s without one is a deny, and so is the end of the program that
    /// asked. "Allow for This Connection" stops the asking until the connection ends.
    /// </summary>
    private bool AskAgentSign(Session session, SignQuestion question)
    {
        // The setting is read at each signature, so turning it on (or off)
        // applies to a connection that is already up.
        if (!AppSettings.Current.AskBeforeAgentSigns || session.AgentSigningAllowed)
        {
            return true;
        }

        string key = SshAgent.CommentFor(question.KeyBlob) is { Length: > 0 } comment
            ? comment
            : KnownHosts.Fingerprint(question.KeyBlob);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agentAnswer = answer;
        var asked = new Question
        {
            Text = $"{session.Host} asks your agent to sign with {key}",
            Action = "Allow",
            Tab = this,
            Source = QuestionSource.App,
            OnYes = () => answer.TrySetResult(true),
            OnCancel = () => answer.TrySetResult(false),
            More =
            [
                new QuestionChoice("Allow for This Connection", () =>
                {
                    if (AppSettings.Current.AgentForwarding)
                    {
                        session.AllowAgentSigning(); // switched off meanwhile, it counts as Deny and leaves nothing behind
                    }

                    answer.TrySetResult(true);
                }),
            ],
        };

        using CancellationTokenRegistration gone = question.Gone.Register(() => answer.TrySetResult(false));
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsClosed && !answer.Task.IsCompleted && Window.GetWindow(this) is MainWindow window && window.Ask(asked))
            {
                return;
            }

            // The program or the tab is gone: deny.
            answer.TrySetResult(false);
        });

        if (!answer.Task.Wait(TimeSpan.FromSeconds(60)) || question.Gone.IsCancellationRequested)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (Window.GetWindow(this) is MainWindow window)
                {
                    window.RemoveQuestion(asked, keepsKeyboard: true);
                }
            });
            return false;
        }

        // Forwarding can have been switched off while the question stood: then an Allow is none.
        return answer.Task.Result && AppSettings.Current.AgentForwarding;
    }

    private volatile TaskCompletionSource<bool>? _agentAnswer;

    /// <summary>
    /// The tab closes: the question it shows for the agent is refused, and the next program's goes to another tab on the
    /// connection. Before that answer, or the next would still be asked here, where nobody sees it.
    /// </summary>
    internal void LeaveAgentQuestions()
    {
        if (_session is { } session)
        {
            session.AgentSignQuestion = null;
        }

        _agentAnswer?.TrySetResult(false);
    }

    /// <summary>
    /// A bracketed notice in the terminal: its reason may come from the server
    /// (a disconnect description, before any host key is checked), so every
    /// control character inside a line is shown as text, never acted on (review F010).
    /// </summary>
    private void ShowNotice(string text) =>
        _bridge.Show(string.Join("\r\n", text.Split("\r\n").Select(FileWords.Visible)));

    /// <summary>The terminal's input buffer filled: some input did not reach the server (PLAN.md 3.7).</summary>
    private void OnBacklogFull() => _bridge.Show("\r\n[input backlog full · some input was not sent]\r\n");

    /// <summary>
    /// At most four status rebuilds a second while the server asks for
    /// signatures; a pending rebuild reads the newest count, so the last value
    /// is what is shown (PLAN.md 3.10).
    /// </summary>
    private void OnAgentSignatureUsed()
    {
        lock (_agentStatusGate)
        {
            if (_agentStatusPending)
            {
                return;
            }

            TimeSpan wait = TimeSpan.FromMilliseconds(250) - (DateTime.UtcNow - _agentStatusShown);
            _agentStatusPending = true;
            _ = Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero).ContinueWith(
                _ =>
                {
                    lock (_agentStatusGate)
                    {
                        _agentStatusShown = DateTime.UtcNow;
                        _agentStatusPending = false;
                    }

                    if (!IsClosed)
                    {
                        // Programs busy with the agent raise the count all the time: a word that one was refused outlasts it.
                        Dispatcher.BeginInvoke(() => UpdateConnectedStatus(keepPassingWord: true), DispatcherPriority.Background);
                    }
                },
                TaskScheduler.Default);
        }
    }

    /// <summary>Too many agent or X11 connections at once: said in passing, in a hidden tab once it is shown (PLAN.md 3.10).</summary>
    private void OnChannelRefused(string word) => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (IsClosed || _session is not { } session)
        {
            return;
        }

        _unseenRefusal = (session, word);
        if (IsShown)
        {
            SayUnseenRefusal();
        }
    });

    private (Session Session, string Word)? _unseenRefusal;

    private void SayUnseenRefusal()
    {
        if (_unseenRefusal is var (session, word) && session == _session)
        {
            SayInPassing(word);
        }

        _unseenRefusal = null;
    }

    /// <summary>One rebuild per burst of refusals: a browser opens many connections at once.</summary>
    private void OnForwardsChanged()
    {
        if (IsClosed || _forwardsUpdatePending)
        {
            return;
        }

        _forwardsUpdatePending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            _forwardsUpdatePending = false;
            UpdateConnectedStatus();
            TabForwardsChanged?.Invoke();
        });
    }

    private void OlderAlgorithms_Changed(object sender, RoutedEventArgs e)
    {
        OlderAlgorithmsNote.Visibility = OlderAlgorithmsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (OlderAlgorithmsCheck.IsKeyboardFocused)
        {
            OlderAlgorithmsNote.BringIntoView(); // ticked by the user, perhaps at the form's lower edge
        }
    }

    private void ForwardAgent_Changed(object sender, RoutedEventArgs e) => UpdateAgentForwardingState();

    private void UpdateAgentForwardingState()
    {
        if (AgentAllKeysCheck is null || ForwardAgentCheck is null)
        {
            return;
        }

        // Settings forbids forwarding: both boxes hidden, the note says why.
        // Allowed: every key sits under forward agent, greyed while it is off
        // and keeping its value; a save stores it only with forward agent on
        // (DESIGNGUIDE 11).
        bool global = AppSettings.Current.AgentForwarding;
        bool on = ForwardAgentCheck.IsChecked == true;
        ForwardAgentCheck.Visibility = global ? Visibility.Visible : Visibility.Collapsed;
        AgentAllKeysCheck.Visibility = global ? Visibility.Visible : Visibility.Collapsed;
        AgentAllKeysCheck.IsEnabled = on;
        AgentForwardingNote.Visibility = global ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The host in the target field, as the sentences name the server.</summary>
    private string ForwardsServerName()
    {
        string text = TargetField.Text.Trim();
        if (text.Length == 0)
        {
            return "the server";
        }

        try
        {
            (_, string host, _) = Session.ParseTarget(text.Contains('@', StringComparison.Ordinal) ? text : "user@" + text);
            return host;
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            return text;
        }
    }

    private const int LatencyEverySeconds = 5;
    private const int PingTimeoutMilliseconds = 4000;

    /// <summary>From here on a late answer is no figure any more: the line and the tab's mark say that none comes.</summary>
    private static readonly TimeSpan SilentFrom = TimeSpan.FromSeconds(10);
    private int _latencyTicks;
    private long _pingSentAt;
    private TimeSpan? _pingLast;
    private TimeSpan _pingLowest;
    private bool _pingLost;
    private (int Milliseconds, DateTime At)? _rdpReported;

    /// <summary>
    /// Measures the connected tab's latency every 5 s and shows it every second,
    /// so an answer that is late is seen growing. A tab behind goes on, so its
    /// figure is right when it comes to the front.
    /// </summary>
    private void StartLatencyTimer()
    {
        if (_latencyTimer is null)
        {
            _latencyTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _latencyTimer.Tick += (_, _) => TickLatency();
        }

        _latencyTicks = 0;
        TickLatency();
        _latencyTimer.Start();
    }

    private void StopLatencyTimer()
    {
        _latencyTimer?.Stop();
        _pingSentAt = 0;
        _pingLast = null;
        _pingLost = false;
        _rdpReported = null;
        ServerSilent = false;
        SetLatency(string.Empty, string.Empty);
    }

    private void TickLatency()
    {
        if (_latencyTicks++ % LatencyEverySeconds == 0)
        {
            if ((_session ?? _rdpTunnel) is { } session)
            {
                session.MeasureRoundTrip();
            }
            else if (_rdpView is { } view && _rdpSession is { IsDirect: true } direct)
            {
                _ = PingRdpAsync(view, direct.Host);
            }
        }

        ShowLatency();
    }

    /// <summary>
    /// The RDP control reports a round trip only when it likes, so a direct
    /// connection's host is pinged; one that never answers leaves the control's.
    /// </summary>
    private async Task PingRdpAsync(RdpView view, string host)
    {
        if (_pingSentAt != 0)
        {
            return;
        }

        long sentAt = Stopwatch.GetTimestamp();
        _pingSentAt = sentAt;
        TimeSpan? took = null;
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            System.Net.NetworkInformation.PingReply reply = await ping.SendPingAsync(host, PingTimeoutMilliseconds).ConfigureAwait(true);
            if (reply.Status == System.Net.NetworkInformation.IPStatus.Success)
            {
                took = TimeSpan.FromMilliseconds(reply.RoundtripTime);
            }
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.PingException or ArgumentException or InvalidOperationException)
        {
            // An unknown name, or no way there: no answer.
        }

        if (IsClosed || _pingSentAt != sentAt || !ReferenceEquals(_rdpView, view))
        {
            return; // the connection it was for has ended
        }

        _pingSentAt = 0;
        _pingLost = took is null;
        if (took is { } answered)
        {
            _pingLowest = _pingLast is null || answered < _pingLowest ? answered : _pingLowest;
            _pingLast = answered;
        }
    }

    /// <summary>Shows the figure, or hides it when there is none.</summary>
    private void SetLatency(string text, string help, Brush? brush = null)
    {
        StatusLatency.Text = text;
        StatusLatency.Foreground = brush ?? DimBrush;
        StatusLatency.ToolTip = help.Length > 0 ? help : null;
        AutomationProperties.SetHelpText(StatusLatency, help);
        StatusLatency.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLatency()
    {
        ServerSilent = _session is { } own && own.NoAnswerFor >= SilentFrom; // a remote desktop's tab has no mark
        if ((_session ?? _rdpTunnel) is { RoundTrip: { } roundTrip, LowestRoundTrip: { } lowest } session)
        {
            if (session.NoAnswerFor is var silent && silent >= SilentFrom)
            {
                string time = silent.TotalSeconds < 60 ? $"{(int)silent.TotalSeconds} s" : $"{(int)silent.TotalMinutes} min";
                SetLatency($"no answer for {time}", $"lowest {LatencyFigure(lowest)}", WarnBrush);
                return;
            }

            string to = session.RoundTripTo;
            SetLatency(
                to.Length > 0 ? $"latency · {LatencyFigure(roundTrip)} to {to}" : $"latency · {LatencyFigure(roundTrip)}",
                $"lowest {LatencyFigure(lowest)}");
        }
        else if (_pingLast is { } last)
        {
            TimeSpan waited = _pingSentAt == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_pingSentAt);
            SetLatency(
                _pingLost ? "latency · no answer" : $"latency · {LatencyFigure(waited > last ? waited : last)}",
                $"lowest {LatencyFigure(_pingLowest)}");
        }
        else if (_rdpReported is { } reported)
        {
            SetLatency(
                $"latency · {LatencyFigure(TimeSpan.FromMilliseconds(reported.Milliseconds))}",
                $"measured {reported.At.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}");
        }
        else
        {
            SetLatency(string.Empty, string.Empty);
        }
    }

    private static string LatencyFigure(TimeSpan span) =>
        span < TimeSpan.FromMilliseconds(1) ? "<1 ms" : $"{span.TotalMilliseconds:0} ms";

    /// <summary>What the line said before a passing word, while one stands there.</summary>
    private (string Text, Brush Brush, string Full)? _underPassingWord;

    /// <summary>What a copy, a paste, a link or Full Screen just now could not do, that the server set the clipboard or the screen was reset, or where the keyboard went: for a few seconds, then the line says again what it said (PLAN.md 6).</summary>
    internal void SayInPassing(string text, Brush? brush = null)
    {
        var under = _underPassingWord ?? (StatusText.Text, StatusText.Foreground, AutomationProperties.GetHelpText(StatusText));
        SetStatus(text, brush ?? WarnBrush);
        FindNote.Text = text; // the find bar stands where the line is
        _underPassingWord = under;
        _passingTimer.Start();
    }

    /// <summary>Ends <paramref name="word"/> before its time, when it still stands there.</summary>
    internal void EndPassingWord(string word)
    {
        if (StatusText.Text == word)
        {
            EndPassingWord();
        }
    }

    private void EndPassingWord()
    {
        if (_underPassingWord is var (text, brush, full))
        {
            SetStatus(text, brush, full);
        }
    }

    private void SetStatus(string text, Brush brush, string? full = null)
    {
        // Newer than a passing word, which does not come back over it.
        _passingTimer.Stop();
        _underPassingWord = null;
        FindNote.Text = string.Empty;
        StatusText.Text = text;
        StatusText.Foreground = brush;
        string help = full ?? text;
        StatusText.ToolTip = help;
        AutomationProperties.SetHelpText(StatusText, help);
        StatusTextChanged?.Invoke();
    }

    /// <summary>The full-screen strip's second line (PLAN.md 3.13).</summary>
    internal string FullScreenStatus => StatusText.Text;

    internal event Action? StatusTextChanged;

    /// <summary>Full screen has no status line: the strip carries it instead.</summary>
    private Thickness _rdpCardPadding;
    private Thickness _rdpCardBorder;
    private Thickness _rdpCardMargin;
    private GridLength _statusRowHeight;

    internal void SetFullScreen(bool on)
    {
        if (on)
        {
            _statusRowHeight = Surface.RowDefinitions[1].Height;
            Surface.RowDefinitions[1].Height = new GridLength(0);
            StatusBar.Visibility = Visibility.Hidden;
        }
        else
        {
            Surface.RowDefinitions[1].Height = _statusRowHeight;
            StatusBar.Visibility = Visibility.Visible;
        }

        if (on)
        {
            _rdpCardPadding = RdpCard.Padding;
            _rdpCardBorder = RdpCard.BorderThickness;
            _rdpCardMargin = RdpCard.Margin;
            RdpCard.Padding = new Thickness(0);
            RdpCard.BorderThickness = new Thickness(0);
            RdpCard.Margin = new Thickness(-2);
        }
        else
        {
            RdpCard.Padding = _rdpCardPadding;
            RdpCard.BorderThickness = _rdpCardBorder;
            RdpCard.Margin = _rdpCardMargin;
        }

        // The control is not told (its FullScreen property stays off): told, it
        // shows its own connection bar whatever DisplayConnectionBar says, and
        // that bar's "connection information" ends the process in this host
        // (PLAN.md 3.13). Ctrl+Alt+Break asks to enter and to leave without it.
    }

    internal event Action<bool>? FullScreenRequested;

    /// <summary>Ctrl+Alt with an arrow in a remote desktop with <c>leaveKeys</c>.</summary>
    internal event Action<DropSide>? LeaveRequested;

    internal void FocusFullScreenDesktop()
    {
        if (_rdpView is not null)
        {
            _rdpView.FocusDesktop();
        }
    }

    internal bool RdpKeysFullScreen => _rdpView is { Keys: RdpKeys.FullScreen };

    internal bool RdpDesktopConnected => _rdpView is { DesktopConnected: true };

    /// <summary>A remote desktop's tab without its desktop, before the connect through a jump host too: no desktop takes the keyboard.</summary>
    internal bool RdpDesktopAway => IsRdp && !RdpDesktopConnected;

    internal bool RdpControlHasKeyboard(IntPtr mainWindow) => _rdpView?.HasKeyboardFocus(mainWindow) == true;

    internal bool SendRdpKeys(IReadOnlyList<(ushort ScanCode, bool Extended, bool Up)> keys) =>
        _rdpView?.SendKeys(keys) == true;

    private void ShowMessage(string text, string color)
    {
        Brush brush = color switch
        {
            "Bad" => BadBrush,
            "Warn" => WarnBrush,
            "Ok" => OkBrush,
            _ => DimBrush,
        };
        if (IsConnected && text.Length > 0 && !IsFormShown)
        {
            // No form is on screen while connected: the message line is hidden,
            // and the status line shows the text until the next status update.
            SetStatus(text, brush);
            return;
        }

        MessageText.Text = text;
        MessageText.Foreground = brush;
        Live.Announce(MessageText, routine: string.Equals(color, "Dim", StringComparison.Ordinal));
    }

    private void SetBadge(string text, Brush brush)
    {
        BadgeText = text;
        BadgeBrush = brush;
        _stateWord = text is "asks" or "retrying" or "closed" or "failed" ? text : string.Empty;
        HasBadge = !ShowsAsksMark; // asking is the "!" mark, not a word
        if (_stateWord == "asks" && Window.GetWindow(this) is { } window)
        {
            BellSignal.Attention(window); // it may be behind (PLAN.md 7.2)
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
        RaiseMarks();
        AnnounceState(_stateWord);
    }

    private void ClearBadge()
    {
        BadgeText = string.Empty;
        HasBadge = false;
        _stateWord = string.Empty;
        _announcedState = string.Empty;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
        RaiseMarks();
    }

    private void RaiseMarks()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsAsksMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
    }

    /// <summary>A state transition is announced once; never per output chunk.</summary>
    private void AnnounceState(string word)
    {
        if (word == _announcedState || word is not ("asks" or "failed" or "closed" or "retrying"))
        {
            return;
        }

        _announcedState = word;
        AutomationPeer? peer = UIElementAutomationPeer.FromElement(StatusText) ?? UIElementAutomationPeer.CreatePeerForElement(StatusText);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void StartBusy()
    {
        BusyLine.Visibility = Visibility.Visible;
        SweepBusyLine(); // also when it was showing already
    }

    /// <summary>
    /// A Cylon sweep: the glowing segment runs from the line's left edge to
    /// its right edge and back, easing at each end. The width is read again
    /// whenever the line is resized: a tab not yet laid out when its connect
    /// starts (a startup or background tab) has no width then, and the
    /// window may be resized while it connects. It keeps running while a
    /// login question waits: the tab is waiting to continue. A tab that is not
    /// shown does not sweep; shown again, it starts anew.
    /// </summary>
    private void SweepBusyLine()
    {
        if (!BusyLine.IsVisible)
        {
            BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
            return;
        }

        double travel = BusyLine.ActualWidth - BusySegment.Width;
        if (!SystemParameters.ClientAreaAnimation)
        {
            BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
            BusyTransform.X = Math.Max(0, travel / 2);
            return;
        }

        if (BusyLine.ActualWidth <= 0)
        {
            // Not laid out yet: BusyLine_SizeChanged starts the sweep.
            return;
        }

        // About 0.9 s per 600 DIP each way, so a wide window does not race.
        double seconds = Math.Max(0.6, Math.Max(travel, 0) / 600 * 0.9);
        var animation = new DoubleAnimation(0, Math.Max(travel, 0), TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        BusyTransform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void BusyLine_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            SweepBusyLine();
        }
    }

    private void BusyLine_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => SweepBusyLine();

    private void StopBusy()
    {
        BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
        BusyTransform.X = -180;
        BusyLine.Visibility = Visibility.Collapsed;
    }

    private void LoadRecent()
    {
        foreach (string target in RecentTargets.Load())
        {
            _recent.Add(target);
        }
    }

    /// <summary>Not on the window's thread, which would wait for the disk at every connect.</summary>
    private async void AddRecent(string target)
    {
        RecordSavedSessionConnected();
        List<string> shown = [.. _recent];
        List<string> recent = await Task.Run(() => RecentTargets.Add(target, shown));
        string typed = TargetField.Text;
        _recent.Clear();
        foreach (string item in recent)
        {
            _recent.Add(item);
        }

        TargetField.Text = typed;
    }

    /// <summary>A saved session connected: the taskbar's Recent list has it first (PLAN.md 7).</summary>
    private void RecordSavedSessionConnected()
    {
        if (_linkedSession is { Name.Length: > 0 } savedSession && !IsOneOff)
        {
            JumpListBuilder.RecordConnected(savedSession.Name);
        }
    }

    private static string KnownHostsPath =>
        Environment.GetEnvironmentVariable("SSH_KNOWN_HOSTS") is { Length: > 0 } path
            ? path
            : Session.DefaultKnownHostsPath;

    /// <summary>
    /// The key list (PLAN.md 3.1): default, ~/.ssh/id_*, the saved sessions' keys
    /// and the files picked since the app started, each once. A refresh adds and
    /// removes single entries and keeps the chosen one.
    /// </summary>
    private void RefreshKeys() => KeyChoices.Refresh(_keys, KeyPathField.SelectedItem as string, _savedSessions);

    // ------------------------------------------------------------------ plumbing

    // The palette's own brushes (Theme.xaml), read once on the UI thread at
    // construction so a theme switch repaints them and the connect thread can
    // still read them (SetBadgeOnUi("asks", WarnBrush)).
    private Brush AccBrush { get; } = Token("Acc");
    private Brush BadBrush { get; } = Token("Bad");
    private Brush WarnBrush { get; } = Token("Warn");
    private Brush OkBrush { get; } = Token("Ok");
    private Brush DimBrush { get; } = Token("Dim");

    private static Brush Token(string key) => (Brush)Application.Current.FindResource(key);

    /// <summary>
    /// The zoom a key press asks for: 1 in, -1 out, 0 back; null for another
    /// key. Zoom in's key also works with Shift added (a US keyboard's "+"),
    /// zoom back's 0 also on the numpad.
    /// </summary>
    private static int? ZoomStep(KeyMap keys, KeyEventArgs e)
    {
        KeyChord zoomIn = keys[KeyCommand.ZoomIn];
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (keys.Matches(KeyCommand.ZoomIn, e) || keys.Matches(KeyCommand.ZoomInNumpad, e) ||
            (!zoomIn.IsNone && key == zoomIn.Key && (Keyboard.Modifiers & KeyChord.Used) == (zoomIn.Modifiers | ModifierKeys.Shift)))
        {
            return 1;
        }

        if (keys.Matches(KeyCommand.ZoomOut, e) || keys.Matches(KeyCommand.ZoomOutNumpad, e))
        {
            return -1;
        }

        KeyChord reset = keys[KeyCommand.ZoomReset];
        return keys.Matches(KeyCommand.ZoomReset, e) ||
            (reset.Key == Key.D0 && key == Key.NumPad0 && (Keyboard.Modifiers & KeyChord.Used) == reset.Modifiers)
            ? 0
            : null;
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private void SessionView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int before = KeyTracePath is null ? 0 : ScrolledBack();

        // The find bar and the paste box, their buttons too: what is typed there is not the terminal's.
        TextBox? field = FindBar.IsKeyboardFocusWithin ? FindField : PasteBox.Child is { IsKeyboardFocusWithin: true } ? PasteBoxText : null;
        if (IsConnecting && e.Key == Key.Escape && !_login.IsAsking && field is null)
        {
            e.Handled = true;
            CancelConnect();
            TraceWpfKey(e, "handled-cancel", before, ScrolledBack());
            return;
        }

        // WPF sees keys before the native terminal does; copy and paste are
        // ours (their keys are the Keyboard page's, PLAN.md 5).
        KeyMap keys = AppSettings.Current.KeyMap;
        bool copy = keys.Matches(KeyCommand.Copy, e);
        if (field is not null)
        {
            if (copy || keys.Matches(KeyCommand.Paste, e) || keys.Matches(KeyCommand.PasteAlso, e))
            {
                e.Handled = true;
                if (copy)
                {
                    field.Copy();
                }
                else
                {
                    field.Paste();
                }

                TraceWpfKey(e, "field", before, ScrolledBack());
                return;
            }
        }
        else if ((copy && _terminal is not null) ||
            ((IsConnected || _login.IsAsking) && (keys.Matches(KeyCommand.Paste, e) || keys.Matches(KeyCommand.PasteAlso, e))))
        {
            e.Handled = true;
            if (copy)
            {
                CopySelection("copy-key");
            }
            else
            {
                Paste();
            }

            TraceWpfKey(e, copy ? "handled-copy" : "handled-paste", before, ScrolledBack());
            return;
        }

        // In the terminal itself FilterTerminalMessage has the scroll keys.
        if (FindBar.IsKeyboardFocusWithin && CanScrollHistory &&
            (keys.Matches(KeyCommand.ScrollPageUp, e) || keys.Matches(KeyCommand.ScrollPageDown, e)))
        {
            e.Handled = true;
            ScrollPage(keys.Matches(KeyCommand.ScrollPageUp, e));
            TraceWpfKey(e, "handled-scroll", before, ScrolledBack());
            return;
        }

        // Font zoom, as Windows Terminal: plus, minus (numpad or main row) or
        // 0 to reset, Ctrl by default; zoom in also with Shift, for a US "+".
        // As the copy above, also when the connection has ended.
        if (_terminal is not null && ZoomStep(keys, e) is int step)
        {
            e.Handled = true;
            Zoom(step);
            TraceWpfKey(e, "handled-zoom", before, ScrolledBack());
            return;
        }

        TraceWpfKey(e, "pass", before, ScrolledBack());
    }

    private void ProtocolCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProtocolCombo is null || PortField is null || AuthCombo is null)
        {
            return;
        }

        bool rdp = FormIsRdp;
        string rdpPort = SavedSession.DefaultRdpPort.ToString(CultureInfo.InvariantCulture);
        if (rdp && PortField.Text.Trim() == "22")
        {
            PortField.Text = rdpPort;
        }
        else if (!rdp && PortField.Text.Trim() == rdpPort)
        {
            PortField.Text = "22";
        }

        if (rdp)
        {
            // RDP has one auth method; the password row must be shown.
            _sshMethod = _openingSaved ? null : AuthCombo.SelectedIndex;
            AuthCombo.SelectedIndex = (int)SavedSessionAuth.Password;
            ShowAdvanced(true);
        }
        else if (!_openingSaved && _sshMethod is { } method)
        {
            AuthCombo.SelectedIndex = method;
        }

        ApplyProtocolVisibility();
    }

    /// <summary>The method the form had when its protocol was changed to rdp: ssh gets it back.</summary>
    private int? _sshMethod;

    /// <summary>Whether the tab is a remote desktop: what it last connected as, before that what its form says.</summary>
    internal bool IsRdp => _ranRdp ?? FormIsRdp;

    /// <summary>Whether the form says RDP: what the tab connects as next (PLAN.md 3.1).</summary>
    private bool FormIsRdp => ProtocolCombo.SelectedIndex == 1;

    /// <summary>The tab runs the local program, not a connection (PLAN.md 3.15).</summary>
    internal bool IsLocal => _localTab;

    /// <summary>
    /// A shell takes input: an SSH session's or a local program (PLAN.md 3.15). An
    /// SSH tab can be connected without one (3.16).
    /// Paste and mouse reporting go to either; a local tab once lost both to
    /// an SSH-only check (the wheel scrolled the scrollback as well).
    /// </summary>
    internal bool HasShell => _session is { HasShell: true } || _local is not null;

    /// <summary>The user field's tooltip for an SSH session (PLAN.md 3.2).</summary>
    public const string SshUserHint = "the user on the server: user or DOMAIN\\user; empty: as \"if empty\" says";

    /// <summary>The user field's tooltip for an RDP session (PLAN.md 3.2, 3.13).</summary>
    public const string RdpUserHint = "user, DOMAIN\\user or user@domain; empty: asked when connecting";

    /// <summary>Which parts of the form a protocol has (PLAN.md 3.13).</summary>
    private void ApplyProtocolVisibility()
    {
        if (RdpPanel is null || AuthRow is null || TerminalRow is null || FontRow is null || SshOnlyAdvancedPanel is null || LogCheck is null || TerminalSection is null || SshOnlyNetworkRows is null)
        {
            return;
        }

        bool rdp = FormIsRdp;
        UserField.ToolTip = rdp ? RdpUserHint : SshUserHint;
        RdpPanel.Visibility = rdp ? Visibility.Visible : Visibility.Collapsed;
        AuthRow.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        TerminalSection.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        TerminalRow.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        FontRow.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        LogCheck.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        SshOnlyAdvancedPanel.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        SshOnlyNetworkRows.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        GatewayRows.Visibility = rdp ? Visibility.Visible : Visibility.Collapsed;
        ApplyAuthVisibility();
        UpdateHostKeyState();
    }

    private void AuthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeyPathField is null || PasswordField is null || MessageText is null || _openingSaved)
        {
            ApplyAuthVisibility();
            return;
        }

        _passphraseMode = false;
        PasswordField.Clear();
        ApplyAuthVisibility();
        ShowMessage(string.Empty, "Dim");
    }
}

/// <summary>
/// A Border UI Automation can see. A plain <see cref="Border"/> has no
/// automation peer, so a test (or a screen reader) could not find the ended
/// RDP tab's card by its <c>AutomationId</c> even though its children are in
/// the tree (PLAN.md 3.13).
/// </summary>
public sealed class ExposedBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
