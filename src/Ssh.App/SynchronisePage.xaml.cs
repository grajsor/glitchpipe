using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The synchronise window's page (PLAN.md 7.1): what differs, and which way each
/// file goes; and the question before something is lost by it. FileView reads the
/// folders and does the work.
/// </summary>
public partial class SynchronisePage : UserControl
{
    private const double ArrowWidth = 44;

    /// <summary>Room for <c>1023 KB · 30 dec</c>; a longer one widens its column.</summary>
    private const double LeastNoteWidth = 132;

    /// <summary>Runs while <c>skip</c> is typed in: a big tree is not read for every letter.</summary>
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(600) };

    private double _noteWidth = LeastNoteWidth;

    /// <summary>The list on the screen; what its lines say is what is done.</summary>
    private SyncList? _list;

    /// <summary>What <c>skip</c> said when the folders were read last; null when they have to be read again whatever it says.</summary>
    private string? _readWithout;

    private bool _reading;

    /// <summary>The window asks about the list (<see cref="Ask"/>); until it is answered nothing in it can change.</summary>
    private bool _asking;

    /// <summary>The line that was selected, and how far the list was scrolled, when the question came.</summary>
    private (object? Line, double Offset) _before;

    /// <summary>When the buttons last took each other's place.</summary>
    private long _buttonsChangedAt;

    internal SynchronisePage(SyncSide left, SyncSide right, string skip)
    {
        InitializeComponent();
        LeftColumn.Header = left.Name;
        RightColumn.Header = right.Name;

        // In the order of SyncWay.
        string[] ways =
        [
            "both ways, the newest wins",
            $"only to {right.Name}",
            $"only to {left.Name}",
            $"make {right.Name} exactly like {left.Name}",
            $"make {left.Name} exactly like {right.Name}",
        ];

        // 8 px a character, and the padding with the arrow.
        WayCombo.Width = Math.Clamp((ways.Max(way => way.Length) * 8) + 48, (double)FindResource("NameWidth"), (double)FindResource("FormValueWidth"));
        WayCombo.ItemsSource = ways;
        WayCombo.SelectedIndex = 0;
        SkipField.Text = skip;
        _typing.Tick += (_, _) => Read();
        Loaded += (_, _) => WayCombo.Focus();
    }

    /// <summary>The folders are to be read, from the start, with what <see cref="Inside"/> and <see cref="Skip"/> say.</summary>
    internal event Action? ReadRequested;

    /// <summary>A reading that runs is for nothing: the fields say something else now.</summary>
    internal event Action? StopRequested;

    /// <summary>The question has come, or it has gone without an answer.</summary>
    internal event Action<bool>? AskingChanged;

    internal event Action<SyncList>? StartRequested;

    public event Action? CancelRequested;

    /// <summary>The folders in the two are compared as well.</summary>
    internal bool Inside => InsideBox.IsChecked == true;

    /// <summary>The names to leave out.</summary>
    internal FileFilter Skip { get; private set; } = FileFilter.None;

    internal string SkipText => SkipField.Text;

    /// <summary>Has both sides read for what the fields say; not while <c>skip</c> says nothing that can be used.</summary>
    internal void Read()
    {
        _typing.Stop();
        if (!TakeSkip())
        {
            Live.Announce(SkipProblem);
            return;
        }

        _readWithout = Plain(SkipField.Text);
        ReadRequested?.Invoke();
    }

    /// <summary>The folders are being read, this many so far.</summary>
    internal void ShowReading(int folders)
    {
        _reading = true;
        _list = null;
        List.ItemsSource = null;
        StartButton.IsEnabled = false;
        Say([($"reading · {Number(folders)} {(folders == 1 ? "folder" : "folders")}", "Dim", int.MaxValue)]);
    }

    /// <summary>The reading ended without a list, and why.</summary>
    internal void ShowProblem(string problem)
    {
        _reading = false;
        Say([(problem, "Bad", int.MaxValue)]);
        Live.Announce(CountsText);
    }

    internal void Show(SyncList list)
    {
        list.Follow((SyncWay)WayCombo.SelectedIndex);
        _reading = false;
        _list = list;
        FitNotes(list);
        List.ItemsSource = list.Lines;
        ShowCounts();
    }

    /// <summary>
    /// The question is left: the whole list again, with every arrow as it was, on the line that was looked at last.
    /// </summary>
    internal void GoBack()
    {
        if (!_asking || _list is not { } list)
        {
            return;
        }

        object? line = List.SelectedItem ?? _before.Line;
        ShowAsking(false);
        List.ItemsSource = list.Lines;
        ShowCounts();
        List.UpdateLayout();
        FilePane.FindScroller(List)?.ScrollToVerticalOffset(_before.Offset);
        List.UpdateLayout();
        if (line is null)
        {
            _ = StartButton.Focus();
            return;
        }

        List.SelectedItem = line;
        List.ScrollIntoView(line);
        List.UpdateLayout();
        FocusRow(line);
    }

    /// <summary>
    /// Asks before something is lost, a file that is deleted or a newer one that is replaced, with only
    /// those lines in the list. The answer is for this list: nothing in it can be turned meanwhile.
    /// </summary>
    private void Ask(SyncList list, SyncCounts counts)
    {
        _before = (List.SelectedItem, FilePane.FindScroller(List)?.VerticalOffset ?? 0);
        ShowAsking(true);
        List.ItemsSource = list.Lines.Where(line => line.IsAsked).ToList();
        YesButton.Content = counts.Deletes == 0 ? "Copy" : counts.Copies == 0 ? "Delete" : "Copy and Delete";
        Say([(list.Question(counts), "Warn", int.MaxValue)]);
        Live.Announce(CountsText);
        _ = BackButton.Focus();
    }

    private void ShowAsking(bool asking)
    {
        _asking = asking;
        _buttonsChangedAt = Environment.TickCount64;
        FieldsPart.IsEnabled = !asking;
        StartButton.Visibility = CancelButton.Visibility = asking ? Visibility.Collapsed : Visibility.Visible;
        YesButton.Visibility = BackButton.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
        AskingChanged?.Invoke(asking);
    }

    private void ShowCounts()
    {
        if (_list is not { } list)
        {
            return;
        }

        SyncCounts counts = list.Count();
        var parts = new List<(string Text, string Token, int Coloured)>();
        void Part(int count, string sign, string token, string words, int older = 0)
        {
            if (count > 0)
            {
                parts.Add(($"{sign} {Number(count)} {words}", token, sign.Length));
            }

            if (older > 0)
            {
                parts.Add(($", {Number(older)} older than what {(older == 1 ? "it replaces" : "they replace")}", "Warn", int.MaxValue));
            }
        }

        Part(counts.ToRight, "→", "Ok", $"to {list.Right.Name}", counts.OlderToRight);
        Part(counts.ToLeft, "←", "Warn", $"to {list.Left.Name}", counts.OlderToLeft);
        Part(counts.DeleteLeft, "×", "Bad", $"to delete on {list.Left.Name}");
        Part(counts.DeleteRight, "×", "Bad", $"to delete on {list.Right.Name}");
        Part(counts.Unsure, "?", "Bad", "to choose");
        void Note(int count, string token, string one, string many)
        {
            if (count > 0)
            {
                parts.Add(($"{Number(count)} {(count == 1 ? one : many)}", token, int.MaxValue));
            }
        }

        Note(list.Same, "Dim", "the same", "the same");
        Note(list.Skipped, "Dim", "left out", "left out");
        Note(list.Links, "Dim", "link left out", "links left out");
        Note(list.Others, "Dim", "device or pipe left out", "devices or pipes left out");
        Note(list.Unread, "Warn", "folder could not be read", "folders could not be read");
        if (parts.Count == 0)
        {
            parts.Add(("nothing differs", "Dim", int.MaxValue));
        }

        Say(parts);
        Live.Announce(CountsText);
        StartButton.IsEnabled = !_typing.IsEnabled && SkipProblem.Text.Length == 0 && counts.Copies + counts.Deletes > 0;
    }

    /// <summary>Three blanks between the parts, none before one that begins with a comma; the colours are effects over one Text, which a screen reader can read.</summary>
    private void Say(IReadOnlyList<(string Text, string Token, int Coloured)> parts)
    {
        var text = new StringBuilder();
        var colours = new TextEffectCollection();
        foreach ((string words, string token, int coloured) in parts)
        {
            text.Append(text.Length > 0 && words[0] != ',' ? "   " : string.Empty);
            colours.Add(new TextEffect(null, (Brush)FindResource(token), null, text.Length, Math.Min(coloured, words.Length)));
            text.Append(words);
        }

        CountsText.Text = text.ToString();
        CountsText.TextEffects = colours;
    }

    private static string Number(int count) => count.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>
    /// A held Enter or Space does nothing here: the one that opened the window would start the work
    /// as soon as the folders are read. The arrow keys still move.
    /// </summary>
    private void Page_PreviewKeyDown(object sender, KeyEventArgs e) => e.Handled = e.IsRepeat && e.Key is Key.Enter or Key.Space;

    private void WayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _list?.Follow((SyncWay)WayCombo.SelectedIndex);
        ShowCounts();
    }

    private void InsideBox_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            _readWithout = null;
            Read();
        }
    }

    /// <summary>Takes what <c>skip</c> says now; false, and why beside it, when that is no pattern.</summary>
    private bool TakeSkip()
    {
        bool good = FileFilter.TryParse(string.Empty, SkipField.Text, out FileFilter skip, out string? problem);
        Skip = skip;
        SkipProblem.Text = problem ?? string.Empty;
        return good;
    }

    /// <summary>The patterns without the blanks and the <c>;</c> that say nothing: typing those reads nothing anew.</summary>
    private static string Plain(string skip) =>
        string.Join(';', skip.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    private void SkipField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _typing.Stop();
        if (TakeSkip() && _readWithout == Plain(SkipField.Text))
        {
            // What was read, or is being read, is for this.
            ShowCounts();
            return;
        }

        if (_list is null)
        {
            // No list comes of what was read so far, also when the field soon says the same again.
            _reading = false;
            _readWithout = null;
            StopRequested?.Invoke();
            Say([]);
        }

        StartButton.IsEnabled = false;
        _typing.Start();
    }

    private void SkipField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        // Never Start, the default button: the list is for what the field said before.
        e.Handled = true;
        if (_typing.IsEnabled || (_list is null && !_reading))
        {
            Read();
        }
    }

    private void Arrow_Click(object sender, RoutedEventArgs e) => Turn(((FrameworkElement)sender).DataContext as SyncLine);

    private void List_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            // On a file it opens it everywhere else: here it would be Start, the default button.
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Turn((Keyboard.FocusedElement as FrameworkElement)?.DataContext as SyncLine ?? List.SelectedItem as SyncLine);
        }
    }

    private void Turn(SyncLine? line)
    {
        if (line is null || _asking)
        {
            return;
        }

        line.Turn();
        List.SelectedItem = line;
        FocusRow(line);
        ShowCounts();
    }

    private void FocusRow(object line)
    {
        if (List.ItemContainerGenerator.ContainerFromItem(line) is UIElement row)
        {
            _ = row.Focus();
        }
    }

    /// <summary>
    /// Room for the longest size and time, and for what a turn of an arrow can put behind one: a column that
    /// grew at a click would take the arrow away from under the pointer.
    /// </summary>
    private void FitNotes(SyncList list)
    {
        var text = new TextBlock { FontFamily = List.FontFamily, FontSize = List.FontSize };
        TextOptions.SetTextFormattingMode(text, TextOptions.GetTextFormattingMode(List));
        string longest = list.Lines.Select(line => line.LongestNote).MaxBy(note => note.Length) ?? string.Empty;

        // 12 for the cell's own margins, and 4 for what the layout rounds.
        _noteWidth = Math.Max(LeastNoteWidth, ProgressNotice.WidthOf(text, longest) + 16);
        FitColumns();
    }

    private void List_SizeChanged(object sender, SizeChangedEventArgs e) => FitColumns();

    private void FitColumns()
    {
        // 4 for the row's own margins. In a narrow window the names keep their third, and a size and time is cut.
        double room = Math.Max(0, List.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4 - ArrowWidth);
        double note = Math.Clamp(_noteWidth, LeastNoteWidth, Math.Max(LeastNoteWidth, room / 3));
        double names = Math.Max(0, room - (2 * note));
        LeftNoteColumn.Width = note;
        RightNoteColumn.Width = note;
        ArrowColumn.Width = ArrowWidth;
        LeftColumn.Width = Math.Floor(names / 2);
        RightColumn.Width = Math.Floor(names / 2);
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_list is not { } list)
        {
            return;
        }

        SyncCounts counts = list.Count();
        if (counts.Deletes + counts.Older > 0)
        {
            Ask(list, counts);
        }
        else
        {
            StartRequested?.Invoke(list);
        }
    }

    private void Yes_Click(object sender, RoutedEventArgs e)
    {
        if (_asking && _list is { } list)
        {
            StartRequested?.Invoke(list);
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    /// <summary>The second click of a double click on a button is not for the one that has taken its place.</summary>
    private void Buttons_PreviewMouseDown(object sender, MouseButtonEventArgs e) =>
        e.Handled = Environment.TickCount64 - _buttonsChangedAt < GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
