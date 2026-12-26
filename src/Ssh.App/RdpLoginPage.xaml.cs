using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The RDP login dialog's page: the target, a pre-filled user, the password,
/// the save tick when the session can keep one (for the session's user only),
/// and Connect/Cancel. A jump host's server may ask something else instead, in
/// its own words, which stand above the box (PLAN.md 3.9).
/// The owner decides what an answer means and closes the dialog (PLAN.md 3.13).
/// </summary>
public partial class RdpLoginPage : UserControl
{
    private readonly bool _passphrase;
    private readonly bool _question;
    private readonly bool _echoed;
    private readonly string? _savedFor;
    private string _problem;

    /// <param name="savedFor">The one user whose password the session can keep; null when it can keep none.</param>
    public RdpLoginPage(
        string target,
        string user,
        string? savedFor,
        string? message,
        bool save = false,
        bool lockUser = false,
        bool passphrase = false,
        string? question = null,
        bool echoed = false,
        string instruction = "")
    {
        _passphrase = passphrase;
        _question = question is not null;
        _echoed = echoed;
        _savedFor = savedFor;
        _problem = message ?? string.Empty;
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
            AutomationProperties.SetName(PasswordField, "passphrase");
        }

        if (question is not null)
        {
            string asked = question.Trim();
            string last = asked[(asked.LastIndexOf('\n') + 1)..];
            PasswordLabel.Text = "answer";
            PasswordField.Visibility = echoed ? Visibility.Collapsed : Visibility.Visible;
            AnswerField.Visibility = echoed ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(echoed ? AnswerField : PasswordField, last.Length > 0 ? last : "answer");
        }

        QuestionLines.Text = $"{instruction}\n{question}".Trim();
        QuestionArea.Visibility = QuestionLines.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        QuestionArea.Loaded += (_, _) =>
        {
            QuestionArea.Focusable = QuestionArea.ScrollableHeight > 0;
            QuestionArea.ScrollToEnd(); // a long text ends with what is asked
        };

        // Heard with the field that has the keyboard: what the login is for, and more than one line of what is asked.
        string about = QuestionLines.Text.Contains('\n', StringComparison.Ordinal) ? $"{target}\n{QuestionLines.Text}" : target;
        foreach (Control field in new Control[] { UserField, PasswordField, AnswerField })
        {
            AutomationProperties.SetHelpText(field, about);
        }

        SaveCheck.Visibility = savedFor is null ? Visibility.Collapsed : Visibility.Visible;
        SaveCheck.IsChecked = savedFor is not null && save;
        ShowMessage();
        UserField.TextChanged += (_, _) => ShowMessage();
        Loaded += (_, _) =>
        {
            _ = (user.Length == 0 ? UserField : echoed ? AnswerField : (Control)PasswordField).Focus();
            ShowMessage();
        };
    }

    /// <summary>Connect (true) or Cancel (false) was answered.</summary>
    public event Action<bool>? Answered;

    public string User => UserField.Text.Trim();

    public string Password => _echoed ? AnswerField.Text : PasswordField.Password;

    public bool Save => !IsOther && SaveCheck.IsChecked == true;

    /// <summary>A user is typed whose password the session cannot keep. As in the names of saved passwords, case does not count.</summary>
    private bool IsOther => _savedFor is not null && User.Length > 0 && !string.Equals(User, _savedFor, StringComparison.OrdinalIgnoreCase);

    /// <summary>The password is handed over; the page keeps no copy.</summary>
    public void ClearSecret()
    {
        PasswordField.Clear();
        AnswerField.Clear();
    }

    /// <summary>The message line and the save tick, for the user typed so far (PLAN.md 3.13).</summary>
    private void ShowMessage()
    {
        string note = IsOther ? $"saved only for {_savedFor}" : string.Empty;
        SaveCheck.IsEnabled = !IsOther;
        LoginMessage.Text = _problem.Length > 0 && note.Length > 0 ? $"{_problem} · {note}" : _problem + note;
        LoginMessage.Foreground = (Brush)FindResource(_problem.Length > 0 ? "Bad" : "Dim");
        LoginMessage.Visibility = LoginMessage.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded) // nobody hears a page that is not shown yet
        {
            Live.Announce(LoginMessage);
        }
    }

    private void Refuse(string problem, Control field)
    {
        _problem = problem;
        ShowMessage();
        _ = field.Focus();
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (User.Length == 0)
        {
            Refuse("enter the user", UserField);
            return;
        }

        if (Password.Length == 0 && !_question) // Enter alone may be what the server asks for
        {
            Refuse(_passphrase ? "enter the passphrase" : "enter the password", PasswordField);
            return;
        }

        Answered?.Invoke(true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Answered?.Invoke(false);
}
