using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// Import as a sheet over the content area (PLAN.md 4.3, SCREENS.md 7.7): the
/// source picker, the preview and the passphrase, moved from the Sessions page.
/// A sheet is not light-dismissed: only Cancel, Escape, or the
/// import itself closes it, so a stray click never loses the preview.
/// </summary>
public partial class ImportSheet : UserControl
{
    private ImportRow[] _importRows = [];

    /// <summary>What <see cref="_importRows"/> were planned from: a click plans them again when the saved sessions changed.</summary>
    private IReadOnlyList<ImportCandidate> _candidates = [];

    /// <summary>The sheet itself sets ticks, one or 2,000: it is brought up to date once, after them.</summary>
    private bool _ticking;

    /// <summary>How many of an opened file's passwords are for sessions that are already saved and have none here.</summary>
    private int _passwordsLeft;

    /// <summary>What stands where the rows would be when there are none.</summary>
    private string _nothing = string.Empty;
    private readonly SavedSessionStore _store = new();
    private IReadOnlyList<SavedSession> _sessions = [];
    private bool _readOnly;
    private ImportSource _importSource = ImportSource.SshConfig;
    private string[] _importPaths = [];
    private bool _choosingSource;
    private SessionSecrets? _importSecrets;
    private SessionExchangeFile? _exchange;
    private ProfilePreview? _profilePreview;
    private bool _updatingParts;

    public ImportSheet()
    {
        InitializeComponent();
        _choosingSource = true;
        foreach (ImportSource source in SessionImport.Sources)
        {
            _ = ImportSourceCombo.Items.Add(SessionImport.SourceName(source));
        }

        _choosingSource = false;
    }

    /// <summary>Cancel, Escape, or a finished import: close the sheet.</summary>
    public event Action? Done;

    /// <summary>What the sheet did, for the drawer's message line; null when it was cancelled.</summary>
    public SheetResult? Result { get; private set; }

    /// <summary>The source picked now, or the one <see cref="Result"/> is about.</summary>
    internal ImportSource Source => _importSource;

    /// <summary>The drawer opened the sheet: a fresh preview against the file as it is now.</summary>
    private int _generation;
    private bool _scanning;

    /// <summary>The passphrase's key derivation runs off the window's thread (vetting H-2).</summary>
    private bool _decrypting;

    /// <summary>Which decrypt is current: only it clears <see cref="_decrypting"/> (vetting R45-3).</summary>
    private int _decryptRun;
    private string _scanMessage = string.Empty;

    public void Start(ImportSource source = ImportSource.SshConfig)
    {
        Result = null;
        _generation++;
        _decryptRun++;
        _decrypting = false;
        _sessions = [];
        _readOnly = false;
        _importPaths = [];
        _importSource = source;
        _importSecrets = null;
        _exchange = null;
        _profilePreview = null;
        ImportFilePassphraseField.Clear();
        _updatingParts = true;
        ImportEverythingCheck.IsChecked = false;
        ImportSessionsPart.IsChecked = false;
        ImportPasswordsPart.IsChecked = false;
        ImportSettingsPart.IsChecked = false;
        ImportKeysPart.IsChecked = false;
        ImportCommandsPart.IsChecked = false;
        ImportLayoutsPart.IsChecked = false;
        _updatingParts = false;
        _choosingSource = true;
        ImportSourceCombo.SelectedIndex = SessionImport.Sources.ToList().IndexOf(_importSource);
        _choosingSource = false;
        ImportFolderField.Text = SessionImport.DefaultFolder(_importSource);
        _scanning = true;
        _scanMessage = $"reading {SessionImport.SourceName(_importSource)}…";
        UpdateImportState();
        RefreshImport();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ImportFolderField.Focus());
    }

    private void Sheet_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape && FileView.IsHeld(e))
        {
            e.Handled = true; // down since the menu, a list or a field took it: it neither imports nor closes
            return;
        }

        if (e.Key != Key.Escape || ImportSourceCombo.IsDropDownOpen)
        {
            return;
        }

        e.Handled = true;
        if (Keyboard.FocusedElement is PasswordBox { Password.Length: > 0 } passphrase)
        {
            passphrase.Clear(); // the next Escape closes the sheet
            return;
        }

        Cancel();
    }

    internal void Cancel()
    {
        _generation++;
        _scanning = false;
        _decryptRun++;
        _decrypting = false;
        _importSecrets = null;
        _exchange = null;
        _profilePreview = null;
        ImportPassphraseField.Clear();
        ImportFilePassphraseField.Clear();
        Result = null;
        Done?.Invoke();
    }

    private void ImportSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_choosingSource || ImportSourceCombo.SelectedIndex < 0)
        {
            return;
        }

        _importSource = SessionImport.Sources[ImportSourceCombo.SelectedIndex];
        _importPaths = [];
        ImportFolderField.Text = SessionImport.DefaultFolder(_importSource);
        RefreshImport();
    }

    private void ImportBrowse_Click(object sender, RoutedEventArgs e)
    {
        Window? owner = OwnerWindow();
        if (SessionImport.BrowsesFolder(_importSource))
        {
            var folder = new OpenFolderDialog { Title = SessionImport.BrowseTitle(_importSource) };
            string before = Environment.CurrentDirectory; // this dialog has no RestoreDirectory
            bool chose = (owner is null ? folder.ShowDialog() : folder.ShowDialog(owner)) == true;
            if (Directory.Exists(before))
            {
                Environment.CurrentDirectory = before;
            }

            if (chose)
            {
                _importPaths = [folder.FolderName];
                RefreshImport();
            }

            return;
        }

        var dialog = new OpenFileDialog
        {
            RestoreDirectory = true,
            CheckFileExists = true,
            Filter = SessionImport.BrowseFilter(_importSource),
            Multiselect = SessionImport.BrowsesFiles(_importSource),
        };
        bool? chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (chosen == true)
        {
            _importPaths = dialog.FileNames;
            RefreshImport();
        }
    }

    private Window? OwnerWindow() => Window.GetWindow(this) ?? Application.Current?.MainWindow;

    /// <summary>Reads the chosen source again and plans its rows against the saved sessions.</summary>
    private void RefreshImport()
    {
        _ = RefreshImportAsync(++_generation);
    }

    private async Task RefreshImportAsync(int generation)
    {
        // A decrypt still running belongs to the rows this scan replaces: its
        // result is dropped, and the sheet is not left on "decrypting…" (vetting R45-3).
        _decryptRun++;
        _decrypting = false;
        _importSecrets = null;
        _exchange = null;
        _profilePreview = null;
        ImportFilePassphraseField.Clear();
        ImportPassphraseField.Clear();
        ImportPasswordsCheck.IsChecked = true;
        _updatingParts = true;
        ImportEverythingCheck.IsChecked = false;
        ImportSessionsPart.IsChecked = false;
        ImportPasswordsPart.IsChecked = false;
        ImportSettingsPart.IsChecked = false;
        ImportKeysPart.IsChecked = false;
        ImportCommandsPart.IsChecked = false;
        ImportLayoutsPart.IsChecked = false;
        _updatingParts = false;
        _nothing = ImportGlobalNotes.Text = string.Empty;
        ShowRows(_sessions, [], new Preview([], 0));
        bool needsPath = SessionImport.NeedsPath(_importSource);
        bool canBrowse = SessionImport.CanBrowse(_importSource);
        ImportBrowseButton.Visibility = canBrowse ? Visibility.Visible : Visibility.Collapsed;
        ImportPathText.Text = _importPaths.Length switch
        {
            0 => string.Empty,
            1 => _importPaths[0],
            // Chosen from search results, they can lie in several folders.
            int count => _importPaths.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                ? $"{count} files in {Path.GetDirectoryName(_importPaths[0])}"
                : $"{count} files",
        };
        if (needsPath && _importPaths.Length == 0)
        {
            _scanning = false;
            _nothing = ImportGlobalNotes.Text = SessionImport.BrowsesFiles(_importSource)
                ? "choose one or more files with Browse…"
                : "choose a file with Browse…";
            UpdateImportState();
            return;
        }

        ImportSource source = _importSource;
        string[] paths = _importPaths;
        _scanning = true;
        _scanMessage = $"reading {SessionImport.SourceName(source)}…";
        UpdateImportState();
        (SavedSessionLoadResult Loaded, ImportResult Result, Preview Preview) work;
        try
        {
            work = await Task.Run(() =>
            {
                SavedSessionLoadResult loaded = _store.Load();
                ImportResult result;
                try
                {
                    result = SessionImport.Load(source, paths);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    result = new ImportResult([], [ex.Message]);
                }

                return (loaded, result, PlanNextTo(loaded.Sessions, result.Candidates, null));
            });
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // A scan that throws leaves "reading …" and says why (vetting H-7).
            if (generation == _generation)
            {
                _scanning = false;
                _nothing = ImportGlobalNotes.Text = $"the scan stopped: {ex.Message}";
                UpdateImportState();
            }

            return;
        }

        if (generation != _generation)
        {
            return;
        }

        _readOnly = work.Loaded.Error is not null;
        _scanning = false;
        ImportGlobalNotes.Text = string.Join(" · ", work.Result.Notes);
        _nothing = work.Result.Exchange is null ? ImportGlobalNotes.Text : NoSessions;
        _importSecrets = work.Result.Secrets;
        if (work.Result.Exchange is { Sealed: not null } sealedFile)
        {
            _exchange = sealedFile;
            _profilePreview = null;
            ImportFilePassphraseField.Clear();
            AskForImportFilePassphrase();
        }
        else
        {
            _exchange = null;
            _profilePreview = null;
        }

        ShowRows(work.Loaded.Sessions, work.Result.Candidates, work.Preview);
    }

    private const string NoSessions = "no sessions in the file";

    /// <summary>
    /// The rows next to the <paramref name="saved"/> sessions. Whether a password is saved here is asked now, once,
    /// not at every tick.
    /// </summary>
    private static Preview PlanNextTo(
        IReadOnlyList<SavedSession> saved,
        IReadOnlyList<ImportCandidate> candidates,
        IReadOnlyDictionary<string, string>? passwords)
    {
        IReadOnlyList<PlannedImport> plan = SessionImport.Plan(saved, candidates);
        int left = passwords is null
            ? 0
            : SessionImport.PasswordsFor(SessionImport.Apply(plan, [], saved), plan, passwords).Passwords.Keys.Count(target => !SavedPasswords.Exists(target));
        return new Preview(plan, left);
    }

    /// <summary>Shows the rows, new ones ticked, or, for the same <paramref name="candidates"/> planned again, as they were ticked.</summary>
    private void ShowRows(IReadOnlyList<SavedSession> saved, IReadOnlyList<ImportCandidate> candidates, Preview preview, bool again = false)
    {
        ImportRow[] before = _importRows;
        _sessions = saved;
        _candidates = candidates;
        _passwordsLeft = preview.PasswordsLeft;
        ImportRow[] rows = [.. preview.Plan.Select(planned => new ImportRow(planned))];
        for (int i = 0; i < rows.Length; i++)
        {
            // One row for each candidate, in their order. A row that has become new or already saved is another choice.
            PlannedImport planned = rows[i].Planned;
            bool kept = again && before[i].Planned.CanSelect == planned.CanSelect && before[i].Planned.AlreadySaved == planned.AlreadySaved;
            rows[i].Selected = kept ? before[i].Selected : planned.CanSelect && !planned.AlreadySaved;
            rows[i].PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ImportRow.Selected) && !_ticking)
                {
                    TicksChanged();
                }
            };
        }

        // Set once: one change of the list, not one for each row (vetting H-10).
        _importRows = rows;
        ImportList.ItemsSource = rows;
        TicksChanged();
    }

    private void Tick(IReadOnlyList<SheetRow> rows, bool selected)
    {
        _ticking = true;
        foreach (SheetRow row in rows)
        {
            row.Selected = selected;
        }

        _ticking = false;
        TicksChanged();
    }

    /// <summary>The rows' lines, the header's box and the action follow the ticks (PLAN.md 4.3).</summary>
    private void TicksChanged()
    {
        IReadOnlyList<IReadOnlyList<string>> notes = SessionImport.NotesNow(
            [.. _importRows.Select(row => row.Planned)],
            [.. _importRows.Where(row => row.Selected).Select(row => row.Planned)],
            _sessions);
        for (int i = 0; i < _importRows.Length; i++)
        {
            // An already saved one does nothing new until it is ticked.
            ImportRow row = _importRows[i];
            row.Say(row.Planned.AlreadySaved && !row.Selected ? [] : row.Planned.Does, notes[i]);
        }

        ImportRow[] fresh = NewRows();
        _ticking = true;
        ImportAllCheck.IsChecked = SheetTable.StateOf(fresh);
        ImportAllCheck.IsEnabled = fresh.Length > 0;
        _ticking = false;
        UpdateImportState();
    }

    /// <summary>The rows the header's box is about: one that replaces a saved session's settings is ticked by hand.</summary>
    private ImportRow[] NewRows() => [.. _importRows.Where(row => row.CanSelect && !row.Planned.AlreadySaved)];

    /// <summary>Whatever the box became by the click, the rows say what it does: from in between it ticks them all.</summary>
    private void ImportAll_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ticking)
        {
            ImportRow[] fresh = NewRows();
            Tick(fresh, SheetTable.StateOf(fresh) != true);
        }
    }

    private void ImportList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (SheetTable.RowsForSpace(ImportList, e) is [{ } first, ..] rows)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                Tick(rows, !first.Selected);
            }
        }
    }

    /// <summary>The columns share the table's width, so none is out of sight; the key has the rest.</summary>
    private void ImportList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double box = 32;
        const double port = 56;
        const double auth = 80;

        // 4: the headings' edges; 11: the scroll bar.
        double room = Math.Max(0, ImportList.ActualWidth - 4 - 11 - box - port - auth);
        (NameColumn.Width, FolderColumn.Width, HostColumn.Width, UserColumn.Width) =
            (Math.Floor(room * 0.2), Math.Floor(room * 0.14), Math.Floor(room * 0.28), Math.Floor(room * 0.16));
        (PortColumn.Width, AuthColumn.Width) = (port, auth);
        KeyColumn.Width = room - NameColumn.Width - FolderColumn.Width - HostColumn.Width - UserColumn.Width;
    }

    /// <summary>A cell's tooltip is its whole text: not for one that can be read as it is.</summary>
    private void Cell_ToolTipOpening(object sender, ToolTipEventArgs e) => e.Handled = sender is TextBlock cell && !FilePane.IsCut(cell);

    /// <summary>
    /// The notes get what a table of four rows and the other rows, the parts on two lines, leave of the sheet's
    /// inside, and scroll beyond it. In the smallest window that is six lines.
    /// </summary>
    private void Rows_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ImportGlobalScroll.MaxHeight = ImportProfileScroll.MaxHeight = Math.Max(84, e.NewSize.Height - 358);

    private void ImportPasswordsCheck_Changed(object sender, RoutedEventArgs e) => UpdateImportState();

    /// <summary>
    /// Decrypts the file's passwords for a click, on the thread pool: the key
    /// derivation is hundreds of milliseconds at the file's iteration count
    /// (vetting H-2). False means "do not import"; the sheet has said why, or
    /// the generation moved on and the result is dropped. The sheet's inputs
    /// are disabled while it runs, and it is left enabled on every path
    /// (vetting R45-3).
    /// </summary>
    private async Task<(bool Decrypted, IReadOnlyDictionary<string, string>? Passwords)> DecryptPasswordsAsync(int generation)
    {
        if (_importSecrets is not { } secrets || ImportPasswordsCheck.IsChecked != true)
        {
            return (true, null);
        }

        if (ImportPassphraseField.Password.Length == 0)
        {
            Say("enter the passphrase the file was exported with, or untick the passwords", "Warn");
            AskForImportPassphrase();
            return (false, null);
        }

        string passphrase = ImportPassphraseField.Password;
        int run = ++_decryptRun;
        _decrypting = true;
        UpdateImportState();
        bool wrong = false;
        try
        {
            IReadOnlyDictionary<string, string> decrypted =
                await Task.Run(() => secrets.Decrypt(passphrase)).ConfigureAwait(true);
            if (generation != _generation)
            {
                return (false, null);
            }

            return (true, decrypted);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            wrong = generation == _generation;
        }
        finally
        {
            if (run == _decryptRun)
            {
                _decrypting = false;
                UpdateImportState();
            }
        }

        // After the state update, or it would be overwritten by the sheet's
        // own message line.
        if (wrong)
        {
            Say("wrong passphrase (or the file is damaged) · nothing was imported", "Bad");
            AskForImportPassphrase();
        }

        return (false, null);
    }

    private void AskForImportPassphrase()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ImportPassphraseField.Focus();
            _ = Keyboard.Focus(ImportPassphraseField);
            ImportPassphraseField.SelectAll();
        });
    }

    /// <summary>
    /// Saves the passwords an import takes from the file (<see cref="SessionImport.PasswordsFor"/>).
    /// A password already saved here is kept, never overwritten.
    /// </summary>
    private static (int Written, List<string> Kept, List<string> Failed) WritePasswords(IReadOnlyDictionary<string, string> passwords)
    {
        int written = 0;
        var kept = new List<string>();
        var failed = new List<string>();
        foreach ((string target, string password) in passwords)
        {
            if (SavedPasswords.Read(target) is { } existing)
            {
                if (!string.Equals(existing, password, StringComparison.Ordinal))
                {
                    kept.Add(target);
                }

                continue;
            }

            // One refusal does not skip the rest: a later import would call
            // them already saved and never bring them (review F071).
            try
            {
                SavedPasswords.Write(target, password);
                written++;
            }
            catch (Win32Exception)
            {
                failed.Add(target);
            }
        }

        return (written, kept, failed);
    }

    private void ImportFolderField_TextChanged(object sender, TextChangedEventArgs e) => UpdateImportState();

    private void ImportParts_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingParts)
        {
            return;
        }

        UpdateImportState();
    }

    private async void ImportDecrypt_Click(object sender, RoutedEventArgs e)
    {
        _ = await DecryptProfileAsync(_generation).ConfigureAwait(true);
    }

    private void ImportFilePassphraseField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (ImportDecryptButton.IsEnabled)
        {
            _ = DecryptProfileAsync(_generation);
        }
    }

    private void AskForImportFilePassphrase()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ImportFilePassphraseField.Focus();
            _ = Keyboard.Focus(ImportFilePassphraseField);
            ImportFilePassphraseField.SelectAll();
        });
    }

    private static string ExportedNote(DateTimeOffset? exported) =>
        exported is { } when ? $"exported {when.ToLocalTime():yyyy-MM-dd HH:mm}" : string.Empty;

    private static ProfilePreview BuildPreview(SessionExchangeFile opened)
    {
        AppSettings current = AppSettings.Current;
        JsonObject settings = opened.Settings ?? new JsonObject();
        string settingsNote = string.Empty;
        string keysNote = string.Empty;
        string commandsNote = string.Empty;
        IReadOnlyList<string> settingsNames = [];
        if (opened.Parts.Contains(ProfilePart.Settings))
        {
            AppSettings after = AppSettings.WithProfile(
                current, settings, AppSettings.NamesOf(ProfilePart.Settings), out IReadOnlyList<string> changed, out IReadOnlyList<string> notRead);
            settingsNote = SessionImport.SettingsNote(current, after, changed, notRead);
            settingsNames = SessionImport.SettingsOrder(changed);
        }

        if (opened.Parts.Contains(ProfilePart.Keys))
        {
            AppSettings after = AppSettings.WithProfile(
                current, settings, AppSettings.NamesOf(ProfilePart.Keys), out IReadOnlyList<string> changed, out IReadOnlyList<string> notRead);
            keysNote = SessionImport.KeysNote(current, after, changed, notRead);
        }

        if (opened.Parts.Contains(ProfilePart.Commands))
        {
            AppSettings after = AppSettings.WithProfile(
                current, settings, AppSettings.NamesOf(ProfilePart.Commands), out _, out IReadOnlyList<string> notRead);
            commandsNote = SessionImport.CommandsNote(current, after, settings, notRead);
        }

        LayoutImportPlan layouts = opened.Parts.Contains(ProfilePart.Layouts)
            ? new SavedLayouts().PlanImport(opened.Layouts)
            : new LayoutImportPlan([], [], [], false);
        HashSet<string> coming = new([.. layouts.Added, .. layouts.Replaced], StringComparer.OrdinalIgnoreCase);
        LastTab[] typed = [.. opened.Layouts
            .Where(layout => coming.Contains(layout.Name))
            .SelectMany(layout => layout.Tabs.Tabs)
            .Where(tab => tab.Session.Length == 0 && tab.Target.Length > 0)];
        return new ProfilePreview(settingsNote, settingsNames, keysNote, commandsNote, layouts, typed);
    }

    private async Task<bool> DecryptProfileAsync(int generation)
    {
        if (_decrypting || _exchange is not { Sealed: not null } || generation != _generation)
        {
            return false;
        }

        SessionExchangeFile sealedFile = _exchange;
        string passphrase = ImportFilePassphraseField.Password;
        int run = ++_decryptRun;
        _decrypting = true;
        UpdateImportState();
        bool wrong = false;
        string? refusal = null;
        try
        {
            IReadOnlyList<SavedSession> existing = _sessions;
            (SessionExchangeFile Opened, Preview Preview, ProfilePreview Profile) work =
                await Task.Run(() =>
                {
                    SessionExchangeFile opened = SessionExchange.Open(sealedFile, passphrase);
                    return (opened, PlanNextTo(existing, opened.Candidates, opened.Passwords), BuildPreview(opened));
                }).ConfigureAwait(true);
            if (generation != _generation)
            {
                return false;
            }

            _exchange = work.Opened;
            _profilePreview = work.Profile;
            _nothing = NoSessions;
            ImportFilePassphraseField.Clear();
            ImportGlobalNotes.Text = ExportedNote(work.Opened.Exported);
            _updatingParts = true;
            ImportEverythingCheck.IsChecked = true;
            _updatingParts = false;
            ShowRows(existing, work.Opened.Candidates, work.Preview);

            // The passphrase's row is gone, and the keyboard with it.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (generation == _generation && LostKeyboard())
                {
                    _ = ImportEverythingCheck.Focus();
                }
            });
            return true;
        }
        catch (CryptographicException)
        {
            wrong = generation == _generation;
        }
        catch (InvalidDataException ex)
        {
            // The passphrase was right; the file breaks a rule, and says which (review F068).
            wrong = generation == _generation;
            refusal = ex.Message;
        }
        finally
        {
            if (run == _decryptRun)
            {
                _decrypting = false;
                UpdateImportState();
            }
        }

        if (wrong)
        {
            Say(refusal is null
                ? "wrong passphrase (or the file is damaged) · nothing was imported"
                : $"{refusal} · nothing was imported", "Bad");
            if (refusal is null)
            {
                AskForImportFilePassphrase();
            }
        }

        return false;
    }

    private static void SetPart(CheckBox box, bool isChecked, bool isEnabled)
    {
        if (box.IsChecked != isChecked)
        {
            box.IsChecked = isChecked;
        }

        box.IsEnabled = isEnabled;
    }

    private List<ProfilePart> TickedProfileParts()
    {
        if (_profilePreview is null || _exchange is not { } opened)
        {
            return [];
        }

        List<ProfilePart> parts = [];
        if (opened.Parts.Contains(ProfilePart.Settings) && ImportSettingsPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Settings);
        }

        if (opened.Parts.Contains(ProfilePart.Keys) && ImportKeysPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Keys);
        }

        if (opened.Parts.Contains(ProfilePart.Commands) && ImportCommandsPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Commands);
        }

        if (opened.Parts.Contains(ProfilePart.Layouts) && ImportLayoutsPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Layouts);
        }

        return parts;
    }

    private string ProfileNotes()
    {
        if (_profilePreview is not { } preview || _exchange is not { } opened)
        {
            return string.Empty;
        }

        List<string> notes = [];
        if (opened.Parts.Contains(ProfilePart.Settings) && ImportSettingsPart.IsChecked == true)
        {
            notes.Add(preview.Settings);
        }

        if (opened.Parts.Contains(ProfilePart.Keys) && ImportKeysPart.IsChecked == true)
        {
            notes.Add(preview.Keys);
        }

        if (opened.Parts.Contains(ProfilePart.Commands) && ImportCommandsPart.IsChecked == true)
        {
            notes.Add(preview.Commands);
        }

        if (opened.Parts.Contains(ProfilePart.Layouts) && ImportLayoutsPart.IsChecked == true)
        {
            notes.Add(LayoutsNote(preview));
        }

        return string.Join(" · ", notes);
    }

    private static string LayoutsNote(ProfilePreview preview)
    {
        LayoutImportPlan plan = preview.Layouts;
        if (plan.TooLarge)
        {
            return "layouts: too large · yours kept";
        }

        List<string> parts = [];
        if (plan.Added.Count > 0)
        {
            parts.Add($"adds {Named(plan.Added)}");
        }

        if (plan.Replaced.Count > 0)
        {
            parts.Add($"replaces {Named(plan.Replaced)}");
        }

        // What a session's own row says, for the tabs that have none.
        if (preview.Targets.Count > 0)
        {
            parts.Add($"with tabs to {Named(preview.Targets)}");
        }

        string[] gateways = [.. preview.Typed.Select(tab => tab.Rdp?.Gateway ?? string.Empty).Where(gateway => gateway.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (gateways.Length > 0)
        {
            parts.Add($"goes through the gateway {Named([.. gateways.Select(SessionImport.Shown)])}, which gets your login");
        }

        if (preview.Typed.Any(tab => tab.Rdp is { Drives: true }))
        {
            parts.Add("shares this PC's drives");
        }

        if (preview.Typed.Any(tab => tab.Rdp is { SmartCards: true }))
        {
            parts.Add("shares smart cards");
        }

        string text = parts.Count > 0 ? $"layouts: {string.Join(" · ", parts)}" : "layouts: nothing changes";
        if (plan.Skipped.Count > 0)
        {
            text += $" · layouts: at most 50 · {plan.Skipped.Count} not imported";
        }

        return text;

        static string Named(IReadOnlyList<string> names) => names.Count > 3
            ? $"{SessionImport.Shown(names[0])}, {SessionImport.Shown(names[1])} and {names.Count - 2} more"
            : string.Join(", ", names.Select(SessionImport.Shown));
    }

    /// <summary>All names the note is about, one a line: the note cuts them.</summary>
    private List<string> ProfileNames()
    {
        List<string> lines = [];
        if (_profilePreview is { } preview)
        {
            Add("settings", preview.SettingsNames, ImportSettingsPart);
            Add("layouts added", preview.Layouts.Added, ImportLayoutsPart);
            Add("layouts replaced", preview.Layouts.Replaced, ImportLayoutsPart);
            Add("layouts have tabs to", preview.Targets, ImportLayoutsPart);
        }

        return lines;

        void Add(string what, IReadOnlyList<string> names, CheckBox part)
        {
            if (names.Count > 0 && part.IsChecked == true)
            {
                lines.Add($"{what}:");
                lines.AddRange(names.Select(name => $"  {SessionImport.Shown(name)}"));
            }
        }
    }

    private void UpdateImportState()
    {
        if (ImportSessionsButton is null)
        {
            return;
        }

        bool opened = _profilePreview is not null && _exchange is not null;
        bool sealedWaiting = _exchange is { Sealed: not null };
        bool sessionsTicked = true;
        if (opened)
        {
            bool everything = ImportEverythingCheck.IsChecked == true;
            bool sessionsHeld = _exchange!.Parts.Contains(ProfilePart.Sessions);
            bool passwordsHeld = _exchange.Parts.Contains(ProfilePart.Passwords);
            bool settingsHeld = _exchange.Parts.Contains(ProfilePart.Settings);
            bool keysHeld = _exchange.Parts.Contains(ProfilePart.Keys);
            bool commandsHeld = _exchange.Parts.Contains(ProfilePart.Commands);
            bool layoutsHeld = _exchange.Parts.Contains(ProfilePart.Layouts);
            _updatingParts = true;
            try
            {
                if (everything)
                {
                    SetPart(ImportSessionsPart, sessionsHeld, false);
                    SetPart(ImportPasswordsPart, passwordsHeld, false);
                    SetPart(ImportSettingsPart, settingsHeld, false);
                    SetPart(ImportKeysPart, keysHeld, false);
                    SetPart(ImportCommandsPart, commandsHeld, false);
                    SetPart(ImportLayoutsPart, layoutsHeld, false);
                }
                else
                {
                    bool passwordsAvailable = passwordsHeld && sessionsHeld && ImportSessionsPart.IsChecked == true;
                    SetPart(ImportSessionsPart, sessionsHeld && ImportSessionsPart.IsChecked == true, sessionsHeld);
                    SetPart(ImportPasswordsPart, passwordsAvailable && ImportPasswordsPart.IsChecked == true, passwordsAvailable);
                    SetPart(ImportSettingsPart, settingsHeld && ImportSettingsPart.IsChecked == true, settingsHeld);
                    SetPart(ImportKeysPart, keysHeld && ImportKeysPart.IsChecked == true, keysHeld);
                    SetPart(ImportCommandsPart, commandsHeld && ImportCommandsPart.IsChecked == true, commandsHeld);
                    SetPart(ImportLayoutsPart, layoutsHeld && ImportLayoutsPart.IsChecked == true, layoutsHeld);
                }
            }
            finally
            {
                _updatingParts = false;
            }

            sessionsTicked = sessionsHeld && ImportSessionsPart.IsChecked == true;
        }

        ImportDecryptRow.Visibility = sealedWaiting ? Visibility.Visible : Visibility.Collapsed;
        ImportPartsRow.Visibility = opened ? Visibility.Visible : Visibility.Collapsed;
        ImportProfileScroll.Visibility = opened && SessionExchange.IsProfile(_exchange!.Parts) ? Visibility.Visible : Visibility.Collapsed;
        ImportProfileNotes.Text = opened ? ProfileNotes() : string.Empty;
        List<string> names = ProfileNames();
        ImportNamesTip.ItemsSource = names;
        ToolTipService.SetIsEnabled(ImportProfileNotes, names.Count > 0);
        AutomationProperties.SetHelpText(ImportProfileNotes, string.Join("\n", names));
        ImportPasswordsRow.Visibility = _importSecrets is null ? Visibility.Collapsed : Visibility.Visible;

        ImportEmpty.Text = _nothing;
        ImportEmpty.Visibility = _importRows.Length == 0 && !_scanning && !sealedWaiting && _nothing.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        int selected = _importRows.Count(row => row.Selected);
        int replaced = _importRows.Count(row => row.Selected && row.Planned.AlreadySaved);
        bool onlyPasswords = selected == 0 && BringsPasswords(sessionsTicked);
        string folder = ImportFolderField.Text.Trim();
        bool folderValid = !sessionsTicked || (folder.Length <= 40 && !folder.Any(char.IsControl));
        bool limit = _sessions.Count + selected - replaced > SavedSessionStore.MaxSessions;
        bool profileTicked = opened && TickedProfileParts().Count > 0;
        bool actionEnabled = !_scanning && !_decrypting && !sealedWaiting && folderValid &&
            (!sessionsTicked || (!_readOnly && !limit)) && ((sessionsTicked && (selected > 0 || onlyPasswords)) || profileTicked);
        string label =
            profileTicked ? "Import Profile" + ReplacedNote(sessionsTicked ? replaced : 0)
            : onlyPasswords ? !opened ? "Import Passwords" : _passwordsLeft == 1 ? "Import 1 Password" : $"Import {_passwordsLeft} Passwords"
            : (selected == 1 ? "Import 1 Session" : $"Import {selected} Sessions") + ReplacedNote(replaced);
        ImportSessionsButton.Content = "_" + label;
        AutomationProperties.SetName(ImportSessionsButton, label);
        ImportSessionsButton.IsEnabled = actionEnabled;
        ImportCancelButton.IsEnabled = !_decrypting;

        // What the import reads stays as it was clicked while the passphrase
        // is checked (vetting R45-3).
        ImportSourceCombo.IsEnabled = !_decrypting;
        ImportBrowseButton.IsEnabled = !_decrypting;
        ImportList.IsEnabled = !_decrypting && sessionsTicked && !sealedWaiting;
        ImportFolderField.IsEnabled = !_decrypting && sessionsTicked && !sealedWaiting;
        ImportPasswordsCheck.IsEnabled = !_decrypting;
        ImportPassphraseField.IsEnabled = !_decrypting && ImportPasswordsCheck.IsChecked == true;
        ImportFilePassphraseField.IsEnabled = !_decrypting;
        ImportDecryptButton.IsEnabled = !_decrypting;
        ImportMessage.Foreground = (Brush)FindResource(_scanning || _decrypting ? "Dim" : "Bad");
        ImportMessage.Text = _scanning
            ? _scanMessage
            : _decrypting
                ? "decrypting…"
                : sessionsTicked && _readOnly
                    ? "saved sessions could not be read · fix sessions.json first"
                    : sessionsTicked && limit
                        ? "2,000 saved sessions is the limit"
                        : folderValid
                            ? string.Empty
                            : "folder must be 0–40 characters and contain no control characters";
    }

    /// <summary>What a click met: <c>Bad</c> for what stopped it, <c>Warn</c> for what the user has to do first.</summary>
    private void Say(string text, string tone)
    {
        ImportMessage.Text = text;
        ImportMessage.Foreground = (Brush)FindResource(tone);
        Live.Announce(ImportMessage);
    }

    private static string ReplacedNote(int replaced) => replaced > 0 ? $" · {replaced} replaced" : string.Empty;

    /// <summary>
    /// Whether a click with no session ticked brings passwords for sessions that are already saved. In a version 2
    /// file nobody knows whose it has before the passphrase.
    /// </summary>
    private bool BringsPasswords(bool sessionsTicked) =>
        sessionsTicked && (_profilePreview is not null
            ? ImportPasswordsPart.IsChecked == true && _passwordsLeft > 0
            : _importSecrets is not null && ImportPasswordsCheck.IsChecked == true && _importRows.Any(row => row.Planned.AlreadySaved));

    /// <summary>
    /// False when the preview is not true any more, because the saved sessions changed while the sheet was open: it
    /// is made again, and the user looks at it before anything is written.
    /// </summary>
    private async Task<bool> PreviewHoldsAsync()
    {
        SavedSessionLoadResult now = _store.LoadIfChanged();
        if (now.Error is not null)
        {
            Say("saved sessions could not be read · fix sessions.json first", "Bad");
            return false;
        }

        if (now.Sessions.SequenceEqual(_sessions))
        {
            return true;
        }

        // Off the window's thread, as the first time: a key on a drive that is gone takes Windows a while to miss.
        int generation = _generation;
        IReadOnlyList<ImportCandidate> candidates = _candidates;
        IReadOnlyDictionary<string, string>? passwords = _exchange?.Passwords;
        _scanning = true;
        _scanMessage = "reading the saved sessions…";
        if (ImportSessionsButton.IsKeyboardFocused)
        {
            // It goes off: Escape still cancels from the table, and a held Enter does nothing there.
            _ = ImportList.Focus();
        }

        UpdateImportState();
        Preview preview;
        try
        {
            preview = await Task.Run(() => PlanNextTo(now.Sessions, candidates, passwords)).ConfigureAwait(true);
        }
        finally
        {
            if (generation == _generation)
            {
                _scanning = false;
            }
        }

        if (generation != _generation)
        {
            return false;
        }

        _readOnly = false;
        ShowRows(now.Sessions, candidates, preview, again: true);
        Say("the saved sessions changed · look at the preview again", "Warn");

        // The button was off meanwhile, and gave the keyboard to the table.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (generation == _generation && (LostKeyboard() || ImportList.IsKeyboardFocused))
            {
                _ = (ImportSessionsButton.IsEnabled ? ImportSessionsButton : ImportCancelButton).Focus();
            }
        });
        return false;
    }

    /// <summary>Whether the sheet had the keyboard and lost it: not when the user is in another window by now.</summary>
    private bool LostKeyboard() => !IsKeyboardFocusWithin && Window.GetWindow(this) is { IsActive: true };

    private async void ImportSessions_Click(object sender, RoutedEventArgs e)
    {
        bool openedProfile = _profilePreview is not null && _exchange is not null;
        SessionExchangeFile? opened = openedProfile ? _exchange : null;
        bool sessionsTicked = !openedProfile ||
            (opened!.Parts.Contains(ProfilePart.Sessions) && ImportSessionsPart.IsChecked == true);
        bool passwordsTicked = openedProfile
            ? opened!.Parts.Contains(ProfilePart.Passwords) && sessionsTicked && ImportPasswordsPart.IsChecked == true
            : _importSecrets is not null && ImportPasswordsCheck.IsChecked == true;
        List<ProfilePart> tickedProfile = openedProfile ? [.. TickedProfileParts()] : [];
        bool anyTicked = sessionsTicked && _importRows.Any(row => row.Selected);
        bool onlyPasswords = !anyTicked && tickedProfile.Count == 0 && BringsPasswords(sessionsTicked);
        if (!anyTicked && !onlyPasswords && tickedProfile.Count == 0)
        {
            Say("nothing ticked to import", "Warn");
            return;
        }

        // The passphrase is checked first: a wrong one writes nothing. Its
        // key derivation runs off the window's thread (vetting H-2).
        (bool decrypted, IReadOnlyDictionary<string, string>? passwords) =
            await DecryptPasswordsAsync(_generation).ConfigureAwait(true);
        if (!decrypted || (sessionsTicked && !await PreviewHoldsAsync().ConfigureAwait(true)))
        {
            return;
        }

        if (openedProfile)
        {
            passwords = passwordsTicked
                ? opened!.Passwords ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : null;
        }

        // Sessions that bring a folder keep it; the field is for the rest.
        IReadOnlyList<PlannedImport> planned = [.. _importRows.Select(row => row.Planned)];
        IReadOnlyList<PlannedImport> ticked = sessionsTicked ? [.. _importRows.Where(row => row.Selected).Select(row => row.Planned)] : [];
        ImportOutcome outcome = SessionImport.Apply(planned, ticked, _sessions, ImportFolderField.Text.Trim());
        IReadOnlyList<SavedSession> sessions = outcome.Sessions;
        IReadOnlyList<SavedSession> additions = outcome.Added;
        foreach (SavedSession session in additions.Concat(outcome.Replaced))
        {
            if (!SavedSession.TryValidate(session, sessions, out string error))
            {
                Say($"{session.Name}: {error}", "Bad");
                return;
            }
        }

        string baseResult = onlyPasswords ? "no password imported"
            : sessionsTicked ? $"imported {additions.Count + outcome.Replaced.Count} session(s){ReplacedNote(outcome.Replaced.Count)}"
            : "imported the profile";
        List<string> pieces = [];
        List<string> failures = [];
        if (additions.Count + outcome.Replaced.Count > 0)
        {
            // The new folders' colours from a profile go in the same one write.
            Dictionary<string, string>? colours = openedProfile && additions.Count > 0 && opened!.FolderColours.Count > 0
                ? additions
                    .Select(session => session.Folder)
                    .Where(name => name.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(name => opened.FolderColours.TryGetValue(name, out string? colour) && colour.Length > 0)
                    .ToDictionary(name => name, name => opened.FolderColours[name], StringComparer.OrdinalIgnoreCase)
                : null;
            try
            {
                _store.Save(sessions, colours);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Say(ex.Message, "Bad");
                return;
            }

            // Said, with the address: the jump host came back by its name, and may be another computer.
            (List<string> moved, List<string> notMoved) = SavedPasswords.FollowReturnedJumpHosts(sessions);
            if (moved.Count > 0)
            {
                pieces.Add($"your saved password is now used for {Names(moved)}");
            }

            if (notMoved.Count > 0)
            {
                failures.Add($"but the password for {Names(notMoved)} could not be saved");
            }
        }

        if (passwords is not null)
        {
            try
            {
                (IReadOnlyDictionary<string, string> taken, int unused, int leftOut) = SessionImport.PasswordsFor(outcome, planned, passwords);
                (int written, List<string> kept, List<string> failed) = WritePasswords(taken);
                if (onlyPasswords && written > 0)
                {
                    baseResult = "imported the passwords";
                }

                pieces.Add($"{written} saved password(s)");
                if (unused > 0)
                {
                    pieces.Add(unused == 1
                        ? "1 password in the file belongs to none of its sessions here"
                        : $"{unused} passwords in the file belong to none of its sessions here");
                }

                if (leftOut > 0)
                {
                    pieces.Add(leftOut == 1
                        ? "1 password in the file left out · its session here goes another way than the file's"
                        : $"{leftOut} passwords in the file left out · their sessions here go another way than the file's");
                }

                if (kept.Count > 0)
                {
                    pieces.Add($"kept your saved password for {Names(kept)}");
                }

                if (failed.Count > 0)
                {
                    failures.Add($"but the password for {Names(failed)} could not be saved");
                }
            }
            catch (Win32Exception ex)
            {
                failures.Add($"but {ex.Message}");
            }
        }

        bool settingsLast = false;
        if (openedProfile && opened!.Settings is { } incomingSettings)
        {
            List<ProfilePart> settingsParts = [.. tickedProfile.Where(part =>
                part is ProfilePart.Settings or ProfilePart.Keys or ProfilePart.Commands)];
            if (settingsParts.Count > 0)
            {
                List<string> namesToImport = [];
                foreach (ProfilePart part in settingsParts)
                {
                    namesToImport.AddRange(AppSettings.NamesOf(part));
                }

                AppSettings before = AppSettings.Current;
                AppSettings after = before;
                IReadOnlyList<string> changedSettings = [];
                bool written = true;
                bool failed = false;
                try
                {
                    written = AppSettings.Update(latest =>
                    {
                        after = AppSettings.WithProfile(
                            latest,
                            incomingSettings,
                            namesToImport,
                            out IReadOnlyList<string> changed,
                            out _);
                        changedSettings = changed;
                        return after;
                    }, out _);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed = true;
                    failures.Add($"settings could not be saved: {ex.Message}");
                }

                if (!failed)
                {
                    MainWindow.SettingsChanged(before, after);
                    if (changedSettings.Count > 0)
                    {
                        pieces.Add($"{changedSettings.Count} setting(s) changed");
                    }

                    settingsLast = !written;
                }
            }
        }

        if (openedProfile && tickedProfile.Contains(ProfilePart.Layouts))
        {
            try
            {
                // A layout follows its sessions' renames, as a jump host does:
                // `db` imported as `db (2)` is opened as `db (2)` (review F072).
                IReadOnlyDictionary<string, string> renames = outcome.Names;
                SavedLayout[] layouts = [.. opened!.Layouts.Select(layout => layout with
                {
                    Tabs = layout.Tabs with
                    {
                        Tabs =
                        [
                            .. layout.Tabs.Tabs.Select(tab => tab with
                            {
                                Session = renames.GetValueOrDefault(tab.Session, tab.Session),
                                Jump = renames.GetValueOrDefault(tab.Jump, tab.Jump),
                            }),
                        ],
                    },
                })];
                LayoutImportPlan plan = new SavedLayouts().Import(layouts);
                if (plan.Added.Count > 0 || plan.Replaced.Count > 0)
                {
                    pieces.Add($"{plan.Added.Count} layout(s) added, {plan.Replaced.Count} replaced");
                }

                if (plan.Skipped.Count > 0)
                {
                    failures.Add($"layouts: at most 50 · {plan.Skipped.Count} not imported");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failures.Add($"layouts could not be saved: {ex.Message}");
            }
        }

        if (settingsLast)
        {
            pieces.Add("settings last until the app closes");
        }

        if (!sessionsTicked && pieces.Count == 0 && failures.Count > 0)
        {
            baseResult = "the profile was not imported";
        }

        pieces.AddRange(failures);
        Result = new SheetResult("import", baseResult, string.Join("\n", pieces));
        ImportPassphraseField.Clear();
        ImportFilePassphraseField.Clear();
        _importSecrets = null;
        _exchange = null;
        _profilePreview = null;
        Done?.Invoke();
    }

    /// <summary>At most ten names, then how many more: the result has no scroll bar, and its button is under the text.</summary>
    private static string Names(List<string> names) =>
        string.Join(", ", names.Take(10)) + (names.Count > 10 ? $" and {names.Count - 10} more" : string.Empty);

    private void ImportCancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private sealed record ProfilePreview(
        string Settings,
        IReadOnlyList<string> SettingsNames,
        string Keys,
        string Commands,
        LayoutImportPlan Layouts,
        IReadOnlyList<LastTab> Typed)
    {
        /// <summary>The addresses typed into tabs of the layouts that come in: no row of the table has them.</summary>
        public IReadOnlyList<string> Targets { get; } = [.. Typed.Select(tab => tab.Target).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The planned rows, and <see cref="_passwordsLeft"/>.</summary>
    private sealed record Preview(IReadOnlyList<PlannedImport> Plan, int PasswordsLeft);

    /// <summary>The session as it would be saved (its folder still empty when it came without one).</summary>
    private sealed class ImportRow(PlannedImport planned) : SheetRow(planned.Session)
    {
        public PlannedImport Planned { get; } = planned;

        public string KeyDisplay => Session.Auth == SavedSessionAuth.Key ? SessionImport.Shown(Session.KeyDisplay) : string.Empty;

        public override bool CanSelect => Planned.CanSelect;

        public override bool IsRefused => !Planned.CanSelect && !Planned.AlreadySaved;
    }
}
