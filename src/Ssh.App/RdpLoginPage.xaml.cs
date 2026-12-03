using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The RDP login dialog's page: the target, a pre-filled user, the password,
/// the save tick when the session can keep one, and Connect/Cancel. The owner
/// decides what an answer means and closes the dialog (PLAN.md 3.13).
/// </summary>
public partial class RdpLoginPage : UserControl
{
    private readonly bool _passphrase;

    public RdpLoginPage(string target, string user, bool canSave, string? message, bool save = false, bool lockUser = false, bool passphrase = false)
    {
        _passphrase = passphrase;
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(user);
        InitializeComponent();
        LoginTarget.Text = target;
        UserField.Text = user;
        UserField.IsReadOnly = lockUser;
        if (lockUser)
        {
            UserField.ToolTip = "the jump host's saved user";
        }

        if (passphrase)
        {
            PasswordLabel.Text = "passphrase";
            System.Windows.Automation.AutomationProperties.SetName(PasswordField, "passphrase");
        }

        SaveCheck.Visibility = canSave ? Visibility.Visible : Visibility.Collapsed;
        SaveCheck.IsChecked = canSave && save;
        if (message is { Length: > 0 })
        {
            LoginMessage.Text = message;
            LoginMessage.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) => (user.Length == 0 ? (Control)UserField : PasswordField).Focus();
    }

    /// <summary>Connect (true) or Cancel (false) was answered.</summary>
    public event Action<bool>? Answered;

    public string User => UserField.Text.Trim();

    public string Password => PasswordField.Password;

    public bool Save => SaveCheck.IsChecked == true;

    /// <summary>The password is handed over; the page keeps no copy.</summary>
    public void ClearSecret() => PasswordField.Clear();

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (User.Length == 0)
        {
            LoginMessage.Text = "enter the user";
            LoginMessage.Visibility = Visibility.Visible;
            _ = UserField.Focus();
            return;
        }

        if (Password.Length == 0)
        {
            LoginMessage.Text = _passphrase ? "enter the passphrase" : "enter the password";
            LoginMessage.Visibility = Visibility.Visible;
            _ = PasswordField.Focus();
            return;
        }

        Answered?.Invoke(true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Answered?.Invoke(false);
}
