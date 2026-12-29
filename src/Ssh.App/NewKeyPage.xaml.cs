using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The new key box (PLAN.md 2.3) makes a key in <c>~/.ssh</c>; two empty passphrase boxes mean no passphrase. The key
/// is made off the UI thread, as bcrypt is slow, and never overwrites a file.
/// </summary>
public partial class NewKeyPage : UserControl
{
    // A make whose box went away before it failed (a key that could not be
    // deleted after Cancel) is said in the next new key box.
    private static string? _unseenFailure;

    private bool _making;

    public NewKeyPage()
    {
        InitializeComponent();
        NameField.Text = KeyMaker.FreeName(Session.KeyDirectory);
        Loaded += (_, _) =>
        {
            NameField.Focus();
            NameField.SelectAll();
            if (_unseenFailure is { } failure)
            {
                _unseenFailure = null;
                Show(failure, NameField);
            }
        };
    }

    /// <summary>The key was made; its full path.</summary>
    public event Action<string>? Made;

    /// <summary>Cancel was pressed; the owner goes back.</summary>
    public event Action? CancelRequested;

    private void Make_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(Make_ClickAsync(sender, e), why => Show($"the key was not made, {why}", NameField));

    private async Task Make_ClickAsync(object sender, RoutedEventArgs e)
    {
        // Every Make Key empties both boxes, whatever the result.
        string first = PassphraseField.Password;
        string again = AgainField.Password;
        PassphraseField.Clear();
        AgainField.Clear();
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

        if (!string.Equals(first, again, StringComparison.Ordinal))
        {
            Show("the passphrases differ", PassphraseField);
            return;
        }

        // Cancel, Escape and close set the dialog's page synchronously, so the page tells whether the key is still
        // wanted.
        ModalDialog? host = Window.GetWindow(this) as ModalDialog;
        string path = Path.Combine(Session.KeyDirectory, name);
        string? passphrase = first.Length > 0 ? first : null;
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
            else
            {
                _unseenFailure = ex.Message;
            }
        }
        finally
        {
            _making = false;
            MakeButton.IsEnabled = true;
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
