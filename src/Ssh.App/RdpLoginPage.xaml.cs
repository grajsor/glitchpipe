using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The RDP login dialog's page: the target, a pre-filled user, the password,
/// the save tick when the session can keep one, and Connect/Cancel. A jump
/// host's server may ask something else instead, in its own words (PLAN.md 3.9).
/// The owner decides what an answer means and closes the dialog (PLAN.md 3.13).
/// </summary>
public partial class RdpLoginPage : UserControl
{
    private readonly bool _passphrase;
    private readonly bool _question;
    private readonly bool _echoed;

    public RdpLoginPage(
        string target,
        string user,
        bool canSave,
        string? message,
        bool save = false,
        bool lockUser = false,
        bool passphrase = false,
        string? question = null,
        bool echoed = false)
    {
        _passphrase = passphrase;
        _question = question is not null;
        _echoed = echoed;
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

        if (question is not null)
        {
            string[] lines = question.TrimEnd().Split('\n');
            string label = lines[^1].Trim() is { Length: > 0 } words ? words : "answer";
            PasswordLabel.Text = label;
            QuestionLines.Text = string.Join('\n', lines[..^1]).Trim();
            QuestionLines.Visibility = QuestionLines.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PasswordField.Visibility = echoed ? Visibility.Collapsed : Visibility.Visible;
            AnswerField.Visibility = echoed ? Visibility.Visible : Visibility.Collapsed;
            System.Windows.Automation.AutomationProperties.SetName(echoed ? AnswerField : PasswordField, label);
        }

        SaveCheck.Visibility = canSave ? Visibility.Visible : Visibility.Collapsed;
        SaveCheck.IsChecked = canSave && save;
        if (message is { Length: > 0 })
        {
            LoginMessage.Text = message;
            LoginMessage.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) => (user.Length == 0 ? UserField : echoed ? AnswerField : (Control)PasswordField).Focus();
    }

    /// <summary>Connect (true) or Cancel (false) was answered.</summary>
    public event Action<bool>? Answered;

    public string User => UserField.Text.Trim();

    public string Password => _echoed ? AnswerField.Text : PasswordField.Password;

    public bool Save => SaveCheck.IsChecked == true;

    /// <summary>The password is handed over; the page keeps no copy.</summary>
    public void ClearSecret()
    {
        PasswordField.Clear();
        AnswerField.Clear();
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (User.Length == 0)
        {
            LoginMessage.Text = "enter the user";
            LoginMessage.Visibility = Visibility.Visible;
            _ = UserField.Focus();
            return;
        }

        if (Password.Length == 0 && !_question) // Enter alone may be what the server asks for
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
