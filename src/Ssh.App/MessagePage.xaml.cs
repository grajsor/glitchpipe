using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ssh.App;

public enum MessageIcon
{
    None,
    Info,
}

/// <summary>What a finished sheet says (MainWindow.FinishSheet); <c>File</c> adds Open Folder.</summary>
public sealed record SheetResult(string Title, string Heading, string Text, string? File = null);

/// <summary>A button of a <see cref="MessagePage"/>; Escape and the caption × count as the cancel one.</summary>
public sealed record MessageButton(string Label, string AutomationId, bool IsDefault = false, bool IsCancel = false);

/// <summary>
/// A page of the one modal dialog (DESIGNGUIDE.md 4, The message page): an
/// icon, a heading, text, and buttons in the order given, right-aligned. The
/// default button has the keyboard; the owner decides what a choice means and
/// closes the dialog.
/// </summary>
public partial class MessagePage : UserControl
{
    public MessagePage(string automationId, MessageIcon icon, string heading, string text, IReadOnlyList<MessageButton> buttons)
    {
        ArgumentNullException.ThrowIfNull(automationId);
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(buttons);
        InitializeComponent();
        AutomationProperties.SetAutomationId(this, automationId + "Page");
        string said = heading.Length > 0 ? heading : text.ReplaceLineEndings(" ");
        AutomationProperties.SetName(this, said.Length > 0 ? said : automationId);
        InfoIcon.Visibility = icon == MessageIcon.Info ? Visibility.Visible : Visibility.Collapsed;
        HeadingText.Text = heading;
        HeadingText.Visibility = heading.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetAutomationId(HeadingText, automationId + "Heading");
        BodyText.Text = text;
        BodyText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetAutomationId(BodyText, automationId + "Text");
        Button? first = null;
        foreach (MessageButton choice in buttons)
        {
            var button = new Button
            {
                Content = choice.Label,
                MinWidth = 96,
                IsDefault = choice.IsDefault,
                Margin = new Thickness(ButtonRow.Children.Count > 0 ? 8 : 0, 0, 0, 0),
            };
            AutomationProperties.SetAutomationId(button, choice.AutomationId);
            button.Click += (_, _) => Chosen?.Invoke(choice);
            ButtonRow.Children.Add(button);
            if (choice.IsDefault)
            {
                first ??= button;
                if (heading.Length == 0)
                {
                    // A question with nothing over it: heard with the button that has the keyboard.
                    AutomationProperties.SetHelpText(button, said);
                }
            }
        }

        Loaded += (_, _) => _ = first?.Focus();
    }

    /// <summary>A button was pressed.</summary>
    public event Action<MessageButton>? Chosen;
}
