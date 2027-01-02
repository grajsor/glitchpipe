using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The search window's page (PLAN.md 7.1). FileView searches, and keeps the page while the window is closed.</summary>
public partial class SearchPage : UserControl
{
    private readonly ObservableCollection<FoundRow> _rows = [];
    private SearchCounts _counts;

    /// <summary>Why the search stopped early; empty when it did not.</summary>
    private string _ended = string.Empty;

    /// <summary>True once a search was started for the folder shown, so there are counts to say.</summary>
    private bool _counted;
    private bool _running;

    /// <summary>True while something about a file stands in the place of the counts, until the user goes on.</summary>
    private bool _noted;

    /// <summary>The next time the page is shown, the row gets the keyboard, not the name.</summary>
    private bool _backToRow;

    /// <summary>The row whose double click is not released yet.</summary>
    private FoundRow? _twice;

    public SearchPage()
    {
        InitializeComponent();
        FoundList.ItemsSource = _rows;

        // Each time it is shown: the same page comes in a new window.
        Loaded += (_, _) => TakeKeyboard();
    }

    /// <summary>The name, the text and whether to look in the folders inside.</summary>
    internal event Action<string, string, bool>? StartRequested;

    public event Action? StopRequested;

    internal event Action<FoundFile>? GoRequested;

    internal event Action<FoundFile>? ViewRequested;

    public event Action? CloseRequested;

    /// <summary>For another folder to search in: the results are cleared, the fields stay.</summary>
    internal void ShowFolder(string folder)
    {
        FolderText.Text = FileWords.Visible(folder);
        FolderText.ToolTip = FolderText.Text;
        Clear();
    }

    /// <summary>The viewer's key as the Keyboard page has it.</summary>
    internal void ShowViewKey(string text) => ViewButton.Content = text;

    /// <summary>For when the window comes back from the viewer, and not from its key.</summary>
    internal void BackToRow() => _backToRow = true;

    internal void ShowProblem(string problem)
    {
        ProblemText.Text = problem;
        ShowProblem(true);
        Live.Announce(ProblemText);
        _ = NameField.Focus();
    }

    /// <summary>A search starts, with an empty list.</summary>
    internal void Begin()
    {
        Clear();
        _counted = true;
        ShowRunning(true);
        ShowCounts();
    }

    /// <summary>Adds what was found since the last time and shows how far the search is.</summary>
    internal void Add(IReadOnlyList<FoundFile> found, SearchCounts counts)
    {
        DateTime now = DateTime.Now;
        foreach (FoundFile file in found)
        {
            _rows.Add(new FoundRow(file, now));
        }

        if (FoundList.SelectedIndex < 0 && _rows.Count > 0)
        {
            FoundList.SelectedIndex = 0;
        }

        if (counts != _counts)
        {
            _counts = counts;
            ShowCounts();
        }
    }

    /// <summary>The search has ended; <paramref name="why"/> is empty when it looked everywhere.</summary>
    internal void End(string why)
    {
        _ended = why;
        _counts = _counts with { SecondsSilent = 0 };
        ShowRunning(false);
        ShowCounts();
        if (IsLoaded && !_noted)
        {
            // Said once, with everything, also when the line is the same as after the last search.
            Live.Announce(CountText, routine: true);
            Live.Announce(CountText);
        }
    }

    /// <summary>Shows something about a file, such as why it does not open.</summary>
    internal void ShowNote(string text, string brush)
    {
        _noted = true;
        ShowLine(text, brush, 0, text.Length);
        Live.Announce(CountText);
    }

    /// <summary>Clears a note such as the opening line and puts the counts back.</summary>
    internal void ClearNote()
    {
        if (_noted)
        {
            _noted = false;
            ShowCounts();
        }
    }

    private void Clear()
    {
        _rows.Clear();
        _counts = default;
        _counted = false;
        _ended = string.Empty;
        _noted = false;
        ShowProblem(false);
        ShowLine(string.Empty, "Dim", 0, 0);
        ShowButtons();
    }

    private void ShowRunning(bool running)
    {
        _running = running;
        SearchButton.Content = running ? "S_top" : "_Search";
    }

    private void ShowProblem(bool shown)
    {
        ProblemText.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        HintText.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
        if (!shown)
        {
            Live.Announce(ProblemText, routine: true);
        }
    }

    /// <summary><c>4 found · looked at 1,240 files · 2 could not be read</c>, what went wrong in <c>Warn</c>.</summary>
    private void ShowCounts()
    {
        if (_noted || !_counted)
        {
            return;
        }

        if (_counts == default && _ended.StartsWith("stopped: ", StringComparison.Ordinal))
        {
            // Nothing was looked at, so the reason stands alone and all of a long one is in sight.
            ShowLine(_ended, "Warn", 0, _ended.Length);
            return;
        }

        string line = _counts.Found >= FileSearch.Most
            ? $"{Number(_counts.Found)} found, and there may be more"
            : $"{Number(_counts.Found)} found · looked at {Number(_counts.Looked)} {(_counts.Looked == 1 ? "file" : "files")}";
        int good = line.Length;
        if (_counts.Unread > 0)
        {
            line += $" · {Number(_counts.Unread)} could not be read";
        }

        if (_counts.SecondsSilent > 0)
        {
            line += $" · waiting for the server · {_counts.SecondsSilent} s";
        }

        if (_ended.Length > 0)
        {
            line += $" · {_ended}";
        }

        ShowLine(line, "Warn", good, line.Length - good);
    }

    /// <summary>Colour by effect: Runs would leave Text empty, which the announcement reads.</summary>
    private void ShowLine(string line, string token, int from, int count)
    {
        CountText.Text = line;
        CountText.ToolTip = line.Length > 0 ? line : null;
        CountText.TextEffects = [new TextEffect(null, (Brush)FindResource(token), null, from, count)];
    }

    private static string Number(int number) => number.ToString("N0", CultureInfo.InvariantCulture);

    private FoundRow? Row => FoundList.SelectedItem as FoundRow;

    /// <summary>
    /// For when another day has begun: what was found is kept for as long as the tab is open, so its times are said
    /// anew.
    /// </summary>
    internal void SayChangedTimes(DateTime now)
    {
        foreach (FoundRow row in _rows)
        {
            row.Row.SayChanged(now);
        }
    }

    private void ShowButtons()
    {
        GoButton.IsEnabled = Row is not null;
        ViewButton.IsEnabled = Row is { CanView: true };
    }

    private void TakeKeyboard()
    {
        bool toRow = _backToRow;
        _backToRow = false;
        if (toRow && Row is { } row)
        {
            FoundList.ScrollIntoView(row);
            FoundList.UpdateLayout();
            if (FoundList.ItemContainerGenerator.ContainerFromItem(row) is ListViewItem item)
            {
                _ = item.Focus();
                return;
            }
        }

        // The text is selected too, so that after Tab, what is typed replaces what was kept.
        TextField.SelectAll();
        _ = NameField.Focus();
        NameField.SelectAll();
    }

    private void Start() => StartRequested?.Invoke(NameField.Text, TextField.Text, InsideBox.IsChecked == true);

    private void Go()
    {
        if (Row is { } row)
        {
            GoRequested?.Invoke(row.Found);
        }
    }

    private void View()
    {
        if (Row is { CanView: true } row)
        {
            ViewRequested?.Invoke(row.Found);
        }
    }

    private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.IsRepeat)
        {
            // Held on a button, Enter would search and stop in turn.
            e.Handled = true;
            return;
        }

        bool inField = NameField.IsKeyboardFocusWithin || TextField.IsKeyboardFocusWithin;
        if (AppSettings.Current.KeyMap.Matches(KeyCommand.FileView, e) && (!inField || e.Key is >= Key.F1 and <= Key.F24))
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                View();
            }
        }
    }

    private void Field_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Start();
        }
    }

    private void Field_TextChanged(object sender, TextChangedEventArgs e) => ShowProblem(false);

    private void FoundList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Go();
        }
    }

    private void FoundList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowButtons();
        if (_noted)
        {
            _noted = false;
            ShowCounts();
        }
    }

    private void FoundList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left &&
            ItemsControl.ContainerFromElement(FoundList, (DependencyObject)e.OriginalSource) is ListViewItem { DataContext: FoundRow row })
        {
            _twice = row;
        }
    }

    /// <summary>On release, or the release would reach what is behind the closed window.</summary>
    private void FoundList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        FoundRow? row = _twice;
        _twice = null;
        if (row is not null)
        {
            GoRequested?.Invoke(row.Found);
        }
    }

    private void Search_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            StopRequested?.Invoke();
        }
        else
        {
            Start();
        }
    }

    private void Go_Click(object sender, RoutedEventArgs e) => Go();

    private void View_Click(object sender, RoutedEventArgs e) => View();

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>A row: the pane's own words for the file, and its folder.</summary>
    internal sealed class FoundRow(FoundFile found, DateTime now)
    {
        private readonly FilePane.FileRow _row = new(found.Entry, up: false, local: found.Local, now);

        public FoundFile Found { get; } = found;

        public string FolderFull { get; } = FileWords.Visible(found.Folder);

        /// <summary>Cut to what the column holds; the end is what tells two folders apart.</summary>
        public string FolderText => FileText.Shortened(FolderFull, 38);

        public string Display => _row.Display;

        public string SizeText => _row.SizeText;

        /// <summary>For its changed time, which it says anew on another day.</summary>
        public FilePane.FileRow Row => _row;

        public string? ChangedFull => _row.ChangedFull;

        public bool IsFolder => _row.IsFolder;

        public bool Faint => _row.Faint;

        public bool CanView => Found.Entry.Kind is FileKind.File or FileKind.Link;
    }
}
