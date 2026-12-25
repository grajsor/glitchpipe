using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// Import as a sheet over the content area (PLAN.md 4.3, SCREENS.md 7.7): the
/// source picker, the preview and the passphrase, moved from the Sessions page.
/// A sheet is not light-dismissed: only Cancel, Escape outside a field, or the
/// import itself closes it, so a stray click never loses the preview.
/// </summary>
public partial class ImportSheet : UserControl
{
    private ObservableCollection<ImportRow> _importRows = [];
    private readonly SavedSessionStore _store = new();
    private IReadOnlyList<SavedSession> _sessions = [];
    private bool _readOnly;
    private ImportSource _importSource = ImportSource.SshConfig;
    private string? _importPath;
    private bool _choosingSource;
    private SessionSecrets? _importSecrets;
    private SessionExchangeFile? _exchange;
    private ProfilePreview? _profilePreview;
    private bool _updatingParts;

    public ImportSheet()
    {
        InitializeComponent();
        ImportList.ItemsSource = _importRows;
        _choosingSource = true;
        foreach (ImportSource source in SessionImport.Sources)
        {
            _ = ImportSourceCombo.Items.Add(SessionImport.SourceName(source));
        }

        _choosingSource = false;
    }

    /// <summary>Cancel, Escape outside a field, or a finished import: close the sheet.</summary>
    public event Action? Done;

    /// <summary>What the sheet did, for the drawer's message line; null when it was cancelled.</summary>
    public SheetResult? Result { get; private set; }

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
        _importPath = null;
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
        if (e.Key != Key.Escape || ImportSourceCombo.IsDropDownOpen)
        {
            return;
        }

        if (Keyboard.FocusedElement is TextBox or PasswordBox)
        {
            e.Handled = true; // a field keeps its text: Escape there is not brought to the drawer
            return;
        }

        e.Handled = true;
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
        _importPath = null;
        ImportFolderField.Text = SessionImport.DefaultFolder(_importSource);
        RefreshImport();
    }

    private void ImportBrowse_Click(object sender, RoutedEventArgs e)
    {
        Window? owner = OwnerWindow();
        if (SessionImport.BrowsesFolder(_importSource))
        {
            var folder = new OpenFolderDialog { Title = $"{SessionImport.SourceName(_importSource)} Config folder" };
            if ((owner is null ? folder.ShowDialog() : folder.ShowDialog(owner)) == true)
            {
                _importPath = folder.FolderName;
                RefreshImport();
            }

            return;
        }

        var dialog = new OpenFileDialog { CheckFileExists = true, Filter = SessionImport.BrowseFilter(_importSource) };
        bool? chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (chosen == true)
        {
            _importPath = dialog.FileName;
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
        _importRows.Clear();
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
        UpdateImportState();
        bool needsPath = SessionImport.NeedsPath(_importSource);
        bool canBrowse = SessionImport.CanBrowse(_importSource);
        ImportBrowseButton.Visibility = canBrowse ? Visibility.Visible : Visibility.Collapsed;
        ImportPathText.Text = canBrowse ? _importPath ?? string.Empty : string.Empty;
        if (needsPath && _importPath is null)
        {
            _scanning = false;
            ImportGlobalNotes.Text = "choose a file with Browse…";
            UpdateImportState();
            return;
        }

        ImportSource source = _importSource;
        string? path = _importPath;
        _scanning = true;
        _scanMessage = $"reading {SessionImport.SourceName(source)}…";
        UpdateImportState();
        (SavedSessionLoadResult Loaded, ImportResult Result, IReadOnlyList<PlannedImport> Plan) work;
        try
        {
            work = await Task.Run(() =>
            {
                SavedSessionLoadResult loaded = _store.Load();
                ImportResult result;
                try
                {
                    result = SessionImport.Load(source, path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    result = new ImportResult([], [ex.Message]);
                }

                IReadOnlyList<PlannedImport> plan = SessionImport.Plan(loaded.Sessions.ToList(), result.Candidates);
                return (loaded, result, plan);
            });
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // A scan that throws leaves "reading …" and says why, as FirstOffer
            // does (vetting H-7).
            if (generation == _generation)
            {
                _scanning = false;
                ImportGlobalNotes.Text = $"the scan stopped: {ex.Message}";
                UpdateImportState();
            }

            return;
        }

        if (generation != _generation)
        {
            return;
        }

        _sessions = work.Loaded.Sessions;
        _readOnly = work.Loaded.Error is not null;

        // The preview's rows are made first and set once: one collection change
        // instead of one per row (vetting H-10).
        var rows = new List<ImportRow>(work.Plan.Count);
        foreach (PlannedImport planned in work.Plan)
        {
            var row = new ImportRow(planned);
            row.PropertyChanged += (_, _) => UpdateImportState();
            rows.Add(row);
        }

        _importRows = new ObservableCollection<ImportRow>(rows);
        ImportList.ItemsSource = _importRows;

        _scanning = false;
        ImportGlobalNotes.Text = string.Join(" · ", work.Result.Notes);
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

        UpdateImportState();
    }

    private void ImportPasswordsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ImportPassphraseField is not null)
        {
            ImportPassphraseField.IsEnabled = ImportPasswordsCheck.IsChecked == true;
        }
    }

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
            ImportMessage.Text = "enter the passphrase the file was exported with, or untick the passwords";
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
            ImportMessage.Text = "wrong passphrase (or the file is damaged) · nothing was imported";
            Live.Announce(ImportMessage);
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
    /// Saves the passwords of the imported password sessions and proxies.
    /// A password already saved here is kept, never overwritten. <paramref name="sessions"/>
    /// is the list as saved now, <paramref name="file"/> all that the file holds.
    /// </summary>
    private static (int Written, List<string> Kept, List<string> Failed) WritePasswords(
        IEnumerable<SavedSession> imported,
        IReadOnlyDictionary<string, string> passwords,
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<SavedSession> file)
    {
        int written = 0;
        var kept = new List<string>();
        var failed = new List<string>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession session in imported)
        {
            if (session.Auth == SavedSessionAuth.Password)
            {
                targets.Add(SavedPasswords.CredentialTargetOf(session, sessions));
            }

            if (session.ParsedProxy is { User.Length: > 0 } proxy)
            {
                targets.Add(proxy.CredentialTarget);
            }
        }

        foreach (string target in targets)
        {
            if (SavedPasswords.FromFile(passwords, target, file) is not { } password)
            {
                continue;
            }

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
        IReadOnlyList<string> settingsChanged = [];
        IReadOnlyList<string> settingsNotRead = [];
        IReadOnlyList<string> keysChanged = [];
        IReadOnlyList<string> keysNotRead = [];
        IReadOnlyList<string> commandsChanged = [];
        IReadOnlyList<string> commandsNotRead = [];
        if (opened.Parts.Contains(ProfilePart.Settings))
        {
            _ = AppSettings.WithProfile(current, settings, AppSettings.NamesOf(ProfilePart.Settings), out settingsChanged, out settingsNotRead);
        }

        if (opened.Parts.Contains(ProfilePart.Keys))
        {
            _ = AppSettings.WithProfile(current, settings, AppSettings.NamesOf(ProfilePart.Keys), out keysChanged, out keysNotRead);
        }

        if (opened.Parts.Contains(ProfilePart.Commands))
        {
            _ = AppSettings.WithProfile(current, settings, AppSettings.NamesOf(ProfilePart.Commands), out commandsChanged, out commandsNotRead);
        }

        LayoutImportPlan layouts = opened.Parts.Contains(ProfilePart.Layouts)
            ? new SavedLayouts().PlanImport(opened.Layouts)
            : new LayoutImportPlan([], [], [], false);
        return new ProfilePreview(settingsChanged, settingsNotRead, keysChanged, keysNotRead, commandsChanged, commandsNotRead, layouts);
    }

    /// <summary>The profile's sessions renamed by its plan: their layouts follow (review F072).</summary>
    private IReadOnlyDictionary<string, string> _profileRenames = new Dictionary<string, string>();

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
            (SessionExchangeFile Opened, IReadOnlyList<PlannedImport> Plan, ProfilePreview Preview) work =
                await Task.Run(() =>
                {
                    SessionExchangeFile opened = SessionExchange.Open(sealedFile, passphrase);
                    var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    IReadOnlyList<PlannedImport> plan = SessionImport.Plan(existing.ToList(), opened.Candidates, names: names);
                    _profileRenames = names;
                    ProfilePreview preview = BuildPreview(opened);
                    return (opened, plan, preview);
                }).ConfigureAwait(true);
            if (generation != _generation)
            {
                return false;
            }

            _exchange = work.Opened;
            _profilePreview = work.Preview;
            var rows = new List<ImportRow>(work.Plan.Count);
            foreach (PlannedImport planned in work.Plan)
            {
                var row = new ImportRow(planned);
                row.PropertyChanged += (_, _) => UpdateImportState();
                rows.Add(row);
            }

            _importRows = new ObservableCollection<ImportRow>(rows);
            ImportList.ItemsSource = _importRows;
            ImportFilePassphraseField.Clear();
            ImportGlobalNotes.Text = ExportedNote(work.Opened.Exported);
            _updatingParts = true;
            ImportEverythingCheck.IsChecked = true;
            _updatingParts = false;
            UpdateImportState();

            // The passphrase's row is gone, and the keyboard with it.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (generation == _generation && !IsKeyboardFocusWithin && !(OwnerWindow() is { } owner && AppWindows.AnotherInFront(owner)))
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
            ImportMessage.Text = refusal is null
                ? "wrong passphrase (or the file is damaged) · nothing was imported"
                : $"{refusal} · nothing was imported";
            Live.Announce(ImportMessage);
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
            notes.Add(SessionImport.SettingsNote(preview.SettingsChanged, preview.SettingsNotRead));
        }

        if (opened.Parts.Contains(ProfilePart.Keys) && ImportKeysPart.IsChecked == true)
        {
            notes.Add(SettingPartNote("keys", preview.KeysChanged, preview.KeysNotRead));
        }

        if (opened.Parts.Contains(ProfilePart.Commands) && ImportCommandsPart.IsChecked == true)
        {
            notes.Add(SettingPartNote("commands", preview.CommandsChanged, preview.CommandsNotRead));
        }

        if (opened.Parts.Contains(ProfilePart.Layouts) && ImportLayoutsPart.IsChecked == true)
        {
            notes.Add(LayoutsNote(preview.Layouts));
        }

        return string.Join(" · ", notes);
    }

    private static string SettingPartNote(string name, IReadOnlyList<string> changed, IReadOnlyList<string> notRead) =>
        changed.Contains(name) ? $"{name} change"
        : notRead.Contains(name) ? $"{name}: not read · yours kept"
        : $"{name}: nothing changes";

    private static string LayoutsNote(LayoutImportPlan plan)
    {
        if (plan.TooLarge)
        {
            return "layouts: too large · yours kept";
        }

        List<string> parts = [];
        if (plan.Added.Count > 0)
        {
            parts.Add($"adds {string.Join(", ", plan.Added)}");
        }

        if (plan.Replaced.Count > 0)
        {
            parts.Add($"replaces {string.Join(", ", plan.Replaced)}");
        }

        string text = parts.Count > 0 ? $"layouts: {string.Join(" · ", parts)}" : "layouts: nothing changes";
        if (plan.Skipped.Count > 0)
        {
            text += $" · layouts: at most 50 · {plan.Skipped.Count} not imported";
        }

        return text;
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
        ImportProfileNotes.Visibility = opened && SessionExchange.IsProfile(_exchange!.Parts) ? Visibility.Visible : Visibility.Collapsed;
        ImportProfileNotes.Text = opened ? ProfileNotes() : string.Empty;
        ImportPasswordsRow.Visibility = _importSecrets is null ? Visibility.Collapsed : Visibility.Visible;

        int selected = _importRows.Count(row => row.Selected && row.CanSelect);
        string folder = ImportFolderField.Text.Trim();
        bool folderValid = folder.Length <= 40 && !folder.Any(char.IsControl);
        bool limit = _sessions.Count + selected > SavedSessionStore.MaxSessions;
        bool profileTicked = opened && TickedProfileParts().Count > 0;
        bool actionEnabled = !_scanning && !_decrypting && !sealedWaiting && folderValid &&
            ((sessionsTicked && !_readOnly && selected > 0 && !limit) || profileTicked);
        ImportSessionsButton.Content = profileTicked
            ? "Import Profile"
            : selected == 1 ? "Import 1 session" : $"Import {selected} sessions";
        AutomationProperties.SetName(ImportSessionsButton, ImportSessionsButton.Content.ToString()!);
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
        List<ImportRow> selectedRows = sessionsTicked
            ? _importRows.Where(row => row.Selected && row.CanSelect).ToList()
            : [];
        if (selectedRows.Count == 0 && tickedProfile.Count == 0)
        {
            ImportMessage.Text = "nothing ticked to import";
            Live.Announce(ImportMessage);
            return;
        }

        string folder = ImportFolderField.Text.Trim();
        var additions = new List<SavedSession>();
        if (sessionsTicked)
        {
            foreach (ImportRow row in selectedRows)
            {
                // Sessions that bring a folder keep it; the field is for the rest.
                SavedSession session = row.Session.Folder.Length > 0 ? row.Session : row.Session with { Folder = folder };
                if (!SavedSession.TryValidate(session, out string error))
                {
                    ImportMessage.Text = $"{row.Name}: {error}";
                    return;
                }

                additions.Add(session);
            }
        }

        var sessions = _sessions.ToList();
        var names = new HashSet<string>(sessions.Select(session => session.Name), StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession addition in additions)
        {
            if (!names.Add(addition.Name))
            {
                ImportMessage.Text = $"a saved session named '{addition.Name}' already exists";
                return;
            }

            sessions.Add(addition);
        }

        // The passphrase is checked first: a wrong one writes nothing. Its
        // key derivation runs off the window's thread (vetting H-2).
        (bool decrypted, IReadOnlyDictionary<string, string>? passwords) =
            await DecryptPasswordsAsync(_generation).ConfigureAwait(true);
        if (!decrypted)
        {
            return;
        }

        if (openedProfile)
        {
            passwords = passwordsTicked
                ? opened!.Passwords ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : null;
        }

        string baseResult = sessionsTicked ? $"imported {additions.Count} session(s)" : "imported the profile";
        List<string> pieces = [];
        List<string> failures = [];
        if (sessionsTicked)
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
                ImportMessage.Text = ex.Message;
                Live.Announce(ImportMessage);
                return;
            }

            // Said, with the address: the jump host came back by its name, and may be another computer.
            (List<string> moved, List<string> notMoved) = SavedPasswords.FollowReturnedJumpHosts(sessions);
            if (moved.Count > 0)
            {
                pieces.Add($"your saved password is now used for {string.Join(", ", moved)}");
            }

            if (notMoved.Count > 0)
            {
                failures.Add($"but the password for {string.Join(", ", notMoved)} could not be saved");
            }
        }

        if (passwords is not null)
        {
            try
            {
                (int written, List<string> kept, List<string> failed) = WritePasswords(
                    additions, passwords, sessions, [.. _importRows.Select(row => row.Session)]);
                pieces.Add($"{written} saved password(s)");
                if (kept.Count > 0)
                {
                    pieces.Add($"kept your saved password for {string.Join(", ", kept)}");
                }

                if (failed.Count > 0)
                {
                    failures.Add($"but the password for {string.Join(", ", failed)} could not be saved");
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
                IReadOnlyDictionary<string, string> renames = _profileRenames;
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

        pieces.AddRange(failures);
        Result = new SheetResult("import", baseResult, string.Join("\n", pieces));
        ImportPassphraseField.Clear();
        ImportFilePassphraseField.Clear();
        _importSecrets = null;
        _exchange = null;
        _profilePreview = null;
        Done?.Invoke();
    }

    private void ImportCancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private sealed record ProfilePreview(
        IReadOnlyList<string> SettingsChanged,
        IReadOnlyList<string> SettingsNotRead,
        IReadOnlyList<string> KeysChanged,
        IReadOnlyList<string> KeysNotRead,
        IReadOnlyList<string> CommandsChanged,
        IReadOnlyList<string> CommandsNotRead,
        LayoutImportPlan Layouts);

    private sealed class ImportRow : INotifyPropertyChanged
    {
        private bool _selected;

        public ImportRow(PlannedImport planned)
        {
            Session = planned.Session;
            CanSelect = planned.CanSelect;
            _selected = CanSelect;
            Note = string.Join(" · ", planned.Notes);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>The session as it would be saved (its folder still empty when it came without one).</summary>
        public SavedSession Session { get; }

        public string Name => Session.Name;

        public string Folder => Session.Folder;

        public string HostName => Session.Host;

        public int Port => Session.Port;

        public string User => Session.UserDisplay;

        public string Auth => Session.AuthDisplay;

        public string KeyDisplay => Session.Auth == SavedSessionAuth.Key ? Session.KeyDisplay : string.Empty;

        public string Note { get; }

        public bool CanSelect { get; }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value)
                {
                    return;
                }

                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
    }
}
