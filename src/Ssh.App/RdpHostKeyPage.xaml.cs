using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The RDP dialog's page for an unknown jump host key: the same words as the
/// SSH tab's terminal question (stage 2), with Accept and save and Cancel.
/// Cancel is the default, as the native box's No was; the owner decides what
/// an answer means and closes the dialog (PLAN.md 3.13).
/// </summary>
public partial class RdpHostKeyPage : UserControl
{
    public RdpHostKeyPage(HostKeyQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        InitializeComponent();
        string display = Session.DisplayHost(question.Host, question.Port);
        QuestionText.Text = question.OtherKnownTypes.Count == 0
            ? $"The authenticity of host '{display}' can't be established.\r\n" +
              $"{question.KeyType} key fingerprint is {question.Fingerprint}."
            : $"known_hosts has {string.Join(", ", question.OtherKnownTypes)} for {display}, " +
              $"but the server sent a new {question.KeyType} key {question.Fingerprint}.\r\n" +
              "This is expected only if the server's keys were changed on purpose.";
        Loaded += (_, _) => _ = CancelButton.Focus();
    }

    /// <summary>Accept (true) or Cancel (false) was answered.</summary>
    public event Action<bool>? Answered;

    private void Accept_Click(object sender, RoutedEventArgs e) => Answered?.Invoke(true);

    private void Cancel_Click(object sender, RoutedEventArgs e) => Answered?.Invoke(false);
}
