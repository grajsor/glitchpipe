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

        // The dialog's page is set and cleared synchronously by Cancel, Escape
        // and the close, so it says whether anyone still wants this key.
        ModalDialog? host = Window.GetWindow(this) as ModalDialog;
        string path = Path.Combine(Session.KeyDirectory, name);
        string? passphrase = PassphraseField.Password.Length > 0 ? PassphraseField.Password : null;
        _making = true;
        MakeButton.IsEnabled = false;
        bool made = false;
        try
        {
            made = await KeyMaker.WriteAsync(path, passphrase, KeyMaker.DefaultComment(), () => ReferenceEquals(host?.Page, this)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Security.Cryptography.CryptographicException or NotSupportedException)
        {
            if (ReferenceEquals(host?.Page, this))
            {
                Show(ex.Message, NameField);
            }
        }
        finally
        {
            _making = false;
            MakeButton.IsEnabled = true;
            PassphraseField.Clear();
            AgainField.Clear();
        }

        if (made)
        {
            Made?.Invoke(path);
        }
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
