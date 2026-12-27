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

/// <summary>One side of the file tab (PLAN.md 7.1): a path, a heading row and the folder's rows.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "A stopped list's token has no timer to free; StopWatching ends the last one.")]
public partial class FilePane : UserControl
{
    // Replaced whole on every read of the folder: one reset for the list, not
    // a change notice per row (a 50,000-entry folder, PLAN.md 7.1).
    private FileRowList _every = new([]);

    /// <summary>The rows the list shows: <see cref="_every"/> itself, or what fits the filter.</summary>
    private FileRowList _rows;
    private FileSort _sort = FileSort.Name;
    private bool _descending;
    private FileSort _builtSort = FileSort.Name;
    private bool _builtDescending;
    private int _generation;

    /// <summary>Ends the list on its way: a newer folder and the tab's close do not wait for it.</summary>
    private CancellationTokenSource? _listStop;
    private string? _selectAfter;
    private FileRow? _cursor;

    /// <summary>The cursor's index in <see cref="_rows"/>, kept so marking does not scan it (vetting G-10).</summary>
    private int _cursorIndex = -1;
    private bool _syncing;
    private bool _focusing;
    private bool _marking;

    /// <summary>The last change of the selection came with Ctrl or Shift: even one row is then a mark (PLAN.md 7.1).</summary>
    private bool _picked;
    private bool _opening;
    private bool _reloadAfter;
    private IFileSide? _builtSide;
    private Point? _dragStart;
    private FileRow? _dragRow;
    private FileRow[] _dragSelected = [];
    private string _dragFolder = string.Empty;

    /// <summary>The row the left button went down on, and its folder: a second press opens it only when it is on the same one.</summary>
    private (string Folder, string Name)? _pressed;

    // This PC's folder is watched; a change reads it again at most every 500 ms (PLAN.md 7.1).
    private readonly DispatcherTimer _changed = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private FolderWatcher? _watcher;

    /// <summary>When the newest listing began.</summary>
    private DateTime _listedFrom;

    /// <summary>The folder shown, when Windows has said that it cannot watch it.</summary>
    private string? _unwatched;

    /// <summary>The pane the watcher reports to: it changes when the panes swap.</summary>
    private StrongBox<FilePane>? _watchedBy;
    private bool _changedWhileHidden;

    // The tab has closed: no re-list and no watcher may start again (G-1).
    private bool _stopped;

    public FileView? Owner { get; set; }

    /// <summary>Rows dragged from another pane of this tab: source, target, entries, folder, move.</summary>
    public event Action<FilePane, FilePane, IFileSide, IFileSide, string, IReadOnlyList<FileEntry>, string, bool>? RowsDropped;

    /// <summary>A drop was taken, whatever comes of it: what the line said before it is over.</summary>
    public event Action? DropTaken;

    /// <summary>Paths dropped from Explorer: the target pane and the paths.</summary>
    public event Action<FilePane, IFileSide, string, IReadOnlyList<string>>? PathsDropped;

    /// <summary>Files dropped that are nowhere on a disk: the program gives them only until this returns.</summary>
    public event Action<FilePane, IFileSide, string, System.Runtime.InteropServices.ComTypes.IDataObject>? VirtualDropped;

    /// <summary>The side menu asked for the other side: true means the server.</summary>
    public event Action<FilePane, bool>? SideRequested;

    /// <summary>The side menu asked for one of this PC's drives, by its top: <c>D:\</c>.</summary>
    public event Action<FilePane, string>? DriveRequested;

    public FilePane()
    {
        _rows = _every;
        InitializeComponent();
        InitMarking();
        InitPattern();
        InitFilter();
        InitColumns();

        // Rows made anew under a drag: its next look says where a drop goes, and before that it goes nowhere.
        RowsBuilt += _ => ForgetDrop();
        _changed.Tick += async (_, _) => await OnChangedAsync().ConfigureAwait(true);
        AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(Heading_Click));
    }

    public IFileSide Side { get; private set; } = null!;

    public string RemoteName { get; set; } = "server";

    public string? LastFailure { get; private set; }

    /// <summary>This PC's names ignore case; the server's do not.</summary>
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

    /// <summary>The pane moved to another folder.</summary>
    public event Action? FolderChanged;

    /// <summary>The rows were made anew: another folder, or this one read again and found changed.</summary>
    public event Action<FilePane>? RowsBuilt;

    /// <summary>
    /// Enter or a double-click on a file, or on a link that opened as no folder: with the reason why
    /// not then, else null. The tab shows it as F3 does (PLAN.md 7.1).
    /// </summary>
    public event Action<FilePane, FileEntry, string?>? FileOpened;

    /// <summary>The star beside the drop-down was clicked (PLAN.md 7.1).</summary>
    public event Action<FilePane>? StarClicked;

    /// <summary>The folder's rows, <c>..</c> and those the filter hides among them.</summary>
    internal IReadOnlyList<FileRow> EveryRow => _every;

    /// <summary>The row menu asked for a key; the tab runs it as if it were pressed.</summary>
    public event Action<KeyCommand>? KeyRequested;

    /// <summary>The row menu's View or Edit, for the one row the menu is for: the keys take the row the keyboard is on.</summary>
    public event Action<KeyCommand, FileEntry>? RowRequested;

    /// <summary>The one row the open row menu is for; null when it is for several or none.</summary>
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
    /// A new connection to the same server: the folder, rows and prompt stay
    /// until <see cref="GoAsync"/> replaces them, so nothing acts in a folder
    /// the pane does not show (review F004).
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
    /// Lists the folder on the new side first; only a working listing changes this pane.
    /// Null when a newer switch or folder took over meanwhile: that one decides what is shown.
    /// Back and forward give their <paramref name="place"/>, for its row; a new place may name its <paramref name="row"/>.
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            if (generation != _generation || _stopped)
            {
                return null;
            }

            string reason = OneLine(ex.Message);
            shown = false;
            _opening = false;
            _listing = false;
            _going = null;
            _selectAfter = null;
            EndOpening(opening);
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

    /// <param name="row">Selected when the folder is there; of a folder that does not open, or is overtaken, nothing is left.</param>
    public async Task<string?> GoAsync(string folder, bool quiet = false, string? row = null)
    {
        if (_stopped)
        {
            return null;
        }

        if (OnItsWay(Side, folder) is { } sameOne)
        {
            // Of a quiet one, whoever asked first makes something: once is enough.
            return await sameOne.ConfigureAwait(true) is false && !quiet ? LastFailure : null;
        }

        int generation = ++_generation;
        Opening? opening = BeginOpening(Side, folder, place: null);
        if (opening is not null || row is not null)
        {
            _selectAfter = row;
        }

        bool? shown = null;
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
            Folder = folder;

            // A path being typed is not erased by a reload (review F096), nor by a slow folder that comes now.
            if (!typing)
            {
                PathField.Text = folder;
            }

            if (same && _selectAfter is null && _builtSort == _sort && _builtDescending == _descending && SameEntries(entries))
            {
                // Read again and found as it was (a watcher's spurious change, a
                // tab shown again): the rows, selection and keyboard stay put.
                // A watcher an error ended is made again (review F097).
                HasOldRows = false;
                Watch();
                return null;
            }

            if (same && _selectAfter is null && KeepsRows)
            {
                // Not under the user's hand: the press or the menu is for a row that is there. The timer reads it again.
                HasOldRows = true;
                StartChanged();
                return null;
            }

            Build(entries, same);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            string reason = OneLine(ex.Message);
            if (generation == _generation)
            {
                if (_opening)
                {
                    // The name was for the folder that did not open: here it would take the marks at the next re-read.
                    _selectAfter = null;
                }

                shown = false;
                _opening = false;
                _listing = false;
                EndOpening(opening);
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

    /// <summary>The list before this one is over; not Cancel, or what waits for it would go on right here.</summary>
    private CancellationToken NewListing()
    {
        EndListing();
        _listStop = new CancellationTokenSource();

        // A second early, as a file system's clock is coarser.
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

    /// <summary>The newest re-read, for whoever must have its rows: one it overtakes ends at once, with the rows there were.</summary>
    internal Task NewestReload { get; private set; } = Task.CompletedTask;

    public Task ReloadAsync() => NewestReload = ReadAgainAsync();

    private async Task ReadAgainAsync()
    {
        if (_opening)
        {
            // Another folder is on its way, and it is read fresh. If it fails, this one is read again.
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

    /// <summary>The pane shows this folder and is not on its way to another.</summary>
    public bool Shows(bool local, string folder) =>
        !_opening && (Side is LocalFiles) == local && string.Equals(Folder, folder, StringComparison.Ordinal);

    /// <summary>
    /// Reads this PC's folder again if it changed while the tab was hidden; the
    /// tab calls it when it is shown (PLAN.md 7.1).
    /// </summary>
    public async Task ReloadIfChangedAsync()
    {
        if (_changedWhileHidden)
        {
            _changedWhileHidden = false;
            await ReloadAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Stops watching this PC's folder: the tab is closing.</summary>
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
    /// Watches this PC's folder, so a file another program writes, renames or
    /// deletes shows without Ctrl+R (PLAN.md 7.1). The drives list and a folder
    /// Windows cannot watch are read again only by Ctrl+R.
    /// </summary>
    private void Watch()
    {
        if (Side is not LocalFiles || !string.Equals(_unwatched, Folder, StringComparison.OrdinalIgnoreCase))
        {
            // Another place, which may be watched: when this one is shown again it is tried again.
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

    /// <summary>Not on the window's thread: on a share that has gone it takes long.</summary>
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
                // A name came or went since the listing began, and nobody watched yet.
                Changed();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is watched from here on all the same.
        }

        // On another thread: the first change of a burst starts the 500 ms timer, and the others are
        // not told one by one, as a thousand files would hold up the keys.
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

    /// <summary>
    /// Too many changes at once, or the folder went away: it is read all again,
    /// with a new watcher, since this one has stopped (review F097).
    /// </summary>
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
                // Nothing has changed there, and the next watcher would end the same way.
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
            // While this tab copies into the folder, a growing part file is not
            // worth a re-list every half second (vetting G-6).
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

        // Hidden only: a tab shown in another group follows its folder (review F094).
        if (Owner is { IsActive: false, IsShown: false })
        {
            _changed.Stop();
            _changedWhileHidden = true;
            return;
        }

        // Not under the user's hands: a folder on its way, a pressed row or a drag, the row
        // menu, the path being typed, a name being typed. The timer tries again.
        if (_opening || Reloading || KeepsRows || PathField.IsKeyboardFocusWithin || Owner is { IsNaming: true })
        {
            return;
        }

        _changed.Stop();
        if (Side is RemoteFiles { IsConnected: false })
        {
            // The connection went meanwhile, and the line says so: once it is back every pane is read again.
            return;
        }

        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>Another day has begun: the rows stay, and say it.</summary>
    internal void SayChangedTimes(DateTime now)
    {
        foreach (FileRow row in _every)
        {
            row.SayChanged(now);
        }
    }

    /// <summary>Selects this name after the next reload (a rename or a new folder).</summary>
    public void SelectAfterReload(string name)
    {
        _selectAfter = name;
        HiddenAfter = null;
    }

    /// <summary>The name that was to be selected after the last read, when it is there and the filter hides it.</summary>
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
            // Here a \ is a letter like any other.
            string folder = Folder.TrimEnd('/');
            row = folder[(folder.LastIndexOf('/') + 1)..];
        }

        await GoAsync(parent, row: row).ConfigureAwait(true);
    }

    /// <summary>True when a fresh listing of this folder holds exactly the rows there are.</summary>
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

        // The strip goes with its folder, and the keyboard from its field to the list.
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

            // A row whose name and entry did not change is kept: a folder being
            // written into re-lists its whole self, and every row used to be
            // made again (vetting G-6). Only in the same folder, so the cursor
            // never stays on a same-named row of another one (vetting R45-4).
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
                    // A name can come back as a folder, which fits another pattern than a file.
                    back |= Fits(row) ? selected.Add(row.Entry.Name) : !_resting.Add(row);
                }
            }

            if (back)
            {
                // It is a mark again, and a row that was only reached beside it is none.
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
                // The new name has the keyboard and the marks stay: they may be what goes into the folder just made.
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
                    // All of it is gone (deleted, moved): the keyboard's row is
                    // selected, as if an arrow had reached it (PLAN.md 7.1).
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

    /// <summary>The row of this name, exactly; on this PC, where a name is typed in any case, else one that differs in that.</summary>
    private FileRow? Named(FileRowList rows, string name) =>
        rows.FirstOrDefault(row => !row.IsUp && string.Equals(row.Entry.Name, name, StringComparison.Ordinal)) ??
        rows.FirstOrDefault(row => !row.IsUp && string.Equals(row.Entry.Name, name, NameComparison));

    /// <summary>The row of this name among the new ones, else the one in its place.</summary>
    private FileRow? SameRow(FileRow? was, FileRowList before, FileRowList rows) => was is null
        ? null
        : (was.IsUp ? rows.FirstOrDefault(row => row.IsUp) : Named(rows, was.Entry.Name))
            ?? RowInPlaceOf(before, before.IndexOf(was), rows);

    /// <summary>
    /// The row that takes the place of one that is gone: the next one of every
    /// row there was that is among the new ones, else the nearest one above it.
    /// Null: only <c>..</c> is left, or there was no such row.
    /// </summary>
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

    /// <summary>True while it reads its own folder again: the selection change is the reload's, not the user's.</summary>
    public bool Reloading => _reloads > 0;

    /// <summary>One can overtake another, whose end is not the newer one's.</summary>
    private int _reloads;

    /// <summary>Moves the keyboard to the cursor's row without changing the selection.</summary>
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

        // Focusing a row selects it and clears the marks; put back the rows
        // that were selected, without walking the list (vetting G-10).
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

    /// <summary>The selected rows' names, compared exactly: a folder of this PC too can hold two that differ in case.</summary>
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
            // Not under a drag: a column that comes or goes would take the edge from the pointer.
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
            // The pane has become too narrow for what was dragged: that much is given back until there is room again.
            double back = Math.Clamp(missing, 0, Math.Max(0, Wanted(column) - _usualWidths[HeadingOf(column)]));
            column.Width = Wanted(column) - back;
            missing -= back;
        }

        NameColumn.Width = Math.Max(80, room - Beside().Sum(column => column.Width));
    }

    /// <summary>A column, just before `changed`; it stays put when it is already as asked.</summary>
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

    private async void List_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Activated?.Invoke(this);
        if (List.IsKeyboardFocused &&
            e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            // The list has the keyboard and none of its rows (after a tab switch,
            // Tab or a closed viewer): WPF would go on from the list's edge, up to
            // the path field. The keyboard's row takes it, and the key starts there.
            FocusCursor();
            if (_rows.Count == 0)
            {
                // Nothing to go to: WPF would leave the list for the nearest field.
                e.Handled = true;
                return;
            }
        }

        // A page is ours with no marks too: WPF's is a row longer, and none of the rows seen stays in sight.
        if ((_marking || e.Key is Key.PageUp or Key.PageDown) && Keyboard.Modifiers == ModifierKeys.None &&
            e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            e.Handled = true;
            MoveCursor(e.Key);
            return;
        }

        // Mark a row is the Keyboard page's key (Insert by default, PLAN.md 5).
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

        // These four only here, where nothing types: in the path field they are text.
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
                    // Held on from a field or a folder just opened: one press opens one thing.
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
        // From here on the row that stood in for a hidden one is the keyboard's own; none did when nothing fits.
        if (_rows.Count > 0)
        {
            _hiddenCursor = null;
        }

        // A path typed and not entered goes at the latest now: a question or a menu may have been in between.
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

    /// <summary>The mouse's back and forward buttons, anywhere over the pane: its folder back and forward (PLAN.md 7.1).</summary>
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
            // The row under another button belongs to the folder shown.
            return;
        }

        // On this pane, and the keyboard on its row, as from its menu.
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
            // A plain press collapses the selection to the pressed row; the drag
            // takes the rows that were selected when it was pressed.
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

    /// <summary>
    /// A data object lives on a pool thread, as Explorer reads it there; the
    /// window's thread gets a proxy for it.
    /// </summary>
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

    /// <summary>The rows being dragged from this process, or null when the drag is not ours.</summary>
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

    /// <summary>
    /// DragEnter too: from one cell of a row to the next WPF raises a leave and an enter, and the row would go dark in between.
    /// </summary>
    private void List_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_dropData.TryGetTarget(out IDataObject? data) || !ReferenceEquals(data, e.Data))
        {
            // A new drag: it asks anew where a link leads.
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

    /// <summary>A right press on a heading or the scroll bar is not a press on the empty list.</summary>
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

    /// <summary>The menu key, with nothing marked or selected: the menu is for the keyboard's row.</summary>
    private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.CursorLeft < 0 && Selected.Count == 0)
        {
            ReachCursor();
        }
    }

    /// <summary>What the menu is for, when that is not just the row the keyboard is on.</summary>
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

        // The arrows do not stop on that line: a screen reader says it as the menu's name.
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
                // Each item names its key, as the Keyboard page has it.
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
                // By name: read again while the menu was open, the row can have another size, or be gone.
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

        // The list scrolls by whole rows, so what it shows is counted in rows.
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

        // With no marks the row it reaches is the selection, as with an arrow, and so is `..`, which FocusCursor leaves out.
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

    /// <summary>The cursor's place, kept from the last move so marking does not scan every row (vetting G-10).</summary>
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
        // Before the menu, as for the favourites: the command line's window would take its keys.
        KeepKeyboard();
        SideMenu.PlacementTarget = SideLabel;
        SideMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        SideMenu.IsOpen = true;
    }

    /// <summary>The menu by its key: on the place the pane shows, from where the arrows go on (PLAN.md 7.1).</summary>
    internal void OpenSideMenuByKey()
    {
        OpenSideMenu();
        SideMenu.UpdateLayout();
        MenuItem[] places = [.. SideMenu.Items.OfType<MenuItem>()];
        _ = (Array.Find(places, place => place.IsChecked) ?? places[0]).Focus();
    }

    /// <summary>The tooltip names the key as the Keyboard page has it when it opens.</summary>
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

        // The menu opens at once with what is known; each drive's words come when it answers (PLAN.md 7.1).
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

            // The room stands where a key does, but it is none.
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

    /// <summary>Home and End, which WPF's menus do not know: the first drive, and the server as the last.</summary>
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

    /// <summary>A drive's words, and what a screen reader says: <c>D: data, 1.1 TB free</c>.</summary>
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

    /// <summary>
    /// The keys act on this pane now. A closing menu first gives the keyboard back to
    /// where it was, maybe the other pane's row, and that made the other pane the one in use.
    /// </summary>
    private void TakeKeyboard()
    {
        FocusList();
        Activated?.Invoke(this);
    }

    private void SideMenuRemote_Click(object sender, RoutedEventArgs e)
    {
        SideMenu.IsOpen = false;

        // Also while a drive that is slow to open is on its way: the server takes over.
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

    /// <summary>A path that was typed and not entered goes: over the rows stands the folder they are of.</summary>
    private void PathField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ComesBack(PathField, e))
        {
            ShowPath();
        }
    }

    /// <summary>The heading names the folder of the rows, whatever was typed there.</summary>
    internal void ShowPath() => PathField.Text = Folder;

    /// <summary>
    /// The keyboard went from <paramref name="field"/> only to a menu, as its own for a paste, to another program, or to a
    /// question or a dialog of the app's: it comes back, and what is typed stays. Anywhere else in the app the field is left.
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

        // The arrows and a click select the row they reach: Insert marks that row.
        bool reached = !_marking && !_cursor.IsUp && List.SelectedItems.Count == 1;
        _syncing = true;
        try
        {
            if (_cursor.IsUp)
            {
                // Never marked: it only moves down.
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

    private async void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // WPF raises this for two quick right clicks too, and when the rows moved between the two presses.
        if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) is { } row && _pressed == (Folder, row.Entry.Name))
        {
            // This press opens the row: moved on, it drags none and selects none.
            _dragStart = null;
            List.ReleaseMouseCapture();
            await OpenAsync(row).ConfigureAwait(true);
        }
    }

    private void List_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateNameWidth();

    private async void Heading_Click(object sender, RoutedEventArgs e)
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
            // The list that comes is sorted so.
            await ReloadAsync().ConfigureAwait(true);
            return;
        }

        // The rows are here: the server, slow or gone, is not asked for them again.
        // A name still to be selected is for the next list, not for these rows.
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

    private async void PathField_KeyDown(object sender, KeyEventArgs e)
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

    /// <summary>The path that was entered last: while it stands in the field nobody types.</summary>
    private string? _entered;

    private bool IsTypingPath => PathField.IsKeyboardFocusWithin && PathField.Text != Folder && PathField.Text != _entered;

    /// <summary>
    /// Shows what was typed or pasted; nothing is ever done to it. It is opened as a folder at once,
    /// which it mostly is, and looked at only when that fails: a file is selected in its folder.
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

    /// <summary>Whatever is asked of the pane after this path, and Escape, takes <paramref name="asked"/> away: then nothing more comes of it.</summary>
    private async Task GoAskedAsync(Opening asked, IFileSide side, bool local, string from, string typed)
    {
        string path = typed.Trim();
        if (path.Length > 2 && path[0] is '"' or '\'' && path[^1] == path[0])
        {
            // As Explorer copies a path, and as a shell shows one with a blank.
            path = path[1..^1];
        }

        if (local && path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path, UriKind.Absolute, out Uri? link))
        {
            path = link.LocalPath;
        }

        if (path != typed && await LocateAsync(side, typed, from).ConfigureAwait(true) is not null)
        {
            // The blanks or quotes are the name's own: Copy Path writes it exactly.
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
                // Overtaken; a folder that was only read again is no other one.
                return;
            }

            // The list that failed has ended it: it goes on.
            SetAsked(asked);
        }

        (string Folder, string? Name)? found = await LocateAsync(side, path, from).ConfigureAwait(true);
        if (!ReferenceEquals(_asked, asked) || !ReferenceEquals(side, Side))
        {
            return;
        }

        if (found is not { Name: { } name } file)
        {
            // First: the other pane's `opening …` would take the line back.
            SetAsked(null);
            Failed?.Invoke($"{folder}: {reason}");
            return;
        }

        // c:\ for C:\ is no other folder: the rows stay, and the filter too when it shows the file.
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

    /// <summary>What is there under exactly this path; null too when nobody can tell: opening it says why.</summary>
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

    /// <summary>The keyboard goes to this name and it alone is selected, as by a click; a filter that hides it closes.</summary>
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

    /// <summary>One row: <c>..</c> or a file, with the words the columns show.</summary>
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
        /// What was counted in this folder, null when nothing was. Only this, <see cref="Sign"/>, <see cref="ChangedText"/> and
        /// <see cref="TakesDrop"/> change in a row.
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

        /// <summary>What comparing the panes said of this row; null when nothing is compared (PLAN.md 7.1).</summary>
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

        /// <summary>The name is in <c>Dim</c>: a hidden one, or while the panes are compared only what is the same.</summary>
        public bool Faint => _sign is { } sign ? sign == PaneSign.Same : Hidden;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string ChangedText { get; private set; } = string.Empty;

        /// <summary>The changed time in the words of this day: "09:05" today is "3 dec" on another (vetting R45-5).</summary>
        internal void SayChanged(DateTime now)
        {
            string text = IsUp || Entry.Changed == DateTime.MinValue ? string.Empty : FileText.Changed(Entry.Changed.ToLocalTime(), now);
            if (text != ChangedText)
            {
                ChangedText = text;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChangedText)));
            }
        }

        /// <summary>The whole changed time, for the column's tooltip; made when it is asked for (vetting G-6).</summary>
        public string? ChangedFull => IsUp || Entry.Changed == DateTime.MinValue
            ? null
            : Entry.Changed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>A folder, or <c>..</c>: it is shown in <c>Acc</c>.</summary>
        public bool IsFolder { get; }

        public string Permissions { get; }

        public string Owner { get; }

        public string Group { get; }
    }
}
