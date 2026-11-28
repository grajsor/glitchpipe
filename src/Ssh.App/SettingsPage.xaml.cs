using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>The settings card (PLAN.md 5): fonts, the defaults sessions use, copy and paste.</summary>
public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    /// <summary>Raised after a save, so open tabs pick up a new default terminal font.</summary>
    public event Action? Saved;

    public event Action? CloseRequested;

    /// <summary>Fills the page from the saved settings.</summary>
    public void Open()
    {
        Fill(InterfaceFontCombo, AppSettings.Current.InterfaceFont);
        Fill(TerminalFontCombo, AppSettings.Current.TerminalFont);
        TabTitleCombo.SelectedIndex = (int)AppSettings.Current.TabTitle;
        Fill(TabFontCombo, AppSettings.Current.TabFont, InstalledFonts.All);
        TabFontWidthCombo.SelectedIndex = (int)AppSettings.Current.TabFontWidth;
        TerminalFontSizeField.Text = AppSettings.Current.TerminalFontSize.ToString(CultureInfo.InvariantCulture);
        KeepAliveDefaultField.Text = AppSettings.Current.KeepAliveSeconds.ToString(CultureInfo.InvariantCulture);
        CompressionDefaultCombo.SelectedIndex = AppSettings.Current.Compression ? 1 : 0;
        ScrollbackLinesField.Text = AppSettings.Current.ScrollbackLines.ToString(CultureInfo.InvariantCulture);
        ScrollToBottomOnInputCheck.IsChecked = AppSettings.Current.ScrollToBottomOnInput;
        AgentForwardingCheck.IsChecked = AppSettings.Current.AgentForwarding;
        WordDelimitersField.Text = AppSettings.Current.WordDelimiters;
        ClickDriftField.Text = AppSettings.Current.ClickDriftPixels.ToString(CultureInfo.InvariantCulture);
        RightClickPastesCheck.IsChecked = AppSettings.Current.RightClickPastes;
        EditMultiLinePasteCheck.IsChecked = AppSettings.Current.EditMultiLinePaste;
        ShowMessage(string.Empty, "Dim");
        // Deferred: the card's popup is not laid out yet when it opens.
        _ = Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input,
            () => InterfaceFontCombo.Focus());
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

    private void Save_Click(object sender, RoutedEventArgs e)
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
        };
        if (!AppSettings.TryValidate(settings, out string error))
        {
            ShowMessage(error, "Bad");
            (error.StartsWith("keepalive", StringComparison.Ordinal) ? KeepAliveDefaultField
                : error.StartsWith("scrollback", StringComparison.Ordinal) ? ScrollbackLinesField
                : error.StartsWith("word", StringComparison.Ordinal) ? WordDelimitersField
                : error.StartsWith("click drift", StringComparison.Ordinal) ? ClickDriftField
                : TerminalFontSizeField).Focus();
            return;
        }

        try
        {
            AppSettings.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
            return;
        }

        settings.ApplyInterfaceFont();
        settings.ApplyTabFont();
        Saved?.Invoke();
        ShowMessage("saved", "Ok");
    }

    private void Revert_Click(object sender, RoutedEventArgs e) => Open();

    private void DefaultDelimiters_Click(object sender, RoutedEventArgs e) => WordDelimitersField.Text = AppSettings.DefaultWordDelimiters;

    private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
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
    }
}
