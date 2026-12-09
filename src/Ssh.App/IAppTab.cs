using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>What the window needs from any tab (PLAN.md 7.1): a terminal or a file tab.</summary>
public interface IAppTab : INotifyPropertyChanged
{
    UIElement Element { get; }

    string TabTitle { get; }

    string TabAutomationName { get; }

    bool IsActive { get; set; }

    string PillStatus { get; }

    string PillQuestion { get; set; }

    bool ShowsQuestionMark { get; }

    bool ShowsActivityMark { get; }

    bool HasBadge { get; }

    /// <summary>One of red, amber, green, blue, violet; empty is none (PLAN.md 4.1).</summary>
    string ColourName { get; }

    System.Windows.Media.Brush? ColourBrush { get; }

    bool HasColour { get; }

    string BadgeText { get; }

    Brush BadgeBrush { get; }

    /// <summary>The question to ask before closing; null closes without asking.</summary>
    string? CloseQuestion { get; }

    void RefreshFocus();

    void SettingsChanged();

    void DisposeSession();
}
