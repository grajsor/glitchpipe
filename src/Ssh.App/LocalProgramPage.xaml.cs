using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The local program's box (PLAN.md 3.15): its program and font, and Save or
/// Cancel. Save checks it as the settings do and writes settings.json; a
/// running local tab keeps its program until it starts again.
/// </summary>
public partial class LocalProgramPage : UserControl
{
    private const string DefaultFontItem = "default";

    public LocalProgramPage()
    {
        InitializeComponent();
        ProgramField.Text = AppSettings.Current.LocalProgram;

        AppSettings current = AppSettings.Current;
        FontCombo.Items.Add(DefaultFontItem);
        if (current.LocalFont.Length > 0)
        {
            FontCombo.Items.Add(current.LocalFont); // kept even if not installed here: the terminal falls back
        }

        FontCombo.SelectedItem = current.LocalFont.Length > 0 ? current.LocalFont : DefaultFontItem;
        FontSizeField.Text = current.LocalFontSize > 0 ? current.LocalFontSize.ToString(CultureInfo.InvariantCulture) : string.Empty;

        // The full monospace list is filled on first use, as the connection form does.
        FontCombo.DropDownOpened += (_, _) =>
        {
            object? selected = FontCombo.SelectedItem;
            foreach (string family in MonospaceFonts.All)
            {
                if (!FontCombo.Items.Contains(family))
                {
                    FontCombo.Items.Add(family);
                }
            }

            FontCombo.SelectedItem = selected;
        };

        Loaded += (_, _) =>
        {
            ProgramField.Focus();
            ProgramField.SelectAll();
        };
    }

    /// <summary>The program was saved; true when the box may close (false: settings.json was not written).</summary>
    public event Action<bool>? Saved;

    /// <summary>Cancel was pressed; the owner closes the box.</summary>
    public event Action? CancelRequested;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string program = ProgramField.Text.Trim();
        string font = FontCombo.SelectedItem is string family && family != DefaultFontItem ? family : string.Empty;

        // Empty is 0 (the default size); anything not a number is -1, which validation refuses.
        int size = FontSizeField.Text.Trim() is not { Length: > 0 } text ? 0 :
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : -1;
        if (!AppSettings.TryValidate(AppSettings.Current with { LocalProgram = program, LocalFont = font, LocalFontSize = size }, out string error))
        {
            ShowMessage(error, "Bad");
            Control field = error.StartsWith("font size", StringComparison.Ordinal) ? FontSizeField
                : error.StartsWith("font", StringComparison.Ordinal) ? FontCombo
                : ProgramField;
            field.Focus();
            return;
        }

        bool written;
        try
        {
            written = AppSettings.Update(latest => latest with { LocalProgram = program, LocalFont = font, LocalFontSize = size }, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
            return;
        }

        if (!written)
        {
            // As Settings says it: the program applies until the app closes (F345-1).
            ShowMessage("settings.json is not overwritten this run · this program lasts until the app closes", "Warn");
        }

        Saved?.Invoke(written);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();

    private void ShowMessage(string text, string brush)
    {
        ProgramMessage.Text = text;
        ProgramMessage.Foreground = (Brush)FindResource(brush);
        ProgramMessage.Visibility = Visibility.Visible;
        Live.Announce(ProgramMessage);
    }
}
