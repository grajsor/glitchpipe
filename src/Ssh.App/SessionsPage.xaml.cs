using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>The Sessions page (PLAN.md 4.2). It replaces the tab content area
/// while it is open; terminals stay alive behind it.</summary>
public partial class SessionsPage : UserControl
{
    private readonly ObservableCollection<SavedSession> _sessions = [];
    private readonly ObservableCollection<string> _keyOptions = [];
    private readonly ObservableCollection<string> _folderOptions = [];
    private readonly ObservableCollection<ImportRow> _importRows = [];
    private readonly SavedSessionStore _store = new();
    private readonly ListCollectionView _view;
    private SavedSession? _saved;
    private SavedSession? _snapshot;
    private bool _loading;
    private bool _changingSelection;
    private bool _readOnly;
    private bool _filtering;
    private bool _applyingFolders;
    private readonly HashSet<string> _collapsedFolders = new(StringComparer.OrdinalIgnoreCase);
    private string _renamingFolder = string.Empty;
    private Action? _afterLeave;
    private ImportSource _importSource = ImportSource.SshConfig;
    private string? _importPath;
    private bool _choosingSource;
    private SessionSecrets? _importSecrets;
    private readonly ObservableCollection<ExportRow> _exportRows = [];

    public SessionsPage()
    {
        InitializeComponent();
        EditorWindowsUserItem.Content = $"Windows user ({Environment.UserName})";
        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_sessions);
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SavedSession.Folder)));
        HostTable.ItemsSource = _view;
        ImportList.ItemsSource = _importRows;
        ExportList.ItemsSource = _exportRows;
        EditorKeyField.ItemsSource = _keyOptions;
        EditorFolderField.ItemsSource = _folderOptions;
        EditorFolderField.Loaded += (_, _) => NameEditablePart(EditorFolderField);
        EditorKeyField.Loaded += (_, _) => NameEditablePart(EditorKeyField);
        _choosingSource = true;
        foreach (ImportSource source in SessionImport.Sources)
        {
            ImportSourceCombo.Items.Add(SessionImport.SourceName(source));
        }

        ImportSourceCombo.SelectedIndex = SessionImport.Sources.ToList().IndexOf(_importSource);
        _choosingSource = false;
        LoadKeyOptions();
        UpdateKeyNote();
    }

    private static void NameEditablePart(ComboBox combo)
    {
        if (combo.Template.FindName("PART_EditableTextBox", combo) is TextBox textBox)
        {
            AutomationProperties.SetName(textBox, AutomationProperties.GetName(combo));
        }
    }

    public event Action? CloseRequested;

    public event Action<SavedSession>? OpenRequested;

    public void Open()
    {
        FilterField.Text = string.Empty;
        CloseImport();
        CloseExport();
        Load();
        Focus();
    }

    public void SelectSession(string name)
    {
        SavedSession? session = _sessions.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (session is null)
        {
            return;
        }

        FilterField.Text = string.Empty;
        _collapsedFolders.Remove(session.Folder);
        _changingSelection = true;
        HostTable.SelectedItem = session;
        _changingSelection = false;
        HostTable.ScrollIntoView(session);
        LoadEditor(session);
        ApplyFolderExpansion(expandAll: false);
    }

    /// <summary>
    /// True when there is nothing unsaved. Otherwise the unsaved-changes bar
    /// shows in the page and false is returned; its Save or Discard Changes
    /// then runs <paramref name="then"/>, and Keep Editing drops it.
    /// </summary>
    public bool TryLeave(Action then)
    {
        if (!IsDirty())
        {
            return true;
        }

        _afterLeave = then;
        LeaveText.Text = $"unsaved changes to {CurrentName()}";
        LeaveBar.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => LeaveKeepButton.Focus());
        return false;
    }

    private void LeaveSave_Click(object sender, RoutedEventArgs e)
    {
        HideLeaveBar();
        SaveButton_Click(sender, e);
        if (!IsDirty())
        {
            ContinueLeave();
        }
    }

    private void LeaveDiscard_Click(object sender, RoutedEventArgs e)
    {
        HideLeaveBar();
        RevertButton_Click(sender, e);
        ContinueLeave();
    }

    private void LeaveKeep_Click(object sender, RoutedEventArgs e)
    {
        HideLeaveBar();
        _afterLeave = null;
        EditorNameField.Focus();
    }

    private void HideLeaveBar() => LeaveBar.Visibility = Visibility.Collapsed;

    private void ContinueLeave()
    {
        Action? next = _afterLeave;
        _afterLeave = null;
        next?.Invoke();
    }

    public void Load()
    {
        _loading = true;
        SavedSessionLoadResult result = _store.Load();
        _sessions.Clear();
        foreach (SavedSession session in Sorted(result.Sessions))
        {
            _sessions.Add(session);
        }

        _readOnly = result.Error is not null;
        LoadKeyOptions();
        UpdateKeyNote();
        UpdateFolderOptions();
        FolderRenamePanel.Visibility = Visibility.Collapsed;
        ErrorText.Text = result.Error is null ? string.Empty : $"saved sessions could not be read · {result.Error}";
        ErrorText.Visibility = _readOnly ? Visibility.Visible : Visibility.Collapsed;
        HostTable.Visibility = !_readOnly && _sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = !_readOnly && _sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NewSessionButton.IsEnabled = !_readOnly;
        EditorCard.IsEnabled = !_readOnly;
        CountLine.Text = _sessions.Count == 1 ? "1 session" : $"{_sessions.Count} sessions";
        UpdateColumns();
        UpdateFolderOptions();
        UpdateLimitState();

        if (_sessions.Count > 0)
        {
            HostTable.SelectedIndex = 0;
            LoadEditor(SortedFirst());
        }
        else
        {
            StartNew();
        }

        _loading = false;
        _view.Refresh();
        ApplyFilter();
    }

    private SavedSession SortedFirst() => Sorted(_sessions).First();

    private static IEnumerable<SavedSession> Sorted(IEnumerable<SavedSession> sessions) => sessions
        .OrderBy(session => session.Folder.Length == 0 ? 0 : 1)
        .ThenBy(session => session.Folder, StringComparer.OrdinalIgnoreCase)
        .ThenBy(session => session.Name, StringComparer.OrdinalIgnoreCase);

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateColumns();
    }

    private void EditorField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _snapshot is null)
        {
            return;
        }

        e.Handled = true;
        if (ReferenceEquals(sender, EditorNameField))
        {
            EditorNameField.Text = _snapshot.Name;
        }
        else if (ReferenceEquals(sender, EditorFolderField))
        {
            SetEditorFolder(_snapshot.Folder);
        }
        else if (ReferenceEquals(sender, EditorHostField))
        {
            EditorHostField.Text = _snapshot.Host;
        }
        else if (ReferenceEquals(sender, EditorPortField))
        {
            EditorPortField.Text = _snapshot.Port.ToString(CultureInfo.InvariantCulture);
        }
        else if (ReferenceEquals(sender, EditorUserField))
        {
            EditorUserField.Text = _snapshot.User;
        }
        else if (ReferenceEquals(sender, EditorKeyField))
        {
            SessionView.ChooseKey(EditorKeyField, _keyOptions, _snapshot.KeyPath);
        }
    }

    private void FilterField_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void FilterField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            FilterField.Text = string.Empty;
        }
    }

    private void ApplyFilter()
    {
        if (_view is null)
        {
            return;
        }

        string filter = FilterField.Text.Trim();
        _filtering = true;
        _view.Filter = filter.Length == 0
            ? null
            : item => item is SavedSession session && SavedSession.MatchesFilter(session, filter);
        _view.Refresh();
        int visible = _view.Cast<object>().Count();
        if (HostTable.SelectedItem is SavedSession selected && !visible.Equals(0) &&
            !_view.Contains(selected))
        {
            HostTable.SelectedItem = null;
        }

        _filtering = false;
        CountLine.Text = filter.Length == 0
            ? (_sessions.Count == 1 ? "1 session" : $"{_sessions.Count} sessions")
            : $"{visible} of {_sessions.Count} sessions";
        HostTable.Visibility = !_readOnly && visible > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_readOnly && visible == 0)
        {
            EmptyText.Text = filter.Length > 0
                ? $"no session matches “{filter}”"
                : "no saved sessions yet · New Session or Import…";
            EmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyText.Visibility = Visibility.Collapsed;
        }

        ApplyFolderExpansion(expandAll: filter.Length > 0);
    }

    private void ApplyFolderExpansion(bool expandAll)
    {
        _applyingFolders = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            foreach (Expander expander in VisualChildren<Expander>(HostTable))
            {
                if (expander.DataContext is not CollectionViewGroup group ||
                    group.Name is not string name || name.Length == 0)
                {
                    continue;
                }

                expander.IsExpanded = expandAll || !_collapsedFolders.Contains(name);
            }

            _applyingFolders = false;
        });
    }

    private static IEnumerable<T> VisualChildren<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T descendant in VisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private void Folder_Expanded(object sender, RoutedEventArgs e)
    {
        if (_applyingFolders || sender is not Expander { DataContext: CollectionViewGroup group } ||
            group.Name is not string name)
        {
            return;
        }

        _collapsedFolders.Remove(name);
    }

    private void Folder_Collapsed(object sender, RoutedEventArgs e)
    {
        if (_applyingFolders || sender is not Expander { DataContext: CollectionViewGroup group } ||
            group.Name is not string name || name.Length == 0)
        {
            return;
        }

        _collapsedFolders.Add(name);
    }

    private void UpdateColumns()
    {
        bool wide = ActualWidth >= 1100;
        KeyColumn.Width = wide ? 160 : 0;
        KeyColumn.Header = wide ? "key" : string.Empty;
        TerminalColumn.Width = wide ? 130 : 0;
        TerminalColumn.Header = wide ? "terminal" : string.Empty;
    }

    private void HostTable_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _changingSelection || _filtering)
        {
            return;
        }

        SavedSession? next = HostTable.SelectedItem as SavedSession;
        if (ReferenceEquals(next, _saved))
        {
            return;
        }

        if (!TryLeave(() => HostTable.SelectedItem = next))
        {
            _changingSelection = true;
            HostTable.SelectedItem = _saved;
            _changingSelection = false;
            return;
        }

        if (next is null)
        {
            StartNew();
        }
        else
        {
            LoadEditor(next);
        }
    }

    private void LoadEditor(SavedSession session)
    {
        _saved = session;
        _snapshot = session;
        _loading = true;
        EditorNameField.Text = session.Name;
        SetEditorFolder(session.Folder);
        EditorHostField.Text = session.Host;
        EditorPortField.Text = session.Port.ToString(CultureInfo.InvariantCulture);
        EditorUserField.Text = session.User;
        EditorUserModeCombo.SelectedIndex = session.AskUser ? 1 : 0;
        EditorProtocolCombo.SelectedIndex = (int)session.Protocol;
        EditorAuthCombo.SelectedIndex = (int)session.Auth;
        SessionView.ChooseKey(EditorKeyField, _keyOptions, session.KeyPath);
        EditorTerminalCombo.SelectedIndex = Array.IndexOf(TerminalTypes.All, session.Terminal);
        if (EditorTerminalCombo.SelectedIndex < 0)
        {
            EditorTerminalCombo.SelectedIndex = 0;
        }

        ApplyEditorProtocolVisibility();
        bool showKey = session.Protocol == SessionProtocol.Ssh && session.Auth == SavedSessionAuth.Key;
        EditorKeyBox.Visibility = showKey ? Visibility.Visible : Visibility.Collapsed;
        EditorKeyLabel.Visibility = showKey ? Visibility.Visible : Visibility.Collapsed;
        UpdateKeyNote();
        _loading = false;
        EditorError.Visibility = Visibility.Collapsed;
        EditorMessage.Text = string.Empty;
        SetEditorButtons();
    }

    private void StartNew(string folder = "")
    {
        var blank = new SavedSession { Port = 22, Folder = folder };
        _saved = null;
        _snapshot = blank;
        _loading = true;
        HostTable.SelectedItem = null;
        EditorNameField.Text = string.Empty;
        SetEditorFolder(folder);
        EditorHostField.Text = string.Empty;
        EditorPortField.Text = "22";
        EditorUserField.Text = string.Empty;
        EditorUserModeCombo.SelectedIndex = 0;
        EditorProtocolCombo.SelectedIndex = 0;
        EditorAuthCombo.SelectedIndex = 0;
        SessionView.ChooseKey(EditorKeyField, _keyOptions, string.Empty);
        EditorTerminalCombo.SelectedIndex = 0;
        ApplyEditorProtocolVisibility();
        EditorKeyBox.Visibility = Visibility.Visible;
        EditorKeyLabel.Visibility = Visibility.Visible;
        UpdateKeyNote();
        _loading = false;
        EditorError.Visibility = Visibility.Collapsed;
        EditorMessage.Text = string.Empty;
        SetEditorButtons();
    }

    private void SetEditorButtons()
    {
        bool hasSaved = _saved is not null;
        DeleteButton.IsEnabled = hasSaved;
        DuplicateButton.IsEnabled = hasSaved;
        OpenButton.IsEnabled = hasSaved;
        RenameFolderButton.IsEnabled = hasSaved && _saved?.Folder.Length > 0;
        SaveButton.IsEnabled = !_readOnly;
        RevertButton.IsEnabled = hasSaved;
        UpdateFolderOptions();
        UpdateLimitState();
    }

    private void EditorAuthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EditorKeyField is null)
        {
            return;
        }

        bool rdp = EditorProtocolCombo?.SelectedIndex == 1;
        Visibility key = !rdp && EditorAuthCombo.SelectedIndex == (int)SavedSessionAuth.Key
            ? Visibility.Visible
            : Visibility.Collapsed;
        EditorKeyBox.Visibility = key;
        EditorKeyLabel.Visibility = key;
        if (EditorKeyField.SelectedItem is null)
        {
            SessionView.ChooseKey(EditorKeyField, _keyOptions, string.Empty);
        }

        UpdateKeyNote();
    }

    private void EditorProtocolCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EditorKeyBox is null)
        {
            return;
        }

        bool rdp = EditorProtocolCombo.SelectedIndex == 1;
        if (rdp && EditorPortField.Text.Trim() == "22")
        {
            EditorPortField.Text = SavedSession.DefaultRdpPort.ToString(CultureInfo.InvariantCulture);
        }
        else if (!rdp && EditorPortField.Text.Trim() == SavedSession.DefaultRdpPort.ToString(CultureInfo.InvariantCulture))
        {
            EditorPortField.Text = "22";
        }

        if (rdp)
        {
            EditorAuthCombo.SelectedIndex = (int)SavedSessionAuth.Password;
        }

        ApplyEditorProtocolVisibility();
        EditorKeyBox.Visibility = rdp || EditorAuthCombo.SelectedIndex != (int)SavedSessionAuth.Key
            ? Visibility.Collapsed
            : Visibility.Visible;
        EditorKeyLabel.Visibility = EditorKeyBox.Visibility;
    }

    /// <summary>rdp has no key or terminal fields; the rest of the editor stays.</summary>
    private void ApplyEditorProtocolVisibility()
    {
        if (EditorTerminalBox is null)
        {
            return;
        }

        bool rdp = EditorProtocolCombo.SelectedIndex == 1;
        EditorTerminalLabel.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        EditorTerminalBox.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EditorTerminalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EditorTerminalNote is null)
        {
            return;
        }

        EditorTerminalNote.Text = ((EditorTerminalCombo.SelectedItem as ComboBoxItem)?.Content as string) switch
        {
            TerminalTypes.Direct => "needs the xterm-direct terminfo entry on the server (ncurses-term)",
            TerminalTypes.Xterm => "for old servers without xterm-256color",
            _ => "every modern server",
        };
    }

    private void NewSessionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sessions.Count >= SavedSessionStore.MaxSessions)
        {
            ShowLimit();
            return;
        }

        if (!TryLeave(() => NewSessionButton_Click(sender, e)))
        {
            return;
        }

        StartNew(_saved?.Folder ?? string.Empty);
        EditorNameField.Focus();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_readOnly)
        {
            return;
        }

        if (_saved is null && _sessions.Count >= SavedSessionStore.MaxSessions)
        {
            ShowLimit();
            return;
        }

        if (!TryBuild(out SavedSession session, out string error, out string field))
        {
            ShowEditorError(error, field);
            return;
        }

        int index = _saved is null ? -1 : _sessions.IndexOf(_saved);
        if (_sessions.Where((_, i) => i != (index >= 0 ? index : _sessions.Count))
            .Any(other => string.Equals(other.Name, session.Name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowEditorError($"a saved session named '{session.Name}' already exists", "name");
            return;
        }

        var sessions = _sessions.ToList();
        if (index >= 0)
        {
            sessions[index] = session;
        }
        else
        {
            sessions.Add(session);
        }

        try
        {
            _store.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowEditorError(ex.Message, string.Empty);
            return;
        }

        try
        {
            // A saved password follows a changed target or auth (PLAN.md 2.4).
            if (_saved is { } original)
            {
                SavedPasswords.Follow(original, session, sessions);
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ShowEditorError($"saved {session.Name}, but {ex.Message}", string.Empty);
        }

        _loading = true;
        _sessions.Clear();
        foreach (SavedSession saved in Sorted(sessions))
        {
            _sessions.Add(saved);
        }
        _view.Refresh();

        HostTable.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        CountLine.Text = _sessions.Count == 1 ? "1 session" : $"{_sessions.Count} sessions";
        SavedSession? select = _sessions.FirstOrDefault(item =>
            string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase));
        _changingSelection = true;
        HostTable.SelectedItem = select;
        _changingSelection = false;
        _loading = false;
        if (select is not null)
        {
            LoadEditor(select);
        }

        EditorMessage.Text = $"saved {session.Name}";
        EditorMessage.Foreground = (System.Windows.Media.Brush)FindResource("Dim");
        ApplyFilter();
    }

    private void RevertButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saved is null)
        {
            StartNew();
            return;
        }

        LoadEditor(_snapshot ?? _saved);
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saved is null)
        {
            return;
        }

        SavedSession doomed = _saved;
        (Window.GetWindow(this) as MainWindow)?.Ask(
            $"delete saved session {doomed.Name}?", "Delete", () => DeleteConfirmed(doomed));
    }

    private void DeleteConfirmed(SavedSession deleted)
    {
        int index = _sessions.IndexOf(deleted);
        if (index < 0)
        {
            return;
        }

        var sessions = _sessions.ToList();
        sessions.RemoveAt(index);
        try
        {
            _store.Save(sessions);
            if (deleted.Auth == SavedSessionAuth.Password)
            {
                SavedPasswords.ForgetUnused(deleted.Target, sessions);
            }

            SavedPasswords.ForgetUnusedProxy(deleted, sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ShowEditorError(ex.Message, string.Empty);
            return;
        }

        _loading = true;
        _sessions.Clear();
        foreach (SavedSession session in Sorted(sessions))
        {
            _sessions.Add(session);
        }
        _view.Refresh();

        CountLine.Text = _sessions.Count == 1 ? "1 session" : $"{_sessions.Count} sessions";
        HostTable.Visibility = _sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = _sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;

        if (_sessions.Count == 0)
        {
            StartNew();
        }
        else
        {
            SavedSession next = _sessions[Math.Min(index, _sessions.Count - 1)];
            _changingSelection = true;
            HostTable.SelectedItem = next;
            _changingSelection = false;
            LoadEditor(next);
        }

        UpdateFolderOptions();
        UpdateLimitState();
        EditorMessage.Text = "deleted saved session";
        ApplyFilter();
    }

    private void DuplicateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saved is null)
        {
            return;
        }

        if (_sessions.Count >= SavedSessionStore.MaxSessions)
        {
            ShowLimit();
            return;
        }

        // Duplicate, Rename folder and Import reload the editor: ask before an
        // unsaved edit is lost, like every other way of leaving it.
        if (!TryLeave(() => DuplicateButton_Click(sender, e)))
        {
            return;
        }

        string name = SavedSession.UniqueName(_saved.Name, candidate =>
            _sessions.Any(session => string.Equals(session.Name, candidate, StringComparison.OrdinalIgnoreCase)));
        SavedSession copy = _saved with { Name = name };
        var sessions = _sessions.ToList();
        sessions.Add(copy);
        try
        {
            _store.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowEditorError(ex.Message, string.Empty);
            return;
        }

        _loading = true;
        _sessions.Clear();
        foreach (SavedSession session in Sorted(sessions))
        {
            _sessions.Add(session);
        }
        _view.Refresh();

        CountLine.Text = _sessions.Count == 1 ? "1 session" : $"{_sessions.Count} sessions";
        HostTable.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        _loading = false;
        _changingSelection = true;
        HostTable.SelectedItem = copy;
        _changingSelection = false;
        LoadEditor(copy);
        UpdateFolderOptions();
        UpdateLimitState();
        EditorMessage.Text = $"duplicated as {name}";
        ApplyFilter();
    }

    private void ShowLimit() => EditorMessage.Text = "100 saved sessions is the limit";

    private void UpdateLimitState()
    {
        bool atLimit = _sessions.Count >= SavedSessionStore.MaxSessions;
        NewSessionButton.IsEnabled = !_readOnly && !atLimit;
        DuplicateButton.IsEnabled = _saved is not null && !atLimit;
        if (atLimit)
        {
            ShowLimit();
        }
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e) => OpenSelected();

    private void OpenSelected()
    {
        if (_saved is not null)
        {
            OpenRequested?.Invoke(_saved);
        }
    }

    private void HostTable_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelected();

    private void HostTable_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OpenSelected();
        }
        else if (e.Key == Key.F2 && _saved is { Folder.Length: > 0 } session)
        {
            e.Handled = true;
            StartRenameFolder(session.Folder);
        }
        else if (e.Key == Key.Delete && _saved is not null)
        {
            e.Handled = true;
            DeleteButton_Click(DeleteButton, new RoutedEventArgs());
        }
        else if (e.Key is Key.Left or Key.Right && _saved is { Folder.Length: > 0 } folderSession)
        {
            e.Handled = true;
            SetFolderExpanded(folderSession.Folder, e.Key == Key.Right);
        }
    }

    private void SetFolderExpanded(string folder, bool expanded)
    {
        if (expanded)
        {
            _collapsedFolders.Remove(folder);
        }
        else
        {
            _collapsedFolders.Add(folder);
        }

        _applyingFolders = true;
        foreach (Expander expander in VisualChildren<Expander>(HostTable))
        {
            if (expander.DataContext is CollectionViewGroup group &&
                string.Equals(group.Name as string, folder, StringComparison.OrdinalIgnoreCase))
            {
                expander.IsExpanded = expanded;
            }
        }

        _applyingFolders = false;
    }

    private void UpdateFolderOptions()
    {
        string text = EditorFolderField.Text;
        _folderOptions.Clear();
        foreach (string folder in _sessions
                     .Select(session => session.Folder)
                     .Where(folder => folder.Length > 0)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase))
        {
            _folderOptions.Add(folder);
        }

        EditorFolderField.Text = text;
    }

    private void RenameFolderAction_Click(object sender, RoutedEventArgs e)
    {
        if (_saved is { Folder.Length: > 0 } session)
        {
            StartRenameFolder(session.Folder);
        }
    }

    private void StartRenameFolder(string folder)
    {
        _renamingFolder = folder;
        FolderRenameField.Text = folder;
        FolderRenamePanel.Visibility = Visibility.Visible;
        FolderRenameField.Focus();
        FolderRenameField.SelectAll();
    }

    private void RenameFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CollectionViewGroup group &&
            group.Name is string folder && folder.Length > 0)
        {
            StartRenameFolder(folder);
        }
    }

    private void FolderRenameSave_Click(object sender, RoutedEventArgs e)
    {
        if (!TryLeave(() => FolderRenameSave_Click(sender, e)))
        {
            return;
        }

        string name = FolderRenameField.Text.Trim();
        try
        {
            IReadOnlyList<SavedSession> updated = _store.RenameFolder(_sessions.ToList(), _renamingFolder, name);
            ReplaceSessions(updated);
            FolderRenamePanel.Visibility = Visibility.Collapsed;
            SavedSession? first = _sessions.FirstOrDefault(session =>
                string.Equals(session.Folder, name, StringComparison.OrdinalIgnoreCase));
            if (first is not null)
            {
                _changingSelection = true;
                HostTable.SelectedItem = first;
                _changingSelection = false;
                LoadEditor(first);
            }

            EditorMessage.Text = $"renamed folder to {name}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowEditorError(ex.Message, "folder");
        }
    }

    private void FolderRenameCancel_Click(object sender, RoutedEventArgs e)
    {
        FolderRenamePanel.Visibility = Visibility.Collapsed;
    }

    private void ReplaceSessions(IReadOnlyList<SavedSession> sessions)
    {
        _loading = true;
        _sessions.Clear();
        foreach (SavedSession session in Sorted(sessions))
        {
            _sessions.Add(session);
        }

        _loading = false;
        _view.Refresh();
        CountLine.Text = _sessions.Count == 1 ? "1 session" : $"{_sessions.Count} sessions";
        HostTable.Visibility = _sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = _sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateFolderOptions();
        UpdateLimitState();
    }

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        CloseExport();
        ImportFolderField.Text = SessionImport.DefaultFolder(_importSource);
        ImportPanel.Visibility = Visibility.Visible;
        RefreshImport();
        ImportFolderField.Focus();
    }

    private void ImportSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_choosingSource || ImportSourceCombo.SelectedIndex < 0)
        {
            return;
        }

        _importSource = SessionImport.Sources[ImportSourceCombo.SelectedIndex];
        _importPath = null;
        ImportFolderField.Text = SessionImport.DefaultFolder(_importSource);
        if (ImportPanel.Visibility == Visibility.Visible)
        {
            RefreshImport();
        }
    }

    private void ImportBrowse_Click(object sender, RoutedEventArgs e)
    {
        Window? owner = Window.GetWindow(this);
        if (SessionImport.BrowsesFolder(_importSource))
        {
            var folder = new OpenFolderDialog { Title = $"{SessionImport.SourceName(_importSource)} Config folder" };
            if ((owner is null ? folder.ShowDialog() : folder.ShowDialog(owner)) == true)
            {
                _importPath = folder.FolderName;
                RefreshImport();
            }

            return;
        }

        var dialog = new OpenFileDialog { CheckFileExists = true, Filter = SessionImport.BrowseFilter(_importSource) };
        bool? chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (chosen == true)
        {
            _importPath = dialog.FileName;
            RefreshImport();
        }
    }

    /// <summary>Reads the chosen source again and plans its rows against the saved sessions.</summary>
    private void RefreshImport()
    {
        _importRows.Clear();
        _importSecrets = null;
        ImportPasswordsRow.Visibility = Visibility.Collapsed;
        ImportPassphraseField.Clear();
        ImportPasswordsCheck.IsChecked = true;
        bool needsPath = SessionImport.NeedsPath(_importSource);
        bool canBrowse = SessionImport.CanBrowse(_importSource);
        ImportBrowseButton.Visibility = canBrowse ? Visibility.Visible : Visibility.Collapsed;
        ImportPathText.Text = canBrowse ? _importPath ?? string.Empty : string.Empty;
        if (needsPath && _importPath is null)
        {
            ImportGlobalNotes.Text = "choose a file with Browse…";
            UpdateImportState();
            return;
        }

        ImportResult result;
        try
        {
            result = SessionImport.Load(_importSource, _importPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            result = new ImportResult([], [ex.Message]);
        }

        foreach (PlannedImport planned in SessionImport.Plan(_sessions.ToList(), result.Candidates))
        {
            var row = new ImportRow(planned);
            row.PropertyChanged += (_, _) => UpdateImportState();
            _importRows.Add(row);
        }

        ImportGlobalNotes.Text = string.Join(" · ", result.Notes);
        _importSecrets = result.Secrets;
        ImportPasswordsRow.Visibility = _importSecrets is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateImportState();
    }

    private void ImportPasswordsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ImportPassphraseField is not null)
        {
            ImportPassphraseField.IsEnabled = ImportPasswordsCheck.IsChecked == true;
        }
    }

    /// <summary>
    /// The export file's passwords, when the user asked for them: null with
    /// nothing to import, false (and a message) for a missing or wrong passphrase.
    /// </summary>
    private bool TryImportPasswords(out IReadOnlyDictionary<string, string>? passwords)
    {
        passwords = null;
        if (_importSecrets is null || ImportPasswordsCheck.IsChecked != true)
        {
            return true;
        }

        if (ImportPassphraseField.Password.Length == 0)
        {
            ImportMessage.Text = "enter the passphrase the file was exported with, or untick the passwords";
            AskForImportPassphrase();
            return false;
        }

        try
        {
            passwords = _importSecrets.Decrypt(ImportPassphraseField.Password);
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            ImportMessage.Text = "wrong passphrase (or the file is damaged) · nothing was imported";
            AskForImportPassphrase();
            return false;
        }
    }

    private void AskForImportPassphrase()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ImportPassphraseField.Focus();
            _ = Keyboard.Focus(ImportPassphraseField);
            ImportPassphraseField.SelectAll();
        });
    }

    /// <summary>The Credential Manager target a session's own password lives under.</summary>
    private static string PasswordTarget(SavedSession session) =>
        session.Protocol == SessionProtocol.Rdp ? session.RdpCredentialTarget : session.Target;

    /// <summary>
    /// Saves the passwords of the imported password sessions and proxies.
    /// A password already saved here is kept, never overwritten.
    /// </summary>
    private static (int Written, List<string> Kept) WritePasswords(IEnumerable<SavedSession> imported, IReadOnlyDictionary<string, string> passwords)
    {
        int written = 0;
        var kept = new List<string>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession session in imported)
        {
            if (session.Auth == SavedSessionAuth.Password)
            {
                targets.Add(PasswordTarget(session));
            }

            if (session.ParsedProxy is { User.Length: > 0 } proxy)
            {
                targets.Add(proxy.CredentialTarget);
            }
        }

        foreach (string target in targets)
        {
            if (!passwords.TryGetValue(target, out string? password))
            {
                continue;
            }

            if (SavedPasswords.Read(target) is { } existing)
            {
                if (!string.Equals(existing, password, StringComparison.Ordinal))
                {
                    kept.Add(target);
                }

                continue;
            }

            SavedPasswords.Write(target, password);
            written++;
        }

        return (written, kept);
    }

    private void ImportFolderField_TextChanged(object sender, TextChangedEventArgs e) => UpdateImportState();

    private void UpdateImportState()
    {
        if (ImportSessionsButton is null)
        {
            return;
        }

        int selected = _importRows.Count(row => row.Selected && row.CanSelect);
        string folder = ImportFolderField.Text.Trim();
        bool folderValid = folder.Length <= 40 && !folder.Any(char.IsControl);
        bool limit = _sessions.Count + selected > SavedSessionStore.MaxSessions;
        ImportSessionsButton.Content = selected == 1 ? "Import 1 session" : $"Import {selected} sessions";
        AutomationProperties.SetName(ImportSessionsButton, ImportSessionsButton.Content.ToString()!);
        ImportSessionsButton.IsEnabled = !_readOnly && selected > 0 && folderValid && !limit;
        ImportMessage.Text = limit
            ? "100 saved sessions is the limit"
            : folderValid
                ? string.Empty
                : "folder must be 0–40 characters and contain no control characters";
    }

    private void ImportSessions_Click(object sender, RoutedEventArgs e)
    {
        string folder = ImportFolderField.Text.Trim();
        List<ImportRow> selected = _importRows
            .Where(row => row.Selected && row.CanSelect)
            .ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var additions = new List<SavedSession>();
        foreach (ImportRow row in selected)
        {
            // Sessions that bring a folder keep it; the field is for the rest.
            SavedSession session = row.Session.Folder.Length > 0 ? row.Session : row.Session with { Folder = folder };
            if (!SavedSession.TryValidate(session, out string error))
            {
                ImportMessage.Text = $"{row.Name}: {error}";
                return;
            }

            additions.Add(session);
        }

        var sessions = _sessions.ToList();
        foreach (SavedSession addition in additions)
        {
            if (sessions.Any(session => string.Equals(session.Name, addition.Name, StringComparison.OrdinalIgnoreCase)))
            {
                ImportMessage.Text = $"a saved session named '{addition.Name}' already exists";
                return;
            }

            sessions.Add(addition);
        }

        if (!TryLeave(() => ImportSessions_Click(sender, e)))
        {
            return;
        }

        // The passphrase is checked first: a wrong one writes nothing.
        if (!TryImportPasswords(out IReadOnlyDictionary<string, string>? passwords))
        {
            return;
        }

        try
        {
            _store.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ImportMessage.Text = ex.Message;
            return;
        }

        string passwordNote = string.Empty;
        if (passwords is not null)
        {
            try
            {
                (int written, List<string> kept) = WritePasswords(additions, passwords);
                passwordNote = $" · {written} saved password(s)";
                if (kept.Count > 0)
                {
                    passwordNote += $" · kept your saved password for {string.Join(", ", kept)}";
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                passwordNote = $" · but {ex.Message}";
            }
        }

        ImportPassphraseField.Clear();
        _importSecrets = null;
        ReplaceSessions(sessions);
        ImportPanel.Visibility = Visibility.Collapsed;
        SavedSession? first = _sessions.FirstOrDefault(session =>
            string.Equals(session.Name, additions[0].Name, StringComparison.OrdinalIgnoreCase));
        if (first is not null)
        {
            _changingSelection = true;
            HostTable.SelectedItem = first;
            _changingSelection = false;
            LoadEditor(first);
        }

        EditorMessage.Text = $"imported {additions.Count} session(s){passwordNote}";
    }

    private void ImportCancel_Click(object sender, RoutedEventArgs e) => CloseImport();

    private void CloseImport()
    {
        ImportPassphraseField.Clear();
        _importSecrets = null;
        ImportPanel.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ export

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sessions.Count == 0)
        {
            EditorMessage.Text = "no saved sessions to export";
            return;
        }

        CloseImport();
        _exportRows.Clear();
        foreach (SavedSession session in Sorted(_sessions))
        {
            var row = new ExportRow(session);
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ExportRow.Selected))
                {
                    UpdateExportState();
                }
            };
            _exportRows.Add(row);
        }

        ExportPasswordsCheck.IsChecked = false;
        ClearExportPassphrase();
        ExportMessage.Text = string.Empty;
        ExportPanel.Visibility = Visibility.Visible;
        UpdateExportState();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ExportSessionsButton.Focus());
    }

    private void ExportPasswordsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ExportPassphraseBox is null)
        {
            return;
        }

        bool include = ExportPasswordsCheck.IsChecked == true;
        ExportPassphraseBox.Visibility = include ? Visibility.Visible : Visibility.Collapsed;
        if (include)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ExportPassphraseField.Focus());
        }

        UpdateExportState();
    }

    private void ExportPassphrase_Changed(object sender, RoutedEventArgs e) => UpdateExportState();

    private void ClearExportPassphrase()
    {
        ExportPassphraseField.Clear();
        ExportPassphraseAgainField.Clear();
    }

    private void UpdateExportState()
    {
        if (ExportSessionsButton is null)
        {
            return;
        }

        var selectedNames = new HashSet<string>(
            _exportRows.Where(row => row.Selected).Select(row => row.Name), StringComparer.OrdinalIgnoreCase);
        foreach (ExportRow row in _exportRows)
        {
            var notes = new List<string>();
            if (row.HasPassword)
            {
                notes.Add("has saved password");
            }

            if (row.Selected && row.Session.Jump.Length > 0 && !selectedNames.Contains(row.Session.Jump))
            {
                notes.Add($"jump host {row.Session.Jump} not exported");
            }

            row.Note = string.Join(" · ", notes);
        }

        int selected = selectedNames.Count;
        string label = selected == 1 ? "Export 1 session…" : $"Export {selected} sessions…";
        ExportSessionsButton.Content = label;
        AutomationProperties.SetName(ExportSessionsButton, label);

        bool include = ExportPasswordsCheck.IsChecked == true;
        string problem = string.Empty;
        if (include && ExportPassphraseField.Password.Length < SessionExchange.MinPassphrase)
        {
            problem = $"the passphrase must be at least {SessionExchange.MinPassphrase} characters";
        }
        else if (include && !string.Equals(ExportPassphraseField.Password, ExportPassphraseAgainField.Password, StringComparison.Ordinal))
        {
            problem = "the two passphrases differ";
        }

        ExportMessage.Text = problem;
        ExportSessionsButton.IsEnabled = selected > 0 && problem.Length == 0;
        ExportNote.Text = include
            ? "the passwords are encrypted with the passphrase · tell it to whoever gets the file some other way than the file itself"
            : "the file has no passwords: password sessions ask for theirs on the first connect";
    }

    private void ExportSessions_Click(object sender, RoutedEventArgs e)
    {
        List<SavedSession> sessions = _exportRows.Where(row => row.Selected).Select(row => row.Session).ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        bool include = ExportPasswordsCheck.IsChecked == true;
        Dictionary<string, string>? passwords = null;
        if (include)
        {
            passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (SavedSession session in sessions)
                {
                    if (session.Auth == SavedSessionAuth.Password && SavedPasswords.Read(PasswordTarget(session)) is { } password)
                    {
                        passwords[PasswordTarget(session)] = password;
                    }

                    if (session.ParsedProxy is { User.Length: > 0 } proxy &&
                        SavedPasswords.Read(proxy.CredentialTarget) is { } proxyPassword)
                    {
                        passwords[proxy.CredentialTarget] = proxyPassword;
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                ExportMessage.Text = ex.Message;
                return;
            }
        }

        var dialog = new SaveFileDialog
        {
            FileName = $"shh-sessions-{DateTime.Now:yyyy-MM-dd}.json",
            DefaultExt = ".json",
            AddExtension = true,
            Filter = SessionImport.BrowseFilter(ImportSource.ShhFile),
        };
        Window? owner = Window.GetWindow(this);
        bool? chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (chosen != true)
        {
            return;
        }

        try
        {
            string text = SessionExchange.Write(sessions, passwords, include ? ExportPassphraseField.Password : null, DateTimeOffset.Now);
            SessionExchange.WriteFile(dialog.FileName, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ExportMessage.Text = ex.Message;
            return;
        }

        ClearExportPassphrase();
        ExportPanel.Visibility = Visibility.Collapsed;
        string withPasswords = passwords is null ? string.Empty : $" with {passwords.Count} saved password(s)";
        EditorMessage.Text = $"exported {sessions.Count} session(s){withPasswords} to {Path.GetFileName(dialog.FileName)}";
    }

    private void ExportCancel_Click(object sender, RoutedEventArgs e) => CloseExport();

    private void CloseExport()
    {
        ClearExportPassphrase();
        ExportPanel.Visibility = Visibility.Collapsed;
    }

    private void EditorKeyBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            InitialDirectory = Session.KeyDirectory,
            CheckFileExists = true,
            Filter = "All files|*.*",
        };
        Window? owner = Window.GetWindow(this);
        bool? chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (chosen == true)
        {
            SessionView.ChooseKey(EditorKeyField, _keyOptions, Session.DisplayKey(dialog.FileName));
        }
    }

    private void SetEditorFolder(string folder)
    {
        string? match = _folderOptions.FirstOrDefault(option =>
            string.Equals(option, folder, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            EditorFolderField.SelectedItem = match;
            EditorFolderField.Text = match;
        }
        else
        {
            EditorFolderField.SelectedItem = null;
            EditorFolderField.Text = folder;
        }
    }

    private void LoadKeyOptions()
    {
        _keyOptions.Clear();
        _keyOptions.Add("default");
        if (!Directory.Exists(Session.KeyDirectory))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(Session.KeyDirectory, "id_*")
                     .Where(file => !file.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string display = Session.DisplayKey(file);
            if (!_keyOptions.Contains(display))
            {
                _keyOptions.Add(display);
            }
        }
    }

    private void UpdateKeyNote()
    {
        if (EditorKeyNote is null)
        {
            return;
        }

        IReadOnlyList<string> files = Session.DefaultKeyFiles();
        EditorKeyNote.Text = files.Count == 0
            ? "no default key in ~/.ssh (id_rsa, id_ecdsa, id_ed25519)"
            : "tries " + string.Join(", ", files.Select(Session.DisplayKey));
    }

    private string KeyFieldValue()
    {
        return SessionView.ChosenKey(EditorKeyField);
    }

    private bool TryBuild(out SavedSession session, out string error, out string field)
    {
        session = null!;
        field = string.Empty;
        if (!int.TryParse(EditorPortField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
        {
            error = "port must be 1–65535";
            field = "port";
            return false;
        }

        bool rdp = EditorProtocolCombo.SelectedIndex == 1;
        var auth = rdp ? SavedSessionAuth.Password : (SavedSessionAuth)EditorAuthCombo.SelectedIndex;
        string terminal = rdp
            ? TerminalTypes.Default
            : (EditorTerminalCombo.SelectedItem as ComboBoxItem)?.Content as string ?? TerminalTypes.Default;
        // Starts from the saved session: fields the page has no control for
        // (fonts, advanced options, the rdp block) are kept, not reset.
        session = (_saved ?? new SavedSession()) with
        {
            Name = EditorNameField.Text.Trim(),
            Folder = EditorFolderField.Text.Trim(),
            Host = EditorHostField.Text.Trim(),
            Port = port,
            User = EditorUserField.Text.Trim(),
            AskUser = EditorUserModeCombo.SelectedIndex == 1,
            Protocol = rdp ? SessionProtocol.Rdp : SessionProtocol.Ssh,
            Auth = auth,
            KeyPath = auth == SavedSessionAuth.Key ? KeyFieldValue() : string.Empty,
            Terminal = terminal,
            Startup = _saved?.Startup ?? false,
        };

        if (!SavedSession.TryValidate(session, out error))
        {
            field = FieldForError(error);
            return false;
        }

        return true;
    }

    private static string FieldForError(string error) =>
        error.StartsWith("name ", StringComparison.Ordinal) ? "name" :
        error.StartsWith("folder ", StringComparison.Ordinal) ? "folder" :
        error.StartsWith("host ", StringComparison.Ordinal) ? "host" :
        error.StartsWith("port ", StringComparison.Ordinal) ? "port" :
        error.StartsWith("user ", StringComparison.Ordinal) ? "user" :
        error.StartsWith("key path ", StringComparison.Ordinal) ? "key" :
        error.EndsWith(" auth cannot store a key path", StringComparison.Ordinal) ? "auth" :
        error.StartsWith("terminal type ", StringComparison.Ordinal) ? "terminal" : string.Empty;

    private void ShowEditorError(string error, string field)
    {
        EditorError.Text = error;
        EditorError.Visibility = Visibility.Visible;
        EditorMessage.Text = string.Empty;
        FocusField(field);
        SetEditorButtons();
    }

    private void FocusField(string field)
    {
        switch (field)
        {
            case "name": EditorNameField.Focus(); break;
            case "folder": EditorFolderField.Focus(); break;
            case "host": EditorHostField.Focus(); break;
            case "port": EditorPortField.Focus(); break;
            case "user": EditorUserField.Focus(); break;
            case "auth": EditorAuthCombo.Focus(); break;
            case "key": EditorKeyField.Focus(); break;
            case "terminal": EditorTerminalCombo.Focus(); break;
        }
    }

    private bool IsDirty()
    {
        if (_snapshot is null)
        {
            return false;
        }

        return !string.Equals(DraftSignature(), SnapshotSignature(_snapshot), StringComparison.Ordinal);
    }

    private string DraftSignature()
    {
        var auth = (SavedSessionAuth)EditorAuthCombo.SelectedIndex;
        string terminal = (EditorTerminalCombo.SelectedItem as ComboBoxItem)?.Content as string
            ?? TerminalTypes.Default;
        return string.Join('\u001f',
            EditorNameField.Text.Trim(),
            EditorFolderField.Text.Trim(),
            EditorHostField.Text.Trim(),
            EditorPortField.Text.Trim(),
            EditorUserField.Text.Trim(),
            EditorUserModeCombo.SelectedIndex == 1,
            EditorProtocolCombo.SelectedIndex,
            auth,
            auth == SavedSessionAuth.Key ? KeyFieldValue() : string.Empty,
            terminal);
    }

    private static string SnapshotSignature(SavedSession session) => string.Join('\u001f',
        session.Name,
        session.Folder,
        session.Host,
        session.Port.ToString(CultureInfo.InvariantCulture),
        session.User,
        session.AskUser,
        (int)session.Protocol,
        session.Auth,
        session.Auth == SavedSessionAuth.Key ? session.KeyPath : string.Empty,
        session.Terminal);
    private string CurrentName()
    {
        string name = EditorNameField.Text.Trim();
        return name.Length > 0 ? name : "new session";
    }

    private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (LeaveBar.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                LeaveKeep_Click(sender, e);
            }

            return;
        }

        if (ImportPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape && !ImportSourceCombo.IsDropDownOpen)
            {
                e.Handled = true;
                CloseImport();
            }

            return;
        }

        if (ExportPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseExport();
            }

            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            FilterField.Focus();
            FilterField.SelectAll();
            return;
        }

        if (e.Key == Key.Escape && Keyboard.FocusedElement is not TextBox and not ComboBox)
        {
            e.Handled = true;
            CloseRequested?.Invoke();
        }
    }

    private sealed class ExportRow : INotifyPropertyChanged
    {
        private bool _selected = true;
        private string _note = string.Empty;

        public ExportRow(SavedSession session)
        {
            Session = session;
            try
            {
                HasPassword = session.Auth == SavedSessionAuth.Password && SavedPasswords.Exists(PasswordTarget(session));
            }
            catch (System.ComponentModel.Win32Exception)
            {
                HasPassword = false;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public SavedSession Session { get; }

        public bool HasPassword { get; }

        public string Name => Session.Name;

        public string Folder => Session.Folder;

        public string HostName => Session.Host;

        public int Port => Session.Port;

        public string User => Session.UserDisplay;

        public string Auth => Session.AuthDisplay;

        public string Note
        {
            get => _note;
            set
            {
                if (_note != value)
                {
                    _note = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Note)));
                }
            }
        }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected != value)
                {
                    _selected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
                }
            }
        }
    }

    private sealed class ImportRow : INotifyPropertyChanged
    {
        private bool _selected;

        public ImportRow(PlannedImport planned)
        {
            Session = planned.Session;
            CanSelect = planned.CanSelect;
            _selected = CanSelect;
            Note = string.Join(" · ", planned.Notes);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>The session as it would be saved (its folder still empty when it came without one).</summary>
        public SavedSession Session { get; }

        public string Name => Session.Name;

        public string Folder => Session.Folder;

        public string HostName => Session.Host;

        public int Port => Session.Port;

        public string User => Session.UserDisplay;

        public string Auth => Session.AuthDisplay;

        public string KeyDisplay => Session.Auth == SavedSessionAuth.Key ? Session.KeyDisplay : string.Empty;

        public string Note { get; }

        public bool CanSelect { get; }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value)
                {
                    return;
                }

                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
    }
}
