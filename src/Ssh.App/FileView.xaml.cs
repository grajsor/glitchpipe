using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>The file tab: this PC and the server side by side (PLAN.md 7.1).</summary>
public partial class FileView : UserControl, IAppTab
{
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private RemoteFiles _files;
    private FilePane _activePane;
    private bool _isActive;
    private bool _disposed;
    private bool _terminalClosed;
    private bool _reopening;
    private DateTime _retryAfter;
    private FilesState _lastState = FilesState.Connected;
    private string _pillQuestion = string.Empty;

    public FileView(SessionView terminal, RemoteFiles files)
    {
        InitializeComponent();
        Terminal = terminal;
        _files = files;
        LocalPane.Init(new LocalFiles(), local: true, "Local");
        RemotePane.Init(files, local: false, "Remote");
        LocalPane.SelectionChanged += _ => OnPaneChanged(LocalPane);
        RemotePane.SelectionChanged += _ => OnPaneChanged(RemotePane);
        LocalPane.Activated += ActivatePane;
        RemotePane.Activated += ActivatePane;
        LocalPane.Failed += message => ShowStatus(message, "Bad");
        RemotePane.Failed += message => ShowStatus(message, "Bad");
        PreviewKeyDown += OnPreviewKeyDown;
        _activePane = RemotePane;
        _watch.Tick += async (_, _) => await WatchAsync().ConfigureAwait(true);
        _watch.Start();
        Loaded += async (_, _) =>
        {
            await Task.WhenAll(
                LocalPane.GoAsync(LocalPane.Side.Home),
                RemotePane.GoAsync(RemotePane.Side.Home)).ConfigureAwait(true);
            ActivatePane(RemotePane);
        };
    }

    public SessionView Terminal { get; }

    public UIElement Element => this;

    public string TabTitle => $"files · {Terminal.TabTitle}";

    public string TabAutomationName => $"{TabTitle} tab";

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
            {
                return;
            }

            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
        }
    }

    public string PillStatus => IsActive ? "on" : "off";

    public string PillQuestion
    {
        get => _pillQuestion;
        set
        {
            _pillQuestion = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillQuestion)));
        }
    }

    public bool ShowsQuestionMark => false;

    public bool ShowsActivityMark => false;

    public bool HasBadge => false;

    public string BadgeText => string.Empty;

    public Brush BadgeBrush => Brushes.Gray;

    public string? CloseQuestion => null;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void RefreshFocus() => _activePane.FocusList();

    public void SettingsChanged()
    {
    }

    public void DisposeSession()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watch.Stop();
        _ = Task.Run(async () => await _files.DisposeAsync().ConfigureAwait(false));
    }

    /// <summary>The terminal tab this file tab was opened from has closed (PLAN.md 7.1).</summary>
    internal void TerminalClosed() => _terminalClosed = true;

    private async Task WatchAsync()
    {
        if (_disposed)
        {
            return;
        }

        FilesState state = FilesConnection.Next(
            _files.IsConnected,
            _terminalClosed,
            Terminal.IsConnected,
            string.Equals(_files.Server, Terminal.ServerIdentity, StringComparison.Ordinal));
        switch (state)
        {
            case FilesState.Connected:
                if (_lastState != FilesState.Connected)
                {
                    UpdateStatus();
                }

                break;
            case FilesState.Waiting:
                ShowStatus($"connection lost · waiting for {Terminal.TabTitle} to reconnect", "Warn");
                break;
            case FilesState.Gone:
                ShowStatus("connection lost · open Files from a connected tab", "Bad");
                break;
            case FilesState.Reopen:
                if (!_reopening && DateTime.UtcNow >= _retryAfter)
                {
                    await ReopenAsync().ConfigureAwait(true);
                }

                break;
        }

        _lastState = state;
    }

    private async Task ReopenAsync()
    {
        _reopening = true;
        try
        {
            string folder = RemotePane.Folder;
            string? refusal = null;
            RemoteFiles? files = await Task.Run(() => Terminal.OpenFiles(out refusal));
            if (files is null)
            {
                // The terminal is back but the server will not give files again:
                // ask once more in 15 s.
                _retryAfter = DateTime.UtcNow.AddSeconds(15);
                ShowStatus($"connection lost · {refusal}", "Warn");
                return;
            }

            RemoteFiles old = _files;
            _files = files;
            await old.DisposeAsync().ConfigureAwait(true);
            RemotePane.Init(files, local: false, "Remote");
            await RemotePane.GoAsync(folder).ConfigureAwait(true);
            ActivatePane(RemotePane);
            UpdateStatus();
        }
        finally
        {
            _reopening = false;
        }
    }

    private void ActivatePane(FilePane pane)
    {
        _activePane = pane;
        LocalPane.IsActive = ReferenceEquals(pane, LocalPane);
        RemotePane.IsActive = ReferenceEquals(pane, RemotePane);
    }

    private void OnPaneChanged(FilePane pane)
    {
        ActivatePane(pane);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        string status = $"connected · {_files.Name}";
        IReadOnlyList<FileEntry> selected = _activePane.Selected;
        if (selected.Count > 0)
        {
            long size = selected.Sum(entry => entry.Size);
            status += $" · {selected.Count} selected, {FileText.Size(size)}";
            if (selected.Count == 1 && selected[0].Kind == FileKind.Link && _activePane.Side is LocalFiles)
            {
                string path = Path.Combine(_activePane.Folder, selected[0].Name);
                if (new FileInfo(path).LinkTarget is { } target)
                {
                    status += $" → {target}";
                }
            }
        }

        ShowStatus(status, "Dim");
    }

    private void ShowStatus(string text, string brush)
    {
        StatusLine.Text = text;
        StatusLine.Foreground = (Brush)(TryFindResource(brush) ?? Brushes.Gray);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab)
        {
            e.Handled = true;
            ActivatePane(ReferenceEquals(_activePane, LocalPane) ? RemotePane : LocalPane);
            _activePane.FocusList();
            return;
        }

        if (e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            _ = Task.WhenAll(LocalPane.ReloadAsync(), RemotePane.ReloadAsync());
        }
    }
}
