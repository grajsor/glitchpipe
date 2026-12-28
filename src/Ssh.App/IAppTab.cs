using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>What the window needs from any tab (PLAN.md 7.1): a terminal or a file tab.</summary>
public interface IAppTab : INotifyPropertyChanged
{
    UIElement Element { get; }

    string TabTitle { get; }

    /// <summary>
    /// What the pill shows: <see cref="TabTitle"/>, plus the shell's title if Settings ask for it. Never use it in
    /// questions or status lines: a server wrote part of it.
    /// </summary>
    string PillTitle { get; }

    /// <summary>The pill's tooltip while it shows a shell's title: name, address and whole title. Else null.</summary>
    string? PillTip { get; }

    string TabAutomationName { get; }

    /// <summary>Where it is connected, <c>user@host</c>, for Go to Tab…; empty before the first connect.</summary>
    string TabAddress { get; }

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

    /// <summary>A question waits for this tab: the pill shows a Warn "!" instead of a badge (PLAN.md 7).</summary>
    bool ShowsAsksMark { get; }

    /// <summary>An edit's save failed and waits for the user: a Bad "!" in the same place (PLAN.md 7.1).</summary>
    bool ShowsFailedMark { get; }

    /// <summary>The pill binds these marks. Every tab must have them all, public: WPF shows a mark whose property is missing.</summary>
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

    /// <summary>Settings were saved: <paramref name="before"/> holds the old ones, <paramref name="after"/> the new ones.</summary>
    void SettingsChanged(AppSettings before, AppSettings after);

    void DisposeSession();
}
