using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>The viewer's find bar (PLAN.md 7.1): the terminal's, in the place of the viewer's keys.</summary>
public partial class ViewerFindBar : UserControl
{
    /// <summary>Typing waits as long as in the terminal's bar; while it runs, what was typed is not searched for yet.</summary>
    private readonly DispatcherTimer _typed = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private FileViewer? _viewer;

    /// <summary>What the viewer was last asked for: Escape can stop the search for what was typed before it began.</summary>
    private (string Text, bool Case) _asked = (string.Empty, false);

    public ViewerFindBar()
    {
        InitializeComponent();
        _typed.Tick += (_, _) => FindTyped();
        Live.ReadWhenShown(this);
    }

    /// <summary>It opened or closed: the file tab shows the bar or the viewer's keys.</summary>
    public event Action? OpenChanged;

    public bool IsOpen { get; private set; }

    public bool FieldHasKeyboard => Field.IsKeyboardFocusWithin;

    public void Attach(FileViewer viewer)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        _viewer = viewer;
        viewer.FindChanged += (words, bad) =>
        {
            Result.Text = words;
            Result.Foreground = (Brush)FindResource(bad ? "Bad" : "Dim");
        };
    }

    /// <summary>Opens the bar with the last text; again while it is open, only its field gets the keyboard.</summary>
    public void Open()
    {
        bool opened = !IsOpen;
        KeyMap keys = AppSettings.Current.KeyMap;
        PreviousButton.ToolTip = MainWindow.WithKey("previous match", keys.Text(KeyCommand.FindPrevious));
        NextButton.ToolTip = MainWindow.WithKey("next match", keys.Text(KeyCommand.FindNext));
        IsOpen = true;
        Visibility = Visibility.Visible;
        if (opened)
        {
            OpenChanged?.Invoke(); // first: the field cannot take the keyboard where it is not shown
            UpdateLayout(); // and the first time, WPF makes the field only here
        }

        _ = Field.Focus();
        Field.SelectAll();
        if (opened)
        {
            _viewer?.BeginFind();
            FindTyped();
        }
    }

    /// <summary>Gives the field the keyboard back, its text as it was; false when it cannot take it now.</summary>
    public bool FocusField() => Field.Focus();

    public void Close()
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        _typed.Stop();
        _viewer?.EndFind();
        Visibility = Visibility.Collapsed;
        OpenChanged?.Invoke();
        _ = _viewer?.Focus();
    }

    /// <summary>A key pressed anywhere in the viewer; true: it was the bar's.</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!IsOpen || _viewer is null)
        {
            return false;
        }

        if (e.Key == Key.Escape)
        {
            if (_viewer.IsFinding)
            {
                _typed.Stop();
                _viewer.StopFind();
            }
            else
            {
                Close();
            }

            return true;
        }

        // WPF reports an Alt chord's key as Key.System.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.C && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            CaseToggle.IsChecked = CaseToggle.IsChecked != true;
            return true;
        }

        // Only from the field: Enter on a focused bar button still presses it (D31).
        if (!FieldHasKeyboard)
        {
            return false;
        }

        KeyMap keys = AppSettings.Current.KeyMap;
        if (keys.Matches(KeyCommand.FindNext, e) || keys.Matches(KeyCommand.FindPrevious, e))
        {
            Step(forward: keys.Matches(KeyCommand.FindNext, e));
            return true;
        }

        return e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown && _viewer.HandleKey(e);
    }

    private void FindTyped()
    {
        _typed.Stop();
        _asked = InField;
        _viewer?.Find(_asked.Text, _asked.Case);
    }

    private (string Text, bool Case) InField => (Field.Text, CaseToggle.IsChecked == true);

    /// <summary>One press is one search: what was just typed, or else the next find of it.</summary>
    private void Step(bool forward)
    {
        if (_asked != InField)
        {
            FindTyped();
        }
        else
        {
            _viewer?.FindStep(forward);
        }
    }

    private void Field_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsOpen)
        {
            return;
        }

        _typed.Stop();
        if (Field.Text.Length == 0)
        {
            FindTyped(); // the finds go at once
        }
        else
        {
            _typed.Start();
        }
    }

    /// <summary>Match case searches again at once, as in the terminal's bar.</summary>
    private void CaseToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (IsOpen)
        {
            FindTyped();
        }
    }

    private void Previous_Click(object sender, RoutedEventArgs e) => Step(forward: false);

    private void Next_Click(object sender, RoutedEventArgs e) => Step(forward: true);

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

/// <summary>
/// The bar's row, the terminal's find bar's too: the field first, the result its only text, the rest at their own
/// width. In a narrow tab the field shrinks to 80 px, then the result is cut, and
/// in the narrowest the field gives way again, so × is always there; a StackPanel would push it out.
/// </summary>
internal sealed class ViewerFindRow : Panel
{
    private const double FieldMost = 220;
    private const double FieldLeast = 80;

    /// <summary>What the row needs, its field at 80 px and no result; 0 before it was first shown.</summary>
    internal double LeastWidth { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        UIElement field = InternalChildren[0];
        UIElement result = InternalChildren.OfType<TextBlock>().Single();
        double width = 0;
        double height = 0;
        void Measure(UIElement child, double most)
        {
            child.Measure(new Size(Math.Max(0, most), availableSize.Height));
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }

        foreach (UIElement child in InternalChildren)
        {
            if (child != field && child != result)
            {
                Measure(child, double.PositiveInfinity);
            }
        }

        LeastWidth = width + FieldLeast;
        Measure(result, availableSize.Width - width - FieldLeast);
        _field = Math.Clamp(availableSize.Width - width, 0, FieldMost);
        field.Measure(new Size(_field, availableSize.Height));
        return new Size(width + _field, Math.Max(height, field.DesiredSize.Height));
    }

    private double _field;

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        foreach (UIElement child in InternalChildren)
        {
            double width = child == InternalChildren[0] ? _field : child.DesiredSize.Width;
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        return finalSize;
    }
}
