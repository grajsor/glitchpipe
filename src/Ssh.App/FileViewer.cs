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
/// The app's own viewer (PLAN.md 7.1). It draws the file around the top row in the terminal's font on device-pixel
/// cells, with its own box and block characters.
/// </summary>
public sealed class FileViewer : FrameworkElement, IDisposable
{
    private const int Piece = 2 * ViewerText.LookBack;

    private IViewSource? _source;
    private long _length;
    private byte[] _buffer = new byte[Piece];

    /// <summary>Reads are swapped in only when whole, so a failed one keeps what is shown.</summary>
    private byte[] _spare = new byte[Piece];

    /// <summary>Why the last read failed. It is shown until a read succeeds.</summary>
    private string? _failure;

    /// <summary>One read at a time per source: showing and copying take turns. New for each file.</summary>
    private SemaphoreSlim _turn = new(1);
    private int _count;
    private long _start;
    private long _top;
    private int _left;
    private bool _wrap;
    private ViewerEncoding _encoding = ViewerEncoding.Utf8;

    /// <summary>True once the encoding was read from the file's start or chosen by the user.</summary>
    private bool _encodingKnown;
    private IReadOnlyList<ViewerLine> _lines = [];
    private string _status = string.Empty;
    private CancellationTokenSource? _stop;
    private bool _loading;

    /// <summary>What was asked for during a read. It is done after the read.</summary>
    private Wish? _wish;

    private enum Where
    {
        /// <summary>Where the text is.</summary>
        Here,
        Home,
        End,
        Place,

        /// <summary>The current find, if off screen.</summary>
        Find,
    }

    /// <summary>Go there, then this many rows on.</summary>
    private readonly record struct Wish(Where To, long Offset = 0, int Rows = 0);

    // Each open has a new generation, and code of an older one does nothing once its file, read or tab has moved on.
    private int _generation;

    /// <summary>In file bytes, so a scroll or another wrap keeps the selection.</summary>
    private long? _anchor;
    private long? _caret;
    private bool _selecting;

    /// <summary>Wheel turn not yet worth a row.</summary>
    private int _wheel;
    private readonly System.Windows.Threading.DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly System.Windows.Controls.MenuItem _copyItem = new() { Header = "_Copy", InputGestureText = "Ctrl+C" };
    private readonly System.Windows.Controls.MenuItem _selectAllItem = new() { Header = "Select _All", InputGestureText = "Ctrl+A" };

    /// <summary>A copy is read and put on the clipboard whole, hence the limit.</summary>
    private const long CopyMost = 10L * 1024 * 1024;
    private Copying? _copying;

    private sealed record Copying(long From, long To, ViewerEncoding Encoding);

    private (long Start, int Count, long First, ViewerEncoding Encoding, int Wrap, bool AtEnd)? _linesFor;

    private (string Font, double Size, double Dpi, double Width, double Height, Typeface Typeface)? _metrics;

    public FileViewer()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        _copyItem.Click += (_, _) => Copy();
        _selectAllItem.Click += (_, _) => SelectAll();
        var menu = new System.Windows.Controls.ContextMenu();
        _ = menu.Items.Add(_copyItem);
        _ = menu.Items.Add(_selectAllItem);
        menu.Opened += (_, _) =>
        {
            _copyItem.IsEnabled = HasSelection;
            _selectAllItem.IsEnabled = _length > 0;
        };
        ContextMenu = menu;
        _dragTimer.Tick += (_, _) => DragOn(Mouse.GetPosition(this));
        _findTimer.Tick += (_, _) => ShowSearching();
        // Weak: a viewer is never disposed, only closed, so the app-wide palette would keep every viewer alive.
        PropertyChangedEventManager.AddHandler(Palette.Current, OnPaletteChanged, string.Empty);
    }

    // OnRender draws by hand, so a brush's new colour needs a repaint.
    private void OnPaletteChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    /// <summary>Room for the scroll bar that lies over the viewer.</summary>
    public double RightInset { get; set; }

    /// <summary>The file's size in bytes, as of the open or the last time it was asked.</summary>
    public long Length => _length;

    public long Top => _top;

    /// <summary>Bytes covered by the rows on screen.</summary>
    public long ShownBytes => Math.Max(0, ShownEnd() - _top);

    public bool HasSelection => Selection is not null;

    private (long From, long To)? Selection =>
        _anchor is { } a && _caret is { } c && a != c ? (Math.Min(a, c), Math.Max(a, c)) : null;

    /// <summary>Selects the whole file, also what is not read yet.</summary>
    public void SelectAll()
    {
        _anchor = 0;
        _caret = _length;
        InvalidateVisual();
    }

    /// <summary>Does nothing when nothing is selected.</summary>
    public void Copy() => _ = CopyAsync();

    /// <summary>
    /// Unloaded bytes are read from the open file, never its path: a rotated log has another file there. A newer copy
    /// takes over.
    /// </summary>
    private async Task CopyAsync()
    {
        if (_source is not { } source || _stop is not { } stop || Selection is not var (from, to))
        {
            return;
        }

        var copy = new Copying(from, to, _encoding);
        if (_copying == copy)
        {
            return; // a held Ctrl+C
        }

        _copying = null;
        if (from >= _start && to <= _start + _count)
        {
            PutOnClipboard(_buffer.AsSpan((int)(from - _start), (int)(to - from)), copy);
            return;
        }

        if (to - from > CopyMost)
        {
            Said?.Invoke($"too big to copy · {CopyMost / (1024 * 1024)} MB at most", "Warn");
            return;
        }

        Said?.Invoke($"copying {FileText.Size(to - from)} …", "Dim");
        _copying = copy;
        CancellationToken token = stop.Token;
        byte[] bytes = new byte[to - from];
        int count = 0;
        try
        {
            for (int read = 1; read > 0 && count < bytes.Length; count += read)
            {
                Memory<byte> rest = bytes.AsMemory(count, Math.Min(bytes.Length - count, ViewerText.LookBack));
                long at = from + count;
                read = await InTurnAsync(() => source.ReadAsync(at, rest, token), token).ConfigureAwait(true);
                if (!ReferenceEquals(_copying, copy))
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            // Closed, or whatever a dying connection throws.
            if (ReferenceEquals(_copying, copy))
            {
                _copying = null;
                Fail(source, ex);
                Said?.Invoke($"nothing was copied · {source.Name}: {FileWords.Reason(ex.Message)}", "Bad");
            }

            return;
        }

        _copying = null;
        PutOnClipboard(bytes.AsSpan(0, count), copy);
    }

    private void PutOnClipboard(ReadOnlySpan<byte> bytes, Copying copy)
    {
        int mark = copy.From == 0 ? ViewerText.MarkLength(bytes, copy.Encoding) : 0;
        string text = ViewerText.Selected(bytes[mark..], copy.Encoding);
        if (text.Length == 0)
        {
            Said?.Invoke("nothing was copied · there is no text there now", "Warn");
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // The selection stays for another try.
            Said?.Invoke("another program holds the clipboard · nothing was copied", "Warn");
            return;
        }

        Said?.Invoke($"copied {FileText.Size(bytes.Length)}", "Dim");
    }

    /// <summary>Shows the file from the row that holds <paramref name="offset"/> (the scroll bar).</summary>
    public void GoTo(long offset) => Go(new Wish(Where.Place, Math.Clamp(offset, 0, Math.Max(0, _length - 1))));

    /// <param name="find">For the current find: a third of the rows go above it, and it is brought into sight
    /// sideways.</param>
    private async Task ShowPlaceAsync(long offset, bool find, int generation)
    {
        // Nothing is read for a place in the loaded part with a screen of rows below, so a drag follows the pointer at
        // once. A line of megabytes is read anew every 16 KB.
        int above = find ? Rows() / 3 : 0;
        long end = _start + _count;
        bool loaded = _count > 0 && offset >= _start && offset < end &&
            (end >= _length || offset < end - (48 * 1024) || _lines.Count - IndexAt(offset) >= Rows()) &&
            (offset - _start >= 16 * 1024 || _start == 0);
        if (loaded && _start > 0 && offset - _start < ViewerText.LookBack && IndexAt(offset) < above)
        {
            loaded = false; // long rows: too few of them before the find
        }

        if (!loaded)
        {
            await LoadWindowAsync(offset, generation).ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }
        }

        if ((offset < _start || offset >= _start + _count) && (find || HasFailed))
        {
            return; // that part of the file could not be read: the text stays
        }

        _top = offset;
        Rebuild();
        if (_lines.Count == 0)
        {
            return;
        }

        int index = Math.Max(0, IndexAtTop() - above);
        if (_start + _count >= _length)
        {
            // Never further than End scrolls.
            index = Math.Min(index, Math.Max(0, _lines.Count - Rows()));
        }

        _top = _lines[index].Offset;
        Rebuild();
        if (find)
        {
            FindInSight();
        }
    }

    private void ClearSelection()
    {
        _anchor = null;
        _caret = null;
        EndDrag();
    }

    private void EndDrag()
    {
        _selecting = false;
        _dragTimer.Stop();
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }
    }

    /// <summary>The character edge in the file that is nearest to this point.</summary>
    private long? Hit(Point point)
    {
        (double cellWidth, double cellHeight, _, _, _) = Metrics();
        if (_lines.Count == 0 || cellWidth <= 0 || cellHeight <= 0 || !RowsAreLoaded(out _))
        {
            return null;
        }

        int row = (int)Math.Clamp(Math.Floor(point.Y / cellHeight), 0, Rows() - 1);
        ViewerLine line = _lines[Math.Min(IndexAtTop() + row, _lines.Count - 1)];
        double cell = (point.X / cellWidth) + (_wrap ? 0 : _left);
        (List<int> byteAt, List<int> cellAt) = ViewerText.Columns(BytesOf(line), line, _encoding);
        int near = 0;
        for (int at = 1; at < cellAt.Count; at++)
        {
            // The first of two at one cell wins: a line's end is before its line ending.
            if (Math.Abs(cellAt[at] - cell) < Math.Abs(cellAt[near] - cell))
            {
                near = at;
            }
        }

        return line.Offset + byteAt[near];
    }

    private ReadOnlySpan<byte> BytesOf(ViewerLine line) => _buffer.AsSpan((int)(line.Offset - _start), line.Bytes);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _ = Focus();
        if (Hit(e.GetPosition(this)) is not { } at)
        {
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0 || _anchor is null)
        {
            _anchor = at;
        }

        _caret = at;
        _selecting = CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_selecting)
        {
            Point point = e.GetPosition(this);
            SelectTo(point);
            _dragTimer.IsEnabled = point.X < 0 || point.X > ActualWidth - RightInset || point.Y < 0 || point.Y > ActualHeight;
        }
    }

    private void SelectTo(Point point)
    {
        if (Hit(point) is { } at && at != _caret)
        {
            _caret = at;
            InvalidateVisual();
        }
    }

    /// <summary>The text scrolls while the pointer is past an edge, faster the farther out.</summary>
    private void DragOn(Point point)
    {
        if (!_selecting)
        {
            _dragTimer.Stop();
            return;
        }

        double cellHeight = Metrics().CellHeight;
        double past = point.Y < 0 ? point.Y : Math.Max(0, point.Y - ActualHeight);
        if (past != 0 && !_loading)
        {
            int rows = Math.Clamp((int)(Math.Abs(past) / cellHeight) + 1, 1, 10);
            if (past > 0 && _start + _count >= _length)
            {
                // The last line stays at the bottom.
                rows = Math.Clamp(_lines.Count - Rows() - IndexAtTop(), 0, rows);
            }

            Queue(Math.Sign(past) * rows);
        }

        int aside = _wrap ? 0 : point.X < 0 ? -2 : point.X > ActualWidth - RightInset ? 2 : 0;
        if (aside < 0 || (aside > 0 && _left + Columns() < LongestShown()))
        {
            _left = Math.Max(0, _left + aside);
            InvalidateVisual();
        }

        SelectTo(point);
    }

    private int LongestShown() =>
        _lines.Skip(IndexAtTop()).Take(Rows()).Select(line => line.Text.Length).DefaultIfEmpty(0).Max();

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag();
    }

    /// <summary>Something else took the mouse: the button release never comes.</summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndDrag();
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

            bool seen = FindIsSeen();
            _wrap = value;
            _left = 0;
            Rebuild();
            if (seen && !_loading)
            {
                ShowFind(); // not while the text is going elsewhere
            }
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
            _encodingKnown = true;
            ClearSelection();
            Rebuild();
            FindAgain();
        }
    }

    public string? SourceName => _source?.Name;

    /// <summary>Why it cannot be read (<see cref="HasFailed"/>), else where the text is.</summary>
    public string StatusText => _failure ?? _status;

    public event Action? StatusChanged;

    /// <summary>The last read failed.</summary>
    public bool HasFailed => _failure is not null;

    /// <summary>A copy's outcome: text and colour name.</summary>
    public event Action<string, string>? Said;

    public void FontChanged() => Rebuild();

    public async Task OpenAsync(IViewSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Close();
        int generation = ++_generation;
        _source = source;
        _length = source.Length;
        _stop = new CancellationTokenSource();
        _turn = new SemaphoreSlim(1);
        _wrap = ViewerText.WrapByDefault(source.Name);
        _encoding = ViewerEncoding.Utf8;
        _encodingKnown = false;
        _top = 0;
        _left = 0;
        _count = 0;
        _start = 0;
        _loading = true;
        try
        {
            await LoadWindowAsync(0, generation).ConfigureAwait(true);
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
        if (_wish is { } wish)
        {
            await GoAsync(wish).ConfigureAwait(true);
        }

        if (generation == _generation)
        {
            FindAgain(); // text typed during the open, before the encoding was known; runs after the keys
        }
    }

    public void Dispose() => Close();

    public void Close()
    {
        _generation++;

        // Not Cancel: it would run the waiting code here, which may ask or close.
        _ = _stop?.CancelAsync();
        _stop = null;
        EndFind();
        Task[] reading = [.. _findReads];
        IViewSource? old = _source;
        _source = null;
        if (old is not null)
        {
            // Closing waits for the server; a stalled link must not hold the window.
            _ = Task.Run(async () =>
            {
                // A search reads on the source's channel, so it ends first. Its own code sees how it ended.
                await Task.WhenAll(reading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                try
                {
                    old.Dispose();
                }
                catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or InvalidOperationException or IOException)
                {
                    // Already gone with the connection.
                }
            });
        }

        if (_loading)
        {
            _spare = new byte[Piece]; // a read that is still on its way writes into the old one
        }

        _length = 0;
        _count = 0;
        _failure = null;
        _start = 0;
        _top = 0;
        _left = 0;
        _lines = [];
        _linesFor = null;
        _status = string.Empty;
        _wish = null;
        _copying = null;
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

        if (modifiers == ModifierKeys.Control && e.Key == Key.A)
        {
            SelectAll();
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

        // Three rows a notch. Touchpads send parts of a notch, which add up.
        const int RowDelta = Mouse.MouseWheelDeltaForOneLine / 3;
        _wheel += e.Delta;
        int rows = _wheel / RowDelta;
        _wheel -= rows * RowDelta;
        if (rows != 0)
        {
            Queue(-rows);
        }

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
        Brush current = (Brush)(TryFindResource("Acc") ?? Brushes.Transparent);
        Brush currentText = (Brush)(TryFindResource("Bg") ?? Brushes.Black);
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
                // Never cut a surrogate pair: half draws as a box.
                text = text[..(columns + (char.IsLowSurrogate(text[columns]) ? 1 : 0))];
            }

            List<Rect>? marked = null;
            if (Selection is var (from, to) && from < line.Offset + line.Bytes && to > line.Offset && RowsAreLoaded(out _))
            {
                (int first, int last) = SelectedCells(line, from, to);
                int shift = _wrap ? 0 : _left;
                first = Math.Max(0, first - shift);
                last -= shift;
                if (last > first)
                {
                    Rect rect = new(first * cellWidth, y, (last - first) * cellWidth, cellHeight);
                    drawingContext.DrawRectangle(selection, null, rect);
                    (marked ??= []).Add(rect);
                }
            }

            foreach (Rect rect in Cells(_finds, index + row, y, columns, cellWidth, cellHeight))
            {
                drawingContext.DrawRectangle(selection, null, rect);
                (marked ??= []).Add(rect);
            }

            DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, foreground, drawingContext);
            if (redrawSelection && marked is not null)
            {
                // High contrast: redraw selected text in SelFg.
                var clip = new GeometryGroup { FillRule = FillRule.Nonzero };
                foreach (Rect rect in marked)
                {
                    clip.Children.Add(new RectangleGeometry(rect));
                }

                drawingContext.PushClip(clip);
                DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, selectedText, drawingContext);
                drawingContext.Pop();
            }

            foreach (Rect rect in Cells(_currentFind, index + row, y, columns, cellWidth, cellHeight))
            {
                if (Palette.Current.IsHighContrast)
                {
                    // Colours may not differ here: the current find is outlined, others are filled.
                    drawingContext.DrawRectangle(foreground, null, rect);
                    drawingContext.DrawRectangle(currentText, null, new Rect(rect.X + (1 / dpi), rect.Y + (1 / dpi), Math.Max(0, rect.Width - (2 / dpi)), Math.Max(0, rect.Height - (2 / dpi))));
                    drawingContext.PushClip(new RectangleGeometry(rect));
                    DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, foreground, drawingContext);
                    drawingContext.Pop();
                    continue;
                }

                drawingContext.DrawRectangle(current, null, rect);
                drawingContext.PushClip(new RectangleGeometry(rect));
                DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, currentText, drawingContext);
                drawingContext.Pop();
            }

            y += cellHeight;
        }

        DrawTicks(drawingContext, dpi);
    }

    /// <summary>A selected empty line shows one cell.</summary>
    private (int First, int Last) SelectedCells(ViewerLine line, long from, long to)
    {
        (List<int> byteAt, List<int> cellAt) = ViewerText.Columns(BytesOf(line), line, _encoding);
        int first = from < line.Offset ? 0 : cellAt[Math.Max(0, byteAt.FindLastIndex(at => line.Offset + at <= from))];
        int last = to >= line.Offset + line.Bytes ? Math.Max(line.Text.Length, 1) : cellAt[byteAt.FindIndex(at => line.Offset + at >= to)];
        return (first, last);
    }

    /// <summary>One row's finds on screen, cut to what is visible.</summary>
    private IEnumerable<Rect> Cells(List<(int Row, int From, int To)> finds, int row, double y, int columns, double cellWidth, double cellHeight)
    {
        int at = FirstWhere(finds, find => find.Row >= row);
        for (; at < finds.Count && finds[at].Row == row; at++)
        {
            int from = finds[at].From;
            int to = finds[at].To;
            if (!_wrap)
            {
                from = Math.Max(0, from - _left);
                to = Math.Min(columns, to - _left);
            }

            if (to > from)
            {
                yield return new Rect(from * cellWidth, y, (to - from) * cellWidth, cellHeight);
            }
        }
    }

    /// <summary>Marks where the counted finds are, under the transparent scroll bar. At most one per pixel row.</summary>
    private void DrawTicks(DrawingContext drawing, double dpi)
    {
        if (_total is not > 0 || _length <= 0 || RightInset < 10)
        {
            return;
        }

        Brush brush = (Brush)(TryFindResource("Warn") ?? Brushes.Transparent);
        double tall = Math.Max(1, Math.Round(2 * dpi)) / dpi;
        double rows = Math.Floor(Math.Max(0, ActualHeight - tall) * dpi);
        double last = -1;
        foreach (ViewerMatch find in _counted)
        {
            double at = Math.Min(rows, Math.Floor(ActualHeight * dpi * find.Offset / _length));
            if (at > last)
            {
                last = at;
                drawing.DrawRectangle(brush, null, new Rect(ActualWidth - 10, at / dpi, 9, tall));
            }
        }
    }

    /// <summary>
    /// Every character has its own cell, as in a terminal, or it would drift off the box shapes' grid. The font's
    /// characters go out as one glyph run: a text run per character took ~250 ms a page at 100 columns. Block shapes,
    /// surrogate pairs and characters the font lacks are drawn one by one.
    /// </summary>
    private void DrawRow(string text, ViewerLine line, int row, double y, double cellWidth, double cellHeight, Typeface typeface, double size, double dpi, Brush foreground, DrawingContext drawingContext)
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

            if (character is ' ' or '\uFE0F' || char.IsLowSurrogate(character))
            {
                continue; // U+FE0F asks for the emoji's colours; drawn, it is a box
            }

            string? marks = line.Marks?.FirstOrDefault(mark => mark.Cell == at + (_wrap ? 0 : _left)).Text;
            if (marks is not null && char.IsLetter(character))
            {
                // Draw as one character: fonts have é but seldom join e and its accent, or Hangul letters.
                string one = (character + marks).Normalize();
                character = one[0];
                marks = one.Length > 1 ? one[1..] : null;
            }

            if (marks is null && BlockGlyphs.Draws(character))
            {
                DrawCell(character, at, row, cellWidth, cellHeight, dpi, foreground, drawingContext);
                continue;
            }

            if (indices is not null && marks is null && !char.IsHighSurrogate(character) &&
                glyphs!.CharacterToGlyphMap.TryGetValue(character, out ushort glyph))
            {
                indices[at] = glyph;
                last = at;
                continue;
            }

            string single = char.IsHighSurrogate(character) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])
                ? text.Substring(at, 2)
                : character.ToString();
            double cells = (at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]) ? 2 : 1) * cellWidth;
            if (marks is null && single.Length == 1 && OtherGlyph(character, typeface, size, dpi) is var (font, em, other))
            {
                // Centred: another font's character is seldom as wide as the cells.
                double wide = font.AdvanceWidths[other] * em;
                var middle = new Point((at * cellWidth) + Math.Max(0, (cells - wide) / 2), Baseline(y));
                drawingContext.DrawGlyphRun(foreground, new GlyphRun(font, 0, false, em, (float)dpi, [other], middle, [wide], null, null, null, null, null, null));
                continue;
            }

            drawingContext.DrawText(Glyph(single + marks, typeface, size, foreground, dpi), new Point(at * cellWidth, y));
        }

        // The baseline FormattedText would use, to line up with text drawn per character, on a whole device pixel, or
        // the row blurs.
        double Baseline(double top) =>
            Math.Round((top + Glyph("M", typeface, size, foreground, dpi).Baseline) * dpi) / dpi;

        if (last < 0 || glyphs is null || indices is null || advances is null)
        {
            return;
        }

        var run = new GlyphRun(
            glyphs,
            0,
            false,
            size,
            (float)dpi,
            indices[..(last + 1)],
            new Point(0, Baseline(y)),
            advances[..(last + 1)],
            null,
            null,
            null,
            null,
            null,
            null);
        drawingContext.DrawGlyphRun(foreground, run);
    }

    /// <summary>Null for a composite font.</summary>
    private GlyphTypeface? GlyphsOf(Typeface typeface)
    {
        // The family names the font: a change of the font, size or DPI makes a new Typeface.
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
        // Shapes are computed in device pixels, where they are whole numbers at any scale.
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

    private readonly Dictionary<(string Text, Brush Brush), FormattedText> _glyphs = [];
    private readonly Dictionary<int, (GlyphTypeface Font, double Em)?> _otherFonts = [];
    private (string Font, double Size, double Dpi) _glyphsFor;

    /// <summary>Cached until font, size or scale changes.</summary>
    private FormattedText Glyph(string text, Typeface typeface, double size, Brush foreground, double dpi)
    {
        KeepGlyphsFor(size, dpi);
        if (!_glyphs.TryGetValue((text, foreground), out FormattedText? glyph))
        {
            glyph = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, foreground, dpi);
            _glyphs[(text, foreground)] = glyph;
        }

        return glyph;
    }

    private void KeepGlyphsFor(double size, double dpi)
    {
        var key = (AppSettings.Current.TerminalFont, size, dpi);
        if (key != _glyphsFor || _glyphs.Count > 4096)
        {
            _glyphs.Clear();
            _otherFonts.Clear();
            _glyphsFor = key;
        }
    }

    /// <summary>
    /// The glyph in Windows' fallback font, asked for once per 256 characters: a text each made a page of Chinese take
    /// half a second. Null: only a text can draw it.
    /// </summary>
    private (GlyphTypeface Font, double Em, ushort Glyph)? OtherGlyph(char character, Typeface typeface, double size, double dpi)
    {
        KeepGlyphsFor(size, dpi);
        if (!_otherFonts.TryGetValue(character >> 8, out (GlyphTypeface Font, double Em)? other))
        {
            var drawing = new DrawingGroup();
            using (DrawingContext context = drawing.Open())
            {
                context.DrawText(Glyph(character.ToString(), typeface, size, Brushes.Black, dpi), default);
            }

            Drawing? inner = drawing;
            while (inner is DrawingGroup group)
            {
                inner = group.Children.FirstOrDefault();
            }

            other = inner is GlyphRunDrawing { GlyphRun: { } run } ? (run.GlyphTypeface, run.FontRenderingEmSize) : null;
            _otherFonts[character >> 8] = other;
        }

        return other is var (font, em) && font.CharacterToGlyphMap.TryGetValue(character, out ushort glyph) ? (font, em, glyph) : null;
    }

    /// <summary>Moves so many rows on; int.MinValue is the file's start, int.MaxValue its end.</summary>
    private void Queue(int rows) => Go(rows switch
    {
        int.MinValue => new Wish(Where.Home),
        int.MaxValue => new Wish(Where.End),
        _ => new Wish(Where.Here, Rows: rows),
    });

    /// <summary>Now, or after the running read. Meanwhile rows add up and a new place replaces what waited.</summary>
    private void Go(Wish wish)
    {
        if (_source is null)
        {
            return;
        }

        if (_loading)
        {
            _wish = wish.To == Where.Here && _wish is { } waiting ? waiting with { Rows = waiting.Rows + wish.Rows } : wish;
            return;
        }

        _ = GoAsync(wish);
    }

    /// <summary>A newer file may be open after any await: never read its source or move its buffer or top for the old one.</summary>
    private async Task GoAsync(Wish wish)
    {
        int generation = _generation;
        _loading = true;
        try
        {
            for (Wish? next = wish; next is { } now && generation == _generation; next = _wish)
            {
                _wish = null;
                await GoThereAsync(now, generation).ConfigureAwait(true);
                if (generation == _generation && now.Rows != 0)
                {
                    await MoveRowsAsync(now.Rows, generation).ConfigureAwait(true);
                }
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = false;
            }
        }
    }

    private async Task GoThereAsync(Wish wish, int generation)
    {
        switch (wish.To)
        {
            case Where.Home:
                if (_start > 0 || _count == 0)
                {
                    await LoadWindowAsync(0, generation).ConfigureAwait(true);
                }

                if (generation == _generation && _start == 0)
                {
                    _top = 0;
                    Rebuild();
                }

                break;
            case Where.End:
                // The length may be unavailable (lost connection); the loaded end still shows.
                if (await LengthNowAsync(generation).ConfigureAwait(true) is { } length)
                {
                    SetLength(length);
                    await LoadWindowAsync(_length, generation).ConfigureAwait(true);
                }

                if (generation == _generation && _start + _count >= _length)
                {
                    Rebuild();
                    _top = _lines.Count == 0 ? 0 : _lines[Math.Max(0, _lines.Count - Rows())].Offset;
                    Rebuild();
                }

                break;
            case Where.Place:
                await ShowPlaceAsync(wish.Offset, find: false, generation).ConfigureAwait(true);
                break;
            case Where.Find when FindIsSeen():
                FindInSight();
                InvalidateVisual();
                break;
            case Where.Find when _find is { } find:
                await ShowPlaceAsync(find.Offset, find: true, generation).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>Goes on part by part: rows that add up during a load (a held PgDn) can exceed one part.</summary>
    private async Task MoveRowsAsync(int rows, int generation)
    {
        await EnsureWindowAsync(_top, generation).ConfigureAwait(true);
        if (generation != _generation)
        {
            return;
        }

        Rebuild();
        long from = _top;
        int index = IndexAtTop() + rows;
        bool more = true;

        // Home, End or the scroll bar cuts a long move short.
        while (more && _wish is null or { To: Where.Here } &&
            _lines.Count > 0 && ((index < 0 && _start > 0) || (index >= _lines.Count && _start + _count < _length)))
        {
            int edge = index < 0 ? 0 : _lines.Count - 1;
            int left = index - edge;
            (long first, long end) = (_lines[0].Offset, _start + _count);
            _top = _lines[edge].Offset;
            await LoadWindowAsync(_top, generation).ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }

            Rebuild();
            index = IndexAtTop() + left;
            more = _lines.Count > 0 && (left < 0 ? _lines[0].Offset < first : _start + _count > end);
        }

        if (_lines.Count > 0)
        {
            // If nothing more came or reads fail, keep a screenful.
            int last = more && !HasFailed ? _lines.Count - 1 : Math.Max(IndexAt(from), _lines.Count - Rows());
            _top = _lines[Math.Clamp(index, 0, last)].Offset;
            await EnsureWindowAsync(_top, generation).ConfigureAwait(true);
            if (generation == _generation)
            {
                Rebuild();
            }
        }
    }

    private void Rebuild()
    {
        if (_source is null || _count == 0)
        {
            _lines = [];
            _linesFor = null;
            FindInWindow();
            InvalidateVisual();
            RaiseStatus();
            return;
        }

        // Skip the line the window begins inside, if it ends before the wanted row. A line longer than the window is
        // shown from the window's start, never skipped to its end.
        int before = (int)Math.Clamp(_top - _start, 0, _count);
        int skip = ViewerText.PartialLineLength(_buffer.AsSpan(0, before), _start, _encoding);
        if (skip == before && before >= ViewerText.LookBack)
        {
            // All of it up to the wanted row began earlier. It is shown too, never skipped, or one could not scroll up
            // into it.
            skip = ViewerText.PartialLineLength([], _start, _encoding);
        }

        long first = _start + skip;

        int wrap = _wrap ? Columns() : 0;
        bool atEnd = _start + _count >= _length;
        if (_linesFor is { } built &&
            built.Start == _start && built.Count == _count && built.First == first && built.Encoding == _encoding &&
            built.Wrap == wrap && built.AtEnd == atEnd)
        {
            // The move only changed _top, so nothing is decoded again.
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
        _linesFor = (_start, _count, first, _encoding, wrap, atEnd);
        FindInWindow();
        InvalidateVisual();
        RaiseStatus();
    }

    private void RaiseStatus()
    {
        _status = _source is null
            ? string.Empty
            : ViewerText.Status(_source.Name, _length, ShownEnd(), _encoding, _wrap, _source is HeldViewSource { IsWhole: false });
        StatusChanged?.Invoke();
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

    private int IndexAtTop() => IndexAt(_top);

    /// <summary>The loaded row that holds this offset, or the nearest one.</summary>
    private int IndexAt(long offset)
    {
        for (int i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Offset + _lines[i].Bytes > offset)
            {
                return i;
            }
        }

        return Math.Max(0, _lines.Count - 1);
    }

    /// <summary>Does nothing if another file is open.</summary>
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
            // A long unwrapped line never fills two screens: do not reread the same window at every step.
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
        // Retries only when the file proves shorter.
        for (int tries = 0; tries < 3 && _source is not null; tries++)
        {
            (long start, int wanted) = ViewerText.Window(Math.Clamp(top, 0, _length), _length);
            (int read, bool failed) = await ReadAsync(start, wanted).ConfigureAwait(true);
            if (generation != _generation || failed)
            {
                // A closed file's read must not overwrite the newer window. A failed read keeps the old text and its
                // reason (PLAN.md 7.1).
                return;
            }

            if (read < wanted)
            {
                // The file shrank, or never had its stated size (some of /sys).
                if (await LengthNowAsync(generation).ConfigureAwait(true) is not { } length)
                {
                    return;
                }

                SetLength(read > 0 || start == 0 ? start + read : Math.Min(start, length));
                if (start > 0 && start + read < top && (tries < 2 || read == 0))
                {
                    continue; // around its end as it is now
                }
            }

            (_buffer, _spare) = (_spare, _buffer);
            _failure = null;
            _start = start;
            _count = read;
            _linesFor = null; // the same place can hold something else by now
            if (!_encodingKnown && start == 0 && read > 0)
            {
                _encodingKnown = true;
                _encoding = ViewerText.Detect(_buffer.AsSpan(0, Math.Min(_count, ViewerText.LookBack)), _source.Name);
            }

            return;
        }
    }

    /// <summary>Null when unavailable (already reported) or when another file is open.</summary>
    private async Task<long?> LengthNowAsync(int generation)
    {
        if (_source is not { } source || _stop is not { } stop)
        {
            return null;
        }

        try
        {
            long length = await InTurnAsync(() => source.LengthNowAsync(stop.Token), stop.Token).ConfigureAwait(true);
            return generation == _generation ? length : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            Fail(source, ex);
            return null;
        }
    }

    private void Fail(IViewSource source, Exception why)
    {
        if (source == _source)
        {
            _failure = $"{source.Name}: {FileWords.Reason(why.Message)}";
            RaiseStatus();
        }
    }

    private async Task<T> InTurnAsync<T>(Func<Task<T>> ask, CancellationToken stop)
    {
        SemaphoreSlim turn = _turn;
        await turn.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            return await ask().ConfigureAwait(false);
        }
        finally
        {
            _ = turn.Release();
        }
    }

    private void SetLength(long length)
    {
        if (length == _length)
        {
            return;
        }

        _length = length;
        _top = Math.Min(_top, length);
        _findFrom = Math.Min(_findFrom, length);
        if (_find is { } find && find.Offset + find.Bytes > length)
        {
            _find = null; // it was in what is gone
            PlaceCurrentFind();
            FindChanged?.Invoke(string.Empty, false);
        }

        _anchor = _anchor is { } anchor ? Math.Min(anchor, length) : null;
        _caret = _caret is { } caret ? Math.Min(caret, length) : null;

        // The finds were counted in the file as it was.
        EndCount();
        if (_find is not null)
        {
            CountFinds();
        }
    }

    /// <summary>Reads into <see cref="_spare"/>. The caller swaps it in if the read was whole and still wanted.</summary>
    private async Task<(int Read, bool Failed)> ReadAsync(long offset, int wanted)
    {
        IViewSource? source = _source;
        CancellationTokenSource? stop = _stop;
        if (source is null || stop is null || wanted <= 0)
        {
            return (0, false);
        }

        int total = 0;
        Memory<byte> into = _spare.AsMemory(0, wanted);
        try
        {
            // One turn: a copy's reads in between would throw away the server's read-ahead.
            _ = await InTurnAsync(
                async () =>
                {
                    int read = 1;
                    for (; read > 0 && total < into.Length; total += read)
                    {
                        read = await source.ReadAsync(offset + total, into[total..], stop.Token).ConfigureAwait(false);
                    }

                    return total;
                },
                stop.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The viewer or the tab closed, so the read was cancelled and did not fail.
            return (total, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            // A lost connection throws SSH.NET's own exception. What is on screen stays, and the status line says why.
            Fail(source, ex);
            return (total, true);
        }

        return (total, false);
    }

    // ------------------------------------------------------------- find

    /// <summary>What is searched for. When empty, nothing is.</summary>
    private string _findText = string.Empty;
    private bool _findCase;

    /// <summary>Typing searches from here: the top row as the bar opened, then the last find stepped to.</summary>
    private long _findFrom;

    /// <summary>The current find, as a position in the file, so a scroll, wrap or resize keeps it.</summary>
    private ViewerMatch? _find;

    /// <summary>The finds in the loaded rows (those of <see cref="_linesFor"/>), and their places as row, first and last cell.</summary>
    private readonly List<ViewerMatch> _loadedFinds = [];
    private readonly List<(int Row, int From, int To)> _finds = [];
    private readonly List<(int Row, int From, int To)> _currentFind = [];

    /// <summary>The running search for the next find, or null.</summary>
    private Search? _search;

    /// <summary>The finds counted so far from the file's start. Lock it while the count runs; a new list is a new count.</summary>
    private List<ViewerMatch> _counted = [];
    private CancellationTokenSource? _countStop;
    private bool _countStarted;

    /// <summary>The number of finds: null until all are counted, -1 past <see cref="ViewerFind.CountMost"/>.</summary>
    private int? _total;

    /// <summary>Running search and count reads; the source is disposed after them.</summary>
    private readonly List<Task> _findReads = [];

    private readonly System.Windows.Threading.DispatcherTimer _findTimer = new();

    private sealed class Search(bool forward) : IDisposable
    {
        private long _read;

        public CancellationTokenSource Stop { get; } = new();

        public bool Forward { get; } = forward;

        /// <summary>Bytes read so far, written by the reading thread.</summary>
        public long Read
        {
            get => Interlocked.Read(ref _read);
            set => Interlocked.Exchange(ref _read, value);
        }

        public void Dispose() => Stop.Dispose();
    }

    /// <summary>The result's words, and whether they are bad news (PLAN.md 7.1).</summary>
    public event Action<string, bool>? FindChanged;

    /// <summary>True while searching for the next find, not while counting them all.</summary>
    public bool IsFinding => _search is not null;

    public void BeginFind() => _findFrom = _lines.Count > 0 ? _lines[IndexAtTop()].Offset : _top;

    /// <summary>Empty text clears the finds.</summary>
    public void Find(string text, bool matchCase)
    {
        ArgumentNullException.ThrowIfNull(text);
        EndSearch();
        EndCount();
        _find = null;
        _findText = _source is null ? string.Empty : text;
        _findCase = matchCase;
        FindInWindow();
        InvalidateVisual();
        if (_findText.Length == 0)
        {
            FindChanged?.Invoke(string.Empty, false);
            return;
        }

        _ = SearchAsync(_findFrom, forward: true, step: false);
    }

    /// <summary>The next find down the file, or up it.</summary>
    public void FindStep(bool forward)
    {
        if (_findText.Length == 0 || _source is null)
        {
            return;
        }

        if (_search is { } running)
        {
            if (running.Forward == forward)
            {
                return; // a held Enter: the answer is on its way
            }

            EndSearch();
        }

        long from = _find is { } find ? find.Offset + (forward ? 1 : 0) : _findFrom;
        _ = SearchAsync(from, forward, step: true);
    }

    /// <summary>Stops the search for the next find; the current one stays.</summary>
    public void StopFind()
    {
        if (_search is not null)
        {
            EndSearch();
            FindChanged?.Invoke("stopped", false);
        }
    }

    /// <summary>The find bar closed: the finds, the ticks and the result go, the text stays where it is.</summary>
    public void EndFind()
    {
        if (_findText.Length > 0)
        {
            Find(string.Empty, _findCase);
        }
    }

    /// <summary>Searches again, for a new encoding or a newly read file.</summary>
    private void FindAgain()
    {
        if (_findText.Length > 0)
        {
            Find(_findText, _findCase);
        }
    }

    private void EndSearch()
    {
        _findTimer.Stop();
        _ = _search?.Stop.CancelAsync();
        _search = null;
    }

    private void EndCount()
    {
        _ = _countStop?.CancelAsync();
        _countStop = null;
        _counted = [];
        _countStarted = false;
        _total = null;
    }

    private async Task SearchAsync(long from, bool forward, bool step)
    {
        if (_source is not { } source)
        {
            return;
        }

        if (KnownFind(from, forward) is { } known)
        {
            Found(known, step);
            return;
        }

        using var search = new Search(forward);
        _search = search;
        _findTimer.Interval = TimeSpan.FromMilliseconds(300);
        _findTimer.Start();
        (long length, ViewerEncoding encoding, string text, bool matchCase) = (_length, _encoding, _findText, _findCase);
        CancellationToken stop = search.Stop.Token;
        ViewerMatch? match = null;
        bool failed = false;
        try
        {
            match = await ReadForFindAsync(source, stream =>
                ViewerFind.NextAsync(stream, length, encoding, text, matchCase, from, forward, read => search.Read = read, stop)).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Stopped, or whatever a dying connection throws.
            failed = true;
        }

        if (search != _search)
        {
            return; // stopped, or outdated by a newer text, encoding or file
        }

        EndSearch();
        if (failed)
        {
            FindChanged?.Invoke("find failed", true);
        }
        else if (match is { } found)
        {
            Found(found, step);
        }
        else
        {
            _find = null;
            PlaceCurrentFind();
            InvalidateVisual();
            FindChanged?.Invoke("no match", true);
        }
    }

    /// <summary>Reads on its own stream, off the window's thread.</summary>
    private async Task<T> ReadForFindAsync<T>(IViewSource source, Func<Stream, Task<T>> read)
    {
        Task<T> reading = Task.Run(async () =>
        {
            Stream stream = source.OpenForFind();
            try
            {
                return await read(stream).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    stream.Dispose();
                }
                catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or InvalidOperationException or IOException)
                {
                    // The connection is gone, and the stream with it: the answer stands.
                }
            }
        });
        _findReads.Add(reading);
        try
        {
            return await reading.ConfigureAwait(true);
        }
        finally
        {
            _ = _findReads.Remove(reading);
        }
    }

    /// <summary>The next find if no reading is needed: from the count or the loaded part.</summary>
    private ViewerMatch? KnownFind(long from, bool forward)
    {
        lock (_counted)
        {
            // The count has no gaps, so no other find lies before its last. A full count wraps around.
            int at = FirstWhere(_counted, find => find.Offset >= from);
            if (forward ? at < _counted.Count : at > 0 && (at < _counted.Count || _total > 0))
            {
                return _counted[forward ? at : at - 1];
            }

            if (_total > 0)
            {
                return _counted[forward ? 0 : ^1];
            }
        }

        // A character cut by the window shows as U+FFFD here, not in the file.
        if (!RowsAreLoaded(out long first) || _findText.Contains('\uFFFD', StringComparison.Ordinal))
        {
            return null;
        }

        long end = _start + _count;
        int next = FirstWhere(_loadedFinds, find => find.Offset >= from);
        if (forward)
        {
            return from >= first && next < _loadedFinds.Count ? _loadedFinds[next] : null;
        }

        // A find that the window's end cuts is not in the list.
        bool whole = end >= _length ? from <= end : from <= end - (4L * _findText.Length);
        return whole && next > 0 ? _loadedFinds[next - 1] : null;
    }

    private void Found(ViewerMatch find, bool step)
    {
        _find = find;
        if (step)
        {
            _findFrom = find.Offset;
        }

        PlaceCurrentFind();
        InvalidateVisual();
        ShowFindResult();
        CountFinds();
        ShowFind();
    }

    private void CountFinds()
    {
        if (!_countStarted && _length <= ViewerFind.CountLimit)
        {
            _countStarted = true;
            _ = CountAsync();
        }
    }

    private async Task CountAsync()
    {
        if (_source is not { } source)
        {
            return;
        }

        using var stop = new CancellationTokenSource();
        _countStop = stop;
        List<ViewerMatch> counted = _counted;
        (long length, ViewerEncoding encoding, string text, bool matchCase) = (_length, _encoding, _findText, _findCase);
        CancellationToken token = stop.Token;
        bool all;
        try
        {
            all = await ReadForFindAsync(source, stream =>
                ViewerFind.CountAsync(stream, length, encoding, text, matchCase, counted, token)).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Stopped, or the connection is gone: the result stays `found at`.
            if (_countStop == stop)
            {
                _countStop = null;
            }

            return;
        }

        if (_countStop != stop)
        {
            return; // another text, encoding or file by now
        }

        _countStop = null;
        _total = all ? counted.Count : -1;
        InvalidateVisual();
        if (_search is null && _find is not null)
        {
            ShowFindResult();
        }
    }

    private void ShowSearching()
    {
        _findTimer.Interval = TimeSpan.FromMilliseconds(200);
        if (_search is { } search)
        {
            FindChanged?.Invoke($"searching · {FileText.Size(Math.Min(search.Read, _length))} of {FileText.Size(_length)}", false);
        }
    }

    private void ShowFindResult()
    {
        if (_find is not { } find)
        {
            return;
        }

        if (_total < 0)
        {
            FindChanged?.Invoke($"more than {Number(ViewerFind.CountMost)}", false);
            return;
        }

        int at = _total > 0 ? FirstWhere(_counted, counted => counted.Offset >= find.Offset) : -1;
        FindChanged?.Invoke(
            at >= 0 && at < _counted.Count && _counted[at] == find
                ? $"{Number(at + 1)} of {Number(_counted.Count)}"
                : $"found at {(find.Offset * 100 / Math.Max(1, _length)).ToString(CultureInfo.InvariantCulture)} %",
            false);
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>False between a read and the rebuild.</summary>
    private bool RowsAreLoaded(out long first)
    {
        first = _linesFor?.First ?? 0;
        return _linesFor is { } built && built.Start == _start && built.Count == _count && built.Encoding == _encoding;
    }

    private void FindInWindow()
    {
        _loadedFinds.Clear();
        _finds.Clear();
        if (_findText.Length > 0 && RowsAreLoaded(out long first))
        {
            ViewerFind.In(_buffer.AsSpan((int)(first - _start), (int)(_start + _count - first)), first, _encoding, _findText, _findCase, _loadedFinds);
            Place(_loadedFinds, _finds);
        }

        PlaceCurrentFind();
    }

    private void PlaceCurrentFind()
    {
        _currentFind.Clear();
        if (_find is { } find && RowsAreLoaded(out _))
        {
            Place([find], _currentFind);
        }
    }

    /// <summary>A wrapped find continues on the next row; touching or overlapping finds merge.</summary>
    private void Place(List<ViewerMatch> finds, List<(int Row, int From, int To)> into)
    {
        int first = 0;
        for (int row = finds.Count == 0 ? _lines.Count : IndexAt(finds[0].Offset); row < _lines.Count && first < finds.Count; row++)
        {
            ViewerLine line = _lines[row];
            long end = line.Offset + line.Bytes;
            while (first < finds.Count && finds[first].Offset + finds[first].Bytes <= line.Offset)
            {
                first++;
            }

            if (first == finds.Count || finds[first].Offset >= end)
            {
                continue;
            }

            (List<int> byteAt, List<int> cellAt) = ViewerText.Columns(BytesOf(line), line, _encoding);

            // A find that starts or ends inside a character (before its accent) covers all of it.
            int Cell(long offset, bool last)
            {
                int at = byteAt.BinarySearch((int)(Math.Clamp(offset, line.Offset, end) - line.Offset));
                return cellAt[at >= 0 ? at : last ? ~at : ~at - 1];
            }

            (int from, int to) = (0, 0);
            for (int at = first; at < finds.Count && finds[at].Offset < end; at++)
            {
                (int left, int right) = (Cell(finds[at].Offset, last: false), Cell(finds[at].Offset + finds[at].Bytes, last: true));
                if (left > to && to > from)
                {
                    into.Add((row, from, to));
                    from = left;
                }
                else if (to == from)
                {
                    from = left;
                }

                to = right;
            }

            if (to > from)
            {
                into.Add((row, from, to));
            }
        }
    }

    /// <summary>The current find is on screen, whole unless it is too long for that.</summary>
    private bool FindIsSeen()
    {
        int top = IndexAtTop();
        int bottom = top + Rows();
        return _currentFind.Count > 0 && _currentFind[0].Row >= top && _currentFind[0].Row < bottom &&
            (_currentFind[^1].Row < bottom || _currentFind.Count > Rows() - (Rows() / 3));
    }

    /// <summary>Moves there only if it is off screen.</summary>
    private void ShowFind()
    {
        if (_find is not null)
        {
            Go(new Wish(Where.Find));
        }
    }

    /// <summary>With wrap off, moves the text sideways until the current find is in sight.</summary>
    private void FindInSight()
    {
        if (_wrap || _currentFind.Count == 0)
        {
            return;
        }

        int columns = Columns();
        (_, int from, int to) = _currentFind[0];
        to = Math.Min(to, from + columns); // one wider than the screen shows its start
        if (from < _left || to > _left + columns)
        {
            _left = to <= columns ? 0 : Math.Max(from - (columns / 3), to - columns);
        }
    }

    /// <summary>The index of the first item that is reached, or the count when none is.</summary>
    private static int FirstWhere<T>(List<T> sorted, Func<T, bool> reached)
    {
        (int low, int high) = (0, sorted.Count);
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (reached(sorted[middle]))
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        return low;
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
            text.Add(ViewerText.Shown(_lines[index + row], _wrap ? 0 : _left, _wrap ? int.MaxValue : columns).TrimEnd());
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
