using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

// The viewer's find.
public sealed partial class FileViewer
{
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
}
