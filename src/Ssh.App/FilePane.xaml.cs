using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>One side of the file tab (PLAN.md 7.1): a path, a heading row and the folder's rows.</summary>
public partial class FilePane : UserControl
{
    private readonly ObservableCollection<FileRow> _rows = [];
    private FileSort _sort = FileSort.Name;
    private bool _descending;
    private int _generation;
    private string? _selectAfter;

    public FilePane()
    {
        InitializeComponent();
        List.ItemsSource = _rows;
        AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(Heading_Click));
    }

    public IFileSide Side { get; private set; } = null!;

    public string Folder { get; private set; } = string.Empty;

    public IReadOnlyList<FileEntry> Selected => List.SelectedItems
        .OfType<FileRow>()
        .Where(row => !row.IsUp)
        .Select(row => row.Entry)
        .ToList();

    public bool IsActive
    {
        set => Frame.BorderBrush = (Brush)(TryFindResource(value ? "Acc" : "Line") ?? Brushes.Transparent);
    }

    public event Action<FilePane>? SelectionChanged;

    public event Action<FilePane>? Activated;

    public event Action<string>? Failed;

    public void Init(IFileSide side, bool local, string automationPrefix)
    {
        Side = side;
        AutomationProperties.SetAutomationId(Frame, automationPrefix + "Pane");
        AutomationProperties.SetAutomationId(PathField, automationPrefix + "Path");
        AutomationProperties.SetAutomationId(List, automationPrefix + "Files");
        SideLabel.Text = local ? "this PC" : side is RemoteFiles remote ? remote.Name : "server";
        Folder = side.Home;
        PathField.Text = Folder;
    }

    public async Task GoAsync(string folder, bool quiet = false)
    {
        int generation = ++_generation;
        try
        {
            IReadOnlyList<FileEntry> entries = await Side.ListAsync(folder).ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }

            Folder = folder;
            PathField.Text = folder;
            Build(entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            if (generation == _generation && !quiet)
            {
                Failed?.Invoke($"{folder}: {OneLine(ex.Message)}");
            }
        }
    }

    public Task ReloadAsync() => GoAsync(Folder);

    public void FocusList() => List.Focus();

    /// <summary>Selects the rows with these names, keeping the receiving pane's selection after a copy.</summary>
    public void Select(IReadOnlyList<string> names)
    {
        List.SelectedItems.Clear();
        foreach (FileRow row in _rows.Where(row => !row.IsUp && names.Contains(row.Entry.Name, StringComparer.OrdinalIgnoreCase)))
        {
            List.SelectedItems.Add(row);
        }
    }

    public async Task GoUpAsync()
    {
        if (Side.Parent(Folder) is not { } parent)
        {
            return;
        }

        _selectAfter = Path.GetFileName(Folder.TrimEnd('\\', '/'));
        await GoAsync(parent).ConfigureAwait(true);
    }

    private void Build(IReadOnlyList<FileEntry> entries)
    {
        List.SelectedItems.Clear();
        _rows.Clear();
        if (Side.Parent(Folder) is not null)
        {
            _rows.Add(new FileRow(new FileEntry("..", FileKind.Folder, 0, DateTime.MinValue, false), up: true, local: Side is LocalFiles));
        }

        foreach (FileEntry entry in FileEntry.Sorted(entries, _sort, _descending))
        {
            _rows.Add(new FileRow(entry, up: false, local: Side is LocalFiles));
        }

        FileRow? select = _selectAfter is { } name
            ? _rows.FirstOrDefault(row => !row.IsUp && string.Equals(row.Entry.Name, name, StringComparison.OrdinalIgnoreCase))
            : null;
        _selectAfter = null;
        if (select is not null)
        {
            List.SelectedItem = select;
            List.ScrollIntoView(select);
        }
        else if (_rows.Count > 0)
        {
            List.SelectedIndex = 0;
        }

        UpdateNameWidth();
        SelectionChanged?.Invoke(this);
    }

    private void UpdateNameWidth()
    {
        double width = List.ActualWidth - 130 - 90 - 28;
        NameColumn.Width = Math.Max(80, width);
    }

    private async void List_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Activated?.Invoke(this);
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                await OpenSelectedAsync().ConfigureAwait(true);
                return;
            case Key.Back:
                e.Handled = true;
                await GoUpAsync().ConfigureAwait(true);
                return;
            case Key.Insert:
                e.Handled = true;
                ToggleAndDown();
                return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && e.Key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9)
        {
            string typed = e.Key is >= Key.D0 and <= Key.D9
                ? ((char)('0' + (e.Key - Key.D0))).ToString()
                : e.Key.ToString();
            FileRow? row = _rows.FirstOrDefault(candidate => !candidate.IsUp &&
                candidate.Entry.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase));
            if (row is not null)
            {
                List.SelectedItem = row;
                List.ScrollIntoView(row);
                e.Handled = true;
            }
        }
    }

    private async Task OpenSelectedAsync()
    {
        if (List.SelectedItem is not FileRow row)
        {
            return;
        }

        if (row.IsUp)
        {
            await GoUpAsync().ConfigureAwait(true);
            return;
        }

        if (row.Entry.Kind == FileKind.Folder)
        {
            await GoAsync(Side.Join(Folder, row.Entry.Name)).ConfigureAwait(true);
        }
        else if (row.Entry.Kind == FileKind.Link)
        {
            await GoAsync(Side.Join(Folder, row.Entry.Name), quiet: true).ConfigureAwait(true);
        }
    }

    private void ToggleAndDown()
    {
        if (List.SelectedItem is not FileRow row)
        {
            return;
        }

        int index = _rows.IndexOf(row);
        if (List.SelectedItems.Contains(row))
        {
            List.SelectedItems.Remove(row);
        }
        else
        {
            List.SelectedItems.Add(row);
        }

        if (index + 1 < _rows.Count)
        {
            List.SelectedItem = _rows[index + 1];
            List.ScrollIntoView(_rows[index + 1]);
        }
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Activated?.Invoke(this);
        SelectionChanged?.Invoke(this);
    }

    private async void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (List.SelectedItem is FileRow)
        {
            await OpenSelectedAsync().ConfigureAwait(true);
        }
    }

    private void List_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateNameWidth();

    private async void Heading_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } header || header.Role == GridViewColumnHeaderRole.Padding)
        {
            return;
        }

        FileSort sort = column.Header?.ToString() switch
        {
            "size" => FileSort.Size,
            "changed" => FileSort.Changed,
            _ => FileSort.Name,
        };
        _descending = sort == _sort ? !_descending : false;
        _sort = sort;
        await ReloadAsync().ConfigureAwait(true);
    }

    private async void PathField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            PathField.Text = Folder;
            FocusList();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        string typed = PathField.Text;
        try
        {
            string folder = await Side.ResolveAsync(typed, Folder).ConfigureAwait(true);
            await GoAsync(folder).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            Failed?.Invoke($"{typed}: {OneLine(ex.Message)}");
        }
    }

    private static string OneLine(string message)
    {
        string line = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length == 0 ? "could not be opened" : line;
    }

    /// <summary>One row: <c>..</c> or a file, with the words the columns show.</summary>
    public sealed class FileRow
    {
        public FileRow(FileEntry entry, bool up, bool local)
        {
            Entry = entry;
            IsUp = up;
            Hidden = !up && entry.Hidden;
            string suffix = up ? string.Empty
                : entry.Kind == FileKind.Folder ? (local ? "\\" : "/")
                : entry.Kind == FileKind.Link ? " →"
                : string.Empty;
            Display = entry.Name + suffix;
            SizeText = entry.Kind == FileKind.File ? FileText.Size(entry.Size) : string.Empty;
            ChangedText = up || entry.Changed == DateTime.MinValue
                ? string.Empty
                : entry.Changed.ToLocalTime().ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        public FileEntry Entry { get; }

        public bool IsUp { get; }

        public bool Hidden { get; }

        public string Display { get; }

        public string SizeText { get; }

        public string ChangedText { get; }
    }
}
