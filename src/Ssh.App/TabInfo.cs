namespace Ssh.App;

/// <summary>
/// Data for a header pill. The strip cannot bind the tabs themselves: an ItemsControl makes a UIElement item its own
/// container and ignores the item template.
/// </summary>
public sealed class TabInfo(IAppTab view)
{
    public IAppTab View { get; } = view;
}
