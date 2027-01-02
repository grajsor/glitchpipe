using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The saved sessions that slide out of the header's <c>&gt;_ ssh</c> corner (PLAN.md 4.2, SCREENS.md 7.6): the folder
/// tree and its filter, the drawer's own message line and questions, and the folder actions.
/// </summary>
public partial class SessionDrawer : UserControl
{
    /// <summary>
    /// The drawer's own store, so its writes check the stamp its rows were read under: an outside change is refused
    /// even if others have read the file since. Tabs and the jump list read <see cref="SavedSessionStore.Shared"/>.
    /// </summary>
    private readonly SavedSessionStore _store = new();
    private SavedSessionLoadResult? _announcedResult;
    private readonly HashSet<string> _collapsed = new(StringComparer.OrdinalIgnoreCase);
    private string? _localLabelFor;
    private string _localLabel = string.Empty;
    private readonly SessionRowDrag _drag;
    private IReadOnlyList<SavedSession> _sessions = [];
    /// <summary>
    /// The tree's rows, kept on an unchanged reload (PLAN.md 4.2): a new list makes WPF rebuild every visible row,
    /// 100–280 ms with 2,000 sessions.
    /// </summary>
    private List<SessionTreeRow> _rows = [];
    /// <summary>True when the user picked the selected row, not the drawer by itself: New Connection then takes its folder.</summary>
    private bool _picked;
    private string? _error;
    private IReadOnlyList<SavedSession>? _undoSessions;
    private IReadOnlyList<string>? _undoFolders;
    private IReadOnlyDictionary<string, string>? _undoColours;
    private SavedSession? _undoPassword;
    private string? _undoName;
    private bool _undoOffered;
    private bool _keepingUndoMessage;
    private bool _loading;
    private Action? _confirmed;
    private string _renamingFolder = string.Empty;
    private TextBox? _renameField;
    private TextBlock? _renameName;
    private readonly DispatcherTimer _filterTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly SavedLayouts _layouts = new();
    private List<LayoutRow> _layoutRows = [];
    private IReadOnlyList<SavedLayout> _savedLayouts = [];
    private Action? _layoutConfirmed;
    private LastWindowsFile? _savingLayout;
    private string _renamingLayout = string.Empty;

    public SessionDrawer()
    {
        InitializeComponent();
        _drag = new SessionRowDrag(
            DrawerTree,
            DrawerGhostLayer,
            DrawerNoFolderBar,
            () => DrawerFilter.Text.Trim().Length > 0,
            DropRow,
            ExpandFolder,
            RefuseFilteredFolders);
        _filterTimer.Tick += (_, _) =>
        {
            _filterTimer.Stop();
            ShowRows(selectFirst: true);
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                EndUndo();
                ClearLayoutLine();
                HideLayoutNameField();
            }
        };
        // One menu for right-click, ▾ and Alt+Down, filled as it opens.
        DrawerLaunch.ContextMenu = new ContextMenu();
        RefreshLocalTip();
    }

    /// <summary>
    /// Under the + the drawer has a border all round, edge-to-edge only at the right (PLAN.md 7). The overlay caps the
    /// height (MaxHeight) and the list scrolls beyond it. Nothing measures the live drawer: that returned its last
    /// height and squeezed the list.
    /// </summary>
    public void SetDropDown(bool dropDown) =>
        DrawerRoot.BorderThickness = dropDown ? new Thickness(1) : new Thickness(0, 0, 1, 0);

    /// <summary>A new tab is to run the local program (PLAN.md 3.15).</summary>
    public event Action? LocalOpenRequested;

    /// <summary>A shell was picked in the list: save it as the local program and launch it (PLAN.md 3.15).</summary>
    public event Action<string>? LocalProgramPicked;

    /// <summary>Open the local program's box (PLAN.md 3.15).</summary>
    public event Action? LocalEditRequested;

    public event Action<SavedSession>? OpenRequested;

    /// <summary>
    /// Enter on the filter with no matching session, for a typed <c>user@host[:port]</c>: MainWindow opens it as a
    /// command-line target (PLAN.md 4.2).
    /// </summary>
    public event Action<CommandTarget>? QuickConnectRequested;

    public event Action<SavedSession>? OpenInNewTabRequested;

    public event Action<SavedLayout>? LayoutOpenRequested;

    public event Action<SavedSession>? EditRequested;

    /// <summary>Carries the picked row's folder, or <c>""</c>.</summary>
    public event Action<string>? NewSessionRequested;

    /// <summary>Something the drawer's own line cannot say, as it has moved on or is closed.</summary>
    public event Action<string>? NoticeRequested;

    public event Action? SettingsRequested;

    public event Action? ImportRequested;

    public event Action? ExportRequested;

    /// <summary>
    /// True with at least one saved session (the launcher rule, PLAN.md 7), or when the store cannot be read, which
    /// only the drawer explains.
    /// </summary>
    public bool HasSessionsOrReason => _error is not null || _sessions.Count > 0;

    /// <summary>The saved sessions were read, so a start that could not read them goes on.</summary>
    public event Action? SessionsRead;

    /// <summary>
    /// Reads the store and shows it. <paramref name="selectFirst"/> selects the first session; without it the selected
    /// row is kept.
    /// </summary>
    public void Reload(bool selectFirst = true)
    {
        _drag.Cancel();
        CancelRename();
        CancelQuestion();
        ClearLayoutLine();
        HideLayoutNameField();
        LoadLayouts();
        SavedSessionLoadResult result = _store.LoadIfChanged();
        if (result.Error is null)
        {
            _ = Dispatcher.BeginInvoke(() => SessionsRead?.Invoke()); // after whoever reloads is done with its message
        }

        _sessions = result.Sessions;
        _error = result.Error;
        ShowRows(selectFirst);
        Visibility shown = _error is null ? Visibility.Visible : Visibility.Collapsed;
        DrawerNewSession.Visibility = Visibility.Visible; // it connects without the saved sessions; the form says why it cannot save
        DrawerNewFolder.Visibility = shown;
        DrawerImport.Visibility = Visibility.Visible;
        DrawerExport.Visibility = Visibility.Visible;
        DrawerSettings.Visibility = Visibility.Visible;
        DrawerExport.IsEnabled = _error is not null || _sessions.Count > 0;
        DrawerUseBackup.Visibility = _error is not null && _store.HasUsableBackup() ? Visibility.Visible : Visibility.Collapsed;
        if (_error is not null)
        {
            SetMessage($"saved sessions could not be read · {_error}", "Bad");
        }

        // Any change to the file recolours the open tabs. LoadIfChanged returns the same result while unchanged, so
        // merely opening the drawer makes no tab read it again.
        if (!ReferenceEquals(result, _announcedResult))
        {
            _announcedResult = result;
            AnnounceSessionsChanged();
        }
    }

    /// <summary>Reads the launch button's text, name and tooltip from the current settings.</summary>
    public void RefreshLocalTip()
    {
        string program = AppSettings.Current.LocalProgram;
        DrawerLaunch.ToolTip = LocalTip(program);
        if (!string.Equals(program, _localLabelFor, StringComparison.Ordinal))
        {
            // Finding the default shell reads the disk: once per program, not per refill.
            _localLabelFor = program;
            _localLabel = LaunchLabel(program, LocalShell.IsOnPath);
        }

        DrawerLaunchText.Text = _localLabel;
        AutomationProperties.SetName(DrawerLaunch, _localLabel);
    }

    /// <summary>The shells offered, in this order, when installed (PLAN.md 3.15).</summary>
    internal static readonly (string Program, string Title)[] Shells =
    [
        ("pwsh.exe", "PowerShell (pwsh.exe)"),
        ("powershell.exe", "Windows PowerShell (powershell.exe)"),
        ("cmd.exe", "Command Prompt (cmd.exe)"),
    ];

    /// <summary>
    /// <c>Launch PowerShell (pwsh.exe)</c> for a listed shell, <c>Launch name</c> for any other program; an empty
    /// program is the default shell (PLAN.md 4.2).
    /// </summary>
    internal static string LaunchLabel(string program, Func<string, bool> onPath)
    {
        string commandLine = LocalShell.Expand(program);
        if (commandLine.Length == 0)
        {
            commandLine = LocalShell.DefaultProgram(onPath);
        }

        string name = LocalShell.ProgramNameOf(commandLine);
        foreach ((string shell, string title) in Shells)
        {
            if (string.Equals(name, Path.GetFileNameWithoutExtension(shell), StringComparison.OrdinalIgnoreCase))
            {
                return $"Launch {title}";
            }
        }

        return name.Length > 0 ? $"Launch {name}" : "Launch Local";
    }

    /// <summary><c>local · program</c>, or <c>local · default shell</c> while the program is empty.</summary>
    internal static string LocalTip(string program)
    {
        ArgumentNullException.ThrowIfNull(program);
        string trimmed = program.Trim();
        return trimmed.Length > 0 ? $"local · {trimmed}" : "local · default shell";
    }

    /// <summary>Shows a line from a sheet or an action.</summary>
    public void ShowStatus(string message) => SetMessage(message, "Dim");

    /// <summary>Lets a new tab work as a launcher.</summary>
    public void FocusFilter() =>
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            DrawerFilter.Focus();
            DrawerFilter.SelectAll();
        });

    private string SelectedFolder => DrawerTree.SelectedItem is SessionTreeRow row ? row.Folder : string.Empty;

    /// <summary>The file or a folder's colour changed; open tabs apply it (PLAN.md 4.1).</summary>
    public event Action? SessionsChanged;

    /// <param name="folded">The folder just opened or closed: the list then stays where it is scrolled to.</param>
    private void ShowRows(bool selectFirst, string? folded = null)
    {
        ScrollViewer? scroller = folded is null ? null : SessionRowDrag.FindScrollViewer(DrawerTree);
        double offset = scroller?.VerticalOffset ?? 0;
        _renamingFolder = string.Empty;
        _renameField = null;
        _renameName = null;
        (SessionTreeRowKind Kind, string Folder, string Name)? before = DrawerTree.SelectedItem is SessionTreeRow current
            ? (current.Kind, current.Folder, current.Session?.Name ?? string.Empty)
            : null;
        string filter = DrawerFilter.Text;
        RefreshLocalTip();
        ShowLayouts();
        SavedSession? addressed = AddressedSession(filter);
        List<SessionTreeRow> fresh = [.. SessionTree.WithCards(SessionTree.Build(_sessions, _store.Folders, filter, _collapsed, addressed))
            .Select(row => row.Kind == SessionTreeRowKind.Session && row.Session is { } session
                ? row with { Colour = _store.ColourOf(session) }
                : row.Kind == SessionTreeRowKind.Folder && _store.FolderColours.TryGetValue(row.Folder, out string? folderColour)
                    ? row with { FolderColour = folderColour }
                    : row)];
        bool picked = _picked;
        _loading = true;
        bool swapped = UpdateRows(fresh);
        _loading = false;

        SessionTreeRow? selected = selectFirst ? null : FindSelected(before);
        picked &= selected is not null;
        selected ??= FirstSessionRow(addressed);
        bool moved = !ReferenceEquals(DrawerTree.SelectedItem, selected);
        DrawerTree.SelectedItem = selected;
        _picked = picked; // set last: the changes above are none of the user's
        if (scroller is not null && swapped)
        {
            scroller.ScrollToVerticalOffset(offset);
            DrawerTree.UpdateLayout();
        }

        bool staysPut = folded is not null &&
            !(selected?.Kind == SessionTreeRowKind.Folder && string.Equals(selected.Folder, folded, StringComparison.OrdinalIgnoreCase));
        if (selected is not null && (swapped || moved) && !staysPut)
        {
            // Only when the selection or the list changed: this lays the tree out at once and builds any row not built
            // yet.
            DrawerTree.ScrollIntoView(selected);
        }

        bool empty = _rows.Count == 0 && _error is null;
        DrawerEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        CommandTarget? typed = empty ? CommandLine.TypedTarget(filter) : null;
        if (empty)
        {
            DrawerEmpty.Text = typed?.Target is { } target
                ? $"no session matches · Enter connects to {TargetText(target)}"
                : filter.Trim().Length == 0 && _sessions.Count == 0
                    ? "no saved sessions yet · New Connection… or Import…"
                    : $"no session matches “{filter.Trim()}”";
        }

        // Folding a folder does not end an Undo offer (PLAN.md 4.2); every other change to the rows does.
        if (_error is null && !(folded is not null && _undoOffered && typed?.Error is null))
        {
            // A refused target (a password, a malformed host) says why while it is typed.
            SetMessage(typed?.Error is { } error ? DrawerRefusal(error) : string.Empty, typed?.Error is null ? "Dim" : "Bad");
        }
    }

    /// <summary>
    /// Shows <paramref name="fresh"/> (PLAN.md 4.2): the list is kept for the same rows and replaced for any change
    /// (true). Changing rows in place left UI Automation with unreachable rows.
    /// </summary>
    private bool UpdateRows(List<SessionTreeRow> fresh)
    {
        if (ReferenceEquals(DrawerTree.ItemsSource, _rows) && _rows.SequenceEqual(fresh))
        {
            return false;
        }

        _rows = fresh;
        DrawerTree.ItemsSource = _rows;
        return true;
    }

    /// <summary>
    /// A refused target in the drawer's own words: the drawer cannot take a password, as there is no command line here.
    /// A malformed target keeps the parser's message (PLAN.md 4.2).
    /// </summary>
    private static string DrawerRefusal(string error) =>
        error == CommandLine.PasswordRefusal
            ? "a password cannot be typed here · type it in the tab"
            : error;

    /// <summary>The target as the drawer's "no session matches" line shows it.</summary>
    private static string TargetText((string User, string Host, int Port) target)
    {
        string host = target.Host.Contains(':', StringComparison.Ordinal) ? $"[{target.Host}]" : target.Host;
        return target.Port == 22
            ? $"{target.User}@{host}"
            : $"{target.User}@{host}:{target.Port}";
    }

    /// <summary>Null unless exactly one saved session has this whole address (PLAN.md 4.2).</summary>
    private SavedSession? AddressedSession(string typed)
    {
        if (CommandLine.TypedTarget(typed)?.Target is not { } target)
        {
            return null;
        }

        List<SavedSession> same = [.. _sessions.Where(session => session.Protocol == SessionProtocol.Ssh && session.Port == target.Port &&
            string.Equals(session.Host, target.Host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(session.EffectiveUser, target.User, StringComparison.Ordinal))];
        return same.Count == 1 ? same[0] : null;
    }

    private SessionTreeRow? FirstSessionRow(SavedSession? addressed) =>
        _rows.FirstOrDefault(row => addressed is not null && ReferenceEquals(row.Session, addressed))
            ?? _rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Session);

    private SessionTreeRow? FindSelected((SessionTreeRowKind Kind, string Folder, string Name)? before) =>
        before is not { } want
            ? null
            : _rows.FirstOrDefault(row => row.Kind == want.Kind &&
                string.Equals(row.Folder, want.Folder, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(row.Session?.Name ?? string.Empty, want.Name, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------- keyboard

    private void Drawer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DrawerQuestion.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CancelQuestion();
            return;
        }

        if (AppSettings.Current.KeyMap.Matches(KeyCommand.DrawerFilter, e))
        {
            e.Handled = true;
            FocusFilter();
        }
    }

    private void DrawerFilter_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            FlushFilter();
            if ((AddressedSession(DrawerFilter.Text) ?? SessionTree.FirstSession(_rows)) is { } session)
            {
                OpenRequested?.Invoke(session);
            }
            else if (CommandLine.TypedTarget(DrawerFilter.Text) is { Error: null } typed)
            {
                // Connect to the typed target. A refused one stays here with its message (PLAN.md 4.2).
                QuickConnectRequested?.Invoke(typed);
            }
            else if (_layoutRows.Count > 0 && DrawerFilter.Text.Trim().Length > 0)
            {
                // No session and no target: Enter opens the first matching layout. Never for an empty filter, where the
                // sessions may only be in closed folders.
                LayoutOpenRequested?.Invoke(_layoutRows[0].Layout);
            }
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            FlushFilter();
            MoveIntoTree();
        }
        else if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None)
        {
            // The launch button is above the filter (PLAN.md 4.2).
            e.Handled = true;
            _ = DrawerLaunch.Focus();
        }
        else if (e.Key == Key.Escape && DrawerQuestion.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CancelQuestion();
        }
    }

    private void MoveIntoTree()
    {
        SessionTreeRow? first = FirstSessionRow(AddressedSession(DrawerFilter.Text)) ?? (_rows.Count > 0 ? _rows[0] : null);
        if (first is null)
        {
            return;
        }

        DrawerTree.SelectedItem = first;
        _picked = true;
        DrawerTree.ScrollIntoView(first);
        if (DrawerTree.ItemContainerGenerator.ContainerFromItem(first) is ListBoxItem item)
        {
            item.Focus();
        }
        else
        {
            DrawerTree.Focus();
        }
    }

    private void DrawerTree_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // A folder's rename field lives inside its row, so its keys tunnel through here first. Enter, the arrows and F2
        // belong to the field: taking them here toggles the folder, and the rename is never saved.
        if (e.OriginalSource is TextBox || DrawerTree.SelectedItem is not SessionTreeRow row)
        {
            return;
        }

        bool folder = row.Kind == SessionTreeRowKind.Folder;

        // Up from the first row goes to the filter above the tree (PLAN.md 4.2).
        if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None &&
            _rows.Count > 0 && ReferenceEquals(row, _rows[0]))
        {
            e.Handled = true;
            FocusFilter();
            return;
        }

        // With Alt held, Windows sends the arrow as a system key: WPF reports Key.System, with the arrow in SystemKey.
        Key pressed = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && pressed is Key.Up or Key.Down)
        {
            e.Handled = true;
            MoveRowByKey(row, pressed == Key.Up ? -1 : 1);
            return;
        }

        // The keys for delete and edit or rename are set on the Keyboard page (PLAN.md 5).
        KeyMap keys = AppSettings.Current.KeyMap;
        if (keys.Matches(KeyCommand.DrawerDelete, e) && !folder && row.Session is { } doomed)
        {
            e.Handled = true;
            AskDelete(doomed);
            return;
        }

        if (keys.Matches(KeyCommand.DrawerEdit, e))
        {
            if (folder)
            {
                e.Handled = true;
                StartRename(row.Folder);
            }
            else if (row.Session is { } toEdit)
            {
                e.Handled = true;
                EditRequested?.Invoke(toEdit);
            }

            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                if (folder)
                {
                    SetCollapsed(row.Folder, !_collapsed.Contains(row.Folder));
                }
                else if (row.Session is { } session)
                {
                    OpenRequested?.Invoke(session);
                }

                break;
            case Key.Right when folder:
                e.Handled = true;
                SetCollapsed(row.Folder, false);
                break;
            case Key.Left when folder:
                e.Handled = true;
                SetCollapsed(row.Folder, true);
                break;
        }
    }

    private void DrawerTree_SelectionChanged(object sender, SelectionChangedEventArgs e) => _picked = true;

    /// <summary>Pressing the already selected row picks it, though no selection changes; a folder's arrow does not.</summary>
    private void DrawerTree_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<ToggleButton>(source) is null &&
            ItemsControl.ContainerFromElement(DrawerTree, source) is ListBoxItem { IsSelected: true })
        {
            _picked = true;
        }
    }

    private void DrawerTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(DrawerTree, e.OriginalSource as DependencyObject) is ListBoxItem
            {
                DataContext: SessionTreeRow { Kind: SessionTreeRowKind.Session, Session: { } session },
            })
        {
            OpenRequested?.Invoke(session);
        }
    }

    private void DrawerTree_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? source = e.OriginalSource as DependencyObject;
        if (source is null || FindAncestor<ToggleButton>(source) is not null)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(DrawerTree, source) is ListBoxItem { DataContext: SessionTreeRow row } &&
            row.Kind == SessionTreeRowKind.Folder)
        {
            SetCollapsed(row.Folder, !_collapsed.Contains(row.Folder));
        }
    }

    /// <summary>
    /// Enter launches (on ▾: opens the list), Alt+Down opens the list, the edit key opens the program's box, Down goes
    /// to the filter, Left/Right switch buttons (PLAN.md 4.2).
    /// </summary>
    private void DrawerLaunch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (AppSettings.Current.KeyMap.Matches(KeyCommand.DrawerEdit, e))
        {
            e.Handled = true;
            LocalEditRequested?.Invoke();
            return;
        }

        bool more = ReferenceEquals(sender, DrawerLaunchMore);
        if (e.Key == Key.System && e.SystemKey == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            OpenLaunchList();
            return;
        }

        switch (e.Key)
        {
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true;
                if (more)
                {
                    OpenLaunchList();
                }
                else
                {
                    LocalOpenRequested?.Invoke();
                }

                break;
            case Key.Down when Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true;
                FocusFilter();
                break;
            case Key.Up when Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true;
                break;
            case Key.Right when Keyboard.Modifiers == ModifierKeys.None && !more:
                e.Handled = true;
                _ = DrawerLaunchMore.Focus();
                break;
            case Key.Left when Keyboard.Modifiers == ModifierKeys.None && more:
                e.Handled = true;
                _ = DrawerLaunch.Focus();
                break;
        }
    }

    private void DrawerLaunch_Click(object sender, RoutedEventArgs e) => LocalOpenRequested?.Invoke();

    private void DrawerLaunchMore_Click(object sender, RoutedEventArgs e) => OpenLaunchList();

    /// <summary>Read as it opens, so an edit shows at once.</summary>
    private void DrawerLaunch_ToolTipOpening(object sender, ToolTipEventArgs e) => RefreshLocalTip();

    /// <summary>A right-click or the menu key gives the same list as ▾.</summary>
    private void DrawerLaunch_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (DrawerLaunch.ContextMenu is { } menu)
        {
            FillLaunchList(menu);
            menu.PlacementTarget = DrawerLaunch;
            menu.Placement = PlacementMode.MousePoint;
            menu.MinWidth = 0;
        }
    }

    /// <summary>Opens the list under the button and focuses it.</summary>
    private void OpenLaunchList()
    {
        if (DrawerLaunch.ContextMenu is not { } menu)
        {
            return;
        }

        FillLaunchList(menu);
        // Under the whole card and as wide as the card.
        menu.PlacementTarget = DrawerLaunchCard;
        menu.Placement = PlacementMode.Bottom;
        menu.MinWidth = DrawerLaunchCard.ActualWidth;
        menu.IsOpen = true;
    }

    /// <summary>
    /// The installed shells, the current one ticked, then Edit… (DESIGNGUIDE, Menus: one menu for ▾ and right-click). A
    /// pick is saved as the local program and launched.
    /// </summary>
    private void FillLaunchList(ContextMenu menu)
    {
        menu.Items.Clear();
        string current = LocalShell.ProgramNameOf(EffectiveLocalProgram());
        foreach ((string program, string title) in Shells)
        {
            if (!string.Equals(program, "cmd.exe", StringComparison.OrdinalIgnoreCase) && !LocalShell.IsOnPath(program))
            {
                continue;
            }

            var item = new MenuItem
            {
                Header = "_" + title,
                IsCheckable = true,
                IsChecked = string.Equals(current, Path.GetFileNameWithoutExtension(program), StringComparison.OrdinalIgnoreCase),
            };
            AutomationProperties.SetAutomationId(item, $"LaunchShell_{Path.GetFileNameWithoutExtension(program)}");
            string picked = program;
            item.Click += (_, _) => LocalProgramPicked?.Invoke(picked);
            _ = menu.Items.Add(item);
        }

        _ = menu.Items.Add(new Separator());
        var edit = new MenuItem { Header = "_Edit…" };
        AutomationProperties.SetAutomationId(edit, "LaunchEdit");
        edit.Click += (_, _) => LocalEditRequested?.Invoke();
        _ = menu.Items.Add(edit);
    }

    /// <summary>The setting, or the default shell while it is empty.</summary>
    private static string EffectiveLocalProgram()
    {
        string commandLine = LocalShell.Expand(AppSettings.Current.LocalProgram);
        return commandLine.Length > 0 ? commandLine : LocalShell.DefaultProgram(LocalShell.IsOnPath);
    }

    internal static T? FindAncestor<T>(DependencyObject? current)
        where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    // -------------------------------------------------------------- folders

    private void DrawerNewFolder_Click(object sender, RoutedEventArgs e)
    {
        CancelRename();
        DrawerNewFolderField.Text = string.Empty;
        DrawerNewFolderField.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DrawerNewFolderField.Focus());
    }

    private void DrawerNewFolderField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CreateFolder();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideNewFolderField();
        }
    }

    private void DrawerNewFolderField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DrawerNewFolderField.Visibility == Visibility.Visible)
        {
            HideNewFolderField();
        }
    }

    private void HideNewFolderField()
    {
        DrawerNewFolderField.Visibility = Visibility.Collapsed;
        DrawerNewFolderField.Text = string.Empty;
    }

    /// <summary>Enter creates an empty folder, which persists; an existing name is selected.</summary>
    private void CreateFolder()
    {
        string name = DrawerNewFolderField.Text.Trim();
        if (name.Length == 0)
        {
            HideNewFolderField();
            return;
        }

        string created;
        try
        {
            created = _store.CreateFolder(name);
        }
        catch (InvalidOperationException ex)
        {
            ShowRefused(ex, ex.Message);
            return; // the field keeps the bad name
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetMessage($"saved sessions could not be written · {ex.Message}", "Bad");
            return;
        }

        HideNewFolderField();
        DrawerFilter.Text = string.Empty; // a filter hides a folder without a match
        _filterTimer.Stop();
        Reload();
        SelectFolder(created);
    }

    private void AnnounceSessionsChanged() => SessionsChanged?.Invoke();

    private void FolderColour_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string chosen } && RowOf(sender) is { Kind: SessionTreeRowKind.Folder } row)
        {
            EndUndo();
            try
            {
                _store.SetFolderColour(row.Folder, chosen == "none" ? string.Empty : chosen);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                ShowRefused(ex, ex.Message);
                return;
            }

            Reload();
        }
    }

    private void FolderRename_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { Kind: SessionTreeRowKind.Folder } row)
        {
            StartRename(row.Folder);
        }
    }

    /// <summary>F2 on a folder header, or Rename in its menu: the name becomes a field in place.</summary>
    private void StartRename(string folder)
    {
        CancelRename();
        SessionTreeRow? row = _rows.FirstOrDefault(item => item.Kind == SessionTreeRowKind.Folder &&
            string.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase));
        if (row is null || DrawerTree.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem item)
        {
            return;
        }

        TextBox? field = FindVisual<TextBox>(item, box => AutomationProperties.GetAutomationId(box) == "DrawerFolderRenameField");
        if (field is null)
        {
            return;
        }

        _renamingFolder = row.Folder;
        _renameField = field;
        _renameName = FindVisual<TextBlock>(item, text => text.Name == "FolderName");
        if (_renameName is not null)
        {
            _renameName.Visibility = Visibility.Collapsed;
        }

        field.Text = row.Folder;
        field.Visibility = Visibility.Visible;
        DrawerTree.SelectedItem = row;
        DrawerTree.ScrollIntoView(row);
        field.Focus();
        field.SelectAll();
    }

    private void FolderRenameField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelRename();
            DrawerTree.Focus();
        }
    }

    private void FolderRenameField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CancelRename();

    private void CommitRename()
    {
        string old = _renamingFolder;
        string name = _renameField?.Text.Trim() ?? string.Empty;
        if (old.Length == 0)
        {
            return;
        }

        if (name.Length == 0 || string.Equals(name, old, StringComparison.Ordinal))
        {
            CancelRename();
            return;
        }

        EndUndo();
        IReadOnlyList<SavedSession> before = _sessions;
        IReadOnlyList<string> foldersBefore = _store.Folders;
        IReadOnlyDictionary<string, string> coloursBefore = _store.FolderColours;
        bool merged = !string.Equals(name, old, StringComparison.OrdinalIgnoreCase) && _store.Folders.Contains(name, StringComparer.OrdinalIgnoreCase);
        try
        {
            IReadOnlyList<SavedSession> updated = _store.RenameFolder(_sessions, old, name);
            string target = updated
                .Select(session => session.Folder)
                .FirstOrDefault(folder => folder.Length > 0 && string.Equals(folder, name, StringComparison.OrdinalIgnoreCase))
                ?? name;
            if (!merged && _collapsed.Remove(old))
            {
                _ = _collapsed.Add(target); // closed as it was
            }

            Reload();
            SelectFolder(target);
            if (merged)
            {
                BeginUndo(before, foldersBefore, null, old, $"{old} merged into {target}", coloursBefore);
                return;
            }

            SetMessage($"renamed {old} to {target}", "Dim");
        }
        catch (InvalidOperationException ex)
        {
            ShowRefused(ex, ex.Message); // the field keeps the bad name
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetMessage($"saved sessions could not be written · {ex.Message}", "Bad");
        }
    }

    private void CancelRename()
    {
        if (_renamingFolder.Length == 0)
        {
            return;
        }

        _renamingFolder = string.Empty;
        if (_renameName is not null)
        {
            _renameName.Visibility = Visibility.Visible;
        }

        if (_renameField is not null)
        {
            _renameField.Visibility = Visibility.Collapsed;
        }

        _renameField = null;
        _renameName = null;
    }

    private void FolderDelete_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { Kind: SessionTreeRowKind.Folder } row)
        {
            RemoveFolder(row.Folder);
        }
    }

    /// <summary>Moves its sessions to the top level in one write, without asking.</summary>
    private void RemoveFolder(string folder)
    {
        IReadOnlyList<SavedSession> before = [.. _sessions];
        IReadOnlyList<string> foldersBefore = _store.Folders;
        IReadOnlyDictionary<string, string> coloursBefore =
            new Dictionary<string, string>(_store.FolderColours, StringComparer.OrdinalIgnoreCase);
        int moved = _sessions.Count(session => string.Equals(session.Folder, folder, StringComparison.OrdinalIgnoreCase));
        EndUndo();
        try
        {
            _ = _store.DeleteFolder(_sessions, folder);
        }
        catch (InvalidOperationException ex)
        {
            ShowRefused(ex, ex.Message);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetMessage($"saved sessions could not be written · {ex.Message}", "Bad");
            return;
        }

        Reload();
        string sessions = moved switch { 0 => "no sessions", 1 => "1 session", _ => $"{moved} sessions" };
        BeginUndo(before, foldersBefore, null, folder, $"{folder} removed · {sessions} moved to the top level", coloursBefore);
    }

    private void SelectFolder(string folder)
    {
        SessionTreeRow? row = _rows.FirstOrDefault(item => item.Kind == SessionTreeRowKind.Folder &&
            string.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase));
        if (row is not null)
        {
            DrawerTree.SelectedItem = row;
            _picked = true;
            DrawerTree.ScrollIntoView(row);
        }
    }

    /// <summary>The drag opened a collapsed folder under the pointer.</summary>
    private void ExpandFolder(string folder)
    {
        _ = _collapsed.Remove(folder);
        ShowRows(selectFirst: false, folded: folder);
    }

    /// <summary>Alt+Up/Down moves one place within the group; not while filtering.</summary>
    private void MoveRowByKey(SessionTreeRow row, int delta)
    {
        if (DrawerFilter.Text.Trim().Length > 0)
        {
            SetMessage("clear the filter to move sessions", "Warn");
            return;
        }

        if (row.Kind == SessionTreeRowKind.Session && row.Session is { } session)
        {
            IReadOnlyList<SavedSession> moved = SavedSessionStore.Move(_sessions, session.Name, delta);
            if (ReferenceEquals(moved, _sessions) || !Write(moved))
            {
                return;
            }

            Reload();
            SelectSession(session.Name);
            return;
        }

        if (row.Kind == SessionTreeRowKind.Folder)
        {
            int at = _store.Folders.ToList().FindIndex(folder => string.Equals(folder, row.Folder, StringComparison.OrdinalIgnoreCase));
            MoveFolderTo(row.Folder, at + delta);
        }
    }

    /// <summary>Moves a folder to a place in the folder list, one write; the row follows it.</summary>
    private void MoveFolderTo(string folder, int index)
    {
        IReadOnlyList<string> folders = SavedSessionStore.MoveFolder(_store.Folders, folder, index);
        if (folders.SequenceEqual(_store.Folders, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        EndUndo();
        try
        {
            _ = _store.SaveFolders(folders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowRefused(ex, $"saved sessions could not be written · {ex.Message}");
            return;
        }

        Reload();
        SelectFolder(folder);
    }

    private void RefuseFilteredFolders() => SetMessage("clear the filter to move folders", "Warn");

    private void RowSortAZ_Click(object sender, RoutedEventArgs e) => SortSessionFolder(RowOf(sender), descending: false);

    private void RowSortZA_Click(object sender, RoutedEventArgs e) => SortSessionFolder(RowOf(sender), descending: true);

    private void FolderSortAZ_Click(object sender, RoutedEventArgs e) => SortFolderRow(RowOf(sender), descending: false);

    private void FolderSortZA_Click(object sender, RoutedEventArgs e) => SortFolderRow(RowOf(sender), descending: true);

    private void FolderSortFolders_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<string> sorted = SavedSessionStore.SortFolders([.. _store.Folders]);
        if (sorted.SequenceEqual(_store.Folders, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        EndUndo();
        IReadOnlyList<SavedSession> before = _sessions;
        IReadOnlyList<string> foldersBefore = _store.Folders;
        try
        {
            _ = _store.SaveFolders(sorted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowRefused(ex, $"saved sessions could not be written · {ex.Message}");
            return;
        }

        Reload();
        BeginUndo(before, foldersBefore, null, null, "folders sorted A–Z");
    }

    private void SortSessionFolder(SessionTreeRow? row, bool descending)
    {
        if (row is not { Session: { } session })
        {
            return;
        }

        SortFolder(session.Folder, descending);
        SelectSession(session.Name);
    }

    private void SortFolderRow(SessionTreeRow? row, bool descending)
    {
        if (row is not { Kind: SessionTreeRowKind.Folder } folderRow)
        {
            return;
        }

        SortFolder(folderRow.Folder, descending);
        SelectFolder(folderRow.Folder);
    }

    private void SortFolder(string folder, bool descending)
    {
        IReadOnlyList<SavedSession> before = _sessions;
        IReadOnlyList<string> foldersBefore = _store.Folders;
        IReadOnlyList<SavedSession> sorted = SavedSessionStore.SortFolder(before, folder, descending);
        if (sorted.SequenceEqual(before) || !Write(sorted))
        {
            return;
        }

        Reload();
        string what = folder.Length == 0 ? "sorted" : $"{folder} sorted";
        BeginUndo(before, foldersBefore, null, null, $"{what} {(descending ? "Z–A" : "A–Z")}");
    }

    /// <summary>
    /// A dragged session or folder was let go: into the bottom of a folder, between two rows, or (a folder) between
    /// folders, where the place is counted without the moving one. One write, and the row follows it.
    /// </summary>
    private void DropRow(SessionTreeRow row, DropSpot spot)
    {
        if (row.Kind == SessionTreeRowKind.Folder)
        {
            if (spot.Kind == DropKind.Between)
            {
                MoveFolderTo(row.Folder, spot.Index);
            }

            return;
        }

        if (row.Session is not { } session)
        {
            return;
        }

        if (spot.Kind == DropKind.Into)
        {
            MoveSession(session, spot.Folder);
            return;
        }

        if (spot.Kind != DropKind.Between)
        {
            return;
        }

        IReadOnlyList<SavedSession> updated = SavedSessionStore.MoveTo(_sessions, session.Name, spot.Folder, spot.Index);
        if (ReferenceEquals(updated, _sessions) || !Write(updated))
        {
            return;
        }

        Reload();
        SelectSession(session.Name);
        if (!string.Equals(session.Folder, spot.Folder, StringComparison.OrdinalIgnoreCase))
        {
            SetMessage(spot.Folder.Length == 0 ? $"{session.Name} moved to no folder" : $"{session.Name} moved to {spot.Folder}", "Dim");
        }
    }

    /// <summary>The keyboard's way to drag: one write, and the row follows.</summary>
    private void MoveSession(SavedSession session, string folder)
    {
        EndUndo();
        IReadOnlyList<SavedSession> updated;
        try
        {
            updated = _store.MoveToFolder(_sessions, session.Name, folder);
        }
        catch (InvalidOperationException ex)
        {
            ShowRefused(ex, ex.Message);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetMessage($"saved sessions could not be written · {ex.Message}", "Bad");
            return;
        }

        if (ReferenceEquals(updated, _sessions))
        {
            return; // already there: nothing was written
        }

        Reload();
        SelectSession(session.Name);
        SetMessage(folder.Length == 0 ? $"{session.Name} moved to no folder" : $"{session.Name} moved to {folder}", "Dim");
    }

    /// <summary>Move To's submenu: no folder, then every folder; the session's own is disabled.</summary>
    private void RowMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: SessionTreeRow { Session: { } session } } } menu)
        {
            return;
        }

        ShowMenuKeys(menu);
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item => (item.Header as string) == "_Favourite") is { } favorite)
        {
            favorite.IsChecked = session.Favorite;
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item => (item.Header as string) == "_Colour") is { } colour)
        {
            // Ticks the session's own colour, not the folder colour it may show.
            foreach (MenuItem choice in colour.Items.OfType<MenuItem>())
            {
                choice.IsCheckable = true;
                choice.IsChecked = string.Equals(choice.Tag as string, session.Colour.Length == 0 ? "none" : session.Colour, StringComparison.Ordinal);
            }
        }

        MenuItem? moveTo = menu.Items.OfType<MenuItem>().FirstOrDefault(item => (item.Header as string) == "_Move To");
        if (moveTo is null)
        {
            return;
        }

        moveTo.Items.Clear();
        AddMoveItem(moveTo, "_no folder", session, string.Empty);
        foreach (string folder in _store.Folders)
        {
            AddMoveItem(moveTo, folder.Replace("_", "__", StringComparison.Ordinal), session, folder); // one alone marks an access key
        }
    }

    private void FolderMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            ShowMenuKeys(menu);
            if (RowOf(menu) is { Kind: SessionTreeRowKind.Folder } row &&
                menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Header as string == "_Colour") is { } colour)
            {
                string current = _store.FolderColours.TryGetValue(row.Folder, out string? found) ? found : string.Empty;
                foreach (MenuItem choice in colour.Items.OfType<MenuItem>())
                {
                    choice.IsCheckable = true;
                    choice.IsChecked = string.Equals(choice.Tag as string, current.Length == 0 ? "none" : current, StringComparison.Ordinal);
                }
            }
        }
    }

    /// <summary>Edit, Rename and Delete name their keys, as the Keyboard page has them.</summary>
    private static void ShowMenuKeys(ContextMenu menu)
    {
        KeyMap keys = AppSettings.Current.KeyMap;
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
        {
            item.InputGestureText = (item.Header as string) switch
            {
                "_Edit…" or "_Rename…" => keys.Text(KeyCommand.DrawerEdit),
                "_Delete" => keys.Text(KeyCommand.DrawerDelete),
                _ => item.InputGestureText,
            };
        }
    }

    private void AddMoveItem(MenuItem moveTo, string header, SavedSession session, string folder)
    {
        var item = new MenuItem
        {
            Header = header,
            IsEnabled = !string.Equals(session.Folder, folder, StringComparison.OrdinalIgnoreCase),
        };
        item.Click += (_, _) => MoveSession(session, folder);
        _ = moveTo.Items.Add(item);
    }

    private static T? FindVisual<T>(DependencyObject root, Func<T, bool> match)
        where T : DependencyObject
    {
        if (root is T found && match(found))
        {
            return found;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int child = 0; child < count; child++)
        {
            if (FindVisual(VisualTreeHelper.GetChild(root, child), match) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>
    /// Chevron toggled by click or by UI Automation (which raises no Click). Rebuilds set IsChecked too, so only a
    /// state differing from the drawer's own acts, and a rebuild never loops.
    /// </summary>
    private void FolderToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string folder } toggle)
        {
            if (DrawerFilter.Text.Trim().Length > 0)
            {
                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true); // open, whatever was clicked
                return;
            }

            bool collapsed = toggle.IsChecked != true;
            if (collapsed != _collapsed.Contains(folder))
            {
                SetCollapsed(folder, collapsed);
            }
        }
    }

    private void SetCollapsed(string folder, bool collapsed)
    {
        if (DrawerFilter.Text.Trim().Length > 0)
        {
            return; // every folder is open under a filter, and as it was before once the filter is cleared
        }

        if (collapsed)
        {
            _ = _collapsed.Add(folder);
        }
        else
        {
            _ = _collapsed.Remove(folder);
        }

        ShowRows(selectFirst: false, folded: folder);
    }

    // -------------------------------------------------------------- actions

    private void DrawerFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        DrawerFilterHint.Visibility = DrawerFilter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_loading)
        {
            return;
        }

        EndUndo();
        CancelQuestion(focusTree: false); // typing goes on in the filter
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void FlushFilter()
    {
        if (!_filterTimer.IsEnabled)
        {
            return;
        }

        _filterTimer.Stop();
        ShowRows(selectFirst: true);
    }

    private void DrawerNewSession_Click(object sender, RoutedEventArgs e) => NewSessionRequested?.Invoke(_picked ? SelectedFolder : string.Empty);

    /// <summary>Opens the right-click menu under the button.</summary>
    private void DrawerMore_Click(object sender, RoutedEventArgs e)
    {
        DrawerMoreMenu.PlacementTarget = DrawerMore;
        DrawerMoreMenu.Placement = PlacementMode.Bottom;
        DrawerMoreMenu.IsOpen = true;
    }

    private void DrawerImport_Click(object sender, RoutedEventArgs e) => ImportRequested?.Invoke();

    private void DrawerExport_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke();

    private void DrawerSettings_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private static SessionTreeRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as SessionTreeRow;

    private void RowOpen_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { Session: { } session })
        {
            OpenRequested?.Invoke(session);
        }
    }

    private void RowOpenInNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { Session: { } session })
        {
            OpenInNewTabRequested?.Invoke(session);
        }
    }

    private void RowEdit_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { Session: { } session })
        {
            EditRequested?.Invoke(session);
        }
    }

    private void RowDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { Session: { } session })
        {
            Duplicate(session);
        }
    }

    private void RowFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { Session: { } session })
        {
            return;
        }

        bool favorite = !session.Favorite;
        if (favorite)
        {
            // Windows reports removals only at the next write; collect them before this newer action.
            if (JumpListBuilder.Refresh())
            {
                RecentSessions.Load().Restored(session.Name);
            }
        }

        if (!Write([.. _sessions.Select(item => ReferenceEquals(item, session) || string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase)
                ? item with { Favorite = favorite }
                : item)]))
        {
            return;
        }

        Reload();
        SelectSession(session.Name);
    }

    /// <summary><c>none</c> leaves the colour to the folder.</summary>
    private void RowColour_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string chosen } || RowOf(sender) is not { Session: { } session })
        {
            return;
        }

        string colour = chosen == "none" ? string.Empty : chosen;
        if (session.Colour == colour)
        {
            return;
        }

        if (!Write([.. _sessions.Select(item => ReferenceEquals(item, session) || string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase)
                ? item with { Colour = colour }
                : item)]))
        {
            return;
        }

        Reload();
        SelectSession(session.Name);
    }

    private void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { Session: { } session })
        {
            AskDelete(session);
        }
    }

    private void Duplicate(SavedSession session)
    {
        if (_sessions.Count >= SavedSessionStore.MaxSessions)
        {
            SetMessage("2,000 saved sessions is the limit", "Bad");
            return;
        }

        string name = SavedSession.UniqueName(
            session.Name,
            candidate => _sessions.Any(item => string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase)));
        SavedSession copy = session with { Name = name, Startup = false, StartupOrder = 0, Favorite = false };
        if (!Write([.. _sessions, copy]))
        {
            return;
        }

        Reload();
        SelectSession(name);
        SetMessage($"duplicated as {name}", "Dim");
    }

    private void AskDelete(SavedSession session)
    {
        string[] users =
        [
            .. _sessions
                .Where(item => !string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(item.Jump, session.Name, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Name),
        ];
        string question = users.Length switch
        {
            0 => $"delete {session.Name}?",
            1 => $"delete {session.Name}? {users[0]} uses it as jump host",
            _ => $"delete {session.Name}? {users.Length} sessions use it as jump host",
        };
        Ask(question, "Delete", () => Delete(session));
    }

    private void Delete(SavedSession session)
    {
        IReadOnlyList<SavedSession> before = [.. _sessions];
        IReadOnlyList<string> foldersBefore = _store.Folders;
        List<SavedSession> remaining =
            [.. _sessions.Where(item => !string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase))];
        int at = _rows.FindIndex(row => string.Equals(row.Session?.Name, session.Name, StringComparison.OrdinalIgnoreCase));
        SavedSession? beside = at < 0
            ? null
            : (_rows.Skip(at + 1).FirstOrDefault(row => row.Session is not null) ?? _rows.Take(at).LastOrDefault(row => row.Session is not null))?.Session;
        if (!Write(remaining))
        {
            return;
        }

        Reload();
        if (beside is not null)
        {
            SelectSession(beside.Name); // not the first row, which a second Delete would ask about
            _picked = false;
        }

        FocusTree();
        BeginUndo(before, foldersBefore, session, session.Name, $"deleted {session.Name}");
    }

    /// <summary>The tree or its selected row takes the keyboard back after a question.</summary>
    private void FocusTree()
    {
        if (DrawerTree.SelectedItem is SessionTreeRow row &&
            DrawerTree.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item)
        {
            _ = item.Focus();
            return;
        }

        _ = DrawerTree.Focus();
    }

    /// <summary>Writes the whole list; on false the message line says why.</summary>
    private bool Write(IReadOnlyList<SavedSession> sessions)
    {
        EndUndo();
        try
        {
            _store.Save(sessions);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowRefused(ex, $"saved sessions could not be written · {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Says why a write was refused. If the file changed, rows are reread first so a retry works; if it cannot be read
    /// now, that message stays.
    /// </summary>
    private void ShowRefused(Exception ex, string message)
    {
        if (ex.Message == SavedSessionStore.ChangedOutside)
        {
            Reload();
            if (_error is not null)
            {
                return;
            }
        }

        SetMessage(message, "Bad");
    }

    private void SelectSession(string name)
    {
        SessionTreeRow? row = _rows.FirstOrDefault(item =>
            item.Kind == SessionTreeRowKind.Session &&
            string.Equals(item.Session?.Name, name, StringComparison.OrdinalIgnoreCase));
        if (row is not null)
        {
            DrawerTree.SelectedItem = row;
            _picked = true;
            DrawerTree.ScrollIntoView(row);
        }
    }

    // ------------------------------------------------- message and questions

    /// <summary>Offers Undo beside <paramref name="message"/>; <paramref name="select"/> is what comes back, null for a reorder.</summary>
    private void BeginUndo(IReadOnlyList<SavedSession> sessions, IReadOnlyList<string> folders, SavedSession? password, string? select, string message, IReadOnlyDictionary<string, string>? colours = null)
    {
        EndUndo();
        _undoSessions = sessions;
        _undoFolders = folders;
        // A deleted folder's colour is gone from the store, so the remover takes the colours before writing and Undo
        // restores them.
        _undoColours = colours is null
            ? new Dictionary<string, string>(_store.FolderColours, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(colours, StringComparer.OrdinalIgnoreCase);
        _undoPassword = password;
        _undoName = select;
        _undoOffered = true;
        if (password is not null)
        {
            _ = Remember(placement => placement with { ForgetAtStart = SavedSessionStore.ToJson(password) });
        }

        DrawerUndo.Visibility = Visibility.Visible;
        DrawerUseBackup.Visibility = Visibility.Collapsed;
        _keepingUndoMessage = true;
        SetMessage(message, "Dim");
        _keepingUndoMessage = false;
    }

    private void EndUndo(bool forget = true)
    {
        if (!_undoOffered)
        {
            return;
        }

        SavedSession? password = _undoPassword;
        IReadOnlyList<SavedSession> before = _undoSessions ?? _sessions;
        _undoOffered = false;
        DrawerUndo.Visibility = Visibility.Collapsed;
        _undoSessions = null;
        _undoFolders = null;
        _undoColours = null;
        _undoPassword = null;
        _undoName = null;
        if (forget)
        {
            ForgetPassword(password, before);
        }
    }

    private void ForgetPassword(SavedSession? session, IReadOnlyList<SavedSession> before)
    {
        if (session is null)
        {
            return;
        }

        // The lists as they are at the call: the piece may run later, after the drawer has changed them.
        IReadOnlyList<SavedSession> was = [.. before];
        IReadOnlyList<SavedSession> now = [.. _sessions];
        Window? window = Window.GetWindow(this);
        WindowPlacement? placement = window is null ? null : WindowPlacement.FromWindow(window);
        string forget = SavedSessionStore.ToJson(session);
        if (!SavedPasswords.NeedsTurn(was, now))
        {
            if (ForgetPassword(was, now, session, window, placement, forget) is { } notice)
            {
                NoticeRequested?.Invoke(notice);
            }

            return;
        }

        Faults.Quiet(ForgetPasswordLater(was, now, session, window, placement, forget), "the deleted session's passwords");
    }

    private async Task ForgetPasswordLater(
        IReadOnlyList<SavedSession> before,
        IReadOnlyList<SavedSession> after,
        SavedSession session,
        Window? window,
        WindowPlacement? placement,
        string forget)
    {
        if (await SavedPasswords.InTurn(() => ForgetPassword(before, after, session, window, placement, forget)) is { } notice)
        {
            NoticeRequested?.Invoke(notice);
        }
    }

    /// <summary>The move, the deleted passwords and the window's note as one piece, in that order.</summary>
    private static string? ForgetPassword(
        IReadOnlyList<SavedSession> before,
        IReadOnlyList<SavedSession> after,
        SavedSession session,
        Window? window,
        WindowPlacement? placement,
        string forget)
    {
        List<string> said = [];
        try
        {
            // A remote desktop keeps its password when its jump host is deleted, for when it gets one again.
            SavedPasswords.FollowJumpHosts(before, after);
        }
        catch (Win32Exception ex)
        {
            said.Add(ex.Message);
        }

        Dictionary<string, long> left = SavedPasswords.ForgetDeleted(session, before, after);
        bool noted = Remember(window, placement, current =>
        {
            WindowPlacement next = current.WithPasswordsLeft(left);
            return next.ForgetAtStart == forget ? next with { ForgetAtStart = null } : next;
        });
        if (left.Count > 0)
        {
            said.Add("the saved password could not be removed" + (noted ? " · the next start tries again" : string.Empty));
        }

        return said.Count > 0 ? $"deleted {session.Name} · {string.Join(" · ", said)}" : null;
    }

    /// <summary>Changes <c>window.json</c>; false when it could not be written.</summary>
    private bool Remember(Func<WindowPlacement, WindowPlacement> change)
    {
        if (Window.GetWindow(this) is not Window window)
        {
            return false;
        }

        try
        {
            WindowPlacement.Change(current => change(current ?? WindowPlacement.FromWindow(window)));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The same, with the window and the placement it falls back to read on the UI thread before a piece off it runs;
    /// false when there is no window or the file could not be written.
    /// </summary>
    private static bool Remember(Window? window, WindowPlacement? placement, Func<WindowPlacement, WindowPlacement> change)
    {
        if (window is null || placement is null)
        {
            return false;
        }

        try
        {
            WindowPlacement.Change(current => change(current ?? placement));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Runs <paramref name="restore"/>; if it fails the session stays deleted, so <paramref name="forget"/> drops its
    /// password.
    /// </summary>
    internal static (string Message, string Tone)? RestoreOrForget(Action restore, Action forget)
    {
        try
        {
            restore();
            return null;
        }
        catch (InvalidOperationException)
        {
            forget();
            return ("saved sessions changed · nothing to undo", "Warn");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            forget();
            return ($"saved sessions could not be written · {ex.Message}", "Bad");
        }
    }

    private void DrawerUndo_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<SavedSession>? sessions = _undoSessions;
        IReadOnlyList<string>? folders = _undoFolders;
        IReadOnlyDictionary<string, string>? colours = _undoColours;
        SavedSession? password = _undoPassword;
        string? name = _undoName;
        EndUndo(forget: false);
        if (sessions is null || folders is null)
        {
            return;
        }

        if (RestoreOrForget(() => _store.Restore(sessions, folders, colours), () => ForgetPassword(password, sessions)) is { } failed)
        {
            SetMessage(failed.Message, failed.Tone);
            return;
        }

        if (password is not null)
        {
            _ = Remember(placement => placement with { ForgetAtStart = null });
        }

        Reload(selectFirst: name is not null);
        if (name is not null)
        {
            if (password is null)
            {
                SelectFolder(name);
            }
            else
            {
                SelectSession(name);
            }
        }

        FocusTree();
        SetMessage(name is null ? "the order is back" : $"{name} is back", "Dim");
    }

    private void DrawerUseBackup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string done = _store.UseBackup();
            Reload();
            List<string> failed = SavedPasswords.FollowReturnedJumpHosts(_sessions).Failed;
            SetMessage(
                failed.Count == 0 ? done : $"{done} · the password for {string.Join(", ", failed)} could not be saved",
                failed.Count == 0 ? "Dim" : "Warn");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetMessage($"saved sessions could not be written · {ex.Message}", "Bad");
        }
    }

    // -------------------------------------------------------------- layouts

    /// <summary>
    /// Save Layout… was chosen: shows the name field at the top of the layouts section, with the suggested name
    /// selected (PLAN.md 4.5).
    /// </summary>
    public void StartSaveLayout(LastWindowsFile record)
    {
        ArgumentNullException.ThrowIfNull(record);
        CancelRename();
        CancelQuestion();
        ClearLayoutLine();
        _savingLayout = record;
        _renamingLayout = string.Empty;
        ShowLayouts();
        ShowLayoutNameField(_layouts.NextName());
    }

    /// <summary>
    /// The layouts list above the tree: the saved layouts in name order, or those the filter matches while it has text.
    /// It shows while there is a row, the name field or its message line, and is hidden otherwise (PLAN.md 4.5).
    /// </summary>
    private void ShowLayouts()
    {
        string filter = DrawerFilter.Text.Trim();
        List<LayoutRow> rows = [];
        foreach (SavedLayout layout in _savedLayouts)
        {
            if (filter.Length > 0 && !layout.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A local tab counts too; only a missing one does not.
            IEnumerable<LastTabsFile> windows = layout.Windows is { } file
                ? file.Windows.Select(item => item.Tabs)
                : [layout.Tabs];
            List<string> tips = [];
            int count = 0;
            foreach (LastTabsFile window in windows)
            {
                List<LastTab> tabs = [.. window.Tabs.Where(tab => tab.Session.Length > 0 || tab.Target.Length > 0 || tab.Protocol == "local")];
                if (tabs.Count == 0)
                {
                    continue;
                }

                count += tabs.Count;
                tips.Add(LayoutTip(tabs));
            }

            string text = tips.Count > 1 ? $"{count} in {tips.Count} windows" : count.ToString(CultureInfo.InvariantCulture);
            rows.Add(new LayoutRow(layout, text, string.Join("\n", tips)));
        }

        _layoutRows = rows;
        DrawerLayouts.ItemsSource = rows;
        bool field = DrawerLayoutNameRow.Visibility == Visibility.Visible;
        bool line = DrawerLayoutLine.Visibility == Visibility.Visible;
        DrawerLayoutsSection.Visibility = rows.Count > 0 || field || line ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Read once per opening and after each change, not per filter keystroke.</summary>
    private void LoadLayouts() => _savedLayouts = _layouts.Read();

    /// <summary>A message in the layouts' own line, under the name field (PLAN.md 4.5).</summary>
    private void SayLayout(string text, string tone)
    {
        _layoutConfirmed = null;
        DrawerLayoutAnswers.Visibility = Visibility.Collapsed;
        DrawerLayoutLine.Visibility = Visibility.Visible;
        ShowLayouts();
        Live.Say(DrawerLayoutMessage, text, tone);
    }

    /// <summary>Asks in the layouts' line, with Cancel focused as the default.</summary>
    private void AskLayout(string question, string yes, Action onYes)
    {
        SayLayout(question, "Warn");
        _layoutConfirmed = onYes;
        DrawerLayoutYes.Content = yes;
        DrawerLayoutAnswers.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DrawerLayoutCancel.Focus());
    }

    private void ClearLayoutLine()
    {
        _layoutConfirmed = null;
        DrawerLayoutAnswers.Visibility = Visibility.Collapsed;
        Live.Say(DrawerLayoutMessage, string.Empty, "Dim");
        DrawerLayoutLine.Visibility = Visibility.Collapsed;
        ShowLayouts();
    }

    private bool LayoutQuestionOpen => DrawerLayoutAnswers.Visibility == Visibility.Visible;

    private void DrawerLayoutYes_Click(object sender, RoutedEventArgs e)
    {
        Action? onYes = _layoutConfirmed;
        ClearLayoutLine();
        onYes?.Invoke();
    }

    private void DrawerLayoutCancel_Click(object sender, RoutedEventArgs e) => CancelLayoutQuestion();

    private void DrawerLayoutLine_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && LayoutQuestionOpen)
        {
            e.Handled = true;
            CancelLayoutQuestion();
        }
    }

    /// <summary>A name field that asked keeps its name and the keyboard.</summary>
    private void CancelLayoutQuestion()
    {
        ClearLayoutLine();
        if (DrawerLayoutNameRow.Visibility == Visibility.Visible)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DrawerLayoutNameField.Focus());
        }
        else
        {
            FocusTree();
        }
    }

    /// <summary>The row's tooltip: its tabs in reading order, a Duplicate marked as such.</summary>
    private static string LayoutTip(IReadOnlyList<LastTab> tabs) => string.Join(", ", tabs.Select(tab =>
    {
        string name = tab.Session.Length > 0 ? tab.Session : tab.Target.Length > 0 ? tab.Target : "local";
        return tab.Duplicate ? $"{name} (duplicate)" : name;
    }));

    private void DrawerLayoutSave_Click(object sender, RoutedEventArgs e) => CommitLayoutName();

    private void DrawerLayoutNameCancel_Click(object sender, RoutedEventArgs e)
    {
        HideLayoutNameField();
        FocusTree();
    }

    private void ShowLayoutNameField(string name)
    {
        DrawerLayoutSave.Content = _renamingLayout.Length > 0 ? "Rename" : "Save";
        DrawerLayoutNameField.Text = name;
        DrawerLayoutNameRow.Visibility = Visibility.Visible;
        ShowLayouts();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            DrawerLayoutNameField.Focus();
            DrawerLayoutNameField.SelectAll();
        });
    }

    private void HideLayoutNameField()
    {
        DrawerLayoutNameField.Text = string.Empty;
        DrawerLayoutNameRow.Visibility = Visibility.Collapsed;
        _savingLayout = null;
        _renamingLayout = string.Empty;
        ShowLayouts();
    }

    private void DrawerLayoutNameField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitLayoutName();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideLayoutNameField();
        }
    }

    private void DrawerLayoutNameField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // The field stays while a question has the keyboard, so Cancel keeps it (PLAN.md 4.5), and while focus or
        // pointer is on a layout row, Save or Cancel: the press may report no new focus while the window activates.
        bool intoList = e.NewFocus is DependencyObject next &&
            (ReferenceEquals(next, DrawerLayouts) || DrawerLayouts.IsAncestorOf(next) || DrawerLayoutNameRow.IsAncestorOf(next));
        bool pointerThere = DrawerLayouts.IsMouseOver || DrawerLayoutNameRow.IsMouseOver;
        if (DrawerLayoutNameRow.Visibility == Visibility.Visible && !LayoutQuestionOpen && !intoList && !pointerThere)
        {
            HideLayoutNameField();
        }
    }

    /// <summary>Enter saves or renames, asking before it replaces.</summary>
    private void CommitLayoutName()
    {
        string name = DrawerLayoutNameField.Text.Trim();
        if (SavedLayouts.NameError(name) is { } error)
        {
            SayLayout(error, "Bad");
            return; // the field keeps the bad name
        }

        if (_renamingLayout.Length > 0)
        {
            RenameLayout(_renamingLayout, name);
            return;
        }

        if (_savingLayout is not { } record)
        {
            HideLayoutNameField();
            return;
        }

        WriteLayout(name, record, replace: false);
    }

    private void WriteLayout(string name, LastWindowsFile record, bool replace)
    {
        try
        {
            if (!_layouts.Save(SavedLayout.OfWindows(name, record), replace))
            {
                AskLayout($"replace the layout {name}?", "Replace", () => WriteLayout(name, record, replace: true));
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            SayLayout(LayoutError(ex), "Bad");
            return; // the field keeps the name
        }

        LoadLayouts();
        HideLayoutNameField();
        SayLayout($"saved {name}", "Dim");
    }

    private void RenameLayout(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.Ordinal))
        {
            HideLayoutNameField();
            return;
        }

        try
        {
            _layouts.Rename(from, to);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SayLayout(LayoutError(ex), "Bad");
            return; // the field keeps the name
        }

        LoadLayouts();
        HideLayoutNameField();
        SayLayout($"renamed {from} to {to}", "Dim");
    }

    private void StartRenameLayout(SavedLayout layout)
    {
        CancelQuestion();
        ClearLayoutLine();
        CancelRename();
        _savingLayout = null;
        _renamingLayout = layout.Name;
        ShowLayouts();
        ShowLayoutNameField(layout.Name);
    }

    private void AskDeleteLayout(SavedLayout layout) =>
        AskLayout($"delete the layout {layout.Name}?", "Delete", () => DeleteLayout(layout.Name));

    private void DeleteLayout(string name)
    {
        try
        {
            _layouts.Delete(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SayLayout(LayoutError(ex), "Bad");
            return;
        }

        LoadLayouts();
        if (_savedLayouts.Count == 0)
        {
            // The last one: the section goes, and the drawer's own line says it.
            ClearLayoutLine();
            SetMessage($"deleted {name}", "Dim");
            return;
        }

        SayLayout($"deleted {name}", "Dim");
    }

    /// <summary>A refused name says its rule; a file that cannot be written says so.</summary>
    private static string LayoutError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException ? $"could not save layouts.json: {ex.Message}" : ex.Message;

    private static LayoutRow? LayoutOf(object sender) => (sender as FrameworkElement)?.DataContext as LayoutRow;

    private void LayoutOpen_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutOf(sender) is { } row)
        {
            LayoutOpenRequested?.Invoke(row.Layout);
        }
    }

    private void LayoutRename_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutOf(sender) is { } row)
        {
            StartRenameLayout(row.Layout);
        }
    }

    private void LayoutDelete_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutOf(sender) is { } row)
        {
            AskDeleteLayout(row.Layout);
        }
    }

    private void DrawerLayouts_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DrawerLayouts.SelectedItem is LayoutRow row)
        {
            e.Handled = true;
            if (!PickLayout(row))
            {
                LayoutOpenRequested?.Invoke(row.Layout);
            }
        }
    }

    private void DrawerLayouts_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // The first press of a double click already opened it.
        if (e.ClickCount > 1)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(DrawerLayouts, e.OriginalSource as DependencyObject) is ListBoxItem { DataContext: LayoutRow row } &&
            !PickLayout(row))
        {
            LayoutOpenRequested?.Invoke(row.Layout);
        }
    }

    /// <summary>
    /// A click or Enter on a row while the name field is open: a save takes its name and asks to replace; a rename
    /// keeps the field. True means the layout must not open (PLAN.md 4.5).
    /// </summary>
    private bool PickLayout(LayoutRow row)
    {
        if (DrawerLayoutNameRow.Visibility != Visibility.Visible)
        {
            return false;
        }

        if (_savingLayout is not null && _renamingLayout.Length == 0)
        {
            DrawerLayoutNameField.Text = row.Name;
            CommitLayoutName();
            return true;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DrawerLayoutNameField.Focus());
        return true;
    }

    /// <summary>One layout row: its name, its tab count, and the record Open hands over.</summary>
    private sealed class LayoutRow(SavedLayout layout, string count, string tip)
    {
        public SavedLayout Layout { get; } = layout;

        public string Name { get; } = layout.Name;

        public string RowName { get; } = layout.Name + " layout";

        public string Count { get; } = count;

        public string Tip { get; } = tip;
    }

    private void SetMessage(string text, string tone)
    {
        if (DrawerQuestion.Visibility == Visibility.Visible)
        {
            return; // a question keeps the line until it is answered or cancelled
        }

        if (!_keepingUndoMessage)
        {
            EndUndo();
        }

        Live.Say(DrawerMessage, text, tone, waitedFor: _keepingUndoMessage); // Undo is there for a while only
    }

    private void Ask(string question, string yes, Action onYes)
    {
        _confirmed = onYes;
        DrawerQuestionYes.Content = yes;
        DrawerQuestion.Visibility = Visibility.Visible;
        DrawerUndo.Visibility = Visibility.Collapsed; // back after a Cancel; meanwhile the question has the whole width
        Live.Say(DrawerMessage, question, "Warn");
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DrawerQuestionCancel.Focus());
    }

    private void DrawerQuestionYes_Click(object sender, RoutedEventArgs e)
    {
        Action? onYes = _confirmed;
        CancelQuestion();
        onYes?.Invoke();
    }

    private void DrawerQuestionCancel_Click(object sender, RoutedEventArgs e) => CancelQuestion();

    private void CancelQuestion(bool focusTree = true)
    {
        if (DrawerQuestion.Visibility != Visibility.Visible)
        {
            return;
        }

        _confirmed = null;
        DrawerQuestion.Visibility = Visibility.Collapsed;
        DrawerUndo.Visibility = _undoOffered ? Visibility.Visible : Visibility.Collapsed;
        Live.Say(DrawerMessage, string.Empty, "Dim");
        if (focusTree)
        {
            FocusTree();
        }
    }
}
