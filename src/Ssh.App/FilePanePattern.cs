using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>Marking by pattern, inverting the marks, and Space, which also counts a folder (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>The tab runs these keys; outside a list they type as text.</summary>
    private static readonly KeyCommand[] PatternCommands =
    [
        KeyCommand.FileMarkPattern,
        KeyCommand.FileUnmarkPattern,
        KeyCommand.FileInvertMarks,
    ];

    private FolderSizes _folderSizes = new();

    /// <summary>A check is queued (<see cref="StopUnmarkedCounts"/>).</summary>
    private bool _checkingCounts;

    /// <summary>When the last character of a name to jump to was typed; null when none is.</summary>
    private long? _typedAt;

    /// <summary>The characters typed so far that a name starts with.</summary>
    private string _typed = string.Empty;

    /// <summary>The sizes go with the rows to another pane, and a running count goes on.</summary>
    internal FolderSizes FolderSizes
    {
        get => _folderSizes;
        set
        {
            _folderSizes = value;
            value.Changed = OnFolderSize;
            value.Warned = message => Warned?.Invoke(message);
            value.Failed = message => Failed?.Invoke(message);
        }
    }

    public event Action? FolderCounted;

    /// <summary>Something to say in <c>Warn</c>.</summary>
    public event Action<string>? Warned;

    private void InitPattern()
    {
        FolderSizes = _folderSizes;
        List.PreviewTextInput += (_, e) => e.Handled = JumpTo(e.Text);

        // A navigation key ends the typed name, also a marking arrow that is already handled.
        List.AddHandler(
            PreviewKeyDownEvent,
            new KeyEventHandler((_, e) =>
            {
                if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown or
                    Key.Enter or Key.Back)
                {
                    _typedAt = null;
                }
            }),
            handledEventsToo: true);
    }

    /// <summary>
    /// Works as in Windows' lists: it goes to the first name from the top that starts so, or to the next one when a
    /// letter is repeated. The name is forgotten after twice the double-click time. WPF's own search selects as
    /// Shift+click does (for capitals too) and loses the marks; this moves as an arrow does (PLAN.md 7.1). It ignores
    /// Windows' language: in Danish "aa" does not start with "a".
    /// </summary>
    private bool JumpTo(string text)
    {
        if (text.Length == 0 || char.IsControl(text[0]))
        {
            return false;
        }

        bool goesOn = NameIsTyped;
        string before = goesOn ? _typed : string.Empty;
        int from = goesOn && _cursor is not null ? Math.Max(0, IndexOfCursor()) : 0;
        bool again = before.EndsWith(text, StringComparison.InvariantCultureIgnoreCase);
        FileRow? found = null;
        for (int i = 0; i < _rows.Count; i++)
        {
            FileRow row = _rows[(from + i) % _rows.Count];
            if (row.Entry.Name.StartsWith(before + text, StringComparison.InvariantCultureIgnoreCase))
            {
                found = row;
                before += text;
                break;
            }

            if (again && i > 0 && found is null && row.Entry.Name.StartsWith(before, StringComparison.InvariantCultureIgnoreCase))
            {
                found = row;
            }
        }

        if (found is null && !goesOn)
        {
            return false;
        }

        _typed = before;
        _typedAt = Environment.TickCount64;
        if (found is not null)
        {
            _cursor = found;
            _cursorIndex = _rows.IndexOf(found);
            if (!_marking)
            {
                _picked = false;
                _syncing = true;
                try
                {
                    List.SelectRows([found]);
                }
                finally
                {
                    _syncing = false;
                }
            }

            FocusCursor();
            List.StartRangeAt(found);
        }

        return true;
    }

    private bool NameIsTyped => _typedAt is { } at && Environment.TickCount64 - at < 2 * GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    /// <summary>While a name is being typed, Space is part of it.</summary>
    private bool SpaceTypes(KeyEventArgs e) => e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && NameIsTyped;

    /// <summary>A row only reached by arrows or click is no mark.</summary>
    private bool OnlyReached => !_marking && !_picked && List.SelectedItems.Count == 1;

    private bool ShowsDrives => Side is LocalFiles && Folder.Length == 0;

    /// <summary>Returns the keyboard to its row and keeps the marks.</summary>
    internal void FocusRow()
    {
        FocusList();
        FocusCursor();
    }

    /// <summary>As <see cref="FocusRow"/>, but a list scrolled away from its row stays put and takes the keyboard itself.</summary>
    internal void FocusRowInSight()
    {
        if (CursorInSight)
        {
            FocusRow();
        }
        else
        {
            FocusList();
        }
    }

    private bool CursorInSight => _cursor is not null && FindScroller(List) is { } scroller &&
        IndexOfCursor() is int at && at >= scroller.VerticalOffset && at < scroller.VerticalOffset + scroller.ViewportHeight;

    /// <summary>Marks the keyboard's row, or unmarks it, without moving down; a folder it marks is counted.</summary>
    private void ToggleAndCount()
    {
        if (_cursor is not { IsUp: false } row)
        {
            return;
        }

        if (ShowsDrives)
        {
            Warned?.Invoke("a drive cannot be marked");
            return;
        }

        FocusCursor();
        bool reached = OnlyReached;
        bool selected = List.SelectedItems.Contains(row);
        bool mark = reached || !selected;
        _syncing = true;
        try
        {
            if (!mark)
            {
                List.SelectedItems.Remove(row);
            }
            else if (!selected)
            {
                if (reached)
                {
                    List.SelectedItems.Clear();
                }

                List.SelectedItems.Add(row);
            }
            else
            {
                // No change of the selection, but the status is this row's now.
                SelectionChanged?.Invoke(this);
            }
        }
        finally
        {
            _syncing = false;
        }

        _marking = List.SelectedItems.Count > 0;
        if (mark && row.Entry.Kind == FileKind.Folder)
        {
            _folderSizes.Count(Side, Folder, row.Entry.Name);
        }
    }

    /// <summary>False when no row shown fits.</summary>
    internal bool MarkFitting(NameFilter filter, bool mark)
    {
        HashSet<FileRow> fit = [.. _rows.Where(row => !row.IsUp && filter.Fits(row.Entry.Name, row.Entry.Kind == FileKind.Folder))];
        if (fit.Count > 0)
        {
            HashSet<FileRow> marks = Marks();
            SetMarks(marks, row => fit.Contains(row) ? mark : marks.Contains(row));
        }

        return fit.Count > 0;
    }

    /// <summary>Inverts the marks; <c>..</c> is never marked.</summary>
    public void InvertMarks()
    {
        if (ShowsDrives)
        {
            Warned?.Invoke("a drive cannot be marked");
            return;
        }

        HashSet<FileRow> marks = Marks();
        SetMarks(marks, row => !marks.Contains(row));
    }

    /// <summary>Includes the names the filter hides.</summary>
    internal HashSet<string> MarkedNames => [.. Marks().Concat(_resting).Select(row => row.Entry.Name)];

    /// <summary>Used after a rename. The keyboard stays where it is.</summary>
    internal void MarkNames(HashSet<string> names)
    {
        bool Named(FileRow row) => !row.IsUp && names.Contains(row.Entry.Name);
        List<FileRow> now = [.. _rows.Where(Named)];
        _marking = now.Count > 0;
        _picked = false;
        _resting = _filter.IsEmpty ? [] : [.. _every.Where(row => Named(row) && !Fits(row))];
        ReplaceMarks(now);
    }

    private HashSet<FileRow> Marks() =>
        OnlyReached ? [] : [.. List.SelectedItems.OfType<FileRow>().Where(row => !row.IsUp)];

    /// <summary>Changes many marks at once; the keyboard's row stays.</summary>
    private void SetMarks(HashSet<FileRow> before, Func<FileRow, bool> marked)
    {
        FocusCursor();
        List<FileRow> now = [.. _rows.Where(row => !row.IsUp && marked(row))];
        _marking = now.Count > 0;
        if (before.SetEquals(now))
        {
            // Nothing to do, and a row that is only reached stays as it is.
            return;
        }

        ReplaceMarks(now);
    }

    /// <summary>Replaces the selection, wherever the keyboard is.</summary>
    private void ReplaceMarks(List<FileRow> now)
    {
        // Clear first, or WPF searches for each row that stays selected: 2.8 s for 18,000 of 20,000.
        // The tab is told only once.
        _syncing = true;
        _painting = true;
        try
        {
            List.SelectedItems.Clear();
            List.SelectRows(now);
        }
        finally
        {
            _syncing = false;
            _painting = false;
        }

        SelectionChanged?.Invoke(this);
    }

    /// <summary>The total size, using the counted sizes of counted folders.</summary>
    internal long SizeOf(IEnumerable<FileEntry> entries) =>
        FileEntry.TotalSize(entries.Select(entry =>
            entry.Kind == FileKind.Folder && _folderSizes.SizeOf(entry.Name) is { } size ? entry with { Size = size } : entry));

    private void OnFolderSize(string name)
    {
        if (_every.Find(row => !row.IsUp && row.Entry.Name == name) is { } row)
        {
            row.Counted = _folderSizes.SizeOf(name);
        }

        FolderCounted?.Invoke();
    }

    /// <summary>On a reread: new rows get sizes, gone folders lose theirs.</summary>
    private void KeepFolderSizes(List<FileRow> rows)
    {
        HashSet<string> left = [.. _folderSizes.Names];
        if (left.Count == 0)
        {
            return;
        }

        foreach (FileRow row in rows)
        {
            if (!row.IsUp && row.Entry.Kind == FileKind.Folder && left.Remove(row.Entry.Name))
            {
                row.Counted = _folderSizes.SizeOf(row.Entry.Name);
            }
        }

        foreach (string name in left)
        {
            _folderSizes.Drop(name);
        }
    }

    /// <summary>
    /// Stops the counts of unmarked folders. It looks after the change is over, because keyboard moves and rereads
    /// clear and restore the selection.
    /// </summary>
    private void StopUnmarkedCounts()
    {
        if (_checkingCounts || _folderSizes.Unfinished.Count == 0)
        {
            return;
        }

        _checkingCounts = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _checkingCounts = false;

            // A mark the filter hides is still a mark: its count goes on.
            HashSet<string> marked = [.. Selected.Select(entry => entry.Name), .. _resting.Select(row => row.Entry.Name)];
            foreach (string name in _folderSizes.Unfinished)
            {
                if (!marked.Contains(name))
                {
                    _folderSizes.Drop(name);
                }
            }
        });
    }
}
