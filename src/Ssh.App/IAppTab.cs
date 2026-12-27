using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>What the window needs from any tab (PLAN.md 7.1): a terminal or a file tab.</summary>
public interface IAppTab : INotifyPropertyChanged
{
    UIElement Element { get; }

    string TabTitle { get; }

    /// <summary>What the pill shows: <see cref="TabTitle"/>, and after it the shell's title where Settings ask for it. Questions and status lines never use it: a server wrote part of it.</summary>
    string PillTitle { get; }

    /// <summary>The pill's tooltip, while it shows a shell's title: the name, the address and the whole title; else null.</summary>
    string? PillTip { get; }

    string TabAutomationName { get; }

    /// <summary>Has the keyboard: the keyboard group's front tab (PLAN.md 7, tab groups).</summary>
    bool IsActive { get; set; }

    /// <summary>
    /// Its group's front tab, so it is on screen (PLAN.md 7). Shown is not the
    /// same as having the keyboard: a shown tab takes no new-output mark.
    /// </summary>
    bool IsShown { get; set; }

    /// <summary>The pill's look: "on" with the keyboard, "shown" without it, else "off".</summary>
    string PillLook { get; }

    string PillStatus { get; }


    string PillQuestion { get; set; }

    bool ShowsQuestionMark { get; }

    /// <summary>The tab asks (a question waits for it): the pill shows a Warn "!" instead of a badge (PLAN.md 7).</summary>
    bool ShowsAsksMark { get; }

    /// <summary>An edit's save failed and waits for the user: a Bad "!" in the same place (PLAN.md 7.1).</summary>
    bool ShowsFailedMark { get; }

    /// <summary>
    /// The status marks the pill binds. Each tab must expose them publicly:
    /// WPF shows a mark whose property the tab lacks.
    /// </summary>
    bool ShowsBellMark { get; }

    bool ShowsActivityMarkNow { get; }

    bool ShowsInputToggle { get; }

    bool ReceivesInput { get; }

    bool ShowsLeftOutMark { get; }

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

    /// <summary>The tab moved to another window (PLAN.md 7.2): re-point what it cached about its window.</summary>
    void MovedTo(Window window);

    /// <summary>Settings were saved: <paramref name="before"/> is what was in force, <paramref name="after"/> what is now.</summary>
    void SettingsChanged(AppSettings before, AppSettings after);

    void DisposeSession();
}
