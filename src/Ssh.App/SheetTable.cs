using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>
/// A session in the import's or the export's table (PLAN.md 4.3, 4.4): its tick, its columns, and what there is to
/// say about it on a second line under them (<c>SheetRowItem</c> in Theme.xaml).
/// </summary>
internal abstract class SheetRow(SavedSession session) : INotifyPropertyChanged
{
    private bool _selected;
    private IReadOnlyList<string> _does = [];
    private IReadOnlyList<string> _notes = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public SavedSession Session { get; } = session;

    public string Name => Session.Name;

    public string Folder => Session.Folder;

    public string HostName => Session.Host;

    public int Port => Session.Port;

    public string User => Session.UserDisplay;

    public string Auth => Session.AuthDisplay;

    /// <summary>A refused row cannot be ticked; its line is in <c>Bad</c>.</summary>
    public virtual bool CanSelect => true;

    public virtual bool IsRefused => false;

    /// <summary>What to be careful about, in <c>Warn</c>, before the <see cref="Notes"/>.</summary>
    public string Does => string.Join(" · ", _does);

    /// <summary>The rest of the line, with the dot between the two.</summary>
    public string Notes => (_does.Count > 0 && _notes.Count > 0 ? " · " : string.Empty) + string.Join(" · ", _notes);

    /// <summary>The whole line, for a screen reader; empty: no second line.</summary>
    public string Line => Does + Notes;

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected != value)
            {
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
    }

    public void Say(IReadOnlyList<string> does, IReadOnlyList<string> notes)
    {
        string before = Line;
        (_does, _notes) = (does, notes);
        if (Line != before)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }
}

internal static class SheetTable
{
    /// <summary>The header's box: on when all <paramref name="rows"/> are ticked, off when none is, else neither.</summary>
    public static bool? StateOf(IReadOnlyCollection<SheetRow> rows)
    {
        int ticked = rows.Count(row => row.Selected);
        return ticked == 0 ? false : ticked == rows.Count ? true : null;
    }

    /// <summary>
    /// The rows Space ticks or unticks, all as the first: the focused one and the selected ones, when a row has the
    /// keyboard (a box that has it takes Space itself), without those that cannot be ticked. Empty for any other key.
    /// </summary>
    public static IReadOnlyList<SheetRow> RowsForSpace(ListView list, KeyEventArgs e) =>
        e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && e.OriginalSource is ListViewItem { Content: SheetRow focused }
            ? [.. list.SelectedItems.OfType<SheetRow>().Prepend(focused).Distinct().Where(row => row.CanSelect)]
            : [];
}
