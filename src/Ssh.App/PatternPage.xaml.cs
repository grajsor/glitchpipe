using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>
/// The page of the pattern's window (PLAN.md 7.1): the field, how patterns are
/// written and the last ones. FileView reads the pattern and marks.
/// </summary>
public partial class PatternPage : UserControl
{
    /// <summary>The key that opened the window may still be held: until another press its repeats do not type.</summary>
    private bool _openingKey = true;

    /// <summary>The second press of a double click is down.</summary>
    private bool _twice;

    public PatternPage(bool mark, IReadOnlyList<string> last)
    {
        ArgumentNullException.ThrowIfNull(last);
        InitializeComponent();
        Title = mark ? "mark by pattern" : "unmark by pattern";
        MarkButton.Content = mark ? "_Mark" : "_Unmark";
        foreach (string pattern in last)
        {
            LastList.Items.Add(pattern);
        }

        LastArea.Visibility = last.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PatternField.Text = last.Count > 0 ? last[0] : "*";
        Loaded += (_, _) => FocusField();
    }

    public string Title { get; }

    public event Action<string>? MarkRequested;

    public event Action? CancelRequested;

    /// <summary>The pattern cannot be used: say why and give the field the keyboard.</summary>
    public void ShowProblem(string problem)
    {
        ProblemText.Text = problem;
        ProblemText.Visibility = Visibility.Visible;
        Live.Announce(ProblemText);
        PatternField.Focus();
    }

    private void FocusField()
    {
        PatternField.Focus();
        PatternField.SelectAll();
    }

    private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        _openingKey &= e.IsRepeat;
        e.Handled = _openingKey;
    }

    private void PatternField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down && Keyboard.Modifiers == ModifierKeys.None && LastList.Items.Count > 0)
        {
            // From the pattern in the field; from one that is not in the list to the newest.
            e.Handled = true;
            int at = LastList.Items.IndexOf(PatternField.Text) + (e.Key == Key.Down ? 1 : -1);
            LastList.SelectedIndex = Math.Clamp(at, 0, LastList.Items.Count - 1);
        }
    }

    private void PatternField_TextChanged(object sender, TextChangedEventArgs e)
    {
        ProblemText.Visibility = Visibility.Collapsed;
        Live.Announce(ProblemText, routine: true);
        if (LastList.SelectedItem is string picked && picked != PatternField.Text)
        {
            LastList.SelectedIndex = -1;
        }
    }

    private void LastList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LastList.SelectedItem is string picked)
        {
            PatternField.Text = picked;
            FocusField();
        }
    }

    private void LastList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Its rows take no keyboard, and WPF selects only a row that does.
        _twice = false;
        if (ItemsControl.ContainerFromElement(LastList, (DependencyObject)e.OriginalSource) is ListBoxItem { Content: string picked })
        {
            // Twice on the same pattern: a problem line that goes moves the list under the pointer.
            e.Handled = true;
            _twice = e.ClickCount == 2 && PatternField.Text == picked;
            LastList.SelectedItem = picked;
            FocusField();
        }
    }

    /// <summary>Marks on the release, which would otherwise go to what is behind the closed window.</summary>
    private void LastList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_twice)
        {
            _twice = false;
            MarkRequested?.Invoke(PatternField.Text);
        }
    }

    private void Mark_Click(object sender, RoutedEventArgs e) => MarkRequested?.Invoke(PatternField.Text);

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
