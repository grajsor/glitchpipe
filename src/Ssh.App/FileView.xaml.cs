using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>The file tab: this PC and the server side by side (PLAN.md 7.1).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The window closes a tab through DisposeSession, which closes the queue and disposes the files off the UI thread.")]
public partial class FileView : UserControl, IAppTab, IFileDesk
{
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly LocalFiles _local = new();
    private readonly Dictionary<(FilePane Pane, bool Local), string> _remembered = [];
    private readonly Dictionary<(FilePane Pane, string Root), string> _driveFolders = [];
    private readonly Dictionary<FilePane, SideSwitch> _sideSwitches = [];
    private FilePane? _lastLocalPane;
    private FilePane? _lastServerPane;
    private IFileSide? _nameSide;
    private string? _promptShown;
    private RemoteFiles _files;
    private FilePane _activePane;
    private CopyQueue? _queue;
    private RemoteFiles? _queueFiles;

    // The uploads a dropped connection cut, kept across a reconnect's new queue (PLAN.md 7.1).
    private readonly ContinuedUploads _continued = new();
    private ServerEdits? _edits;
    private (string Text, string Brush)? _editStatus;
    private string _editSelection = string.Empty;

    /// <summary>What the line says of a lost connection, and its colour; null while there is a connection, and until the loss is seen.</summary>
    private (string Words, string Brush)? _lost;

    /// <summary>F8's question, answered or not: the next F8 asks anew in its place.</summary>
    private Question? _deleteAsked;

    private bool _copying;
    private bool _readingRow;
    private readonly List<ServerDrag> _drags = [];

    /// <summary>Dropped files that are read from the program they were in, before they are copied; null when none are.</summary>
    private VirtualDrop? _virtualDrop;

    /// <summary>Files move that are not in the queue: to Explorer, or out of another program.</summary>
    private bool HasDrag => _drags.Count > 0 || _virtualDrop is not null;

    private FileWork _work = FileWork.Copy;

    /// <summary>The folder the running copy downloads into, when it downloads into this PC (vetting G-6).</summary>
    private string? _copyTargetFolder;

    /// <summary>True while this tab's copy writes into <paramref name="folder"/>.</summary>
    public bool CopyingInto(string folder) =>
        _copying && _copyTargetFolder is { } target && string.Equals(target, folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder of small files reports thousands of times a second; the line is redrawn at most ten (vetting F-2).</summary>
    private static readonly TimeSpan ProgressPaintInterval = TimeSpan.FromMilliseconds(100);

    private DateTime _lastProgressPaint;

    /// <summary>The last report the paint gate held back; painted when its 100 ms end, so a finished file shows 100 % (vetting R3-8).</summary>
    private CopyProgress? _heldProgress;

    private DispatcherTimer? _heldPaint;

    /// <summary>An edit's transfer shows only once it has run this long: a quick save moves nothing (PLAN.md 7.1).</summary>
    private static readonly TimeSpan EditShownAfter = TimeSpan.FromMilliseconds(500);

    /// <summary>An edit's transfer that is not old enough to show; painted when it is, unless it ends first.</summary>
    private CopyProgress? _youngEdit;

    private DispatcherTimer? _youngEditPaint;

    /// <summary>Says the work on the row once more, with why it does not go on.</summary>
    private Action<string>? _workWaits;

    /// <summary>Shows the work that was asked for while the one before it was stopping, once that has ended.</summary>
    private Action? _workNext;

    /// <summary>The row shows an edit's transfer: when that ends the row goes, or shows <see cref="_result"/> again.</summary>
    private bool _editRow;

    /// <summary>Shows the last result again; null once its × was pressed or the next copy began.</summary>
    private Action? _result;

    /// <summary>The copy that the connection cut, with the <see cref="_result"/> that tells of it (<see cref="GoesOn"/>).</summary>
    private (Action Result, CopyReport Report)? _cut;

    /// <summary>What goes on by itself when the files are back: only while the row still has that result.</summary>
    private CopyReport? GoesOn => _cut is { } cut && ReferenceEquals(cut.Result, _result) ? cut.Report : null;

    /// <summary>The whole percentage the badge says; null while the share is not known.</summary>
    private int? _percent;

    /// <summary>The notices just took height from the panes (<see cref="KeepCursorInSight"/>).</summary>
    private bool _noticesGrew;

    /// <summary>The row each pane's keyboard was on last: its cursor.</summary>
    private readonly Dictionary<FilePane, FilePane.FileRow> _cursors = [];

    private int _asks;

    /// <summary>The not-saved row is there (PLAN.md 7.1).</summary>
    private bool _notSaved;
    private TaskCompletionSource _active = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _isActive;

    private bool _isShown;
    private bool _consoleHadFocus;
    private bool _disposed;
    private bool _terminalClosed;
    private bool _reopening;
    private DateTime _retryAfter;
    private FilesState _lastState = FilesState.Connected;
    private string _failedStatus = string.Empty;
    private string _pillQuestion = string.Empty;
    private bool _naming;
    private bool _shownBefore;

    /// <summary>The day the panes' changed times are said for.</summary>
    private DateTime _day = DateTime.Now.Date;
    private bool _loadedOnce;
    private NameMode _nameMode;
    private FilePane? _namePane;
    private string _nameFolder = string.Empty;
    private FileEntry? _nameEntry;
    private ModalDialog? _copyDialog;
    private CopyDialogPage? _copyDialogPage;
    private CopyRequest? _copyRequest;
    private bool _copyDialogClosed;

    private sealed record CopyRequest(
        bool FromLocal,
        string FromFolder,
        bool ToLocal,
        string ToFolder,
        IReadOnlyList<FileEntry> Entries,
        FileWork Work,
        string PathAtOpen);

    private sealed class SideSwitch
    {
        public int Version;
    }

    private enum NameMode
    {
        Rename,
        NewFolder,
        NewFile,
    }

    public FileView(SessionView terminal, RemoteFiles files)
    {
        InitializeComponent();
        InitDivider();
        InitCompare();
        Terminal = terminal;
        Terminal.PropertyChanged += Terminal_PropertyChanged;
        _files = files;
        LeftPane.RemoteName = files.Name;
        RightPane.RemoteName = files.Name;
        LeftPane.Init(_local, local: true, "Local");
        RightPane.Init(files, local: false, "Remote");
        LeftPane.Owner = this;
        RightPane.Owner = this;
        LeftPane.RowsDropped += DropRows;
        RightPane.RowsDropped += DropRows;
        LeftPane.DropTaken += PutAwayMessage;
        RightPane.DropTaken += PutAwayMessage;
        LeftPane.PathsDropped += DropPaths;
        RightPane.PathsDropped += DropPaths;
        LeftPane.VirtualDropped += DropVirtual;
        RightPane.VirtualDropped += DropVirtual;
        LeftPane.SideRequested += (pane, remote) => _ = SwitchSideAsync(pane, remote);
        RightPane.SideRequested += (pane, remote) => _ = SwitchSideAsync(pane, remote);
        LeftPane.DriveRequested += (pane, root) => _ = OpenDriveAsync(pane, root);
        RightPane.DriveRequested += (pane, root) => _ = OpenDriveAsync(pane, root);
        LeftPane.SelectionChanged += _ => OnPaneChanged(LeftPane);
        RightPane.SelectionChanged += _ => OnPaneChanged(RightPane);
        LeftPane.RightUsed += OnRightUsed;
        RightPane.RightUsed += OnRightUsed;
        LeftPane.Activated += OnPaneActivated;
        RightPane.Activated += OnPaneActivated;
        LeftPane.DraggedOut += OnDraggedOut;
        RightPane.DraggedOut += OnDraggedOut;
        LeftPane.DragListing += OnDragListing;
        RightPane.DragListing += OnDragListing;
        LeftPane.FileOpened += (pane, entry, noFolder) => _ = ViewOpenedAsync(pane, entry, noFolder);
        RightPane.FileOpened += (pane, entry, noFolder) => _ = ViewOpenedAsync(pane, entry, noFolder);
        LeftPane.KeyRequested += RunKey;
        RightPane.KeyRequested += RunKey;
        LeftPane.RowRequested += RunKey;
        RightPane.RowRequested += RunKey;
        LeftPane.MenuClosed += () => _closingKeyHeld = true;
        RightPane.MenuClosed += () => _closingKeyHeld = true;
        LeftPane.FolderChanged += () => OnPaneFolderChanged(LeftPane);
        RightPane.FolderChanged += () => OnPaneFolderChanged(RightPane);
        Console.Init(this, StopCopies, () => Terminal.TerminalScheme);
        Console.Focused += () => _consoleHadFocus = true;
        Console.PaneRequested += () => _activePane?.FocusRowInSight();
        Console.PaneKey += RunKey;
        Console.ClipboardHeld += OnClipboardHeld;
        _heldTimer.Tick += (_, _) => EndHeld();
        LeftPane.Failed += ShowFailed;
        RightPane.Failed += ShowFailed;
        LeftPane.Warned += message => ShowStatus(message, "Warn");
        RightPane.Warned += message => ShowStatus(message, "Warn");
        LeftPane.LateChanged += SayOpening;
        RightPane.LateChanged += SayOpening;
        LeftPane.StarClicked += OpenFavourites;
        RightPane.StarClicked += OpenFavourites;
        InitFavourites();
        LeftPane.FolderCounted += OnFolderCounted;
        RightPane.FolderCounted += OnFolderCounted;
        PreviewKeyDown += OnPreviewKeyDown;
        RenameButton.Click += (_, _) => RunKey(KeyCommand.FileRename);
        ViewButton.Click += (_, _) => RunKey(KeyCommand.FileView);
        EditButton.Click += (_, _) => RunKey(KeyCommand.FileEdit);
        CopyButton.Click += (_, _) => RunKey(KeyCommand.FileCopy);
        MoveButton.Click += (_, _) => RunKey(KeyCommand.FileMove);
        NewFolderButton.Click += (_, _) => RunKey(KeyCommand.FileNewFolder);
        DeleteButton.Click += (_, _) => RunKey(KeyCommand.FileDelete);
        ShowKeys();

        // The key row is as wide as the tab. Not bound to the bar's width: a
        // bar wider than the tab is laid out at its own width, so the row
        // would never go on two rows once its keys made it wide.
        SizeChanged += (_, e) =>
        {
            KeyRow.Width = NameRow.Width = Math.Max(0, e.NewSize.Width - KeyBar.Margin.Left - KeyBar.Margin.Right);

            // Beside a long name there is still room to type the new one.
            NameLabel.MaxWidth = Math.Min(300, NameRow.Width / 2);
        };
        NameField.KeyDown += NameField_KeyDown;
        NameField.LostKeyboardFocus += NameField_LostKeyboardFocus;

        // From a question or a menu the keyboard may go elsewhere, and not back to the name.
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (_naming && !ReferenceEquals(e.NewFocus, NameField) && !FilePane.ComesBack(NameField, e))
            {
                CancelName(focus: false);
            }

            LeftPane.LeaveFields(e);
            RightPane.LeaveFields(e);
        }), handledEventsToo: true);
        StatusLine.SizeChanged += (_, _) => ShowWholeLine();
        FindBar.Attach(Viewer);
        FindBar.OpenChanged += () => ViewerKeys.Visibility = FindBar.IsOpen ? Visibility.Collapsed : Visibility.Visible;
        CopyRow.CloseRequested += StopOrClear;
        CopyRow.RetryRequested += TryAgain;
        NotSaved.RetryRequested += () => _ = RetryFailedSavesAsync();
        NotSaved.CloseRequested += () => _edits?.DismissFailed();
        foreach (FilePane pane in new[] { LeftPane, RightPane })
        {
            pane.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
            {
                if (e.NewFocus is ListViewItem { DataContext: FilePane.FileRow row })
                {
                    _cursors[pane] = row;
                }
            }), handledEventsToo: true);
            pane.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) => KeepCursorInSight(pane, e)));
        }

        _activePane = RightPane;
        _watch.Tick += async (_, _) => await WatchAsync().ConfigureAwait(true);
        _watch.Start();
        Loaded += async (_, _) =>
        {
            if (!_loadedOnce)
            {
                _loadedOnce = true;

                // Each is in its home folder already: read again, so that why one did not open is still said when the other has come.
                await Task.WhenAll(LeftPane.ReloadAsync(), RightPane.ReloadAsync()).ConfigureAwait(true);
                ActivatePane(RightPane);
                UpdatePrompt();
                if (SelectionShown && !LeftPane.HasShown && LeftPane.LastFailure is { } reason)
                {
                    // The right one was slow, and `opening …` took the line.
                    ShowFailed($"{LeftPane.Folder}: {reason}");
                }

                // The folders came when they did: not from the drawer, say, or a path typed meanwhile.
                if (Window.GetWindow(this) is not MainWindow { TabMayTakeKeyboard: false } &&
                    !(Keyboard.FocusedElement is TextBox field && IsAncestorOf(field)))
                {
                    RightPane.FocusList();
                }
            }

            DragTrace.Write("files loaded");
        };
    }

    public SessionView Terminal { get; }

    /// <summary>
    /// Files (SFTP) on this terminal goes to this tab. Not to one that was left behind: its terminal is on another
    /// server by now, or its session has another command for the files.
    /// </summary>
    internal bool IsFilesOf(SessionView terminal) =>
        ReferenceEquals(Terminal, terminal) && (!terminal.IsConnected || terminal.OpensFilesOf(_files));

    public UIElement Element => this;

    public string TabTitle => $"{(_files.CommandUser is { } user ? user + " " : string.Empty)}files · {Terminal.TabTitle}";

    public string PillTitle => TabTitle;

    public string? PillTip => null;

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
            if (value)
            {
                _active.TrySetResult();
                if (_shownBefore && !_disposed)
                {
                    _ = ShownAgainAsync();
                }

                _shownBefore = true;
            }
            else
            {
                _active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillLook)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
        }
    }

    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (_isShown == value)
            {
                return;
            }

            _isShown = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsShown)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PillLook)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PillStatus)));
        }
    }

    public string PillLook => IsActive ? "on" : IsShown ? "shown" : "off";

    /// <summary>on/shown/off, and " · asks" while a question waits for the tab, or " · not saved" (its "!" mark).</summary>
    public string PillStatus => _asks > 0 ? $"{PillLook} · asks" : ShowsFailedMark ? $"{PillLook} · not saved" : PillLook;


    private void Terminal_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ColourName) or nameof(ColourBrush) or nameof(HasColour))
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(e.PropertyName));
        }
        else if (e.PropertyName == nameof(SessionView.TerminalScheme))
        {
            Console.SchemeChanged();
        }
        else if (e.PropertyName == nameof(TabTitle))
        {
            // The file tab's pill carries the terminal's title (PLAN.md 7.1):
            // a rename of its session changes it, automation name and all.
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TabTitle)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PillTitle)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TabAutomationName)));
        }
    }

    /// <summary>Lets go of the tab it belongs to; its colour changes no longer matter.</summary>
    private void DetachTerminal() => Terminal.PropertyChanged -= Terminal_PropertyChanged;

    public string ColourName => Terminal.ColourName;

    public System.Windows.Media.Brush? ColourBrush => Terminal.ColourBrush;

    public bool HasColour => Terminal.HasColour;

    /// <summary>True while F2 or F7's name field is open: the panes hold their reads of a change.</summary>
    public bool IsNaming => _naming;

    /// <summary>
    /// The tab is shown again: the server's folder is read again (something may
    /// have changed it meanwhile, the shell in the next tab say), and this PC's
    /// if its watcher saw a change while the tab was hidden (PLAN.md 7.1).
    /// </summary>
    private async Task ShownAgainAsync()
    {
        bool connected = _lastState == FilesState.Connected && _files.IsConnected;
        Task[] reloads =
        [
            .. new[] { LeftPane, RightPane }.Select(pane =>
                pane.Side is LocalFiles ? pane.ReloadIfChangedAsync()
                : connected ? pane.ReloadAsync()
                : Task.CompletedTask),
        ];
        await Task.WhenAll(reloads).ConfigureAwait(true);
    }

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

    public bool ShowsBellMark => false;

    public bool ShowsActivityMarkNow => false;

    public bool ShowsInputToggle => false;

    public bool ReceivesInput => false;

    public bool ShowsLeftOutMark => false;

    public bool HasBadge => _copying || HasDrag;

    /// <summary>A question waits for this tab: the Warn "!" mark, not a badge (PLAN.md 7).</summary>
    public bool ShowsAsksMark => _asks > 0;

    /// <summary>A save failed and is not dealt with; a question, which the user can answer now, goes first.</summary>
    public bool ShowsFailedMark => _notSaved && _asks == 0;

    public string BadgeText => _copying
            ? _work switch
            {
                FileWork.Move => WithPercent("moving"),
                FileWork.Delete => "deleting",
                _ => WithPercent("copying"),
            }
            : "copying";

    private string WithPercent(string word) => _percent is { } percent
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{word} {percent} %")
        : word;

    public Brush BadgeBrush => _copying || HasDrag ? (Brush)(TryFindResource("Acc") ?? Brushes.Gray) : Brushes.Gray;

    public string? CloseQuestion
    {
        get
        {
            string? copy = _copying
                ? _work switch
                {
                    FileWork.Move => $"stop the move and close {TabTitle}?",
                    FileWork.Delete => $"stop deleting and close {TabTitle}?",
                    _ => $"stop the copy and close {TabTitle}?",
                }
                : HasDrag
                    ? $"stop the copy and close {TabTitle}?"
                    : null;
            string? edit = UnsentCloseLine();
            string? question = edit is null ? copy : copy is null ? edit : $"{copy} {edit}";
            return OpenEditCount switch
            {
                0 => question,
                1 => $"1 file is open for editing{CloseQuestions.LaterSaves(_files.Name)} · {question ?? "close?"}",
                int open => $"{open} files are open for editing{CloseQuestions.LaterSaves(_files.Name)} · {question ?? "close?"}",
            };
        }
    }

    /// <summary>Whether an edit holds work the server has not been sent (vetting F-7).</summary>
    public bool HasUnsentEdits => _edits?.HasUnsent == true;

    /// <summary>Uploads the edits' unsent work before the tab closes; false when one was left.</summary>
    public Task<bool> SaveEditsBeforeCloseAsync() => _edits?.SaveUnsentAsync() ?? Task.FromResult(true);

    /// <summary>The unsent edits, for the logoff notice.</summary>
    public IReadOnlyList<UnsentEdit> UnsentEdits => _edits?.UnsentEdits ?? [];

    /// <summary>How many edits hold unsent work: the window and Open Layout count edits, not tabs (F6-4).</summary>
    public int UnsentEditCount => _edits?.UnsentCount ?? 0;

    /// <summary>How many files opened with F4 an editor may still have: the close questions count them.</summary>
    public int OpenEditCount => _edits?.OpenCount ?? 0;

    /// <summary>
    /// An unsent edit's save already failed or was cancelled in this run: the
    /// close questions that count it also offer Close Without Saving (F6-1).
    /// </summary>
    public bool OffersCloseWithoutSaving => _edits?.UnsentAfterFailedSave == true;

    /// <summary>Stops the running copy and drags before Save and Close uploads (T67-5).</summary>
    public void StopWork()
    {
        StopCopies();
        foreach (ServerDrag drag in _drags.ToArray())
        {
            drag.Stop();
        }
    }

    /// <summary>The close question's edit line: which edits would lose their work (F-7).</summary>
    private string? UnsentCloseLine()
    {
        if (_edits is not { } edits || edits.UnsentCount == 0)
        {
            return null;
        }

        return edits.UnsentCount == 1
            ? $"{edits.UnsentNames[0]} is not saved to {_files.Name} yet · save it and close the tab?"
            : $"{edits.UnsentCount} edits are not saved to {_files.Name} yet · save them and close the tab?";
    }

    public bool IsCopying => _copying || HasDrag;

    LocalFiles IFileDesk.Here => _local;

    RemoteFiles IFileDesk.Server => _files;

    string IFileDesk.HereFolder => SideFolder(local: true);

    string IFileDesk.ServerFolder => SideFolder(local: false);

    Task<string?> IFileDesk.GoHereAsync(string folder) => OnUiAsync(() => GoSideAsync(local: true, folder));

    Task<string?> IFileDesk.GoServerAsync(string folder) => OnUiAsync(() => GoSideAsync(local: false, folder));

    Task<CopyReport> IFileDesk.CopyAsync(IReadOnlyList<CopyItem> items) => OnUiAsync(() =>
    {
        if (_queue?.IsRunning != true)
        {
            _work = FileWork.Copy;
            _percent = null;
        }

        _copying = true;
        RaiseCopyState();
        return Queue().Add(items);
    });

    async Task IFileDesk.ChangedAsync(bool server)
    {
        if (_disposed)
        {
            return;
        }

        await Dispatcher.InvokeAsync(async () =>
        {
            await ReloadSideAsync(local: !server).ConfigureAwait(true);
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

    private void StopCopies()
    {
        _virtualDrop?.Stop();
        _queue?.Stop();
    }

    /// <summary>Set only when it changed: setting it draws the command line's row again, also under a running command.</summary>
    private void UpdatePrompt()
    {
        string prompt = $"{(_files.CommandUser is { } user ? user + "@" : string.Empty)}{_files.Name}:{SideFolder(local: false)}> ";
        if (!string.Equals(prompt, _promptShown, StringComparison.Ordinal))
        {
            _promptShown = prompt;
            Console.Prompt = prompt;
        }
    }

    private static bool IsSide(IFileSide side, bool local) => (side is LocalFiles) == local;

    private static bool SameSide(IFileSide? left, IFileSide right) =>
        left is not null && (left is LocalFiles) == (right is LocalFiles);

    private void OnPaneFolderChanged(FilePane pane)
    {
        bool local = pane.Side is LocalFiles;
        _remembered[(pane, local)] = pane.Folder;
        if (local)
        {
            _lastLocalPane = pane;
            if (DriveOf(pane.Folder) is { Length: > 0 } root)
            {
                _driveFolders[(pane, root)] = pane.Folder;
            }
        }
        else
        {
            _lastServerPane = pane;
        }

        ShowStar(pane);
        UpdatePrompt();
    }

    /// <summary>The top of a folder's drive in upper case, <c>D:\</c>; null for the list of drives.</summary>
    private static string? DriveOf(string folder) => Path.GetPathRoot(folder)?.ToUpperInvariant();

    /// <summary>
    /// A drive picked in the pane's menu (PLAN.md 7.1): the folder the pane last had
    /// there, else the drive's top; the drive it shows already goes to its top.
    /// </summary>
    private Task OpenDriveAsync(FilePane pane, string root)
    {
        string drive = root.ToUpperInvariant();
        bool shown = pane.Side is LocalFiles && DriveOf(pane.Folder) == drive;
        string folder = !shown && _driveFolders.TryGetValue((pane, drive), out string? last) ? last : root;
        return SwitchSideAsync(pane, toRemote: false, folder, fallback: root);
    }

    /// <summary>The pane that stands for a side: the one in use, else the last used, else any that shows it.</summary>
    private FilePane? ShownPane(bool local) =>
        new[] { _activePane, local ? _lastLocalPane : _lastServerPane, LeftPane, RightPane }
            .FirstOrDefault(pane => pane?.Side is { } side && IsSide(side, local));

    private string SideFolder(bool local)
    {
        if (ShownPane(local) is { } shown)
        {
            return shown.Folder;
        }

        FilePane? last = local ? _lastLocalPane : _lastServerPane;
        if (last is not null && _remembered.TryGetValue((last, local), out string? remembered) && remembered.Length > 0)
        {
            return remembered;
        }

        if (_activePane is not null && _remembered.TryGetValue((_activePane, local), out string? own) && own.Length > 0)
        {
            return own;
        }

        foreach (FilePane pane in new[] { LeftPane, RightPane })
        {
            if (_remembered.TryGetValue((pane, local), out string? folder) && folder.Length > 0)
            {
                return folder;
            }
        }

        return local ? _local.Home : _files.Home;
    }

    private async Task<bool> ReloadSideAsync(bool local, FilePane? selecting = null, string? newName = null)
    {
        if (selecting is not null && newName is not null && IsSide(selecting.Side, local))
        {
            selecting.SelectAfterReload(newName);
        }

        FilePane[] panes = [.. new[] { LeftPane, RightPane }.Where(pane => IsSide(pane.Side, local))];
        await Task.WhenAll(panes.Select(pane => pane.ReloadAsync())).ConfigureAwait(true);
        if (newName is not null && selecting?.HiddenAfter is { } hidden)
        {
            // Now that both panes have written their selection in the status.
            ShowStatus($"{FileWords.Visible(hidden)} is there · the filter hides it", "Warn");
        }

        return panes.Length > 0;
    }

    private async Task<string?> GoSideAsync(bool local, string folder)
    {
        if (ShownPane(local) is { } shown)
        {
            return await shown.GoAsync(folder).ConfigureAwait(true);
        }

        try
        {
            if (local)
            {
                _ = await _local.ListAsync(folder).ConfigureAwait(true);
            }
            else
            {
                _ = await _files.ListAsync(folder).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            return OneLine(ex.Message);
        }

        FilePane holder = (local ? _lastLocalPane : _lastServerPane) ?? _activePane ?? LeftPane;
        _remembered[(holder, local)] = folder;
        if (!local)
        {
            UpdatePrompt();
        }

        return null;
    }

    private FilePane OtherPane(FilePane pane) => ReferenceEquals(pane, LeftPane) ? RightPane : LeftPane;

    /// <summary>The switch on its way in this pane, or a new one.</summary>
    private SideSwitch SwitchOf(FilePane pane)
    {
        if (!_sideSwitches.TryGetValue(pane, out SideSwitch? state))
        {
            state = new SideSwitch();
            _sideSwitches[pane] = state;
        }

        return state;
    }

    /// <summary>
    /// Shows a side in the pane: in <paramref name="folder"/>, else the one it last had
    /// there. If that does not open, <paramref name="fallback"/> does, else home.
    /// </summary>
    private async Task SwitchSideAsync(FilePane pane, bool toRemote, string? folder = null, string? fallback = null)
    {
        if (_disposed)
        {
            return;
        }

        SideSwitch state = SwitchOf(pane);
        bool local = !toRemote;
        int version = ++state.Version;
        if (folder is null && _remembered.TryGetValue((pane, local), out string? remembered) && remembered.Length > 0)
        {
            folder = remembered;
        }
        else if (folder is null)
        {
            FilePane other = OtherPane(pane);
            folder = IsSide(other.Side, local) ? other.Folder : local ? _local.Home : _files.Home;
        }

        bool? ok = local
            ? await pane.ShowSideAsync(_local, folder).ConfigureAwait(true)
            : await ShowRemoteSideAsync(pane, folder).ConfigureAwait(true);
        if (ok is null)
        {
            // A newer switch or folder took over: it decides what the pane shows.
            if (state.Version == version)
            {
                _sideSwitches.Remove(pane);
            }

            return;
        }

        if (state.Version != version)
        {
            return;
        }

        if (ok is false)
        {
            string home = fallback ?? (local ? _local.Home : _files.Home);
            string? reason = pane.LastFailure;
            bool opened = false;
            if (!string.Equals(folder, home, StringComparison.Ordinal))
            {
                bool? retried = local
                    ? await pane.ShowSideAsync(_local, home).ConfigureAwait(true)
                    : await ShowRemoteSideAsync(pane, home).ConfigureAwait(true);
                if (state.Version != version)
                {
                    return;
                }

                if (retried is null)
                {
                    _sideSwitches.Remove(pane);
                    return;
                }

                if (retried is true)
                {
                    opened = true;
                    ShowStatus($"{folder}: {reason ?? "it did not work"} · showing {fallback ?? "the home folder"}", "Warn");
                }
            }

            // A drive that did not open, maybe after many seconds, leaves the keyboard where it is too.
            if (!IsSide(pane.Side, local) || (fallback is not null && !opened))
            {
                _sideSwitches.Remove(pane);
                return;
            }
        }

        _sideSwitches.Remove(pane);

        // A drive can take many seconds to open: whoever has gone on elsewhere keeps the keyboard.
        if (fallback is null || pane.IsKeyboardFocusWithin)
        {
            ActivatePane(pane);
            pane.FocusList();
        }
    }

    private async Task<bool?> ShowRemoteSideAsync(FilePane pane, string folder, FolderPlace? place = null, string? row = null)
    {
        while (true)
        {
            RemoteFiles target = _files;
            bool? ok = await pane.ShowSideAsync(target, folder, place, row).ConfigureAwait(true);
            if (ok is null || ReferenceEquals(target, _files))
            {
                return ok;
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Back to the part that had the keyboard: a pane, or the command line.</summary>
    public void RefreshFocus()
    {
        if (!IsActive || _disposed)
        {
            return;
        }

        UpdateLayout();
        if (_viewerOpen)
        {
            FocusViewer();
        }
        else if (_naming)
        {
            // A question or another program had it meanwhile.
            _ = NameField.Focus();
        }
        else if (_consoleHadFocus)
        {
            Console.FocusConsole();
        }
        else
        {
            _activePane.FocusRowInSight();
        }
    }

    public void MovedTo(Window window)
    {
        // Everything of a file tab is inside it, an open viewer too.
    }

    public void SettingsChanged(AppSettings before, AppSettings after)
    {
        Console.SettingsChanged(before, after);
        if (before.TerminalFont != after.TerminalFont || before.TerminalFontSize != after.TerminalFontSize)
        {
            _viewerScrollShown = 0; // another font shows another share of the file
            Viewer.FontChanged();
        }

        if (!before.Keys.Equals(after.Keys))
        {
            ShowKeys();
        }
    }

    /// <summary>The key row names each command's key, as the Keyboard page has it (PLAN.md 5); a command with no key, just its name.</summary>
    private void ShowKeys()
    {
        KeyMap keys = AppSettings.Current.KeyMap;
        RenameButton.Content = KeyButtonText(keys, KeyCommand.FileRename, "Rename…");
        ViewButton.Content = KeyButtonText(keys, KeyCommand.FileView, "View");
        EditButton.Content = KeyButtonText(keys, KeyCommand.FileEdit, "Edit");
        CopyButton.Content = KeyButtonText(keys, KeyCommand.FileCopy, "Copy…");
        MoveButton.Content = KeyButtonText(keys, KeyCommand.FileMove, "Move…");
        NewFolderButton.Content = KeyButtonText(keys, KeyCommand.FileNewFolder, "New Folder…");
        DeleteButton.Content = KeyButtonText(keys, KeyCommand.FileDelete, "Delete");
    }

    /// <summary><c>F5 Copy…</c>, or <c>Copy…</c> when the command has no key.</summary>
    private static string KeyButtonText(KeyMap keys, KeyCommand command, string name) =>
        keys.Text(command) is { Length: > 0 } key ? $"{key} {name}" : name;

    /// <summary>The copies and renamings of closed tabs that have not ended yet. For the window's thread only.</summary>
    private static Task s_ends = Task.CompletedTask;

    private static void AddEnd(Task end) => s_ends = s_ends.IsCompleted ? end : Task.WhenAll(s_ends, end);

    /// <summary>
    /// The app ends, and everything in the background with it: waits until what the closed tabs were at has ended, so that
    /// no half file stays, nor a name that stepped aside for others (PLAN.md 7.1). Only the first call waits: a sign-out
    /// makes two. Nothing it waits for may need the window's thread.
    /// </summary>
    internal static void WaitForEnds(TimeSpan most)
    {
        if (most > TimeSpan.Zero)
        {
            _ = Task.WaitAny([s_ends], most);
        }

        s_ends = Task.CompletedTask;
    }

    public void DisposeSession()
    {
        DetachTerminal();
        CloseCopyDialog(focus: false);
        ClosePattern(focus: false);
        StopPermissions();
        DropSearch();
        StopSynchronise();
        DropRenames();
        AskLink(_activePane, null);
        if (_viewerOpen)
        {
            // The tab closes with a file viewed: its file or SFTP channel goes too.
            _viewerOpen = false;
            Viewer.StatusChanged -= OnViewerStatus;
            Viewer.Said -= ShowStatus;
            Viewer.Close();
        }

        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FavouriteFolders.Shared.Changed -= ShowStars;
        _watch.Stop();
        _heldTimer.Stop();
        DropHeldProgress();
        LeftPane.StopWatching();
        RightPane.StopWatching();
        Console.Close();
        _virtualDrop?.Stop();
        ServerDrag[] drags = [.. _drags];
        _drags.Clear();
        foreach (ServerDrag drag in drags)
        {
            drag.Stop();
        }

        CopyQueue? queue = _queue;
        _queue = null;
        if (queue is not null)
        {
            // The copy's last report must not revive the closed tab (G-1).
            queue.Progressed -= OnQueueProgress;
            queue.Finished -= OnQueueFinished;
        }

        RemoteFiles files = _files;
        Task renaming = _renameWork;
        UnsentEditStore.Add(UnsentEdits); // whoever closed the tab asked before: one saved in its editor since then
        _edits?.Dispose();
        _edits = null;
        DeleteViewCopies([.. _viewCopies]);
        _viewCopies.Clear();
        AddEnd(renaming);
        AddEnd(queue?.Idle ?? Task.CompletedTask);
        _ = Task.Run(async () =>
        {
            if (queue is not null)
            {
                await queue.CloseAsync().ConfigureAwait(false);
            }

            // The name it is at, and one that stepped aside for the others, still need the connection.
            await renaming.ConfigureAwait(false);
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
                AddEnd(old.Idle);
                _ = Task.Run(() => old.CloseAsync());
            }

            // The edits upload through this queue: a replaced one takes a new owner with it.
            _queue = new CopyQueue(_local, _files, _continued)
            {
                Owner = new WindowInteropHelper(Window.GetWindow(this)).Handle,
                AskExisting = AskExistingAsync,
            };
            _queueFiles = _files;
            _queue.Progressed += OnQueueProgress;
            _queue.Finished += OnQueueFinished;
        }

        return _queue;
    }

    private void OnQueueProgress(CopyProgress progress)
    {
        // The queue already posts on the UI thread's context: running it here
        // saves a second dispatcher operation per report (vetting F-2).
        if (Dispatcher.CheckAccess())
        {
            OnProgress(progress);
            return;
        }

        _ = Dispatcher.InvokeAsync(() => OnProgress(progress));
    }

    private void OnQueueFinished(CopyReport report) => Dispatcher.InvokeAsync(() => OnFinished(report));

    /// <summary>
    /// The edits of this tab, one per tab: they go on after a reconnect, asking
    /// for the files and queue in use each time (PLAN.md 7.1).
    /// </summary>
    private ServerEdits Edits() =>
        _edits ??= new ServerEdits(
            () => Dispatcher.InvokeAsync(() => (_files, Queue())).Task,
            _files.Name)
        {
            Ask = AskEditAsync,
            Status = OnEditStatus,
            FailedSavesChanged = failed => _ = Dispatcher.BeginInvoke(() => ShowFailedSaves(failed)),
        };

    /// <summary>
    /// The row, the pill's mark and, when a save just failed, the taskbar: the
    /// user is in the editor then and not looking here (PLAN.md 7.1).
    /// </summary>
    private void ShowFailedSaves(bool failed)
    {
        if (_disposed || _edits is not { } edits)
        {
            return;
        }

        IReadOnlyList<FailedSave> saves = edits.FailedSaves;
        bool hadKeyboard = NotSaved.IsKeyboardFocusWithin;
        NotSaved.Show(_files.Name, saves);
        if (hadKeyboard && saves.Count == 0)
        {
            RefreshFocus();
        }

        if (_notSaved != saves.Count > 0)
        {
            _notSaved = saves.Count > 0;
            RaiseCopyState();
        }

        if (!failed || saves.Count == 0)
        {
            return;
        }

        if (_editStatus is not null && _lastState == FilesState.Connected)
        {
            // An older save's "saved to" under this row would contradict it.
            _editStatus = null;
            UpdateStatus();
        }

        if (AppWindows.Holding(this) is { } window)
        {
            BellSignal.Attention(window);
        }
    }

    private async Task RetryFailedSavesAsync()
    {
        if (_edits is not { } edits || NotSaved.Busy)
        {
            return;
        }

        if (NotSaved.IsKeyboardFocusWithin)
        {
            // The button is about to be disabled under it.
            RefreshFocus();
        }

        NotSaved.Busy = true;
        try
        {
            await edits.RetryFailedAsync().ConfigureAwait(true);
        }
        finally
        {
            NotSaved.Busy = false;
        }
    }

    /// <summary>An edit's line: the tab's status belongs to it until the selection or the connection moves.</summary>
    private void OnEditStatus(string text, string? brush)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnEditStatus(text, brush));
            return;
        }

        _editStatus = (text, brush ?? "Dim");
        _editSelection = SelectionKey();
        (string words, string colour) = WithOlder(text, brush ?? "Dim");
        ShowStatus(words, colour);
    }

    /// <summary>The active pane's folder and selection, as one key: the edit's line is about that many rows.</summary>
    private string SelectionKey() =>
        _activePane is { } pane
            ? pane.Folder + "\u0001" + string.Join('\u0001', pane.Selected.Select(entry => entry.Name))
            : string.Empty;

    /// <summary>
    /// F4 on the row the keyboard is on, or on <paramref name="row"/>: a server file opens in the editor here from its
    /// copy; a file here opens where it is.
    /// </summary>
    private async Task EditRowAsync(FileEntry? row)
    {
        FilePane pane = _activePane;
        if ((row ?? pane.KeyboardRow) is not { } entry)
        {
            ShowStatus("select a file to edit", "Warn");
            return;
        }

        if (entry.Kind is not (FileKind.File or FileKind.Link))
        {
            ShowStatus("only a file can be edited", "Warn");
            return;
        }

        await EditAsync(pane.Side, pane.Folder, entry).ConfigureAwait(true);
    }

    /// <summary>On this PC Windows opens another file for this name: said, and not opened.</summary>
    private static bool OpensNeighbour(IFileSide side, string folder, FileEntry entry, Action<string, string> say)
    {
        // A link's target can also stand in such a folder.
        if (side is not LocalFiles ||
            folder.Split('\\').Append(entry.Name).FirstOrDefault(part => FileNames.LeadsToNeighbour(part) is not null) is not { } name)
        {
            return false;
        }

        say($"{FileWords.Visible(name)}: {FileNames.LeadsToNeighbour(name)}", "Bad");
        return true;
    }

    /// <summary>F4's work on one entry, which a new file goes through too.</summary>
    private async Task EditAsync(IFileSide side, string folder, FileEntry entry, bool madeNow = false)
    {
        if (OpensNeighbour(side, folder, entry, ShowStatus))
        {
            return;
        }

        if (entry.Kind == FileKind.Link)
        {
            (string Folder, FileEntry Entry)? target;
            try
            {
                target = await FollowLinkAsync(side, folder, entry).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ShowStatus($"{entry.Name}: {OneLine(ex.Message)}", "Bad");
                return;
            }

            if (_disposed)
            {
                // The tab closed while the link was followed: nothing opens.
                return;
            }

            if (target is not { } followed)
            {
                ShowStatus("only a file can be edited", "Warn");
                return;
            }

            (folder, entry) = followed;
            if (OpensNeighbour(side, folder, entry, ShowStatus))
            {
                return;
            }
        }

        if (side is RemoteFiles)
        {
            _ = Edits().OpenAsync(folder, entry, madeNow);
            return;
        }

        if (entry.Kind is not FileKind.File)
        {
            ShowStatus("only a file can be edited", "Warn");
            return;
        }

        EditorLauncher.Open(Path.Combine(folder, entry.Name), OnEditorFailed);
    }

    /// <summary>The edit's two questions, in the tab's card: the action or Cancel.</summary>
    private async Task<bool> AskEditAsync(string question, string action)
    {
        if (!IsActive)
        {
            SetAsks(true);
            try
            {
                await WaitActiveAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                SetAsks(false);
            }
        }

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new Question
        {
            Text = question,
            Action = action,
            Tab = this,
            Source = QuestionSource.App,
            OnYes = () => answer.TrySetResult(true),
            OnCancel = () => answer.TrySetResult(false),
        };
        bool added = false;
        await Dispatcher.InvokeAsync(() =>
        {
            added = (Window.GetWindow(this) as MainWindow)?.Ask(asked) ?? false;
        });
        return added && await answer.Task.ConfigureAwait(true);
    }

    private void OnEditorFailed(string reason) => ShowStatus($"the editor did not start: {reason}", "Bad");

    /// <summary>F5 or F6: the active pane's selection to the other pane's folder (PLAN.md 7.1).</summary>
    private void CopySelection(FileWork work)
    {
        FilePane from = _activePane;
        FilePane to = OtherPane(from);
        bool move = work == FileWork.Move;
        bool fromLocal = from.Side is LocalFiles;
        bool toLocal = to.Side is LocalFiles;
        if (fromLocal && from.Folder.Length == 0)
        {
            ShowStatus(move ? "a drive cannot be moved" : "a drive cannot be copied", "Warn");
            return;
        }

        if (toLocal && to.Folder.Length == 0)
        {
            ShowStatus(move ? "the drives cannot take a move" : "the drives cannot take a copy", "Warn");
            return;
        }

        IReadOnlyList<FileEntry> selected = from.Selected;
        if (selected.Count == 0)
        {
            ShowStatus("nothing selected", "Warn");
            return;
        }

        OpenCopyDialog(fromLocal, from.Folder, toLocal, to.Folder, [.. selected], work);
    }

    private void OpenCopyDialog(bool fromLocal, string fromFolder, bool toLocal, string toFolder, IReadOnlyList<FileEntry> entries, FileWork work)
    {
        if (Window.GetWindow(this) is not Window owner)
        {
            return;
        }

        if (_copyDialog is not null)
        {
            CloseCopyDialog(focus: false);
        }

        char separator = toLocal ? '\\' : '/';
        string folderPath = toFolder.EndsWith(separator) ? toFolder : toFolder + separator;
        string initialPath = entries.Count == 1 ? folderPath + entries[0].Name : folderPath;
        IFileSide targetSide = toLocal ? _local : _files;
        var page = new CopyDialogPage(targetSide, entries, work, initialPath);
        var dialog = new ModalDialog(owner, page, page.Title, "CopyDialog");
        var request = new CopyRequest(fromLocal, fromFolder, toLocal, toFolder, entries, work, page.TypedPath);
        _copyDialog = dialog;
        _copyDialogPage = page;
        _copyRequest = request;
        _copyDialogClosed = false;
        page.StartRequested += text => _ = StartCopyFromDialogAsync(text);
        page.CancelRequested += () => CloseCopyDialog();
        dialog.Cancelled += () => CloseCopyDialog();
        dialog.ShowOver();
    }

    private async Task StartCopyFromDialogAsync(string text)
    {
        CopyRequest? request = _copyRequest;
        CopyDialogPage? page = _copyDialogPage;
        ModalDialog? dialog = _copyDialog;
        if (request is null || page is null || dialog is null || _copyDialogClosed)
        {
            return;
        }

        if (!FileFilter.TryParse(page.Only, page.Skip, out FileFilter filter, out _))
        {
            return;
        }

        ExistingRule existing = page.Existing;
        string folder;
        string? toName;
        if (string.Equals(text, request.PathAtOpen, StringComparison.Ordinal))
        {
            folder = request.ToFolder;
            toName = null;
        }
        else
        {
            IFileSide target = request.ToLocal ? _local : _files;
            CopyTargetResult result;
            try
            {
                result = await CopyTarget.ReadAsync(
                    target,
                    text,
                    request.ToFolder,
                    request.Entries.Count == 1 ? request.Entries[0].Name : null).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
                ArgumentException or NotSupportedException or System.Net.Sockets.SocketException or TimeoutException)
            {
                result = new CopyTargetResult(string.Empty, null, OneLine(ex.Message));
            }

            if (_copyDialogClosed || !ReferenceEquals(_copyDialog, dialog) || !ReferenceEquals(_copyRequest, request))
            {
                return;
            }

            if (result.Problem is { } problem)
            {
                page.ShowProblem(problem);
                return;
            }

            folder = result.Folder;
            toName = result.ToName;
        }

        if (_copyDialogClosed || !ReferenceEquals(_copyDialog, dialog) || !ReferenceEquals(_copyRequest, request))
        {
            return;
        }

        CopyDirection direction = request.FromLocal
            ? (request.ToLocal ? CopyDirection.OnThisPc : CopyDirection.ToServer)
            : (request.ToLocal ? CopyDirection.ToHere : CopyDirection.OnServer);
        var items = request.Entries
            .Select(entry => new CopyItem(direction, request.FromFolder, entry, folder, toName, Work: request.Work, Ask: true))
            .ToList();
        int count = request.Entries.Count(entry => filter.Takes(entry.Name, entry.Kind == FileKind.Folder));
        StartItems(items, count, request.Work, new CopyOptions(filter, existing));
        CloseCopyDialog();
    }

    private void CloseCopyDialog(bool focus = true)
    {
        ModalDialog? dialog = _copyDialog;
        if (dialog is null)
        {
            return;
        }

        _copyDialogClosed = true;
        _copyDialog = null;
        _copyDialogPage = null;
        _copyRequest = null;
        _closingKeyHeld = true;
        dialog.CloseForm();
        if (focus)
        {
            RefreshFocus();
        }
    }

    private void StartCopy(
        FilePane from,
        FilePane to,
        IFileSide fromSide,
        string fromFolder,
        IFileSide toSide,
        string toFolder,
        IReadOnlyList<FileEntry> selected,
        FileWork work)
    {
        bool move = work == FileWork.Move;
        bool fromLocal = fromSide is LocalFiles;
        bool toLocal = toSide is LocalFiles;
        if (fromLocal && fromFolder.Length == 0)
        {
            ShowStatus(move ? "a drive cannot be moved" : "a drive cannot be copied", "Warn");
            return;
        }

        if (toLocal && toFolder.Length == 0)
        {
            ShowStatus(move ? "the drives cannot take a move" : "the drives cannot take a copy", "Warn");
            return;
        }

        if (selected.Count == 0)
        {
            ShowStatus("nothing selected", "Warn");
            return;
        }

        CopyDirection direction = fromLocal
            ? (toLocal ? CopyDirection.OnThisPc : CopyDirection.ToServer)
            : (toLocal ? CopyDirection.ToHere : CopyDirection.OnServer);
        var items = selected.Select(entry => new CopyItem(direction, fromFolder, entry, toFolder, Work: work, Ask: true)).ToList();
        StartItems(items, selected.Count, work);
    }

    private void StartItems(List<CopyItem> items, int count, FileWork work, CopyOptions? options = null)
    {
        if (items.Count == 0)
        {
            return;
        }

        // The folder a download goes into: its pane re-lists less often while
        // the file grows (vetting G-6).
        _copyTargetFolder = items[0].Direction is CopyDirection.ToHere or CopyDirection.OnThisPc ? items[0].ToFolder : null;
        BeginWork(work, $"{(work == FileWork.Move ? "moving" : "copying")} {count}…");
        _ = Queue().Add(items, options);
    }

    /// <summary>The copy row's Try Again: only what did not come; the queue looks at all of it anew (PLAN.md 7.1).</summary>
    private void TryAgain(IReadOnlyList<CopyAgain> notCome) => TryAgain(notCome, byItself: false);

    private void TryAgain(IReadOnlyList<CopyAgain> notCome, bool byItself)
    {
        CopyItem first = notCome[0].Items[0];
        bool move = first.Work == FileWork.Move;
        if (!_files.IsConnected && notCome.Any(copy => copy.Items.Any(item => item.Direction != CopyDirection.OnThisPc)))
        {
            ShowStatus($"not connected to {_files.Name} · nothing {(move ? "moved" : "copied")}", "Warn");
            return;
        }

        if (CopyRow.IsKeyboardFocusWithin)
        {
            // The button is about to go from under it.
            RefreshFocus();
        }

        _copyTargetFolder = first.Direction is CopyDirection.ToHere or CopyDirection.OnThisPc ? first.ToFolder : null;
        BeginWork(first.Work, move ? "moving again…" : "copying again…");
        Queue().AddAgain(notCome, wentOn: byItself);
    }

    /// <summary>The user's own work begins: the badge, and the row says what was asked until the first report.</summary>
    private void BeginWork(FileWork work, string text)
    {
        _work = work;
        _copying = true;
        _percent = null;
        _result = null;
        _editRow = false;
        _readingRow = false;
        RaiseCopyState();
        CopyRow.ShowText(text, canStop: true);
        Action<string> waiting = waits => CopyRow.ShowText($"{text} · {waits}", canStop: true);
        _workNext = null;
        if (_queue?.StoppingFor is null)
        {
            _workWaits = waiting;
        }
        else
        {
            // It begins once the one before has ended, and that one is what stops.
            _workNext = () =>
            {
                _workWaits = waiting;
                CopyRow.ShowText(text, canStop: true);
            };
        }
    }

    private void DropRows(
        FilePane source,
        FilePane target,
        IFileSide fromSide,
        IFileSide toSide,
        string fromFolder,
        IReadOnlyList<FileEntry> entries,
        string toFolder,
        bool move)
    {
        if (!ReferenceEquals(source.Owner, target.Owner) || ReferenceEquals(source, target))
        {
            return;
        }

        Dispatcher.BeginInvoke(() => StartCopy(source, target, fromSide, fromFolder, toSide, toFolder, entries, move ? FileWork.Move : FileWork.Copy));
    }

    private void DropPaths(FilePane target, IFileSide targetSide, string toFolder, IReadOnlyList<string> paths)
    {
        if (targetSide is not RemoteFiles)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (paths.Any(path => string.Equals(Path.GetPathRoot(path), path, StringComparison.OrdinalIgnoreCase)))
            {
                ShowStatus("a drive cannot be copied", "Warn");
            }

            // Each dropped file is read off the window: a share can take long (review F095).
            List<CopyItem> items = await Task.Run(() => paths
                .Where(path => !string.Equals(Path.GetPathRoot(path), path, StringComparison.OrdinalIgnoreCase))
                .Select(path =>
                {
                    // 7-Zip unpacks into a folder of its own and removes that as soon as the drop has returned.
                    FileEntry? entry = LocalFiles.Entry(path);
                    return new CopyItem(
                        CopyDirection.ToServer,
                        Path.GetDirectoryName(path) ?? string.Empty,
                        entry ?? new FileEntry(Path.GetFileName(path), FileKind.File, 0, DateTime.MinValue, false),
                        toFolder,
                        Work: FileWork.Copy,
                        Ask: true) { Gone = entry is null };
                })
                .ToList()).ConfigureAwait(true);
            StartItems(items, items.Count, FileWork.Copy);
        });
    }

    /// <summary>
    /// Files that are nowhere on a disk (PLAN.md 7.1). The program they are in gives them only until the drop returns,
    /// so this waits for them, and the window goes on meanwhile.
    /// </summary>
    private void DropVirtual(FilePane target, IFileSide targetSide, string toFolder, System.Runtime.InteropServices.ComTypes.IDataObject data)
    {
        if (targetSide is not RemoteFiles || VirtualDrop.IsBusy || _disposed)
        {
            return;
        }

        var waits = new DispatcherFrame();
        VirtualDrop.IsBusy = true;
        try
        {
            _ = TakeVirtualAsync(new VirtualDrop(data, toFolder)).ContinueWith(_ => waits.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(waits);
        }
        finally
        {
            VirtualDrop.IsBusy = false;
        }
    }

    private async Task TakeVirtualAsync(VirtualDrop drop)
    {
        _virtualDrop = drop;
        _result = null;
        RaiseCopyState();
        ShowReading(drop);
        var row = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        row.Tick += (_, _) => ShowReading(drop);
        row.Start();
        drop.Start();
        bool read = await drop.Reading.ConfigureAwait(true);
        string? problem = read ? drop.Problem : null;
        row.Stop();
        _virtualDrop = null;
        if (read && problem is null && !_disposed)
        {
            _copyTargetFolder = null;
            BeginWork(FileWork.Copy, $"copying {drop.Items.Count}…");
            AddEnd(drop.DeleteAfterAsync(Queue().Add(drop.Items)));
            return;
        }

        if (read && problem is null)
        {
            AddEnd(drop.DeleteAfterAsync(Task.CompletedTask));
        }

        if (_disposed)
        {
            return;
        }

        if (_readingRow)
        {
            ClearRow();
        }

        if (problem is not null)
        {
            ShowStatus($"{problem} · nothing was copied", "Bad");
        }
        else if (!_copying && !_editRow && _result is null)
        {
            _result = () => CopyRow.ShowResult(new CopyReport(0, [], [], Stopped: true));
            ShowLastResult();
            CopyRow.Announce();
        }

        RaiseCopyState();
    }

    /// <summary>Not over a copy that runs, nor over the result of one that ended meanwhile.</summary>
    private void ShowReading(VirtualDrop drop)
    {
        if (_copying || _editRow || _result is not null)
        {
            return;
        }

        _readingRow = true;
        CopyRow.ShowText(drop.Words, canStop: true);
    }

    private void BeginDelete()
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        if (_deleteAsked is { } asked)
        {
            // It is about what was selected then, and its answer would delete nothing now.
            _deleteAsked = null;
            window.RemoveQuestion(asked, keepsKeyboard: true);
        }

        FilePane pane = _activePane;
        if (pane.Side is LocalFiles && pane.Folder.Length == 0)
        {
            ShowStatus("a drive cannot be deleted", "Warn");
            return;
        }

        IReadOnlyList<FileEntry> selected = pane.Selected;
        if (selected.Count == 0)
        {
            ShowStatus("nothing selected", "Warn");
            return;
        }

        string folder = pane.Folder;
        IFileSide side = pane.Side;
        string host = side is RemoteFiles remote ? remote.Name + (remote.CommandUser is { } user ? $" as {user}" : string.Empty) : string.Empty;
        _deleteAsked = new Question
        {
            Text = DeleteQuestion(side, selected, host),
            Action = "Delete",
            OnYes = () => ConfirmDelete(pane, side, folder, selected),
            Tab = this,
        };
        _ = window.Ask(_deleteAsked);
    }

    private static string DeleteQuestion(IFileSide side, IReadOnlyList<FileEntry> selected, string host)
    {
        if (side is LocalFiles)
        {
            return selected.Count == 1
                ? $"move {FileWords.Visible(selected[0].Name)} to the Recycle Bin?"
                : $"move {selected.Count} selected to the Recycle Bin?";
        }

        if (selected.Count > 1)
        {
            return $"delete {selected.Count} selected from {host}, folders with everything in them? it cannot be undone";
        }

        FileEntry entry = selected[0];
        string name = FileWords.Visible(entry.Name);
        return entry.Kind == FileKind.Folder
            ? $"delete {name} and everything in it from {host}? it cannot be undone"
            : $"delete {name} from {host}? it cannot be undone";
    }

    private void ConfirmDelete(FilePane pane, IFileSide side, string folder, IReadOnlyList<FileEntry> selected)
    {
        string[] before = selected.Select(entry => entry.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        string[] now = pane.Selected.Select(entry => entry.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        if (!SameSide(pane.Side, side) || !string.Equals(pane.Folder, folder, StringComparison.Ordinal) || !before.SequenceEqual(now, StringComparer.Ordinal))
        {
            ShowStatus("the selection changed · nothing deleted", "Warn");
            return;
        }

        CopyDirection direction = side is LocalFiles ? CopyDirection.ToServer : CopyDirection.ToHere;
        var items = selected.Select(entry => new CopyItem(direction, folder, entry, string.Empty, Work: FileWork.Delete)).ToList();
        BeginWork(FileWork.Delete, $"deleting {selected.Count}…");
        _ = Queue().Add(items);
    }

    private async Task<ExistingAnswer> AskExistingAsync(ExistingFile existing, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return ExistingAnswer.Stop;
        }

        if (!IsActive)
        {
            SetAsks(true);
            try
            {
                await WaitActiveAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return ExistingAnswer.Stop;
            }
            finally
            {
                SetAsks(false);
            }
        }

        if (token.IsCancellationRequested)
        {
            return ExistingAnswer.Stop;
        }

        // Both times within one minute would read the same without their seconds.
        bool seconds = Minute(existing.Changed) == Minute(existing.ChangedThere);
        var answer = new TaskCompletionSource<ExistingAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var question = new Question
        {
            Text = $"{FileWords.Visible(existing.Name)} is already in {FileWords.Visible(existing.Folder)}\n" +
                $"there: {SizeAndTime(existing.SizeThere, existing.ChangedThere, seconds)}\n" +
                $"new: {SizeAndTime(existing.Size, existing.Changed, seconds)}{Age(existing)}",
            Action = "Overwrite",
            Tab = this,
            Source = QuestionSource.App,
            OnYes = () => answer.TrySetResult(ExistingAnswer.Overwrite),
            OnCancel = () => answer.TrySetResult(ExistingAnswer.Stop),
            More =
            [
                new QuestionChoice("Skip", () => answer.TrySetResult(ExistingAnswer.Skip)),
                new QuestionChoice("Overwrite All", () => answer.TrySetResult(ExistingAnswer.OverwriteAll)),
                new QuestionChoice("Skip All", () => answer.TrySetResult(ExistingAnswer.SkipAll)),
                new QuestionChoice("Overwrite Older", () => answer.TrySetResult(ExistingAnswer.OverwriteOlder)),
            ],
        };
        MainWindow? window = null;
        bool added = false;
        await Dispatcher.InvokeAsync(() =>
        {
            window = Window.GetWindow(this) as MainWindow;
            if (window is not null)
            {
                added = window.Ask(question);
            }
        });
        if (!added)
        {
            answer.TrySetResult(ExistingAnswer.Stop);
            return await answer.Task.ConfigureAwait(false);
        }

        using CancellationTokenRegistration registration = token.Register(() =>
        {
            // Not Invoke: as the app ends, the window's thread waits for the copy that asked.
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (Window.GetWindow(this) is MainWindow owner)
                {
                    owner.RemoveQuestion(question);
                }
            });
            answer.TrySetResult(ExistingAnswer.Stop);
        });
        return await answer.Task.ConfigureAwait(false);
    }

    /// <summary>A server may not tell the time.</summary>
    private static string SizeAndTime(long size, DateTime changed, bool seconds) => changed == DateTime.MinValue
        ? FileText.Size(size)
        : $"{FileText.Size(size)} · {Minute(changed)}{(seconds ? changed.ToLocalTime().ToString(":ss", System.Globalization.CultureInfo.InvariantCulture) : string.Empty)}";

    private static string Minute(DateTime changed) =>
        changed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What the new file is to the one there, by the rule of Overwrite Older; nothing when a time is not known.</summary>
    private static string Age(ExistingFile existing) =>
        existing.Changed == DateTime.MinValue || existing.ChangedThere == DateTime.MinValue ? string.Empty
        : CopyQueue.IsNewer(existing.Changed, existing.ChangedThere) ? " · newer"
        : CopyQueue.IsNewer(existing.ChangedThere, existing.Changed) ? " · older"
        : " · same time";

    /// <summary>Not Invoke, as for the question itself.</summary>
    private void SetAsks(bool on) => _ = Dispatcher.InvokeAsync(() =>
    {
        _asks = Math.Max(0, _asks + (on ? 1 : -1));
        RaiseCopyState();
        if (on && Window.GetWindow(this) is { } window)
        {
            BellSignal.Attention(window);
        }
    });

    private async Task WaitActiveAsync(CancellationToken token)
    {
        while (!IsActive)
        {
            Task active = _active.Task;
            await active.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void OnProgress(CopyProgress progress)
    {
        if (_disposed)
        {
            return;
        }

        if (progress.ForEdit)
        {
            // Not a copy to the user: the badge and its words stay as they are.
            if (HoldYoungEdit(progress))
            {
                return;
            }
        }
        else
        {
            DropYoungEdit();
            int? percent = FileText.CopyPercent(progress);
            if (_work != progress.Work)
            {
                _work = progress.Work;
                _percent = percent;
                RaiseCopyState();
            }
            else if (_percent != percent)
            {
                _percent = percent;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeText)));
            }
        }

        // The reports of a small-file batch come thousands a second and the
        // text can change at most a few score times visibly; the summary is the
        // last word (vetting F-2). A report held back is painted when the
        // interval ends, unless a newer one came (vetting R3-8).
        DateTime now = DateTime.UtcNow;
        TimeSpan since = now - _lastProgressPaint;
        if (since < ProgressPaintInterval)
        {
            _heldProgress = progress;
            _heldPaint ??= NewHeldPaint();
            if (!_heldPaint.IsEnabled)
            {
                _heldPaint.Interval = ProgressPaintInterval - since;
                _heldPaint.Start();
            }

            return;
        }

        PaintProgress(progress, now);
    }

    private DispatcherTimer NewHeldPaint()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_heldProgress is { } held && !_disposed)
            {
                PaintProgress(held, DateTime.UtcNow);
            }
        };
        return timer;
    }

    private void PaintProgress(CopyProgress progress, DateTime now)
    {
        _heldProgress = null;
        _lastProgressPaint = now;
        _readingRow = false;
        _editRow = progress.ForEdit;
        if (!progress.ForEdit)
        {
            _result = null;
        }

        _workWaits = waits => ShowWork(progress with { Waits = waits });
        ShowWork(StoppingWords() is { } words ? progress with { Waits = words } : progress);
    }

    private void ShowWork(CopyProgress progress)
    {
        if (progress.Work == FileWork.Delete)
        {
            CopyRow.ShowText($"deleting {FileWords.Visible(progress.Name)}{(progress.Waits is { } waits ? $" · {waits}" : string.Empty)}", canStop: true);
            return;
        }

        CopyRow.ShowProgress(progress);
    }

    /// <summary>What was stopped can take some seconds to end, on a server that is slow or silent: null until it does.</summary>
    private string? StoppingWords() =>
        (int?)_queue?.StoppingFor?.TotalSeconds is > 0 and int seconds ? $"stopping · {seconds} s" : null;

    /// <summary>
    /// True when an edit's transfer has not run long enough to show. How long it
    /// has run is in the report itself, so one save after another never adds up.
    /// </summary>
    private bool HoldYoungEdit(CopyProgress progress)
    {
        DropYoungEdit();
        if (progress.Waits is not null)
        {
            return false; // the wait can last a minute: it shows at once
        }

        TimeSpan ran = progress.BytesPerSecond > 0
            ? TimeSpan.FromSeconds(Math.Min(progress.Done / progress.BytesPerSecond, EditShownAfter.TotalSeconds))
            : TimeSpan.Zero;
        if (ran >= EditShownAfter)
        {
            return false;
        }

        if (progress.Total > 0 && progress.Done >= progress.Total)
        {
            // It is over, and was quick.
            return true;
        }

        // Painted when it is old enough even if no report comes: a transfer
        // that hangs is one to show.
        _youngEdit = progress;
        if (_youngEditPaint is null)
        {
            _youngEditPaint = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
            _youngEditPaint.Tick += (_, _) =>
            {
                CopyProgress? young = _youngEdit;
                DropYoungEdit();
                if (young is not null && !_disposed)
                {
                    PaintProgress(young, DateTime.UtcNow);
                }
            };
        }

        _youngEditPaint.Interval = EditShownAfter - ran;
        _youngEditPaint.Start();
        return true;
    }

    private void DropYoungEdit()
    {
        _youngEditPaint?.Stop();
        _youngEdit = null;
    }

    /// <summary>What is on the row now is the last word: no report still held back is painted over it.</summary>
    private void DropHeldProgress()
    {
        _heldPaint?.Stop();
        _heldProgress = null;
        DropYoungEdit();
    }

    /// <summary>The drag's walk says which server folder it is listing, or that it is done.</summary>
    private void OnDragListing(string? folder)
    {
        if (_copying || _editRow)
        {
            return;
        }

        if (folder is null)
        {
            // The walk is over: the reading line goes even though Explorer may
            // still be reading (the drag is in _drags then).
            if (_readingRow)
            {
                ClearRow();
            }

            return;
        }

        _readingRow = true;
        _result = null;
        CopyRow.ShowText($"reading {FileWords.Visible(folder)}…", canStop: false);
    }

    /// <summary>Explorer started reading a drag: the tab counts as copying until it ends.</summary>
    private void OnDraggedOut(ServerDrag drag)
    {
        drag.Ended += () => Dispatcher.InvokeAsync(() => OnDragEnded(drag));
        if (drag.IsReading)
        {
            _drags.Add(drag);
        }
        else
        {
            // It ended before the pane told us; the report still shows.
            ShowDragReport(drag);
        }

        RaiseCopyState();
    }

    private void OnDragEnded(ServerDrag drag)
    {
        if (_disposed)
        {
            return;
        }

        bool reading = _drags.Remove(drag);
        if (reading)
        {
            ShowDragReport(drag);
        }

        RaiseCopyState();
    }

    /// <summary>
    /// A drag's skipped names, unless a copy is running and has its own
    /// words. A drag over the cap copied nothing: the status line says so in
    /// Bad, whatever the queue is doing (vetting R45-8).
    /// </summary>
    private void ShowDragReport(ServerDrag drag)
    {
        if (drag.CappedName is { } capped)
        {
            ShowStatus(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{FileWords.Visible(capped)}: over {ServerDrag.MaxDragItems:N0} files · too many to drag out · nothing was copied"),
                "Bad");
            return;
        }

        if (_copying)
        {
            return;
        }

        IReadOnlyList<CopyProblem> skipped = drag.Skipped;
        if (skipped.Count == 0)
        {
            return;
        }

        string? reason = skipped[0].Reason;
        string text = skipped.All(problem => problem.Reason == reason)
            ? $"{skipped.Count} skipped ({FileWords.Visible(reason ?? string.Empty)})"
            : $"{skipped.Count} skipped";
        _result = () => CopyRow.ShowSkipped(text, skipped);
        if (!_editRow)
        {
            // Else it shows when the edit's transfer is done.
            ShowLastResult();
            CopyRow.Announce();
        }
    }

    private void ShowLastResult()
    {
        _readingRow = false;
        _editRow = false;
        _result?.Invoke();
    }

    /// <summary>The row goes; the keyboard, if it was on one of its buttons, goes back to the panes.</summary>
    private void ClearRow()
    {
        bool hadKeyboard = CopyRow.IsKeyboardFocusWithin;
        _readingRow = false;
        _editRow = false;
        _result = null;
        CopyRow.Clear();
        if (hadKeyboard)
        {
            RefreshFocus();
        }
    }

    private void OnFinished(CopyReport report)
    {
        if (_disposed)
        {
            return;
        }

        // The summary is the last word: a report still held back is not painted over it.
        DropHeldProgress();
        _copying = _queue?.IsRunning == true;
        if (!_copying)
        {
            _copyTargetFolder = null;
            _workNext = null;
        }

        _percent = null;
        RaiseCopyState();
        if (!report.Nothing)
        {
            _result = () => CopyRow.ShowResult(
                report,
                ReferenceEquals(GoesOn, report) ? $"goes on when {Terminal.TabTitle} is connected again" : null);

            // Not over and over: the last time by itself must have brought something.
            bool goesOn = report.Lost && report.NotCome.Count > 0 && (!report.WentOn || report.GotOn) && State() != FilesState.Gone;
            _cut = goesOn ? (_result, report) : null;
            ShowLastResult();
            CopyRow.Announce();
        }
        else if (_editRow)
        {
            // Only edits ran, and theirs is not this row's result: it says again
            // what it said before their progress, or goes.
            if (_result is null)
            {
                ClearRow();
            }
            else
            {
                ShowLastResult();
            }
        }

        _ = ReadAfterWorkAsync(report.NothingDeleted);
    }

    private async Task ReadAfterWorkAsync(bool nothingDeleted)
    {
        // Now, as a server that does not answer makes the panes wait; and after them, as a pane that is read
        // again says its selection in the status.
        SayNothingDeleted();
        await Task.WhenAll(LeftPane.ReloadAsync(), RightPane.ReloadAsync()).ConfigureAwait(true);
        SayNothingDeleted();

        void SayNothingDeleted()
        {
            if (nothingDeleted && !_disposed)
            {
                ShowStatus("nothing deleted: not everything was copied", "Warn");
            }
        }
    }

    /// <summary>
    /// The row's ×. It does what the row says: work it shows is stopped, an
    /// edit's transfer too; a result is put away, and a save that runs unseen
    /// behind it goes on.
    /// </summary>
    private void StopOrClear()
    {
        if (CopyRow.CanStop && _virtualDrop is { } drop)
        {
            drop.Stop();
            if (_queue?.IsRunning != true)
            {
                return;
            }
        }

        if (CopyRow.CanStop && _queue?.IsRunning == true)
        {
            _queue.Stop();
            if (_workNext is not null)
            {
                // It was stopped before it began: then nothing is left to show but that.
                _workNext = () => CopyRow.ShowText("stopped", canStop: false);
            }

            return;
        }

        _heldPaint?.Stop();
        _heldProgress = null;
        ClearRow();
    }

    private void PanesArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double most = Math.Floor(e.NewSize.Height / 3);
        NotSaved.ListMaxHeight = most;
        CopyRow.ListMaxHeight = most;
    }

    private void Notices_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        KeepPanesInSight();
        if (e.NewSize.Height > e.PreviousSize.Height)
        {
            // The panes' lists report their new height at the end of this same layout.
            _noticesGrew = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _noticesGrew = false);
        }
    }

    /// <summary>
    /// A notice that appears takes the pane's last rows: when the cursor's row
    /// was in sight and is one of them, the list scrolls just enough to keep it.
    /// </summary>
    private void KeepCursorInSight(FilePane pane, ScrollChangedEventArgs e)
    {
        if (!_noticesGrew || !ReferenceEquals(pane, _activePane) || e.ViewportHeightChange >= 0 || e.OriginalSource is not ScrollViewer scroller)
        {
            return;
        }

        int at = CursorIndex(pane);
        double top = e.VerticalOffset - e.VerticalChange;

        // The list scrolls by whole rows, so its offset and its height count rows.
        if (at >= top && at < top + e.ViewportHeight - e.ViewportHeightChange && at + 1 > e.VerticalOffset + e.ViewportHeight)
        {
            scroller.ScrollToVerticalOffset(Math.Ceiling(at + 1 - e.ViewportHeight));
        }
    }

    /// <summary>The pane's cursor: the row its keyboard was on last, by name when the folder was read again since; else the selected one.</summary>
    private int CursorIndex(FilePane pane)
    {
        ItemCollection rows = pane.List.Items;
        if (_cursors.TryGetValue(pane, out FilePane.FileRow? cursor))
        {
            int at = rows.IndexOf(cursor);
            for (int i = 0; at < 0 && i < rows.Count; i++)
            {
                if (rows[i] is FilePane.FileRow row && string.Equals(row.Entry.Name, cursor.Entry.Name, StringComparison.Ordinal))
                {
                    at = i;
                }
            }

            if (at >= 0)
            {
                return at;
            }
        }

        return pane.List.SelectedIndex;
    }

    private void RaiseCopyState()
    {
        foreach (string name in new[] { nameof(HasBadge), nameof(BadgeText), nameof(BadgeBrush), nameof(CloseQuestion), nameof(PillStatus), nameof(ShowsAsksMark), nameof(ShowsFailedMark) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        OnCopyStateForPermissions();
    }

    /// <summary>The terminal tab this file tab was opened from has closed (PLAN.md 7.1).</summary>
    internal void TerminalClosed()
    {
        _terminalClosed = true;
        DragTrace.Write("files terminal closed");
    }

    private FilesState State() => FilesConnection.Next(
        _files.IsConnected,
        _terminalClosed,
        Terminal.IsConnected,
        Terminal.OpensFilesOf(_files));

    private async Task WatchAsync()
    {
        if (_disposed)
        {
            return;
        }

        DateTime now = DateTime.Now;
        if (_day != now.Date)
        {
            _day = now.Date;
            LeftPane.SayChangedTimes(now);
            RightPane.SayChangedTimes(now);
            _searchPage?.SayChangedTimes(now);
        }

        if (CopyRow.CanStop && StoppingWords() is { } words)
        {
            // Asked for here, on the window's thread: said by the queue it could come after the summary, and stay.
            _workWaits?.Invoke(words);
        }
        else if (CopyRow.CanStop && _workNext is { } next && _queue?.StoppingFor is null)
        {
            _workNext = null;
            next();
        }

        FilesState state = State();
        if (state != FilesState.Connected && _lastState == FilesState.Connected)
        {
            foreach (FilePane pane in new[] { LeftPane, RightPane })
            {
                if (pane.Side is RemoteFiles)
                {
                    pane.FolderSizes.Stop();
                }
            }
        }

        switch (state)
        {
            case FilesState.Connected:
                if (_lastState != FilesState.Connected)
                {
                    // The connection is back: the edit's line gives way to the connected one.
                    _lost = null;
                    _editStatus = null;
                    UpdateStatus();
                }

                if (!_reopening && !_copying && GoesOn is { } cut)
                {
                    TryAgain(cut.NotCome, byItself: true);
                }

                break;
            case FilesState.Waiting:
                // The terminal dropped: its next connection is a new chance, so
                // a refusal from before (a reopen tried while the drop was still
                // reported as connected) must not hold it back 15 s.
                _retryAfter = DateTime.MinValue;
                ShowLost($"connection lost · waiting for {Terminal.TabTitle} to reconnect", "Warn");
                break;
            case FilesState.Gone:
                ShowLost(!_terminalClosed && Terminal.IsOnServerOf(_files)
                    ? "connection lost · the session's files command has changed · open Files (SFTP) again"
                    : "connection lost · open Files (SFTP) from a connected tab", "Bad");
                if (GoesOn is not null)
                {
                    _cut = null;
                    if (!_editRow)
                    {
                        ShowLastResult(); // with Try Again
                    }
                }

                break;
            case FilesState.Reopen:
                if (!_reopening && DateTime.UtcNow >= _retryAfter)
                {
                    await ReopenAsync().ConfigureAwait(true);
                    if (_files.IsConnected)
                    {
                        // Its line stays; a channel that ends right after is news again.
                        state = FilesState.Connected;
                    }
                }
                else if (!_reopening && _lastState == FilesState.Connected && !ShowsFailed)
                {
                    ShowLost($"connection lost · {_files.WhyEnded}", "Warn");
                }

                break;
        }

        _lastState = state;
    }

    /// <summary>
    /// The connection is lost, or something else is known of that: said once and not at every look, so that what a
    /// command says meanwhile can be read (PLAN.md 7.1).
    /// </summary>
    private void ShowLost(string words, string brush)
    {
        if (_lost?.Words != words)
        {
            bool news = _lost is null;
            _lost = (words, brush);
            _editStatus = null;
            UpdateStatus();
            if (news)
            {
                // Once for a loss: what comes of it can be read there.
                Live.Announce(StatusLine);
            }
        }
    }

    private async Task ReopenAsync()
    {
        _reopening = true;
        try
        {
            string? refusal = null;
            string command = _files.Command;
            RemoteFiles? files = await Task.Run(() => Terminal.OpenFiles(command, out refusal));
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
                ShowLost($"connection lost · {refusal}", "Warn");
                return;
            }

            // A server that ends every channel at once, or answers each wrongly, is asked every 15 s like one that refuses.
            _retryAfter = DateTime.UtcNow.AddSeconds(15);
            RemoteFiles old = _files;

            // Only the channel ended, with what a pane asked for: why that failed is still the news.
            string? failed = ShowsFailed && old.HasConnection ? _failedStatus : null;
            CopyQueue? queue = _queue;
            _files = files;
            _lost = null;
            _queueFiles = files;
            LeftPane.RemoteName = files.Name;
            RightPane.RemoteName = files.Name;
            if (queue is not null)
            {
                await queue.ReattachAsync(files).ConfigureAwait(true);
            }

            string? wentHome = null;
            foreach (FilePane pane in new[] { LeftPane, RightPane })
            {
                if (pane.Side is not RemoteFiles)
                {
                    continue;
                }

                string folder = pane.Folder;
                pane.Reattach(files);
                if (await pane.GoAsync(folder, quiet: true).ConfigureAwait(true) is { } gone && files.IsConnected &&
                    ReferenceEquals(pane.Side, files) && string.Equals(pane.Folder, folder, StringComparison.Ordinal))
                {
                    // The folder did not come back: really go home, rows and prompt with it.
                    await pane.GoAsync(files.Home).ConfigureAwait(true);
                    wentHome = $"{folder}: {gone} · showing the home folder";
                }
            }

            _ = Task.Run(async () => await old.DisposeAsync().ConfigureAwait(false));
            if (!files.IsConnected)
            {
                ShowLost($"connection lost · {files.WhyEnded}", "Warn");
            }
            else if (wentHome is not null)
            {
                ShowStatus(wentHome, "Warn");
            }
            else if (failed is not null)
            {
                ShowFailed(failed);
            }
            else
            {
                // The connection is back: the edit's line gives way to the connected one.
                _editStatus = null;
                UpdateStatus();
            }
        }
        finally
        {
            _reopening = false;
        }
    }

    private void ActivatePane(FilePane pane)
    {
        bool other = !ReferenceEquals(pane, _activePane);
        _activePane = pane;
        _consoleHadFocus = false;
        if (pane.Side is LocalFiles)
        {
            _lastLocalPane = pane;
        }
        else
        {
            _lastServerPane = pane;
        }

        LeftPane.IsActive = ReferenceEquals(pane, LeftPane);
        RightPane.IsActive = ReferenceEquals(pane, RightPane);
        UpdatePrompt();
        _holdHint &= !other;
        if (other && SelectionShown)
        {
            // The line names a row: this pane's now.
            UpdateStatus();
        }
    }

    private void OnPaneActivated(FilePane pane)
    {
        if (!IsActive && !IsShown)
        {
            // The tab is hidden: its panes must not take the keyboard from the new tab's part.
            // One in sight beside the active tab is pressed before it is the active one itself.
            return;
        }

        ActivatePane(pane);
    }

    private void OnPaneChanged(FilePane pane)
    {
        _holdHint &= pane.Reloading;
        if ((pane.Reloading || !ReferenceEquals(pane, _activePane)) && !SelectionShown)
        {
            // Nobody selected anything in the pane in use: what a command said, or an edit, can still be read (PLAN.md 7.1).
            return;
        }

        // A selection the user moved gives the line back; a reload restoring the
        // same selection does not (PLAN.md 7.1).
        if (_editStatus is not null && !pane.Reloading &&
            !string.Equals(SelectionKey(), _editSelection, StringComparison.Ordinal))
        {
            _editStatus = null;
        }

        if (!_viewerOpen)
        {
            // Else the line is the viewer's: closing it writes this one.
            UpdateStatus();
        }
    }

    private bool _viewerOpen;
    private bool _viewerOpening;
    private FilePane? _viewerPane;

    /// <summary>
    /// Where a link leads: the target's folder and entry, when it is a file, or
    /// null when it is not. A link that cannot be read throws.
    /// </summary>
    private static async Task<(string Folder, FileEntry Entry)?> FollowLinkAsync(IFileSide side, string folder, FileEntry link)
    {
        if (side is RemoteFiles remote)
        {
            string path = remote.Join(folder, link.Name);
            if (await remote.ResolveLinkAsync(path, link, _ => { }).ConfigureAwait(true) is not { } resolved)
            {
                return null;
            }

            // The resolved path is the target's, even when its folder cannot be read.
            string target = resolved.Path;
            int slash = target.LastIndexOf('/');
            string name = slash >= 0 ? target[(slash + 1)..] : target;
            string parent = slash <= 0 ? "/" : target[..slash];
            return (parent, resolved.Entry with { Name = name });
        }

        return await Task.Run<(string Folder, FileEntry Entry)?>(() =>
        {
            // A link here may point to a share: the lookup waits off the UI thread.
            string final = LocalCopy.FinalPath(Path.Combine(folder, link.Name));
            if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                final = @"\\" + final[8..];
            }
            else if (final.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                final = final[4..];
            }

            return LocalFiles.Entry(final) is { Kind: FileKind.File } entry
                ? (Path.GetDirectoryName(final) ?? string.Empty, entry)
                : null;
        }).ConfigureAwait(true);
    }

    /// <summary>F3 View: the row the keyboard is on, whatever is marked, or <paramref name="row"/> (PLAN.md 7.1).</summary>
    private async Task ViewRowAsync(FileEntry? row)
    {
        if (_viewerOpen || _viewerOpening)
        {
            return;
        }

        FilePane pane = row is not null ? _activePane
            : LeftPane.IsKeyboardFocusWithin ? LeftPane
            : RightPane.IsKeyboardFocusWithin ? RightPane
            : _activePane;
        if ((row ?? pane.KeyboardRow) is not { } entry)
        {
            ShowStatus("select a file to view", "Warn");
            return;
        }

        if (entry.Kind is not (FileKind.File or FileKind.Link))
        {
            ShowStatus("only a file can be viewed", "Warn");
            return;
        }

        await ViewAsync(pane, pane.Side, pane.Folder, entry, ShowStatus, () => !_disposed).ConfigureAwait(true);
    }

    /// <summary>Enter or a double-click on a row that opened as no folder, for a link with the reason: what F3 does (PLAN.md 7.1).</summary>
    private async Task ViewOpenedAsync(FilePane pane, FileEntry entry, string? noFolder)
    {
        if (_viewerOpen || _viewerOpening)
        {
            return;
        }

        if (entry.Kind is not (FileKind.File or FileKind.Link))
        {
            ShowStatus("only a file can be viewed", "Warn");
            return;
        }

        await ViewAsync(pane, pane.Side, pane.Folder, entry, ShowStatus, () => !_disposed, noFolder).ConfigureAwait(true);
    }

    /// <summary>
    /// F3's work on one file or link. What it has to say goes to <paramref name="say"/>, a text and
    /// its colour; nothing opens when what asked for it is no longer <paramref name="wanted"/>.
    /// A link that was opened first says <paramref name="noFolder"/>, why it did not, when it leads to no file either.
    /// </summary>
    private async Task ViewAsync(
        FilePane pane,
        IFileSide side,
        string folder,
        FileEntry entry,
        Action<string, string> say,
        Func<bool> wanted,
        string? noFolder = null)
    {
        if (OpensNeighbour(side, folder, entry, say))
        {
            return;
        }

        if (entry.Kind == FileKind.Link)
        {
            // The follow can wait on the server or a share: a second F3
            // meanwhile does nothing.
            (string Folder, FileEntry Entry)? target;
            _viewerOpening = true;
            try
            {
                target = await FollowLinkAsync(side, folder, entry).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                say($"{entry.Name}: {OneLine(ex.Message)}", "Bad");
                return;
            }
            finally
            {
                _viewerOpening = false;
            }

            if (!wanted())
            {
                // The tab or the search window closed while the link was followed: nothing opens.
                return;
            }

            if (target is not { } followed)
            {
                if (noFolder is null)
                {
                    say("only a file can be viewed", "Warn");
                }
                else
                {
                    say($"{entry.Name}: {noFolder}", "Bad");
                }

                return;
            }

            (folder, entry) = followed;
            if (OpensNeighbour(side, folder, entry, say))
            {
                return;
            }
        }

        OpenSelected(pane, side, folder, entry, say, wanted);
    }

    /// <summary>A file opens in the app's viewer, or in the program Settings names.</summary>
    private void OpenSelected(FilePane pane, IFileSide side, string folder, FileEntry entry, Action<string, string> say, Func<bool> wanted)
    {
        if (AppSettings.Current.Viewer.Trim() is { Length: > 0 } viewer)
        {
            _ = OpenWithViewerAsync(side, folder, entry, viewer, say, wanted);
            return;
        }

        // The open waits on the server: a second F3 during it must not open the
        // viewer twice and leave one of every window handler behind (G-3).
        _viewerOpening = true;
        _ = OpenSourceAsync(pane, side, folder, entry, say, wanted);
    }

    private async Task OpenSourceAsync(FilePane pane, IFileSide side, string folder, FileEntry entry, Action<string, string> say, Func<bool> wanted)
    {
        IViewSource source;
        try
        {
            source = side is LocalFiles
                ? await LocalViewSource.OpenAsync(Path.Combine(folder, entry.Name)).ConfigureAwait(true)
                : await RemoteViewSource.OpenAsync(side as RemoteFiles ?? _files, side.Join(folder, entry.Name)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            say($"{entry.Name}: {OneLine(ex.Message)}", "Bad");
            return;
        }
        finally
        {
            _viewerOpening = false;
        }

        if (!wanted())
        {
            // The tab or the search window closed during the open: nothing may be shown from it. Its
            // close waits for the server, so not on the window's thread (vetting G-4).
            _ = Task.Run(() =>
            {
                try
                {
                    source.Dispose();
                }
                catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or InvalidOperationException or IOException)
                {
                    // A source the connection left behind is already gone.
                }
            });
            return;
        }

        await OpenViewerAsync(pane, source).ConfigureAwait(true);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1859:Use concrete types when possible",
        Justification = "Task 7b passes a server source through the same method.")]
    private async Task OpenViewerAsync(FilePane pane, IViewSource source)
    {
        _viewerOpening = false;
        LeaveSearchForViewer();
        _viewerOpen = true;
        _viewerPane = pane;
        ViewerArea.Visibility = Visibility.Visible;
        UpdateLayout(); // the viewer reads as many rows as it has room for
        Viewer.StatusChanged += OnViewerStatus;
        Viewer.Said += ShowStatus;

        // The keyboard first: from the command line it is in the terminal's own
        // window, which would go on typing, and running, behind the file.
        _ = Viewer.Focus();
        Console.Visibility = Visibility.Hidden;
        _viewerScrollShown = 0;
        try
        {
            await Viewer.OpenAsync(source).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"{source.Name}: {OneLine(ex.Message)}", "Bad");
            return;
        }

        OnViewerStatus();
        if (!FindBar.FieldHasKeyboard)
        {
            // Not from a find bar opened while the file was coming.
            _ = Viewer.Focus();
        }
    }

    private void OnViewerStatus()
    {
        if (_viewerOpen)
        {
            (string words, string brush) = WithOlder(Viewer.StatusText, Viewer.HasFailed ? "Bad" : "Dim");
            WriteStatus(words, brush);

            // Their names for a screen reader too.
            ViewerWrap.Content = Viewer.Wrap ? "W Unwrap" : "W Wrap";
            ViewerEncoding.Content = $"E {Viewer.Encoding.ToString().ToLowerInvariant()}";

            // The bar is in bytes: where the screen starts, and how much of
            // the file it shows. A file that fits has nothing to scroll.
            // The bar's scale is fixed while a file is open: taken from the
            // first screen, so the thumb keeps its length while it moves.
            if (_viewerScrollShown <= 0 && Viewer.ShownBytes > 0)
            {
                _viewerScrollShown = Viewer.ShownBytes;
            }

            long shown = Math.Max(1, _viewerScrollShown);
            double most = Math.Max(0, Viewer.Length - shown);
            _viewerScrollSync = true;
            ViewerScroll.Maximum = most;
            // The thumb's length is the viewport's share of the range; in a big
            // file that is a pixel or two, so the viewport is made large enough
            // for the 56 px thumb the other scroll bars have.
            double track = ViewerScroll.ActualHeight;
            double least = track > 2 * 56 ? 56 * most / (track - 56) : 0;
            ViewerScroll.ViewportSize = Math.Max(shown, least);
            ViewerScroll.LargeChange = shown;
            if (!ViewerScroll.IsMouseCaptureWithin)
            {
                // Not under a drag: the thumb is the hand's then.
                ViewerScroll.Value = Math.Min(most, Viewer.Top);
            }
            ViewerScroll.Visibility = most > 0 ? Visibility.Visible : Visibility.Collapsed;
            _viewerScrollSync = false;
        }
    }

    private bool _viewerScrollSync;
    private long _viewerScrollShown;

    /// <summary>The thumb's least length depends on the bar's height.</summary>
    private void ViewerScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewerScrollShown = 0; // another height shows another share of the file
        OnViewerStatus();
    }

    private void ViewerScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_viewerScrollSync && _viewerOpen)
        {
            Viewer.GoTo((long)e.NewValue);
        }
    }

    private void CloseViewer()
    {
        if (!_viewerOpen)
        {
            return;
        }

        _viewerOpen = false;
        Viewer.StatusChanged -= OnViewerStatus;
        Viewer.Said -= ShowStatus;
        FindBar.Close();
        Viewer.Close();
        Console.Visibility = Visibility.Visible;
        _viewerPane?.FocusRowInSight();
        _viewerPane = null;
        ViewerArea.Visibility = Visibility.Collapsed;
        UpdateStatus();
        ReturnToSearch();
    }

    /// <summary>Where a server file's view copy goes: SSH_VIEW_DIR, else <c>view</c> in the folder of this PC (PLAN.md 4.7).</summary>
    public static string ViewRoot =>
        Environment.GetEnvironmentVariable("SSH_VIEW_DIR") is { Length: > 0 } given
            ? given
            : Path.Combine(AppFolders.Local, "view");

    /// <summary>A server file's copy for the viewer program: as the app wrote it, null when it did not come whole, and when that was.</summary>
    private sealed record ViewCopy(string Path, (long Length, DateTime LastWriteUtc)? Written, long Ticks);

    /// <summary>The copies this tab made for the viewer program; they go with it.</summary>
    private readonly List<ViewCopy> _viewCopies = [];

    /// <summary>A program gets this long to start and open its copy.</summary>
    private static readonly TimeSpan ViewerStarts = TimeSpan.FromSeconds(10);

    /// <summary>Off the window's thread; the app's end waits for all but those a program may still be about to open.</summary>
    private static void DeleteViewCopies(IReadOnlyCollection<ViewCopy> copies)
    {
        long old = Environment.TickCount64 - (long)ViewerStarts.TotalMilliseconds;
        foreach (IGrouping<bool, ViewCopy> group in copies.GroupBy(copy => copy.Ticks > old))
        {
            Task deleting = Task.Run(async () =>
            {
                if (group.Key)
                {
                    await Task.Delay(ViewerStarts).ConfigureAwait(false);
                }

                foreach (ViewCopy copy in group)
                {
                    DeleteViewCopy(copy);
                }
            });
            if (!group.Key)
            {
                AddEnd(deleting);
            }
        }
    }

    /// <summary>Only what the app wrote, as it wrote it, and only while no program has it open; the start's clean-up takes the rest.</summary>
    private static void DeleteViewCopy(ViewCopy copy)
    {
        try
        {
            // Opens only when nobody else has it open, and nobody else can open it until it is gone.
            using (var stream = new FileStream(copy.Path, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                if (copy.Written is { } written && (stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle)) != written)
                {
                    return;
                }

                File.Delete(copy.Path);
            }

            Directory.Delete(Path.GetDirectoryName(copy.Path)!); // not when somebody put something else there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Open, or gone already.
        }
    }

    /// <summary>The server's files on their way to the viewer program.</summary>
    private readonly HashSet<string> _fetching = [];

    /// <summary>F3 with a viewer set: hand the file to that program (PLAN.md 5, 7.1).</summary>
    private async Task OpenWithViewerAsync(IFileSide side, string folder, FileEntry entry, string viewer, Action<string, string> say, Func<bool> wanted)
    {
        string program = Path.GetFileName(viewer);
        if (side is not LocalFiles && FileNames.WindowsProblem(entry.Name) is { } problem)
        {
            say($"{entry.Name}: {problem}", "Bad");
            return;
        }

        if (side is LocalFiles)
        {
            EditorLauncher.OpenViewer(viewer, Path.Combine(folder, entry.Name), message => say(message, "Bad"));
            say($"viewing {entry.Name} in {program}", "Dim");
            return;
        }

        if (entry.Size >= 64L * 1024 * 1024)
        {
            say($"{entry.Name}: 64 MB or more · too big to view in a program", "Bad");
            return;
        }

        RemoteFiles remote = side as RemoteFiles ?? _files;
        string remotePath = remote.Join(folder, entry.Name);
        say($"fetching {entry.Name} …", "Dim");
        if (!_fetching.Add(remotePath))
        {
            // Asked for once more while it is on its way.
            return;
        }

        string viewFolder = Path.Combine(ViewRoot, Guid.NewGuid().ToString("N")[..8]);
        string target = Path.Combine(viewFolder, entry.Name);
        (long, DateTime)? written = null;
        try
        {
            Directory.CreateDirectory(viewFolder);
            written = await Task.Run(() =>
            {
                using Renci.SshNet.SftpClient channel = remote.OpenCopyChannel();
                using (FileStream stream = File.Create(target))
                {
                    channel.DownloadFile(remotePath, stream);
                }

                var info = new FileInfo(target);
                return (info.Length, info.LastWriteTimeUtc);
            }).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or SshException or System.Net.Sockets.SocketException)
        {
            say($"{entry.Name}: {OneLine(ex.Message)}", "Bad");
            return;
        }
        finally
        {
            _ = _fetching.Remove(remotePath);
            var copy = new ViewCopy(target, written, Environment.TickCount64);
            if (_disposed)
            {
                DeleteViewCopies([copy]); // the tab closed while it came
            }
            else
            {
                _viewCopies.Add(copy);
            }
        }

        if (!wanted())
        {
            // The tab or the search window closed while the copy came: nothing opens.
            return;
        }

        EditorLauncher.OpenViewer(viewer, target, message => say(message, "Bad"));
        say($"viewing {entry.Name} in {program}", "Dim");
    }

    /// <summary>
    /// The viewer's keys, wherever in the tab the keyboard is: the find bar's, then the letters typed into its field, which
    /// are nobody else's (q closes the viewer, w and e change it).
    /// </summary>
    private bool ViewerKey(KeyEventArgs e)
    {
        if (FindBar.HandleKey(e))
        {
            return true;
        }

        if (FindBar.FieldHasKeyboard && e.Key is < Key.F1 or > Key.F24)
        {
            return false;
        }

        KeyMap keys = AppSettings.Current.KeyMap;
        bool viewKey = keys.Matches(KeyCommand.FileView, e);
        if (viewKey && IsHeld(e))
        {
            // The F3 that opened it, still down.
            return true;
        }

        if (e.Key is Key.Escape or Key.Q || viewKey)
        {
            CloseViewer();
            return true;
        }

        if ((e.Key == Key.F && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Control) || keys.Matches(KeyCommand.Find, e))
        {
            FindBar.Open();
            return true;
        }

        return Viewer.HandleKey(e);
    }

    /// <summary>The keyboard is on something the open viewer covers: a pane or the command line.</summary>
    private bool CoveredHasKeyboard =>
        LeftPane.IsKeyboardFocusWithin || RightPane.IsKeyboardFocusWithin || Console.IsKeyboardFocusWithin;

    /// <summary>The keyboard goes to the open find bar's field, else to the viewer's text.</summary>
    private void FocusViewer() => _ = FindBar.IsOpen ? FindBar.FocusField() : Viewer.Focus();

    internal void OpenFind()
    {
        if (_viewerOpen)
        {
            FindBar.Open();
        }
    }

    private void ViewerFindOpen_Click(object sender, RoutedEventArgs e) => FindBar.Open();

    private void ViewerClose_Click(object sender, RoutedEventArgs e) => CloseViewer();

    private void ViewerWrap_Click(object sender, RoutedEventArgs e)
    {
        Viewer.Wrap = !Viewer.Wrap;
        OnViewerStatus();
    }

    private void ViewerEncoding_Click(object sender, RoutedEventArgs e)
    {
        Viewer.Encoding = ViewerText.Next(Viewer.Encoding);
        OnViewerStatus();
    }

    private void UpdateStatus()
    {
        if ((_activePane.LateFolder ?? OtherPane(_activePane).LateFolder) is { } late)
        {
            // Until it is there, whatever else could be said; the pane in use's first.
            WriteStatus($"opening {(late.Length == 0 ? "the drives" : late)} …", "Dim");
            _selectionStatus = StatusLine.Text;
            return;
        }

        if (_viewerOpen && _lost is null && _files.IsConnected)
        {
            OnViewerStatus(); // the line is the open file's
            return;
        }

        // While a server file is being edited its line stays: the plan's text,
        // not the connected line a reload of the panes would put back.
        if (_edits is { AnyOpen: true } && _editStatus is { Text.Length: > 0 } edit)
        {
            (string text, string colour) = WithOlder(edit.Text, edit.Brush);
            WriteStatus(text, colour);
            return;
        }

        (string words, string brush) = _lost ??
            (_files.IsConnected ? WithOlder($"connected · {_files.Name}", "Dim") : ($"connection lost · {_files.WhyEnded}", "Warn"));
        WriteStatus(words + SelectionWords(_activePane) + (_holdHint ? " · hold the right button for the menu" : string.Empty), brush);
        _selectionStatus = StatusLine.Text;
    }

    /// <summary>
    /// The lines that stay, with the warning while the connection uses older algorithms (PLAN.md 7.1): this tab may be
    /// all that is left of it.
    /// </summary>
    private (string Text, string Brush) WithOlder(string text, string brush) =>
        _files is { IsConnected: true, OlderWarning: { Length: > 0 } older } ? (text + older, brush == "Bad" ? brush : "Warn") : (text, brush);

    /// <summary>What a pane could not do, and why.</summary>
    private void ShowFailed(string message)
    {
        ShowStatus(message, "Bad");
        _failedStatus = StatusLine.Text;
    }

    /// <summary>The line still says what a pane could not do.</summary>
    private bool ShowsFailed => _failedStatus.Length > 0 && StatusLine.Text == _failedStatus;

    /// <summary>What a command, a pane or an edit has to say; a screen reader hears what was refused or failed.</summary>
    private void ShowStatus(string text, string brush)
    {
        WriteStatus(text, brush);
        if (brush is "Warn" or "Bad")
        {
            Live.Announce(StatusLine);
        }
    }

    /// <summary>The line without a word to a screen reader: the usual one and the viewer's are written anew with every row the keyboard passes.</summary>
    private void WriteStatus(string text, string brush)
    {
        // Newer than the clipboard's word, which does not come back over it.
        _heldTimer.Stop();
        _underHeld = null;
        string line = FileWords.Visible(text);
        if (StatusLine.Text != line)
        {
            // What was said last is gone from the line: once more there, it is said once more.
            Live.Announce(StatusLine, routine: true);
        }

        StatusLine.Text = line;
        StatusLine.Foreground = (Brush)(TryFindResource(brush) ?? Brushes.Gray);
        ShowWholeLine();
    }

    /// <summary>The one place the key row, the keyboard, the command line and (Task 5) the menu call.</summary>
    public void RunKey(KeyCommand command) => RunKey(command, null);

    /// <summary>The menu commands of the pane in use, for the list of all commands (PLAN.md 7).</summary>
    internal IEnumerable<MenuItem> CommandItems() => _activePane.CommandItems();

    /// <summary><see cref="RunKey(KeyCommand)"/> does it; the other keys of the tab only move the keyboard or mark a row.</summary>
    internal static bool Runs(KeyCommand command) => RowCommands.Contains(command) || MoreCommands.Contains(command);

    /// <summary>Why none of the commands can be run now: the viewer lies over the panes.</summary>
    internal string? CommandsHeld => _viewerOpen ? "the viewer is open" : null;

    /// <summary>A terminal's menu command that the open viewer has too, with why it cannot run now; null for any other.</summary>
    internal (string? Why, Action Run)? InViewer(string id) => !_viewerOpen ? null : id switch
    {
        "TabMenuCopy" => (Viewer.HasSelection ? null : "nothing selected", Viewer.Copy),
        "TabMenuFind" => (null, OpenFind),
        _ => null,
    };

    /// <summary>What the last command said has had its time (PLAN.md 7.1).</summary>
    private void PutAwayMessage()
    {
        if (!SelectionShown && !_viewerOpen)
        {
            UpdateStatus();
        }
    }

    private readonly DispatcherTimer _heldTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    /// <summary>What the line said before the clipboard's word, while that stands there.</summary>
    private (string Text, Brush Brush)? _underHeld;

    /// <summary>What the command line's copy or paste could not do, for a few seconds as in a terminal tab; null when one has worked.</summary>
    private void OnClipboardHeld(string? undone)
    {
        if (undone is null)
        {
            EndHeld();
            return;
        }

        var under = _underHeld ?? (StatusLine.Text, StatusLine.Foreground);
        ShowStatus("another program holds the clipboard · " + undone, "Warn");
        _underHeld = under;
        _heldTimer.Start();
    }

    private void EndHeld()
    {
        if (!_disposed && _underHeld is var (text, brush))
        {
            ShowStatus(text, "Dim");
            StatusLine.Foreground = brush;
            if (SelectionShown && !_viewerOpen)
            {
                UpdateStatus(); // the selection's line, or a folder that opens: as it is now, not as it was under the word
            }
        }
    }

    /// <summary><paramref name="row"/>: the one the row menu is for, which its View and Edit take wherever the keyboard is.</summary>
    private void RunKey(KeyCommand command, FileEntry? row)
    {
        if (_naming)
        {
            return;
        }

        PutAwayMessage();

        if (ActsOnRows(command))
        {
            // Also from the path field: what is asked now is about the rows, and the heading must name their folder.
            _activePane.ShowPath();
        }

        switch (command)
        {
            case KeyCommand.FileRename:
                BeginName(NameMode.Rename);
                return;
            case KeyCommand.FileView:
                _ = ViewRowAsync(row);
                return;
            case KeyCommand.FileEdit:
                _ = EditRowAsync(row);
                return;
            case KeyCommand.FileCopy:
                CopySelection(FileWork.Copy);
                return;
            case KeyCommand.FileMove:
                CopySelection(FileWork.Move);
                return;
            case KeyCommand.FileNewFolder:
                BeginName(NameMode.NewFolder);
                return;
            case KeyCommand.FileDelete:
                BeginDelete();
                return;
            case KeyCommand.FileLeftSide:
                LeftPane.OpenSideMenuByKey();
                return;
            case KeyCommand.FileRightSide:
                RightPane.OpenSideMenuByKey();
                return;
            case KeyCommand.FileSwapSides:
                SwapSides();
                return;
            case KeyCommand.FileSameFolder:
                _ = ShowSameFolderAsync();
                return;
            case KeyCommand.FileBack:
                _ = GoInHistoryAsync(_activePane, back: true);
                return;
            case KeyCommand.FileForward:
                _ = GoInHistoryAsync(_activePane, back: false);
                return;
            case KeyCommand.FileMarkPattern:
                OpenPattern(mark: true);
                return;
            case KeyCommand.FileUnmarkPattern:
                OpenPattern(mark: false);
                return;
            case KeyCommand.FileInvertMarks:
                _activePane.InvertMarks();
                return;
            case KeyCommand.FileCopyName:
                CopyNames(paths: false);
                return;
            case KeyCommand.FileCopyPath:
                CopyNames(paths: true);
                return;
            case KeyCommand.FileNameToLine:
                NamesToLine();
                return;
            case KeyCommand.FileNewFile:
                BeginName(NameMode.NewFile);
                return;
            case KeyCommand.FileSearch:
                OpenSearch(_activePane);
                return;
            case KeyCommand.FileSynchronise:
                OpenSynchronise();
                return;
            case KeyCommand.FileOpenTerminal:
                OpenTerminalHere(_activePane);
                return;
            case KeyCommand.FileReload:
                _ = Task.WhenAll(LeftPane.ReloadAsync(), RightPane.ReloadAsync());
                return;
            case KeyCommand.FileFilter:
                _activePane.OpenFilter();
                return;
            case KeyCommand.FilePermissions:
                OpenPermissions(_activePane);
                return;
            case KeyCommand.FileFavourites:
                OpenFavourites(_activePane);
                return;
            case KeyCommand.FileCompare:
                _ = CompareAsync();
                return;
        }
    }

    /// <summary>The tab's keys that have no button, wherever its keyboard is.</summary>
    private static readonly KeyCommand[] MoreCommands =
    [
        KeyCommand.FileLeftSide,
        KeyCommand.FileRightSide,
        KeyCommand.FileReload,
        KeyCommand.FileSwapSides,
        KeyCommand.FileSameFolder,
        KeyCommand.FileBack,
        KeyCommand.FileForward,
        KeyCommand.FileCopyName,
        KeyCommand.FileCopyPath,
        KeyCommand.FileNameToLine,
        KeyCommand.FileNewFile,
        KeyCommand.FileFilter,
        KeyCommand.FileFavourites,
        KeyCommand.FileCompare,
        KeyCommand.FilePermissions,
        KeyCommand.FileSearch,
        KeyCommand.FileSynchronise,
        KeyCommand.FileOpenTerminal,
    ];

    /// <summary>
    /// Done once however long the key is held: repeated, a swap would end on either side, a name would
    /// land on the command line several times and F4 would open editor after editor.
    /// </summary>
    internal static bool OncePerPress(KeyCommand command) => command is not (KeyCommand.FileBack or KeyCommand.FileForward);

    /// <summary>
    /// The key was down before, by Windows' own word. WPF knows only of its own windows: a key pressed on the command line can
    /// still be down when the keyboard comes here, and one let go in another program, an editor F4 opened say, is up again.
    /// </summary>
    internal static bool IsHeld(KeyEventArgs e)
    {
        const int KeyDownMessage = 0x0100;
        const int SysKeyDownMessage = 0x0104;
        MSG pressed = ComponentDispatcher.CurrentKeyboardMessage;
        return pressed.message is KeyDownMessage or SysKeyDownMessage ? ((long)pressed.lParam & (1L << 30)) != 0 : e.IsRepeat;
    }

    /// <summary>The commands for the selected rows or a new one: not from the filter's field, where they are being looked for.</summary>
    private static bool ActsOnRows(KeyCommand command) =>
        RowCommands.Contains(command) || command is KeyCommand.FileCopyName or KeyCommand.FileCopyPath or
            KeyCommand.FileNameToLine or KeyCommand.FileNewFile or KeyCommand.FilePermissions;

    /// <summary>The commands the key row shows, in its order.</summary>
    private static readonly KeyCommand[] RowCommands =
    [
        KeyCommand.FileRename,
        KeyCommand.FileView,
        KeyCommand.FileEdit,
        KeyCommand.FileCopy,
        KeyCommand.FileMove,
        KeyCommand.FileNewFolder,
        KeyCommand.FileDelete,
    ];

    private void BeginName(NameMode mode)
    {
        FilePane pane = _activePane;
        if (pane.Side is LocalFiles && pane.Folder.Length == 0)
        {
            ShowStatus(
                mode switch
                {
                    NameMode.Rename => "a drive cannot be renamed",
                    NameMode.NewFolder => "the drives cannot take a folder",
                    _ => "the drives cannot take a file",
                },
                "Warn");
            return;
        }

        FileEntry? entry = null;
        if (mode == NameMode.Rename)
        {
            IReadOnlyList<FileEntry> selected = pane.Selected;
            if (selected.Count > 1)
            {
                OpenRenames(pane);
                return;
            }

            if (selected.Count == 0)
            {
                ShowStatus("select one file to rename", "Warn");
                return;
            }

            entry = selected[0];
            if (pane.Side is LocalFiles && FileNames.WindowsProblem(entry.Name) is { } oldProblem)
            {
                ShowStatus($"{FileWords.Visible(entry.Name)}: {oldProblem}", "Bad");
                return;
            }
        }

        _nameMode = mode;
        _namePane = pane;
        _nameFolder = pane.Folder;
        _nameEntry = entry;
        _nameSide = pane.Side;
        _naming = true;
        KeyRow.Visibility = Visibility.Collapsed;
        NameRow.Visibility = Visibility.Visible;
        if (mode == NameMode.Rename)
        {
            string name = entry!.Name;
            NameLabel.Text = $"rename {FileWords.Visible(name)} to";
            NameField.Text = name;
            int dot = name.LastIndexOf('.');
            if (entry.Kind == FileKind.Folder || dot <= 0)
            {
                NameField.SelectAll();
            }
            else
            {
                NameField.Select(0, dot);
            }
        }
        else
        {
            NameLabel.Text = $"new {(mode == NameMode.NewFile ? "file" : "folder")} in {FileWords.Visible(pane.Folder)}";
            NameField.Text = string.Empty;
        }

        NameField.Focus();
    }

    private async Task CommitNameAsync()
    {
        if (!_naming)
        {
            return;
        }

        FilePane pane = _namePane!;
        string folder = _nameFolder;
        string newName = NameField.Text;
        if (newName.Length == 0)
        {
            ShowStatus("the name is empty", "Warn");
            return;
        }

        NameMode mode = _nameMode;
        FileEntry? entry = _nameEntry;

        // The server's side as it is now: the tab may have connected again while the name was typed.
        IFileSide side = _nameSide is RemoteFiles ? _files : _nameSide ?? pane.Side;
        _naming = false;
        NameRow.Visibility = Visibility.Collapsed;
        KeyRow.Visibility = Visibility.Visible;
        if (mode == NameMode.NewFile)
        {
            await MakeAndEditAsync(pane, side, folder, newName).ConfigureAwait(true);
            return;
        }

        // At once, not when the server has answered: the user may be typing in the filter by then.
        pane.FocusList();
        try
        {
            if (mode == NameMode.Rename)
            {
                await side.RenameAsync(folder, entry!.Name, newName).ConfigureAwait(true);
                FollowRename(side, side.Join(folder, entry.Name), side.Join(folder, newName));
            }
            else
            {
                await side.MakeFolderAsync(folder, newName).ConfigureAwait(true);
            }

            // The name is selected only where it is: by now the pane may show, or be opening, another folder.
            await ReloadSideAsync(local: side is LocalFiles, pane.Shows(side is LocalFiles, folder) ? pane : null, newName).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or ObjectDisposedException or InvalidOperationException)
        {
            // "already there" is said of the new name; anything else may be about either.
            string reason = OneLine(ex.Message);
            string about = mode == NameMode.Rename && reason != "already there" ? $"{entry!.Name} to {newName}" : newName;
            ShowStatus($"{about}: {reason}", "Bad");
            NameAgain(pane, side, folder, mode, entry, newName);
        }
    }

    /// <summary>A refused name is back in its field, unless the user has gone on to something else meanwhile.</summary>
    private void NameAgain(FilePane pane, IFileSide side, string folder, NameMode mode, FileEntry? entry, string name)
    {
        if (_disposed || _naming || _viewerOpen || !ReferenceEquals(_activePane, pane) || !pane.List.IsKeyboardFocusWithin ||
            !pane.Shows(side is LocalFiles, folder) ||
            (entry is not null && !(pane.Selected is [var selected] && string.Equals(selected.Name, entry.Name, StringComparison.Ordinal))))
        {
            return;
        }

        BeginName(mode);
        if (_naming)
        {
            NameField.Text = name;
            NameField.CaretIndex = name.Length;
        }
    }

    /// <summary>A pane that shows the renamed folder or one inside it, or is on its way there, goes along to its new path.</summary>
    private void FollowRename(IFileSide side, string was, string now)
    {
        bool local = side is LocalFiles;
        foreach (FilePane pane in new[] { LeftPane, RightPane }.Where(pane => IsSide(pane.Side, local)))
        {
            if (pane.GoesTo is { } folder && IsInFolder(local, folder, was))
            {
                _ = pane.GoAsync(now + folder[was.Length..]);
            }
        }
    }

    /// <summary>The name is given up; <paramref name="focus"/>: the pane gets the keyboard, else it is somewhere already.</summary>
    private void CancelName(bool focus)
    {
        if (!_naming)
        {
            return;
        }

        _naming = false;
        NameRow.Visibility = Visibility.Collapsed;
        KeyRow.Visibility = Visibility.Visible;
        if (focus)
        {
            _namePane?.FocusList();
        }
    }

    private void NameField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
        {
            return;
        }

        e.Handled = true;
        if (IsHeld(e))
        {
            // Held on from the question it answered, or from another program: one press does one thing.
            return;
        }

        if (e.Key == Key.Enter)
        {
            _ = CommitNameAsync();
        }
        else
        {
            CancelName(focus: true);
        }
    }

    private void NameField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!FilePane.ComesBack(NameField, e))
        {
            CancelName(focus: false);
        }
    }

    private static string OneLine(string message)
    {
        string line = FileWords.Reason(message);
        return line.Length == 0 ? "it did not work" : line;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_favourites is { IsOpen: true } || LeftPane.MenuIsOpen || RightPane.MenuIsOpen)
        {
            // An open menu's keys come through the tab first: Escape closes the menu and stops no copy.
            return;
        }

        if (_naming)
        {
            // The name field owns the keyboard: Escape cancels the name, not a copy.
            return;
        }

        if (StillCloses(e))
        {
            e.Handled = true;
            return;
        }

        if (_viewerOpen)
        {
            if (!ViewerKey(e) && (e.Key == Key.System || !CoveredHasKeyboard))
            {
                return;
            }

            // Taken also when it is nobody's: a pane behind the viewer that still
            // has the keyboard must not go up a folder on Backspace.

            e.Handled = true;
            return;
        }

        // Before a copy's Escape: this one shows the pane's hidden rows again (PLAN.md 7.1).
        if (LeftPane.FilterKey(e) || RightPane.FilterKey(e))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && RowButtonHasKeyboard)
        {
            // One press does one thing: the next one, in the list, stops a copy.
            e.Handled = true;
            _activePane.FocusRowInSight();
            return;
        }

        // The file tab's keys are the Keyboard page's (PLAN.md 5); Escape and
        // the command line's Tab stay fixed.
        KeyMap keys = AppSettings.Current.KeyMap;
        bool inFilter = LeftPane.FilterHasKeyboard || RightPane.FilterHasKeyboard;
        bool inConsole = Console.IsKeyboardFocusWithin;
        if (keys.Matches(KeyCommand.FilePanes, e))
        {
            e.Handled = true;
            _activePane.FocusRowInSight();
            return;
        }

        if (keys.Matches(KeyCommand.FileCommandLine, e))
        {
            e.Handled = true;
            Console.FocusConsole();
            return;
        }

        foreach (KeyCommand command in RowCommands.Concat(MoreCommands))
        {
            if (keys.Matches(command, e))
            {
                if ((inFilter || (e.Key == Key.Delete && e.OriginalSource is TextBox)) && ActsOnRows(command))
                {
                    // The field's own, a Delete say, in a path field too: the files are the list's.
                    return;
                }

                e.Handled = true;
                if (!(IsHeld(e) && OncePerPress(command)))
                {
                    RunKey(command);
                }

                return;
            }
        }

        if (e.Key == Key.Escape && inConsole)
        {
            // The command line's own Escape empties its line.
            return;
        }

        // Before a copy's: the folder on its way was asked for last. In a path field only its own pane's.
        if (e.Key == Key.Escape && !e.IsRepeat && !(e.OriginalSource is DependencyObject at && Console.IsAncestorOf(at)) &&
            (_activePane.GiveUpOpening() || (e.OriginalSource is not TextBox && OtherPane(_activePane).GiveUpOpening())))
        {
            e.Handled = true;
            return;
        }

        // Not held on from the press that closed a filter: one press does one thing. In a field, or on the
        // command line (WPF's focus is nowhere then), it is theirs. A copy goes before a change of permissions.
        if (e.Key == Key.Escape && (_copying || _virtualDrop is not null || _permissionsDone is not null) && !e.IsRepeat && e.OriginalSource is not TextBox &&
            !(e.OriginalSource is DependencyObject from && Console.IsAncestorOf(from)))
        {
            e.Handled = true;
            if (_copying)
            {
                StopCopies();
            }
            else if (_virtualDrop is { } drop)
            {
                drop.Stop();
            }
            else
            {
                StopChangingPermissions();
            }

            return;
        }

        if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None && inConsole)
        {
            // Tab completes in the command line.
            return;
        }

        if (keys.Matches(KeyCommand.FileOtherPane, e))
        {
            e.Handled = true;
            StepKeyboard(back: false);
        }
        else if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Shift && !inConsole && RowButtons().Length > 0)
        {
            e.Handled = true;
            StepKeyboard(back: true);
        }
    }

    /// <summary>A button of the rows over the key row has the keyboard.</summary>
    internal bool RowButtonHasKeyboard => Notices.IsKeyboardFocusWithin;

    /// <summary>
    /// The buttons of the rows over the key row that can be pressed now, as they stand on the screen. Not the copy row's ×
    /// before its list is open: Tab and Enter typed on after a copy's questions would stop the copy, or close the row before
    /// its names were read. Nor a row that has only its ×: Tab would stop there on its way between the panes.
    /// </summary>
    private Button[] RowButtons()
    {
        static IEnumerable<Button> In(DependencyObject part) => LogicalTreeHelper.GetChildren(part).OfType<DependencyObject>()
            .SelectMany(child => child is Button button ? [button] : In(child));
        return [.. Notices.Children.OfType<UserControl>().SelectMany(row =>
        {
            Button[] shown = [.. In(row)
                .Where(button => button is { IsVisible: true, IsEnabled: true } && (CopyRow.ListArea.IsVisible || !ReferenceEquals(button, CopyRow.CloseButton)))
                .OrderBy(button => button.TranslatePoint(default, row).X)];
            return shown is [{ Content: "×" }] ? [] : shown;
        })];
    }

    /// <summary>The keyboard goes round: the left pane, the right one, the rows' buttons while there are any (PLAN.md 7.1).</summary>
    private void StepKeyboard(bool back)
    {
        Button[] buttons = RowButtons();
        int button = Array.IndexOf(buttons, Keyboard.FocusedElement);
        int at = button >= 0 ? 2 + button : ReferenceEquals(_activePane, LeftPane) ? 0 : 1;
        int stops = 2 + buttons.Length;
        int to = (at + (back ? stops - 1 : 1)) % stops;
        if (to >= 2)
        {
            _ = buttons[to - 2].Focus();
            return;
        }

        ActivatePane(to == 0 ? LeftPane : RightPane);
        _activePane.FocusRowInSight();
    }
}
