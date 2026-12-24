using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// Export as a sheet over the content area (PLAN.md 4.4, SCREENS.md 7.8): the
/// session picker, the passwords' passphrase and the save dialog, moved from
/// the Sessions page. Like the import sheet it is never light-dismissed.
/// </summary>
public partial class ExportSheet : UserControl
{
    private readonly System.Collections.ObjectModel.ObservableCollection<ExportRow> _exportRows = [];
    private IReadOnlyList<SavedSession> _sessions = [];
    private IReadOnlyDictionary<string, string> _folderColours = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private bool _readOnly;
    private bool _layoutsAvailable;
    private bool _updatingParts;

    public ExportSheet()
    {
        InitializeComponent();
        ExportList.ItemsSource = _exportRows;
    }

    /// <summary>Cancel, Escape outside a field, or a finished export: close the sheet.</summary>
    public event Action? Done;

    /// <summary>What the sheet did, for the drawer's message line; null when it was cancelled.</summary>
    public SheetResult? Result { get; private set; }

    /// <summary>The drawer opened the sheet: every saved session, all ticked.</summary>
    public void Start()
    {
        Result = null;
        // A reused sheet starts clean: Escape during a previous encryption
        // cannot leave it unable to export (T67-4).
        _busy = false;
        _exportGeneration++;
        ExportPartsRow.IsEnabled = true; // an earlier unreadable sessions.json or Escape left it off (review F045)
        ExportSessionsButton.IsEnabled = true;
        ExportCancelButton.IsEnabled = true;
        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        _sessions = loaded.Sessions;
        _folderColours = loaded.FolderColours;
        _readOnly = loaded.Error is not null;
        _layoutsAvailable = new SavedLayouts().TryRead() is not null;
        _exportRows.Clear();
        if (!_readOnly)
        {
            foreach (SavedSession session in Sorted(_sessions))
            {
                var row = new ExportRow(session, _sessions);
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(ExportRow.Selected))
                    {
                        UpdateExportState();
                    }
                };
                _exportRows.Add(row);
            }
        }

        ClearExportPassphrase();
        _updatingParts = true;
        ExportEverythingCheck.IsChecked = true;
        ExportSessionsPart.IsChecked = false;
        ExportPasswordsCheck.IsChecked = false;
        ExportSettingsPart.IsChecked = false;
        ExportKeysPart.IsChecked = false;
        ExportCommandsPart.IsChecked = false;
        ExportLayoutsPart.IsChecked = false;
        _updatingParts = false;
        UpdateExportState();
        if (_readOnly)
        {
            Live.Announce(ExportMessage);
        }

        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (_readOnly)
            {
                ExportSessionsButton.Focus();
            }
            else
            {
                _ = ExportPassphraseField.Focus();
            }
        });
    }

    private static IEnumerable<SavedSession> Sorted(IEnumerable<SavedSession> sessions) => sessions
        .OrderBy(session => session.Folder.Length == 0 ? 0 : 1)
        .ThenBy(session => session.Folder, StringComparer.OrdinalIgnoreCase)
        .ThenBy(session => session.Name, StringComparer.OrdinalIgnoreCase);

    private void Sheet_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (Keyboard.FocusedElement is TextBox or PasswordBox)
        {
            e.Handled = true; // a field keeps its text
            return;
        }

        e.Handled = true;
        Cancel();
    }

    private int _exportGeneration;

    private bool _busy;

    internal void Cancel()
    {
        _exportGeneration++;
        _busy = false;
        if (ExportCancelButton is not null)
        {
            ExportCancelButton.IsEnabled = true;
        }

        ClearExportPassphrase();
        Result = null;
        Done?.Invoke();
    }

    private void ExportParts_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingParts)
        {
            return;
        }

        UpdateExportState();
    }

    private static void SetPart(CheckBox box, bool isChecked, bool isEnabled)
    {
        if (box.IsChecked != isChecked)
        {
            box.IsChecked = isChecked;
        }

        box.IsEnabled = isEnabled;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1859:Use concrete types when possible for improved performance",
        Justification = "The plan's interface names IReadOnlySet<ProfilePart>.")]
    private IReadOnlySet<ProfilePart> TickedParts()
    {
        HashSet<ProfilePart> parts = [];
        if (ExportSessionsPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Sessions);
        }

        if (ExportPasswordsCheck.IsChecked == true)
        {
            parts.Add(ProfilePart.Passwords);
        }

        if (ExportSettingsPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Settings);
        }

        if (ExportKeysPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Keys);
        }

        if (ExportCommandsPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Commands);
        }

        if (ExportLayoutsPart.IsChecked == true)
        {
            parts.Add(ProfilePart.Layouts);
        }

        return parts;
    }

    private void ExportPassphrase_Changed(object sender, RoutedEventArgs e) => UpdateExportState();

    private void ClearExportPassphrase()
    {
        ExportPassphraseField.Clear();
        ExportPassphraseAgainField.Clear();
    }

    private void UpdateExportState()
    {
        if (ExportSessionsButton is null)
        {
            return;
        }

        if (_busy)
        {
            // Encrypting: a row tick must not clear the line or re-enable Export (T67-20).
            return;
        }

        if (_readOnly)
        {
            ExportSessionsButton.Content = "Export 0 sessions…";
            AutomationProperties.SetName(ExportSessionsButton, ExportSessionsButton.Content.ToString()!);
            ExportSessionsButton.IsEnabled = false;
            ExportMessage.Text = "saved sessions could not be read · fix sessions.json first";
            ExportList.IsEnabled = false;
            ExportPartsRow.IsEnabled = false;
            ExportLeftOutNote.Visibility = Visibility.Collapsed;
            return;
        }

        bool sessionsAvailable = _sessions.Count > 0;
        bool settingsAvailable = AppSettings.LoadNotice is null;
        bool layoutsAvailable = _layoutsAvailable;
        bool everything = ExportEverythingCheck.IsChecked == true;
        _updatingParts = true;
        try
        {
            if (everything)
            {
                SetPart(ExportSessionsPart, sessionsAvailable, false);
                SetPart(ExportPasswordsCheck, sessionsAvailable, false);
                SetPart(ExportSettingsPart, settingsAvailable, false);
                SetPart(ExportKeysPart, settingsAvailable, false);
                SetPart(ExportCommandsPart, settingsAvailable, false);
                SetPart(ExportLayoutsPart, layoutsAvailable, false);
            }
            else
            {
                bool sessionsNow = sessionsAvailable && ExportSessionsPart.IsChecked == true;
                SetPart(ExportSessionsPart, sessionsNow, sessionsAvailable);
                bool passwordsAvailable = sessionsNow;
                SetPart(ExportPasswordsCheck, passwordsAvailable && ExportPasswordsCheck.IsChecked == true, passwordsAvailable);
                SetPart(ExportSettingsPart, settingsAvailable && ExportSettingsPart.IsChecked == true, settingsAvailable);
                SetPart(ExportKeysPart, settingsAvailable && ExportKeysPart.IsChecked == true, settingsAvailable);
                SetPart(ExportCommandsPart, settingsAvailable && ExportCommandsPart.IsChecked == true, settingsAvailable);
                SetPart(ExportLayoutsPart, layoutsAvailable && ExportLayoutsPart.IsChecked == true, layoutsAvailable);
            }
        }
        finally
        {
            _updatingParts = false;
        }

        bool sessionsTicked = sessionsAvailable && ExportSessionsPart.IsChecked == true;
        bool profileTicked = ExportSettingsPart.IsChecked == true ||
            ExportKeysPart.IsChecked == true ||
            ExportCommandsPart.IsChecked == true ||
            ExportLayoutsPart.IsChecked == true;
        ExportLeftOutNote.Visibility = profileTicked ? Visibility.Visible : Visibility.Collapsed;
        ExportList.IsEnabled = sessionsTicked;

        var selectedNames = new HashSet<string>(
            _exportRows.Where(row => row.Selected).Select(row => row.Name), StringComparer.OrdinalIgnoreCase);
        foreach (ExportRow row in _exportRows)
        {
            var notes = new List<string>();
            if (row.HasPassword)
            {
                notes.Add("has saved password");
            }

            if (row.Selected && row.Session.Jump.Length > 0 && !selectedNames.Contains(row.Session.Jump))
            {
                notes.Add($"jump host {row.Session.Jump} not exported");
            }

            row.Note = string.Join(" · ", notes);
        }

        int selected = selectedNames.Count;
        string label = profileTicked
            ? "Export Profile…"
            : selected == 1 ? "Export 1 session…" : $"Export {selected} sessions…";
        ExportSessionsButton.Content = label;
        AutomationProperties.SetName(ExportSessionsButton, label);

        string problem = string.Empty;
        if (ExportPassphraseField.Password.Length < SessionExchange.MinPassphrase)
        {
            problem = $"the passphrase must be at least {SessionExchange.MinPassphrase} characters";
        }
        else if (!string.Equals(ExportPassphraseField.Password, ExportPassphraseAgainField.Password, StringComparison.Ordinal))
        {
            problem = "the two passphrases differ";
        }

        ExportMessage.Text = problem;
        bool anyPart = profileTicked || (sessionsTicked && selected > 0);
        ExportSessionsButton.IsEnabled = anyPart && problem.Length == 0;

        string note = "the file is encrypted with the passphrase · tell it to whoever gets the file some other way than the file itself";
        if (sessionsTicked && ExportPasswordsCheck.IsChecked != true)
        {
            note += " · no saved passwords in it: password sessions ask for theirs on the first connect";
        }

        if (AppSettings.LoadNotice is not null)
        {
            note += " · settings.json was not read whole: settings, keys and commands are left out";
        }

        if (!_layoutsAvailable)
        {
            note += " · layouts.json could not be read: layouts are left out";
        }

        ExportNote.Text = note;
    }

    private async void ExportSessions_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlySet<ProfilePart> parts = TickedParts();
        bool sessionsTicked = parts.Contains(ProfilePart.Sessions);
        List<SavedSession> sessions = sessionsTicked
            ? _exportRows.Where(row => row.Selected).Select(row => row.Session).ToList()
            : [];
        if (_busy || parts.Count == 0 || (sessionsTicked && sessions.Count == 0 && !SessionExchange.IsProfile(parts)))
        {
            return;
        }

        Dictionary<string, string>? passwords = null;
        if (parts.Contains(ProfilePart.Passwords))
        {
            passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (SavedSession session in sessions)
                {
                    string target = SavedPasswords.CredentialTargetOf(session, _sessions);
                    if (session.Auth == SavedSessionAuth.Password && SavedPasswords.Read(target, _sessions) is { } password)
                    {
                        passwords[target] = password;
                    }

                    if (session.ParsedProxy is { User.Length: > 0 } proxy &&
                        SavedPasswords.Read(proxy.CredentialTarget) is { } proxyPassword)
                    {
                        passwords[proxy.CredentialTarget] = proxyPassword;
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                ExportMessage.Text = ex.Message;
                Live.Announce(ExportMessage);
                return;
            }
        }

        bool isProfile = SessionExchange.IsProfile(parts);
        var dialog = new SaveFileDialog
        {
            FileName = isProfile
                ? $"shh-profile-{DateTime.Now:yyyy-MM-dd}.json"
                : $"shh-sessions-{DateTime.Now:yyyy-MM-dd}.json",
            DefaultExt = ".json",
            AddExtension = true,
            Filter = SessionImport.BrowseFilter(ImportSource.ShhFile),
        };
        Window? owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        bool? chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (chosen != true)
        {
            return;
        }

        IReadOnlyList<SavedLayout> layouts = [];
        if (parts.Contains(ProfilePart.Layouts))
        {
            layouts = new SavedLayouts().TryRead() ?? [];
        }

        // Encryption runs off the window (PBKDF2): while it does, Export and
        // Cancel are disabled, and a Cancel or a new sheet drops its result
        // (vetting H-4).
        int generation = ++_exportGeneration;
        _busy = true;
        ExportSessionsButton.IsEnabled = false;
        ExportCancelButton.IsEnabled = false;
        ExportPartsRow.IsEnabled = false;
        ExportMessage.Text = "encrypting…";
        Live.Announce(ExportMessage);
        try
        {
            string passphrase = ExportPassphraseField.Password;
            DateTimeOffset exportedAt = DateTimeOffset.Now;
            IReadOnlyDictionary<string, string> folderColours = _folderColours;
            AppSettings settings = AppSettings.Current;
            string text = await Task.Run(() => SessionExchange.WriteProfile(
                new ProfileExport(parts, sessions, folderColours, passwords, settings, layouts),
                passphrase,
                exportedAt));
            if (generation != _exportGeneration)
            {
                return;
            }

            // Off the window too: a dead share would freeze every window (review F074).
            string path = dialog.FileName;
            await Task.Run(() => SessionExchange.WriteFile(path, text));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            if (generation == _exportGeneration)
            {
                _busy = false;
                ExportCancelButton.IsEnabled = true;
                ExportPartsRow.IsEnabled = true;
                UpdateExportState();
                ExportMessage.Text = ex.Message;
                Live.Announce(ExportMessage);
            }

            return;
        }
        finally
        {
            if (generation == _exportGeneration)
            {
                _busy = false;
                if (ExportCancelButton is not null)
                {
                    ExportCancelButton.IsEnabled = true;
                }

                if (ExportPartsRow is not null)
                {
                    ExportPartsRow.IsEnabled = true;
                }
            }
        }

        if (generation != _exportGeneration)
        {
            return;
        }

        UpdateExportState();

        ClearExportPassphrase();
        string fileName = Path.GetFileName(dialog.FileName);
        if (isProfile)
        {
            List<string> pieces = [];
            if (parts.Contains(ProfilePart.Sessions))
            {
                pieces.Add($"{sessions.Count} session(s)");
            }

            if (parts.Contains(ProfilePart.Passwords))
            {
                pieces.Add($"{passwords?.Count ?? 0} saved password(s)");
            }

            if (parts.Contains(ProfilePart.Settings))
            {
                pieces.Add("settings");
            }

            if (parts.Contains(ProfilePart.Keys))
            {
                pieces.Add("keys");
            }

            if (parts.Contains(ProfilePart.Commands))
            {
                pieces.Add("commands");
            }

            if (parts.Contains(ProfilePart.Layouts))
            {
                pieces.Add($"{layouts.Count} layout(s)");
            }

            Result = new SheetResult("export", "exported the profile", $"{fileName}\n{string.Join(" · ", pieces)}", dialog.FileName);
        }
        else
        {
            string withPasswords = passwords is null ? string.Empty : $" with {passwords.Count} saved password(s)";
            Result = new SheetResult("export", $"exported {sessions.Count} session(s){withPasswords}", fileName, dialog.FileName);
        }

        Done?.Invoke();
    }

    private void ExportCancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private sealed class ExportRow : INotifyPropertyChanged
    {
        private bool _selected = true;
        private string _note = string.Empty;

        public ExportRow(SavedSession session, IReadOnlyList<SavedSession> sessions)
        {
            Session = session;
            try
            {
                HasPassword = session.Auth == SavedSessionAuth.Password &&
                    SavedPasswords.Exists(SavedPasswords.CredentialTargetOf(session, sessions), sessions);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                HasPassword = false;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public SavedSession Session { get; }

        public bool HasPassword { get; }

        public string Name => Session.Name;

        public string Folder => Session.Folder;

        public string HostName => Session.Host;

        public int Port => Session.Port;

        public string User => Session.UserDisplay;

        public string Auth => Session.AuthDisplay;

        public string Note
        {
            get => _note;
            set
            {
                if (_note != value)
                {
                    _note = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Note)));
                }
            }
        }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected != value)
                {
                    _selected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
                }
            }
        }
    }
}
