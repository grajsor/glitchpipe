using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The file tab's row for saves that failed (PLAN.md 7.1, SCREENS.md 7.13): one
/// file with its reason, or how many with the list under it. It only shows and
/// reports clicks; the edits themselves are <see cref="ServerEdits"/>'s.
/// </summary>
public partial class NotSavedNotice : UserControl
{
    /// <summary>A tab narrower than this has no room for Open Folder beside the reason.</summary>
    private const double FolderFrom = 560;

    private IReadOnlyList<FailedSave> _saves = [];
    private bool _listOpen;
    private bool _busy;

    public NotSavedNotice()
    {
        InitializeComponent();
        Live.ReadWhenShown(this);
        Live.ReadWhenShown(ListScroll);
    }

    /// <summary>Try Again was pressed.</summary>
    public event Action? RetryRequested;

    /// <summary>The × was pressed.</summary>
    public event Action? CloseRequested;

    /// <summary>A retry runs, perhaps behind a long copy: Try Again says so and waits; × still hides the row.</summary>
    public bool Busy
    {
        get => _busy;
        set
        {
            _busy = value;
            RetryButton.IsEnabled = !value;
            RetryButton.Content = value ? "Trying…" : "Try Again";
            if (value)
            {
                // The same words after this retry are news again: say them again.
                Live.Announce(Line, routine: true);
            }
        }
    }

    /// <summary>The open list's greatest height: a third of the panes', which only the file tab knows (SCREENS.md 7.13).</summary>
    public double ListMaxHeight
    {
        get => ListScroll.MaxHeight;
        set => ListScroll.MaxHeight = value;
    }

    /// <summary>Shows these failures; none takes the row away.</summary>
    public void Show(string host, IReadOnlyList<FailedSave> saves)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(saves);
        _saves = saves;
        _listOpen &= saves.Count > 1;
        List.Text = saves.Count > 1
            ? string.Join('\n', saves.Select(save => $"{FileWords.Visible(save.Name)}: {FileWords.Visible(save.Reason)}"))
            : string.Empty;
        string server = FileWords.Visible(host);
        switch (saves.Count)
        {
            case 0:
                Say(string.Empty, string.Empty, string.Empty);
                break;
            case 1:
                Say(FileWords.Visible(saves[0].Name), $" was not saved to {server} · ", FileWords.Visible(saves[0].Reason));
                break;
            default:
                Say($"{saves.Count} edits", $" were not saved to {server}", string.Empty);
                break;
        }

        Visibility = saves.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PlaceButtons();
        Live.Announce(Line);
    }

    /// <summary>
    /// The line: what in Bright, the reason in Bad. Coloured by effects over one
    /// Text and not as three Runs: a TextBlock made of Runs has an empty Text,
    /// and the announcement reads that.
    /// </summary>
    private void Say(string what, string between, string reason)
    {
        string text = what + between + reason;
        if (Line.Text == text)
        {
            return;
        }

        Line.Text = text;
        Line.ToolTip = text.Length > 0 ? text : null;
        Line.TextEffects = text.Length == 0 ? null :
        [
            new TextEffect(null, (Brush)FindResource("Bright"), null, 0, what.Length),
            new TextEffect(null, (Brush)FindResource("Bad"), null, what.Length + between.Length, reason.Length),
        ];
    }

    /// <summary>Which buttons are there, for the number of saves, the width and the open list.</summary>
    private void PlaceButtons()
    {
        // Not laid out yet: as wide; SizeChanged comes before anything is drawn.
        bool wide = ActualWidth == 0 || ActualWidth >= FolderFrom;
        FolderButton.Visibility = _saves.Count == 1 && wide ? Visibility.Visible : Visibility.Collapsed;
        ShowButton.Visibility = _saves.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ShowButton.Content = _listOpen ? "Hide" : "Show";
        ListScroll.Visibility = _listOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Notice_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            PlaceButtons();
        }
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => RetryRequested?.Invoke();

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        if (_saves.Count == 1)
        {
            ExplorerOpener.SelectFile(_saves[0].Copy);
        }
    }

    private void Show_Click(object sender, RoutedEventArgs e)
    {
        _listOpen = !_listOpen;
        PlaceButtons();
    }
}
