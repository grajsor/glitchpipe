using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The settings card (PLAN.md 5): fonts, the defaults sessions use, copy and paste.</summary>
public partial class SettingsPage : UserControl
{
    /// <summary>The category list's width and the gap to the page (PLAN.md 5).</summary>
    internal const double CategoriesWidth = 152;
    internal const double CategoriesGap = 12;

    /// <summary>The page shown when Settings last closed, this run only; never saved.</summary>
    private static int _lastPage;

    private ListBoxItem[] _categoryItems = [];
    private FrameworkElement[] _pagePanels = [];

    /// <summary>The sessions the page loaded, and the startup list in its order (bare names).</summary>
    private IReadOnlyList<SavedSession> _startupSessions = [];
    private List<string> _startupNames = [];
    private string? _startupActive;
    private string[] _startupLoaded = [];
    private string? _startupLoadedActive;
    private int _startupLoadedMarks;
    private string? _startupError;
    private bool _fillingStartup;

    /// <summary>The Keyboard page's rows, in <see cref="KeyCommands.All"/>'s order.</summary>
    private readonly List<KeyRow> _keyRows = [];

    /// <summary>The message line shows a key's problem, to clear once it is fixed.</summary>
    private bool _keyMessage;

    /// <summary>The Keyboard page's index in the category list.</summary>
    private const int ConnectionsPage = 2;
    private const int KeyboardPage = 5;

    /// <summary>The three font lists are filled once (vetting J-9).</summary>
    private bool _fontsFilled;

    /// <summary>The family each font list holds only because it was the setting and is not installed here (vetting R126-7).</summary>
    private readonly Dictionary<ComboBox, string> _notInstalled = [];

    /// <summary>The Commands page's index in the category list.</summary>
    public const int CommandsPage = 6;

    public SettingsPage()
    {
        InitializeComponent();
        foreach (ColorScheme scheme in Enum.GetValues<ColorScheme>())
        {
            _ = ColorSchemeCombo.Items.Add(new SchemeChoice(scheme));
        }

        foreach (WindowColours colours in Enum.GetValues<WindowColours>())
        {
            _ = WindowColoursCombo.Items.Add(Palette.DisplayName(colours));
        }

        _categoryItems = [.. SettingsCategories.Items.OfType<ListBoxItem>()];
        _pagePanels = [PageAppearance, PageTerminal, PageConnections, PageFiles, PageStartup, PageKeyboard, PageCommands];
        BuildKeyRows();
        AgentKeyField.ItemsSource = _agentKeyChoices;
        AgentKeyField.DropDownOpened += (_, _) => RefreshAgentKeyChoices();
        AgentKeyField.SelectionChanged += (_, _) => HideAgentPassphrase();
        KeyChoices.WatchNewKey(AgentKeyField, OpenAgentNewKey);
        TabFontCombo.SelectionChanged += (_, _) => ShowTabFontWidths();
        TerminalFontCombo.SelectionChanged += (_, _) => ShowHighlightPreview();
        // Weak: the theme rows follow a palette change while the dialog is open.
        PropertyChangedEventManager.AddHandler(Palette.Current, (_, _) => ShowThemeRows(), string.Empty);
        Loaded += (_, _) => FitForm();
        SizeChanged += (_, _) => FitForm();
        FooterBar.SizeChanged += (_, _) => FitForm(); // a long message takes its lines from the form
    }

    /// <summary>
    /// The form area is as tall as the tallest form page, or as the dialog
    /// allows if that is less (the dialog sets this page's MaxHeight to its
    /// content area's, ModalDialog.UpdateHeight), so the dialog keeps one size
    /// on every page. Only the shown page is laid out (the others are
    /// collapsed), so a page scrolls only when it is itself taller than the
    /// area, and the actions stay on screen at the minimum window. The
    /// Keyboard and Commands pages take the area's height and scroll inside.
    /// </summary>
    private void FitForm()
    {
        if (_fitting)
        {
            return;
        }

        _fitting = true;
        try
        {
            double room = double.IsNaN(MaxHeight) || double.IsPositiveInfinity(MaxHeight)
                ? double.PositiveInfinity
                : Math.Max(0, MaxHeight - FooterBar.ActualHeight - FooterBar.Margin.Top - FooterBar.Margin.Bottom);
            double height = Math.Min(TallestFormPage(), room);
            FormScroll.Height = height;
            PageKeyboard.Height = height;
            PageCommands.Height = height;
        }
        finally
        {
            _fitting = false;
        }
    }

    /// <summary>
    /// The tallest of the five form pages as laid out now (the interface font
    /// changes it). A collapsed page measures nothing, so each is measured
    /// hidden: laid out, not shown.
    /// </summary>
    private double TallestFormPage()
    {
        double tallest = 0;
        foreach (FrameworkElement page in FormPages.Children.OfType<FrameworkElement>())
        {
            Visibility shown = page.Visibility;
            if (shown == Visibility.Collapsed)
            {
                page.Visibility = Visibility.Hidden;
            }

            page.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            tallest = Math.Max(tallest, page.DesiredSize.Height);
            page.Visibility = shown;
        }

        return tallest;
    }

    private bool _fitting;

    /// <summary>Raised after a save, so open tabs pick up a new default terminal font.</summary>
    public event Action<AppSettings, AppSettings>? Saved;

    public event Action? CloseRequested;

    /// <summary>OK closed the page with the links box newly ticked, and Windows does not open them here yet (PLAN.md 3.17).</summary>
    public event Action? LinksNotChosen;

    /// <summary>A question for the window's card; the dialog has stepped aside for it.</summary>
    internal event Action<Question>? Asks;

    /// <summary>The settings that were in the other folder are in use: what is open follows.</summary>
    internal event Action? OtherSettingsTaken;

    /// <summary>Fills the page from the saved settings.</summary>
    public void Open(int? page = null)
    {
        // The window and this page are reused, so clear what the last open left:
        // its message, the keyboard (a key box would take the next press as its
        // key), and its scroll offset. FillForm then resets every red mark from
        // a refused Save by recomputing the rows from the saved settings.
        ShowMessage(string.Empty, "Dim");
        if (Keyboard.FocusedElement is TextBox { Tag: KeyRow })
        {
            Keyboard.ClearFocus();
        }

        FormScroll.ScrollToTop();
        Filled(AppSettings.Current);
        LoadStartup();
        _linksLoaded = LinkRegistration.IsThisExe(LinkRegistration.Exe());
        LinksCheck.IsChecked = _linksLoaded;
        ShowLinks();
        ShowFolder();
        RefreshAgentKeyChoices();
        SessionView.ChooseKey(
            AgentKeyField,
            _agentKeyChoices,
            _agentKeyChoices.FirstOrDefault(key => key.StartsWith("~/.ssh/", StringComparison.Ordinal)) ?? KeyChoices.Default);
        HideAgentPassphrase();
        if ((page ?? _lastPage) == _lastPage && _lastPage == ConnectionsPage)
        {
            // The page shown again: no selection change shows it, so read the agent here.
            _ = ReadAgentKeysAsync();
        }

        SelectPage(page ?? _lastPage);
        // Again at each open: a saved interface font changes the pages' heights.
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, FitForm);
        // Deferred: the page is not laid out yet when the dialog opens.
        _ = Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input,
            () => FirstFieldOf(_lastPage).Focus());
    }

    /// <summary>Shows one page and remembers it for the next open (this run only).</summary>
    private void ShowPage(int index)
    {
        if (index < 0 || index >= _pagePanels.Length)
        {
            return;
        }

        _lastPage = index;
        if (index == ConnectionsPage)
        {
            _ = ReadAgentKeysAsync();
        }

        for (int i = 0; i < _pagePanels.Length; i++)
        {
            // Collapsed: only the shown page is in the scroll extent, so a short
            // page never scrolls; FitForm keeps the area at the tallest page's
            // height, so the dialog's height (and the category list) never moves.
            _pagePanels[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        }

        // One scroller for every page: a page shown is shown from its top, not
        // at the offset the last page was scrolled to.
        FormScroll.ScrollToTop();
    }

    // ---- the agent's keys (PLAN.md 3.10) ----

    private readonly ObservableCollection<string> _agentKeyChoices = [];
    private int _agentRead;
    private bool _agentBusy;
    private string? _agentShare;
    private long _agentShareSaid;
    private NewKeyPage? _agentNewKeyPage;

    /// <summary>The dialog this page is shown in: New Key… shows its page there.</summary>
    internal ModalDialog? Host { get; set; }

    private void RefreshAgentKeyChoices() =>
        KeyChoices.Refresh(_agentKeyChoices, AgentKeyField.SelectedItem as string, SavedSessionStore.Shared.Read().Sessions);

    /// <summary>
    /// Enter in the agent's key list or passphrase, or on Add, is Add (PLAN.md 3.10),
    /// not the dialog's default OK, which closed Settings and added nothing; a held
    /// Enter is one Add.
    /// </summary>
    private void AgentKey_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (sender is ComboBox { IsDropDownOpen: true }))
        {
            return;
        }

        e.Handled = true;
        if (!e.IsRepeat)
        {
            AgentKeyAdd_Click(sender, new RoutedEventArgs());
        }
    }

    internal void ForgetPassphrase() => HideAgentPassphrase();

    private void HideAgentPassphrase()
    {
        AgentPassphraseRow.Visibility = Visibility.Collapsed;
        AgentKeyPassphrase.Clear();
        _agentShare = null;
    }

    /// <summary>Lists the agent's keys (off the UI thread); <paramref name="done"/> goes before the count.</summary>
    private async Task ReadAgentKeysAsync(string? done = null)
    {
        int read = ++_agentRead;
        (IReadOnlyList<AgentIdentity>? keys, string? error) = await Task.Run<(IReadOnlyList<AgentIdentity>?, string?)>(() =>
        {
            try
            {
                return (AgentKeyring.List(), null);
            }
            catch (Exception ex) when (ex is SshConnectException or IOException or Renci.SshNet.Common.SshException)
            {
                return (null, ex.Message);
            }
        }).ConfigureAwait(true);
        if (read != _agentRead)
        {
            return;
        }

        AgentKeyList.Children.Clear();
        if (keys is null)
        {
            AgentAddRow.Visibility = Visibility.Collapsed;
            HideAgentPassphrase();
            SayAgent(error ?? AgentKeyring.NoAgentText, error == AgentKeyring.NoAgentText ? "Warn" : "Bad");
            return;
        }

        AgentAddRow.Visibility = Visibility.Visible;
        foreach (AgentIdentity key in keys)
        {
            _ = AgentKeyList.Children.Add(AgentKeyRow(key));
        }

        string count = keys.Count == 1 ? "1 key" : $"{keys.Count} keys";
        if (done is not null)
        {
            _agentShare = null; // its warning is gone from the line
            SayAgent($"{done} · {count}", "Ok");
            return;
        }

        if (_agentShare is not null)
        {
            return; // the warning about a share stays until it is answered
        }

        bool windows = SshAgent.PipePath.Equals(@"\\.\pipe\openssh-ssh-agent", StringComparison.OrdinalIgnoreCase);
        SayAgent(
            windows
                ? $"Windows OpenSSH agent · {count} · changes apply at once, not on OK; it keeps its keys after a restart"
                : $"agent at {SshAgent.PipePath} · {count} · changes apply at once, not on OK",
            "Dim");
    }

    /// <summary>One key: type, short fingerprint (the whole one as its tooltip), comment, Remove.</summary>
    private Grid AgentKeyRow(AgentIdentity key)
    {
        var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        // The comment follows the fingerprint and takes what is left, so a row
        // reads as one line: type, fingerprint, comment … Remove.
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string label = key.Comment.Length > 0 ? key.Comment : key.ShortFingerprint;
        TextBlock Cell(string text, int column, string brush, string id)
        {
            var cell = new TextBlock
            {
                Text = text,
                FontFamily = (FontFamily)FindResource("Mono"),
                FontSize = 12,
                Foreground = (Brush)FindResource(brush),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 16, 0),
            };
            AutomationProperties.SetAutomationId(cell, id);
            Grid.SetColumn(cell, column);
            _ = row.Children.Add(cell);
            return cell;
        }

        _ = Cell(key.Type, 0, "Fg", "AgentKeyType");
        Cell(key.ShortFingerprint, 1, "Fg", "AgentKeyFingerprint").ToolTip = key.Fingerprint;
        Cell(key.Comment, 2, "Dim", "AgentKeyComment").ToolTip = key.Comment.Length > 0 ? key.Comment : null;
        var remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(remove, $"Remove {label} from the agent");
        AutomationProperties.SetAutomationId(remove, "AgentKeyRemove");
        remove.Click += async (_, _) => await RemoveAgentKeyAsync(key.Blob, label).ConfigureAwait(true);
        Grid.SetColumn(remove, 3);
        _ = row.Children.Add(remove);
        return row;
    }

    private async Task RemoveAgentKeyAsync(byte[] blob, string label)
    {
        if (_agentBusy)
        {
            return;
        }

        _agentBusy = true;
        string? failure = await Task.Run(() =>
        {
            try
            {
                AgentKeyring.Remove(blob);
                return null;
            }
            catch (Exception ex) when (ex is SshConnectException or IOException)
            {
                return ex.Message;
            }
        }).ConfigureAwait(true);
        _agentBusy = false;
        if (failure is not null)
        {
            SayAgent(failure, "Bad");
            return;
        }

        await ReadAgentKeysAsync($"removed {label}").ConfigureAwait(true);
        AgentKeyField.Focus();
    }

    private async void AgentKeyAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_agentBusy)
        {
            return;
        }

        string chosen = SessionView.ChosenKey(AgentKeyField);
        if (chosen.Length == 0)
        {
            SayAgent("pick a key file", "Bad");
            AgentKeyField.Focus();
            return;
        }

        switch (Session.KindOfKey(chosen, out string path))
        {
            case PathKind.Device:
                SayAgent($"key path not supported: {path}", "Bad");
                return;

            // The list holds every saved session's key: the first Add says that
            // this one is on a share, the second opens it (PLAN.md 2.3), but
            // not the second half of a double click, before that was read.
            case PathKind.Network when path != _agentShare:
                _agentShare = path;
                _agentShareSaid = Stopwatch.GetTimestamp();
                SayAgent($"the key is on a network share ({path}) · Add again to open it", "Warn");
                return;

            case PathKind.Network when Stopwatch.GetElapsedTime(_agentShareSaid) < TimeSpan.FromMilliseconds(500):
                return;
        }

        string? passphrase = AgentPassphraseRow.Visibility == Visibility.Visible ? AgentKeyPassphrase.Password : null;
        _agentBusy = true;
        AgentKeyAddButton.IsEnabled = false;
        SayAgent("adding…", "Dim");
        (bool locked, string? failure) = await Task.Run<(bool, string?)>(() =>
        {
            try
            {
                AgentKeyring.Add(path, passphrase);
                return (false, null);
            }
            catch (Renci.SshNet.Common.SshPassPhraseNullOrEmptyException)
            {
                return (true, null);
            }
            catch (Exception ex) when (Session.IsWrongPassphrase(ex))
            {
                return (true, "wrong passphrase");
            }
            catch (Exception ex) when (ex is SshConnectException or Renci.SshNet.Common.SshException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return (false, ex.Message);
            }
        }).ConfigureAwait(true);
        _agentBusy = false;
        AgentKeyAddButton.IsEnabled = true;
        if (locked)
        {
            bool asked = AgentPassphraseRow.Visibility == Visibility.Visible;
            AgentPassphraseRow.Visibility = Visibility.Visible;
            SayAgent(failure ?? (asked ? "enter the key's passphrase" : "the key is encrypted · enter its passphrase and Add again"), failure is null && !asked ? "Dim" : "Bad");
            AgentKeyPassphrase.Clear();
            _ = AgentKeyPassphrase.Focus();
            return;
        }

        if (failure is not null)
        {
            SayAgent(failure, "Bad");
            return;
        }

        HideAgentPassphrase();
        string name = await Task.Run(() => AgentKeyring.CommentFor(path)).ConfigureAwait(true); // a file, maybe on a share
        await ReadAgentKeysAsync($"added {name}").ConfigureAwait(true);
        AgentKeyField.Focus();
    }

    /// <summary>New Key… in the add list: the new key page, as a page of the Settings dialog.</summary>
    private void OpenAgentNewKey()
    {
        if (Host is not { } dialog || dialog.Page is NewKeyPage)
        {
            return;
        }

        var page = new NewKeyPage();
        _agentNewKeyPage = page;
        Action back = () => { };
        back = () =>
        {
            if (!ReferenceEquals(_agentNewKeyPage, page))
            {
                return;
            }

            dialog.PageBackRequested -= back;
            _agentNewKeyPage = null;
            dialog.ShowForm();
            AgentKeyField.Focus();
        };
        page.CancelRequested += back;
        page.Made += path =>
        {
            KeyChoices.Remember(path);
            RefreshAgentKeyChoices();
            SessionView.ChooseKey(AgentKeyField, _agentKeyChoices, Session.DisplayKey(path));
            back();
        };
        dialog.PageBackRequested += back;
        dialog.ShowPage(page, "new key · settings");
    }

    private void SayAgent(string text, string brush)
    {
        AgentKeysMessage.Text = text;
        AgentKeysMessage.Foreground = (Brush)FindResource(brush);
        Live.Announce(AgentKeysMessage);
    }

    /// <summary>Shows a page of the open dialog, its edits kept.</summary>
    public void ShowPageAt(int index) => SelectPage(index);

    private void SelectPage(int index)
    {
        if (_categoryItems.Length > 0)
        {
            SettingsCategories.SelectedIndex = Math.Clamp(index, 0, _categoryItems.Length - 1);
        }
    }

    /// <summary>The first field the keyboard goes to when a page is shown.</summary>
    private Control FirstFieldOf(int index) => index switch
    {
        1 => WordDelimitersField,
        2 => KeepAliveDefaultField,
        3 => EditorField,
        4 => StartupList,
        KeyboardPage => KeyboardScroll, // a key's box would take the next press, Ctrl+Tab too, as its key
        CommandsPage => SettingsCommands,
        _ => InterfaceFontCombo,
    };

    private void SettingsCategories_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsCategories.SelectedIndex >= 0)
        {
            ShowPage(SettingsCategories.SelectedIndex);
        }
    }

    /// <summary>Selects the page a field lives on; Save's jump to a bad value.</summary>
    private void ShowPageOf(FrameworkElement field)
    {
        for (int i = 0; i < _pagePanels.Length; i++)
        {
            if (_pagePanels[i].IsAncestorOf(field))
            {
                SelectPage(i);
                return;
            }
        }
    }

    /// <summary>What the form was filled with: a save writes only what is another value now.</summary>
    private AppSettings _filled = new();

    private void Filled(AppSettings settings)
    {
        // As the form has it: an interval that was never chosen shows as the one in use.
        _filled = settings with { UpdateInterval = settings.UpdatesEvery() };
        FillForm(settings);
    }

    /// <summary>Fills every control from <paramref name="settings"/>, saved or not.</summary>
    private void FillForm(AppSettings settings)
    {
        // The installed families do not change in a run: the three font lists
        // are built on the first open and only their selection changes after
        // that (vetting J-9).
        if (!_fontsFilled)
        {
            _fontsFilled = true;
            Fill(InterfaceFontCombo, settings.InterfaceFont);
            Fill(TerminalFontCombo, settings.TerminalFont);
            Fill(TabFontCombo, settings.TabFont, InstalledFonts.All);
        }
        else
        {
            SelectFont(InterfaceFontCombo, settings.InterfaceFont);
            SelectFont(TerminalFontCombo, settings.TerminalFont);
            SelectFont(TabFontCombo, settings.TabFont);
        }

        TabTitleCombo.SelectedIndex = (int)settings.TabTitle;
        DrawerPlacementCombo.SelectedIndex = (int)settings.DrawerPlacement;
        ColorSchemeCombo.SelectedIndex = (int)settings.ColorScheme;
        ThemeCombo.SelectedIndex = (int)settings.Theme;
        WindowColoursCombo.SelectedIndex = (int)settings.WindowColours;
        ShowThemeRows();
        BellCombo.SelectedIndex = (int)settings.Bell;
        BellToneField.Text = settings.BellToneHertz.ToString(CultureInfo.InvariantCulture);
        BellLengthField.Text = settings.BellToneMilliseconds.ToString(CultureInfo.InvariantCulture);
        TabFontWidthCombo.SelectedIndex = (int)settings.TabFontWidth;
        ShowTabFontWidths();
        CursorShapeCombo.SelectedIndex = (int)settings.CursorShape;
        CursorBlinkCheck.IsChecked = settings.CursorBlink;
        TerminalFontSizeField.Text = settings.TerminalFontSize.ToString(CultureInfo.InvariantCulture);
        KeepAliveDefaultField.Text = settings.KeepAliveSeconds.ToString(CultureInfo.InvariantCulture);
        CompressionDefaultCombo.SelectedIndex = settings.Compression ? 1 : 0;
        ReconnectCheck.IsChecked = settings.ReconnectAutomatically;
        ReconnectDelaysField.Text = ReconnectSchedule.Format(settings.ReconnectDelaysSeconds);
        ReconnectGiveUpField.Text = settings.ReconnectGiveUpMinutes.ToString(CultureInfo.InvariantCulture);
        WakeProgramField.Text = settings.WakeProgram;
        EditorField.Text = settings.Editor;
        ViewerField.Text = settings.Viewer;
        ScrollbackLinesField.Text = settings.ScrollbackLines.ToString(CultureInfo.InvariantCulture);
        ScrollToBottomOnInputCheck.IsChecked = settings.ScrollToBottomOnInput;
        AgentForwardingCheck.IsChecked = settings.AgentForwarding;
        AskBeforeAgentSignsCheck.IsChecked = settings.AskBeforeAgentSigns;
        WordDelimitersField.Text = settings.WordDelimiters;
        HighlightCheck.IsChecked = settings.HighlightKeywords;
        HighlightRedField.Text = settings.HighlightRed;
        HighlightYellowField.Text = settings.HighlightYellow;
        HighlightGreenField.Text = settings.HighlightGreen;
        HighlightCyanField.Text = settings.HighlightCyan;
        ClickDriftField.Text = settings.ClickDriftPixels.ToString(CultureInfo.InvariantCulture);
        RightClickPastesCheck.IsChecked = settings.RightClickPastes;
        EditMultiLinePasteCheck.IsChecked = settings.EditMultiLinePaste;
        ServerSetsClipboardCheck.IsChecked = settings.ServerSetsClipboard;
        LogFolderField.Text = settings.LogFolder;
        LogTimestampsCheck.IsChecked = settings.LogTimestamps;
        LogKeepDaysField.Text = settings.LogKeepDays.ToString(CultureInfo.InvariantCulture);
        SettingsCommands.Text = settings.Commands;
        ReopenTabsCheck.IsChecked = settings.ReopenTabs;
        CheckUpdatesCheck.IsChecked = settings.CheckForUpdates;
        UpdateIntervalCombo.SelectedIndex = (int)settings.UpdatesEvery();
        foreach (KeyRow row in _keyRows)
        {
            row.Chord = settings.KeyMap[row.Info.Command];
        }

        ShowMessage(string.Empty, "Dim");
        ShowKeys();
        ShowHighlightPreview();
    }

    /// <summary>
    /// The width choice only does something for a family with narrower faces
    /// (Bahnschrift; most have one width, and WPF never narrows a font itself):
    /// greyed, keeping its value, with a note otherwise (the user, 2026-12-10).
    /// </summary>
    private void ShowTabFontWidths()
    {
        bool widths = TabFontCombo.SelectedItem is string name && HasWidths(name);
        TabFontWidthCombo.IsEnabled = widths;
        TabFontWidthNote.Visibility = widths ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool HasWidths(string family)
    {
        try
        {
            return new System.Windows.Media.FontFamily(family).FamilyTypefaces
                .Select(face => face.Stretch)
                .Distinct()
                .Skip(1)
                .Any();
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private void Fill(ComboBox combo, string selected) => Fill(combo, selected, MonospaceFonts.All);

    /// <summary>
    /// Selects a family from a list this page has filled already, adding it when
    /// it is new (vetting J-9). A family added earlier only because it was the
    /// setting goes once another is selected, as when every open refilled the list.
    /// </summary>
    private void SelectFont(ComboBox combo, string family)
    {
        if (_notInstalled.TryGetValue(combo, out string? earlier) && !string.Equals(earlier, family, StringComparison.Ordinal))
        {
            _ = _notInstalled.Remove(combo);
            combo.Items.Remove(earlier);
        }

        AddIfMissing(combo, family);
        combo.SelectedItem = family;
    }

    private void Fill(ComboBox combo, string selected, IReadOnlyList<string> families)
    {
        combo.Items.Clear();
        foreach (string family in families)
        {
            combo.Items.Add(family);
        }

        _notInstalled.Remove(combo);
        AddIfMissing(combo, selected);
        combo.SelectedItem = selected;
    }

    private void AddIfMissing(ComboBox combo, string family)
    {
        if (!combo.Items.Contains(family))
        {
            combo.Items.Insert(0, family); // not installed here: kept, Theme.xaml's fallbacks apply
            _notInstalled[combo] = family;
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Save(closes: false);

    private void Ok_Click(object sender, RoutedEventArgs e) => Save(closes: true);

    /// <param name="keep">The answer, when both folders hold settings.</param>
    private void Save(bool closes, KeepSettings? keep = null)
    {
        bool linksBefore = _linksLoaded;
        if (Apply(closes, keep) && closes)
        {
            CloseRequested?.Invoke();
            if (_linksLoaded && !linksBefore && !LinkRegistration.IsChosen())
            {
                LinksNotChosen?.Invoke();
            }
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>Sounds the typed tone and length without saving them; a refused value is shown as Save shows it.</summary>
    private void PlayBellTone_Click(object sender, RoutedEventArgs e)
    {
        var typed = AppSettings.Current with
        {
            BellToneHertz = int.TryParse(BellToneField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int hertz)
                ? hertz
                : -1,
            BellToneMilliseconds = int.TryParse(BellLengthField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int milliseconds)
                ? milliseconds
                : -1,
        };
        if (!AppSettings.TryValidate(typed, out string error))
        {
            ShowMessage(error, "Bad");
            Control field = error.StartsWith("bell tone", StringComparison.Ordinal) ? BellToneField : BellLengthField;
            ShowPageOf(field);
            field.Focus();
            return;
        }

        BellSignal.PlayTone(typed.BellToneHertz, typed.BellToneMilliseconds);
    }

    /// <summary>Fills the form with the built-in values; nothing is written until Apply or OK.</summary>
    private void Defaults_Click(object sender, RoutedEventArgs e)
    {
        FillForm(new AppSettings());
        LinksCheck.IsChecked = false;
        ShowLinks();
        ShowMessage("defaults filled · Apply or OK saves them", "Dim");
    }

    /// <summary>
    /// Writes and applies the form; false means a message is showing or a question
    /// is asked, and the card must stay open (a refused value or a failed sessions write). A
    /// settings file that could not be opened at start is not rewritten: the
    /// line says so and the result is still true, as the settings apply.
    /// </summary>
    private bool Apply(bool closes, KeepSettings? keep)
    {
        // A key's problem is said as the page says it, on the Keyboard page.
        if (KeyMap.FirstProblem(ChangedKeys()) is { } keyProblem)
        {
            ShowKeyProblem(keyProblem.Message);
            SelectPage(KeyboardPage);
            RowOf(keyProblem.Command).Field.Focus();
            return false;
        }

        var settings = AppSettings.Current with
        {
            InterfaceFont = InterfaceFontCombo.SelectedItem as string ?? AppSettings.DefaultFont,
            TerminalFont = TerminalFontCombo.SelectedItem as string ?? AppSettings.DefaultFont,
            TerminalFontSize = int.TryParse(TerminalFontSizeField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int size)
                ? size
                : -1,
            KeepAliveSeconds = int.TryParse(KeepAliveDefaultField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
                ? seconds
                : -1,
            Compression = CompressionDefaultCombo.SelectedIndex == 1,
            ReconnectAutomatically = ReconnectCheck.IsChecked == true,
            ReconnectDelaysSeconds = ReconnectSchedule.TryParseDelays(ReconnectDelaysField.Text, out int[] reconnectDelays)
                ? new DelayList(reconnectDelays)
                : new DelayList([0]),
            ReconnectGiveUpMinutes = int.TryParse(ReconnectGiveUpField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int giveUpMinutes)
                ? giveUpMinutes
                : -1,
            WakeProgram = WakeProgramField.Text.Trim(),
            Editor = EditorField.Text.Trim(),
            Viewer = ViewerField.Text.Trim(),
            ScrollbackLines = int.TryParse(ScrollbackLinesField.Text.Trim(), NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int scrollback)
                ? scrollback
                : -1,
            WordDelimiters = WordDelimitersField.Text,
            HighlightKeywords = HighlightCheck.IsChecked == true,
            HighlightRed = HighlightRedField.Text,
            HighlightYellow = HighlightYellowField.Text,
            HighlightGreen = HighlightGreenField.Text,
            HighlightCyan = HighlightCyanField.Text,
            ClickDriftPixels = int.TryParse(ClickDriftField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int drift)
                ? drift
                : -1,
            ScrollToBottomOnInput = ScrollToBottomOnInputCheck.IsChecked == true,
            AgentForwarding = AgentForwardingCheck.IsChecked == true,
            AskBeforeAgentSigns = AskBeforeAgentSignsCheck.IsChecked == true,
            RightClickPastes = RightClickPastesCheck.IsChecked == true,
            EditMultiLinePaste = EditMultiLinePasteCheck.IsChecked == true,
            ServerSetsClipboard = ServerSetsClipboardCheck.IsChecked == true,
            TabTitle = TabTitleCombo.SelectedIndex >= 0 ? (TabTitleMode)TabTitleCombo.SelectedIndex : TabTitleMode.Name,
            DrawerPlacement = DrawerPlacementCombo.SelectedIndex >= 0 ? (DrawerPlacement)DrawerPlacementCombo.SelectedIndex : DrawerPlacement.Group,
            TabFont = TabFontCombo.SelectedItem as string ?? AppSettings.DefaultTabFont,
            TabFontWidth = TabFontWidthCombo.SelectedIndex >= 0 ? (TabFontWidth)TabFontWidthCombo.SelectedIndex : TabFontWidth.Normal,
            CursorShape = CursorShapeCombo.SelectedIndex >= 0 ? (CursorShape)CursorShapeCombo.SelectedIndex : CursorShape.Block,
            ColorScheme = ColorSchemeCombo.SelectedIndex >= 0 ? (ColorScheme)ColorSchemeCombo.SelectedIndex : ColorScheme.Xterm,
            Theme = ThemeCombo.SelectedIndex >= 0 ? (AppTheme)ThemeCombo.SelectedIndex : AppTheme.Dark,
            WindowColours = WindowColoursCombo.SelectedIndex >= 0 ? (WindowColours)WindowColoursCombo.SelectedIndex : WindowColours.BlueGrey,
            Bell = BellCombo.SelectedIndex >= 0 ? (Bell)BellCombo.SelectedIndex : Bell.Flash,
            BellToneHertz = int.TryParse(BellToneField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int bellHertz)
                ? bellHertz
                : -1,
            BellToneMilliseconds = int.TryParse(BellLengthField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int bellMilliseconds)
                ? bellMilliseconds
                : -1,
            CursorBlink = CursorBlinkCheck.IsChecked == true,
            LogFolder = LogFolderField.Text.Trim(),
            LogTimestamps = LogTimestampsCheck.IsChecked == true,
            LogKeepDays = int.TryParse(LogKeepDaysField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int keepDays)
                ? keepDays
                : -1,
            Commands = SettingsCommands.Text,
            ReopenTabs = ReopenTabsCheck.IsChecked == true,
            CheckForUpdates = CheckUpdatesCheck.IsChecked == true,
            UpdateInterval = UpdateIntervalCombo.SelectedIndex >= 0 ? (CheckEvery)UpdateIntervalCombo.SelectedIndex : CheckEvery.Day,
            Keys = new KeyList(new KeyMap(ChangedKeys()).Write()),
        };
        if (!AppSettings.TryValidate(settings, out string error) ||
            (error = KeywordHighlight.NotForTerminal(settings) ?? string.Empty).Length > 0)
        {
            ShowMessage(error, "Bad");
            Control field = error.StartsWith("keepalive", StringComparison.Ordinal) ? KeepAliveDefaultField
                : error.StartsWith("retry delays", StringComparison.Ordinal) ? ReconnectDelaysField
                : error.StartsWith("give up", StringComparison.Ordinal) ? ReconnectGiveUpField
                : error.StartsWith("scrollback", StringComparison.Ordinal) ? ScrollbackLinesField
                : error.StartsWith("word", StringComparison.Ordinal) ? WordDelimitersField
                : error.StartsWith("highlight red", StringComparison.Ordinal) ? HighlightRedField
                : error.StartsWith("highlight yellow", StringComparison.Ordinal) ? HighlightYellowField
                : error.StartsWith("highlight green", StringComparison.Ordinal) ? HighlightGreenField
                : error.StartsWith("highlight cyan", StringComparison.Ordinal) ? HighlightCyanField
                : error.StartsWith("click drift", StringComparison.Ordinal) ? ClickDriftField
                : error.StartsWith("bell tone", StringComparison.Ordinal) ? BellToneField
                : error.StartsWith("bell length", StringComparison.Ordinal) ? BellLengthField
                : error.StartsWith("log folder", StringComparison.Ordinal) ? LogFolderField
                : error.StartsWith("keep logs", StringComparison.Ordinal) ? LogKeepDaysField
                : error.StartsWith("commands", StringComparison.Ordinal) ? SettingsCommands
                : error.StartsWith("keys", StringComparison.Ordinal) ? _keyRows[0].Field
                : TerminalFontSizeField;
            ShowPageOf(field);
            field.Focus();
            return false;
        }

        // Every value is good, and none is written yet: they go into the settings that are in use after the move.
        if (!MoveFolder(closes, keep))
        {
            return false;
        }

        // The settings in force before this save: tabs re-apply only what this
        // save changed (vetting J-4).
        AppSettings before = AppSettings.Current;
        bool written;
        try
        {
            // Only what the user changed here: another window may have imported a profile, and a tab
            // added to the save offer's Never list, since the form was filled (vetting R126-4).
            AppSettings form = settings;
            written = AppSettings.Update(
                latest => AppSettings.WithForm(latest, _filled, form) with { NeverOfferSave = latest.NeverOfferSave }, out settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
            return false;
        }

        Filled(settings); // Apply leaves the page open: it shows what is in force
        Saved?.Invoke(before, settings);
        // The interface font may have changed the pages' heights.
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, FitForm);

        // The settings are applied before the sessions write, so a write that
        // fails leaves them in force and only keeps the dialog open. The
        // Startup page's order goes to sessions.json even when settings.json
        // was refused: that is another file, and it loaded (F345-1).
        if (!SaveStartup() || !SaveLinks())
        {
            return false;
        }

        if (!written)
        {
            // The file could not be opened at start: the settings apply in
            // memory only, and the line says so. Apply stays open to show it;
            // OK closes, as the change is in force (T67-2, F345-1).
            ShowMessage("settings.json is not overwritten this run · these settings last until the app closes", "Warn");
            return true;
        }

        ShowMessage("saved", "Ok");
        return true;
    }

    private void DefaultDelimiters_Click(object sender, RoutedEventArgs e) => WordDelimitersField.Text = AppSettings.DefaultWordDelimiters;

    // ------------------------------------------------------------ ssh:// links

    /// <summary>What the links box was filled with: only a box that was changed writes.</summary>
    private bool _linksLoaded;

    /// <summary>
    /// How it stands with <c>ssh://</c> links (PLAN.md 3.17), beside a box that is as saved: whether Windows opens them
    /// here, or which other copy has them.
    /// </summary>
    internal void ShowLinks()
    {
        string? exe = LinkRegistration.Exe();
        bool here = LinkRegistration.IsThisExe(exe);
        bool chosen = here && LinkRegistration.IsChosen();
        LinksState.Visibility = exe is not null && (!here || LinksCheck.IsChecked == true) ? Visibility.Visible : Visibility.Collapsed;
        LinksMessage.Text = !here ? $"they open {exe}" : chosen ? "Windows opens them here" : "Windows does not open them here yet";
        LinksMessage.Foreground = (Brush)FindResource(here && !chosen ? "Warn" : "Dim");
        ChooseLinksButton.Visibility = here && !chosen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LinksCheck_Click(object sender, RoutedEventArgs e) => ShowLinks();

    private async void ChooseLinks_Click(object sender, RoutedEventArgs e)
    {
        if (!await LinkRegistration.OpenWindowsPageAsync().ConfigureAwait(true))
        {
            ShowMessage(LinkRegistration.NoWindowsPage, "Bad");
        }
    }

    /// <summary>Writes or removes the registration when the box was changed; false when the registry refused.</summary>
    private bool SaveLinks()
    {
        bool on = LinksCheck.IsChecked == true;
        if (on != _linksLoaded)
        {
            if ((on ? LinkRegistration.Add() : LinkRegistration.Remove()) is { } refusal)
            {
                ShowMessage(refusal, "Bad");
                SelectPage(ConnectionsPage);
                return false;
            }

            _linksLoaded = on;
        }

        ShowLinks();
        return true;
    }

    // ---------------------------------------------------------- settings folder

    /// <summary>What the folder box was filled with: only a box that was changed moves the settings.</summary>
    private bool _folderLoaded;

    /// <summary>The question about the two folders, while it waits for its answer.</summary>
    internal Question? Asked { get; private set; }

    /// <summary>Where the settings are (PLAN.md 5): the box, and the line that says it and why it cannot be otherwise.</summary>
    private void ShowFolder()
    {
        _folderLoaded = AppFolders.Place == SettingsPlace.Roaming;
        FolderCheck.IsChecked = _folderLoaded;
        FolderCheck.IsEnabled = !_folderLoaded || AppFolders.WhyNotBesideExe is null;
        string large = AppFolders.Settings == AppFolders.Local
            ? "updates and other large files always stay there"
            : $"updates and other large files stay in {Short(AppFolders.Local)}";
        FolderNow.Text = $"now: {Short(AppFolders.Settings)} · {AppFolders.WhyNotBesideExe ?? large}";

        static string Short(string path)
        {
            foreach ((string name, Environment.SpecialFolder folder) in (ReadOnlySpan<(string, Environment.SpecialFolder)>)
                [("%APPDATA%", Environment.SpecialFolder.ApplicationData), ("%LOCALAPPDATA%", Environment.SpecialFolder.LocalApplicationData)])
            {
                string whole = Environment.GetFolderPath(folder);
                if (whole.Length > 0 && path.StartsWith(whole + @"\", StringComparison.OrdinalIgnoreCase))
                {
                    return name + path[whole.Length..];
                }
            }

            return path;
        }
    }

    /// <summary>
    /// Moves the settings when the box was changed. When the other folder holds settings already, the window's card asks
    /// first, and its answer saves again with <paramref name="keep"/>. False when it asks, or says why nothing moved.
    /// </summary>
    private bool MoveFolder(bool closes, KeepSettings? keep)
    {
        if (FolderCheck.IsChecked == _folderLoaded)
        {
            return true;
        }

        SettingsPlace place = FolderCheck.IsChecked == true ? SettingsPlace.Roaming : SettingsPlace.BesideExe;
        if (keep is null && AppFolders.FoundIn(place) is { } there)
        {
            AskWhichSettings(place, there, closes);
            return false;
        }

        // What is still on its way into the files is written where they are now.
        LastTabs.Flush();
        JumpListBuilder.FlushPending();
        SessionView.FinishForwardWrites();
        if (AppFolders.MoveTo(place, keep ?? KeepSettings.Mine) is { } refusal)
        {
            ShowMessage(refusal, "Bad");
            ShowPageOf(FolderCheck);
            FolderCheck.Focus();
            return false;
        }

        ShowFolder();
        if (keep is KeepSettings.Others)
        {
            AppSettings before = AppSettings.Current;
            AppSettings taken = AppSettings.Load();
            Saved?.Invoke(before, taken);
            OtherSettingsTaken?.Invoke();
            RefreshAgentKeyChoices();
            LoadStartup(); // these sessions' own list: one changed on the page was of the sessions that are put away
        }

        return true;
    }

    /// <summary>Both folders hold settings: which ones are used is the user's to say, and Cancel puts the box back.</summary>
    private void AskWhichSettings(SettingsPlace place, FoundSettings there, bool closes)
    {
        FoundSettings here = AppFolders.InUse();
        bool thereIsNewer = there.ChangedUtc > here.ChangedUtc;
        (FoundSettings beside, FoundSettings roaming) = place == SettingsPlace.BesideExe ? (there, here) : (here, there);
        IReadOnlyList<string> Row(string name, FoundSettings found) =>
        [
            name,
            found.ChangedUtc == DateTime.MinValue
                ? "nothing saved yet"
                : $"changed {found.ChangedUtc.ToLocalTime().ToString(found.ChangedUtc.ToLocalTime().Year == DateTime.Now.Year ? "d MMMM HH:mm" : "d MMMM yyyy HH:mm", CultureInfo.InvariantCulture)}",
            found.Sessions switch { null => "sessions cannot be read", 1 => "1 session", { } count => $"{count} sessions" },
            ReferenceEquals(found, thereIsNewer ? there : here) ? "newer" : string.Empty,
        ];
        Asked = new Question
        {
            Text = "There are settings in both places · which ones do you want?",
            Rows = [Row("beside the app", beside), Row("in %APPDATA%", roaming)],
            Note = $"the others are kept as a backup, in the folder “GlitchPipe before {DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}”",
            Action = "Use the Newer Ones",
            OnYes = () => Answered(() => Save(closes, thereIsNewer ? KeepSettings.Others : KeepSettings.Mine)),
            More = [new QuestionChoice("Use the Older Ones", () => Answered(() => Save(closes, thereIsNewer ? KeepSettings.Mine : KeepSettings.Others)))],
            OnCancel = () => Answered(() => FolderCheck.IsChecked = _folderLoaded),
        };
        ShowMessage(string.Empty, "Dim");
        Asks?.Invoke(Asked); // while the keyboard is still in the dialog, where it comes back to
        Host?.SuspendForPrompt();

        void Answered(Action answer)
        {
            Asked = null;
            answer();
            if (Host is not { IsSuspended: true } dialog)
            {
                return; // OK, and it is closed
            }

            dialog.ResumeAfterPrompt();
            ShowPageOf(FolderCheck);
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => FolderCheck.Focus());
        }
    }

    // ------------------------------------------------------------------ startup

    /// <summary>Fills the Startup page from sessions.json (PLAN.md 5).</summary>
    private void LoadStartup()
    {
        _startupSessions = [];
        _startupNames = [];
        _startupActive = null;
        _startupLoadedMarks = 0;
        _startupError = null;
        try
        {
            SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
            _startupSessions = loaded.Sessions;
            _startupError = loaded.Error;
            IReadOnlyList<SavedSession> ordered = SavedSessionStore.InStartupOrder(loaded.Sessions);
            _startupNames = [.. ordered.Select(session => session.Name)];
            _startupActive = SavedSessionStore.ActiveStartup(ordered)?.Name;
            _startupLoadedMarks = loaded.Sessions.Count(session => session.StartupActive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _startupError = ex.Message;
        }

        _startupLoaded = [.. _startupNames];
        _startupLoadedActive = _startupActive;
        ShowStartup();
    }

    private static string DisplayOf(SavedSession session) =>
        session.Folder.Length > 0 ? $"{session.Folder} / {session.Name}" : session.Name;

    private string DisplayOf(string name) =>
        _startupSessions.FirstOrDefault(session => string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase)) is { } session
            ? DisplayOf(session)
            : name;

    private void ShowStartup()
    {
        int chosen = _startupActive is null
            ? -1
            : _startupNames.FindIndex(name => string.Equals(name, _startupActive, StringComparison.OrdinalIgnoreCase));
        bool hasChoice = chosen >= 0;
        int marked = hasChoice ? chosen : _startupNames.Count - 1;
        _fillingStartup = true;
        try
        {
            StartupList.ItemsSource = _startupNames
                .Select((name, index) => new StartupRow(
                    DisplayOf(name),
                    index == marked,
                    hasChoice && index == chosen))
                .ToArray();
            StartupList.SelectedIndex = -1;
        }
        finally
        {
            _fillingStartup = false;
        }

        bool broken = _startupError is not null;
        StartupList.IsEnabled = !broken;
        StartupEmpty.Text = _startupError ?? "no session connects at startup";
        StartupEmpty.Visibility = broken || _startupNames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StartupUpButton.IsEnabled = false;
        StartupDownButton.IsEnabled = false;
        StartupActiveButton.IsEnabled = false;
        StartupRemoveButton.IsEnabled = false;
        RefreshStartupAdd();
    }

    /// <summary>The Add row: every saved session not in the list, in the drawer's order.</summary>
    private void RefreshStartupAdd()
    {
        if (_startupError is not null)
        {
            StartupAddCombo.ItemsSource = null;
            StartupAddCombo.IsEnabled = false;
            StartupAddButton.IsEnabled = false;
            return;
        }

        string[] choices =
        [
            .. _startupSessions
                .Where(session => !_startupNames.Contains(session.Name, StringComparer.OrdinalIgnoreCase))
                .Select(DisplayOf),
        ];
        StartupAddCombo.IsEnabled = choices.Length > 0;
        StartupAddCombo.ItemsSource = choices;
        StartupAddCombo.SelectedIndex = choices.Length > 0 ? 0 : -1;
        StartupAddButton.IsEnabled = choices.Length > 0;
    }

    private void StartupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_fillingStartup)
        {
            RefreshStartupButtons();
        }
    }

    private void RefreshStartupButtons()
    {
        int index = StartupList.SelectedIndex;
        bool has = index >= 0 && _startupError is null;
        StartupUpButton.IsEnabled = has && index > 0;
        StartupDownButton.IsEnabled = has && index < _startupNames.Count - 1;
        StartupActiveButton.IsEnabled = has &&
            (_startupActive is null || !string.Equals(_startupNames[index], _startupActive, StringComparison.OrdinalIgnoreCase));
        StartupRemoveButton.IsEnabled = has;
    }

    private void StartupAddCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        StartupAddButton.IsEnabled = StartupAddCombo.SelectedItem is not null && _startupError is null;

    private void StartupUp_Click(object sender, RoutedEventArgs e) => MoveStartup(-1);

    private void StartupDown_Click(object sender, RoutedEventArgs e) => MoveStartup(1);

    private void StartupActive_Click(object sender, RoutedEventArgs e)
    {
        int index = StartupList.SelectedIndex;
        if (index < 0 || index >= _startupNames.Count)
        {
            return;
        }

        _startupActive = _startupNames[index];
        ShowStartup();
        StartupList.SelectedIndex = index;
        StartupList.ScrollIntoView(StartupList.SelectedItem);
    }

    private void MoveStartup(int step)
    {
        int index = StartupList.SelectedIndex;
        int to = index + step;
        if (index < 0 || to < 0 || to >= _startupNames.Count)
        {
            return;
        }

        (_startupNames[index], _startupNames[to]) = (_startupNames[to], _startupNames[index]);
        ShowStartup();
        StartupList.SelectedIndex = to;
        StartupList.ScrollIntoView(StartupList.SelectedItem);
    }

    private void StartupRemove_Click(object sender, RoutedEventArgs e)
    {
        int index = StartupList.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        string removed = _startupNames[index];
        if (_startupActive is not null && string.Equals(_startupActive, removed, StringComparison.OrdinalIgnoreCase))
        {
            _startupActive = null;
        }

        _startupNames.RemoveAt(index);
        ShowStartup();
        if (_startupNames.Count > 0)
        {
            StartupList.SelectedIndex = Math.Min(index, _startupNames.Count - 1);
        }
    }

    private void StartupAdd_Click(object sender, RoutedEventArgs e)
    {
        if (StartupAddCombo.SelectedItem is not string text ||
            _startupSessions.FirstOrDefault(session =>
                !_startupNames.Contains(session.Name, StringComparer.OrdinalIgnoreCase) &&
                string.Equals(DisplayOf(session), text, StringComparison.Ordinal)) is not { } session)
        {
            return;
        }

        _startupNames.Add(session.Name);
        ShowStartup();
        StartupList.SelectedIndex = _startupNames.Count - 1;
        StartupList.ScrollIntoView(StartupList.SelectedItem);
    }

    /// <summary>
    /// Writes the list on Apply/OK when it differs from what the page loaded:
    /// load again and number the named sessions in the page's order (PLAN.md 5).
    /// A file that does not load writes nothing; a failed write shows its
    /// message and selects the page.
    /// </summary>
    private bool SaveStartup()
    {
        bool sameOrder = _startupNames.SequenceEqual(_startupLoaded, StringComparer.OrdinalIgnoreCase);
        bool sameActive = string.Equals(_startupActive, _startupLoadedActive, StringComparison.OrdinalIgnoreCase);
        if (sameOrder && sameActive && _startupLoadedMarks <= 1)
        {
            return true;
        }

        var store = new SavedSessionStore();
        SavedSessionLoadResult loaded = store.Load();
        if (loaded.Error is { } readError)
        {
            ShowMessage($"sessions could not be read: {readError}", "Bad");
            SelectPage(4);
            return false;
        }

        string? active = _startupActive is not null &&
            _startupNames.Contains(_startupActive, StringComparer.OrdinalIgnoreCase)
                ? _startupActive
                : null;
        try
        {
            store.Save(SavedSessionStore.WithStartupOrder(loaded.Sessions, _startupNames, active));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowMessage($"sessions could not be saved: {ex.Message}", "Bad");
            SelectPage(4);
            return false;
        }

        _startupActive = active;
        _startupLoaded = [.. _startupNames];
        _startupLoadedActive = active;
        _startupLoadedMarks = active is null ? 0 : 1;
        return true;
    }

    /// <summary>One row of the Startup list: its name and whether it shows the active mark.</summary>
    private sealed class StartupRow(string display, bool showMark, bool chosen)
    {
        public string Display { get; } = display;

        public bool ShowMark { get; } = showMark;

        public bool Chosen { get; } = chosen;

        public override string ToString() => Display;
    }

    // ------------------------------------------------------------------ keyboard

    /// <summary>One command's row on the Keyboard page.</summary>
    private sealed class KeyRow(KeyCommandInfo info, FrameworkElement dot, TextBlock label, TextBox field, Button reset)
    {
        public KeyCommandInfo Info { get; } = info;
        public FrameworkElement Dot { get; } = dot;
        public TextBlock Label { get; } = label;
        public TextBox Field { get; } = field;
        public Button Reset { get; } = reset;
        public KeyChord Chord { get; set; } = info.Default;
    }

    /// <summary>The changed row's dot; a Border with an automation peer, so a test can see it.</summary>
    private sealed class KeyDot : Border
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    /// <summary>
    /// The form's 144 label column, split: the label, then the changed row's
    /// 6 px dot 4 px before the key box at the value edge.
    /// </summary>
    internal const double KeyLabelWidth = 130;
    internal const double KeyDotWidth = 14;

    /// <summary>
    /// Builds a row per command in its place's section card (PLAN.md 5), on
    /// the form grid: the label, the key in a box from the value edge to the
    /// value column's end, the key left in it; ↺ and the waiting hint sit
    /// inside the box at its right end.
    /// </summary>
    private void BuildKeyRows()
    {
        KeyPlace? place = null;
        StackPanel? rows = null;
        foreach (KeyCommandInfo info in KeyCommands.All)
        {
            if (info.Place != place)
            {
                place = info.Place;
                rows = new StackPanel();
                _ = KeyRows.Children.Add(new HeaderedContentControl
                {
                    Header = PlaceHeading(info.Place),
                    Content = rows,
                    Style = (Style)FindResource("SectionCard"),
                });
            }

            var label = new TextBlock
            {
                Text = info.Label,
                Style = (Style)FindResource("FieldLabel"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ProgressNotice.TipWhenCut(label);
            var dot = new KeyDot
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = (Brush)FindResource("Acc"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(KeyDotWidth - 10, 0, 0, 0),
                Visibility = Visibility.Hidden,
                ToolTip = "changed",
            };
            AutomationProperties.SetAutomationId(dot, $"KeyChanged_{info.Name}");
            AutomationProperties.SetName(dot, $"{info.Label} changed");
            var field = new TextBox
            {
                IsReadOnly = true,
                IsReadOnlyCaretVisible = false,
                IsUndoEnabled = false,
                Cursor = Cursors.Arrow,
                ToolTip = "click, then press the new key · Backspace for none",
            };
            AutomationProperties.SetAutomationId(field, $"Key_{info.Name}");
            AutomationProperties.SetName(field, $"{info.Label} key");
            var hint = new TextBlock
            {
                Text = "press the new key",
                Foreground = (Brush)FindResource("Dim"),
                FontSize = 11,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
            };
            var reset = new Button
            {
                Content = "↺",
                Style = (Style)FindResource("Button.Small"),
                MinHeight = 0,
                Height = 20,
                Padding = new Thickness(6, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                ToolTip = $"back to {Text(info.Command, info.Default)}",
            };
            AutomationProperties.SetAutomationId(reset, $"KeyReset_{info.Name}");
            AutomationProperties.SetName(reset, $"{info.Label}: back to {Text(info.Command, info.Default)}");

            var row = new KeyRow(info, dot, label, field, reset);
            field.Tag = row;
            field.GotKeyboardFocus += (_, _) => hint.Visibility = Visibility.Visible;
            field.LostKeyboardFocus += (_, _) => hint.Visibility = Visibility.Collapsed;
            reset.Click += (_, _) =>
            {
                row.Chord = info.Default;
                ShowKeys();
                field.Focus();
            };

            // Inside the box's right end: the hint, then ↺.
            var inside = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 3, 0),
            };
            inside.Children.Add(hint);
            inside.Children.Add(reset);
            var value = new Grid();
            value.Children.Add(field);
            value.Children.Add(inside);

            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(KeyLabelWidth) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(KeyDotWidth) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(dot, 1);
            Grid.SetColumn(value, 2);
            grid.Children.Add(label);
            grid.Children.Add(dot);
            grid.Children.Add(value);
            _ = rows!.Children.Add(grid);
            _keyRows.Add(row);
        }
    }

    private static string PlaceHeading(KeyPlace place) => place switch
    {
        KeyPlace.Drawer => "sessions drawer",
        KeyPlace.FileTab => "file tab",
        KeyPlace.FindBar => "find bar",
        KeyPlace.PasteBox => "paste box",
        _ => "everywhere",
    };

    /// <summary>A key as the page shows it: <c>Alt+1…9</c> for go to tab, <c>none</c> for no key.</summary>
    private static string Text(KeyCommand command, KeyChord chord) =>
        chord.IsNone ? "none"
        : command == KeyCommand.GoToTab ? $"{chord}+1…9"
        : command is KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup ? $"{chord}+arrows"
        : chord.Shown;

    private KeyRow RowOf(KeyCommand command) => _keyRows[(int)command];

    /// <summary>The rows' keys that differ from the defaults.</summary>
    private Dictionary<KeyCommand, KeyChord> ChangedKeys() =>
        _keyRows.Where(row => row.Chord != row.Info.Default).ToDictionary(row => row.Info.Command, row => row.Chord);

    /// <summary>
    /// Shows every row's key, marks the changed ones (the dot, the key in
    /// Acc, ↺) and says the first problem at once, its key in Bad; an
    /// unchanged <c>none</c> is Dim.
    /// </summary>
    private void ShowKeys()
    {
        (KeyCommand Command, string Message)? problem = KeyMap.FirstProblem(ChangedKeys());
        foreach (KeyRow row in _keyRows)
        {
            bool changed = row.Chord != row.Info.Default;
            row.Field.Text = Text(row.Info.Command, row.Chord);
            row.Dot.Visibility = changed ? Visibility.Visible : Visibility.Hidden;
            row.Reset.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
            string brush = problem?.Command == row.Info.Command ? "Bad" : changed ? "Acc" : row.Chord.IsNone ? "Dim" : "Fg";
            row.Field.Foreground = (Brush)FindResource(brush);
        }

        if (problem is { } shown)
        {
            ShowKeyProblem(shown.Message);
        }
        else if (_keyMessage)
        {
            ShowMessage(string.Empty, "Dim");
        }
    }

    private void ShowKeyProblem(string message)
    {
        ShowMessage(message, "Bad");
        _keyMessage = true;
    }

    /// <summary>
    /// A press in a key field: the field's new key. Tab, Escape and Enter alone
    /// keep their work, Backspace alone is no key (<c>none</c>) and a modifier
    /// alone waits; false lets the press go on. Go to tab takes the modifiers
    /// of a press with a digit, the two group commands those of one with an arrow.
    /// A press that types a character with AltGr is refused.
    /// </summary>
    private bool CaptureKey(KeyRow row, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys modifiers = Keyboard.Modifiers & KeyChord.Used;
        if (modifiers == ModifierKeys.None && key is Key.Tab or Key.Escape or Key.Enter)
        {
            return false;
        }

        if (modifiers == ModifierKeys.None && key == Key.Back)
        {
            row.Chord = KeyChord.None;
            ShowKeys();
            return true;
        }

        if (KeyChord.From(e) is not { } chord)
        {
            return true;
        }

        if (row.Info.Command is KeyCommand.GoToTab or KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup)
        {
            bool digit = row.Info.Command == KeyCommand.GoToTab;
            if (chord.Modifiers == ModifierKeys.None ||
                !(digit ? chord.Key is >= Key.D1 and <= Key.D9 : chord.Key is Key.Left or Key.Right or Key.Up or Key.Down))
            {
                ShowKeyProblem($"{row.Info.Label}: press its keys with {(digit ? "a digit, as Alt+5" : "an arrow, as Ctrl+Alt+Left")}");
                return true;
            }

            chord = new KeyChord(chord.Modifiers, Key.None);
        }

        // Only here, not in KeyMap's rules: a key saved before goes on working.
        IEnumerable<KeyChord> presses = row.Info.Command == KeyCommand.GoToTab
            ? Enumerable.Range(0, 9).Select(digit => new KeyChord(chord.Modifiers, Key.D1 + digit))
            : [chord];
        foreach (KeyChord press in presses)
        {
            if (press.AltGrText() is { } typed)
            {
                ShowKeyProblem($"{row.Info.Label}: {press.Shown} types {(string.IsNullOrWhiteSpace(typed) ? "a space" : typed)} on this keyboard");
                return true;
            }
        }

        row.Chord = chord;
        ShowKeys();
        return true;
    }

    /// <summary>Every key back to its default; nothing is written until Apply or OK.</summary>
    private void KeysPutBack_Click(object sender, RoutedEventArgs e)
    {
        foreach (KeyRow row in _keyRows)
        {
            row.Chord = row.Info.Default;
        }

        ShowKeys();
        ShowMessage("every key put back · Apply or OK saves them", "Dim");
    }

    private void ColorSchemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowSwatches(ColorSchemeCombo.SelectedIndex >= 0 ? (ColorScheme)ColorSchemeCombo.SelectedIndex : ColorScheme.Xterm);
        ShowHighlightPreview();
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowThemeRows();

    /// <summary>The dark shade applies to dark only (greyed, keeping its value, while the theme is light); high contrast disables both rows and shows the note.</summary>
    private void ShowThemeRows()
    {
        bool high = Palette.Current.IsHighContrast;
        ThemeNote.Visibility = high ? Visibility.Visible : Visibility.Collapsed;
        ThemeCombo.IsEnabled = !high;
        WindowColoursCombo.IsEnabled = !high && ThemeCombo.SelectedIndex != (int)AppTheme.Light;
    }

    private static readonly string[] HighlightSamples =
    [
        "13:15:54 WARN  disk /var at 91% used",
        "13:15:55 ERROR connect to db-02 failed: timeout",
        "[  OK  ] Started Daily apt download activities.",
    ];

    private void HighlightField_TextChanged(object sender, TextChangedEventArgs e) => ShowHighlightPreview();

    private void HighlightCheck_Changed(object sender, RoutedEventArgs e) => ShowHighlightPreview();

    /// <summary>Rebuilds the card's swatches and preview from the form's scheme and words, saved or not.</summary>
    private void ShowHighlightPreview()
    {
        ColorScheme scheme = ColorSchemeCombo.SelectedIndex >= 0 ? (ColorScheme)ColorSchemeCombo.SelectedIndex : ColorScheme.Xterm;
        (int background, int foreground, _, _) = ColorSchemes.Palette(scheme);
        (int red, int yellow, int green, int cyan) = KeywordHighlight.Colours(scheme);
        HighlightPreview.Background = Brush(background);
        HighlightRedSwatch.Background = Brush(red);
        HighlightYellowSwatch.Background = Brush(yellow);
        HighlightGreenSwatch.Background = Brush(green);
        HighlightCyanSwatch.Background = Brush(cyan);
        double labelOpacity = HighlightCheck.IsChecked == true ? 1 : 0.45;
        HighlightRedLabel.Opacity = labelOpacity;
        HighlightYellowLabel.Opacity = labelOpacity;
        HighlightGreenLabel.Opacity = labelOpacity;
        HighlightCyanLabel.Opacity = labelOpacity;

        AppSettings preview = AppSettings.Current with
        {
            HighlightKeywords = HighlightCheck.IsChecked == true,
            ColorScheme = scheme,
            HighlightRed = HighlightRedField.Text,
            HighlightYellow = HighlightYellowField.Text,
            HighlightGreen = HighlightGreenField.Text,
            HighlightCyan = HighlightCyanField.Text,
        };
        IReadOnlyList<(string Colour, string Pattern)> slow = KeywordHighlight.TooSlow(preview);
        // Not on the message line: that one may say why Apply refused a value.
        HighlightWarning.Text = slow.Count > 0
            ? $"highlight {slow[0].Colour}: /{slow[0].Pattern}/ is too slow and is left out"
            : string.Empty;
        HighlightWarning.Visibility = slow.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Live.Announce(HighlightWarning);

        string[] leftOut = [.. slow.Select(regex => regex.Pattern)];
        string family = TerminalFontCombo.SelectedItem as string ?? AppSettings.Current.TerminalFont;
        FontFamily font = new(string.IsNullOrWhiteSpace(family) ? AppSettings.DefaultFont : family);
        TextBlock[] lines = [HighlightLine1, HighlightLine2, HighlightLine3];
        for (int index = 0; index < lines.Length; index++)
        {
            TextBlock line = lines[index];
            line.Foreground = Brush(foreground);
            line.FontFamily = font;
            line.Inlines.Clear();
            string text = HighlightSamples[index];
            int at = 0;
            foreach ((int start, int length, int colour) in KeywordHighlight.Match(text, preview, leftOut))
            {
                if (start > at)
                {
                    line.Inlines.Add(new Run(text[at..start]));
                }

                line.Inlines.Add(new Run(text.Substring(start, length)) { Foreground = Brush(colour) });
                at = start + length;
            }

            if (at < text.Length)
            {
                line.Inlines.Add(new Run(text[at..]));
            }
        }
    }

    private static SolidColorBrush Brush(int rgb) =>
        new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    /// <summary>The chosen scheme's 16 ANSI colours as a strip under the row, before Save.</summary>
    private void ShowSwatches(ColorScheme scheme)
    {
        ColorSchemeSwatches.ItemsSource = ColorSchemes.Palette(scheme).Colors
            .Select(rgb => new Border
            {
                Width = 12,
                Height = 12,
                Margin = new Thickness(0, 0, 2, 0),
                Background = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)),
                ToolTip = $"#{rgb:X6}",
            })
            .ToArray();
    }

    private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // A key field takes the press as its key first (Ctrl+Tab included).
        if (Keyboard.FocusedElement is TextBox { Tag: KeyRow row } && CaptureKey(row, e))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
            SelectPage((_lastPage + step + _pagePanels.Length) % _pagePanels.Length);
            FirstFieldOf(_lastPage).Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseRequested?.Invoke();
        }
    }

    private void ShowMessage(string text, string brush)
    {
        _keyMessage = false;
        SettingsMessage.Text = text;
        SettingsMessage.Foreground = (System.Windows.Media.Brush)FindResource(brush);
        if (!string.Equals(brush, "Dim", StringComparison.Ordinal))
        {
            Live.Announce(SettingsMessage);
        }
    }

    /// <summary>Picks the wake program (PLAN.md 3.14); the folder of the one set, if any, comes first.</summary>
    private void BrowseWakeProgram_Click(object sender, RoutedEventArgs e)
    {
        string current = WakeProgramField.Text.Trim();
        string? folder = current.Length > 0 ? Path.GetDirectoryName(current) : null;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            RestoreDirectory = true,
            CheckFileExists = true,
            Filter = "Programs (*.exe)|*.exe|All files|*.*",
        };
        if (folder is { Length: > 0 } && Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
        }

        Window? owner = Window.GetWindow(this);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
        {
            WakeProgramField.Text = dialog.FileName;
        }
    }

    /// <summary>Picks the viewer a file opens in with F3; the editor's picker with its own field.</summary>
    private void BrowseViewer_Click(object sender, RoutedEventArgs e)
    {
        string current = ViewerField.Text.Trim();
        string? folder = current.Length > 0 ? Path.GetDirectoryName(current) : null;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            RestoreDirectory = true,
            CheckFileExists = true,
            Filter = "Programs (*.exe)|*.exe|All files|*.*",
        };
        if (folder is { Length: > 0 } && Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
        }

        Window? owner = Window.GetWindow(this);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
        {
            ViewerField.Text = dialog.FileName;
        }
    }

    /// <summary>Picks the editor a server file opens in (PLAN.md 5, 7.1); the folder of the one set, if any, comes first.</summary>
    private void BrowseEditor_Click(object sender, RoutedEventArgs e)
    {
        string current = EditorField.Text.Trim();
        string? folder = current.Length > 0 ? Path.GetDirectoryName(current) : null;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            RestoreDirectory = true,
            CheckFileExists = true,
            Filter = "Programs (*.exe)|*.exe|All files|*.*",
        };
        if (folder is { Length: > 0 } && Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
        }

        Window? owner = Window.GetWindow(this);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
        {
            EditorField.Text = dialog.FileName;
        }
    }
}
