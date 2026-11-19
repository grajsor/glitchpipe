using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Ssh.App;

/// <summary>One tab: connect row, message line, terminal card and status line.</summary>
public partial class SessionView : UserControl, INotifyPropertyChanged
{
    private const string TerminalHostName = "ssh.term";
    private static Task<CoreWebView2Environment>? environmentTask;

    private readonly ObservableCollection<string> _recent = [];
    private readonly ObservableCollection<string> _keys = [];
    private readonly Lock _dataGate = new();
    private readonly Decoder _decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetDecoder();
    private readonly StringBuilder _pending = new();
    private readonly DispatcherTimer _flushTimer;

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
    private WebView2? _webView;

    public SessionView()
    {
        InitializeComponent();

        _flushTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(8),
        };
        _flushTimer.Tick += (_, _) => FlushPending();

        TargetField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(TargetField_TextChanged));
        KeyPathField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(KeyPathField_TextChanged));

        LoadRecent();
        LoadKeys();
        TargetField.ItemsSource = _recent;
        KeyPathField.ItemsSource = _keys;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Tab keys the terminal caught before xterm.js saw them.</summary>
    public event Action<string>? TabKeyPressed;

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

        if (IsConnected && _webView is not null)
        {
            _ = FocusTerminalAsync();
        }
        else
        {
            TargetField.Focus();
        }
    }

    public void DisposeSession()
    {
        _disposed = true;
        _connected = false;
        _flushTimer.Stop();
        lock (_dataGate)
        {
            _pending.Clear();
        }

        Session? session = _session;
        _session = null;
        if (session is not null)
        {
            _ = DisposeSessionAsync(session);
        }

        if (_webView is not null)
        {
            WebView2 view = _webView;
            _webView = null;
            TerminalHost.Content = null;
            try
            {
                view.Dispose();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The browser process may already be gone.
            }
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
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            _connecting = false;
            ConnectButton.IsEnabled = true;
            StopBusy();
            SetBadge("failed", BadBrush);
            ShowMessage($"terminal could not start: {ex.Message}", "Bad");
            return;
        }

        var session = new Session();
        session.DataReceived += OnSessionData;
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
            return;
        }

        _session = session;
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
        await FocusTerminalAsync();
    }

    private async Task DisconnectAsync(string reason)
    {
        Session? session = _session;
        _session = null;
        _connected = false;
        if (session is not null)
        {
            await session.DisposeAsync();
        }

        ConnectButton.Content = "Connect";
        PasswordField.Clear();
        ApplyAuthVisibility();
        SetBadge("closed", DimBrush);
        ShowMessage(string.Empty, "Dim");
        StatusText.Text = $"disconnected · {reason}";
        StatusText.Foreground = DimBrush;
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
            string text =
                $"first connection to {Session.DisplayHost(question.Host, question.Port)} · " +
                $"{question.KeyType} {question.Fingerprint} · trust and remember?";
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

    private static Task<CoreWebView2Environment> EnvironmentTask =>
        environmentTask ??= CreateEnvironmentAsync();

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ssh",
            "webview");
        Directory.CreateDirectory(folder);
        return await CoreWebView2Environment.CreateAsync(null, folder);
    }

    private async Task EnsureTerminalAsync()
    {
        if (_webView is not null)
        {
            return;
        }

        string termFolder = Path.Combine(AppContext.BaseDirectory, "term");
        if (!File.Exists(Path.Combine(termFolder, "index.html")))
        {
            throw new InvalidOperationException($"terminal files are missing from {termFolder}");
        }

        var webView = new WebView2
        {
            Visibility = Visibility.Visible,
            DefaultBackgroundColor = System.Drawing.Color.Black,
        };

        TerminalHost.Content = webView;
        TerminalHost.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;

        try
        {
            await webView.EnsureCoreWebView2Async(await EnvironmentTask);
        }
        catch
        {
            TerminalHost.Content = null;
            TerminalHost.Visibility = Visibility.Collapsed;
            EmptyText.Visibility = Visibility.Visible;
            webView.Dispose();
            throw;
        }

        CoreWebView2 core = webView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsSwipeNavigationEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = true;

        core.SetVirtualHostNameToFolderMapping(
            TerminalHostName,
            termFolder,
            CoreWebView2HostResourceAccessKind.DenyCors);

        core.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith($"https://{TerminalHostName}/", StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
            }
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.WebMessageReceived += OnWebMessageReceived;

        core.Navigate($"https://{TerminalHostName}/index.html");
        _webView = webView;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = document.RootElement;
            string type = root.TryGetProperty("t", out JsonElement t) ? t.GetString() ?? string.Empty : string.Empty;
            switch (type)
            {
                case "ready":
                    if (!SystemParameters.ClientAreaAnimation)
                    {
                        _ = SetCursorBlinkAsync(false);
                    }

                    goto case "size";
                case "size":
                    if (root.TryGetProperty("c", out JsonElement c) && c.TryGetUInt32(out uint columns) && columns > 0)
                    {
                        _columns = columns;
                    }

                    if (root.TryGetProperty("r", out JsonElement r) && r.TryGetUInt32(out uint rows) && rows > 0)
                    {
                        _rows = rows;
                    }

                    _session?.Resize(_columns, _rows);
                    if (IsConnected)
                    {
                        UpdateConnectedStatus();
                    }

                    break;

                case "in":
                    if (root.TryGetProperty("d", out JsonElement d) && d.GetString() is { Length: > 0 } text)
                    {
                        _session?.Write(Encoding.UTF8.GetBytes(text));
                    }

                    break;

                case "copy":
                    _ = CopySelectionAsync();
                    break;

                case "paste":
                    _ = PasteAsync();
                    break;

                case "tab":
                    if (root.TryGetProperty("a", out JsonElement action) && action.GetString() is { Length: > 0 } name)
                    {
                        TabKeyPressed?.Invoke(name);
                    }

                    break;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed messages: they are not part of the bridge.
        }
    }

    private async Task CopySelectionAsync()
    {
        if (_webView is null)
        {
            return;
        }

        try
        {
            string result = await _webView.ExecuteScriptAsync("window.sshGetSelection()");
            string? selection = JsonSerializer.Deserialize<string>(result);
            if (!string.IsNullOrEmpty(selection))
            {
                Clipboard.SetText(selection);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Clipboard access can fail while another process owns it.
        }
    }

    private async Task PasteAsync()
    {
        if (_webView is null || !Clipboard.ContainsText())
        {
            return;
        }

        string text = Clipboard.GetText();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            string json = JsonSerializer.Serialize(text);
            await _webView.ExecuteScriptAsync($"window.sshPaste({json})");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Clipboard access can fail while another process owns it.
        }
    }

    private async Task SetCursorBlinkAsync(bool on)
    {
        if (_webView is null)
        {
            return;
        }

        try
        {
            await _webView.ExecuteScriptAsync($"window.sshSetCursorBlink({(on ? "true" : "false")})");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The page may not be ready yet.
        }
    }

    private async Task FocusTerminalAsync()
    {
        if (_webView is null)
        {
            return;
        }

        _webView.Focus();
        try
        {
            await _webView.ExecuteScriptAsync("window.sshFocus()");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The page may not be ready yet.
        }
    }

    // ------------------------------------------------------------------- bytes

    private void OnSessionData(byte[] data)
    {
        if (_disposed)
        {
            return;
        }

        lock (_dataGate)
        {
            char[] buffer = new char[data.Length + 4];
            int count = _decoder.GetChars(data, 0, data.Length, buffer, 0);
            _pending.Append(buffer, 0, count);
        }

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!_flushTimer.IsEnabled)
                {
                    _flushTimer.Start();
                }
            });
        }
        catch (InvalidOperationException)
        {
            // The tab is closing.
        }
    }

    private void FlushPending()
    {
        if (_disposed)
        {
            _flushTimer.Stop();
            lock (_dataGate)
            {
                _pending.Clear();
            }

            return;
        }

        string? text = null;
        lock (_dataGate)
        {
            if (_pending.Length > 0)
            {
                text = _pending.ToString();
                _pending.Clear();
            }
        }

        if (text is not null)
        {
            CoreWebView2? core = _webView?.CoreWebView2;
            if (core is null)
            {
                lock (_dataGate)
                {
                    _pending.Insert(0, text);
                }

                return;
            }

            try
            {
                core.PostWebMessageAsString(text);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.Runtime.InteropServices.COMException)
            {
                // The browser went away between the check and the post.
                return;
            }

            TextDisplayed?.Invoke(text);
        }

        bool empty;
        lock (_dataGate)
        {
            empty = _pending.Length == 0;
        }

        if (empty)
        {
            _flushTimer.Stop();
        }
    }

    /// <summary>Test hook: the text just handed to xterm.js.</summary>
    internal event Action<string>? TextDisplayed;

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
            _connected = false;
            if (session is not null)
            {
                _ = DisposeSessionAsync(session);
            }

            ConnectButton.Content = "Connect";
            SetBadge("closed", DimBrush);
            StatusText.Text = $"disconnected · {reason}";
            StatusText.Foreground = reason.Contains("closed", StringComparison.OrdinalIgnoreCase)
                ? DimBrush
                : BadBrush;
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
        try
        {
            if (!File.Exists(RecentPath))
            {
                return;
            }

            foreach (string target in JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RecentPath)) ?? [])
            {
                if (!string.IsNullOrWhiteSpace(target))
                {
                    _recent.Add(target);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _recent.Clear();
        }
    }

    private void AddRecent(string target)
    {
        for (int i = _recent.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_recent[i], target, StringComparison.OrdinalIgnoreCase))
            {
                _recent.RemoveAt(i);
            }
        }

        _recent.Insert(0, target);
        while (_recent.Count > 20)
        {
            _recent.RemoveAt(_recent.Count - 1);
        }

        try
        {
            string directory = Path.GetDirectoryName(RecentPath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(RecentPath, JsonSerializer.Serialize(_recent));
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
