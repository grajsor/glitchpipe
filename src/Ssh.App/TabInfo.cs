namespace Ssh.App;

/// <summary>
/// Header pill data. The tab strip cannot bind the <see cref="SessionView"/>
/// objects directly: an ItemsControl treats a UIElement item as its own
/// container and ignores the item template.
/// </summary>
public sealed class TabInfo(SessionView view)
{
    public SessionView View { get; } = view;
}
