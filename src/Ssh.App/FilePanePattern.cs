using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>Marking by pattern, turning the marks around, and Space, which also counts a folder (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>The marking keys the tab runs; they type anywhere but in a list.</summary>
    private static readonly KeyCommand[] PatternCommands =
    [
        KeyCommand.FileMarkPattern,
        KeyCommand.FileUnmarkPattern,
        KeyCommand.FileInvertMarks,
    ];

    private FolderSizes _folderSizes = new();

    /// <summary>A look for unmarked folders is on its way (<see cref="StopUnmarkedCounts"/>).</summary>
    private bool _checkingCounts;

    /// <summary>When the last character of a name to jump to was typed; null when none is.</summary>
    private long? _typedAt;

    /// <summary>What was typed of it so far, as far as a name starts so.</summary>
    private string _typed = string.Empty;

    /// <summary>
    /// The counted sizes of the folder shown. They belong to the rows: a pane that
    /// takes another pane's rows takes this too, and a running count goes on.
    /// </summary>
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

    /// <summary>A counted folder's size has changed.</summary>
    public event Action? FolderCounted;

    /// <summary>Something to say in <c>Warn</c>.</summary>
    public event Action<string>? Warned;

    private void InitPattern()
    {
        FolderSizes = _folderSizes;
        List.PreviewTextInput += (_, e) => e.Handled = JumpTo(e.Text);

        // Any key that goes somewhere ends the name; the marks' arrows are handled before this.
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
    /// Typing jumps to a name as in Windows' own lists: from the top to the first that starts with what was typed, on to
    /// the next with the same letter once more; the name is forgotten twice the double-click time after its last letter.
    /// WPF's own search goes there with Shift as Shift+click does, for a capital letter too, and takes the marks away: this
    /// one goes as an arrow does (PLAN.md 7.1). Not by the language of Windows: in Danish "aa" does not start with "a".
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

    /// <summary>True while a name is being typed to jump to: its Space is part of the name.</summary>
    private bool SpaceTypes(KeyEventArgs e) => e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && NameIsTyped;

    /// <summary>The one selected row was only reached by the arrows or a click: it is no mark.</summary>
    private bool OnlyReached => !_marking && !_picked && List.SelectedItems.Count == 1;

    private bool ShowsDrives => Side is LocalFiles && Folder.Length == 0;

    /// <summary>The keyboard back on the row it was on, the marks as they are.</summary>
    internal void FocusRow()
    {
        FocusList();
        FocusCursor();
    }

    /// <summary>As <see cref="FocusRow"/>, but a list scrolled away from its row stays where it is, and has the keyboard itself.</summary>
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

    /// <summary>
    /// Marks, or unmarks, every row shown that the filter's <c>skip</c> names. A plain pattern is
    /// for folders too here, where a copy leaves them alone. False when there is no such row.
    /// </summary>
    internal bool MarkLeftOut(FileFilter filter, bool mark)
    {
        HashSet<FileRow> fit = [.. _rows.Where(row => !row.IsUp &&
            (!filter.Takes(row.Entry.Name, folder: false) ||
             (row.Entry.Kind == FileKind.Folder && !filter.Takes(row.Entry.Name, folder: true))))];
        if (fit.Count > 0)
        {
            HashSet<FileRow> marks = Marks();
            SetMarks(marks, row => fit.Contains(row) ? mark : marks.Contains(row));
        }

        return fit.Count > 0;
    }

    /// <summary>What was marked is not, and everything else shown is; never <c>..</c>.</summary>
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

    /// <summary>The names marked, those the filter hides too.</summary>
    internal HashSet<string> MarkedNames => [.. Marks().Concat(_resting).Select(row => row.Entry.Name)];

    /// <summary>Marks these names and nothing else, as after they were renamed; the keyboard stays where it is.</summary>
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

    /// <summary>Makes these rows the selection in place of what it was, wherever the keyboard is.</summary>
    private void ReplaceMarks(List<FileRow> now)
    {
        // Cleared first: WPF searches its list for each row that stays selected,
        // 2.8 s for 18,000 of 20,000. The tab hears of the two changes as one.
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

    /// <summary>These rows' sizes added up, a counted folder with what was counted.</summary>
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

    /// <summary>A re-read of the same folder: its new rows get their sizes, a folder that is gone loses its own.</summary>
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
    /// The selection changed: a folder that is not marked any more is not counted on.
    /// Looked at once the change is over, as moving the keyboard and a re-read
    /// clear the selection and put it back.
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
