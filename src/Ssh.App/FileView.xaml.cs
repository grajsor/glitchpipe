using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>The file tab: this PC and the server side by side (PLAN.md 7.1).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The window closes a tab through DisposeSession, which closes the queue and disposes the files off the UI thread.")]
public partial class FileView : UserControl, IAppTab, IFileDesk
{
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private RemoteFiles _files;
    private FilePane _activePane;
    private CopyQueue? _queue;
    private RemoteFiles? _queueFiles;
    private FilePane? _receivePane;
    private IReadOnlyList<string> _copiedNames = [];
    private bool _copying;
    private bool _isActive;
    private bool _consoleHadFocus;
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
        RemotePane.FolderChanged += UpdatePrompt;
        Console.Init(this, StopCopies);
        Console.Focused += () => _consoleHadFocus = true;
        Console.PaneRequested += () => _activePane?.FocusList();
        Console.CopyRequested += CopySelection;
        LocalPane.Failed += message => ShowStatus(message, "Bad");
        RemotePane.Failed += message => ShowStatus(message, "Bad");
        PreviewKeyDown += OnPreviewKeyDown;
        CopyButton.IsEnabled = true;
        CopyButton.Click += (_, _) => CopySelection();
        StopButton.Click += (_, _) => StopOrClear();
        _activePane = RemotePane;
        _watch.Tick += async (_, _) => await WatchAsync().ConfigureAwait(true);
        _watch.Start();
        Loaded += async (_, _) =>
        {
            await Task.WhenAll(
                LocalPane.GoAsync(LocalPane.Side.Home),
                RemotePane.GoAsync(RemotePane.Side.Home)).ConfigureAwait(true);
            ActivatePane(RemotePane);
            UpdatePrompt();
            RemotePane.FocusList();
            if (Window.GetWindow(this) is Window window)
            {
                window.Activated += Window_Activated;
            }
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
            if (value)
            {
                Dispatcher.InvokeAsync(RefreshFocus);
            }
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

    public bool HasBadge => _copying;

    public string BadgeText => "copying";

    public Brush BadgeBrush => _copying ? (Brush)(TryFindResource("Acc") ?? Brushes.Gray) : Brushes.Gray;

    public string? CloseQuestion => _copying ? $"stop the copy and close {TabTitle}?" : null;

    public bool IsCopying => _copying;

    LocalFiles IFileDesk.Here => (LocalFiles)LocalPane.Side;

    RemoteFiles IFileDesk.Server => _files;

    string IFileDesk.HereFolder => LocalPane.Folder;

    string IFileDesk.ServerFolder => RemotePane.Folder;

    Task<string?> IFileDesk.GoHereAsync(string folder) => OnUiAsync(() => LocalPane.GoAsync(folder));

    Task<string?> IFileDesk.GoServerAsync(string folder) => OnUiAsync(() => RemotePane.GoAsync(folder));

    Task<CopyReport> IFileDesk.CopyAsync(IReadOnlyList<CopyItem> items) => OnUiAsync(() =>
    {
        _copying = true;
        RaiseCopyState();
        return Queue().Add(items);
    });

    async Task IFileDesk.ChangedAsync(bool server)
    {
        await Dispatcher.InvokeAsync(async () =>
        {
            await (server ? RemotePane.ReloadAsync() : LocalPane.ReloadAsync()).ConfigureAwait(true);
        }).Task.Unwrap().ConfigureAwait(true);
    }

    void IFileDesk.Print(string text) => Console.Print(text);

    void IFileDesk.Clear() => Console.Clear();

    void IFileDesk.CloseTab() => Dispatcher.InvokeAsync(() => (Window.GetWindow(this) as MainWindow)?.CloseTabFromView(this));

    private async Task<T> OnUiAsync<T>(Func<Task<T>> work)
    {
        Task<T> task = await Dispatcher.InvokeAsync(work);
        return await task;
    }

    private void StopCopies() => _queue?.Stop();

    private void UpdatePrompt() => Console.Prompt = $"{_files.Name}:{RemotePane.Folder}> ";

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Back to the part that had the keyboard: a pane, or the command line.</summary>
    public void RefreshFocus()
    {
        if (!IsActive || _disposed)
        {
            return;
        }

        if (_consoleHadFocus)
        {
            Console.FocusConsole();
        }
        else
        {
            _activePane.FocusList();
        }
    }

    private void Window_Activated(object? sender, EventArgs e) => RefreshFocus();

    public void SettingsChanged()
    {
        Console.SettingsChanged();
    }

    public void DisposeSession()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watch.Stop();
        if (Window.GetWindow(this) is Window window)
        {
            window.Activated -= Window_Activated;
        }

        Console.Close();
        CopyQueue? queue = _queue;
        _queue = null;
        RemoteFiles files = _files;
        _ = Task.Run(async () =>
        {
            if (queue is not null)
            {
                await queue.CloseAsync().ConfigureAwait(false);
            }

            await files.DisposeAsync().ConfigureAwait(false);
        });
    }

    private CopyQueue Queue()
    {
        if (_queue is null || !ReferenceEquals(_queueFiles, _files))
        {
            CopyQueue? old = _queue;
            if (old is not null)
            {
                _ = Task.Run(() => old.CloseAsync());
            }

            _queue = new CopyQueue(new LocalFiles(), _files);
            _queueFiles = _files;
            _queue.Progressed += progress => Dispatcher.InvokeAsync(() => OnProgress(progress));
            _queue.Finished += report => Dispatcher.InvokeAsync(() => OnFinished(report));
        }

        return _queue;
    }

    /// <summary>F5: the active pane's selection to the other pane's folder (PLAN.md 7.1).</summary>
    private void CopySelection()
    {
        FilePane from = _activePane;
        FilePane to = ReferenceEquals(from, LocalPane) ? RemotePane : LocalPane;
        if (from.Side is LocalFiles && from.Folder.Length == 0)
        {
            ShowStatus("a drive cannot be copied", "Warn");
            return;
        }

        if (to.Side is LocalFiles && to.Folder.Length == 0)
        {
            ShowStatus("the drives cannot take a copy", "Warn");
            return;
        }

        IReadOnlyList<FileEntry> selected = from.Selected;
        if (selected.Count == 0)
        {
            ShowStatus("nothing selected", "Warn");
            return;
        }

        CopyDirection direction = from.Side is LocalFiles ? CopyDirection.ToServer : CopyDirection.ToHere;
        var items = selected.Select(entry => new CopyItem(direction, from.Folder, entry, to.Folder)).ToList();
        _receivePane = to;
        _copiedNames = [.. _copiedNames, .. selected.Select(entry => entry.Name)];
        _copying = true;
        RaiseCopyState();
        ProgressRow.Visibility = Visibility.Visible;
        StopButton.Visibility = Visibility.Visible;
        ProgressText.ToolTip = null;
        ProgressText.Text = $"copying {selected.Count}…";
        _ = Queue().Add(items);
    }

    private void OnProgress(CopyProgress progress)
    {
        ProgressRow.Visibility = Visibility.Visible;
        StopButton.Visibility = Visibility.Visible;
        string percent = progress.Total > 0
            ? $"{(progress.Done * 100 / progress.Total).ToString(System.Globalization.CultureInfo.InvariantCulture)} %"
            : string.Empty;
        double megabytes = progress.BytesPerSecond / (1024 * 1024);
        string speed = megabytes >= 1
            ? $"{megabytes.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} MB/s"
            : $"{(progress.BytesPerSecond / 1024).ToString("0", System.Globalization.CultureInfo.InvariantCulture)} KB/s";
        string left = progress.BytesPerSecond > 0 && progress.Total > progress.Done
            ? FileText.TimeLeft(TimeSpan.FromSeconds((progress.Total - progress.Done) / progress.BytesPerSecond))
            : string.Empty;
        ProgressText.Text = $"{progress.Name} → {progress.ToFolder} · {percent} · {speed} · {left}".TrimEnd(' ', '·');
    }

    private void OnFinished(CopyReport report)
    {
        _copying = false;
        RaiseCopyState();
        StopButton.Visibility = Visibility.Collapsed;
        ProgressRow.Visibility = Visibility.Visible;
        ProgressText.Text = report.Summary;
        var details = report.Skipped.Concat(report.Failed).ToList();
        string tooltip = string.Join('\n', details.Take(20).Select(problem => $"{problem.Name}: {problem.Reason}"));
        if (details.Count > 20)
        {
            tooltip += $"\nand {details.Count - 20} more";
        }

        ProgressText.ToolTip = tooltip.Length > 0 ? tooltip : null;
        _ = ReloadReceivingAsync();
    }

    private async Task ReloadReceivingAsync()
    {
        FilePane? pane = _receivePane;
        IReadOnlyList<string> names = _copiedNames;
        _receivePane = null;
        _copiedNames = [];
        await Task.WhenAll(LocalPane.ReloadAsync(), RemotePane.ReloadAsync()).ConfigureAwait(true);
        pane?.Select(names);
    }

    private void StopOrClear()
    {
        if (_copying)
        {
            _queue?.Stop();
            return;
        }

        ProgressRow.Visibility = Visibility.Collapsed;
        ProgressText.Text = string.Empty;
        ProgressText.ToolTip = null;
    }

    private void RaiseCopyState()
    {
        foreach (string name in new[] { nameof(HasBadge), nameof(BadgeText), nameof(BadgeBrush), nameof(CloseQuestion), nameof(PillStatus) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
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
            if (_disposed)
            {
                if (files is not null)
                {
                    await files.DisposeAsync().ConfigureAwait(true);
                }

                return;
            }

            if (files is null)
            {
                // The terminal is back but the server will not give files again:
                // ask once more in 15 s.
                _retryAfter = DateTime.UtcNow.AddSeconds(15);
                ShowStatus($"connection lost · {refusal}", "Warn");
                return;
            }

            RemoteFiles old = _files;
            CopyQueue? oldQueue = _queue;
            _queue = null;
            _queueFiles = null;
            _files = files;
            _ = Task.Run(async () =>
            {
                if (oldQueue is not null)
                {
                    await oldQueue.CloseAsync().ConfigureAwait(false);
                }

                await old.DisposeAsync().ConfigureAwait(false);
            });
            RemotePane.Init(files, local: false, "Remote");
            await RemotePane.GoAsync(folder).ConfigureAwait(true);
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
        _consoleHadFocus = false;
        LocalPane.IsActive = ReferenceEquals(pane, LocalPane);
        RemotePane.IsActive = ReferenceEquals(pane, RemotePane);
    }

    private void OnPaneChanged(FilePane pane)
    {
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
        bool inConsole = Console.IsKeyboardFocusWithin;
        if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            _activePane.FocusList();
            return;
        }

        if (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Console.FocusConsole();
            return;
        }

        if (e.Key == Key.F5)
        {
            e.Handled = true;
            CopySelection();
            return;
        }

        if (e.Key == Key.Escape && inConsole)
        {
            // The command line's own Escape empties its line.
            return;
        }

        if (e.Key == Key.Escape && _copying)
        {
            e.Handled = true;
            _queue?.Stop();
            return;
        }

        if (e.Key == Key.Tab && inConsole)
        {
            // Tab completes in the command line.
            return;
        }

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
