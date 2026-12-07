using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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

    public SettingsPage()
    {
        InitializeComponent();
        foreach (ColorScheme scheme in Enum.GetValues<ColorScheme>())
        {
            _ = ColorSchemeCombo.Items.Add(ColorSchemes.DisplayName(scheme));
        }

        _categoryItems = [.. SettingsCategories.Items.OfType<ListBoxItem>()];
        _pagePanels = [PageAppearance, PageTerminal, PageConnections, PageFiles];
        Loaded += (_, _) => FitForm();
        SizeChanged += (_, _) => FitForm();
    }

    /// <summary>
    /// The form scrolls when the dialog is shorter than its content, so the
    /// actions stay on screen at the minimum window; the dialog sets this page's
    /// MaxHeight to its content area's (ModalDialog.UpdateHeight).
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
            if (double.IsNaN(MaxHeight) || double.IsPositiveInfinity(MaxHeight))
            {
                FormScroll.MaxHeight = double.PositiveInfinity;
                return;
            }

            double chrome = FooterBar.ActualHeight
                + FooterBar.Margin.Top + FooterBar.Margin.Bottom;
            FormScroll.MaxHeight = Math.Max(0, MaxHeight - chrome);
        }
        finally
        {
            _fitting = false;
        }
    }

    private bool _fitting;

    /// <summary>Raised after a save, so open tabs pick up a new default terminal font.</summary>
    public event Action? Saved;

    public event Action? CloseRequested;

    /// <summary>Fills the page from the saved settings.</summary>
    public void Open()
    {
        FillForm(AppSettings.Current);
        SelectPage(_lastPage);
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
        for (int i = 0; i < _pagePanels.Length; i++)
        {
            // Hidden, not Collapsed: every page takes the tallest page's space,
            // so the dialog's height (and the category list) never moves.
            _pagePanels[i].Visibility = i == index ? Visibility.Visible : Visibility.Hidden;
        }
    }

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

    /// <summary>Fills every control from <paramref name="settings"/>, saved or not.</summary>
    private void FillForm(AppSettings settings)
    {
        Fill(InterfaceFontCombo, settings.InterfaceFont);
        Fill(TerminalFontCombo, settings.TerminalFont);
        TabTitleCombo.SelectedIndex = (int)settings.TabTitle;
        ColorSchemeCombo.SelectedIndex = (int)settings.ColorScheme;
        BellCombo.SelectedIndex = (int)settings.Bell;
        Fill(TabFontCombo, settings.TabFont, InstalledFonts.All);
        TabFontWidthCombo.SelectedIndex = (int)settings.TabFontWidth;
        CursorShapeCombo.SelectedIndex = (int)settings.CursorShape;
        CursorBlinkCheck.IsChecked = settings.CursorBlink;
        TerminalFontSizeField.Text = settings.TerminalFontSize.ToString(CultureInfo.InvariantCulture);
        KeepAliveDefaultField.Text = settings.KeepAliveSeconds.ToString(CultureInfo.InvariantCulture);
        CompressionDefaultCombo.SelectedIndex = settings.Compression ? 1 : 0;
        WakeProgramField.Text = settings.WakeProgram;
        EditorField.Text = settings.Editor;
        ScrollbackLinesField.Text = settings.ScrollbackLines.ToString(CultureInfo.InvariantCulture);
        ScrollToBottomOnInputCheck.IsChecked = settings.ScrollToBottomOnInput;
        AgentForwardingCheck.IsChecked = settings.AgentForwarding;
        WordDelimitersField.Text = settings.WordDelimiters;
        ClickDriftField.Text = settings.ClickDriftPixels.ToString(CultureInfo.InvariantCulture);
        RightClickPastesCheck.IsChecked = settings.RightClickPastes;
        EditMultiLinePasteCheck.IsChecked = settings.EditMultiLinePaste;
        ShowMessage(string.Empty, "Dim");
    }

    private static void Fill(ComboBox combo, string selected) => Fill(combo, selected, MonospaceFonts.All);

    private static void Fill(ComboBox combo, string selected, IReadOnlyList<string> families)
    {
        combo.Items.Clear();
        foreach (string family in families)
        {
            combo.Items.Add(family);
        }

        if (!combo.Items.Contains(selected))
        {
            combo.Items.Insert(0, selected); // not installed here: kept, Theme.xaml's fallbacks apply
        }

        combo.SelectedItem = selected;
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Apply();

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Apply())
        {
            CloseRequested?.Invoke();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>Fills the form with the built-in values; nothing is written until Apply or OK.</summary>
    private void Defaults_Click(object sender, RoutedEventArgs e)
    {
        FillForm(new AppSettings());
        ShowMessage("defaults filled · Apply or OK saves them", "Dim");
    }

    /// <summary>
    /// Writes and applies the form; false means a message is showing and the
    /// card must stay open (a refused value or an unreadable settings file).
    /// </summary>
    private bool Apply()
    {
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
            WakeProgram = WakeProgramField.Text.Trim(),
            Editor = EditorField.Text.Trim(),
            ScrollbackLines = int.TryParse(ScrollbackLinesField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int scrollback)
                ? scrollback
                : -1,
            WordDelimiters = WordDelimitersField.Text,
            ClickDriftPixels = int.TryParse(ClickDriftField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int drift)
                ? drift
                : -1,
            ScrollToBottomOnInput = ScrollToBottomOnInputCheck.IsChecked == true,
            AgentForwarding = AgentForwardingCheck.IsChecked == true,
            RightClickPastes = RightClickPastesCheck.IsChecked == true,
            EditMultiLinePaste = EditMultiLinePasteCheck.IsChecked == true,
            TabTitle = TabTitleCombo.SelectedIndex >= 0 ? (TabTitleMode)TabTitleCombo.SelectedIndex : TabTitleMode.Name,
            TabFont = TabFontCombo.SelectedItem as string ?? AppSettings.DefaultTabFont,
            TabFontWidth = TabFontWidthCombo.SelectedIndex >= 0 ? (TabFontWidth)TabFontWidthCombo.SelectedIndex : TabFontWidth.Condensed,
            CursorShape = CursorShapeCombo.SelectedIndex >= 0 ? (CursorShape)CursorShapeCombo.SelectedIndex : CursorShape.Block,
            ColorScheme = ColorSchemeCombo.SelectedIndex >= 0 ? (ColorScheme)ColorSchemeCombo.SelectedIndex : ColorScheme.Xterm,
            Bell = BellCombo.SelectedIndex >= 0 ? (Bell)BellCombo.SelectedIndex : Bell.Flash,
            CursorBlink = CursorBlinkCheck.IsChecked == true,
        };
        if (!AppSettings.TryValidate(settings, out string error))
        {
            ShowMessage(error, "Bad");
            Control field = error.StartsWith("keepalive", StringComparison.Ordinal) ? KeepAliveDefaultField
                : error.StartsWith("scrollback", StringComparison.Ordinal) ? ScrollbackLinesField
                : error.StartsWith("word", StringComparison.Ordinal) ? WordDelimitersField
                : error.StartsWith("click drift", StringComparison.Ordinal) ? ClickDriftField
                : TerminalFontSizeField;
            ShowPageOf(field);
            field.Focus();
            return false;
        }

        try
        {
            AppSettings.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
            return false;
        }

        settings.ApplyInterfaceFont();
        settings.ApplyTabFont();
        Saved?.Invoke();
        ShowMessage("saved", "Ok");
        return true;
    }

    private void DefaultDelimiters_Click(object sender, RoutedEventArgs e) => WordDelimitersField.Text = AppSettings.DefaultWordDelimiters;

    private void ColorSchemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowSwatches(ColorSchemeCombo.SelectedIndex >= 0 ? (ColorScheme)ColorSchemeCombo.SelectedIndex : ColorScheme.Xterm);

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

    /// <summary>Picks the editor a server file opens in (PLAN.md 5, 7.1); the folder of the one set, if any, comes first.</summary>
    private void BrowseEditor_Click(object sender, RoutedEventArgs e)
    {
        string current = EditorField.Text.Trim();
        string? folder = current.Length > 0 ? Path.GetDirectoryName(current) : null;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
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
