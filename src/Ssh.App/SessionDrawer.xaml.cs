using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The saved sessions that slide out of the header's <c>&gt;_ ssh</c> corner
/// (PLAN.md 4.2, DESIGNGUIDE 16.3): the folder tree, its filter, the drawer's
/// own message line and questions, and the actions that used to live on the
/// connect screen's list and the Sessions page.
/// </summary>
public partial class SessionDrawer : UserControl
{
    private readonly SavedSessionStore _store = new();
    private readonly HashSet<string> _collapsed = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<SavedSession> _sessions = [];
    private IReadOnlyList<SessionTreeRow> _rows = [];
    private string? _error;
    private bool _loading;
    private Action? _confirmed;

    public SessionDrawer()
    {
        InitializeComponent();
    }

    /// <summary>Open, Open in New Tab and Edit were asked for a session row.</summary>
    public event Action<SavedSession>? OpenRequested;

    public event Action<SavedSession>? OpenInNewTabRequested;

    public event Action<SavedSession>? EditRequested;

    /// <summary>New Session was asked for, with the selected folder or <c>""</c>.</summary>
    public event Action<string>? NewSessionRequested;

    /// <summary>The store reads and has at least one session (the launcher rule, PLAN.md 7).</summary>
    public bool HasSessions => _error is null && _sessions.Count > 0;

    /// <summary>Reads the store and shows it; the first session is kept selected.</summary>
    public void Reload()
    {
        CancelQuestion();
        SavedSessionLoadResult result = _store.Load();
        _sessions = result.Sessions;
        _error = result.Error;
        ShowRows(selectFirst: true);
        DrawerNewSession.Visibility = _error is null ? Visibility.Visible : Visibility.Collapsed;
        if (_error is not null)
        {
            SetMessage($"saved sessions could not be read · {_error}", "Bad");
        }
    }

    /// <summary>Puts the keyboard in the filter, so a new tab works as a launcher.</summary>
    public void FocusFilter() =>
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            DrawerFilter.Focus();
            DrawerFilter.SelectAll();
        });

    private string SelectedFolder => DrawerTree.SelectedItem is SessionTreeRow row ? row.Folder : string.Empty;

    private void ShowRows(bool selectFirst)
    {
        (SessionTreeRowKind Kind, string Folder, string Name)? before = DrawerTree.SelectedItem is SessionTreeRow current
            ? (current.Kind, current.Folder, current.Session?.Name ?? string.Empty)
            : null;
        string filter = DrawerFilter.Text;
        _rows = SessionTree.Build(_sessions, _store.Folders, filter, _collapsed);
        _loading = true;
        DrawerTree.ItemsSource = _rows;
        _loading = false;

        SessionTreeRow? selected = selectFirst ? null : FindSelected(before);
        selected ??= _rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Session);
        DrawerTree.SelectedItem = selected;
        if (selected is not null)
        {
            DrawerTree.ScrollIntoView(selected);
        }

        bool empty = _rows.Count == 0 && _error is null;
        DrawerEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            DrawerEmpty.Text = filter.Trim().Length == 0 && _sessions.Count == 0
                ? "no saved sessions yet · New Session or Import…"
                : $"no session matches “{filter.Trim()}”";
        }

        if (_error is null)
        {
            SetMessage(string.Empty, "Dim");
        }
    }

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

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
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
            if (SessionTree.FirstSession(_rows) is { } session)
            {
                OpenRequested?.Invoke(session);
            }
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            MoveIntoTree();
        }
        else if (e.Key == Key.Escape && DrawerQuestion.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CancelQuestion();
        }
    }

    private void MoveIntoTree()
    {
        SessionTreeRow? first = _rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Session) ?? (_rows.Count > 0 ? _rows[0] : null);
        if (first is null)
        {
            return;
        }

        DrawerTree.SelectedItem = first;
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
        if (DrawerTree.SelectedItem is not SessionTreeRow row)
        {
            return;
        }

        bool folder = row.Kind == SessionTreeRowKind.Folder;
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
            case Key.Delete when !folder && row.Session is { } doomed:
                e.Handled = true;
                AskDelete(doomed);
                break;
            case Key.F2 when !folder && row.Session is { } toEdit:
                e.Handled = true;
                EditRequested?.Invoke(toEdit);
                break;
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

    private static T? FindAncestor<T>(DependencyObject? current)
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

    /// <summary>
    /// A folder's chevron was toggled, by a click or by UI Automation's
    /// TogglePattern (which raises no Click). The rebuilding list sets
    /// IsChecked from the row too; only a state that differs from the drawer's
    /// own collapse state acts, so a rebuild never loops.
    /// </summary>
    private void FolderToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string folder } toggle)
        {
            bool collapsed = toggle.IsChecked != true;
            if (collapsed != _collapsed.Contains(folder))
            {
                SetCollapsed(folder, collapsed);
            }
        }
    }

    private void SetCollapsed(string folder, bool collapsed)
    {
        if (collapsed)
        {
            _ = _collapsed.Add(folder);
        }
        else
        {
            _ = _collapsed.Remove(folder);
        }

        ShowRows(selectFirst: false);
    }

    // -------------------------------------------------------------- actions

    private void DrawerFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        CancelQuestion();
        ShowRows(selectFirst: true);
    }

    private void DrawerNewSession_Click(object sender, RoutedEventArgs e) => NewSessionRequested?.Invoke(SelectedFolder);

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
            SetMessage("100 saved sessions is the limit", "Bad");
            return;
        }

        string name = SavedSession.UniqueName(
            session.Name,
            candidate => _sessions.Any(item => string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase)));
        SavedSession copy = session with { Name = name, Startup = false };
        if (!Write([.. _sessions, copy]))
        {
            return;
        }

        Reload();
        SelectSession(name);
        SetMessage($"duplicated as {name}", "Dim");
    }

    private void AskDelete(SavedSession session) =>
        Ask($"delete {session.Name}?", "Delete", () => Delete(session));

    private void Delete(SavedSession session)
    {
        List<SavedSession> remaining =
            [.. _sessions.Where(item => !string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase))];
        if (!Write(remaining))
        {
            return;
        }

        try
        {
            if (session.Auth == SavedSessionAuth.Password)
            {
                SavedPasswords.ForgetUnused(
                    session.Protocol == SessionProtocol.Rdp ? session.RdpCredentialTarget : session.Target,
                    remaining);
            }

            SavedPasswords.ForgetUnusedProxy(session, remaining);
        }
        catch (Win32Exception ex)
        {
            Reload();
            SetMessage(ex.Message, "Warn");
            return;
        }

        Reload();
        SetMessage($"deleted {session.Name}", "Dim");
    }

    /// <summary>One write of the whole list; false shows why in the message line.</summary>
    private bool Write(IReadOnlyList<SavedSession> sessions)
    {
        try
        {
            _store.Save(sessions);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetMessage($"saved sessions could not be written · {ex.Message}", "Bad");
            return false;
        }
    }

    private void SelectSession(string name)
    {
        SessionTreeRow? row = _rows.FirstOrDefault(item =>
            item.Kind == SessionTreeRowKind.Session &&
            string.Equals(item.Session?.Name, name, StringComparison.OrdinalIgnoreCase));
        if (row is not null)
        {
            DrawerTree.SelectedItem = row;
            DrawerTree.ScrollIntoView(row);
        }
    }

    // ------------------------------------------------- message and questions

    private void SetMessage(string text, string tone)
    {
        if (DrawerQuestion.Visibility == Visibility.Visible)
        {
            return; // a question keeps the line until it is answered or cancelled
        }

        DrawerMessage.Text = text;
        DrawerMessage.Foreground = (Brush)FindResource(tone);
    }

    private void Ask(string question, string yes, Action onYes)
    {
        _confirmed = onYes;
        DrawerMessage.Text = question;
        DrawerMessage.Foreground = (Brush)FindResource("Warn");
        DrawerQuestionYes.Content = yes;
        DrawerQuestion.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DrawerQuestionCancel.Focus());
    }

    private void DrawerQuestionYes_Click(object sender, RoutedEventArgs e)
    {
        Action? onYes = _confirmed;
        CancelQuestion();
        onYes?.Invoke();
    }

    private void DrawerQuestionCancel_Click(object sender, RoutedEventArgs e) => CancelQuestion();

    private void CancelQuestion()
    {
        if (DrawerQuestion.Visibility != Visibility.Visible)
        {
            return;
        }

        _confirmed = null;
        DrawerQuestion.Visibility = Visibility.Collapsed;
        DrawerMessage.Text = string.Empty;
        DrawerMessage.Foreground = (Brush)FindResource("Dim");
    }
}
