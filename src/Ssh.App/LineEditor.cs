using System.Globalization;
using System.Text;

namespace Ssh.App;

/// <summary>
/// The command line's editor (PLAN.md 7.1): one thread, one row that scrolls
/// sideways, the history and the keys. <c>show</c> gets the text for the
/// terminal, ANSI and all.
/// </summary>
public sealed class LineEditor(Action<string> show)
{
    private const string Reset = "\u001b[0m";

    private readonly List<string> _history = [];
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _pending = new();
    private string _prompt = "> ";
    private int _promptColour = ColorSchemes.Prompt(ColorScheme.Xterm);
    private int _columns = 80;
    private int _cursor;
    private int _historyIndex;
    private string _draft = string.Empty;
    private bool _busy;

    public string Prompt
    {
        get => _prompt;
        set
        {
            _prompt = FileWords.Visible(value ?? string.Empty);
            Draw();
        }
    }

    /// <summary>The prompt's colour, 0xRRGGBB. The lines already entered keep theirs.</summary>
    public int PromptColour
    {
        get => _promptColour;
        set
        {
            if (_promptColour == value)
            {
                return;
            }

            _promptColour = value;
            if (!_busy)
            {
                Draw(); // a command that runs has no prompt, and perhaps half a line of its own there
            }
        }
    }

    private string Acc => $"\u001b[38;2;{_promptColour >> 16};{(_promptColour >> 8) & 0xFF};{_promptColour & 0xFF}m";

    public int Columns
    {
        get => _columns;
        set
        {
            _columns = Math.Max(1, value);
            Draw();
        }
    }

    public string Line => _line.ToString();

    public int Cursor => _cursor;

    /// <summary>A command runs: no prompt, and the keys are kept for later.</summary>
    public bool Busy
    {
        get => _busy;
        set
        {
            if (_busy == value)
            {
                return;
            }

            _busy = value;
            if (_busy)
            {
                Draw();
                return;
            }

            string pending = _pending.ToString();
            _pending.Clear();
            if (pending.Length > 0)
            {
                Feed(pending);
            }
            else
            {
                Draw();
            }
        }
    }

    public event Action<string>? Entered;

    public event Action? TabPressed;

    /// <summary>Ctrl+C; the argument is true when it dropped a typed line.</summary>
    public event Action<bool>? Interrupted;

    public void Feed(string keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        int i = 0;
        while (i < keys.Length)
        {
            if (_busy)
            {
                // Ctrl+C stops at once; everything else waits.
                int stop = keys.IndexOf('\u0003', i);
                if (stop < 0)
                {
                    _pending.Append(keys[i..]);
                    return;
                }

                if (stop > i)
                {
                    _pending.Append(keys[i..stop]);
                }

                _pending.Clear();
                Interrupted?.Invoke(false);
                i = stop + 1;
                continue;
            }

            char character = keys[i];
            if (character == '\u001b')
            {
                int end = Escape(keys, i);
                if (end < 0)
                {
                    _line.Clear();
                    _cursor = 0;
                    Draw();
                    i++;
                }
                else
                {
                    i = end + 1;
                }

                continue;
            }

            switch (character)
            {
                case '\r' or '\n':
                    i++;
                    Enter();
                    continue;
                case '\t':
                    i++;
                    TabPressed?.Invoke();
                    continue;
                case '\u0003':
                    i++;
                    bool dropped = _line.Length > 0;
                    _line.Clear();
                    _cursor = 0;
                    Interrupted?.Invoke(dropped);
                    Draw();
                    continue;
                case '\u0001':
                    _cursor = 0;
                    i++;
                    Draw();
                    continue;
                case '\u0005':
                    _cursor = _line.Length;
                    i++;
                    Draw();
                    continue;
                case '\u0015':
                    Remove(0, _cursor);
                    _cursor = 0;
                    i++;
                    Draw();
                    continue;
                case '\u000b':
                    Remove(_cursor, _line.Length - _cursor);
                    i++;
                    Draw();
                    continue;
                case '\u0017':
                    DeleteWord();
                    i++;
                    Draw();
                    continue;
                case '\u000c':
                    i++;
                    Clear();
                    continue;
                case '\u007f' or '\b':
                    i++;
                    if (_cursor > 0)
                    {
                        int start = PreviousBoundary(_line.ToString(), _cursor);
                        Remove(start, _cursor - start);
                        _cursor = start;
                    }

                    Draw();
                    continue;
            }

            if (char.IsHighSurrogate(character) && i + 1 < keys.Length && char.IsLowSurrogate(keys[i + 1]))
            {
                Insert(keys.Substring(i, 2));
                i += 2;
                Draw();
                continue;
            }

            if (character >= ' ')
            {
                Insert(character.ToString());
                Draw();
            }

            i++;
        }
    }

    /// <summary>Line breaks become spaces, control characters are dropped; a paste never runs anything.</summary>
    public void Paste(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string flat = text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
        flat = PasteFilter.Filter(flat).Replace("\t", string.Empty, StringComparison.Ordinal);
        Insert(flat);
        Draw();
    }

    /// <summary>
    /// Quoted names at the cursor (<see cref="FileWords.Quote"/>), with a space after
    /// each and one before where a word would touch them. Never read as keys; while a
    /// command runs they go into the line at once, as a paste does.
    /// </summary>
    public void InsertNames(IReadOnlyCollection<string> quoted)
    {
        ArgumentNullException.ThrowIfNull(quoted);
        if (quoted.Count == 0)
        {
            return;
        }

        string before = _cursor > 0 && _line[_cursor - 1] != ' ' ? " " : string.Empty;
        Insert(before + string.Join(' ', quoted) + " ");
        Draw();
    }

    /// <summary>Completion: replaces a range and leaves the cursor after it, before what comes with it in <paramref name="after"/>.</summary>
    public void Replace(int start, int length, string text, string after = "")
    {
        ArgumentNullException.ThrowIfNull(text);
        int safeStart = Math.Clamp(start, 0, _line.Length);
        int safeLength = Math.Clamp(length, 0, _line.Length - safeStart);
        _line.Remove(safeStart, safeLength);
        _line.Insert(safeStart, text + after);
        _cursor = safeStart + text.Length;
        Draw();
    }

    /// <summary>Clears the prompt's row, writes the lines there, and draws the prompt below.</summary>
    public void Print(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var builder = new StringBuilder();
        builder.Append("\r\u001b[K");
        foreach (string line in lines)
        {
            builder.Append(FileWords.Visible(line)).Append("\r\n");
        }

        show(builder.ToString());
        Draw();
    }

    /// <summary>An empty screen and the prompt.</summary>
    public void Clear()
    {
        show("\u001b[2J\u001b[H");
        Draw();
    }

    /// <summary>
    /// The whole escape sequence that starts at <paramref name="i"/>, by its
    /// last character; -1 is an Escape alone.
    /// </summary>
    private int Escape(string keys, int i)
    {
        if (i + 1 >= keys.Length)
        {
            return -1;
        }

        char next = keys[i + 1];
        if (next == '[')
        {
            int end = i + 2;
            while (end < keys.Length && keys[end] >= 0x20 && keys[end] <= 0x3F)
            {
                end++;
            }

            while (end < keys.Length && keys[end] >= 0x20 && keys[end] <= 0x2F)
            {
                end++;
            }

            if (end >= keys.Length)
            {
                return keys.Length - 1;
            }

            Sequence(keys[(i + 2)..end], keys[end]);
            return end;
        }

        if (next == 'O')
        {
            return Math.Min(keys.Length - 1, i + 2);
        }

        if (next is ']' or 'P' or '^' or '_')
        {
            int end = i + 2;
            while (end < keys.Length)
            {
                if (keys[end] == '\a')
                {
                    end++;
                    break;
                }

                if (keys[end] == '\u001b' && end + 1 < keys.Length && keys[end + 1] == '\\')
                {
                    end += 2;
                    break;
                }

                end++;
            }

            return Math.Min(keys.Length - 1, end - 1);
        }

        return next is >= ' ' and <= '~' ? i + 1 : i;
    }

    private void Sequence(string body, char final)
    {
        switch (body, final)
        {
            case ("", 'A'):
                Up();
                return;
            case ("", 'B'):
                Down();
                return;
            case ("", 'C'):
                _cursor = NextBoundary(_line.ToString(), _cursor);
                Draw();
                return;
            case ("", 'D'):
                _cursor = PreviousBoundary(_line.ToString(), _cursor);
                Draw();
                return;
            case ("", 'H'):
                _cursor = 0;
                Draw();
                return;
            case ("", 'F'):
                _cursor = _line.Length;
                Draw();
                return;
            case ("3", '~'):
                if (_cursor < _line.Length)
                {
                    int end = NextBoundary(_line.ToString(), _cursor);
                    Remove(_cursor, end - _cursor);
                }

                Draw();
                return;
        }
    }

    private void Up()
    {
        if (_history.Count == 0)
        {
            return;
        }

        if (_historyIndex == _history.Count)
        {
            _draft = _line.ToString();
        }

        if (_historyIndex > 0)
        {
            _historyIndex--;
            SetLine(_history[_historyIndex]);
        }
    }

    private void Down()
    {
        if (_historyIndex >= _history.Count)
        {
            return;
        }

        _historyIndex++;
        SetLine(_historyIndex == _history.Count ? _draft : _history[_historyIndex]);
    }

    private void SetLine(string text)
    {
        _line.Clear();
        _line.Append(text);
        _cursor = text.Length;
        Draw();
    }

    private void Enter()
    {
        string text = _line.ToString();
        if (text.Length > 0 && (_history.Count == 0 || _history[^1] != text))
        {
            _history.Add(text);
            if (_history.Count > 200)
            {
                _history.RemoveAt(0);
            }
        }

        _historyIndex = _history.Count;
        _draft = string.Empty;
        show("\r\u001b[K" + Acc + VisiblePrompt() + Reset + text + "\r\n");
        _line.Clear();
        _cursor = 0;
        Draw();
        Entered?.Invoke(text);
    }

    private void Insert(string text)
    {
        _line.Insert(_cursor, text);
        _cursor += text.Length;
    }

    private void Remove(int start, int length)
    {
        if (length <= 0)
        {
            return;
        }

        _line.Remove(start, length);
        if (_cursor > start + length)
        {
            _cursor -= length;
        }
        else if (_cursor > start)
        {
            _cursor = start;
        }
    }

    private void DeleteWord()
    {
        int end = _cursor;
        int start = end;
        while (start > 0 && _line[start - 1] == ' ')
        {
            start--;
        }

        while (start > 0 && _line[start - 1] != ' ')
        {
            start--;
        }

        Remove(start, end - start);
    }

    private void Draw()
    {
        if (_busy)
        {
            show("\r\u001b[K");
            return;
        }

        string prompt = VisiblePrompt();
        string line = _line.ToString();
        int available = Math.Max(1, _columns - ViewerText.Cells(prompt));

        // Only the columns that fit are sent: with a long pasted line the rest
        // of it used to be drawn off screen on every key (vetting I-7). The cut
        // counts the cells of grapheme clusters, not UTF-16 units: an accent
        // made of two units is one column (vetting R45-9), a wide character two.
        // The character the caret stands on is always whole in the row, and
        // behind the last one there is a cell for the caret.
        int[] boundaries = Boundaries(line);
        int caret = FirstAtOrAfter(boundaries, _cursor);
        int own = caret < boundaries.Length ? Math.Max(1, CellsAt(line, boundaries, caret)) : 1;
        int first = Back(line, boundaries, caret, available - own);
        int last = first;
        for (int left = available; last < boundaries.Length && (left -= CellsAt(line, boundaries, last)) >= 0;)
        {
            last++;
        }

        int start = first < boundaries.Length ? Math.Min(boundaries[first], _cursor) : _cursor;
        int end = Math.Max(_cursor, last < boundaries.Length ? boundaries[last] : line.Length);

        string visible = line[start..end];
        int before = Math.Clamp(_cursor - start, 0, visible.Length);

        var builder = new StringBuilder(visible.Length * 2 + prompt.Length * 2 + 24);
        builder.Append("\u001b[?7l\r\u001b[K");
        builder.Append(Acc).Append(prompt).Append(Reset).Append(visible);
        builder.Append('\r');
        builder.Append(Acc).Append(prompt).Append(Reset).Append(visible[..before]);
        builder.Append("\u001b[?7h");
        show(builder.ToString());
    }

    private string VisiblePrompt()
    {
        int half = Math.Max(1, _columns / 2);
        if (ViewerText.Cells(_prompt) <= half)
        {
            return _prompt;
        }

        int[] boundaries = StringInfo.ParseCombiningCharacters(_prompt);
        int first = Back(_prompt, boundaries, boundaries.Length, half - 1);
        return first < boundaries.Length ? "…" + _prompt[boundaries[first]..] : "…";
    }

    /// <summary>The cells of the character that starts at a boundary.</summary>
    private static int CellsAt(string text, int[] boundaries, int at) =>
        ViewerText.Cells(text, boundaries[at], at + 1 < boundaries.Length ? boundaries[at + 1] : text.Length);

    /// <summary>The boundary so many cells before another one, or as near to it as whole characters come.</summary>
    private static int Back(string text, int[] boundaries, int from, int cells)
    {
        while (from > 0 && (cells -= CellsAt(text, boundaries, from - 1)) >= 0)
        {
            from--;
        }

        return from;
    }

    /// <summary>The line whose boundaries <see cref="_boundaries"/> holds.</summary>
    private string? _boundariesFor;

    private int[] _boundaries = [0];

    /// <summary>
    /// The line's grapheme boundaries, parsed once per line and searched: every
    /// arrow, Backspace and Delete used to parse the whole line, twice
    /// (vetting I-7).
    /// </summary>
    private int[] Boundaries(string text)
    {
        if (_boundariesFor is null || !string.Equals(_boundariesFor, text, StringComparison.Ordinal))
        {
            _boundariesFor = text;
            _boundaries = text.Length == 0 ? [0] : StringInfo.ParseCombiningCharacters(text);
        }

        return _boundaries;
    }

    /// <summary>The index in <paramref name="boundaries"/> of the first boundary at or after <paramref name="index"/>.</summary>
    private static int FirstAtOrAfter(int[] boundaries, int index)
    {
        int low = 0;
        int high = boundaries.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (boundaries[middle] < index)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private int PreviousBoundary(string text, int index)
    {
        if (index <= 0)
        {
            return 0;
        }

        int[] boundaries = Boundaries(text);
        int at = FirstAtOrAfter(boundaries, index);
        return at == 0 ? 0 : boundaries[at - 1];
    }

    private int NextBoundary(string text, int index)
    {
        int[] boundaries = Boundaries(text);
        int at = FirstAtOrAfter(boundaries, index);
        if (at < boundaries.Length && boundaries[at] == index)
        {
            at++;
        }

        return at < boundaries.Length ? boundaries[at] : text.Length;
    }
}
