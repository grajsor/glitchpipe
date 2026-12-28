using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>One side of the file tab (PLAN.md 7.1).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "A stopped list's token has no timer to free; StopWatching ends the last one.")]
public partial class FilePane : UserControl
{
    // Replaced whole on each read: one reset for the list, not a notice per row (50,000 entries, PLAN.md 7.1).
    private FileRowList _every = new([]);

    /// <summary>The rows shown: <see cref="_every"/> itself, or what fits the filter.</summary>
    private FileRowList _rows;
    private FileSort _sort = FileSort.Name;
    private bool _descending;
    private FileSort _builtSort = FileSort.Name;
    private bool _builtDescending;
    private int _generation;

    /// <summary>A newer folder and closing the tab cancel the listing instead of waiting for it.</summary>
    private CancellationTokenSource? _listStop;
    private string? _selectAfter;
    private FileRow? _cursor;

    /// <summary>Kept so that marking need not search <see cref="_rows"/>.</summary>
    private int _cursorIndex = -1;
    private bool _syncing;
    private bool _focusing;
    private bool _marking;

    /// <summary>The last selection change came with Ctrl or Shift, so even one selected row is a mark (PLAN.md 7.1).</summary>
    private bool _picked;
    private bool _opening;
    private bool _reloadAfter;
    private IFileSide? _builtSide;
    private Point? _dragStart;
    private FileRow? _dragRow;
    private FileRow[] _dragSelected = [];
    private string _dragFolder = string.Empty;

    /// <summary>The last left-button press: a second press opens a row only if it is the same row of the same folder.</summary>
    private (string Folder, string Name)? _pressed;

    // This PC's folder is watched; a change rereads it, at most every 500 ms (PLAN.md 7.1).
    private readonly DispatcherTimer _changed = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private FolderWatcher? _watcher;

    private DateTime _listedFrom;

    /// <summary>Set to the shown folder when Windows says it cannot watch it.</summary>
    private string? _unwatched;

    /// <summary>The pane the watcher reports to: it changes when the panes swap.</summary>
    private StrongBox<FilePane>? _watchedBy;
    private bool _changedWhileHidden;

    // The tab has closed: no listing and no watcher may start again.
    private bool _stopped;

    public FileView? Owner { get; set; }

    /// <summary>
    /// Gives the source and target pane, their sides, the source folder, the entries, the target folder, and true to
    /// move.
    /// </summary>
    public event Action<FilePane, FilePane, IFileSide, IFileSide, string, IReadOnlyList<FileEntry>, string, bool>? RowsDropped;

    /// <summary>Whatever comes of the drop, what the status line said before is outdated.</summary>
    public event Action? DropTaken;

    /// <summary>From Explorer: the target pane, side and folder, and the paths.</summary>
    public event Action<FilePane, IFileSide, string, IReadOnlyList<string>>? PathsDropped;

    /// <summary>Files that are on no disk: the program provides them only until this returns.</summary>
    public event Action<FilePane, IFileSide, string, System.Runtime.InteropServices.ComTypes.IDataObject>? VirtualDropped;

    /// <summary>True asks for the server.</summary>
    public event Action<FilePane, bool>? SideRequested;

    /// <summary>The argument is the drive's root, such as <c>D:\</c>.</summary>
    public event Action<FilePane, string>? DriveRequested;

    public FilePane()
    {
        _rows = _every;
        InitializeComponent();
        InitMarking();
        InitPattern();
        InitFilter();
        InitColumns();

        // When rows are rebuilt during a drag, a drop goes nowhere until the drag has looked again.
        RowsBuilt += _ => ForgetDrop();
        _changed.Tick += (_, _) => Faults.Quiet(OnChangedAsync(), "a folder's re-read");
        AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(Heading_Click));
    }

    public IFileSide Side { get; private set; } = null!;

    public string RemoteName { get; set; } = "server";

    public string? LastFailure { get; private set; }

    private StringComparison NameComparison =>
        Side is LocalFiles ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string Folder { get; private set; } = string.Empty;

    public IReadOnlyList<FileEntry> Selected => List.SelectedItems
        .OfType<FileRow>()
        .Where(row => !row.IsUp)
        .Select(row => row.Entry)
        .ToList();

    public bool IsActive
    {
        set => Frame.BorderBrush = (Brush)(TryFindResource(value ? "Acc" : "Line") ?? Brushes.Transparent);
    }

    public event Action<FilePane>? SelectionChanged;

    public event Action<FilePane>? Activated;

    public event Action<string>? Failed;

    public event Action? FolderChanged;

    /// <summary>The rows were rebuilt: another folder, or a reread found changes.</summary>
    public event Action<FilePane>? RowsBuilt;

    /// <summary>
    /// Enter or double-click on a file, or on a link that did not open as a folder (the text says why, else null). The
    /// tab shows it as F3 does (PLAN.md 7.1).
    /// </summary>
    public event Action<FilePane, FileEntry, string?>? FileOpened;

    /// <summary>The star button (PLAN.md 7.1).</summary>
    public event Action<FilePane>? StarClicked;

    /// <summary>All the folder's rows, including <c>..</c> and those the filter hides.</summary>
    internal IReadOnlyList<FileRow> EveryRow => _every;

    /// <summary>The row menu asked for a key; the tab runs it as if it were pressed.</summary>
    public event Action<KeyCommand>? KeyRequested;

    /// <summary>It carries the one row the menu is for, because the keys act on the keyboard's row.</summary>
    public event Action<KeyCommand, FileEntry>? RowRequested;

    /// <summary>Null when the open row menu is for several rows or none.</summary>
    private FileEntry? _menuRow;

    /// <summary>Explorer is reading a drag from the server's pane; the tab counts it as copying.</summary>
    public event Action<ServerDrag>? DraggedOut;

    /// <summary>The folder a drag out is listing now, or null when its walk is done (PLAN.md 7.1).</summary>
    public event Action<string?>? DragListing;

    public void Init(IFileSide side, bool local, string automationPrefix)
    {
        Side = side;
        AutomationProperties.SetAutomationId(this, automationPrefix + "Pane");
        AutomationProperties.SetAutomationId(Frame, automationPrefix + "Pane");
        AutomationProperties.SetAutomationId(PathField, automationPrefix + "Path");
        AutomationProperties.SetAutomationId(List, automationPrefix + "Files");
        AutomationProperties.SetAutomationId(SideLabel, automationPrefix + "Side");
        AutomationProperties.SetAutomationId(StarButton, automationPrefix + "Star");
        AutomationProperties.SetAutomationId(MenuButton, automationPrefix + "Menu");
        AutomationProperties.SetAutomationId(FilterField, automationPrefix + "FilterField");
        AutomationProperties.SetAutomationId(FilterCount, automationPrefix + "FilterCount");
        AutomationProperties.SetAutomationId(FilterClose, automationPrefix + "FilterClose");
        UpdateSideHeading();
        Folder = side.Home;
        PathField.Text = Folder;
    }

    /// <summary>
    /// For a reconnect. The folder, rows and prompt stay until <see cref="GoAsync"/> replaces them, so nothing acts in
    /// a folder the pane does not show.
    /// </summary>
    public void Reattach(IFileSide side)
    {
        Side = side;
        _folderSizes.Stop();
        UpdateSideHeading();
    }

    private static bool SameSide(IFileSide? left, IFileSide right) =>
        left is not null && (left is LocalFiles) == (right is LocalFiles);

    private void UpdateSideHeading()
    {
        string name = Side is LocalFiles ? "this PC" : Side is RemoteFiles remote ? remote.Name : RemoteName;
        SideText.Text = name;
        string command = (Side as RemoteFiles)?.Command ?? string.Empty;
        string mark = FilesCommand.MarkOf(command);
        SideMark.Text = mark;
        SideMark.ToolTip = command.Length > 0 ? FileWords.Visible(command) : null;
        SideMark.Visibility = mark.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (mark.Length > 0)
        {
            name += " " + mark; // for the names a screen reader says
        }

        AutomationProperties.SetName(SideLabel, $"side: {name}");
        AutomationProperties.SetName(List, $"files on {name}");
        AutomationProperties.SetName(PathField, $"path on {name}");
    }

    /// <summary>
    /// Changes this pane only if the new listing works. Null when a newer switch or folder took over and decides what
    /// is shown. Back and forward pass <paramref name="place"/> for its row; a new place may name its
    /// <paramref name="row"/>.
    /// </summary>
    public async Task<bool?> ShowSideAsync(IFileSide side, string folder, FolderPlace? place = null, string? row = null)
    {
        ArgumentNullException.ThrowIfNull(side);
        if (_stopped)
        {
            return null;
        }

        if (row is null && OnItsWay(side, folder, place) is { } sameOne)
        {
            return await sameOne.ConfigureAwait(true);
        }

        int generation = ++_generation;
        Opening? opening = BeginOpening(side, folder, place);
        bool? shown = null;
        bool othersRows = false; // the folder is named already, and the rows are still the old one's
        _opening = true;
        _listing = true;
        _going = place;
        try
        {
            IReadOnlyList<FileEntry> entries = await side.ListAsync(folder, NewListing()).ConfigureAwait(true);
            if (generation != _generation || _stopped)
            {
                return null;
            }

            _opening = false;
            _listing = false;
            _going = null;
            _reloadAfter = false;
            EndOpening(opening);
            LastFailure = null;
            _watcher?.Dispose();
            _watcher = null;
            LeavePlace();
            othersRows = true;
            Side = side;
            bool typing = IsTypingPath;
            Folder = folder;
            if (!typing)
            {
                PathField.Text = folder;
            }

            _selectAfter = place?.Row ?? row;
            UpdateSideHeading();
            Build(entries, sameFolder: false);
            othersRows = false;
            Watch();
            ReachPlace(place);
            FolderChanged?.Invoke();
            SayCut(entries);
            shown = true;
            return true;
        }
        catch (OperationCanceledException) when (generation != _generation || _stopped)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (generation != _generation || _stopped)
            {
                return null;
            }

            string reason = ReasonFor(ex);
            shown = false;
            _opening = false;
            _listing = false;
            _going = null;
            _selectAfter = null;
            EndOpening(opening);
            if (othersRows)
            {
                DropRows();
            }

            LastFailure = reason;
            if (_reloadAfter)
            {
                _reloadAfter = false;
                _ = ReloadAsync();
            }

            Failed?.Invoke($"{folder}: {reason}");
            return false;
        }
        finally
        {
            opening?.End.TrySetResult(shown);
        }
    }

    /// <param name="row">Selected if the folder opens and is not overtaken.</param>
    public async Task<string?> GoAsync(string folder, bool quiet = false, string? row = null)
    {
        if (_stopped)
        {
            return null;
        }

        if (OnItsWay(Side, folder) is { } sameOne)
        {
            // A quiet call leaves the failure to the first caller: once is enough.
            return await sameOne.ConfigureAwait(true) is false && !quiet ? LastFailure : null;
        }

        int generation = ++_generation;
        Opening? opening = BeginOpening(Side, folder, place: null);
        if (opening is not null || row is not null)
        {
            _selectAfter = row;
        }

        bool? shown = null;
        bool othersRows = false; // as in ShowSideAsync
        _opening = !string.Equals(folder, Folder, StringComparison.Ordinal);
        _listing = true;
        _going = null;
        try
        {
            IReadOnlyList<FileEntry> entries = await Side.ListAsync(folder, NewListing()).ConfigureAwait(true);
            if (generation != _generation || _stopped)
            {
                return null;
            }

            _opening = false;
            _listing = false;
            _reloadAfter = false;
            EndOpening(opening);
            LastFailure = null;
            shown = true;
            bool same = string.Equals(Folder, folder, StringComparison.Ordinal) && SameSide(_builtSide, Side);
            if (!same)
            {
                LeavePlace();
            }

            bool typing = same ? PathField.IsKeyboardFocusWithin : IsTypingPath;
            othersRows = !same;
            Folder = folder;

            // A reload or a slow folder must not erase a path being typed.
            if (!typing)
            {
                PathField.Text = folder;
            }

            if (same && _selectAfter is null && _builtSort == _sort && _builtDescending == _descending && SameEntries(entries))
            {
                // Unchanged (a false alarm, a tab shown again): rows, selection and keyboard stay. A watcher an error
                // ended is made again.
                HasOldRows = false;
                Watch();
                return null;
            }

            if (same && _selectAfter is null && KeepsRows)
            {
                // Not under the user's hand: the press or menu is for a row that is there. The timer rereads.
                HasOldRows = true;
                StartChanged();
                return null;
            }

            Build(entries, same);
            othersRows = false;
            Watch();
            ReachPlace(null);
            FolderChanged?.Invoke();
            SayCut(entries);
            return null;
        }
        catch (OperationCanceledException) when (generation != _generation || _stopped)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string reason = ReasonFor(ex);
            if (generation == _generation)
            {
                if (_opening)
                {
                    // The name was for the folder that did not open; here it would take the marks at the next reread.
                    _selectAfter = null;
                }

                shown = false;
                _opening = false;
                _listing = false;
                EndOpening(opening);
                if (othersRows)
                {
                    DropRows();
                }

                LastFailure = reason;
                if (_reloadAfter)
                {
                    _reloadAfter = false;
                    _ = ReloadAsync();
                }

                if (!quiet)
                {
                    Failed?.Invoke($"{folder}: {reason}");
                }
            }

            return reason;
        }
        finally
        {
            opening?.End.TrySetResult(shown);
        }
    }

    private static string ReasonFor(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException or OperationCanceledException
            ? OneLine(ex.Message)
            : Faults.Words(Faults.Report(ex));

    /// <summary>
    /// After an error between a new folder's name and its rows. The rows are the old folder's, and a delete or a copy
    /// would take their namesakes in the new one.
    /// </summary>
    private void DropRows()
    {
        EndMark();
        _syncing = true;
        try
        {
            _every = _rows = new FileRowList([]);
            _resting = [];
            _cursor = null;
            _hiddenCursor = null;
            _cursorIndex = -1;
            _marking = false;
            _picked = false;
            _builtSide = null; // the next listing builds the folder as a new one
            List.ItemsSource = _rows;
        }
        finally
        {
            _syncing = false;
        }

        SelectionChanged?.Invoke(this);
    }

    /// <summary>Uses CancelAsync, not Cancel, or waiting code would resume right here.</summary>
    private CancellationToken NewListing()
    {
        EndListing();
        _listStop = new CancellationTokenSource();

        // One second early: a file system's clock is coarser.
        _listedFrom = DateTime.UtcNow.AddSeconds(-1);
        return _listStop.Token;
    }

    private void EndListing()
    {
        _ = _listStop?.CancelAsync();
        _listStop = null;
    }

    private void SayCut(IReadOnlyList<FileEntry> entries)
    {
        if (entries is RemoteFiles.CutList)
        {
            Failed?.Invoke($"{Folder}: only the first {entries.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} names are shown");
        }
    }

    /// <summary>For callers that need the rows of the newest reread. An overtaken reread ends at once, with the old rows.</summary>
    internal Task NewestReload { get; private set; } = Task.CompletedTask;

    public Task ReloadAsync() => NewestReload = ReadAgainAsync();

    private async Task ReadAgainAsync()
    {
        if (_opening)
        {
            // The new folder is read fresh. If it fails, this one is reread.
            _reloadAfter = true;
            return;
        }

        _reloads++;
        try
        {
            await GoAsync(Folder).ConfigureAwait(true);
        }
        finally
        {
            _reloads--;
        }
    }

    public void FocusList() => List.Focus();

    /// <summary>Another folder is on its way.</summary>
    public bool IsOpening => _opening;

    /// <summary>True when the pane shows this folder and is not loading another.</summary>
    public bool Shows(bool local, string folder) =>
        !_opening && (Side is LocalFiles) == local && string.Equals(Folder, folder, StringComparison.Ordinal);

    /// <summary>The tab calls this when it is shown: it rereads if the folder changed while the tab was hidden (PLAN.md 7.1).</summary>
    public async Task ReloadIfChangedAsync()
    {
        if (_changedWhileHidden)
        {
            _changedWhileHidden = false;
            await ReloadAsync().ConfigureAwait(true);
        }
    }

    /// <summary>For the closing tab: ends the watching, listing, marking and counting.</summary>
    public void StopWatching()
    {
        _stopped = true;
        EndListing();
        EndMark();
        _folderSizes.Stop();
        _changed.Stop();
        _watcher?.Dispose();
        _watcher = null;
    }

    /// <summary>
    /// Makes other programs' changes show without Ctrl+R (PLAN.md 7.1). The drive list and folders that Windows cannot
    /// watch still need Ctrl+R.
    /// </summary>
    private void Watch()
    {
        if (Side is not LocalFiles || !string.Equals(_unwatched, Folder, StringComparison.OrdinalIgnoreCase))
        {
            // Another place: when the unwatchable one is shown again, it is tried again.
            _unwatched = null;
        }

        if (_stopped || Side is not LocalFiles || _unwatched is not null ||
            (_watcher is not null && string.Equals(_watcher.Path, Folder, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _watcher?.Dispose();
        _watcher = null;
        if (Folder.Length == 0)
        {
            return;
        }

        var watchedBy = new StrongBox<FilePane>(this);
        string folder = Folder;
        DateTime listedFrom = _listedFrom;
        _watchedBy = watchedBy;
        _ = Task.Run(() => StartWatching(folder, listedFrom, watchedBy));
    }

    /// <summary>Runs off the UI thread, because it is slow on a vanished share.</summary>
    private void StartWatching(string folder, DateTime listedFrom, StrongBox<FilePane> watchedBy)
    {
        int told = 0;
        FolderWatcher watcher;
        try
        {
            watcher = new FolderWatcher(folder, Changed, ended => Dispatcher.InvokeAsync(() => EndWatching(ended, watchedBy)));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Ctrl+R still reads it.
            return;
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            // The panes may have swapped meanwhile, or the pane may show another folder.
            FilePane pane = watchedBy.Value!;
            if (pane._stopped || !ReferenceEquals(pane._watchedBy, watchedBy) || pane.Side is not LocalFiles ||
                !string.Equals(pane.Folder, folder, StringComparison.OrdinalIgnoreCase))
            {
                watcher.Dispose();
                return;
            }

            pane._watcher = watcher;
        });

        try
        {
            if (Directory.GetLastWriteTimeUtc(folder) >= listedFrom)
            {
                // A name came or went since the listing began, before anyone watched.
                Changed();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is watched from here on all the same.
        }

        // This runs on another thread. Only the first change of a burst is posted, to start the 500 ms timer:
        // a thousand posts would delay key presses.
        void Changed()
        {
            if (Interlocked.Exchange(ref told, 1) == 0)
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    Volatile.Write(ref told, 0);
                    watchedBy.Value!.StartChanged();
                });
            }
        }
    }

    /// <summary>Too many changes, or the folder went away. The watcher has stopped, so reread and make a new one.</summary>
    private static void EndWatching(FolderWatcher ended, StrongBox<FilePane> watchedBy)
    {
        FilePane pane = watchedBy.Value!;
        if (ReferenceEquals(pane._watchedBy, watchedBy))
        {
            pane._watcher = null;
            pane._watchedBy = null;
            ended.Dispose();
            if (ended.Refused)
            {
                // Nothing changed, and a new watcher would end the same way.
                pane._unwatched = ended.Path;
                return;
            }
        }

        pane.StartChanged();
    }

    private void StartChanged()
    {
        if (_stopped)
        {
            return;
        }

        if (!_changed.IsEnabled)
        {
            // A part file that this tab is copying keeps growing and is not worth a listing every 500 ms.
            TimeSpan interval = Owner is FileView view && view.CopyingInto(Folder)
                ? TimeSpan.FromSeconds(2)
                : TimeSpan.FromMilliseconds(500);
            if (_changed.Interval != interval)
            {
                _changed.Interval = interval;
            }

            _changed.Start();
        }
    }

    private async Task OnChangedAsync()
    {
        if (_stopped)
        {
            return;
        }

        // Only a hidden tab waits; one shown in another group keeps following its folder.
        if (Owner is { IsActive: false, IsShown: false })
        {
            _changed.Stop();
            _changedWhileHidden = true;
            return;
        }

        // Do not reread under the user's hands (a folder loading, a pressed row, a drag, the row menu, a typed path or
        // name). The timer retries.
        if (_opening || Reloading || KeepsRows || PathField.IsKeyboardFocusWithin || Owner is { IsNaming: true })
        {
            return;
        }

        _changed.Stop();
        if (Side is RemoteFiles { IsConnected: false })
        {
            // The status line says so already; every pane is reread once the connection is back.
            return;
        }

        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>A new day: the rows stay and reword their times.</summary>
    internal void SayChangedTimes(DateTime now)
    {
        foreach (FileRow row in _every)
        {
            row.SayChanged(now);
        }
    }

    public void SelectAfterReload(string name)
    {
        _selectAfter = name;
        HiddenAfter = null;
    }

    /// <summary>The name that the last read should have selected but the filter hides; else null.</summary>
    internal string? HiddenAfter { get; private set; }

    public async Task GoUpAsync()
    {
        if (Side.Parent(Folder) is not { } parent)
        {
            return;
        }

        string? row;
        if (Side is LocalFiles)
        {
            // A drive's row is called D:\.
            row = parent.Length == 0 ? Path.GetPathRoot(Folder) : Path.GetFileName(Folder.TrimEnd('\\', '/'));
        }
        else
        {
            // On a server \ is a letter like any other.
            string folder = Folder.TrimEnd('/');
            row = folder[(folder.LastIndexOf('/') + 1)..];
        }

        await GoAsync(parent, row: row).ConfigureAwait(true);
    }

    /// <summary>True when the listing holds exactly the current rows.</summary>
    private bool SameEntries(IReadOnlyList<FileEntry> entries)
    {
        var shown = new Dictionary<string, FileEntry>(_every.Count, StringComparer.Ordinal);
        foreach (FileRow row in _every)
        {
            if (!row.IsUp)
            {
                shown[row.Entry.Name] = row.Entry;
            }
        }

        return shown.Count == entries.Count &&
            entries.All(entry => shown.TryGetValue(entry.Name, out FileEntry? old) && old == entry);
    }

    private void Build(IReadOnlyList<FileEntry> entries, bool sameFolder)
    {
        EndMark();
        HasOldRows = false;
        _builtSide = Side;
        _builtSort = _sort;
        _builtDescending = _descending;
        ShowSort();

        // The filter strip goes with its folder, and the keyboard moves to the list.
        bool hadFocus = List.IsKeyboardFocusWithin || (!sameFolder && FilterHasKeyboard);
        bool navigated = _selectAfter is not null;
        FileRowList before = _every;
        FileRow? cursorWas = sameFolder ? _cursor : null;
        FileRow? hiddenWas = sameFolder ? _hiddenCursor : null;
        HashSet<string> selected = sameFolder ? SelectedNames() : [];
        HashSet<string> marked = sameFolder && !_filter.IsEmpty
            ? new(Marks().Concat(_resting).Select(row => row.Entry.Name), StringComparer.Ordinal)
            : [];
        ScrollViewer? scroller = sameFolder ? FindScroller(List) : null;
        double offset = scroller?.VerticalOffset ?? 0;

        if (!sameFolder)
        {
            _marking = false;
            _picked = false;
            _folderSizes.Clear();
            PutStrip(string.Empty);
        }

        _syncing = true;
        try
        {
            List.SelectedItems.Clear();
            DateTime now = DateTime.Now;
            var rows = new List<FileRow>(entries.Count + 1);
            if (Side.Parent(Folder) is not null)
            {
                rows.Add(new FileRow(new FileEntry("..", FileKind.Folder, 0, DateTime.MinValue, false), up: true, local: Side is LocalFiles, now));
            }

            // Unchanged rows are reused, as a folder being written into re-lists over and over. Only in the same
            // folder, so the cursor never stays on a namesake.
            var was = new Dictionary<string, FileRow>(sameFolder ? before.Count : 0, StringComparer.Ordinal);
            if (sameFolder)
            {
                foreach (FileRow row in before)
                {
                    if (!row.IsUp)
                    {
                        was[row.Entry.Name] = row;
                    }
                }
            }

            foreach (FileEntry entry in FileEntry.Sorted(entries, _sort, _descending))
            {
                rows.Add(was.TryGetValue(entry.Name, out FileRow? kept) && kept.Entry == entry
                    ? kept
                    : new FileRow(entry, up: false, local: Side is LocalFiles, now));
            }

            KeepFolderSizes(rows);
            _every = new FileRowList(rows);
            _rows = Fitting(_every);
            List.ItemsSource = _rows;
            _resting = [];
            bool back = false;
            foreach (FileRow row in _every)
            {
                if (marked.Contains(row.Entry.Name))
                {
                    // A name can return as a folder, which the filter judges otherwise.
                    back |= Fits(row) ? selected.Add(row.Entry.Name) : !_resting.Add(row);
                }
            }

            if (back)
            {
                // A resting mark is back: select the marks again, not a row only reached.
                selected = marked;
                _marking = true;
            }

            _hiddenCursor = SameRow(hiddenWas, before, _every);
            FileRow? after = null;
            HiddenAfter = null;
            if (_selectAfter is { } afterName)
            {
                _selectAfter = null;
                after = Named(_rows, afterName);
                if (after is not null)
                {
                    _cursor = after;
                }
                else if (Named(_every, afterName) is not null)
                {
                    HiddenAfter = afterName;
                }
            }

            if (_cursor is null || !_rows.Contains(_cursor))
            {
                _cursor = SameRow(cursorWas, before, _rows);
            }

            FileRow[] marks = after is not null && (_marking || _picked)
                ? [.. _rows.Where(row => !row.IsUp && selected.Contains(row.Entry.Name))]
                : [];
            if (marks.Length > 0)
            {
                // Marks stay: they may be what goes into the new folder.
                List.SelectRows(marks);
            }
            else if (after is not null)
            {
                List.SelectRows([after]);
            }
            else if ((!navigated || !_filter.IsEmpty) && selected.Count > 0)
            {
                List.SelectRows(_rows.Where(row => !row.IsUp && selected.Contains(row.Entry.Name)));
                if (List.SelectedItems.Count == 0)
                {
                    // All selected rows are gone: select the cursor's row, as an arrow would (PLAN.md 7.1).
                    _marking = false;
                    _picked = false;
                    if (_cursor is { IsUp: false } here)
                    {
                        List.SelectRows([here]);
                    }
                }
            }

            _cursor ??= _rows.FirstOrDefault();
            _cursorIndex = _cursor is null ? -1 : _rows.IndexOf(_cursor);
        }
        finally
        {
            _syncing = false;
        }

        List.UpdateLayout();
        if (scroller is not null)
        {
            scroller.ScrollToVerticalOffset(offset);
        }

        if (hadFocus)
        {
            if (_cursor is null)
            {
                List.Focus();
            }
            else
            {
                FocusCursor();
            }
        }

        ShowFilterCount();
        UpdateNameWidth();
        RowsBuilt?.Invoke(this);
        SelectionChanged?.Invoke(this);
    }

    /// <summary>
    /// The exact name comes first. On this PC, where names are typed in any case, a name that differs in case also
    /// counts.
    /// </summary>
    private FileRow? Named(FileRowList rows, string name) =>
        rows.FirstOrDefault(row => !row.IsUp && string.Equals(row.Entry.Name, name, StringComparison.Ordinal)) ??
        rows.FirstOrDefault(row => !row.IsUp && string.Equals(row.Entry.Name, name, NameComparison));

    /// <summary>The row with the old name, else the row that takes its place.</summary>
    private FileRow? SameRow(FileRow? was, FileRowList before, FileRowList rows) => was is null
        ? null
        : (was.IsUp ? rows.FirstOrDefault(row => row.IsUp) : Named(rows, was.Entry.Name))
            ?? RowInPlaceOf(before, before.IndexOf(was), rows);

    /// <summary>The next old row still there, else the nearest above. Null when only <c>..</c> is left or there was no such row.</summary>
    private static FileRow? RowInPlaceOf(FileRowList before, int index, FileRowList rows)
    {
        if (index < 0)
        {
            return null;
        }

        var now = new Dictionary<string, FileRow>(rows.Count, StringComparer.Ordinal);
        foreach (FileRow row in rows)
        {
            if (!row.IsUp)
            {
                now.TryAdd(row.Entry.Name, row);
            }
        }

        for (int i = index + 1; i < before.Count; i++)
        {
            if (now.TryGetValue(before[i].Entry.Name, out FileRow? next))
            {
                return next;
            }
        }

        for (int i = index - 1; i >= 0; i--)
        {
            if (!before[i].IsUp && now.TryGetValue(before[i].Entry.Name, out FileRow? above))
            {
                return above;
            }
        }

        return null;
    }

    /// <summary>While true, the selection changes come from the reload, not the user.</summary>
    public bool Reloading => _reloads > 0;

    /// <summary>A count, not a flag, because reloads can overlap.</summary>
    private int _reloads;

    /// <summary>The selection stays as it is.</summary>
    private void FocusCursor()
    {
        if (_cursor is null)
        {
            return;
        }

        List.ScrollIntoView(_cursor);
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(_cursor) is not ListViewItem item)
        {
            return;
        }

        // Focusing selects the row and clears marks; restore them without walking the list.
        List<object> selected = [.. List.SelectedItems.OfType<FileRow>().Where(row => !row.IsUp)];
        _focusing = true;
        try
        {
            item.Focus();
        }
        finally
        {
            _focusing = false;
        }

        if (List.SelectedItems.OfType<object>().SequenceEqual(selected))
        {
            // Focusing after a mouse press changes nothing, and putting 20,000 rows back takes a second.
            return;
        }

        _syncing = true;
        try
        {
            List.SelectRows(selected);
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>Compared exactly: even on this PC a folder can hold two names that differ only in case.</summary>
    private HashSet<string> SelectedNames() =>
        new(List.SelectedItems.OfType<FileRow>().Where(row => !row.IsUp).Select(row => row.Entry.Name), StringComparer.Ordinal);

    internal static ScrollViewer? FindScroller(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroller)
            {
                return scroller;
            }

            if (FindScroller(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private void UpdateNameWidth()
    {
        double room = RoomForColumns;
        if (_heldEdge is null)
        {
            // A column added or removed during a drag would take the edge from the pointer.
            double name = room - Wanted(SizeColumn) - Wanted(ChangedColumn);
            bool permissions = Side is RemoteFiles && name - Wanted(PermissionsColumn) >= LeastName;
            bool owners = permissions &&
                name - Wanted(PermissionsColumn) - Wanted(OwnerColumn) - Wanted(GroupColumn) >= LeastName;
            ShowColumn(PermissionsColumn, permissions);
            ShowColumn(OwnerColumn, owners);
            ShowColumn(GroupColumn, owners);
        }

        double missing = LeastName - room + Beside().Sum(Wanted);
        foreach (GridViewColumn column in Beside())
        {
            // Too narrow for the dragged widths: give back the missing part, down to the usual widths.
            double back = Math.Clamp(missing, 0, Math.Max(0, Wanted(column) - _usualWidths[HeadingOf(column)]));
            column.Width = Wanted(column) - back;
            missing -= back;
        }

        NameColumn.Width = Math.Max(80, room - Beside().Sum(column => column.Width));
    }

    /// <summary>The column is inserted just before Changed.</summary>
    private void ShowColumn(GridViewColumn column, bool shown)
    {
        if (List.View is not GridView view)
        {
            return;
        }

        int at = view.Columns.IndexOf(column);
        if (shown && at < 0)
        {
            view.Columns.Insert(view.Columns.IndexOf(ChangedColumn), column);
        }
        else if (!shown && at >= 0)
        {
            view.Columns.Remove(column);
        }
    }

    private void WatchAction(Task work, string what)
    {
        if (Owner is { } tab)
        {
            Faults.Watch(work, what, tab);
        }
        else
        {
            Faults.Quiet(work, what);
        }
    }

    private void List_PreviewKeyDown(object sender, KeyEventArgs e) =>
        WatchAction(List_PreviewKeyDownAsync(sender, e), "the key");

    private async Task List_PreviewKeyDownAsync(object sender, KeyEventArgs e)
    {
        Activated?.Invoke(this);
        if (List.IsKeyboardFocused &&
            e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            // The list has the keyboard but none of its rows does: WPF would move from the list's edge up to the path
            // field.
            FocusCursor();
            if (_rows.Count == 0)
            {
                // Nothing to go to: WPF would leave the list for the nearest field.
                e.Handled = true;
                return;
            }
        }

        // Our own paging even without marks: WPF's page is a row longer and keeps no row in sight.
        if ((_marking || e.Key is Key.PageUp or Key.PageDown) && Keyboard.Modifiers == ModifierKeys.None &&
            e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            e.Handled = true;
            MoveCursor(e.Key);
            return;
        }

        // The key that marks a row (Insert by default, PLAN.md 5).
        if (AppSettings.Current.KeyMap.Matches(KeyCommand.FileMark, e))
        {
            e.Handled = true;
            ToggleAndDown();
            return;
        }

        if (SpaceTypes(e))
        {
            // The list would take it as a click on the row.
            e.Handled = true;
            _ = JumpTo(" ");
            return;
        }

        // These are handled only here, because in the path field the same keys are text.
        KeyMap keys = AppSettings.Current.KeyMap;
        if (keys.Matches(KeyCommand.FileFolderSize, e))
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                ToggleAndCount();
            }

            return;
        }

        foreach (KeyCommand command in PatternCommands)
        {
            if (keys.Matches(command, e))
            {
                e.Handled = true;
                if (!e.IsRepeat)
                {
                    KeyRequested?.Invoke(command);
                }

                return;
            }
        }

        switch (e.Key)
        {
            case Key.Enter when (Keyboard.Modifiers & ModifierKeys.Control) == 0:
                // Ctrl+Enter is another command's, or no one's when its key was changed.
                e.Handled = true;
                if (FileView.IsHeld(e))
                {
                    // Held over from a field or a folder just opened: one press opens one thing.
                    return;
                }

                FileRow? row = Keyboard.FocusedElement is ListViewItem { DataContext: FileRow focused } ? focused
                    : _marking || _picked ? _cursor // the list has the keyboard, not a row: the first mark is not the keyboard's row
                    : List.SelectedItem as FileRow;
                if (row is not null)
                {
                    await OpenAsync(row).ConfigureAwait(true);
                }

                return;
            case Key.Back:
                e.Handled = true;
                await GoUpAsync().ConfigureAwait(true);
                return;
            case Key.Delete when Keyboard.Modifiers == ModifierKeys.None:
                // Fixed, like Backspace, beside the Keyboard page's delete key (F8).
                e.Handled = true;
                KeyRequested?.Invoke(KeyCommand.FileDelete);
                return;
        }
    }

    private void List_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // The row that stood in for a hidden one is now the keyboard's own.
        if (_rows.Count > 0)
        {
            _hiddenCursor = null;
        }

        // A path typed but not entered is dropped here at the latest: a question or menu may have been in between.
        ShowPath();
        if (_syncing || _focusing)
        {
            return;
        }

        if (e.NewFocus is ListViewItem { DataContext: FileRow row })
        {
            _cursor = row;
            _cursorIndex = _rows.IndexOf(row);
            Activated?.Invoke(this);
        }
    }

    /// <summary>The mouse's back and forward buttons work anywhere over the pane (PLAN.md 7.1).</summary>
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPreviewMouseDown(e);
        if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2))
        {
            return;
        }

        e.Handled = true;
        if (HoldsRow)
        {
            // The row that is held belongs to the folder shown.
            return;
        }

        // The same as when the pane's menu runs a command.
        FocusRowInSight();
        Activated?.Invoke(this);
        KeyRequested?.Invoke(e.ChangedButton == MouseButton.XButton1 ? KeyCommand.FileBack : KeyCommand.FileForward);
    }

    private void List_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // The left button clears the marks (PLAN.md 7.1); the right one marks.
        if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) is not null)
        {
            _marking = false;
        }

        Activated?.Invoke(this);
    }

    private void List_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        FileRow? row = RowAt(e.OriginalSource);
        if (e.ClickCount == 1)
        {
            _pressed = row is null ? null : (Folder, row.Entry.Name);
        }

        _dragRow = row is { IsUp: false } ? row : null;
        _dragFolder = Folder;
        _dragStart = _dragRow is not null && Keyboard.Modifiers == ModifierKeys.None ? e.GetPosition(List) : null;
        _dragSelected = _dragRow is null
            ? []
            : List.SelectedItems.Contains(_dragRow)
                ? [.. List.SelectedItems.OfType<FileRow>().Where(selected => !selected.IsUp)]
                : [_dragRow];
    }

    private void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_markRow is not null)
        {
            // Handled, or the list would let go of a capture that is not the left button's.
            e.Handled = true;
            MoveMark(e.GetPosition(List));
            return;
        }

        if (_dragStart is not { } start || _dragRow is null || e.LeftButton != MouseButtonState.Pressed || _dragSelected.Length == 0)
        {
            return;
        }

        Point now = e.GetPosition(List);
        if (Math.Abs(now.X - start.X) <= SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - start.Y) <= SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragStart = null;
        _syncing = true;
        try
        {
            // The press collapsed the selection; the drag takes what was selected before.
            List.SelectRows(_dragSelected);
        }
        finally
        {
            _syncing = false;
        }

        var drag = new FileDrag(this, Side, _dragFolder, _dragSelected.Select(row => row.Entry).ToArray());
        _drag = drag;
        try
        {
            if (Side is RemoteFiles files)
            {
                IntPtr proxy = IntPtr.Zero;
                ServerDrag? server = null;
                try
                {
                    proxy = MarshalData(() =>
                    {
                        server = new ServerDrag(files, _dragFolder, [.. _dragSelected.Select(row => row.Entry)]);
                        server.Listing += folder => Dispatcher.BeginInvoke(() => DragListing?.Invoke(folder));
                        return server;
                    });
                    int hr = OleDrag.Run(proxy, () =>
                    {
                        if (server is not null)
                        {
                            server.Dropped = true;
                        }
                    });
                    if (hr < 0)
                    {
                        Failed?.Invoke($"the drag failed (0x{hr:X8})");
                    }
                }
                finally
                {
                    if (proxy != IntPtr.Zero)
                    {
                        Marshal.Release(proxy);
                    }
                }

                server?.Returned();
                if (server is { Dropped: true })
                {
                    DraggedOut?.Invoke(server);
                }
            }
            else
            {
                string[] paths = _dragFolder.Length == 0
                    ? []
                    : [.. _dragSelected
                        .Where(row => FileNames.WindowsProblem(row.Entry.Name) is null)
                        .Select(row => Path.Combine(_dragFolder, row.Entry.Name))];
                IntPtr proxy = MarshalData(() => new LocalDrag(paths));
                try
                {
                    int hr = OleDrag.Run(proxy, () => { });
                    if (hr < 0)
                    {
                        Failed?.Invoke($"the drag failed (0x{hr:X8})");
                    }
                }
                finally
                {
                    Marshal.Release(proxy);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or InvalidCastException or IOException)
        {
            Failed?.Invoke($"the drag failed ({ex.Message})");
        }
        finally
        {
            _drag = null;
            OleDrag.ShowsMove = false;
        }

        _dragRow = null;
        _dragSelected = [];
        CloseEmptyFilter();
    }

    /// <summary>Creates the object on a pool thread, where Explorer reads it; the UI thread gets a proxy.</summary>
    private static IntPtr MarshalData(Func<object> create)
    {
        Guid iid = typeof(System.Runtime.InteropServices.ComTypes.IDataObject).GUID;
        IntPtr stream = IntPtr.Zero;
        Task.Run(() =>
        {
            object data = create();
            IntPtr unknown = Marshal.GetComInterfaceForObject(data, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
            try
            {
                Marshal.ThrowExceptionForHR(CoMarshalInterThreadInterfaceInStream(ref iid, unknown, out stream));
            }
            finally
            {
                Marshal.Release(unknown);
            }
        }).GetAwaiter().GetResult();
        Marshal.ThrowExceptionForHR(CoGetInterfaceAndReleaseStream(stream, ref iid, out IntPtr proxy));
        return proxy;
    }

    [DllImport("ole32.dll")]
    private static extern int CoMarshalInterThreadInterfaceInStream(ref Guid iid, IntPtr unknown, out IntPtr stream);

    [DllImport("ole32.dll")]
    private static extern int CoGetInterfaceAndReleaseStream(IntPtr stream, ref Guid iid, out IntPtr proxy);

    private void List_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        _dragRow = null;
        _dragSelected = [];
    }

    /// <summary>Null when the drag did not start in this process.</summary>
    private static FileDrag? _drag;

    private DragDropEffects EffectFor(DragEventArgs e)
    {
        if (_drag is { } drag)
        {
            bool sameTab = Owner is not null && ReferenceEquals(drag.Source.Owner, Owner) && !ReferenceEquals(drag.Source, this);
            OleDrag.ShowsMove = sameTab && (e.KeyStates & DragDropKeyStates.ShiftKey) != 0;
            return sameTab ? DragDropEffects.Copy : DragDropEffects.None;
        }

        return Side is RemoteFiles && (e.Data.GetDataPresent(DataFormats.FileDrop) || VirtualDrop.IsOffered(e))
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void List_DragLeave(object sender, DragEventArgs e)
    {
        OleDrag.ShowsMove = false;
        LightDrop(null);
    }

    /// <summary>Also handles DragEnter: between the cells of a row WPF leaves and enters, and the row would go dark.</summary>
    private void List_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_dropData.TryGetTarget(out IDataObject? data) || !ReferenceEquals(data, e.Data))
        {
            // A new drag: ask again where a link leads.
            ForgetDrop();
            _dropData.SetTarget(e.Data);
        }

        (e.Effects, _, FileRow? row) = DropPlace(e);
        LightDrop(row);
        _dropSeen = true;
    }

    private void List_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        (e.Effects, string folder, FileRow? row) = DropPlace(e);
        OleDrag.ShowsMove = false;
        bool asSeen = _dropSeen && ReferenceEquals(row, _dropRow);
        ForgetDrop();
        if (e.Effects == DragDropEffects.None)
        {
            return;
        }

        if (!asSeen)
        {
            // The rows moved under the pointer since the last look: this is not the folder that was lit.
            e.Effects = DragDropEffects.None;
            Warned?.Invoke("the list changed under the pointer · drop it again");
            return;
        }

        DropTaken?.Invoke();
        if (_drag is { } drag)
        {
            bool move = (e.KeyStates & DragDropKeyStates.ShiftKey) != 0;
            RowsDropped?.Invoke(drag.Source, this, drag.Side, Side, drag.Folder, drag.Entries, folder, move);
            return;
        }

        if (Side is not RemoteFiles)
        {
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                PathsDropped?.Invoke(this, Side, folder, paths);
            }
        }
        else if (e.Data is System.Runtime.InteropServices.ComTypes.IDataObject data)
        {
            VirtualDropped?.Invoke(this, Side, folder, data);
        }
    }

    private sealed record FileDrag(FilePane Source, IFileSide Side, string Folder, IReadOnlyList<FileEntry> Entries);

    /// <summary>True on a heading or the scroll bar, where a right press is not a press on the empty list.</summary>
    private static bool InHeaderOrScrollBar(object source)
    {
        DependencyObject? element = source as DependencyObject;
        while (element is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            if (element is GridViewColumnHeader or System.Windows.Controls.Primitives.ScrollBar)
            {
                return true;
            }

            if (element is ListView)
            {
                return false;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    /// <summary>The menu key with nothing marked or selected: the menu is for the cursor's row.</summary>
    private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.CursorLeft < 0 && Selected.Count == 0)
        {
            ReachCursor();
        }
    }

    /// <summary>Says nothing when the menu is just for the cursor's row.</summary>
    private void SayWhatFor(IReadOnlyList<FileEntry> selected)
    {
        string? words = selected.Count switch
        {
            0 => null,
            1 => ReferenceEquals(selected[0], _cursor?.Entry) ? null : FileWords.Visible(selected[0].Name),
            _ => FileWords.Marked(selected),
        };
        RowMenuForText.Text = words is null ? string.Empty : $"for {words}";
        RowMenuFor.Visibility = RowMenuForLine.Visibility = words is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(RowMenuFor, RowMenuForText.Text);

        // Arrows skip that line, so a screen reader reads it as the menu's name.
        AutomationProperties.SetName(RowMenu, RowMenuForText.Text);
    }

    private void RowMenu_Opened(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        FillRowMenu();
        SayWhatFor(Side is LocalFiles && Folder.Length == 0 ? [] : Selected);
    }

    private void FillRowMenu()
    {
        bool drives = Side is LocalFiles && Folder.Length == 0;
        bool selected = !drives && Selected.Count > 0;
        _menuRow = !drives && Selected is [var only] ? only : null;
        KeyMap keys = AppSettings.Current.KeyMap;
        foreach (object entry in RowMenu.Items)
        {
            if (entry is MenuItem item)
            {
                // Each item shows its key from the Keyboard page.
                if (item.Tag is string tag && Enum.TryParse(tag, out KeyCommand command))
                {
                    item.InputGestureText = keys.Text(command);
                    item.IsEnabled = command switch
                    {
                        KeyCommand.FileCopy or KeyCommand.FileMove or KeyCommand.FileRename or KeyCommand.FileDelete or
                            KeyCommand.FileCopyName or KeyCommand.FileNameToLine => selected,
                        KeyCommand.FilePermissions => selected && Side is RemoteFiles,
                        KeyCommand.FileView or KeyCommand.FileEdit => _menuRow is { Kind: FileKind.File or FileKind.Link },
                        KeyCommand.FileNewFolder or KeyCommand.FileNewFile => !drives,
                        _ => item.IsEnabled,
                    };
                    item.ToolTip = item.IsEnabled ? null
                        : drives ? "not among the drives"
                        : !selected ? "nothing selected"
                        : command == KeyCommand.FilePermissions ? "on the server's side"
                        : "for one file";
                }
            }
        }
    }

    private void RowMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse(tag, out KeyCommand command))
        {
            // A click on an item closes the menu; UI Automation's Invoke does not.
            RowMenu.IsOpen = false;

            // Closing, it gives the keyboard back to where it was: after a pen's long press maybe the other pane.
            Activated?.Invoke(this);
            if (command is not (KeyCommand.FileView or KeyCommand.FileEdit))
            {
                KeyRequested?.Invoke(command);
            }
            else if (Selected.FirstOrDefault(entry => entry.Name == _menuRow?.Name) is { } row)
            {
                // By name: a reread may have changed or removed the row.
                RowRequested?.Invoke(command, row);
            }
        }
    }

    private FileRow? RowAt(object source) =>
        source is DependencyObject element && ItemsControl.ContainerFromElement(List, element) is ListViewItem { DataContext: FileRow row }
            ? row
            : null;

    private void MoveCursor(Key key)
    {
        if (_rows.Count == 0)
        {
            return;
        }

        // The viewport height is in rows, as the list scrolls by whole rows.
        int page = Math.Max(1, (int)(FindScroller(List)?.ViewportHeight ?? 0) - 1);
        int index = _cursor is null ? 0 : IndexOfCursor();
        int target = key switch
        {
            Key.Up or Key.Left => Math.Max(0, index - 1),
            Key.Down or Key.Right => Math.Min(_rows.Count - 1, index + 1),
            Key.Home => 0,
            Key.End => _rows.Count - 1,
            Key.PageUp => Math.Max(0, index - page),
            Key.PageDown => Math.Min(_rows.Count - 1, index + page),
            _ => index,
        };
        _cursor = _rows[target];
        _cursorIndex = target;
        if (_marking)
        {
            FocusCursor();
            return;
        }

        // With no marks the reached row is selected, even `..`, which FocusCursor drops.
        _picked = false;
        SelectOnly(_cursor);
        FocusCursor();
        if (_cursor.IsUp)
        {
            SelectOnly(_cursor);
        }

        List.StartRangeAt(_cursor);
    }

    private void SelectOnly(FileRow row)
    {
        _syncing = true;
        try
        {
            List.SelectRows([row]);
        }
        finally
        {
            _syncing = false;
        }
    }

    private int IndexOfCursor() =>
        _cursorIndex >= 0 && _cursorIndex < _rows.Count && ReferenceEquals(_rows[_cursorIndex], _cursor)
            ? _cursorIndex
            : _rows.IndexOf(_cursor!);

    private void SideLabel_Click(object sender, RoutedEventArgs e)
    {
        OpenSideMenu();
        e.Handled = true;
    }

    private void OpenSideMenu()
    {
        // Without this, the command line's window would take the menu's keys.
        KeepKeyboard();
        SideMenu.PlacementTarget = SideLabel;
        SideMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        SideMenu.IsOpen = true;
    }

    /// <summary>Puts the focus on the place the pane shows (PLAN.md 7.1).</summary>
    internal void OpenSideMenuByKey()
    {
        OpenSideMenu();
        SideMenu.UpdateLayout();
        MenuItem[] places = [.. SideMenu.Items.OfType<MenuItem>()];
        _ = (Array.Find(places, place => place.IsChecked) ?? places[0]).Focus();
    }

    /// <summary>The key is read each time the tooltip opens.</summary>
    private void SideLabel_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        string key = AppSettings.Current.KeyMap.Text(
            ReferenceEquals(Owner?.RightPane, this) ? KeyCommand.FileRightSide : KeyCommand.FileLeftSide);
        SideLabel.ToolTip = key.Length > 0 ? $"drives and server · {key}" : "drives and server";
    }

    private void StarButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Activated?.Invoke(this);
        StarClicked?.Invoke(this);
    }

    private void SideMenu_Opened(object sender, RoutedEventArgs e)
    {
        SideMenuRemote.Header = RemoteName.Replace("_", "__", StringComparison.Ordinal);
        SideMenuRemote.IsChecked = Side is RemoteFiles;
        while (SideMenu.Items[0] is MenuItem)
        {
            SideMenu.Items.RemoveAt(0);
        }

        // Opens at once; each drive's words come when it answers (PLAN.md 7.1).
        string? shown = Side is LocalFiles ? Path.GetPathRoot(Folder) : null;
        int index = 0;
        foreach (string root in LocalDrives.Roots())
        {
            string letter = root.TrimEnd('\\');
            var name = new TextBlock { MaxWidth = 220, Style = (Style)FindResource("MenuNote") };
            var item = new MenuItem
            {
                Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { new AccessText { Text = "_" + letter, Width = 32 }, name },
                },
                IsCheckable = true,
                IsChecked = string.Equals(root, shown, StringComparison.OrdinalIgnoreCase),
                Tag = "lined up",
            };

            // The free space is shown where a key would be.
            AutomationProperties.SetAcceleratorKey(item, string.Empty);
            item.Click += (_, _) =>
            {
                SideMenu.IsOpen = false;
                TakeKeyboard();
                DriveRequested?.Invoke(this, root);
            };
            SideMenu.Items.Insert(index++, item);
            ShowDrive(item, name, letter, LocalDrives.Known(root) ?? new DriveNote(string.Empty, string.Empty));
            _ = AskDriveAsync(item, name, letter, root);
        }
    }

    /// <summary>Home and End (not in WPF menus) go to the first drive and the server.</summary>
    private void SideMenu_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Home or Key.End)
        {
            e.Handled = true;
            MenuItem[] places = [.. SideMenu.Items.OfType<MenuItem>()];
            _ = places[e.Key == Key.End ? ^1 : 0].Focus();
        }
    }

    private async Task AskDriveAsync(MenuItem item, TextBlock name, string letter, string root)
    {
        DriveNote note = await LocalDrives.AskAsync(root).ConfigureAwait(true);
        if (SideMenu.Items.Contains(item))
        {
            ShowDrive(item, name, letter, note);
        }
    }

    /// <summary>A screen reader says, for example, <c>D: data, 1.1 TB free</c>.</summary>
    private static void ShowDrive(MenuItem item, TextBlock name, string letter, DriveNote note)
    {
        name.Text = note.Name;
        item.InputGestureText = note.Room;
        AutomationProperties.SetName(
            item,
            letter + (note.Name.Length > 0 ? $" {note.Name}" : string.Empty) + (note.Room.Length > 0 ? $", {note.Room}" : string.Empty));
    }

    private void SideMenu_Closed(object sender, RoutedEventArgs e)
    {
        MenuClosed?.Invoke();
        if (!_stopped)
        {
            TakeKeyboard();
        }
    }

    /// <summary>Makes this pane the one in use: a closing menu may first have given the keyboard back to the other pane.</summary>
    private void TakeKeyboard()
    {
        FocusList();
        Activated?.Invoke(this);
    }

    private void SideMenuRemote_Click(object sender, RoutedEventArgs e)
    {
        SideMenu.IsOpen = false;

        // Also while a slow drive is still opening: the server takes over.
        if (Side is not RemoteFiles || _opening)
        {
            SideRequested?.Invoke(this, true);
        }
        else
        {
            FocusList();
        }
    }

    private void PathField_PreviewMouseDown(object sender, MouseButtonEventArgs e) => Activated?.Invoke(this);

    private void PathField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ComesBack(PathField, e))
        {
            ShowPath();
        }
    }

    /// <summary>Puts the folder of the rows back in the field, whatever was typed there.</summary>
    internal void ShowPath() => PathField.Text = Folder;

    /// <summary>
    /// True when the keyboard left <paramref name="field"/> only for a menu (its own, for paste), another program, or a
    /// question or dialog of the app: it comes back, so typed text stays.
    /// </summary>
    internal static bool ComesBack(FrameworkElement field, KeyboardFocusChangedEventArgs e) => e.NewFocus switch
    {
        null => Window.GetWindow(field) is not { IsActive: true },
        MenuBase or MenuItem => true,
        Visual taken => Window.GetWindow(taken) is ModalDialog ||
            (Window.GetWindow(field) is MainWindow { QuestionCardOpen: true } &&
                !ReferenceEquals(PresentationSource.FromVisual(taken), PresentationSource.FromVisual(field))),
        _ => false,
    };

    private async Task OpenAsync(FileRow row)
    {
        if (row.IsUp)
        {
            await GoUpAsync().ConfigureAwait(true);
            return;
        }

        if (Side is LocalFiles && row.Entry.Kind != FileKind.File && FileNames.LeadsToNeighbour(row.Entry.Name) is { } neighbour)
        {
            Failed?.Invoke($"{FileWords.Visible(row.Entry.Name)}: {neighbour}");
            return;
        }

        if (row.Entry.Kind == FileKind.Folder)
        {
            await GoAsync(Side.Join(Folder, row.Entry.Name)).ConfigureAwait(true);
            return;
        }

        // With Ctrl or Shift a click picks rows, and Enter is not F3.
        bool view = Keyboard.Modifiers == ModifierKeys.None;
        string? noFolder = null;
        if (row.Entry.Kind == FileKind.Link)
        {
            bool local = Side is LocalFiles;
            string folder = Folder;
            noFolder = await GoAsync(Side.Join(folder, row.Entry.Name), quiet: true).ConfigureAwait(true);
            if (noFolder is null || _stopped || !Shows(local, folder))
            {
                // It is open, or another folder was asked for meanwhile.
                return;
            }
        }

        if (view)
        {
            FileOpened?.Invoke(this, row.Entry, noFolder);
        }
    }

    private void ToggleAndDown()
    {
        if (_cursor is null)
        {
            return;
        }

        // The arrows and a click select the row they reach, and Insert marks that row.
        bool reached = !_marking && !_cursor.IsUp && List.SelectedItems.Count == 1;
        _syncing = true;
        try
        {
            if (_cursor.IsUp)
            {
                // `..` is never marked; the cursor only moves down.
                List.SelectedItems.Remove(_cursor);
            }
            else if (!List.SelectedItems.Contains(_cursor))
            {
                List.SelectedItems.Add(_cursor);
            }
            else if (!reached)
            {
                List.SelectedItems.Remove(_cursor);
            }

            int index = IndexOfCursor();
            if (index + 1 < _rows.Count)
            {
                _cursor = _rows[index + 1];
                _cursorIndex = index + 1;
            }
        }
        finally
        {
            _syncing = false;
        }

        _marking = List.SelectedItems.Count > 0;
        if (!_marking)
        {
            // No mark is left: the row is reached, as by an arrow.
            ReachCursor();
        }

        FocusCursor();
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && !_focusing)
        {
            _marking = false;
            _picked = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
        }

        StopUnmarkedCounts();
        if (!_painting)
        {
            SelectionChanged?.Invoke(this);
        }
    }

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e) =>
        WatchAction(List_MouseDoubleClickAsync(sender, e), "opening it");

    private async Task List_MouseDoubleClickAsync(object sender, MouseButtonEventArgs e)
    {
        // WPF raises this for two quick right clicks too, and when the rows moved between the two presses.
        if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) is { } row && _pressed == (Folder, row.Entry.Name))
        {
            // This press opens the row, so moving the mouse must not drag or select.
            _dragStart = null;
            List.ReleaseMouseCapture();
            await OpenAsync(row).ConfigureAwait(true);
        }
    }

    private void List_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateNameWidth();

    private void Heading_Click(object sender, RoutedEventArgs e) =>
        WatchAction(Heading_ClickAsync(sender, e), "sorting");

    private async Task Heading_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } header || header.Role == GridViewColumnHeaderRole.Padding)
        {
            return;
        }

        FileSort sort = SortOf(column);
        _descending = sort == _sort ? !_descending : false;
        _sort = sort;
        bool lost = Side is RemoteFiles { IsConnected: false };
        if (_builtSide is null || (!lost && (IsReading || HasOldRows || KeepsRows || _selectAfter is not null)))
        {
            // The coming listing will be sorted this way.
            await ReloadAsync().ConfigureAwait(true);
            return;
        }

        // Re-sort the rows here; a slow or lost server is not asked. A name still to be selected waits for the next
        // listing.
        string? name = _selectAfter;
        _selectAfter = null;
        _reloads++;
        try
        {
            Build(Entries, sameFolder: true);
        }
        finally
        {
            _selectAfter = name;
            _reloads--;
        }
    }

    private void PathField_KeyDown(object sender, KeyEventArgs e) =>
        WatchAction(PathField_KeyDownAsync(sender, e), "going there");

    private async Task PathField_KeyDownAsync(object sender, KeyEventArgs e)
    {
        Activated?.Invoke(this);
        if (e.Key == Key.Escape)
        {
            PathField.Text = Folder;
            FocusList();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        _entered = PathField.Text;
        await GoTypedAsync(_entered).ConfigureAwait(true);
    }

    /// <summary>The last entered path: while the field holds it, nobody is typing.</summary>
    private string? _entered;

    private bool IsTypingPath => PathField.IsKeyboardFocusWithin && PathField.Text != Folder && PathField.Text != _entered;

    /// <summary>
    /// Nothing is ever done to what was typed. It is tried as a folder first; only if that fails is it looked at, and a
    /// file is selected in its folder.
    /// </summary>
    private async Task GoTypedAsync(string typed)
    {
        IFileSide side = Side;
        bool local = side is LocalFiles;
        string from = Folder;
        Opening asked = Ask(side, string.IsNullOrWhiteSpace(typed) ? side.Home : typed);
        try
        {
            await GoAskedAsync(asked, side, local, from, typed).ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(_asked, asked))
            {
                SetAsked(null);
            }
        }
    }

    /// <summary>A later request, or Escape, takes <paramref name="asked"/> away; then nothing more happens.</summary>
    private async Task GoAskedAsync(Opening asked, IFileSide side, bool local, string from, string typed)
    {
        string path = typed.Trim();
        if (path.Length > 2 && path[0] is '"' or '\'' && path[^1] == path[0])
        {
            // Explorer copies a path in quotes, and a shell quotes one with a blank.
            path = path[1..^1];
        }

        if (local && path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path, UriKind.Absolute, out Uri? link))
        {
            path = link.LocalPath;
        }

        if (path != typed && await LocateAsync(side, typed, from).ConfigureAwait(true) is not null)
        {
            // The blanks or quotes belong to the name: Copy Path writes it exactly.
            path = typed;
        }

        if (!ReferenceEquals(_asked, asked))
        {
            return;
        }

        string folder = path;
        string? reason;
        int generation = _generation;
        try
        {
            folder = await side.ResolveAsync(path, from).ConfigureAwait(true);
            if (!ReferenceEquals(_asked, asked) || !ReferenceEquals(side, Side))
            {
                // Overtaken, or the panes swapped meanwhile and the path is not one of this side.
                return;
            }

            Task<string?> going = GoAsync(folder, quiet: true);
            generation = _generation;
            reason = await going.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            reason = OneLine(ex.Message);
        }

        if (reason is null)
        {
            // Null too when another path or a swap of the panes overtook it.
            if (PathField.IsKeyboardFocusWithin && !IsTypingPath && Shows(local, folder))
            {
                FocusList();
            }

            return;
        }

        if (!ReferenceEquals(_asked, asked))
        {
            if (_asked is not null || _coming is not null || (generation != _generation && !Shows(local, from)))
            {
                // Overtaken. A mere reread does not count.
                return;
            }

            // Only our own failed listing took it away, so carry on.
            SetAsked(asked);
        }

        (string Folder, string? Name)? found = await LocateAsync(side, path, from).ConfigureAwait(true);
        if (!ReferenceEquals(_asked, asked) || !ReferenceEquals(side, Side))
        {
            return;
        }

        if (found is not { Name: { } name } file)
        {
            // First, or the other pane's `opening …` would take the line back.
            SetAsked(null);
            Failed?.Invoke($"{folder}: {reason}");
            return;
        }

        // `c:\` and `C:\` are the same folder: the rows stay, and so does a filter that shows the file.
        string holder = string.Equals(file.Folder, Folder, NameComparison) ? Folder : file.Folder;
        if (!Shows(local, holder) || Named(_every, name) is null)
        {
            if (await GoAsync(holder, row: name).ConfigureAwait(true) is not null || !Shows(local, holder))
            {
                return;
            }
        }

        if (PathField.IsKeyboardFocusWithin && !IsTypingPath)
        {
            GoToRow(name);
        }
    }

    /// <summary>Null when nothing has exactly this path, or nobody can tell; opening it then says why.</summary>
    private static async Task<(string Folder, string? Name)?> LocateAsync(IFileSide side, string path, string from)
    {
        try
        {
            return await side.LocateAsync(path, from).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            return null;
        }
    }

    /// <summary>Selects the name alone, as a click does. A filter that hides it closes.</summary>
    private void GoToRow(string name)
    {
        if (Named(_every, name) is not { } row)
        {
            FocusList();
            return;
        }

        if (!_rows.Contains(row))
        {
            PutAwayStrip();
        }

        _cursor = row;
        _cursorIndex = _rows.IndexOf(row);
        _hiddenCursor = null;
        ReachCursor();
        FocusKeyboardRow();
    }

    private static string OneLine(string message)
    {
        string line = FileWords.Reason(message);
        return line.Length == 0 ? "could not be opened" : line;
    }

    /// <summary>A row, <c>..</c> or an entry, with the column texts.</summary>
    public sealed class FileRow : INotifyPropertyChanged
    {
        private long? _counted;
        private PaneSign? _sign;
        private bool _takesDrop;

        public FileRow(FileEntry entry, bool up, bool local, DateTime now)
        {
            Entry = entry;
            IsUp = up;
            Hidden = !up && entry.Hidden;

            // A drive's name ends with its own backslash: C:\ (PLAN.md 7.1).
            string suffix = up || (local && entry.Name.EndsWith('\\')) ? string.Empty
                : entry.Kind == FileKind.Folder ? (local ? "\\" : "/")
                : entry.Kind == FileKind.Link ? " →"
                : string.Empty;
            Display = FileWords.Visible(entry.Name) + suffix;
            SizeText = entry.Kind == FileKind.File ? FileText.Size(entry.Size) : string.Empty;
            SayChanged(now);
            Permissions = up ? string.Empty : entry.Permissions;
            Owner = up ? string.Empty : entry.Owner;
            Group = up ? string.Empty : entry.Group;
            IsFolder = up || entry.Kind == FileKind.Folder;
        }

        public FileEntry Entry { get; }

        public bool IsUp { get; }

        public bool Hidden { get; }

        public string Display { get; }

        public string SizeText { get; private set; }

        /// <summary>
        /// The counted size; null when nothing was counted. Only this, <see cref="Sign"/>, <see cref="ChangedText"/>
        /// and <see cref="TakesDrop"/> change in a row.
        /// </summary>
        public long? Counted
        {
            get => _counted;
            set
            {
                if (_counted != value)
                {
                    _counted = value;
                    SizeText = value is { } size ? FileText.Size(size) : string.Empty;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeText)));
                }
            }
        }

        /// <summary>The result of comparing the panes; null when nothing is compared (PLAN.md 7.1).</summary>
        public PaneSign? Sign
        {
            get => _sign;
            set
            {
                if (_sign != value)
                {
                    _sign = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
                }
            }
        }

        /// <summary>A drag is over the row, and a drop goes into its folder.</summary>
        public bool TakesDrop
        {
            get => _takesDrop;
            set
            {
                if (_takesDrop != value)
                {
                    _takesDrop = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TakesDrop)));
                }
            }
        }

        public string SignText => _sign switch
        {
            PaneSign.OnlyHere => "+",
            PaneSign.Newer => "›",
            PaneSign.Differs => "≠",
            _ => string.Empty,
        };

        /// <summary>The sign, or the colour that stands for one, in a screen reader's words.</summary>
        public string SignWords => _sign switch
        {
            PaneSign.OnlyHere => "only on this side",
            PaneSign.Newer => "newer than the other one",
            PaneSign.Older => "older than the other one",
            PaneSign.Differs => "differs, same time",
            PaneSign.Same => "the same on both sides",
            _ => string.Empty,
        };

        /// <summary>Shown in <c>Dim</c>: a hidden name, or, while comparing, one that is the same on both sides.</summary>
        public bool Faint => _sign is { } sign ? sign == PaneSign.Same : Hidden;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string ChangedText { get; private set; } = string.Empty;

        /// <summary>Words the time for today's date: what shows "09:05" today shows "3 dec" later.</summary>
        internal void SayChanged(DateTime now)
        {
            string text = IsUp || Entry.Changed == DateTime.MinValue ? string.Empty : FileText.Changed(Entry.Changed.ToLocalTime(), now);
            if (text != ChangedText)
            {
                ChangedText = text;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChangedText)));
            }
        }

        /// <summary>The full time, for the tooltip; built only when asked for.</summary>
        public string? ChangedFull => IsUp || Entry.Changed == DateTime.MinValue
            ? null
            : Entry.Changed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>True also for <c>..</c>. Folders are shown in <c>Acc</c>.</summary>
        public bool IsFolder { get; }

        public string Permissions { get; }

        public string Owner { get; }

        public string Group { get; }
    }
}
