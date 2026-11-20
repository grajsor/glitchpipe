using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>One tab: connect row, message line, terminal card and status line.</summary>
public partial class SessionView : UserControl, INotifyPropertyChanged
{
    private readonly ObservableCollection<string> _recent = [];
    private readonly ObservableCollection<string> _keys = [];
    private readonly ObservableCollection<SavedSession> _savedSessions = [];
    private readonly SavedSessionStore _savedStore = new();
    private SavedSession? _saveOriginal;
    private bool _savedReadOnly;

    // Output goes from the session straight into the native control; it parses
    // synchronously on the session's reader thread, which is the backpressure.
    private readonly TerminalBridge _bridge = new();

    private string _tabTitle = "new";
    private string _badgeText = string.Empty;
    private Brush _badgeBrush = Brushes.Gray;
    private bool _hasBadge;
    private bool _isActive;
    private bool _connected;
    private bool _connecting;
    private bool _passphraseMode;
    private bool _disposed;
    private string _keyPath = string.Empty;
    private uint _columns = 120;
    private uint _rows = 40;

    private Session? _session;
    private TerminalControl? _terminal;
    private HwndHost? _terminalHost;
    private IntPtr _terminalHwnd;
    private ThreadMessageEventHandler? _mouseFilter;

    // Mouse state for the terminal window (UI thread only).
    private int _buttonsDown;
    private (int Column, int Row) _lastMotionCell = (-1, -1);
    private bool _selectionGesture;
    private bool _stripShift;
    private int _gestureClicks;
    private int _lastDownTime;
    private IntPtr _lastDownPoint;
    private IntPtr _gestureStart;

    public SessionView()
    {
        InitializeComponent();

        _bridge.Resized += OnTerminalResized;

        TargetField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(TargetField_TextChanged));
        KeyPathField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(KeyPathField_TextChanged));

        LoadRecent();
        LoadKeys();
        TargetField.ItemsSource = _recent;
        KeyPathField.ItemsSource = _keys;
        SavedSessionsList.ItemsSource = _savedSessions;
        ShowSavedSessions();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string TabTitle
    {
        get => _tabTitle;
        private set
        {
            if (Set(ref _tabTitle, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TabAutomationName)));
            }
        }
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
        set => Set(ref _isActive, value);
    }

    public bool IsConnected => _connected;

    public string Target => TargetField.Text;

    public string TabAutomationName => $"{TabTitle} tab";

    public void SetTarget(string target)
    {
        TargetField.Text = target;
        TargetPlaceholder.Visibility = Visibility.Collapsed;
    }

    public void FocusTarget()
    {
        TargetField.Focus();
    }

    public void RefreshFocus()
    {
        if (!IsActive)
        {
            return;
        }

        if (IsConnected && _terminal is not null)
        {
            FocusTerminal();
        }
        else
        {
            if (!_connecting && SavedSessionEditor.Visibility != Visibility.Visible)
            {
                LoadSavedSessions();
            }

            TargetField.Focus();
        }
    }

    // ------------------------------------------------------------- saved sessions

    private void ShowSavedSessions()
    {
        if (IsConnected || _connecting)
        {
            return;
        }

        TerminalSurface.Background = (Brush)FindResource("Panel");
        SavedSessionsPanel.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Visible;
        TerminalHost.Visibility = Visibility.Collapsed;
        LoadSavedSessions();
    }

    private void ShowTerminalSurface()
    {
        SavedSessionsPanel.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        TerminalHost.Visibility = Visibility.Visible;
        TerminalSurface.Background = Brushes.Black;
    }

    private void LoadSavedSessions()
    {
        SavedSessionLoadResult result = _savedStore.Load();
        _savedSessions.Clear();
        foreach (SavedSession session in result.Sessions)
        {
            _savedSessions.Add(session);
        }

        _savedReadOnly = result.Error is not null;
        bool error = _savedReadOnly;
        SavedSessionsList.Visibility = !error && _savedSessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedSessionsEmpty.Visibility = !error && _savedSessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedSessionsError.Text = result.Error is null ? string.Empty : $"saved sessions could not be read · {result.Error}";
        SavedSessionsError.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        SaveSessionButton.IsEnabled = !_savedReadOnly;
        SaveAsNewButton.IsEnabled = !_savedReadOnly;
        HideSavedEditor();
    }

    private void SavedSessionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedSessionsList.SelectedItem is SavedSession session)
        {
            ApplySavedSession(session);
            SaveSessionButton.Content = $"Update {session.Name}";
            SaveAsNewButton.Visibility = Visibility.Visible;
        }
        else
        {
            SaveSessionButton.Content = "Save current connection";
            SaveAsNewButton.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplySavedSession(SavedSession session)
    {
        _passphraseMode = false;
        PasswordField.Clear();
        TargetField.Text = session.Target;
        AuthCombo.SelectedIndex = session.Auth == SavedSessionAuth.Key ? 0 : 1;
        KeyPathField.Text = session.KeyPath;
        _keyPath = session.KeyPath;
        ApplyAuthVisibility();
    }

    private void SaveSessionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_savedReadOnly)
        {
            return;
        }

        SavedSession? selected = SavedSessionsList.SelectedItem as SavedSession;
        string name = selected?.Name ?? UniqueName(SuggestedName(TargetField.Text));
        if (!TryReadCurrentSession(name, out _, out string error))
        {
            ShowSavedSessionsError(error);
            return;
        }

        ShowSavedEditor(name, selected);
    }

    private void SaveAsNewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_savedReadOnly)
        {
            return;
        }

        string name = UniqueName(SuggestedName(TargetField.Text));
        if (!TryReadCurrentSession(name, out _, out string error))
        {
            ShowSavedSessionsError(error);
            return;
        }

        ShowSavedEditor(name, original: null);
    }

    private void ShowSavedEditor(string name, SavedSession? original)
    {
        _saveOriginal = original;
        SavedSessionsError.Visibility = Visibility.Collapsed;
        SavedSessionNameField.Text = name;
        SavedSessionEditor.Visibility = Visibility.Visible;
        SaveSessionButton.IsEnabled = false;
        SaveAsNewButton.IsEnabled = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            SavedSessionNameField.Focus();
            SavedSessionNameField.SelectAll();
        });
    }

    private void HideSavedEditor()
    {
        SavedSessionEditor.Visibility = Visibility.Collapsed;
        _saveOriginal = null;
        SaveSessionButton.IsEnabled = !_savedReadOnly;
        SaveAsNewButton.IsEnabled = !_savedReadOnly;
    }

    private void SavedSessionCancel_Click(object sender, RoutedEventArgs e)
    {
        HideSavedEditor();
        SavedSessionsError.Visibility = Visibility.Collapsed;
    }

    private void SavedSessionConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_savedReadOnly)
        {
            return;
        }

        string name = SavedSessionNameField.Text.Trim();
        if (!TryReadCurrentSession(name, out SavedSession session, out string error))
        {
            ShowSavedSessionsError(error);
            return;
        }

        var sessions = _savedSessions.ToList();
        int index = _saveOriginal is null ? -1 : sessions.IndexOf(_saveOriginal);
        if (index >= 0)
        {
            sessions[index] = session;
        }
        else
        {
            sessions.Add(session);
        }

        if (sessions.Where((_, i) => i != (index >= 0 ? index : sessions.Count - 1))
            .Any(other => string.Equals(other.Name, session.Name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowSavedSessionsError($"a saved session named '{session.Name}' already exists");
            return;
        }

        try
        {
            _savedStore.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowSavedSessionsError($"saved sessions could not be written · {ex.Message}");
            return;
        }

        _savedSessions.Clear();
        foreach (SavedSession saved in sessions)
        {
            _savedSessions.Add(saved);
        }

        HideSavedEditor();
        SavedSessionsList.SelectedItem = _savedSessions.FirstOrDefault(
            item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase));
        SavedSessionsList.Visibility = _savedSessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedSessionsEmpty.Visibility = _savedSessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedSessionsError.Visibility = Visibility.Collapsed;
        ShowMessage($"saved session {session.Name}", "Dim");
    }

    private void SavedSessionConnect_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SavedSession session)
        {
            return;
        }

        ApplySavedSession(session);
        SavedSessionsList.SelectedItem = session;
        _ = ConnectAsync();
    }

    private void SavedSessionEdit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SavedSession session)
        {
            return;
        }

        ApplySavedSession(session);
        SavedSessionsList.SelectedItem = session;
        ShowSavedEditor(session.Name, session);
    }

    private void SavedSessionDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SavedSession session)
        {
            return;
        }

        DeleteSavedSession(session);
    }

    private void DeleteSavedSession(SavedSession session)
    {
        Window? owner = Window.GetWindow(this);
        MessageBoxResult answer = owner is null
            ? MessageBox.Show(
                $"delete saved session {session.Name}?",
                "ssh",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No)
            : MessageBox.Show(
                owner,
                $"delete saved session {session.Name}?",
                "ssh",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var sessions = _savedSessions.Where(item => !ReferenceEquals(item, session)).ToList();
        try
        {
            _savedStore.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowSavedSessionsError($"saved sessions could not be written · {ex.Message}");
            return;
        }

        _savedSessions.Remove(session);
        if (_saveOriginal is not null && ReferenceEquals(_saveOriginal, session))
        {
            HideSavedEditor();
        }

        SavedSessionsList.Visibility = _savedSessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedSessionsEmpty.Visibility = _savedSessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedSessionsError.Visibility = Visibility.Collapsed;
        ShowMessage($"deleted saved session {session.Name}", "Dim");
    }

    private void SavedSessionsList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is Button)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ConnectSelectedSaved();
        }
        else if (e.Key == Key.E && SavedSessionsList.SelectedItem is SavedSession session)
        {
            e.Handled = true;
            ApplySavedSession(session);
            ShowSavedEditor(session.Name, session);
        }
        else if (e.Key == Key.Delete && SavedSessionsList.SelectedItem is SavedSession doomed)
        {
            e.Handled = true;
            DeleteSavedSession(doomed);
        }
    }

    private void SavedSessionsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        ConnectSelectedSaved();
    }

    private void ConnectSelectedSaved()
    {
        if (SavedSessionsList.SelectedItem is not SavedSession session)
        {
            return;
        }

        ApplySavedSession(session);
        _ = ConnectAsync();
    }

    private bool TryReadCurrentSession(string name, out SavedSession session, out string error)
    {
        SavedSessionAuth auth = AuthCombo.SelectedIndex == 1 ? SavedSessionAuth.Password : SavedSessionAuth.Key;
        string keyPath = auth == SavedSessionAuth.Key
            ? (KeyPathField.Text.Trim() is { Length: > 0 } typed ? typed : _keyPath)
            : string.Empty;
        session = new SavedSession
        {
            Name = name,
            Target = TargetField.Text,
            Auth = auth,
            KeyPath = keyPath,
        };
        return SavedSession.TryValidate(session, out error);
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
            name = target.Trim();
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

    private void ShowSavedSessionsError(string error)
    {
        SavedSessionsError.Text = error;
        SavedSessionsError.Visibility = Visibility.Visible;
    }

    private static T? FindAncestor<T>(DependencyObject? current)
        where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    public void DisposeSession()
    {        _disposed = true;
        _connected = false;
        _bridge.Session = null;
        if (_mouseFilter is not null)
        {
            ComponentDispatcher.ThreadFilterMessage -= _mouseFilter;
            _mouseFilter = null;
        }

        Session? session = _session;
        _session = null;
        if (session is not null)
        {
            _ = DisposeSessionAsync(session);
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
        if (IsConnected)
        {
            await DisconnectAsync("disconnected by user");
            return;
        }

        await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        if (_connecting)
        {
            return;
        }

        string target = TargetField.Text.Trim();
        if (target.Length == 0)
        {
            ShowMessage("target is empty", "Bad");
            TargetField.Focus();
            return;
        }

        AuthRequest auth;
        if (_passphraseMode)
        {
            if (PasswordField.Password.Length == 0)
            {
                ShowMessage("key is encrypted — enter passphrase", "Warn");
                PasswordField.Focus();
                return;
            }

            auth = new AuthRequest
            {
                Kind = AuthKind.Key,
                KeyPath = _keyPath,
                Passphrase = PasswordField.Password,
            };
        }
        else if (AuthCombo.SelectedIndex == 1)
        {
            if (PasswordField.Password.Length == 0)
            {
                ShowMessage("password is empty", "Warn");
                PasswordField.Focus();
                return;
            }

            auth = new AuthRequest
            {
                Kind = AuthKind.Password,
                Password = PasswordField.Password,
            };
        }
        else
        {
            string keyPath = KeyPathField.Text.Trim();
            if (keyPath.Length == 0)
            {
                ShowMessage("no key file selected", "Warn");
                KeyPathField.Focus();
                return;
            }

            _keyPath = keyPath;
            auth = new AuthRequest
            {
                Kind = AuthKind.Key,
                KeyPath = keyPath,
            };
        }

        ShowTerminalSurface();
        _connecting = true;
        ConnectButton.IsEnabled = false;
        SetBadge("connecting", AccBrush);
        ShowMessage(string.Empty, "Dim");
        StatusText.Text = $"connecting to {target}";
        StatusText.Foreground = DimBrush;
        StartBusy();

        try
        {
            await EnsureTerminalAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or COMException or TimeoutException)
        {
            _connecting = false;
            ConnectButton.IsEnabled = true;
            StopBusy();
            SetBadge("failed", BadBrush);
            ShowMessage($"terminal could not start: {ex.Message}", "Bad");
            ShowSavedSessions();
            return;
        }

        var session = new Session();
        session.DataReceived += _bridge.Output;
        session.Closed += OnSessionClosed;

        try
        {
            await session.ConnectAsync(
                target,
                auth,
                _columns,
                _rows,
                KnownHostsPath,
                AskHostKey);

            if (_disposed)
            {
                await session.DisposeAsync();
                return;
            }
        }
        catch (SshConnectException ex)
        {
            await session.DisposeAsync();
            _connecting = false;
            StopBusy();
            ConnectButton.IsEnabled = true;

            if (auth.Kind == AuthKind.Key && ex.Message == "key is encrypted — enter passphrase")
            {
                EnterPassphraseMode();
                ShowMessage(ex.Message, "Warn");
                ClearBadge();
            }
            else
            {
                SetBadge("failed", BadBrush);
                ShowMessage(ex.Message, "Bad");
                StatusText.Text = "not connected";
                StatusText.Foreground = DimBrush;
            }

            ShowSavedSessions();
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            await session.DisposeAsync();
            _connecting = false;
            StopBusy();
            ConnectButton.IsEnabled = true;
            SetBadge("failed", BadBrush);
            ShowMessage(ex.Message, "Bad");
            ShowSavedSessions();
            return;
        }

        _session = session;
        _bridge.Session = session;
        _connected = true;
        _connecting = false;
        StopBusy();
        ConnectButton.IsEnabled = true;
        ConnectButton.Content = "Disconnect";
        PasswordField.Clear();
        _passphraseMode = false;
        ApplyAuthVisibility();
        TabTitle = $"{session.User}@{session.Host}";
        ClearBadge();
        ShowMessage(string.Empty, "Dim");
        AddRecent(target);
        UpdateConnectedStatus();
        FocusTerminal();
    }

    private async Task DisconnectAsync(string reason)
    {
        Session? session = _session;
        _session = null;
        _bridge.Session = null;
        _connected = false;
        if (session is not null)
        {
            await session.DisposeAsync();
        }

        ResetTerminalModes();
        ConnectButton.Content = "Connect";
        PasswordField.Clear();
        ApplyAuthVisibility();
        SetBadge("closed", DimBrush);
        ShowMessage(string.Empty, "Dim");
        StatusText.Text = $"disconnected · {reason}";
        StatusText.Foreground = DimBrush;
        ShowSavedSessions();
        TargetField.Focus();
    }

    private bool AskHostKey(HostKeyQuestion question)
    {
        if (_disposed)
        {
            return false;
        }

        bool accepted = false;
        Dispatcher.Invoke(() =>
        {
            Window? owner = Window.GetWindow(this);
            string display = Session.DisplayHost(question.Host, question.Port);
            string text = question.OtherKnownTypes.Count == 0
                ? $"first connection to {display} · {question.KeyType} {question.Fingerprint} · trust and remember?"
                : $"known_hosts has {string.Join(", ", question.OtherKnownTypes)} for {display}, " +
                  $"but the server sent a new {question.KeyType} key {question.Fingerprint}. " +
                  "This is expected only if the server's keys were changed on purpose · trust and remember?";
            MessageBoxResult result = owner is null
                ? MessageBox.Show(text, "ssh", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(owner, text, "ssh", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            accepted = result == MessageBoxResult.Yes;
            question.Accept = accepted;
        });
        return accepted;
    }

    private void EnterPassphraseMode()
    {
        _passphraseMode = true;
        PasswordField.Clear();
        ApplyAuthVisibility();
        PasswordField.Focus();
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
        if (KeyPathField is null || PasswordField is null || AuthCombo is null)
        {
            return;
        }

        if (_passphraseMode)
        {
            KeyPathField.Visibility = Visibility.Collapsed;
            KeyPlaceholder.Visibility = Visibility.Collapsed;
            PasswordField.Visibility = Visibility.Visible;
            return;
        }

        bool password = AuthCombo.SelectedIndex == 1;
        KeyPathField.Visibility = password ? Visibility.Collapsed : Visibility.Visible;
        PasswordField.Visibility = password ? Visibility.Visible : Visibility.Collapsed;
        KeyPlaceholder.Visibility =
            !password && string.IsNullOrEmpty(KeyPathField.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    // --------------------------------------------------------------- terminal

    /// <summary>
    /// Creates the native terminal (the Windows Terminal control) for this tab
    /// and waits for its first layout, so the shell opens at the real grid size.
    /// </summary>
    private async Task EnsureTerminalAsync()
    {
        if (_terminal is not null)
        {
            return;
        }

        var terminal = new TerminalControl();
        TerminalHost.Content = terminal;
        TerminalHost.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;

        if (!terminal.IsLoaded)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs e) => loaded.TrySetResult();
            terminal.Loaded += OnLoaded;
            try
            {
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally
            {
                terminal.Loaded -= OnLoaded;
            }
        }

        // DESIGNGUIDE: Cascadia Mono at 13 px (10 pt); colours are real ANSI.
        terminal.SetTheme(MakeTheme(), "Cascadia Mono", 10, Colors.Black);
        terminal.Connection = _bridge;
        _bridge.Show(CursorStyleSequence);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);

        _terminal = terminal;
        _terminalHost = FindHwndHost(terminal);
        _terminalHwnd = _terminalHost?.Handle ?? IntPtr.Zero;
        _columns = (uint)Math.Max(terminal.Columns, 1);
        _rows = (uint)Math.Max(terminal.Rows, 1);
        if (_terminalHwnd != IntPtr.Zero)
        {
            _mouseFilter = FilterTerminalMessage;
            ComponentDispatcher.ThreadFilterMessage += _mouseFilter;
        }
    }

    /// <summary>The standard xterm ANSI palette (PLAN.md section 4), not design tokens.</summary>
    private static TerminalTheme MakeTheme() => new()
    {
        DefaultBackground = Rgb(0x000000),
        DefaultForeground = Rgb(0xE5E5E5),
        DefaultSelectionBackground = Rgb(0x264F78),
        // Reduced motion: no blinking cursor when Windows animations are off.
        CursorStyle = SystemParameters.ClientAreaAnimation ? CursorStyle.BlinkingBlock : CursorStyle.SteadyBlock,
        ColorTable =
        [
            Rgb(0x000000), Rgb(0xCD0000), Rgb(0x00CD00), Rgb(0xCDCD00), Rgb(0x0000EE), Rgb(0xCD00CD), Rgb(0x00CDCD), Rgb(0xE5E5E5),
            Rgb(0x7F7F7F), Rgb(0xFF0000), Rgb(0x00FF00), Rgb(0xFFFF00), Rgb(0x5C5CFF), Rgb(0xFF00FF), Rgb(0x00FFFF), Rgb(0xFFFFFF),
        ],
    };

    /// <summary>
    /// DECSCUSR for the cursor this machine wants: the control blinks whatever
    /// the theme says, so reduced motion (Windows animation effects off) asks
    /// for a steady block the VT way. A program may still change it.
    /// </summary>
    private static string CursorStyleSequence => SystemParameters.ClientAreaAnimation ? "\u001b[1 q" : "\u001b[2 q";

    /// <summary>0xRRGGBB as a Win32 COLORREF (0x00BBGGRR).</summary>
    private static uint Rgb(int rgb) => (uint)(((rgb >> 16) & 0xFF) | (rgb & 0xFF00) | ((rgb & 0xFF) << 16));

    private static HwndHost? FindHwndHost(DependencyObject root)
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

    private void OnTerminalResized(uint columns, uint rows)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnTerminalResized(columns, rows));
            return;
        }

        _columns = Math.Max(columns, 1);
        _rows = Math.Max(rows, 1);
        _session?.Resize(_columns, _rows);
        if (IsConnected)
        {
            UpdateConnectedStatus();
        }
    }

    private void TerminalFailed(string reason)
    {
        SetBadge("failed", BadBrush);
        ShowMessage($"{reason} · close this tab and open a new one", "Bad");
    }

    private void FocusTerminal()
    {
        if (_terminal is null)
        {
            return;
        }

        _terminal.Focus();
        if (_terminalHwnd != IntPtr.Zero)
        {
            _ = SetFocus(_terminalHwnd);
        }
    }

    /// <summary>Copies the selection (the control clears it as it hands it over).</summary>
    private void CopySelection()
    {
        string? text = _terminal?.GetSelectedText();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            // Another process holds the clipboard; the selection is simply not copied.
        }
    }

    /// <summary>
    /// Pastes the clipboard as typed input, inside bracketed-paste markers when
    /// the program asked for them (the native control's own paste does not).
    /// </summary>
    private void Paste()
    {
        if (_session is null)
        {
            return;
        }

        string text;
        try
        {
            if (!Clipboard.ContainsText())
            {
                return;
            }

            text = Clipboard.GetText();
        }
        catch (ExternalException)
        {
            return;
        }

        if (text.Length == 0)
        {
            return;
        }

        // Match Windows Terminal's paste filter: drop C0/C1 controls (which
        // includes every escape character), fold LF to CR, then bracket the
        // whole payload when the program asked for bracketed paste. With ESC
        // gone, pasted text cannot forge an end-of-paste marker.
        _bridge.Send(PasteFilter.ForTerminal(text, _bridge.Modes.BracketedPaste));
    }

    /// <summary>
    /// Sees every input message for the terminal window before the native
    /// control does (it runs in WPF's message loop). The control renders and
    /// selects but neither reports the mouse to programs nor brackets pastes,
    /// so those are done here:
    /// <list type="bullet">
    /// <item>a program that enabled mouse reporting gets the events (Shift
    /// bypasses it to select, as in xterm);</item>
    /// <item>right-click and the native paste shortcuts paste through
    /// <see cref="Paste"/> instead of the control's unfiltered paste;</item>
    /// <item>double-click and Shift+double-click copy the word, Shift+drag
    /// copies a fresh selection (never an extension of an earlier one).</item>
    /// </list>
    /// </summary>
    private void FilterTerminalMessage(ref MSG msg, ref bool handled)
    {
        if (handled || msg.hwnd != _terminalHwnd)
        {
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
            // The native control also handles Shift+Insert and Ctrl+Shift+V;
            // send those through the filtered app paste instead.
            if (IsConnected && IsPasteShortcut((int)(long)msg.wParam))
            {
                handled = true;
                Paste();
            }

            return;
        }

        if (msg.message < WmMouseMove || msg.message > WmMouseWheel)
        {
            return;
        }

        int keys = (int)((long)msg.wParam & 0xFFFF);
        bool shift = (keys & MkShift) != 0;
        MouseTracking tracking = _bridge.Modes.Mouse;
        if (tracking != MouseTracking.None && _session is not null && !shift && !_selectionGesture)
        {
            handled = true;
            ReportMouse(msg, keys, tracking);
            return;
        }

        switch (msg.message)
        {
            case WmRButtonDown or WmRButtonDblClk:
                handled = true;
                FocusTerminal();
                return;

            case WmRButtonUp:
                handled = true;
                Paste();
                return;

            case WmLButtonDown or WmLButtonDblClk:
                _gestureClicks = CountClicks(msg);
                _gestureStart = msg.lParam;
                if (shift)
                {
                    _selectionGesture = true;
                    // Without mouse reporting the control reads Shift as
                    // "extend the earlier selection": hand it a plain click so
                    // the selection starts fresh at the pointer. With mouse
                    // reporting on, Shift is what makes the control select at
                    // all, so it stays.
                    _stripShift = tracking == MouseTracking.None;
                    StripShift(ref msg, keys);
                }

                return;

            case WmMouseMove:
                if (_selectionGesture)
                {
                    StripShift(ref msg, keys);
                }

                return;

            case WmLButtonUp:
                bool copy = _gestureClicks >= 2 || (_selectionGesture && Distance(msg.lParam, _gestureStart) > 3);
                if (_selectionGesture)
                {
                    StripShift(ref msg, keys);
                    _selectionGesture = false;
                }

                if (copy)
                {
                    // After the control has finished the selection.
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, CopySelection);
                }

                return;
        }
    }

    private static bool IsPasteShortcut(int virtualKey)
    {
        ModifierKeys modifiers = Keyboard.Modifiers;
        return (virtualKey == VkInsert && modifiers == ModifierKeys.Shift) ||
            (virtualKey == VkV && modifiers == (ModifierKeys.Control | ModifierKeys.Shift));
    }

    private void StripShift(ref MSG msg, int keys)
    {
        if (_stripShift)
        {
            msg.wParam = (IntPtr)(keys & ~MkShift);
        }
    }

    private int CountClicks(MSG msg)
    {
        int clicks = msg.message == WmLButtonDblClk ||
            (unchecked(msg.time - _lastDownTime) <= GetDoubleClickTime() && Distance(msg.lParam, _lastDownPoint) <= 4)
            ? _gestureClicks + 1
            : 1;
        _lastDownTime = msg.time;
        _lastDownPoint = msg.lParam;
        return clicks;
    }

    private void ReportMouse(MSG msg, int keys, MouseTracking tracking)
    {
        bool control = (keys & MkControl) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        (int column, int row) = CellAt(msg);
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
                    int wheel = (short)(((long)msg.wParam >> 16) & 0xFFFF) > 0 ? MouseReport.WheelUp : MouseReport.WheelDown;
                    report = MouseReport.Encode(wheel, false, false, column, row, alt, control, sgr);
                }

                break;
        }

        _lastMotionCell = (column, row);
        if (report is not null)
        {
            _bridge.Send(report);
        }
    }

    private static int ButtonOf(int message) => message switch
    {
        WmLButtonDown or WmLButtonUp or WmLButtonDblClk => MouseReport.Left,
        WmMButtonDown or WmMButtonUp or WmMButtonDblClk => MouseReport.Middle,
        _ => MouseReport.Right,
    };

    /// <summary>The zero-based cell under the pointer, clamped to the grid.</summary>
    private (int Column, int Row) CellAt(MSG msg)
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
        return (Math.Clamp(point.X * columns / width, 0, columns - 1), Math.Clamp(point.Y * rows / height, 0, rows - 1));
    }

    private static int Distance(IntPtr a, IntPtr b)
    {
        int ax = (short)((long)a & 0xFFFF), ay = (short)(((long)a >> 16) & 0xFFFF);
        int bx = (short)((long)b & 0xFFFF), by = (short)(((long)b >> 16) & 0xFFFF);
        return Math.Abs(ax - bx) + Math.Abs(ay - by);
    }

    private const int WmKeyDown = 0x100;
    private const int WmSysKeyDown = 0x104;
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
    private const int MkShift = 0x4;
    private const int MkControl = 0x8;
    private const int VkInsert = 0x2D;
    private const int VkV = 0x56;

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

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern int GetDoubleClickTime();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    /// <summary>
    /// A program that was full-screen when the connection ended never undoes its
    /// modes. Leave them with the connection: back to the normal screen (where
    /// the scrollback is), no mouse reporting or bracketed paste, cursor shown.
    /// </summary>
    private void ResetTerminalModes()
    {
        // Alternate screens (1049/1047/47), mouse reporting and encodings
        // (1000/1002/1003/1005/1006/1015/1016), focus reporting (1004),
        // bracketed paste (2004), application cursor keys (1), cursor shown
        // (25), full scroll region, ASCII charset, default colours.
        _bridge.Show(
            "\u001b[?1049l\u001b[?1047l\u001b[?47l" +
            "\u001b[?1000l\u001b[?1002l\u001b[?1003l\u001b[?1005l\u001b[?1006l\u001b[?1015l\u001b[?1016l" +
            "\u001b[?1004l\u001b[?2004l\u001b[?1l\u001b[?25h\u001b[r\u001b(B\u001b[0m" + CursorStyleSequence);
    }

    // ------------------------------------------------------------------- state

    private void OnSessionClosed(string reason)
    {
        if (_disposed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (_disposed)
            {
                return;
            }

            Session? session = _session;
            _session = null;
            _bridge.Session = null;
            _connected = false;
            if (session is not null)
            {
                _ = DisposeSessionAsync(session);
            }

            ResetTerminalModes();
            ConnectButton.Content = "Connect";
            SetBadge("closed", DimBrush);
            StatusText.Text = $"disconnected · {reason}";
            StatusText.Foreground = reason.Contains("closed", StringComparison.OrdinalIgnoreCase)
                ? DimBrush
                : BadBrush;
            ShowSavedSessions();
            TargetField.Focus();
        });
    }

    private void UpdateConnectedStatus()
    {
        if (_session is not { } session)
        {
            return;
        }

        string hostKey = string.IsNullOrEmpty(session.HostKeyAlgorithm) ? "host key" : session.HostKeyAlgorithm;
        StatusText.Text =
            $"connected · {session.KeyExchangeAlgorithm} · {session.CipherAlgorithm} · " +
            $"{hostKey} {session.HostKeyFingerprint} · {_columns}×{_rows}";
        StatusText.Foreground = DimBrush;
    }

    private void ShowMessage(string text, string color)
    {
        MessageText.Text = text;
        MessageText.Foreground = color switch
        {
            "Bad" => BadBrush,
            "Warn" => WarnBrush,
            "Ok" => OkBrush,
            _ => DimBrush,
        };
    }

    private void SetBadge(string text, Brush brush)
    {
        BadgeText = text;
        BadgeBrush = brush;
        HasBadge = true;
    }

    private void ClearBadge()
    {
        BadgeText = string.Empty;
        HasBadge = false;
    }

    private void StartBusy()
    {
        BusyLine.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
        {
            double end = Math.Max(BusyLine.ActualWidth, 400);
            var animation = new DoubleAnimation(-180, end, TimeSpan.FromSeconds(1.1))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            BusyTransform.BeginAnimation(TranslateTransform.XProperty, animation);
        }
        else
        {
            BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
            BusyTransform.X = 0;
        }
    }

    private void StopBusy()
    {
        BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
        BusyTransform.X = -180;
        BusyLine.Visibility = Visibility.Collapsed;
    }

    private void LoadRecent()
    {
        foreach (string target in ReadRecentFile())
        {
            _recent.Add(target);
        }
    }

    private static List<string> ReadRecentFile()
    {
        try
        {
            return File.Exists(RecentPath)
                ? [.. (JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RecentPath)) ?? [])
                    .Where(target => !string.IsNullOrWhiteSpace(target))]
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void AddRecent(string target)
    {
        // Other tabs write the same file: start from what is on disk, not from
        // this tab's copy, or each tab would drop the others' targets.
        List<string> recent = ReadRecentFile();
        _ = recent.RemoveAll(item => string.Equals(item, target, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, target);
        if (recent.Count > 20)
        {
            recent.RemoveRange(20, recent.Count - 20);
        }

        string typed = TargetField.Text;
        _recent.Clear();
        foreach (string item in recent)
        {
            _recent.Add(item);
        }

        TargetField.Text = typed;

        try
        {
            string directory = Path.GetDirectoryName(RecentPath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(RecentPath, JsonSerializer.Serialize(recent));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A recent-target list is a convenience, never a connect blocker.
        }
    }

    private static string KnownHostsPath =>
        Environment.GetEnvironmentVariable("SSH_KNOWN_HOSTS") is { Length: > 0 } path
            ? path
            : Session.DefaultKnownHostsPath;

    private static string RecentPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ssh",
        "recent.json");

    private void LoadKeys()
    {
        try
        {
            string sshFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".ssh");
            if (!Directory.Exists(sshFolder))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(sshFolder, "id_*"))
            {
                if (file.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _keys.Add($"~/.ssh/{Path.GetFileName(file)}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _keys.Clear();
        }
    }

    // ------------------------------------------------------------------ plumbing

    private static readonly Brush AccBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6E, 0xA8, 0xFE)));
    private static readonly Brush BadBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x6B, 0x73)));
    private static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE3, 0xB3, 0x41)));
    private static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x4C, 0xC3, 0x8A)));
    private static readonly Brush DimBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA3)));

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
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

    private async void SessionView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // WPF sees keys before the native terminal does; these two are ours.
        if (IsConnected && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key is Key.C or Key.V)
        {
            e.Handled = true;
            if (e.Key == Key.C)
            {
                CopySelection();
            }
            else
            {
                Paste();
            }

            return;
        }

        if (e.Key != Key.Enter || IsConnected || _connecting || Keyboard.FocusedElement is Button)
        {
            return;
        }

        if (AuthCombo.IsDropDownOpen || TargetField.IsDropDownOpen || KeyPathField.IsDropDownOpen)
        {
            return;
        }

        e.Handled = true;
        await ConnectAsync();
    }

    private void TargetField_TextChanged(object sender, TextChangedEventArgs e)
    {
        TargetPlaceholder.Visibility = string.IsNullOrEmpty(TargetField.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void KeyPathField_TextChanged(object sender, TextChangedEventArgs e)
    {
        KeyPlaceholder.Visibility =
            !_passphraseMode && string.IsNullOrEmpty(KeyPathField.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AuthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeyPathField is null || PasswordField is null || MessageText is null)
        {
            return;
        }

        _passphraseMode = false;
        PasswordField.Clear();
        ApplyAuthVisibility();
        ShowMessage(string.Empty, "Dim");
    }
}
