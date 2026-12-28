using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// Export as a sheet over the content area (PLAN.md 4.4, SCREENS.md 7.8): the session picker, the passphrase and the
/// save dialog. Like the import sheet it is never light-dismissed.
/// </summary>
public partial class ExportSheet : UserControl
{
    private readonly System.Collections.ObjectModel.ObservableCollection<ExportRow> _exportRows = [];
    private IReadOnlyList<SavedSession> _sessions = [];
    private IReadOnlyDictionary<string, string> _folderColours = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private bool _readOnly;
    private IReadOnlyList<SavedLayout>? _layouts;
    private bool _updatingParts;
    private bool _ticking;

    public ExportSheet()
    {
        InitializeComponent();
        ExportList.ItemsSource = _exportRows;
    }

    /// <summary>The sheet is to close: Cancel, Escape or a finished export.</summary>
    public event Action? Done;

    /// <summary>For the drawer's message line; null when cancelled.</summary>
    public SheetResult? Result { get; private set; }

    /// <summary>Lists every saved session, all ticked.</summary>
    public void Start()
    {
        Result = null;
        // A reused sheet starts clean, so an Escape during an earlier encryption cannot leave it unable to export.
        _busy = false;
        _exportGeneration++;
        ExportPartsRow.IsEnabled = true; // may be off after an unreadable sessions.json or an Escape
        ExportSessionsButton.IsEnabled = true;
        ExportCancelButton.IsEnabled = true;
        SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
        _sessions = loaded.Sessions;
        _folderColours = loaded.FolderColours;
        _readOnly = loaded.Error is not null;
        _layouts = new SavedLayouts().TryRead();
        _exportRows.Clear();
        if (!_readOnly)
        {
            // Each name is asked about once, here, never at a tick: Credential Manager cannot be asked without handing
            // out the password.
            var asked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool IsSaved(string target) =>
                asked.TryGetValue(target, out bool saved) ? saved : asked[target] = SavedPasswords.Exists(target);
            foreach (SavedSession session in Sorted(_sessions))
            {
                var row = new ExportRow(session, _sessions, IsSaved);
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(ExportRow.Selected) && !_ticking)
                    {
                        RowsTicked(unticked: !row.Selected);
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
        if (e.Key is Key.Enter or Key.Escape && FileView.IsHeld(e))
        {
            e.Handled = true; // down since the menu, a list or a field took it: it neither exports nor closes
            return;
        }

        if (e.Key != Key.Escape)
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

    private void Tick(IReadOnlyCollection<SheetRow> rows, bool on)
    {
        bool unticked = !on && rows.Any(row => row.Selected);
        _ticking = true;
        foreach (SheetRow row in rows)
        {
            row.Selected = on;
        }

        _ticking = false;
        RowsTicked(unticked);
    }

    /// <summary>
    /// A part of the sessions is for somebody else (PLAN.md 4.4): as soon as one is unticked under <c>everything</c>,
    /// only the sessions and their passwords stay ticked.
    /// </summary>
    private void RowsTicked(bool unticked)
    {
        bool forSomebodyElse = unticked && ExportEverythingCheck.IsChecked == true;
        if (forSomebodyElse)
        {
            _updatingParts = true;
            foreach (CheckBox box in new[] { ExportEverythingCheck, ExportSettingsPart, ExportKeysPart, ExportCommandsPart, ExportLayoutsPart })
            {
                box.IsChecked = false;
            }

            _updatingParts = false;
        }

        UpdateExportState();
        if (forSomebodyElse && !_busy)
        {
            Live.Announce(ExportHolds); // boxes elsewhere changed: a screen reader hears what is left
        }
    }

    /// <summary>Ticks all, or unticks all when all are ticked. A screen reader's press raises no Click.</summary>
    private void ExportAll_Changed(object sender, RoutedEventArgs e)
    {
        if (!_updatingParts)
        {
            Tick(_exportRows, on: SheetTable.StateOf(_exportRows) != true);
        }
    }

    private void ExportList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        IReadOnlyList<SheetRow> rows = SheetTable.RowsForSpace(ExportList, e);
        if (rows.Count > 0)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                Tick(rows, on: !rows[0].Selected);
            }
        }
    }

    /// <summary>Port and auth hold short words; the other columns grow with the window.</summary>
    private void ExportList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Less the box, port and auth, the scroll bar and the headings' edges.
        double room = Math.Max(0, ExportList.ActualWidth - (32 + 60 + 80) - 11 - 4);
        NameColumn.Width = Math.Floor(room * 0.27);
        FolderColumn.Width = Math.Floor(room * 0.2);
        HostColumn.Width = Math.Floor(room * 0.35);
        UserColumn.Width = Math.Floor(room * 0.18);
    }

    /// <summary>The tooltip is the cell's whole text, so only a cut cell has one.</summary>
    private void Cell_ToolTipOpening(object sender, ToolTipEventArgs e) => e.Handled = sender is TextBlock cell && !FilePane.IsCut(cell);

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

    private void Show(string text, string tone)
    {
        ExportMessage.Text = text;
        ExportMessage.Foreground = (Brush)FindResource(tone);
    }

    private void UpdateExportState()
    {
        if (ExportSessionsButton is null)
        {
            return;
        }

        _updatingParts = true;
        ExportAllCheck.IsChecked = SheetTable.StateOf(_exportRows);
        _updatingParts = false;
        if (_busy)
        {
            // While encrypting, a row tick must not clear the line or re-enable Export.
            return;
        }

        if (_readOnly)
        {
            ExportSessionsButton.Content = "_Export 0 Sessions…";
            AutomationProperties.SetName(ExportSessionsButton, "Export 0 Sessions…");
            ExportSessionsButton.IsEnabled = false;
            Show("saved sessions could not be read · fix sessions.json first", "Bad");
            ExportList.IsEnabled = false;
            ExportPartsRow.IsEnabled = false;
            ExportLeftOutNote.Visibility = Visibility.Collapsed;
            ShowHolds();
            return;
        }

        bool sessionsAvailable = _sessions.Count > 0;
        bool settingsAvailable = AppSettings.LoadNotice is null;
        bool layoutsAvailable = _layouts is not null;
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
            row.Say(
                row.Selected && row.Session.Jump.Length > 0 && !selectedNames.Contains(row.Session.Jump)
                    ? [$"jump host {row.Session.Jump} not exported{(row.PasswordNamesJump && ExportPasswordsCheck.IsChecked == true ? ", but its address is" : string.Empty)}"]
                    : [],
                row.HasPasswords);
        }

        bool holdsSomething = ShowHolds();

        int selected = selectedNames.Count;
        string label = profileTicked
            ? "Export Profile…"
            : selected == 1 ? "Export 1 Session…" : $"Export {selected} Sessions…";
        ExportSessionsButton.Content = "_" + label;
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

        Show(problem, "Dim"); // what is still to do, no fault
        ExportSessionsButton.IsEnabled = holdsSomething && problem.Length == 0;

        string note = "the file is encrypted with the passphrase · tell it to whoever gets the file some other way than the file itself";
        if (sessionsTicked && ExportPasswordsCheck.IsChecked != true)
        {
            note += " · no saved passwords in it: password sessions ask for theirs on the first connect";
        }

        if (AppSettings.LoadNotice is not null)
        {
            note += " · settings.json was not read whole: settings, keys and commands are left out";
        }

        if (_layouts is null)
        {
            note += " · layouts.json could not be read: layouts are left out";
        }

        ExportNote.Text = note;
    }

    /// <summary>What fits on two lines in the smallest window (the interface font is monospace).</summary>
    private const int TwoLines = 170;

    /// <summary>
    /// The <c>in the file</c> row (PLAN.md 4.4): what the file will hold for the present ticks. What can hold a secret
    /// or somebody's name is in <c>Warn</c>. False when the file would hold nothing.
    /// </summary>
    private bool ShowHolds()
    {
        List<ExportRow> rows = ExportSessionsPart.IsChecked == true ? [.. _exportRows.Where(row => row.Selected)] : [];
        List<(string Text, bool Careful)> pieces = [];
        static string Counted(int count, string what) => $"{count} {what}{(count == 1 ? string.Empty : "s")}";
        void Add(int count, string what, bool careful)
        {
            if (count > 0)
            {
                pieces.Add((Counted(count, what), careful));
            }
        }

        Add(rows.Count, "session", careful: false);
        if (ExportPasswordsCheck.IsChecked == true)
        {
            // Two sessions can share a password, which the file holds once.
            Add(rows.SelectMany(row => row.Passwords).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "saved password", careful: true);
        }

        string lines = string.Join(" and ", new[]
        {
            rows.Any(row => row.Session.Environment.Length > 0) ? "environment" : string.Empty,
            rows.Any(row => row.Session.LoginCommands.Length > 0) ? "after-login" : string.Empty,
        }.Where(kind => kind.Length > 0));
        if (lines.Length > 0)
        {
            int with = rows.Count(row => row.Session.Environment.Length > 0 || row.Session.LoginCommands.Length > 0);
            pieces.Add(($"{lines} lines of {Counted(with, "session")}, as they are", true));
        }

        AppSettings settings = AppSettings.Current;
        Add(rows.Sum(row => row.Commands) + (ExportCommandsPart.IsChecked == true ? CommandsIn(settings.Commands) : 0), "saved command", careful: true);
        string mine = string.Join(" and ", new[]
        {
            ExportSettingsPart.IsChecked == true ? "settings" : string.Empty,
            ExportKeysPart.IsChecked == true && settings.Keys.Count > 0 ? "keys" : string.Empty,
        }.Where(part => part.Length > 0));
        if (mine.Length > 0)
        {
            pieces.Add(("your " + mine, false));
        }

        string? tip = null;
        if (ExportLayoutsPart.IsChecked == true && _layouts is { Count: > 0 } layouts)
        {
            string naming = NamingOthers(layouts, rows);
            string[] names = [.. layouts.Select(layout => SessionImport.Shown(layout.Name))];
            int room = TwoLines - pieces.Sum(piece => piece.Text.Length + 3);
            int shown = Math.Min(3, names.Length);
            while (shown > 0 && Layouts(shown).Length > room)
            {
                shown--;
            }

            pieces.Add((Layouts(shown), true));
            tip = shown < names.Length ? "layouts:\n" + string.Join('\n', names) : null;

            string Layouts(int named)
            {
                string more = named < names.Length ? $" and {names.Length - named} more" : string.Empty;
                return Counted(names.Length, "layout") +
                    (named > 0 ? $" ({string.Join(", ", names[..named])}{more})" : string.Empty) + naming;
            }
        }

        bool something = pieces.Count > 0;
        if (!something)
        {
            pieces.Add(("nothing", false));
        }

        ExportHolds.Inlines.Clear();
        foreach ((string text, bool careful) in pieces)
        {
            if (ExportHolds.Inlines.Count > 0)
            {
                ExportHolds.Inlines.Add(new Run(" · "));
            }

            var run = new Run(text);
            if (careful)
            {
                run.Foreground = (Brush)FindResource("Warn");
            }

            ExportHolds.Inlines.Add(run);
        }

        ExportHolds.ToolTip = tip;
        AutomationProperties.SetHelpText(ExportHolds, tip ?? string.Empty);
        return something;
    }

    /// <summary>
    /// Hosts <paramref name="layouts"/> name outside <paramref name="rows"/> (other sessions, typed addresses, their
    /// proxies and gateways). Empty when all sessions go: the file is then for the user's own next PC.
    /// </summary>
    private string NamingOthers(IReadOnlyList<SavedLayout> layouts, List<ExportRow> rows)
    {
        if (rows.Count == _exportRows.Count)
        {
            return string.Empty;
        }

        LastTab[] tabs = [.. layouts.SelectMany(layout => layout.Tabs.Tabs)];
        int others = Others(tabs.SelectMany(tab => new[] { tab.Session, tab.Jump }), row => row.Name) +
            Others(tabs.Select(tab => tab.Target), row => row.Session.Target) +
            Others(tabs.Select(tab => tab.Proxy), row => row.Session.Proxy) +
            Others(tabs.Select(tab => tab.Rdp?.Gateway ?? string.Empty), row => row.Session.Rdp.Gateway);
        return others == 0 ? string.Empty : $", naming {others} other host{(others == 1 ? string.Empty : "s")}";

        int Others(IEnumerable<string> named, Func<ExportRow, string> inFile) => named
            .Where(name => name.Length > 0)
            .Except(rows.Select(inFile), StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    private static int CommandsIn(string text) =>
        SavedCommands.TryParse(text, out IReadOnlyList<SavedCommand> commands, out _) ? commands.Count : 0;

    private void ExportSessions_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(ExportSessions_ClickAsync(sender, e), why =>
        {
            Show($"the export did not work, {why}", "Bad");
            Live.Announce(ExportMessage);
        });

    private async Task ExportSessions_ClickAsync(object sender, RoutedEventArgs e)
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
                // Only those the sheet counted, none saved since.
                foreach (string target in _exportRows.Where(row => row.Selected).SelectMany(row => row.Passwords))
                {
                    if (SavedPasswords.Read(target) is { } password)
                    {
                        passwords[target] = password;
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Show(ex.Message, "Bad");
                Live.Announce(ExportMessage);
                return;
            }
        }

        bool isProfile = SessionExchange.IsProfile(parts);
        var dialog = new SaveFileDialog
        {
            RestoreDirectory = true,
            FileName = isProfile
                ? $"glitchpipe-profile-{DateTime.Now:yyyy-MM-dd}.json"
                : $"glitchpipe-sessions-{DateTime.Now:yyyy-MM-dd}.json",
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
            layouts = _layouts ?? []; // the ones the sheet named
        }

        AppSettings settings = AppSettings.Current;

        // Encryption runs off the UI thread (Argon2id, about 0.4 s). Meanwhile Export and Cancel are disabled, and a
        // Cancel or a new sheet drops the result.
        int generation = ++_exportGeneration;
        _busy = true;
        ExportSessionsButton.IsEnabled = false;
        ExportCancelButton.IsEnabled = false;
        ExportPartsRow.IsEnabled = false;
        Show("encrypting…", "Dim");
        Live.Announce(ExportMessage);
        try
        {
            string passphrase = ExportPassphraseField.Password;
            DateTimeOffset exportedAt = DateTimeOffset.Now;
            IReadOnlyDictionary<string, string> folderColours = _folderColours;
            string text = await Task.Run(() => SessionExchange.WriteProfile(
                new ProfileExport(parts, sessions, folderColours, passwords, settings, layouts),
                passphrase,
                exportedAt));
            if (generation != _exportGeneration)
            {
                return;
            }

            // Off the UI thread too: a dead share would freeze every window.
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
                Show(ex.Message, "Bad");
                Live.Announce(ExportMessage);
            }

            return;
        }
        catch (Exception) when (generation == _exportGeneration)
        {
            _busy = false;
            UpdateExportState();
            throw;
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

            if (parts.Contains(ProfilePart.Keys) && settings.Keys.Count > 0)
            {
                pieces.Add("keys");
            }

            if (parts.Contains(ProfilePart.Commands) && CommandsIn(settings.Commands) > 0)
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

    private sealed class ExportRow : SheetRow
    {
        public ExportRow(SavedSession session, IReadOnlyList<SavedSession> sessions, Func<string, bool> isSaved)
            : base(session)
        {
            Selected = true;
            Commands = CommandsIn(session.Commands);
            if (session.Auth == SavedSessionAuth.Password && SavedPasswords.CredentialTargetOf(session, sessions) is { } own && isSaved(own))
            {
                Passwords.Add(own);
                HasPasswords.Add("has saved password");
                PasswordNamesJump = session.Protocol == SessionProtocol.Rdp &&
                    sessions.Any(other => string.Equals(other.Name, session.Jump, StringComparison.OrdinalIgnoreCase));
            }

            if (SavedPasswords.WayTargetOf(session) is { } way && isSaved(way))
            {
                Passwords.Add(way);
                HasPasswords.Add(session.Protocol == SessionProtocol.Rdp ? "has saved gateway password" : "has saved proxy password");
            }
        }

        /// <summary>The names of the saved passwords the export reads: its own and its proxy's or gateway's.</summary>
        public List<string> Passwords { get; } = [];

        /// <summary>The same in words.</summary>
        public List<string> HasPasswords { get; } = [];

        /// <summary>
        /// A remote desktop's password name includes its jump host's address
        /// (<see cref="SavedPasswords.CredentialTargetOf"/>).
        /// </summary>
        public bool PasswordNamesJump { get; }

        /// <summary>The number of its own saved commands.</summary>
        public int Commands { get; }
    }
}
