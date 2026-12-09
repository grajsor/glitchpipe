using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The app's own viewer (PLAN.md 7.1): a file's text in the terminal's font,
/// drawn by the app, read 64 KiB at a time, with the block characters drawn
/// as rectangles so NFO art joins.
/// </summary>
public sealed class FileViewer : FrameworkElement, IDisposable
{
    private const int Piece = 64 * 1024;

    private IViewSource? _source;
    private readonly byte[] _buffer = new byte[Piece];
    private int _count;
    private long _start;
    private long _top;
    private bool _wrap;
    private ViewerEncoding _encoding = ViewerEncoding.Utf8;
    private IReadOnlyList<ViewerLine> _lines = [];
    private string _status = string.Empty;
    private CancellationTokenSource? _stop;

    public FileViewer()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    public bool Wrap
    {
        get => _wrap;
        set
        {
            if (_wrap == value)
            {
                return;
            }

            _wrap = value;
            Rebuild();
        }
    }

    public ViewerEncoding Encoding
    {
        get => _encoding;
        set
        {
            if (_encoding == value)
            {
                return;
            }

            _encoding = value;
            Rebuild();
        }
    }

    public string? SourceName => _source?.Name;

    public string StatusText => _status;

    public event Action? StatusChanged;

    public event Action<string>? Failed;

    public async Task OpenAsync(IViewSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Close();
        _source = source;
        _stop = new CancellationTokenSource();
        _top = 0;
        _count = 0;
        _start = 0;
        _wrap = ViewerText.WrapByDefault(source.Name);
        _encoding = ViewerEncoding.Utf8;
        await LoadAsync(0).ConfigureAwait(true);
        Rebuild();
        Focus();
    }

    public void Dispose() => Close();

    public void Close()
    {
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        _source?.Dispose();
        _source = null;
        _count = 0;
        _start = 0;
        _top = 0;
        _lines = [];
        _status = string.Empty;
        InvalidateVisual();
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (_source is null)
        {
            return false;
        }

        switch (e.Key)
        {
            case Key.Up:
                Scroll(-1);
                return true;
            case Key.Down:
                Scroll(1);
                return true;
            case Key.PageUp:
                Scroll(-VisibleLines());
                return true;
            case Key.PageDown:
                Scroll(VisibleLines());
                return true;
            case Key.Home:
                _ = GoToAsync(0);
                return true;
            case Key.End:
                _ = GoToEndAsync();
                return true;
            case Key.Left:
            case Key.Right:
                return !_wrap;
            case Key.W:
                Wrap = !Wrap;
                return true;
            case Key.E:
                Encoding = ViewerText.Next(Encoding);
                return true;
            default:
                return false;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        Scroll(e.Delta > 0 ? -3 : 3);
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawRectangle((Brush)(TryFindResource("Bg") ?? Brushes.Black), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_source is null || _count == 0)
        {
            return;
        }

        (double cellWidth, double cellHeight, Typeface typeface, double pixelsPerDip) = Metrics();
        if (cellWidth <= 0 || cellHeight <= 0)
        {
            return;
        }

        int columns = Math.Max(1, (int)((ActualWidth - 6) / cellWidth));
        int rows = Math.Max(1, (int)(ActualHeight / cellHeight));
        List<ViewerLine> visible = [];
        foreach (ViewerLine line in _lines)
        {
            if (line.Offset + line.Bytes <= _top)
            {
                continue;
            }

            visible.Add(line);
            if (visible.Count >= rows)
            {
                break;
            }
        }

        double y = 0;
        Brush foreground = (Brush)(TryFindResource("Fg") ?? Brushes.Gainsboro);
        foreach (ViewerLine line in visible)
        {
            string text = _wrap ? line.Text : (line.Text.Length > columns ? line.Text[..columns] : line.Text);
            for (int i = 0; i < text.Length; i++)
            {
                double x = i * cellWidth;
                var cell = new Rect(Math.Round(x), Math.Round(y), Math.Ceiling(cellWidth), Math.Ceiling(cellHeight));
                if (BlockGlyphs.TryShapes(text[i], cell, [], out _))
                {
                    foreach (Rect shape in Shapes(text[i], cell))
                    {
                        drawingContext.DrawRectangle(foreground, null, shape);
                    }

                    continue;
                }

                var glyph = new FormattedText(
                    text[i].ToString(),
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    AppSettings.Current.TerminalFontSize,
                    foreground,
                    pixelsPerDip);
                drawingContext.DrawText(glyph, new Point(x, y));
            }

            y += cellHeight;
        }

        if (_source.Length > 0)
        {
            double track = Math.Max(1, ActualHeight);
            double thumb = Math.Max(20, track * Math.Min(1, (double)Math.Min(_source.Length, Piece) / _source.Length));
            double offset = _source.Length <= Piece ? 0 : (double)_top / Math.Max(1, _source.Length - Piece);
            drawingContext.DrawRectangle((Brush)(TryFindResource("Dim") ?? Brushes.DimGray), null, new Rect(Math.Max(0, ActualWidth - 4), offset * (track - thumb), 4, thumb));
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ViewerPeer(this);

    private static List<Rect> Shapes(char character, Rect cell)
    {
        var shapes = new List<Rect>();
        _ = BlockGlyphs.TryShapes(character, cell, shapes, out _);
        return shapes;
    }

    private (double CellWidth, double CellHeight, Typeface Typeface, double Dpi) Metrics()
    {
        double size = AppSettings.Current.TerminalFontSize;
        var typeface = new Typeface(new FontFamily(AppSettings.Current.TerminalFont), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var sample = new FormattedText("0", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, Brushes.Gray, dpi);
        return (Math.Ceiling(sample.WidthIncludingTrailingWhitespace), Math.Ceiling(sample.Height), typeface, dpi);
    }

    private int VisibleLines()
    {
        (_, double height, _, _) = Metrics();
        return Math.Max(1, (int)(ActualHeight / Math.Max(1, height)));
    }

    private void Scroll(int lines)
    {
        if (_lines.Count == 0)
        {
            return;
        }

        int index = 0;
        for (int i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Offset <= _top)
            {
                index = i;
            }
        }

        int target = Math.Clamp(index + lines, 0, _lines.Count - 1);
        _ = GoToAsync(_lines[target].Offset);
    }

    private async Task GoToAsync(long offset)
    {
        if (_source is null)
        {
            return;
        }

        _top = Math.Clamp(offset, 0, Math.Max(0, _source.Length));
        if (_top < _start || _top >= _start + _count)
        {
            await LoadAsync(_top).ConfigureAwait(true);
        }

        Rebuild();
    }

    private async Task GoToEndAsync()
    {
        if (_source is null)
        {
            return;
        }

        long start = Math.Max(0, _source.Length - Piece);
        await LoadAsync(start).ConfigureAwait(true);
        long lineStart = ViewerText.LineStart(_buffer.AsSpan(0, _count), start + _count, _encoding);
        _top = Math.Max(start, lineStart);
        Rebuild();
        if (_lines.Count > 0)
        {
            // A file that ends with a line end has no line after it: End shows
            // the last line with text, not the empty place past it.
            _top = _lines[^1].Offset;
            InvalidateVisual();
            RaiseStatus();
        }
    }

    private async Task LoadAsync(long offset)
    {
        if (_source is null)
        {
            return;
        }

        _stop ??= new CancellationTokenSource();
        _start = Math.Clamp(offset, 0, Math.Max(0, _source.Length));
        try
        {
            int want = (int)Math.Min(Piece, Math.Max(0, _source.Length - _start));
            int total = 0;
            while (total < want)
            {
                int read = await _source.ReadAsync(
                    _start + total,
                    _buffer.AsMemory(total, want - total),
                    _stop.Token).ConfigureAwait(true);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            _count = total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Failed?.Invoke($"{_source.Name}: {ex.Message}");
            _count = 0;
        }

        _encoding = ViewerText.Detect(_buffer.AsSpan(0, Math.Min(_count, 64 * 1024)), _source.Name);
        if (!_wrap)
        {
            _wrap = ViewerText.WrapByDefault(_source.Name);
        }
    }

    private void Rebuild()
    {
        if (_source is null || _count == 0)
        {
            _lines = [];
            InvalidateVisual();
            RaiseStatus();
            return;
        }

        _lines = ViewerText.Lines(_buffer.AsSpan(0, _count), _start, _encoding, 0, atEnd: _start + _count >= _source.Length);
        InvalidateVisual();
        RaiseStatus();
    }

    private void RaiseStatus()
    {
        if (_source is null)
        {
            _status = string.Empty;
        }
        else
        {
            _status = ViewerText.Status(_source.Name, _source.Length, ShownEnd(), _encoding, _wrap);
        }

        StatusChanged?.Invoke();
    }

    private sealed class ViewerPeer(FileViewer owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        public bool IsReadOnly => true;

        public string Value
        {
            get
            {
                var text = new System.Text.StringBuilder();
                foreach (string line in ((FileViewer)Owner).VisibleText())
                {
                    if (text.Length > 0)
                    {
                        text.Append('\n');
                    }

                    text.Append(line.TrimEnd());
                }

                return text.ToString();
            }
        }

        public void SetValue(string value)
        {
        }

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);
    }

    private long ShownEnd()
    {
        if (_source is null || _lines.Count == 0)
        {
            return _top;
        }

        int first = 0;
        while (first < _lines.Count && _lines[first].Offset + _lines[first].Bytes <= _top)
        {
            first++;
        }

        if (first >= _lines.Count)
        {
            return _top;
        }

        int last = Math.Min(_lines.Count - 1, first + VisibleLines() - 1);
        return _lines[last].Offset + _lines[last].Bytes;
    }

    private IReadOnlyList<string> VisibleText()
    {
        if (_source is null || _lines.Count == 0)
        {
            return [];
        }

        (double width, double height, _, _) = Metrics();
        int rows = Math.Max(1, (int)(height <= 0 ? 1 : ActualHeight / height));
        int index = 0;
        for (int i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Offset + _lines[i].Bytes <= _top)
            {
                index = i + 1;
            }
        }

        return [.. _lines.Skip(index).Take(rows).Select(line => line.Text)];
    }
}
