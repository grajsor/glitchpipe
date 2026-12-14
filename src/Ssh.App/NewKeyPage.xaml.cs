using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The new key box (PLAN.md 2.3): a name in <c>~/.ssh</c>, a passphrase twice
/// (both empty: none), Make key or Cancel. The key is made off the UI thread
/// (bcrypt's rounds take a moment) and never written over a file.
/// </summary>
public partial class NewKeyPage : UserControl
{
    private bool _making;

    public NewKeyPage()
    {
        InitializeComponent();
        NameField.Text = KeyMaker.FreeName(Session.KeyDirectory);
        Loaded += (_, _) =>
        {
            NameField.Focus();
            NameField.SelectAll();
        };
    }

    /// <summary>The key was made; its full path.</summary>
    public event Action<string>? Made;

    /// <summary>Cancel was pressed; the owner goes back.</summary>
    public event Action? CancelRequested;

    private async void Make_Click(object sender, RoutedEventArgs e)
    {
        if (_making)
        {
            return;
        }

        string name = NameField.Text.Trim();
        if (KeyMaker.Refusal(name) is { } refusal)
        {
            Show(refusal, NameField);
            return;
        }

        if (!string.Equals(PassphraseField.Password, AgainField.Password, StringComparison.Ordinal))
        {
            Show("the passphrases differ", AgainField);
            return;
        }

        string folder = Session.KeyDirectory;
        string path = Path.Combine(folder, name);
        string? passphrase = PassphraseField.Password.Length > 0 ? PassphraseField.Password : null;
        _making = true;
        MakeButton.IsEnabled = false;
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(folder);
                KeyMaker.Write(path, passphrase, KeyMaker.DefaultComment());
            }).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(ex.Message, NameField);
            return;
        }
        finally
        {
            _making = false;
            MakeButton.IsEnabled = true;
        }

        PassphraseField.Clear();
        AgainField.Clear();
        Made?.Invoke(path);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();

    private void Show(string message, Control focus)
    {
        KeyMessage.Text = message;
        KeyMessage.Visibility = Visibility.Visible;
        Live.Announce(KeyMessage);
        focus.Focus();
    }
}
