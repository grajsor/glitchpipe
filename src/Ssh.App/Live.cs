using System.Runtime.CompilerServices;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>Polite live-region announcements for the app's message lines.</summary>
public static class Live
{
    /// <summary>Test seam that sees each raise, whether or not a UI Automation client is listening.</summary>
    internal static Action<TextBlock>? Raised { get; set; }

    private static readonly ConditionalWeakTable<TextBlock, string> Last = new();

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
