using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>The star beside the pane's drop-down: whether its folder is a favourite (PLAN.md 7.1).</summary>
public partial class FilePane
{
    internal void ShowStar(bool favourite)
    {
        StarButton.Content = favourite ? "★" : "☆";
        AutomationProperties.SetName(StarButton, favourite ? "favourite folders, this folder is one" : "favourite folders");
        if (favourite)
        {
            StarButton.SetResourceReference(ForegroundProperty, "Warn");
        }
        else
        {
            StarButton.ClearValue(ForegroundProperty);
        }
    }

    /// <summary>The keyboard on this pane's row, which keeps it when it has it.</summary>
    internal void KeepKeyboard()
    {
        if (!List.IsKeyboardFocusWithin)
        {
            FocusRow();
            Activated?.Invoke(this);
        }
    }

    /// <summary>The tooltip names the key as the Keyboard page has it when it opens.</summary>
    private void StarButton_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        string key = AppSettings.Current.KeyMap.Text(KeyCommand.FileFavourites);
        StarButton.ToolTip = key.Length > 0 ? $"favourite folders · {key}" : "favourite folders";
    }
}
