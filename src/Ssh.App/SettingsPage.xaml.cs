using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>The settings page (PLAN.md 13.1): fonts, and the defaults sessions use.</summary>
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
        TerminalFontSizeField.Text = AppSettings.Current.TerminalFontSize.ToString(CultureInfo.InvariantCulture);
        KeepAliveDefaultField.Text = AppSettings.Current.KeepAliveSeconds.ToString(CultureInfo.InvariantCulture);
        CompressionDefaultCombo.SelectedIndex = AppSettings.Current.Compression ? 1 : 0;
        ShowMessage(string.Empty, "Dim");
        InterfaceFontCombo.Focus();
    }

    private static void Fill(ComboBox combo, string selected)
    {
        combo.Items.Clear();
        foreach (string family in MonospaceFonts.All)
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
        };
        if (!AppSettings.TryValidate(settings, out string error))
        {
            ShowMessage(error, "Bad");
            (error.StartsWith("keepalive", StringComparison.Ordinal) ? KeepAliveDefaultField : TerminalFontSizeField).Focus();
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
        Saved?.Invoke();
        ShowMessage("saved", "Ok");
    }

    private void Revert_Click(object sender, RoutedEventArgs e) => Open();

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
