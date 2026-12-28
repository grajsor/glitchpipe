using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// A command as the list shows it. <paramref name="Path"/> is its submenu, and <paramref name="Why"/> says why it
/// cannot run now. Here is false for a command of another kind of tab, which is only found by typing. Below puts it
/// under all others: the user's own commands, and the tab in front.
/// </summary>
public sealed record CommandRow(string Name, string Path, string Key, string? Why, Action Run)
{
    public bool Here { get; init; } = true;

    public bool Below { get; init; }

    /// <summary>True when its menu item has a tick.</summary>
    public bool On { get; init; }

    /// <summary>The tab a row of Go to Tab… stands for: its marks are the pill's.</summary>
    public IAppTab? View { get; init; }

    /// <summary>A tab's window and group.</summary>
    public string Place { get; init; } = string.Empty;

    /// <summary>A tab's state in words.</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>Before the key: that it is on, and why it cannot run.</summary>
    public string Note => !On ? Why ?? State : Why is null ? "on" : $"on · {Why}";

    /// <summary>The Keyboard page's words for it, which are searched too.</summary>
    public string Label { get; init; } = string.Empty;

    public double Shade => Why is null ? 1 : 0.5;

    /// <summary>What a screen reader says after the name.</summary>
    public string About => string.Join(" · ", new[] { Path, Place, Note }.Where(part => part.Length > 0));

    internal bool Has(string word) =>
        Name.Contains(word, StringComparison.CurrentCultureIgnoreCase) || Path.Contains(word, StringComparison.CurrentCultureIgnoreCase) ||
        Label.Contains(word, StringComparison.CurrentCultureIgnoreCase) || Key.Contains(word, StringComparison.CurrentCultureIgnoreCase) ||
        Place.Contains(word, StringComparison.CurrentCultureIgnoreCase) || State.Contains(word, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>A word of the name starts with it.</summary>
    internal bool Starts(string word)
    {
        for (int at = Name.IndexOf(word, StringComparison.CurrentCultureIgnoreCase); at >= 0;
            at = at + 1 < Name.Length ? Name.IndexOf(word, at + 1, StringComparison.CurrentCultureIgnoreCase) : -1)
        {
            if (at == 0 || !char.IsLetterOrDigit(Name[at - 1]))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Search Commands… and Go to Tab… (PLAN.md 7): a field and the rows under it. It runs nothing itself.</summary>
public partial class CommandList : UserControl
{
    private readonly IReadOnlyList<CommandRow> _all;
    private readonly string _what = "command";
    private CommandRow? _pressed;

    public CommandList(IReadOnlyList<CommandRow> all)
    {
        InitializeComponent();
        _all = all;
        ShowRows();
    }

    /// <summary>The list of tabs.</summary>
    public CommandList(IReadOnlyList<CommandRow> tabs, string hint)
    {
        InitializeComponent();
        _all = tabs;
        _what = "tab";
        CommandHint.Text = hint;
        CommandRows.ItemTemplate = (DataTemplate)FindResource("TabRow");
        AutomationProperties.SetName(this, "Go to Tab");
        AutomationProperties.SetAutomationId(this, "TabList");
        AutomationProperties.SetName(CommandField, "Go to tab");
        AutomationProperties.SetName(CommandRows, "Tabs");
        ShowRows();
    }

    /// <summary>A row that can run was picked, with Enter or a click.</summary>
    public event Action<CommandRow>? Chosen;

    public void FocusField() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _ = CommandField.Focus());

    /// <summary>
    /// Rows containing every typed word. The user's commands stay below the app's, as Enter sends their text at once.
    /// Then runnable ones first, among them those where each typed word starts a word; else menu order.
    /// </summary>
    internal static List<CommandRow> Find(IEnumerable<CommandRow> all, string text)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [.. all
            .Where(row => words.Length == 0 ? row.Here : words.All(row.Has))
            .OrderBy(row => row.Below)
            .ThenBy(row => row.Why is not null)
            .ThenBy(row => !words.All(row.Starts))];
    }

    private void ShowRows()
    {
        string text = CommandField.Text;
        List<CommandRow> rows = Find(_all, text);
        CommandHint.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CommandRows.ItemsSource = rows;
        CommandRows.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CommandNone.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        CommandNone.Text = rows.Count > 0 ? string.Empty : $"no {_what} matches “{text.Trim()}”";
        Live.Announce(CommandNone, routine: rows.Count > 0);
        Mark(0);
    }

    private void Mark(int index)
    {
        if (CommandRows.Items.Count > 0)
        {
            CommandRows.SelectedIndex = Math.Clamp(index, 0, CommandRows.Items.Count - 1);
            CommandRows.ScrollIntoView(CommandRows.SelectedItem);
        }
    }

    private void CommandField_TextChanged(object sender, TextChangedEventArgs e) => ShowRows();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        const int page = 11; // the twelve rows in sight, less one
        int by = e.Key switch
        {
            Key.Up => -1,
            Key.Down => 1,
            Key.PageUp => -page,
            Key.PageDown => page,
            _ => 0,
        };
        if (by != 0 && Keyboard.Modifiers == ModifierKeys.None)
        {
            Mark(CommandRows.SelectedIndex + by);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!FileView.IsHeld(e)) // held on from the menu that opened the list
            {
                Choose(CommandRows.SelectedItem as CommandRow);
            }
        }
    }

    /// <summary>A greyed row does nothing, and the list stays.</summary>
    private void Choose(CommandRow? row)
    {
        if (row is { Why: null })
        {
            Chosen?.Invoke(row);
        }
    }

    private CommandRow? RowAt(object source) =>
        source is DependencyObject element && ItemsControl.ContainerFromElement(CommandRows, element) is ListBoxItem { DataContext: CommandRow row }
            ? row
            : null;

    private void CommandRows_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressed = RowAt(e.OriginalSource);
        if (_pressed is not null)
        {
            CommandRows.SelectedItem = _pressed; // the rows take no keyboard, so WPF does not mark them
        }
    }

    private void CommandRows_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CommandRow? pressed = _pressed;
        _pressed = null;
        if (pressed is not null && ReferenceEquals(RowAt(e.OriginalSource), pressed))
        {
            Choose(pressed);
        }
    }
}
