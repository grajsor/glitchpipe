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

/// <summary>A <see cref="MessagePage"/> button; Escape and the caption × count as cancel.</summary>
public sealed record MessageButton(string Label, string AutomationId, bool IsDefault = false, bool IsCancel = false);

/// <summary>
/// The modal dialog's message page (DESIGNGUIDE.md 4). Buttons are right-aligned in the order given; the default has
/// the keyboard. The owner acts on the choice and closes.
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
                    // With no heading, the question is heard with the button that has the keyboard.
                    AutomationProperties.SetHelpText(button, said);
                }
            }
        }

        Loaded += (_, _) => _ = first?.Focus();
    }

    public event Action<MessageButton>? Chosen;
}
