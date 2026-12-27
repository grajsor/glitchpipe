using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The file tab's row for a copy, a move or a delete (PLAN.md 7.1, SCREENS.md
/// 7.13): how far it is, then how it ended. Collapsed while there is nothing to say.
/// </summary>
public partial class ProgressNotice : UserControl
{
    /// <summary>The list under the row names this many; the tooltip stays at 20.</summary>
    private const int MostListed = 1000;

    private const double ShareHeight = 3;

    private readonly RectangleGeometry _shareClip = new();

    /// <summary>The report the row shows, fitted again when the width changes; null while it shows anything else.</summary>
    private CopyProgress? _progress;

    private IReadOnlyList<CopyProblem> _problems = [];
    private IReadOnlyList<CopyAgain> _notCome = [];
    private double _share;

    public ProgressNotice()
    {
        InitializeComponent();
        ShareLine.Clip = _shareClip;
        Live.ReadWhenShown(this);
        Live.ReadWhenShown(ListArea);
    }

    /// <summary>The ×: <see cref="CanStop"/> says whether it stops the work or closes the row.</summary>
    public event Action? CloseRequested;

    /// <summary>Try Again was pressed, for what did not come.</summary>
    internal event Action<IReadOnlyList<CopyAgain>>? RetryRequested;

    /// <summary>True while the row shows work that its × stops.</summary>
    public bool CanStop { get; private set; }

    /// <summary>How high the open list may grow: a third of the cards' height, which only the tab knows.</summary>
    public double ListMaxHeight
    {
        get => ListArea.MaxHeight;
        set => ListArea.MaxHeight = value;
    }

    /// <summary>A copy's or a move's report; it comes several times a second, so only what changed is set.</summary>
    public void ShowProgress(CopyProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (_progress is null)
        {
            Begin(running: true, canClose: true);
            MainText.Foreground = Brush("Bright");
        }

        _progress = progress;
        Fit();
        ShowShare(FileText.CopyShare(progress));
        Visibility = Visibility.Visible;
    }

    /// <summary>Work with no share to show: <c>copying 3…</c>, <c>deleting x</c>, <c>reading folder…</c>.</summary>
    public void ShowText(string text, bool canStop)
    {
        // The work's own reports come here too (a delete's): the same kind of row is not made again.
        if (Visibility != Visibility.Visible || _progress is not null || !CanStop || !canStop)
        {
            Begin(running: canStop, canClose: canStop);
            MainText.Foreground = Brush("Fg");
        }

        Say(MainText, text);
        Visibility = Visibility.Visible;
    }

    /// <summary>How the work ended; it stays until its × or the next work.</summary>
    /// <param name="goesOn">When it goes on by itself, which is no failure yet; null when it does not.</param>
    public void ShowResult(CopyReport report, string? goesOn = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        bool failed = report.Failed.Count > 0;
        string? after = goesOn ?? (report.WentOn ? FileText.WentOnWords : null);
        ShowDone(
            after is null ? report.Summary : $"{report.Summary} · {after}",
            [.. report.Skipped, .. report.Failed, .. report.Grew],
            failed && goesOn is null);
        if (goesOn is null)
        {
            _notCome = report.NotCome;
        }
        else
        {
            CloseButton.ToolTip = "hides this row, and it does not go on by itself";
        }

        RetryButton.Visibility = _notCome.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!failed && (report.Stopped || report.DidNothing))
        {
            return; // stopped, all skipped or left out: neither a tick nor a failure
        }

        Mark.Text = failed ? "!" : "✓";
        Mark.Foreground = Brush(failed ? "Bad" : "Ok");
        Mark.Visibility = Visibility.Visible;
    }

    /// <summary>A drag's skipped names. No mark: Explorer made the copy, and this says only what was left out of it.</summary>
    public void ShowSkipped(string text, IReadOnlyList<CopyProblem> problems) => ShowDone(text, problems, failed: false);

    /// <summary>
    /// Says how the work ended to a screen reader, also in the words of the last time. Not whenever the row
    /// shows it: after an edit's transfer it shows the same result again.
    /// </summary>
    public void Announce()
    {
        Live.Announce(MainText, routine: true);
        Live.Announce(MainText);
    }

    /// <summary>Nothing to say: the row goes, and nothing of it is left to be read.</summary>
    public void Clear()
    {
        Visibility = Visibility.Collapsed;
        Begin(running: false, canClose: false);
    }

    private void ShowDone(string text, IReadOnlyList<CopyProblem> problems, bool failed)
    {
        Begin(running: false, canClose: true);
        Say(MainText, text);
        MainText.Foreground = Brush(failed ? "Bad" : "Fg");
        if (failed)
        {
            Frame.BorderBrush = Brush("Bad");
        }

        _problems = problems;
        if (problems.Count > 0)
        {
            MainText.ToolTip = FileText.ProblemList(problems);
            ShowButton.Visibility = Visibility.Visible;
        }

        Visibility = Visibility.Visible;
    }

    /// <summary>An empty row of another kind: every text, mark, name and colour of the one before goes.</summary>
    private void Begin(bool running, bool canClose)
    {
        _progress = null;
        _problems = [];
        _notCome = [];
        CanStop = running;
        Say(MainText, string.Empty);
        ShowDetail(string.Empty, percent: false);
        ShowShare(null);
        Mark.Visibility = Visibility.Collapsed;
        Mark.Text = string.Empty;
        MainText.ToolTip = null;
        RetryButton.Visibility = Visibility.Collapsed;
        ShowButton.Visibility = Visibility.Collapsed;
        OpenList(false);
        Frame.ClearValue(Border.BorderBrushProperty);
        CloseButton.Visibility = canClose ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(CloseButton, running ? "Stop" : "Close");
        CloseButton.ToolTip = running ? "stops it; what is done stays" : "hides this row";
    }

    private void Fit()
    {
        if (_progress is not { } progress)
        {
            return;
        }

        (string left, string right) = FileText.CopyRow(progress, Fits);
        int name = FileWords.Visible(progress.Name).Length;
        Say(MainText, left, "Dim", name, left.Length - name);
        ShowDetail(right, percent: FileText.CopyPercent(progress) is not null);
    }

    private bool Fits(string left, string right)
    {
        if (Frame.ActualWidth <= 0)
        {
            // Not laid out yet: its first size fits it (Frame_SizeChanged).
            return true;
        }

        CloseButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double room = Frame.ActualWidth - Frame.BorderThickness.Left - Frame.BorderThickness.Right -
            Body.Margin.Left - Body.Margin.Right - CloseButton.DesiredSize.Width;
        double detail = right.Length > 0 ? Detail.Margin.Left + WidthOf(Detail, right) : 0;

        // Layout rounding can widen each text by up to a pixel.
        return WidthOf(MainText, left) + detail + 2 <= room;
    }

    /// <summary>The text's width as <paramref name="block"/> draws it, rounded up as its layout is.</summary>
    internal static double WidthOf(TextBlock block, string text) =>
        Math.Ceiling(ExactWidthOf(block, text));

    private static double ExactWidthOf(TextBlock block, string text) =>
        new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
            block.FontSize,
            Brushes.Black,
            null,
            TextOptions.GetTextFormattingMode(block),
            VisualTreeHelper.GetDpi(block).PixelsPerDip).WidthIncludingTrailingWhitespace;

    /// <summary>A line that is cut with <c>…</c> is its own tooltip; one that fits has none.</summary>
    internal static void TipWhenCut(TextBlock block)
    {
        block.ToolTip = block.Text;
        block.ToolTipOpening -= OnTipOpening;
        block.ToolTipOpening += OnTipOpening;
    }

    /// <summary>A block's layout rounds to a device pixel: half of one is no cut.</summary>
    private static void OnTipOpening(object sender, ToolTipEventArgs e) =>
        e.Handled = sender is TextBlock block &&
            ExactWidthOf(block, block.Text) <= block.ActualWidth + (0.5 / VisualTreeHelper.GetDpi(block).DpiScaleX);

    private void ShowDetail(string text, bool percent)
    {
        // The percentage is the part to read, and only that it went on is before it; the rest is in the row's Dim.
        int start = percent && text.StartsWith(FileText.WentOnWords, StringComparison.Ordinal) ? FileText.WentOnWords.Length + " · ".Length : 0;
        int end = percent ? text.IndexOf(" · ", start, StringComparison.Ordinal) : 0;
        Say(Detail, text, "Fg", start, (end < 0 ? text.Length : end) - start);
        Detail.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowShare(double? share)
    {
        ShareLine.Visibility = share is null ? Visibility.Collapsed : Visibility.Visible;
        _share = share ?? 0;
        SizeShare();
    }

    private void SizeShare()
    {
        var rect = new Rect(
            0,
            Math.Max(0, Frame.ActualHeight - ShareHeight),
            Math.Max(0, Frame.ActualWidth * _share),
            ShareHeight);
        if (_shareClip.Rect != rect)
        {
            _shareClip.Rect = rect;
        }
    }

    private void OpenList(bool open)
    {
        // The names are written only for a list that is looked at: there can be thousands.
        List.Text = open ? FileText.ProblemList(_problems, MostListed) : string.Empty;
        ListArea.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ListArea.ScrollToTop();
        ShowButton.Content = open ? "Hide" : "Show";
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e) => RetryRequested?.Invoke(_notCome);

    private void ShowButton_Click(object sender, RoutedEventArgs e) => OpenList(ListArea.Visibility != Visibility.Visible);

    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void Frame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            Fit();
        }

        SizeShare();
    }

    /// <summary>
    /// The text, with a part of it in another colour. An effect over one Text and
    /// not two Runs: a TextBlock made of Runs has an empty Text for whoever reads it.
    /// </summary>
    private void Say(TextBlock block, string text, string token = "Dim", int start = 0, int count = 0)
    {
        TextEffect? now = block.TextEffects?.FirstOrDefault();
        if (string.Equals(block.Text, text, StringComparison.Ordinal) &&
            (now?.PositionStart ?? 0) == (count > 0 ? start : 0) && (now?.PositionCount ?? 0) == count)
        {
            return;
        }

        block.Text = text;
        block.TextEffects = count > 0 ? [new TextEffect(null, Brush(token), null, start, count)] : null;
    }

    private Brush Brush(string token) => (Brush)(TryFindResource(token) ?? Brushes.Gray);
}
