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
public sealed partial class FileViewer : FrameworkElement, IDisposable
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

    protected override AutomationPeer OnCreateAutomationPeer() => new ViewerPeer(this);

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

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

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
