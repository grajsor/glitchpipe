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
    private readonly SavedSessionStore _store = new();
    private IReadOnlyList<SavedSession> _sessions = [];
    private bool _readOnly;

    public ExportSheet()
    {
        InitializeComponent();
        ExportList.ItemsSource = _exportRows;
    }

    /// <summary>Cancel, Escape outside a field, or a finished export: close the sheet.</summary>
    public event Action? Done;

    /// <summary>What the sheet did, for the drawer's message line; null when it was cancelled.</summary>
    public string? Result { get; private set; }

    /// <summary>The drawer opened the sheet: every saved session, all ticked.</summary>
    public void Start()
    {
        Result = null;
        // A reused sheet starts clean: Escape during a previous encryption
        // cannot leave it unable to export (T67-4).
        _busy = false;
        _exportGeneration++;
        ExportSessionsButton.IsEnabled = true;
        ExportCancelButton.IsEnabled = true;
        SavedSessionLoadResult loaded = _store.Load();
        _sessions = loaded.Sessions;
        _readOnly = loaded.Error is not null;
        if (_readOnly)
        {
            _exportRows.Clear();
            ExportMessage.Text = "saved sessions could not be read · fix sessions.json first";
            Live.Announce(ExportMessage);
            ExportSessionsButton.IsEnabled = false;
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => ExportSessionsButton.Focus());
            return;
        }

        if (_sessions.Count == 0)
        {
            Result = "no saved sessions to export";
            Done?.Invoke();
            return;
        }

        _exportRows.Clear();
        foreach (SavedSession session in Sorted(_sessions))
        {
            var row = new ExportRow(session);
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ExportRow.Selected))
                {
                    UpdateExportState();
                }
            };
            _exportRows.Add(row);
        }

        ExportPasswordsCheck.IsChecked = false;
        ClearExportPassphrase();
        ExportMessage.Text = string.Empty;
        UpdateExportState();
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => ExportSessionsButton.Focus());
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

    private void Cancel()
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

    private void ExportPasswordsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ExportPassphraseBox is null)
        {
            return;
        }

        bool include = ExportPasswordsCheck.IsChecked == true;
        ExportPassphraseBox.Visibility = include ? Visibility.Visible : Visibility.Collapsed;
        if (include)
        {
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => ExportPassphraseField.Focus());
        }

        UpdateExportState();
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
            ExportSessionsButton.IsEnabled = false;
            ExportMessage.Text = "saved sessions could not be read · fix sessions.json first";
            Live.Announce(ExportMessage);
            return;
        }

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
        string label = selected == 1 ? "Export 1 session…" : $"Export {selected} sessions…";
        ExportSessionsButton.Content = label;
        AutomationProperties.SetName(ExportSessionsButton, label);

        bool include = ExportPasswordsCheck.IsChecked == true;
        string problem = string.Empty;
        if (include && ExportPassphraseField.Password.Length < SessionExchange.MinPassphrase)
        {
            problem = $"the passphrase must be at least {SessionExchange.MinPassphrase} characters";
        }
        else if (include && !string.Equals(ExportPassphraseField.Password, ExportPassphraseAgainField.Password, StringComparison.Ordinal))
        {
            problem = "the two passphrases differ";
        }

        ExportMessage.Text = problem;
        ExportSessionsButton.IsEnabled = selected > 0 && problem.Length == 0;
        ExportNote.Text = include
            ? "the passwords are encrypted with the passphrase · tell it to whoever gets the file some other way than the file itself"
            : "the file has no passwords: password sessions ask for theirs on the first connect";
    }

    private async void ExportSessions_Click(object sender, RoutedEventArgs e)
    {
        List<SavedSession> sessions = _exportRows.Where(row => row.Selected).Select(row => row.Session).ToList();
        if (sessions.Count == 0 || _busy)
        {
            return;
        }

        bool include = ExportPasswordsCheck.IsChecked == true;
        Dictionary<string, string>? passwords = null;
        if (include)
        {
            passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (SavedSession session in sessions)
                {
                    string target = SavedPasswords.CredentialTargetOf(session);
                    if (session.Auth == SavedSessionAuth.Password && SavedPasswords.Read(target) is { } password)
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

        var dialog = new SaveFileDialog
        {
            FileName = $"shh-sessions-{DateTime.Now:yyyy-MM-dd}.json",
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

        // Encryption runs off the window (PBKDF2): while it does, Export and
        // Cancel are disabled, and a Cancel or a new sheet drops its result
        // (vetting H-4).
        int generation = ++_exportGeneration;
        _busy = true;
        ExportSessionsButton.IsEnabled = false;
        ExportCancelButton.IsEnabled = false;
        ExportMessage.Text = "encrypting…";
        Live.Announce(ExportMessage);
        try
        {
            string passphrase = include ? ExportPassphraseField.Password : null!;
            string text = await Task.Run(() => SessionExchange.Write(sessions, passwords, include ? passphrase : null, DateTimeOffset.Now));
            if (generation != _exportGeneration)
            {
                return;
            }

            SessionExchange.WriteFile(dialog.FileName, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation == _exportGeneration)
            {
                _busy = false;
                ExportCancelButton.IsEnabled = true;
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
            }
        }

        if (generation != _exportGeneration)
        {
            return;
        }

        UpdateExportState();

        ClearExportPassphrase();
        string withPasswords = passwords is null ? string.Empty : $" with {passwords.Count} saved password(s)";
        Result = $"exported {sessions.Count} session(s){withPasswords} to {Path.GetFileName(dialog.FileName)}";
        Done?.Invoke();
    }

    private void ExportCancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private sealed class ExportRow : INotifyPropertyChanged
    {
        private bool _selected = true;
        private string _note = string.Empty;

        public ExportRow(SavedSession session)
        {
            Session = session;
            try
            {
                HasPassword = session.Auth == SavedSessionAuth.Password &&
                    SavedPasswords.Exists(SavedPasswords.CredentialTargetOf(session));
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
