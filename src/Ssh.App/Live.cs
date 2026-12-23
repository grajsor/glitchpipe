using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>Polite live-region announcements for the app's message lines.</summary>
public static class Live
{
    /// <summary>Test seam that sees each raise, whether or not a UI Automation client is listening.</summary>
    internal static Action<TextBlock>? Raised { get; set; }

    private static readonly ConditionalWeakTable<TextBlock, string> Last = new();

    /// <summary>
    /// Keeps a control that starts collapsed readable. WPF makes its content only
    /// when it is first shown; asked for its children before that, its automation
    /// peer remembers that it has none, and a screen reader then finds an empty
    /// control for good. So the peer looks again each time the control is shown.
    /// </summary>
    public static void ReadWhenShown(UIElement control)
    {
        ArgumentNullException.ThrowIfNull(control);
        control.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                _ = control.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    control.UpdateLayout(); // makes the content, when a busy screen has put that off
                    UIElementAutomationPeer.FromElement(control)?.ResetChildrenCache();
                });
            }
        };
    }

    /// <summary>Raises LiveRegionChanged once per changed, non-empty text on this line.</summary>
    public static void Announce(TextBlock line) => Announce(line, routine: false);

    /// <summary>A routine message forgets the line's last announced text and raises nothing, so the same message can be announced again later.</summary>
    public static void Announce(TextBlock line, bool routine)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (routine)
        {
            _ = Last.Remove(line);
            return;
        }

        string text = line.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            _ = Last.Remove(line);
            return;
        }

        if (Last.TryGetValue(line, out string? previous) && previous == text)
        {
            return;
        }

        Last.AddOrUpdate(line, text);
        AutomationPeer? peer = UIElementAutomationPeer.FromElement(line) ?? UIElementAutomationPeer.CreatePeerForElement(line);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        Raised?.Invoke(line);
    }
}
