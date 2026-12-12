namespace Ssh.App;

/// <summary>What a tab pill says (PLAN.md 5, the <c>tabTitle</c> setting).</summary>
public enum TabTitleMode
{
    /// <summary><c>user@host</c>, as the app did before the setting.</summary>
    UserAtHost,

    /// <summary><c>user@name</c>, the saved session's name.</summary>
    UserAtName,

    /// <summary>The saved session's name alone, as SecureCRT (the default).</summary>
    Name,

    /// <summary>The host alone.</summary>
    Host,
}

/// <summary>The width of the tab font (PLAN.md 5, <c>tabFontWidth</c>), where the family has it.</summary>
public enum TabFontWidth
{
    Normal,
    SemiCondensed,
    Condensed,
}

public static class TabTitles
{
    /// <summary>
    /// A tab's title in <paramref name="mode"/>. A tab with no saved session
    /// (<paramref name="name"/> empty: a target typed into the form) has no
    /// name to show, so the name modes fall back to the host.
    /// </summary>
    public static string For(TabTitleMode mode, string user, string host, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 && mode is TabTitleMode.UserAtName or TabTitleMode.Name)
        {
            mode = TabTitleMode.Host;
        }

        return mode switch
        {
            TabTitleMode.UserAtName => $"{user}@{name}",
            TabTitleMode.Name => name,
            TabTitleMode.Host => host,
            _ => $"{user}@{host}",
        };
    }

    /// <summary>
    /// A local tab's title (PLAN.md 3.15): the saved name where a name is shown,
    /// else the program's name.
    /// </summary>
    public static string ForLocal(TabTitleMode mode, string program, string name)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(name);
        return name.Length > 0 && mode is TabTitleMode.Name or TabTitleMode.UserAtName ? name : program;
    }
}
