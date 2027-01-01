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

/// <summary>
/// What the user sent in a tab, for the other tabs that get it too. KeyRecords are keys as Windows' console has them
/// (mode 9001).
/// </summary>
public enum InputKind
{
    Text,
    KeyRecords,
    Paste,
}

/// <summary>
/// What a duplicated SSH tab needs for its first connect, encrypted in memory (PLAN.md 7). Each tab disposes its own
/// copy.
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

    /// <summary>The receiver owns the copy, so disposing one tab never empties another's.</summary>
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
    /// Gives this tab's typed secrets to one attempt's login and its jump host when their addresses still match; true
    /// when the login's password was given.
    /// </summary>
    internal bool GiveTo(string target, AuthRequest auth, JumpHost? jump)
    {
        bool gavePassword = false;
        if (string.Equals(Target, target, StringComparison.OrdinalIgnoreCase))
        {
            if (Passphrase?.Reveal() is { Length: > 0 } passphrase && auth.Kind == AuthKind.Key &&
                string.IsNullOrEmpty(auth.Passphrase)) // one typed since wins
            {
                auth.Passphrase = passphrase;
            }

            if (Password?.Reveal() is { Length: > 0 } password && auth.Kind is AuthKind.Key or AuthKind.Password &&
                string.IsNullOrEmpty(auth.Password))
            {
                auth.Password = password;
                gavePassword = true;
            }
        }

        if (jump is not null &&
            JumpTarget is { Length: > 0 } jumpTarget &&
            string.Equals(jumpTarget, jump.Target, StringComparison.OrdinalIgnoreCase))
        {
            // A duplicate reuses the jump host's typed secret too.
            if (JumpPassphrase?.Reveal() is { Length: > 0 } jumpPassphrase && jump.Auth.Kind == AuthKind.Key)
            {
                jump.Auth.Passphrase = jumpPassphrase;
            }

            if (JumpPassword?.Reveal() is { Length: > 0 } jumpPassword && jump.Auth.Kind == AuthKind.Password)
            {
                jump.Auth.Password = jumpPassword;
            }
        }

        return gavePassword;
    }

    /// <summary>
    /// Copies one secret for a Duplicate. Null if the original tab closed and disposed it meanwhile, and then the copy
    /// asks.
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
/// Mouse messages the app posts itself, such as PostPick's double-click. Overlays ignore them, so a gesture in flight
/// cannot close what it opened. A real mouse message clears the list.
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

    /// <summary>The loaded sessions the lists show. They are not refilled for an unchanged file.</summary>
    private SavedSessionLoadResult? _shownSaved;
    private bool _savedReadOnly;
    private string _savedError = string.Empty;

    // Output goes straight to the native control. It parses on the session's reader thread, and that is the
    // backpressure.
    private readonly TerminalBridge _bridge = new();
    private readonly LoginPrompt _login;

    // The next title is shown only after this delay (TakeTitle).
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
    /// <summary>The one place to ask whether the tab is connected, connecting, waiting or ended.</summary>
    private readonly TabLifecycle _life = new();
    internal enum TypedSecretKind
    {
        None,
        Password,
        Passphrase,
        ProxyPassword,
    }

    private ConnectCancel? _connectCancel;
    private bool _passphraseMode;
    private string _passphraseChoice = string.Empty; // the key the list showed when its passphrase was asked
    private ModalDialog? _dialog;

    /// <summary>The window that owns the form's dialog. Set it before a pending view is shown.</summary>
    internal Window? OwnerWindow { get; set; }

    /// <summary>The form is in its modal dialog, not in the tab.</summary>
    internal bool IsFormShown => _dialog is not null;

    /// <summary>The tab is closed, and anything given to it now would never be released.</summary>
    internal bool IsClosed => _life.Phase == TabPhase.Closed;

    /// <summary>The saved session a new tab is about to open, else empty (PLAN.md 7.2).</summary>
    internal string OpeningSession { get; set; } = string.Empty;

    /// <summary>The record of a restored Duplicate that still waits for its original.</summary>
    internal LastTab? WaitsAs { get; set; }

    /// <summary>This tab's RDP login dialog is open or waiting for its turn.</summary>
    internal bool AsksRdpLogin => _rdpQuestions.AsksLogin;

    /// <summary>A login question waits in the terminal; a paste answers it.</summary>
    internal bool AsksInTerminal => _login.IsAsking;

    /// <summary>The tab's <c>open in its own window</c> setting (PLAN.md 7.2).</summary>
    internal bool WantsOwnWindow => _own.Form.OwnWindow;

    /// <summary>The form's dialog is hidden while a header question has the window.</summary>
    internal bool IsFormSuspended => _dialog is { IsSuspended: true };

    /// <summary>The dialog was closed with Escape, × or Cancel. The owner decides what that means.</summary>
    internal event Action? FormCancelled;

    /// <summary>The pending form's Connect. The owner makes the tab and then calls <see cref="StartConnectAsync"/>.</summary>
    internal event Action? ConnectRequested;

    /// <summary>The pending form was saved and closed, and no tab was made.</summary>
    internal event Action? SavedPending;

    /// <summary>The form is not yet a tab.</summary>
    internal bool IsPending { get; set; }

    /// <summary>The tab has had a live session, so Cancel does not discard it.</summary>
    internal bool HasConnected { get; private set; }

    private bool _connectFromForm;
    private bool _editsSaved; // the drawer's Edit opened the form, and Connect was not pressed

    /// <summary>The field the form waits for (<see cref="AskIn"/>). It gets the focus again when the tab comes back.</summary>
    private Control? _askedField;
    private string _keyPath = string.Empty;
    private const string DefaultFontItem = "default";

    private DispatcherTimer? _retryTimer;

    // The status line's latency is measured for every connected SSH tab (PLAN.md 3.1).
    private DispatcherTimer? _latencyTimer;
    private readonly DispatcherTimer _findTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    // The find matches follow the text while the bar is open (FollowFind).
    private readonly DispatcherTimer _findFollowTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _findTextChanged;
    private long _findFollowed;
    private TimeSpan _findFollowCost;
    private readonly DispatcherTimer _linkTipTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _passingTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(5) };
    private bool _findOpen;
    private bool _findForward; // Enter goes the way of the last arrow

    // Marking with the keyboard (MarkText). A program can end it in the control, and the control does not say so.
    private readonly DispatcherTimer _markingTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _marking;
    private int _markingEndedBy; // the key that ended it, which may still be held
    private bool _linkPressSwallowed;
    private bool _takingPasteBoxFocus;
    private HwndSource? _pasteBoxSource;

    // The windows that have the Deactivated handlers. In DisposeSession, Window.GetWindow(this) is already null, and a
    // handler left behind keeps the view alive.
    private Window? _pasteBoxWindow;
    private Window? _linkTipWindow;
    private (int Column, int Row)? _hoverCell;
    private HoveredLink _hoverLink;
    private bool _hoverOpenable;
    private string? _hoverTipAddress;
    private IntPtr _hoverPoint;

    /// <summary>The waits and attempts since the loss (PLAN.md 3.7). It is not clock time, which runs on while the PC sleeps.</summary>
    private TimeSpan _retrySpent;
    private int _retryAttempt;

    /// <summary>A <see cref="Stopwatch"/> time. A connection that is soon lost again keeps the retry count.</summary>
    private long _connectedAt;

    /// <summary>Whatever ends or reconnects the tab announces it itself, so <see cref="EndWithoutDialog"/> adds no terminal line.</summary>
    private bool _endSaid;
    private TypedSecretKind _typedSecret;

    /// <summary>Why the shell that the running connect had just opened ended. Null if it did not.</summary>
    private string? _closedInConnect;

    /// <summary>What is still asked for once the status line's Save has saved the password.</summary>
    private TypedSecretKind _typedOnceSaved;

    /// <summary>
    /// Logins whose saved password was refused, by target, with <see cref="SavedPasswords.Writes"/> at that time, jump
    /// hosts and the RD Gateway included. The tab asks until a saved one works or a password is saved. Also written on
    /// the connect thread.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _refusedSaved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Logins where the connection was lost right after the saved password was sent or a key was refused. Twice in a
    /// row counts as refused.
    /// </summary>
    private readonly HashSet<string> _lostAtLogin = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The attempt asked the user something, so it is not retried by itself.</summary>
    private volatile bool _attemptAsked;

    private SshConnectException? _retryFailure;

    /// <summary>
    /// Why the last connect was refused, when <c>allow older algorithms</c> would fix it. The form then opens at that
    /// box. Else empty.
    /// </summary>
    private string _olderRefusal = string.Empty;

    /// <summary>
    /// What the form held after the app filled it, with later changes by the app. Save writes only what differs from it
    /// (PLAN.md 3.1).
    /// </summary>
    private SavedSession _formFilled = new();

    /// <summary>The same without the app's user and method. If the user sets one of them, even to the same value, it is an edit.</summary>
    private SavedSession _formLogin = new();

    /// <summary>
    /// For the settings from <see cref="DuplicateSettings"/>: what their form was filled with, and whose the forwards
    /// are.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SavedSession, CopiedTab> s_copied = [];

    private sealed record CopiedTab(SavedSession Filled, SavedSession Login, ForwardsGroup Group);

    private ForwardsGroup? _forwardsGroup;

    /// <summary>The forwards a Duplicate leaves to the tab that has the group's.</summary>
    private IReadOnlyList<PortForward> _groupForwards = [];
    private string? _saveOfferTarget;
    private ProtectedSecret? _saveOfferPassword;
    private string _passwordStateTarget = string.Empty;

    /// <summary>The session the state line's password is about.</summary>
    private SavedSession _passwordStateOf = new();

    private LoginReuse? _loginReuse;
    private LoginReuse? _pendingReuse;
    private string _font = string.Empty;
    private int _fontSize;

    /// <summary>Points added by Ctrl+plus/minus and Ctrl+wheel. Per tab, and never saved.</summary>
    private int _zoom;
    private (string Family, int Size) _appliedFont;
    private ColorScheme _appliedScheme;
    private uint _columns = 120;
    private uint _rows = 40;
    private SavedSession? _linkedSession;
    private List<PortForward>? _tabForwards;

    /// <summary>
    /// The forwards saved in a connected tab's form, with later changes from the card. The tab uses them once the
    /// connection ends (PLAN.md 3.5).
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

    /// <summary>It is 1 while a bell item is queued for this tab.</summary>
    private int _bellPending;
    private string _logFailure = string.Empty;

    /// <summary>The server tried to set the clipboard and was refused (PLAN.md 6).</summary>
    private bool _clipboardBlocked;
    private bool _logWanted;
    private bool _relayingPaste;
    private bool _leftOut;
    private bool _leftOutByApp;
    private bool _receivesInput;
    private bool _showsInputToggle;
    private int _inputToTabs;
    private string _terminalType = TerminalTypes.Default;
    private bool _openingSaved;

    private Session? _session;

    /// <summary>The local program running in this tab, if any (PLAN.md 3.15).</summary>
    private LocalShell? _local;

    /// <summary>The tab was made for the drawer's local entry and runs the local program (PLAN.md 3.15).</summary>
    private bool _localTab;

    /// <summary>The shell's first output, so AFTER LOGIN can wait for the prompt (PLAN.md 3.4).</summary>
    private TaskCompletionSource? _firstOutput;

    /// <summary>What the next shell types after login.</summary>
    private string _loginCommands = string.Empty;

    /// <summary>A new shell or a closed tab cancels the AFTER LOGIN sequence.</summary>
    private CancellationTokenSource? _loginCommandsRun;

    private string _sharedWith = string.Empty;
    /// <summary>The session wants agent forwarding. The status line warns about the result.</summary>
    private bool _agentWanted;
    private TerminalControl? _terminal;
    private HwndHost? _terminalHost;
    private IntPtr _terminalHwnd;
    private IDisposable? _scrollChangedSubscription;

    /// <summary>
    /// An <see cref="UpdateScrollHelp"/> is waiting, so a burst of scroll changes queues only one. It reads the latest
    /// position.
    /// </summary>
    private bool _scrollHelpQueued;
    private ThreadMessageEventHandler? _mouseFilter;

    // The Shift+click messages the app makes. Only these pass through untouched.
    private readonly Queue<(int Message, IntPtr WParam, IntPtr LParam)> _pickMessages = new();
    private DispatcherTimer? _singleShiftClick;
    private bool _gestureDragged;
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
            bool picked = TargetField.SelectedItem is not null; // typing selects nothing, as the list has no text search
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
            // Picking the current method again raises no SelectionChanged.
            method.PreviewMouseLeftButtonUp += (_, _) => MethodIsTheUsers();
        }

        KeyPathField.ItemsSource = _keys;
        KeyPathField.DropDownOpened += (_, _) => RefreshKeys();
        KeyChoices.WatchNewKey(KeyPathField, OpenNewKey);
        KeyPathField.SelectionChanged += (_, _) =>
        {
            if (_passphraseMode && ChosenKey(KeyPathField) != _passphraseChoice)
            {
                LeavePassphraseMode(); // the passphrase was for the old key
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

    /// <summary>The saved session or target changed, so tabs.json should be updated.</summary>
    public event Action? RecordChanged;

    /// <summary>This tab was pressed while its group did not have the keyboard.</summary>
    internal event Action? KeyboardWanted;

    /// <summary>Edit Session… on a local tab: the window opens the program's box (PLAN.md 3.15).</summary>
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

                // A watched tab raises no activity mark. After it is left, new output marks it (PLAN.md 6 "Output
                // path").
                ResetActivity();

                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillLook)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
            }
        }
    }

    /// <summary>
    /// The front tab of its group, so it is on screen (PLAN.md 7). Showing it clears its marks. Once it is behind, new
    /// output marks it, with or without the keyboard.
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

    /// <summary>A tab's first connect has no Edit Session….</summary>
    internal bool IsConnecting => _life.Phase == TabPhase.Connecting;

    /// <summary>Runs the action on the UI thread for the connect thread. If the app is closing, the connect thread goes on.</summary>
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

    /// <summary>A bad command-line target shows in this tab's form.</summary>
    internal void ShowStartupError(string text) => EndWithoutDialog(text);

    private string _colourName = string.Empty;

    /// <summary>
    /// The tab moved to another window, so its forms and questions follow (OwnerWindow). The paste box and link tip
    /// leave the old window.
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

        // The tab still waits for a password. This is deferred, as a tab never shown is not laid out yet.
        if (_askedField is { } asked && !IsConnecting)
        {
            AskIn(asked);
        }
    }

    private bool _dialogSuspendedForPrompt;

    /// <summary>The X server that the connection asked to forward X11 to, or null.</summary>
    private X11Display? _x11Asked;

    /// <summary>The connection asked SSPI to delegate the Kerberos ticket.</summary>
    private bool _delegationAsked;

    public void DisposeSession()
    {
        _life.Closed();
        LeaveAgentQuestions();
        _ = _forwardsGroup?.Copies.Remove(this);

        // The animation is stopped, as a Forever clock keeps the whole view alive and rendering.
        StopBusy();
        _passingTimer.Stop();
        _findFollowTimer.Stop();
        _markingTimer.Stop();
        PasteBox.IsOpen = false;
        DetachPasteBoxWindow();
        // A closed tab writes no more AFTER LOGIN lines (PLAN.md 3.4).
        _loginCommandsRun?.Cancel();
        _loginCommandsRun = null;
        _loginReuse?.Dispose();
        _loginReuse = null;
        _pendingReuse?.Dispose();
        _pendingReuse = null;
        _rdpQuestions.Close(); // done first, as a connect thread may wait for an answer
        HideForm();
        ForgetRdpPendingSave();
        ForgetRdpGatewayLogin();

        // The reader thread must stop delivering first. The network teardown runs in the background, and a tab closed
        // mid-flood fed a destroyed terminal and ended the app.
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

        // Cancel() would run the rest of the connect on this thread, including closing a jump host's connection.
        _connectCancel?.End();
        _connectCancel = null;
        CancelConnectButton.Visibility = Visibility.Collapsed;
        StopReconnect();
        _titleTimer.Stop();
        ResetActivity();

        // The log's own thread writes the rest and the stopped line, and App.OnExit waits for it.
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

        // The tunnel goes first, then the control, and then its host.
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

        // The network teardown may block on the channel-close timeout, so the tab does not wait for it.
        Task gone = session is null ? Task.CompletedTask : DisposeSessionAsync(session);
        if (_forwardsGroup is { } group && ReferenceEquals(group.Owner, this))
        {
            group.Owner = null;
            group.Left = new LeftForwards(_tabForwards ?? [], _forwardsBaseline, _forwardsBaselineSet, gone);
            WatchAction(HandForwardsOnAsync(group), "taking over the forwards");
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
            // A closing tab does not need the reason.
        }
    }

    /// <summary>The question asked before the form replaces a live connection. It goes away with the form.</summary>
    private Question? _reconnectQuestion;

    /// <summary>The tab is active and no other window of the app is in front.</summary>
    internal bool MayAsk => IsActive && !(Window.GetWindow(this) is { } window && AppWindows.AnotherInFront(window));

    /// <summary>The form is a dialog, and a card would wait behind it: while it is open, its message line says it.</summary>
    private void WatchAction(Task work, string what) => Faults.Watch(work, report =>
    {
        if (IsFormShown)
        {
            ShowMessage($"{what} did not work, because of {Faults.Words(report)}", "Bad");
        }
        else
        {
            AppWindows.Holding(this)?.ShowFault($"{TabTitle}: {what}", report, this);
        }
    });

    private (int, int, uint, uint) _cellPixelsKey;

    /// <summary>Whether the tab connects as RDP next.</summary>
    public bool RecordRdp => _own.Form.Protocol == SessionProtocol.Rdp;

    /// <summary>Whether the record is the local program (PLAN.md 3.15).</summary>
    public bool RecordLocal => IsLocal;

    private long _pingSentAt;
    private TimeSpan? _pingLast;
    private TimeSpan _pingLowest;
    private bool _pingLost;

    /// <summary>The line that was there before a passing word.</summary>
    private (string Text, Brush Brush, string Full)? _underPassingWord;

    // The brushes from Theme.xaml are read once on the UI thread. A theme switch repaints them, and the connect thread
    // can use them.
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

    /// <summary>The SSH login method from before the switch to RDP, which SSH gets back.</summary>
    private int? _sshMethod;

    /// <summary>What the tab last connected as, else what its record says.</summary>
    internal bool IsRdp => _ranRdp ?? _own.Form.Protocol == SessionProtocol.Rdp;

    /// <summary>What the tab connects as next (PLAN.md 3.1).</summary>
    private bool FormIsRdp => ProtocolCombo.SelectedIndex == 1;

    /// <summary>The tab runs the local program, not a connection (PLAN.md 3.15).</summary>
    internal bool IsLocal => _localTab;

    /// <summary>
    /// An SSH tab can be connected without a shell (PLAN.md 3.15, 3.16). Paste and mouse reporting use this, as an
    /// SSH-only check would break local tabs.
    /// </summary>
    internal bool HasShell => _session is { HasShell: true } || _local is not null;
}

/// <summary>
/// A Border that UI Automation can see. A plain <see cref="Border"/> has no automation peer, so the ended RDP card
/// could not be found by its <c>AutomationId</c> (PLAN.md 3.13).
/// </summary>
public sealed class ExposedBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
