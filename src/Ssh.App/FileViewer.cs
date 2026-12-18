using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The app's own viewer (PLAN.md 7.1): a window of the file around the top
/// row, drawn in the terminal's font on device-pixel cells, with the box and
/// block characters drawn by the app.
/// </summary>
public sealed class FileViewer : FrameworkElement, IDisposable
{
    private const int Piece = 2 * ViewerText.LookBack;

    private IViewSource? _source;
    private long _length;
    private byte[] _buffer = new byte[Piece];

    /// <summary>Reads land here and swap in only whole: a failed read keeps what is shown (review F052).</summary>
    private byte[] _spare = new byte[Piece];

    /// <summary>The last read failed: its reason stays on the line until a read succeeds.</summary>
    private bool _failed;
    private int _count;
    private long _start;
    private long _top;
    private int _left;
    private bool _wrap;
    private ViewerEncoding _encoding = ViewerEncoding.Utf8;
    private IReadOnlyList<ViewerLine> _lines = [];
    private string _status = string.Empty;
    private CancellationTokenSource? _stop;
    private bool _loading;
    private int _pendingRows;

    // Home/End pressed while loading wait here as their own state: adding them
    // to _pendingRows wrapped int.MinValue + -1 into int.MaxValue (vetting
    // G-11).
    private bool _pendingHome;
    private bool _pendingEnd;

    // Each open has a generation: a continuation of an older one does nothing
    // once its file, its read or the tab has moved on (vetting G-2).
    private int _generation;
    private (long Row, int Column)? _anchor;
    private (long Row, int Column)? _caret;
    private bool _selecting;
    private readonly System.Windows.Controls.MenuItem _copyItem = new() { Header = "Copy" };

    /// <summary>The window, encoding, wrap width and end the current lines were made for (vetting G-5).</summary>
    private (long Start, int Count, ViewerEncoding Encoding, int Wrap, bool AtEnd)? _linesFor;

    /// <summary>The cell metrics of one font, size and DPI (vetting G-5).</summary>
    private (string Font, double Size, double Dpi, double Width, double Height, Typeface Typeface)? _metrics;

    public FileViewer()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        _copyItem.Click += (_, _) => Copy();
        var menu = new System.Windows.Controls.ContextMenu();
        _ = menu.Items.Add(_copyItem);
        menu.Opened += (_, _) => _copyItem.IsEnabled = HasSelection;
        ContextMenu = menu;
        // Weak: a viewer is closed with Close(), never disposed, so a plain
        // subscription to the app-wide palette would keep every viewer alive.
        PropertyChangedEventManager.AddHandler(Palette.Current, OnPaletteChanged, string.Empty);
    }

    // OnRender reads the Bg brush itself; a bound brush's colour change does
    // not repaint a manual drawing, so the palette change asks for one.
    private void OnPaletteChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    /// <summary>Kept free at the right edge for the scroll bar that lies over the viewer.</summary>
    public double RightInset { get; set; }

    /// <summary>The file's size in bytes, as it was at open.</summary>
    public long Length => _length;

    /// <summary>The byte offset of the first row shown.</summary>
    public long Top => _top;

    /// <summary>How many bytes the rows on screen cover.</summary>
    public long ShownBytes => Math.Max(0, ShownEnd() - _top);

    public bool HasSelection => _anchor is { } a && _caret is { } c && a != c;

    /// <summary>The selected text: lines joined with CR LF, a wrapped line as one line.</summary>
    public string SelectedText() =>
        _anchor is { } a && _caret is { } c ? ViewerText.Selected(_lines, a, c) : string.Empty;

    /// <summary>Copies the selection; nothing selected copies nothing.</summary>
    public void Copy()
    {
        string text = SelectedText();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another program holds the clipboard; the selection stays for another try.
        }
    }

    /// <summary>Shows the file from the row that holds <paramref name="offset"/> (the scroll bar).</summary>
    public void GoTo(long offset)
    {
        if (_source is null)
        {
            return;
        }

        offset = Math.Clamp(offset, 0, Math.Max(0, _length - 1));
        if (_loading)
        {
            _pendingGoTo = offset; // a drag outruns the reads: only the latest place counts
            return;
        }

        _ = GoToAsync(offset);
    }

    private long? _pendingGoTo;

    private async Task GoToAsync(long offset)
    {
        int generation = _generation;
        _loading = true;
        try
        {
            while (true)
            {
                // Inside the loaded part, with room below, nothing is read: a
                // drag within it follows the pointer at once.
                bool loaded = _count > 0 && offset >= _start &&
                    (offset < _start + _count - (16 * 1024) || _start + _count >= _length) &&
                    (offset - _start >= 16 * 1024 || _start == 0);
                if (!loaded)
                {
                    await LoadWindowAsync(offset, generation).ConfigureAwait(true);
                }

                if (generation != _generation)
                {
                    return;
                }

                // Shown after every step, not only when the drag rests.
                _top = offset;
                Rebuild();
                if (_lines.Count > 0)
                {
                    int index = IndexAtTop();
                    if (_start + _count >= _length)
                    {
                        // Never past the place End goes to: the last line at the bottom.
                        index = Math.Min(index, Math.Max(0, _lines.Count - Rows()));
                    }

                    _top = _lines[index].Offset;
                    InvalidateVisual();
                    RaiseStatus();
                }

                if (_pendingGoTo is { } next)
                {
                    _pendingGoTo = null;
                    offset = next;
                    continue;
                }

                break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or Renci.SshNet.Common.SshException or InvalidOperationException)
        {
            Failed?.Invoke($"{_source?.Name}: {ex.Message}");
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = false;
                _pendingGoTo = null;
            }
        }
    }

    private void ClearSelection()
    {
        _anchor = null;
        _caret = null;
        _selecting = false;
    }

    private (long Row, int Column)? Hit(Point point)
    {
        (double cellWidth, double cellHeight, _, _, _) = Metrics();
        if (_lines.Count == 0 || cellWidth <= 0 || cellHeight <= 0)
        {
            return null;
        }

        int index = Math.Clamp(IndexAtTop() + (int)Math.Floor(point.Y / cellHeight), 0, _lines.Count - 1);
        int column = Math.Max(0, (int)Math.Round(point.X / cellWidth) + (_wrap ? 0 : _left));
        return (_lines[index].Offset, Math.Min(column, _lines[index].Text.Length));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _ = Focus();
        (long Row, int Column)? at = Hit(e.GetPosition(this));
        if (at is null)
        {
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _anchor is not null)
        {
            _caret = at;
        }
        else
        {
            _anchor = at;
            _caret = at;
        }

        _selecting = CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_selecting && Hit(e.GetPosition(this)) is { } at && at != _caret)
        {
            _caret = at;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_selecting)
        {
            _selecting = false;
            ReleaseMouseCapture();
        }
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
            _left = 0;
            ClearSelection();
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
            ClearSelection();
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
        int generation = ++_generation;
        _source = source;
        _length = source.Length;
        _stop = new CancellationTokenSource();
        _wrap = ViewerText.WrapByDefault(source.Name);
        _top = 0;
        _left = 0;
        _count = 0;
        _start = 0;
        _loading = true;
        try
        {
            int head = (int)Math.Min(ViewerText.LookBack, _length);
            int headRead = 0;
            if (head > 0)
            {
                (headRead, bool headFailed) = await ReadAsync(0, head).ConfigureAwait(true);
                if (headFailed)
                {
                    headRead = 0;
                }
            }

            // A newer file may be open by now: its count is not this read's (F6-8).
            if (generation != _generation)
            {
                return;
            }

            (_buffer, _spare) = (_spare, _buffer);
            _count = headRead;

            _encoding = ViewerText.Detect(_buffer.AsSpan(0, Math.Min(_count, ViewerText.LookBack)), source.Name);
            await LoadWindowAsync(0, generation).ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = false;
            }
        }

        if (generation != _generation)
        {
            return;
        }

        Rebuild();
        Focus();
        await DrainPendingMovesAsync().ConfigureAwait(true);
    }

    public void Dispose() => Close();

    public void Close()
    {
        _generation++;
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        IViewSource? old = _source;
        _source = null;
        if (old is not null)
        {
            // The close asks the server and waits for its reply; a stalled link
            // must not hold the window (vetting G-4).
            _ = Task.Run(() =>
            {
                try
                {
                    old.Dispose();
                }
                catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or ObjectDisposedException or IOException)
                {
                    // A source the connection left behind is already gone.
                }
            });
        }

        _length = 0;
        _count = 0;
        _failed = false;
        _start = 0;
        _top = 0;
        _left = 0;
        _lines = [];
        _linesFor = null;
        _status = string.Empty;
        _pendingGoTo = null;
        _pendingHome = false;
        _pendingEnd = false;
        _pendingRows = 0;
        ClearSelection();
        InvalidateVisual();
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (_source is null)
        {
            return false;
        }

        ModifierKeys modifiers = Keyboard.Modifiers;
        if ((modifiers == ModifierKeys.Control && e.Key is Key.C or Key.Insert) ||
            AppSettings.Current.KeyMap.Matches(KeyCommand.Copy, e))
        {
            Copy();
            return true;
        }

        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            return false; // W and E are plain keys; Ctrl+W is not wrap
        }

        switch (e.Key)
        {
            case Key.Up:
                Queue(-1);
                return true;
            case Key.Down:
                Queue(1);
                return true;
            case Key.PageUp:
                Queue(-Math.Max(1, Rows() - 1));
                return true;
            case Key.PageDown:
                Queue(Math.Max(1, Rows() - 1));
                return true;
            case Key.Home:
                Queue(int.MinValue);
                return true;
            case Key.End:
                Queue(int.MaxValue);
                return true;
            case Key.Left:
                if (_wrap)
                {
                    return false;
                }

                _left = Math.Max(0, _left - 8);
                InvalidateVisual();
                RaiseStatus();
                return true;
            case Key.Right:
                if (_wrap)
                {
                    return false;
                }

                _left += 8;
                InvalidateVisual();
                RaiseStatus();
                return true;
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
        Queue(e.Delta > 0 ? -3 : 3);
        e.Handled = true;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_source is not null)
        {
            Rebuild();
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawRectangle((Brush)(TryFindResource("Bg") ?? Brushes.Black), null, new Rect(0, 0, ActualWidth, ActualHeight));
        Brush selection = (Brush)(TryFindResource("TextSel") ?? Brushes.Transparent);
        if (_source is null || _count == 0)
        {
            return;
        }

        (double cellWidth, double cellHeight, Typeface typeface, double dpi, double size) = Metrics();
        if (cellWidth <= 0 || cellHeight <= 0)
        {
            return;
        }

        int rows = Rows();
        int columns = Columns();
        int index = IndexAtTop();
        double y = 0;
        Brush foreground = (Brush)(TryFindResource("Fg") ?? Brushes.Gainsboro);
        Brush selectedText = (Brush)(TryFindResource("SelFg") ?? foreground);
        bool redrawSelection = selectedText is SolidColorBrush selectedBrush &&
            foreground is SolidColorBrush foregroundBrush && selectedBrush.Color != foregroundBrush.Color;
        for (int row = 0; row < rows && index + row < _lines.Count; row++)
        {
            ViewerLine line = _lines[index + row];
            string text = _wrap
                ? line.Text
                : (line.Text.Length > _left ? line.Text[_left..] : string.Empty);
            if (!_wrap && text.Length > columns)
            {
                text = text[..columns];
            }

            Rect? selectedCell = null;
            if (_anchor is { } anchor && _caret is { } caret && anchor != caret)
            {
                ((long Row, int Column) from, (long Row, int Column) to) =
                    anchor.Row < caret.Row || (anchor.Row == caret.Row && anchor.Column <= caret.Column) ? (anchor, caret) : (caret, anchor);
                if (line.Offset >= from.Row && line.Offset <= to.Row)
                {
                    int shift = _wrap ? 0 : _left;
                    int first = (line.Offset == from.Row ? from.Column : 0) - shift;
                    int last = (line.Offset == to.Row ? to.Column : Math.Max(line.Text.Length, 1)) - shift;
                    first = Math.Max(0, first);
                    if (last > first)
                    {
                        Rect rect = new(first * cellWidth, y, (last - first) * cellWidth, cellHeight);
                        drawingContext.DrawRectangle(selection, null, rect);
                        selectedCell = rect;
                    }
                }
            }

            DrawRow(text, row, y, cellWidth, cellHeight, typeface, size, dpi, foreground, drawingContext);
            if (redrawSelection && selectedCell is { } clip)
            {
                // High contrast: the selected glyphs are drawn again in SelFg over the Highlight fill.
                drawingContext.PushClip(new RectangleGeometry(clip));
                DrawRow(text, row, y, cellWidth, cellHeight, typeface, size, dpi, selectedText, drawingContext);
                drawingContext.Pop();
            }

            y += cellHeight;
        }
    }

    /// <summary>
    /// One row. Every character sits in its own cell, as in a terminal: a run
    /// drawn at the font's own advances would drift off the grid the box and
    /// block shapes are on. The characters the font has go out as one glyph
    /// run whose every advance is a cell; one text run per character was
    /// ~250 ms a page on 100-column rows (the 2026-12-14 slow-test findings,
    /// E3). Block shapes, characters the font lacks (drawn with a fallback
    /// font) and surrogate pairs keep their own cell.
    /// </summary>
    private void DrawRow(string text, int row, double y, double cellWidth, double cellHeight, Typeface typeface, double size, double dpi, Brush foreground, DrawingContext drawingContext)
    {
        GlyphTypeface? glyphs = GlyphsOf(typeface);
        ushort[]? indices = null;
        double[]? advances = null;
        int last = -1;
        ushort space = 0;
        if (glyphs is not null)
        {
            _ = glyphs.CharacterToGlyphMap.TryGetValue(' ', out space);
            indices = new ushort[text.Length];
            advances = new double[text.Length];
        }

        for (int at = 0; at < text.Length; at++)
        {
            char character = text[at];
            if (indices is not null && advances is not null)
            {
                indices[at] = space;
                advances[at] = cellWidth;
            }

            if (character == ' ' || char.IsLowSurrogate(character))
            {
                continue;
            }

            if (BlockGlyphs.Draws(character))
            {
                DrawCell(character, at, row, cellWidth, cellHeight, dpi, foreground, drawingContext);
                continue;
            }

            if (indices is not null && !char.IsHighSurrogate(character) &&
                glyphs!.CharacterToGlyphMap.TryGetValue(character, out ushort glyph))
            {
                indices[at] = glyph;
                last = at;
                continue;
            }

            string single = char.IsHighSurrogate(character) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])
                ? text.Substring(at, 2)
                : character.ToString();
            drawingContext.DrawText(Glyph(single, typeface, size, foreground, dpi), new Point(at * cellWidth, y));
        }

        if (last < 0 || glyphs is null || indices is null || advances is null)
        {
            return;
        }

        // On the baseline a FormattedText of the same font puts its text on,
        // so the row sits where the one-run-per-character drawing put it.
        double baseline = Glyph("M", typeface, size, foreground, dpi).Baseline;
        var run = new GlyphRun(
            glyphs,
            0,
            false,
            size,
            (float)dpi,
            indices[..(last + 1)],
            // On a whole device pixel, as text drawn per character was: a
            // baseline between pixels blurred the row.
            new Point(0, Math.Round((y + baseline) * dpi) / dpi),
            advances[..(last + 1)],
            null,
            null,
            null,
            null,
            null,
            null);
        drawingContext.DrawGlyphRun(foreground, run);
    }

    /// <summary>The font's glyphs for <paramref name="typeface"/>, kept per typeface; null when it has none (a composite font).</summary>
    private GlyphTypeface? GlyphsOf(Typeface typeface)
    {
        // Metrics makes a new Typeface each time: the family names the font.
        string family = typeface.FontFamily.Source;
        if (!string.Equals(family, _glyphsTypefaceFor, StringComparison.Ordinal))
        {
            _glyphsTypefaceFor = family;
            _glyphsTypeface = typeface.TryGetGlyphTypeface(out GlyphTypeface found) ? found : null;
        }

        return _glyphsTypeface;
    }

    private string? _glyphsTypefaceFor;
    private GlyphTypeface? _glyphsTypeface;

    protected override AutomationPeer OnCreateAutomationPeer() => new ViewerPeer(this);

    private static void DrawCell(char character, int column, int row, double cellWidth, double cellHeight, double dpi, Brush foreground, DrawingContext drawing)
    {
        // The shapes are worked out in device pixels, where they are whole
        // numbers at any scale, and only then turned into WPF's units.
        int width = Math.Max(1, (int)Math.Round(cellWidth * dpi));
        int height = Math.Max(1, (int)Math.Round(cellHeight * dpi));
        var cell = new Rect(column * width, row * height, width, height);
        var shapes = new List<Rect>();
        if (!BlockGlyphs.TryShapes(character, cell, shapes, out double opacity))
        {
            return;
        }

        Brush brush = opacity < 1 ? new SolidColorBrush(((SolidColorBrush)foreground).Color) { Opacity = opacity } : foreground;
        foreach (Rect shape in shapes)
        {
            drawing.DrawRectangle(brush, null, new Rect(shape.X / dpi, shape.Y / dpi, shape.Width / dpi, shape.Height / dpi));
        }
    }

    private readonly Dictionary<string, FormattedText> _glyphs = [];
    private (string Font, double Size, double Dpi, Brush Brush) _glyphsFor;

    /// <summary>One character as text, kept while the font, size, scale and colour stay.</summary>
    private FormattedText Glyph(string text, Typeface typeface, double size, Brush foreground, double dpi)
    {
        var key = (AppSettings.Current.TerminalFont, size, dpi, foreground);
        if (key != _glyphsFor || _glyphs.Count > 4096)
        {
            _glyphs.Clear();
            _glyphsFor = key;
        }

        if (!_glyphs.TryGetValue(text, out FormattedText? glyph))
        {
            glyph = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, foreground, dpi);
            _glyphs[text] = glyph;
        }

        return glyph;
    }

    private void Queue(int rows)
    {
        if (_loading)
        {
            if (rows == int.MinValue)
            {
                _pendingHome = true;
                _pendingEnd = false;
            }
            else if (rows == int.MaxValue)
            {
                _pendingEnd = true;
                _pendingHome = false;
            }
            else if (!_pendingHome && !_pendingEnd)
            {
                _pendingRows += rows;
            }

            return;
        }

        _ = MoveAsync(rows);
    }

    private async Task MoveAsync(int rows)
    {
        int generation = _generation;
        _loading = true;
        try
        {
            // After every await a newer file may be open: a stale move must not
            // read its source, nor touch the buffer or the top (G-2, F6-8).
            if (rows == int.MinValue)
            {
                _top = 0;
                await EnsureWindowAsync(0, generation).ConfigureAwait(true);
                if (generation != _generation)
                {
                    return;
                }
            }
            else if (rows == int.MaxValue)
            {
                await LoadWindowAsync(_length, generation).ConfigureAwait(true);
                if (generation != _generation)
                {
                    return;
                }

                Rebuild();
                int rowCount = Rows();
                _top = _lines.Count > rowCount ? _lines[_lines.Count - rowCount].Offset : (_lines.Count > 0 ? _lines[0].Offset : 0);
            }
            else
            {
                await EnsureWindowAsync(_top, generation).ConfigureAwait(true);
                if (generation != _generation)
                {
                    return;
                }

                int index = IndexAtTop() + rows;

                // Above the loaded piece (moves queued while a piece loaded add
                // up, as a held PgUp does): go to its first line, load the piece
                // before it and go on with what is left. Without this the move
                // stopped at the piece's first line (2026-12-14: 40 PgUp from
                // past 64 KiB never reached the top).
                while (index < 0 && _start > 0 && _lines.Count > 0)
                {
                    int left = index;
                    long before = _start;
                    _top = _lines[0].Offset;
                    await LoadWindowAsync(_top, generation).ConfigureAwait(true);
                    if (generation != _generation)
                    {
                        return;
                    }

                    Rebuild();
                    index = IndexAtTop() + left;
                    if (_start >= before)
                    {
                        break; // no earlier piece came: stop at the first line
                    }
                }

                if (index >= _lines.Count && _start + _count < _length)
                {
                    await LoadWindowAsync(_start + _count, generation).ConfigureAwait(true);
                    if (generation != _generation)
                    {
                        return;
                    }

                    index = IndexAtTop() + rows;
                }

                if (_lines.Count > 0)
                {
                    index = Math.Clamp(index, 0, _lines.Count - 1);
                    _top = _lines[index].Offset;
                    await EnsureWindowAsync(_top, generation).ConfigureAwait(true);
                    if (generation != _generation)
                    {
                        return;
                    }
                }
            }

            if (generation != _generation)
            {
                return;
            }

            Rebuild();
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = false;
                await DrainPendingMovesAsync().ConfigureAwait(true);
            }
        }
    }

    /// <summary>Runs the keys queued while a read was in flight, once its owner is current.</summary>
    private async Task DrainPendingMovesAsync()
    {
        if (_pendingHome || _pendingEnd)
        {
            bool home = _pendingHome;
            _pendingHome = false;
            _pendingEnd = false;
            _pendingRows = 0;
            await MoveAsync(home ? int.MinValue : int.MaxValue).ConfigureAwait(true);
        }
        else if (_pendingRows != 0)
        {
            int more = _pendingRows;
            _pendingRows = 0;
            await MoveAsync(more).ConfigureAwait(true);
        }
    }

    private void Rebuild()
    {
        if (_source is null || _count == 0)
        {
            _lines = [];
            _linesFor = null;
            InvalidateVisual();
            RaiseStatus();
            return;
        }

        // The line the window starts inside ends before the wanted row, or the
        // rows start where the window does: a line longer than the window is
        // shown from there, never skipped to its end (review F051).
        int before = (int)Math.Clamp(_top - _start, 0, _count);
        int skip = ViewerText.PartialLineLength(_buffer.AsSpan(0, before), _start, _encoding);
        long first = _start + skip;

        int wrap = _wrap ? Columns() : 0;
        bool atEnd = _start + _count >= _length;
        if (_linesFor is { } built &&
            built.Start == _start && built.Count == _count && built.Encoding == _encoding &&
            built.Wrap == wrap && built.AtEnd == atEnd)
        {
            // The same window, encoding and width: a move inside it only moved
            // _top, so the decode is not made again (vetting G-5).
            InvalidateVisual();
            RaiseStatus();
            return;
        }

        _lines = ViewerText.Lines(
            _buffer.AsSpan(Math.Min(skip, _count), _count - Math.Min(skip, _count)),
            first,
            _encoding,
            wrap,
            atEnd);
        _linesFor = (_start, _count, _encoding, wrap, atEnd);
        if (_anchor is { } anchor && _caret is { } caret &&
            (!_lines.Any(row => row.Offset == anchor.Row) || !_lines.Any(row => row.Offset == caret.Row)))
        {
            // The selection's text is no longer in the loaded part of the file.
            ClearSelection();
        }
        InvalidateVisual();
        RaiseStatus();
    }

    private void RaiseStatus()
    {
        _status = _source is null
            ? string.Empty
            : ViewerText.Status(_source.Name, _length, ShownEnd(), _encoding, _wrap);
        if (!_failed)
        {
            StatusChanged?.Invoke();
        }
    }

    private long ShownEnd()
    {
        if (_source is null || _lines.Count == 0)
        {
            return _top;
        }

        int index = IndexAtTop();
        int last = Math.Min(_lines.Count - 1, index + Rows() - 1);
        return _lines[last].Offset + _lines[last].Bytes;
    }

    private int IndexAtTop()
    {
        for (int i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Offset + _lines[i].Bytes > _top)
            {
                return i;
            }
        }

        return Math.Max(0, _lines.Count - 1);
    }

    /// <summary>Loads the window around <paramref name="top"/> when needed, for the caller's file only (F6-8).</summary>
    private async Task EnsureWindowAsync(long top, int generation)
    {
        if (generation != _generation)
        {
            return;
        }

        int rows = Rows();
        bool outside = top < _start || top >= _start + _count;
        bool fewAfter = _lines.Count - IndexAtTop() < Math.Max(1, rows * 2);
        bool nearStart = top - _start < 16 * 1024 && _start > 0;
        bool reachEnd = _start + _count >= _length;
        if (outside || (fewAfter && !reachEnd) || nearStart)
        {
            // The window that would be read is the one loaded: a long line
            // with wrap off never fills two screens, and reading it again at
            // every step showed nothing new (review F098).
            (long wanted, _) = ViewerText.Window(Math.Max(0, top), _length);
            if (!outside && _count > 0 && Math.Clamp(wanted, 0, Math.Max(0, _length)) == _start)
            {
                return;
            }

            await LoadWindowAsync(top, generation).ConfigureAwait(true);
        }
    }

    private async Task LoadWindowAsync(long top, int generation)
    {
        if (_source is null || _stop is null)
        {
            return;
        }

        (long start, int count) = ViewerText.Window(Math.Max(0, top), _length);
        long windowStart = Math.Clamp(start, 0, Math.Max(0, _length));
        (int read, bool failed) = await ReadAsync(windowStart, Math.Min(count, (int)Math.Min(Piece, Math.Max(0, _length - windowStart)))).ConfigureAwait(true);
        if (generation != _generation || failed)
        {
            // A newer file is loading: this read belongs to the one that was
            // closed and must not overwrite its window (G-2/T67-9). A failed
            // read keeps what was read, and the line keeps its reason (PLAN.md 7.1).
            return;
        }

        (_buffer, _spare) = (_spare, _buffer);
        _failed = false;
        _start = windowStart;
        _count = read;
    }

    /// <summary>Reads into <see cref="_spare"/>; the caller swaps it in when the read was whole and still wanted.</summary>
    private async Task<(int Read, bool Failed)> ReadAsync(long offset, int wanted)
    {
        IViewSource? source = _source;
        CancellationTokenSource? stop = _stop;
        if (source is null || stop is null || wanted <= 0)
        {
            return (0, false);
        }

        int total = 0;
        try
        {
            while (total < wanted)
            {
                int read = await source.ReadAsync(
                    offset + total,
                    _spare.AsMemory(total, wanted - total),
                    stop.Token).ConfigureAwait(true);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }
        }
        catch (OperationCanceledException)
        {
            // Esc closed the viewer, or the tab did: a cancelled read is not a
            // failed one (vetting G-2).
            return (total, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or Renci.SshNet.Common.SshException or InvalidOperationException)
        {
            // A dropped connection ends a server read with SSH.NET's own
            // exception; what is on screen stays and the line says why.
            _failed = true;
            Failed?.Invoke($"{source.Name}: {ex.Message}");
            return (total, true);
        }

        return (total, false);
    }

    private (double CellWidth, double CellHeight, Typeface Typeface, double Dpi, double Size) Metrics()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string font = AppSettings.Current.TerminalFont;
        double size = AppSettings.Current.TerminalFontSize;
        if (_metrics is { } cached && cached.Font == font && cached.Size == size && cached.Dpi == dpi)
        {
            return (cached.Width, cached.Height, cached.Typeface, dpi, size);
        }

        var typeface = new Typeface(new FontFamily(font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var sample = new FormattedText("0", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, Brushes.Gray, dpi);
        double width = Math.Ceiling(sample.WidthIncludingTrailingWhitespace * dpi) / dpi;
        double height = Math.Ceiling(sample.Height * dpi) / dpi;
        _metrics = (font, size, dpi, width, height, typeface);
        return (width, height, typeface, dpi, size);
    }

    private int Columns()
    {
        (double width, _, _, _, _) = Metrics();
        return Math.Max(1, (int)Math.Floor(Math.Max(0, ActualWidth - RightInset) / Math.Max(1, width)));
    }

    private int Rows()
    {
        (_, double height, _, _, _) = Metrics();
        return Math.Max(1, (int)Math.Floor(ActualHeight / Math.Max(1, height)));
    }

    private List<string> VisibleText()
    {
        if (_source is null || _lines.Count == 0)
        {
            return [];
        }

        int index = IndexAtTop();
        int columns = Columns();
        List<string> text = [];
        for (int row = 0; row < Rows() && index + row < _lines.Count; row++)
        {
            string line = _lines[index + row].Text;
            if (_wrap)
            {
                text.Add(line.TrimEnd());
                continue;
            }

            string cut = line.Length > _left ? line[_left..] : string.Empty;
            if (cut.Length > columns)
            {
                cut = cut[..columns];
            }

            text.Add(cut.TrimEnd());
        }

        return text;
    }

    private sealed class ViewerPeer(FileViewer owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        public bool IsReadOnly => true;

        public string Value => string.Join('\n', ((FileViewer)Owner).VisibleText());

        public void SetValue(string value)
        {
        }

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);
    }
}
