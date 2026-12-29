using System.Runtime.CompilerServices;

namespace Ssh.App;

/// <summary>
/// What a file pane shows: its side and folder, its rows, and the state of those rows. A swap hands over a copy.
/// </summary>
internal sealed class PaneContent
{
    public IFileSide Side { get; set; } = null!;

    public string Folder { get; set; } = string.Empty;

    public IFileSide? BuiltSide { get; set; }

    // Replaced whole on each read: one reset for the list, not a notice per row (50,000 entries, PLAN.md 7.1).
    public FileRowList Every { get; set; } = new([]);

    /// <summary>The rows shown: <see cref="Every"/> itself, or what fits the filter.</summary>
    public FileRowList Rows { get; set; } = new([]);

    /// <summary>Marked rows the filter hides: not selected, and marks again when shown.</summary>
    public HashSet<FilePane.FileRow> Resting { get; set; } = [];

    /// <summary>
    /// The keyboard's row while hidden and the list has not had the keyboard since. <see cref="Cursor"/> stands in,
    /// null when nothing fits.
    /// </summary>
    public FilePane.FileRow? HiddenCursor { get; set; }

    public FilePane.FileRow? Cursor { get; set; }

    public bool Marking { get; set; }

    /// <summary>The last selection change came with Ctrl or Shift, so even one selected row is a mark (PLAN.md 7.1).</summary>
    public bool Picked { get; set; }

    /// <summary>The counted folders; a count still running goes on for the pane that gets it.</summary>
    public FolderSizes Sizes { get; set; } = new();

    public FileSort Sort { get; set; } = FileSort.Name;

    public bool Descending { get; set; }

    public FileSort BuiltSort { get; set; } = FileSort.Name;

    public bool BuiltDescending { get; set; }

    /// <summary>So a cut column stays as wide in the other pane.</summary>
    public Dictionary<string, double> Widths { get; set; } = [];

    public FolderWatcher? Watcher { get; set; }

    /// <summary>The pane the watcher reports to: it changes when the panes swap.</summary>
    public StrongBox<FilePane>? WatchedBy { get; set; }

    /// <summary>
    /// A swap hands each pane its own copy: the first pane's focus clears its hidden cursor while the second still
    /// remembers its row.
    /// </summary>
    internal PaneContent Copy() => (PaneContent)MemberwiseClone();
}
