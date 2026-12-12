using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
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
    public string? Result { get; private set; }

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

    private void Cancel()
    {
        _generation++;
        _scanning = false;
        _decryptRun++;
        _decrypting = false;
        _importSecrets = null;
        ImportPassphraseField.Clear();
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
        ImportPasswordsRow.Visibility = Visibility.Collapsed;
        ImportPassphraseField.Clear();
        ImportPasswordsCheck.IsChecked = true;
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
        ImportPasswordsRow.Visibility = _importSecrets is null ? Visibility.Collapsed : Visibility.Visible;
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
    /// A password already saved here is kept, never overwritten.
    /// </summary>
    private static (int Written, List<string> Kept) WritePasswords(IEnumerable<SavedSession> imported, IReadOnlyDictionary<string, string> passwords)
    {
        int written = 0;
        var kept = new List<string>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession session in imported)
        {
            if (session.Auth == SavedSessionAuth.Password)
            {
                targets.Add(SavedPasswords.CredentialTargetOf(session));
            }

            if (session.ParsedProxy is { User.Length: > 0 } proxy)
            {
                targets.Add(proxy.CredentialTarget);
            }
        }

        foreach (string target in targets)
        {
            if (!passwords.TryGetValue(target, out string? password))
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

            SavedPasswords.Write(target, password);
            written++;
        }

        return (written, kept);
    }

    private void ImportFolderField_TextChanged(object sender, TextChangedEventArgs e) => UpdateImportState();

    private void UpdateImportState()
    {
        if (ImportSessionsButton is null)
        {
            return;
        }

        int selected = _importRows.Count(row => row.Selected && row.CanSelect);
        string folder = ImportFolderField.Text.Trim();
        bool folderValid = folder.Length <= 40 && !folder.Any(char.IsControl);
        bool limit = _sessions.Count + selected > SavedSessionStore.MaxSessions;
        ImportSessionsButton.Content = selected == 1 ? "Import 1 session" : $"Import {selected} sessions";
        AutomationProperties.SetName(ImportSessionsButton, ImportSessionsButton.Content.ToString()!);
        ImportSessionsButton.IsEnabled = !_scanning && !_decrypting && !_readOnly && selected > 0 && folderValid && !limit;
        ImportCancelButton.IsEnabled = !_decrypting;

        // What the import reads stays as it was clicked while the passphrase
        // is checked (vetting R45-3).
        ImportSourceCombo.IsEnabled = !_decrypting;
        ImportBrowseButton.IsEnabled = !_decrypting;
        ImportList.IsEnabled = !_decrypting;
        ImportFolderField.IsEnabled = !_decrypting;
        ImportPasswordsCheck.IsEnabled = !_decrypting;
        ImportPassphraseField.IsEnabled = !_decrypting && ImportPasswordsCheck.IsChecked == true;
        ImportMessage.Text = _scanning
            ? _scanMessage
            : _decrypting
                ? "decrypting…"
                : _readOnly
                    ? "saved sessions could not be read · fix sessions.json first"
                    : limit
                        ? "2,000 saved sessions is the limit"
                        : folderValid
                            ? string.Empty
                            : "folder must be 0–40 characters and contain no control characters";
    }

    private async void ImportSessions_Click(object sender, RoutedEventArgs e)
    {
        string folder = ImportFolderField.Text.Trim();
        List<ImportRow> selected = _importRows
            .Where(row => row.Selected && row.CanSelect)
            .ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var additions = new List<SavedSession>();
        foreach (ImportRow row in selected)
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

        try
        {
            _store.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ImportMessage.Text = ex.Message;
            Live.Announce(ImportMessage);
            return;
        }

        string passwordNote = string.Empty;
        if (passwords is not null)
        {
            try
            {
                (int written, List<string> kept) = WritePasswords(additions, passwords);
                passwordNote = $" · {written} saved password(s)";
                if (kept.Count > 0)
                {
                    passwordNote += $" · kept your saved password for {string.Join(", ", kept)}";
                }
            }
            catch (Win32Exception ex)
            {
                passwordNote = $" · but {ex.Message}";
            }
        }

        ImportPassphraseField.Clear();
        _importSecrets = null;
        Result = $"imported {additions.Count} session(s){passwordNote}";
        Done?.Invoke();
    }

    private void ImportCancel_Click(object sender, RoutedEventArgs e) => Cancel();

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
