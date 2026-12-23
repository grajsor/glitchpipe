using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The permissions dialog's page (PLAN.md 7.1). It shows the boxes and the
/// number and says what to change; FileView does it.
/// </summary>
public partial class PermissionsPage : UserControl
{
    private readonly PermissionBoxes _boxes;

    /// <summary>The page itself writes into the boxes and the field now, not the user.</summary>
    private bool _showing;

    /// <summary>The number in the field can be used.</summary>
    private bool _right = true;

    /// <param name="selected">The selected names, without the links.</param>
    public PermissionsPage(IReadOnlyList<FileEntry> selected)
    {
        ArgumentNullException.ThrowIfNull(selected);
        InitializeComponent();
        _boxes = new PermissionBoxes(selected.Select(entry => entry.Permissions));
        Title = $"permissions of {(selected.Count == 1 ? FileWords.Visible(selected[0].Name) : CopyDialogPage.ItemsText(selected, size: false))}";
        ShowName(OwnerLabel, selected.Select(entry => entry.Owner));
        ShowName(GroupLabel, selected.Select(entry => entry.Group));
        FoldersRow.Visibility = selected.Any(entry => entry.Kind == FileKind.Folder) ? Visibility.Visible : Visibility.Collapsed;
        ShowBoxes();
        ShowNumber();
        Loaded += (_, _) =>
        {
            NumberField.Focus();
            NumberField.SelectAll();
        };
    }

    public string Title { get; }

    /// <summary>What to change, and whether what is inside the folders goes with it.</summary>
    internal event Action<PermissionChange, bool>? ChangeRequested;

    public event Action? CancelRequested;

    /// <summary><c>owner · deploy</c>; without the name when the selected ones differ.</summary>
    private static void ShowName(TextBlock label, IEnumerable<string> names)
    {
        string[] different = [.. names.Distinct(StringComparer.Ordinal).Take(2)];
        if (different is [{ Length: > 0 } name])
        {
            label.Text += $" · {FileWords.Visible(name)}";
            label.ToolTip = label.Text;
        }
    }

    private IEnumerable<CheckBox> Boxes =>
        new[] { OwnerBoxes, GroupBoxes, ElseBoxes }.SelectMany(row => row.Children.OfType<CheckBox>());

    private static int BitOf(CheckBox box) => Convert.ToInt32((string)box.Tag, 8);

    private void ShowBoxes()
    {
        _showing = true;
        foreach (CheckBox box in Boxes)
        {
            box.IsChecked = _boxes.IsOn(BitOf(box));
        }

        _showing = false;
    }

    private void ShowNumber()
    {
        _showing = true;
        NumberField.Text = _boxes.Number;
        _showing = false;
        ShowState(right: true);
    }

    private void ShowState(bool right)
    {
        _right = right;
        LettersText.Text = $"{_boxes.Now} · was {_boxes.Was}";
        ProblemText.Visibility = right ? Visibility.Hidden : Visibility.Visible;
        ChangeButton.IsEnabled = right && _boxes.HasChange(InsideBox.IsChecked == true);
    }

    /// <summary>
    /// A click, Space or a screen reader: Click is not raised for the last one.
    /// WPF turns a box that is neither off, so what it shows is put right here.
    /// </summary>
    private void Box_Changed(object sender, RoutedEventArgs e)
    {
        if (_showing)
        {
            return;
        }

        _boxes.Click(BitOf((CheckBox)sender));
        ShowBoxes();
        ShowNumber();
    }

    private void NumberField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_showing)
        {
            return;
        }

        bool right = _boxes.Type(NumberField.Text);
        ShowBoxes();
        ShowState(right);
    }

    private void InsideBox_Changed(object sender, RoutedEventArgs e) => ShowState(_right);

    private void Change_Click(object sender, RoutedEventArgs e) =>
        ChangeRequested?.Invoke(_boxes.Change, InsideBox.IsChecked == true);

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
