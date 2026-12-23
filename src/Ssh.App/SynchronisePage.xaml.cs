using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The synchronise window's page (PLAN.md 7.1): what differs, and which way each
/// file goes. FileView reads the folders and does the work.
/// </summary>
public partial class SynchronisePage : UserControl
{
    private const double ArrowWidth = 44;

    /// <summary>Room for <c>1023 KB · 30 dec</c>.</summary>
    private const double NoteWidth = 132;

    private SyncList? _list;

    internal SynchronisePage(SyncSide left, SyncSide right)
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
        Loaded += (_, _) => WayCombo.Focus();
    }

    /// <summary>The folders are to be read again: the box has changed.</summary>
    internal event Action? ReadRequested;

    internal event Action<SyncList>? StartRequested;

    public event Action? CancelRequested;

    /// <summary>The folders in the two are compared as well.</summary>
    internal bool Inside => InsideBox.IsChecked == true;

    /// <summary>The folders are being read, this many so far.</summary>
    internal void ShowReading(int folders)
    {
        _list = null;
        List.ItemsSource = null;
        StartButton.IsEnabled = false;
        Say([($"reading · {Number(folders)} {(folders == 1 ? "folder" : "folders")}", "Dim", int.MaxValue)]);
    }

    /// <summary>The reading ended without a list, and why.</summary>
    internal void ShowProblem(string problem)
    {
        Say([(problem, "Bad", int.MaxValue)]);
        Live.Announce(CountsText);
    }

    internal void Show(SyncList list)
    {
        list.Follow((SyncWay)WayCombo.SelectedIndex);
        _list = list;
        List.ItemsSource = list.Lines;
        ShowCounts();
    }

    private void ShowCounts()
    {
        if (_list is not { } list)
        {
            return;
        }

        SyncCounts counts = list.Count();
        var parts = new List<(string Text, string Token, int Coloured)>();
        void Part(int count, string sign, string token, string words)
        {
            if (count > 0)
            {
                parts.Add(($"{sign} {Number(count)} {words}", token, sign.Length));
            }
        }

        Part(counts.ToRight, "→", "Ok", $"to {list.Right.Name}");
        Part(counts.ToLeft, "←", "Warn", $"to {list.Left.Name}");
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
        Note(list.Links, "Dim", "link left out", "links left out");
        Note(list.Others, "Dim", "device or pipe left out", "devices or pipes left out");
        Note(list.Unread, "Warn", "folder could not be read", "folders could not be read");
        if (parts.Count == 0)
        {
            parts.Add(("nothing differs", "Dim", int.MaxValue));
        }

        Say(parts);
        Live.Announce(CountsText);
        StartButton.IsEnabled = counts.Copies + counts.Deletes > 0;
    }

    /// <summary>Three blanks between the parts; the colours are effects over one Text, which a screen reader can read.</summary>
    private void Say(IReadOnlyList<(string Text, string Token, int Coloured)> parts)
    {
        var text = new StringBuilder();
        var colours = new TextEffectCollection();
        foreach ((string words, string token, int coloured) in parts)
        {
            text.Append(text.Length > 0 ? "   " : string.Empty);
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

    private void InsideBox_Changed(object sender, RoutedEventArgs e) => ReadRequested?.Invoke();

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
        if (line is null)
        {
            return;
        }

        line.Turn();
        List.SelectedItem = line;
        if (List.ItemContainerGenerator.ContainerFromItem(line) is UIElement row)
        {
            _ = row.Focus();
        }

        ShowCounts();
    }

    private void List_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 4 for the row's own margins.
        double names = Math.Max(0, List.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4 - ArrowWidth - (2 * NoteWidth));
        LeftNoteColumn.Width = NoteWidth;
        RightNoteColumn.Width = NoteWidth;
        ArrowColumn.Width = ArrowWidth;
        LeftColumn.Width = Math.Floor(names / 2);
        RightColumn.Width = Math.Floor(names / 2);
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_list is { } list)
        {
            StartRequested?.Invoke(list);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
