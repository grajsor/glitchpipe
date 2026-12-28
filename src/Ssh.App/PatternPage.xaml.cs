using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>The page of the pattern's window (PLAN.md 7.1). FileView reads the pattern and marks.</summary>
public partial class PatternPage : UserControl
{
    /// <summary>True until the next fresh press: the key that opened the window may still be held, and its repeats must not type.</summary>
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

    /// <summary>Says why the pattern cannot be used and focuses the field.</summary>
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
            // Steps from the pattern in the field. From one that is not in the list, it goes to the newest.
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
        // The rows take no keyboard, and WPF selects only a row that does, so select it here.
        _twice = false;
        if (ItemsControl.ContainerFromElement(LastList, (DependencyObject)e.OriginalSource) is ListBoxItem { Content: string picked })
        {
            // Only twice on the same pattern counts: when a problem line goes away, the list moves under the pointer.
            e.Handled = true;
            _twice = e.ClickCount == 2 && PatternField.Text == picked;
            LastList.SelectedItem = picked;
            FocusField();
        }
    }

    /// <summary>On release, or the release would reach what is behind the closed window.</summary>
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
