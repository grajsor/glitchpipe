using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The rename window's page (PLAN.md 7.1). It works out the new names while the user types; FileView renames.</summary>
public partial class RenamePage : UserControl
{
    private const string UntilRight = "nothing is renamed until it is put right";

    private readonly List<RenameRow> _rows;
    private readonly bool _local;

    /// <summary>Every name in the folder, as it was read last.</summary>
    private IReadOnlyCollection<string> _folder;

    /// <summary>What the list shows.</summary>
    private NewNames? _names;

    /// <summary>Not null while the names for what the fields say now are being worked out.</summary>
    private CancellationTokenSource? _working;

    /// <summary>Enter was pressed before the names were there.</summary>
    private bool _startWhenReady;

    /// <summary>True while the page itself, not the user, fills the fields.</summary>
    private bool _filling = true;

    /// <summary>True while it renames or gives names back.</summary>
    private bool _running;

    /// <summary>True while the list says what became of the names: nothing is renamed again until something is changed.</summary>
    private bool _settled;

    /// <summary>What had the keyboard when the renaming began.</summary>
    private IInputElement? _before;

    /// <summary>The saved fields as the list has them, behind its <c>none</c>.</summary>
    private SavedRenames _saved = [];

    /// <summary>True while the field for a name stands in the place of the saved ones.</summary>
    private bool _saving;

    /// <param name="folder">The folder shown, for the title.</param>
    /// <param name="files">The files to rename, in the pane's order.</param>
    /// <param name="names">Every name in the folder.</param>
    /// <param name="local">True for a folder on this PC.</param>
    internal RenamePage(string folder, IReadOnlyList<FileEntry> files, IReadOnlyCollection<string> names, bool local)
    {
        InitializeComponent();
        _folder = names;
        _local = local;
        Title = $"rename {CopyDialogPage.ItemsText(files, size: false)} in {FileText.Shortened(FileWords.Visible(folder), 60)}";
        var accent = (Brush)FindResource("Acc");
        _rows = [.. files.Select(file => new RenameRow(file, local, accent))];
        NameList.ItemsSource = _rows;
        foreach (TextBox field in new[] { NameField, EndingField, SearchField, ReplaceField })
        {
            field.MaxLength = SavedRenames.MaxField;
        }

        foreach (TextBox field in new[] { StartField, StepField, DigitsField })
        {
            field.MaxLength = 10;
        }

        SaveField.MaxLength = SavedRenames.MaxName;
        ShowSaved(string.Empty);
        Fill(new RenameFields());
        Loaded += (_, _) =>
        {
            _ = NameField.Focus();
            NameField.SelectAll();
        };
    }

    internal string Title { get; }

    internal event Action? RenameRequested;

    internal event Action? UndoRequested;

    internal event Action? StopRequested;

    internal event Action? CloseRequested;

    /// <summary>The names that change, for the files in the list's order.</summary>
    internal List<Renaming> Planned
    {
        get
        {
            var planned = new List<Renaming>();
            for (int i = 0; _names is not null && i < _names.Names.Count; i++)
            {
                if (!_names.Names[i].Stays)
                {
                    planned.Add(new Renaming(i, _rows[i].File.Name, _names.Names[i].Text));
                }
            }

            return planned;
        }
    }

    /// <summary>The files with the names they have now.</summary>
    internal List<FileEntry> FilesNow => [.. _rows.Select(row => row.File)];

    private RenameFields ReadFields() => new()
    {
        Name = NameField.Text,
        Ending = EndingField.Text,
        Start = StartField.Text,
        Step = StepField.Text,
        Digits = DigitsField.Text,
        Search = SearchField.Text,
        Replace = ReplaceField.Text,
        Expression = ExpressionBox.IsChecked == true,
        OnlyFirst = OnlyFirstBox.IsChecked == true,
        MatchCase = MatchCaseBox.IsChecked == true,
        InEnding = InEndingBox.IsChecked == true,
        Letters = (RenameLetters)Math.Max(0, LettersCombo.SelectedIndex),
    };

    private bool CanRename => !_running && !_settled && _working is null && _names is { CanRename: true };

    /// <summary>The fields wait until <see cref="End"/>; the button stops the renaming.</summary>
    internal void Begin()
    {
        _running = true;
        _before = Keyboard.FocusedElement;
        RenameButton.Content = "S_top";
        RenameButton.IsEnabled = true;
        if (IsKeyboardFocusWithin && !NameList.IsKeyboardFocusWithin)
        {
            _ = RenameButton.Focus();
        }

        FieldsPart.IsEnabled = false;
        UndoButton.IsEnabled = false;
    }

    internal void ShowProgress(int done, int of) => ShowLine($"renaming · {Number(done)} of {Number(of)}", 0, 0);

    /// <summary>The folder was read again: true when the names can still be given.</summary>
    internal async Task<bool> CheckAgainAsync(IReadOnlyCollection<string> names)
    {
        _folder = names;
        await WorkOutAsync().ConfigureAwait(true);
        return _names is { CanRename: true };
    }

    /// <summary>Takes what became of the names, so that the list has the names the files have now.</summary>
    internal void Take(IReadOnlyList<Renaming> all)
    {
        _settled = true;

        // The folder is read again only before the next time. An undo can start from another name than the row's
        // (ToUndo), and that one is gone too.
        _folder = [.. _folder.Except(all.Select(one => one.From)).Except(all.Select(one => _rows[one.File].File.Name)), .. all.Select(one => one.Now)];
        var tried = all.ToDictionary(one => one.File);
        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].Take(tried.GetValueOrDefault(i));
        }
    }

    /// <summary>
    /// The renaming is over. <paramref name="line"/> says what came of it and is shown as wrong from character
    /// <paramref name="good"/> on. Null: the names cannot be given, and the list says why.
    /// </summary>
    internal void End(string? line, int good, bool canUndo)
    {
        _running = false;
        RenameButton.Content = "_Rename";
        FieldsPart.IsEnabled = true;
        UndoButton.IsEnabled = canUndo;
        ShowNamesLine();
        if (line is not null)
        {
            ShowLine(line, good, line.Length - good);
        }

        ShowButton();
        if (_rows.Find(row => row.Problem.Length > 0) is { } wrong)
        {
            NameList.SelectedItem = wrong;
            NameList.ScrollIntoView(wrong);
        }

        if (RenameButton.IsKeyboardFocused || !IsKeyboardFocusWithin)
        {
            _ = (_before is UIElement { IsEnabled: true, IsVisible: true } before ? before : NameField).Focus();
        }

        _before = null;
        AnnounceLine();
    }

    /// <summary>Escape in the field for a name leaves only that field.</summary>
    internal bool LeaveSaving()
    {
        if (!_saving)
        {
            return false;
        }

        EndSaving();
        _ = SavedCombo.Focus();
        return true;
    }

    /// <summary>For when the window closes: no more names are worked out.</summary>
    internal void StopWorking()
    {
        _startWhenReady = false;
        _ = _working?.CancelAsync();
    }

    private void Fill(RenameFields fields)
    {
        _filling = true;
        NameField.Text = fields.Name;
        EndingField.Text = fields.Ending;
        StartField.Text = fields.Start;
        StepField.Text = fields.Step;
        DigitsField.Text = fields.Digits;
        SearchField.Text = fields.Search;
        ReplaceField.Text = fields.Replace;
        ExpressionBox.IsChecked = fields.Expression;
        OnlyFirstBox.IsChecked = fields.OnlyFirst;
        MatchCaseBox.IsChecked = fields.MatchCase;
        InEndingBox.IsChecked = fields.InEnding;
        LettersCombo.SelectedIndex = (int)fields.Letters;
        _filling = false;
        Changed();
    }

    /// <summary>For any change of what the window's fields say.</summary>
    private void Changed()
    {
        if (!_filling)
        {
            _startWhenReady = false;
            _settled = false;
            _ = WorkOutAsync();
        }
    }

    /// <summary>The work begun last; the next one starts when it has ended.</summary>
    private Task _begun = Task.CompletedTask;

    /// <summary>Runs in the background, as there may be thousands of files. What was begun for an older text comes to nothing.</summary>
    private async Task WorkOutAsync()
    {
        _ = _working?.CancelAsync();
        var working = new CancellationTokenSource();
        _working = working;
        FileEntry[] files = [.. _rows.Select(row => row.File)];
        IReadOnlyCollection<string> folder = _folder;
        RenameFields fields = ReadFields();
        NewNames names;
        Task before = _begun;

        // One at a time: a slow expression can only be stopped between names, so each letter would busy one more core.
        // No token to Task.Run: a task that never starts would let the next pass the running one.
        Task<NewNames> begun = Task.Run(async () =>
        {
            await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            working.Token.ThrowIfCancellationRequested();
            return NewNames.WorkOut(files, folder, fields, _local, working.Token);
        });
        _begun = begun;
        try
        {
            names = await begun.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ReferenceEquals(_working, working))
        {
            return;
        }

        _working = null;
        _names = names;
        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].Show(names.Problem is null ? names.Names[i] : null);
        }

        ShowProblem(NameProblem, RenamePart.Name);
        ShowProblem(EndingProblem, RenamePart.Ending);
        ShowProblem(NumberProblem, RenamePart.Number);
        ShowProblem(SearchProblem, RenamePart.Search);
        NumberLabel.Visibility = NumberProblem.Text.Length > 0 ? Visibility.Hidden : Visibility.Visible;
        if (_running)
        {
            return;
        }

        ShowNamesLine();
        ShowButton();
        if (_startWhenReady)
        {
            Start();
        }
    }

    private void ShowProblem(TextBlock where, RenamePart part)
    {
        RenameProblem? problem = _names?.Problem is { } found && found.Part == part ? found : null;
        where.Text = problem?.Text ?? string.Empty;
        where.ToolTip = problem is null ? null : problem.Detail.Length > 0 ? problem.Detail : problem.Text;
    }

    /// <summary><c>3 names will change · 1 stays</c>, or what is wrong, in <c>Bad</c>.</summary>
    private void ShowNamesLine()
    {
        if (_names is not { } names)
        {
            return;
        }

        string? wrong = names.Problem?.Text ??
            (names.Wrong == 0 ? null
                : names.AllWrongAreTaken ? (names.Wrong == 1 ? "1 name is taken" : $"{Number(names.Wrong)} names are taken")
                : names.Wrong == 1 ? "1 name cannot be used" : $"{Number(names.Wrong)} names cannot be used");
        if (wrong is not null)
        {
            ShowLine($"{wrong} · {UntilRight}", 0, wrong.Length);
            return;
        }

        string line = names.Changing switch
        {
            0 => "no name will change",
            1 => "1 name will change",
            _ => $"{Number(names.Changing)} names will change",
        };
        if (names.Changing > 0 && names.Staying > 0)
        {
            line += $" · {Number(names.Staying)} {(names.Staying == 1 ? "stays" : "stay")}";
        }

        ShowLine(line, 0, 0);
    }

    /// <summary>Colour by effect: Runs would leave Text empty, which the announcement reads.</summary>
    private void ShowLine(string line, int from, int count)
    {
        CountText.Text = line;
        CountText.ToolTip = line;
        CountText.TextEffects = [new TextEffect(null, (Brush)FindResource("Bad"), null, from, count)];
    }

    private static string Number(int number) => number.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Called when a press had a result, not for every key. The line is said even if it was said last.</summary>
    private void AnnounceLine()
    {
        Live.Announce(CountText, routine: true);
        Live.Announce(CountText);
    }

    /// <summary>Set only once the names are worked out, or the button would go off and on with every letter typed.</summary>
    private void ShowButton() => RenameButton.IsEnabled = _running || CanRename;

    private void Start()
    {
        if (_running)
        {
            return;
        }

        _startWhenReady = _working is not null;
        if (_startWhenReady)
        {
            return;
        }

        if (CanRename)
        {
            RenameRequested?.Invoke();
        }
        else
        {
            AnnounceLine();
        }
    }

    /// <summary>Puts a code where the caret was. The numbers of a part are selected, to type others over them.</summary>
    private static void PutCode(TextBox field, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: string code })
        {
            return;
        }

        int at = NewNames.PlaceForCode(field.Text, field.SelectionStart + field.SelectionLength);
        field.Select(at, 0);
        field.SelectedText = code;
        int numbers = code.IndexOf("1-3", StringComparison.Ordinal);
        _ = field.Focus();
        if (numbers > 0)
        {
            field.Select(at + numbers, 3);
        }
        else
        {
            field.Select(at + code.Length, 0);
        }
    }

    /// <summary>Fills the list of saved ones and selects the one with this name; the fields stay as they are.</summary>
    private void ShowSaved(string name)
    {
        bool filling = _filling;
        _filling = true;
        _saved = AppSettings.Current.Renames;
        SavedCombo.Items.Clear();
        _ = SavedCombo.Items.Add("none");
        foreach (SavedRename saved in _saved)
        {
            _ = SavedCombo.Items.Add(saved.Name);
        }

        SavedCombo.SelectedIndex = 1 + _saved.FindIndex(saved => string.Equals(saved.Name, name, StringComparison.OrdinalIgnoreCase));
        DeleteButton.IsEnabled = SavedCombo.SelectedIndex > 0;
        _filling = filling;
    }

    private void BeginSaving()
    {
        _saving = true;
        SaveField.Text = SavedCombo.SelectedIndex > 0 ? _saved[SavedCombo.SelectedIndex - 1].Name : string.Empty;
        SavedCombo.Visibility = Visibility.Hidden;
        SaveField.Visibility = Visibility.Visible;
        SaveButton.Content = "_Save";
        SaveProblem.Text = string.Empty;
        _ = SaveField.Focus();
        SaveField.SelectAll();
    }

    private void EndSaving()
    {
        _saving = false;
        SaveField.Visibility = Visibility.Collapsed;
        SavedCombo.Visibility = Visibility.Visible;
        SaveButton.Content = "_Save…";
        SaveProblem.Text = string.Empty;
    }

    private void Save()
    {
        var rename = new SavedRename(SaveField.Text.Trim(), ReadFields());
        if (AppSettings.Current.Renames.With(rename, out string problem) is null)
        {
            ShowSaveProblem(problem);
            _ = SaveField.Focus();
            return;
        }

        // Another copy may have filled the list in the file meanwhile.
        if (Write(renames => renames.With(rename, out string full) ?? throw new IOException(full), out string said))
        {
            EndSaving();
            ShowSaved(rename.Name);
            _ = SavedCombo.Focus();
        }

        ShowSaveProblem(said);
    }

    /// <summary>
    /// Writes into settings.json, on top of what another window saved meanwhile. <paramref name="said"/> gets what
    /// there is to say.
    /// </summary>
    private static bool Write(Func<SavedRenames, SavedRenames> change, out string said)
    {
        try
        {
            said = AppSettings.Update(settings => settings with { Renames = change(settings.Renames) }, out _)
                ? string.Empty
                : "settings.json is not overwritten this run · this lasts until the app closes";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            said = $"not saved: {ex.Message}";
            return false;
        }
    }

    private void ShowSaveProblem(string problem)
    {
        SaveProblem.Text = problem;
        SaveProblem.ToolTip = problem.Length > 0 ? problem : null;
        Live.Announce(SaveProblem);
    }

    private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.IsRepeat)
        {
            // Held on a button, Enter would rename and stop in turn, or save and rename.
            e.Handled = true;
        }
    }

    private void Field_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Start();
        }
    }

    private void Field_TextChanged(object sender, TextChangedEventArgs e) => Changed();

    private void Box_Changed(object sender, RoutedEventArgs e) => Changed();

    private void LettersCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Changed();

    private void NameCode_Click(object sender, RoutedEventArgs e) => PutCode(NameField, e);

    private void EndingCode_Click(object sender, RoutedEventArgs e) => PutCode(EndingField, e);

    private void SavedCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filling)
        {
            return;
        }

        int at = SavedCombo.SelectedIndex - 1;
        DeleteButton.IsEnabled = at >= 0;
        SaveProblem.Text = string.Empty;
        Fill(at >= 0 ? _saved[at].Fields : new RenameFields());
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving)
        {
            Save();
        }
        else
        {
            BeginSaving();
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SavedCombo.SelectedIndex <= 0)
        {
            return;
        }

        string name = _saved[SavedCombo.SelectedIndex - 1].Name;
        if (Write(renames => renames.Without(name), out string said))
        {
            ShowSaved(string.Empty);
            _ = SavedCombo.Focus();
        }

        ShowSaveProblem(said);
    }

    private void SaveField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Save();
        }
    }

    private void SaveField_TextChanged(object sender, TextChangedEventArgs e)
    {
        SaveProblem.Text = string.Empty;
        Live.Announce(SaveProblem, routine: true);
    }

    private void SaveField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // The name is still wanted when the focus goes to the field's own menu (for a paste), to another program or to
        // the button that saves.
        if (_saving && e.NewFocus is not (null or MenuBase or MenuItem) && !ReferenceEquals(e.NewFocus, SaveButton))
        {
            EndSaving();
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => UndoRequested?.Invoke();

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            StopRequested?.Invoke();
        }
        else
        {
            Start();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>A file with its name now, in the pane's own words, and the name it gets.</summary>
    internal sealed class RenameRow(FileEntry file, bool local, Brush accent) : INotifyPropertyChanged
    {
        private FilePane.FileRow _row = new(file, up: false, local, DateTime.Now);
        private NewName? _new;

        /// <summary>Which parts of <see cref="Name"/>, as it is shown, are new.</summary>
        private List<(int From, int Count)> _parts = [];

        public event PropertyChangedEventHandler? PropertyChanged;

        public FileEntry File => _row.Entry;

        public string OldName => _row.Display;

        public string Name { get; private set; } = string.Empty;

        public string Problem { get; private set; } = string.Empty;

        public string SizeText => _row.SizeText;

        /// <summary>The full time, as the codes read it.</summary>
        public string? ChangedText => _row.ChangedFull;

        /// <summary>Always false: the accent colour marks the new names here, so a folder's name gets no colour of its own.</summary>
        public bool IsFolder { get; }

        public bool Faint => _new is { Stays: true };

        public string Words => Name.Length == 0 ? OldName : Faint ? $"{OldName} stays" : $"{OldName} to {Name}";

        public string? Whole => Name.Length == 0 ? null : Problem.Length == 0 ? Name : $"{Name}\n{Problem}";

        public TextEffectCollection NewParts =>
            [.. _parts.Select(part => new TextEffect(null, accent, null, part.From, part.Count))];

        /// <summary>Null when no new name can be worked out.</summary>
        public void Show(NewName? name)
        {
            _new = name;
            _parts = [];
            Name = string.Empty;
            Problem = FileWords.Visible(name?.Problem ?? string.Empty);
            if (name is not null)
            {
                // Each part is made visible by itself, so the positions stay right: a line break in a name is then four
                // characters.
                var shown = new System.Text.StringBuilder();
                int at = 0;
                foreach ((int from, int count) in name.New)
                {
                    _ = shown.Append(FileWords.Visible(name.Text[at..from]));
                    string part = FileWords.Visible(name.Text.Substring(from, count));
                    _parts.Add((shown.Length, part.Length));
                    _ = shown.Append(part);
                    at = from + count;
                }

                _ = shown.Append(FileWords.Visible(name.Text[at..]));

                // A folder's slash or a link's arrow, as behind the old name.
                Name = shown.Append(OldName.AsSpan(FileWords.Visible(File.Name).Length)).ToString();
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }

        /// <summary>What became of it; null: it was not to be renamed.</summary>
        public void Take(Renaming? tried)
        {
            NewName? wanted = _new;
            if (tried is not null && tried.Now != File.Name)
            {
                _row = new FilePane.FileRow(File with { Name = tried.Now }, up: false, local, DateTime.Now);
            }

            Show(tried is null || (tried.Now == tried.To && tried.Problem.Length == 0)
                ? new NewName(File.Name, [], Stays: true, string.Empty)
                : new NewName(tried.To, wanted?.Text == tried.To ? wanted.New : [], Stays: false, tried.Problem));
        }
    }
}
