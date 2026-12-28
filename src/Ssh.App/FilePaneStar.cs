using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>The star shows whether the pane's folder is a favourite (PLAN.md 7.1).</summary>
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

    /// <summary>Does nothing when the list already has the keyboard.</summary>
    internal void KeepKeyboard()
    {
        if (!List.IsKeyboardFocusWithin)
        {
            FocusRow();
            Activated?.Invoke(this);
        }
    }

    /// <summary>The key is read each time the tooltip opens.</summary>
    private void StarButton_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        string key = AppSettings.Current.KeyMap.Text(KeyCommand.FileFavourites);
        StarButton.ToolTip = key.Length > 0 ? $"favourite folders · {key}" : "favourite folders";
    }
}
