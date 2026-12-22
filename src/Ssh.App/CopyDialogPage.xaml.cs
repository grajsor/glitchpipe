using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The copy or move dialog's page (PLAN.md 7.1). It shows the destination,
/// filters, existing-file rule, information and title; it never touches a file:
/// FileView checks the typed path and starts the batch.
/// </summary>
public partial class CopyDialogPage : UserControl
{
    private readonly IReadOnlyList<FileEntry> _selected;
    private readonly FileWork _work;
    private readonly string _sideName;
    private readonly bool _oneItem;
    private readonly bool _hasFolder;
    private readonly int _selectionStart;
    private readonly int _selectionLength;
    private string? _filterProblem;
    private bool _filterMatchesNothing;
    private bool _checking;

    public CopyDialogPage(IFileSide targetSide, IReadOnlyList<FileEntry> selected, FileWork work, string initialPath)
    {
        ArgumentNullException.ThrowIfNull(targetSide);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(initialPath);
        InitializeComponent();
        _selected = selected;
        _work = work;
        _oneItem = selected.Count == 1;
        _hasFolder = selected.Any(entry => entry.Kind == FileKind.Folder);
        _sideName = targetSide is RemoteFiles remote ? remote.Name : "this PC";
        bool move = work == FileWork.Move;
        string verb = move ? "move" : "copy";
        if (_oneItem)
        {
            Title = $"{verb} {FileWords.Visible(selected[0].Name)}";
        }
        else
        {
            int files = selected.Count(entry => entry.Kind != FileKind.Folder);
            int folders = selected.Count(entry => entry.Kind == FileKind.Folder);
            string items = files > 0 && folders > 0
                ? $"{CountText(files, "file", "files")} and {CountText(folders, "folder", "folders")}"
                : files > 0 ? CountText(files, "file", "files") : CountText(folders, "folder", "folders");
            Title = $"{verb} {items}";
        }

        StartButton.Content = move ? "Move" : "Copy";
        ToLabel.Text = _oneItem ? "to" : "to folder";
        FiltersRow.Visibility = _oneItem && !_hasFolder ? Visibility.Collapsed : Visibility.Visible;
        OnlyField.ToolTip = move
            ? "files to move, such as *.jpg; *.png; empty: all"
            : "files to copy, such as *.jpg; *.png; empty: all";
        SkipField.ToolTip = "files to leave out, such as *.log; a folder ends with /, such as node_modules/";
        ExistingCombo.Items.Add("ask");
        ExistingCombo.Items.Add("overwrite");
        ExistingCombo.Items.Add("skip");
        ExistingCombo.Items.Add("overwrite older");
        ExistingCombo.SelectedIndex = 0;

        ToField.Text = initialPath;
        if (_oneItem)
        {
            string name = selected[0].Name;
            int dot = name.LastIndexOf('.');
            _selectionStart = Math.Max(0, initialPath.Length - name.Length);
            _selectionLength = selected[0].Kind != FileKind.Folder && dot > 0 ? dot : name.Length;
        }
        else
        {
            _selectionStart = 0;
            _selectionLength = initialPath.Length;
        }

        Loaded += (_, _) =>
        {
            ToField.Focus();
            ToField.Select(_selectionStart, _selectionLength);
        };
        RefreshInfo();
    }

    public string Title { get; }

    public string TypedPath => ToField.Text;

    public string Only => OnlyField.Text;

    public string Skip => SkipField.Text;

    public ExistingRule Existing => ExistingCombo.SelectedIndex switch
    {
        1 => ExistingRule.Overwrite,
        2 => ExistingRule.Skip,
        3 => ExistingRule.OverwriteOlder,
        _ => ExistingRule.Ask,
    };

    public event Action<string>? StartRequested;

    public event Action? CancelRequested;

    /// <summary>A path check failed: say why, give the path the keyboard and let the dialog try again.</summary>
    public void ShowProblem(string? problem)
    {
        _checking = false;
        ProblemText.Text = problem ?? string.Empty;
        ProblemText.Visibility = (problem ?? string.Empty).Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStart();
        if ((problem ?? string.Empty).Length > 0)
        {
            ToField.Focus();
        }
    }

    private void Start_Click(object sender, RoutedEventArgs e) => RequestStart();

    private void RequestStart()
    {
        if (_checking || !StartButton.IsEnabled)
        {
            return;
        }

        _checking = true;
        ProblemText.Visibility = Visibility.Collapsed;
        UpdateStart();
        StartRequested?.Invoke(ToField.Text);
    }

    private void RefreshInfo()
    {
        if (!FileFilter.TryParse(OnlyField.Text, SkipField.Text, out FileFilter filter, out string? problem))
        {
            _filterProblem = problem;
            _filterMatchesNothing = false;
            InfoText.Text = problem ?? string.Empty;
            UpdateStart();
            return;
        }

        _filterProblem = null;
        bool any = filter.IsEmpty || _selected.Any(entry => filter.Takes(entry.Name, entry.Kind == FileKind.Folder));
        _filterMatchesNothing = !any;
        if (!any)
        {
            InfoText.Text = "nothing selected matches";
            UpdateStart();
            return;
        }

        InfoText.Text = filter.IsEmpty ? UnfilteredInfo() : FilteredInfo(filter);
        UpdateStart();
    }

    private string UnfilteredInfo()
    {
        if (_oneItem && _selected[0].Kind != FileKind.Folder)
        {
            return $"1 file, {FileText.Size(_selected[0].Size)} · on {_sideName}";
        }

        return $"{ItemsText()} · on {_sideName}";
    }

    private string FilteredInfo(FileFilter filter)
    {
        int files = _selected.Count(entry => entry.Kind != FileKind.Folder);
        int matched = _selected.Count(entry => entry.Kind != FileKind.Folder && filter.Takes(entry.Name, folder: false));
        var parts = new List<string>();
        if (files > 0)
        {
            parts.Add($"{matched} of {files} selected files match");
        }

        if (_hasFolder)
        {
            parts.Add(_work == FileWork.Move ? "folders are filtered as they move" : "folders are filtered as they copy");
        }

        return string.Join(" · ", parts);
    }

    private string ItemsText()
    {
        int files = _selected.Count(entry => entry.Kind != FileKind.Folder);
        int folders = _selected.Count(entry => entry.Kind == FileKind.Folder);
        if (files > 0 && folders > 0)
        {
            return $"{CountText(files, "file", "files", includeZero: true)} and {CountText(folders, "folder", "folders", includeZero: true)}";
        }

        return files > 0
            ? CountText(files, "file", "files", includeZero: true)
            : CountText(folders, "folder", "folders", includeZero: true);
    }

    private static string CountText(int count, string one, string many, bool includeZero = true) =>
        count == 0 && !includeZero ? string.Empty : $"{count} {(count == 1 ? one : many)}";

    private void UpdateStart()
    {
        bool enabled = !_checking && _filterProblem is null && !_filterMatchesNothing;
        StartButton.IsEnabled = enabled;
    }

    private void ToField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ProblemText is not null && ProblemText.Visibility == Visibility.Visible)
        {
            ProblemText.Visibility = Visibility.Collapsed;
        }
    }

    private void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
        {
            RefreshInfo();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
