using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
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
    /// <summary>What this tab is doing: connected, connecting, waiting and ended are all asked of it.</summary>
    private readonly TabLifecycle _life = new();
    internal enum TypedSecretKind
    {
        None,
        Password,
        Passphrase,
        ProxyPassword,
    }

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
    internal bool AsksRdpLogin => _rdpQuestions.AsksLogin;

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

    private bool _connectFromForm;
    private bool _editsSaved; // the drawer's Edit opened the form, and its Connect was not pressed

    /// <summary>The field the form is waiting for (<see cref="AskIn"/>); it keeps the focus when the tab comes back.</summary>
    private Control? _askedField;
    private string _keyPath = string.Empty;
    private const string DefaultFontItem = "default";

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

    /// <summary>The running attempt has asked the user something: it is not tried again on its own.</summary>
    private volatile bool _attemptAsked;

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

    private ForwardsGroup? _forwardsGroup;

    /// <summary>What a Duplicate leaves to the tab that has the group's forwards.</summary>
    private IReadOnlyList<PortForward> _groupForwards = [];
    private string? _saveOfferTarget;
    private ProtectedSecret? _saveOfferPassword;
    private string _passwordStateTarget = string.Empty;

    /// <summary>The session the form was filled with: whose password the state line is about.</summary>
    private SavedSession _passwordStateOf = new();

    private LoginReuse? _loginReuse;
    private LoginReuse? _pendingReuse;
    private string _font = string.Empty;
    private int _fontSize;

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

    private string _sharedWith = string.Empty;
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
        _rdpQuestions = new RdpQuestions(this);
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
                    _rdpQuestions.DeferLogin();
                }
                else
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, _rdpQuestions.ShowWaiting);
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

    public bool IsConnected => _life.Phase == TabPhase.Connected;

    /// <summary>True while a connect runs; a tab's first connect has no Edit Session….</summary>
    internal bool IsConnecting => _life.Phase == TabPhase.Connecting;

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

    private string _colourName = string.Empty;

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

    private bool _dialogSuspendedForPrompt;

    /// <summary>The X server the tab's connection asked to forward X11 to, or null.</summary>
    private X11Display? _x11Asked;

    /// <summary>The tab's connection asked SSPI to delegate the Kerberos ticket.</summary>
    private bool _delegationAsked;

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
        _rdpQuestions.Close(); // before the form goes: a connect's thread may wait for an answer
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

    /// <summary>The form's question before it replaces a live connection: it goes with the form.</summary>
    private Question? _reconnectQuestion;

    /// <summary>This tab has the keyboard, or gets it from Windows: it is active, and no other window of the app is in front.</summary>
    internal bool MayAsk => IsActive && !(Window.GetWindow(this) is { } window && AppWindows.AnotherInFront(window));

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

    private (int, int, uint, uint) _cellPixelsKey;

    /// <summary>Whether the tab's form is RDP: what it connects as next.</summary>
    public bool RecordRdp => FormIsRdp;

    /// <summary>Whether this tab's record is the local program (PLAN.md 3.15).</summary>
    public bool RecordLocal => IsLocal;

    private long _pingSentAt;
    private TimeSpan? _pingLast;
    private TimeSpan _pingLowest;
    private bool _pingLost;

    /// <summary>What the line said before a passing word, while one stands there.</summary>
    private (string Text, Brush Brush, string Full)? _underPassingWord;

    // The palette's own brushes (Theme.xaml), read once on the UI thread at
    // construction so a theme switch repaints them and the connect thread can
    // still read them (SetBadgeOnUi("asks", WarnBrush)).
    internal Brush AccBrush { get; } = Token("Acc");
    private Brush BadBrush { get; } = Token("Bad");
    internal Brush WarnBrush { get; } = Token("Warn");
    private Brush OkBrush { get; } = Token("Ok");
    private Brush DimBrush { get; } = Token("Dim");

    private static Brush Token(string key) => (Brush)Application.Current.FindResource(key);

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
