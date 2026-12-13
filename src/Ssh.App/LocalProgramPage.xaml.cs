using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The local program's box (PLAN.md 3.15): one row, the program, and Save or
/// Cancel. Save checks it as the settings do and writes settings.json; a
/// running local tab keeps its program until it starts again.
/// </summary>
public partial class LocalProgramPage : UserControl
{
    public LocalProgramPage()
    {
        InitializeComponent();
        ProgramField.Text = AppSettings.Current.LocalProgram;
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
        if (!AppSettings.TryValidate(AppSettings.Current with { LocalProgram = program }, out string error))
        {
            ShowMessage(error, "Bad");
            ProgramField.Focus();
            return;
        }

        bool written;
        try
        {
            written = AppSettings.Update(latest => latest with { LocalProgram = program }, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
            return;
        }

        if (!written)
        {
            // As Settings says it: the program applies until the app closes (F345-1).
            ShowMessage("settings.json could not be read at start · this program lasts until the app closes", "Warn");
        }

        Saved?.Invoke(written);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();

    private void ShowMessage(string text, string brush)
    {
        ProgramMessage.Text = text;
        ProgramMessage.Foreground = (Brush)FindResource(brush);
        ProgramMessage.Visibility = Visibility.Visible;
    }
}
