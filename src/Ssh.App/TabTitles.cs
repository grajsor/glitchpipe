using System.Globalization;
using System.Net;
using System.Text;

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

    /// <summary>The name, and after it the title the shell sets (<see cref="TabTitles.WithShellTitle"/>).</summary>
    NameShellTitle,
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
        if (name.Length == 0 && mode is TabTitleMode.UserAtName or TabTitleMode.Name or TabTitleMode.NameShellTitle)
        {
            mode = TabTitleMode.Host;
        }

        return mode switch
        {
            TabTitleMode.UserAtName => $"{user}@{name}",
            TabTitleMode.Name or TabTitleMode.NameShellTitle => name,
            TabTitleMode.Host => host,
            _ => $"{user}@{host}",
        };
    }

    /// <summary>
    /// The tab's own name, then the shell's cleaned title:
    /// <c>web-01 · ~/app</c>. A title that begins with this session's own
    /// <c>user@host</c> (the server by the tab's name, its address or that
    /// address's first label) goes without it, as the name stands for it; every
    /// other one is shown whole, <c>root@web-01: /etc</c> after a sudo too.
    /// </summary>
    public static string WithShellTitle(string name, string user, string host, string title)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(title);
        string label = IPAddress.TryParse(host, out _) ? host : host.Split('.')[0];
        foreach (string server in new[] { name, host, label })
        {
            string own = $"{user}@{server}";
            if (user.Length > 0 && title.StartsWith(own, StringComparison.OrdinalIgnoreCase) &&
                (title.Length == own.Length || title[own.Length] is ':' or ' '))
            {
                title = title[own.Length..];
                title = (title.StartsWith(':') ? title[1..] : title).Trim();
                break;
            }
        }

        return title.Length == 0 ? name : $"{name} · {title}";
    }

    /// <summary>
    /// A server's title made safe to show in one line: control, direction-changing
    /// and invisible characters go, every run of blanks is one space, and at most
    /// two accents stand on a letter, so that none can be drawn over the line above.
    /// </summary>
    public static string Clean(string sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        var text = new StringBuilder(sent.Length);
        int accents = 0;
        foreach (Rune rune in sent.EnumerateRunes())
        {
            UnicodeCategory kind = Rune.GetUnicodeCategory(rune);
            if (kind is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                if (text.Length > 0 && text[^1] != ' ')
                {
                    text.Append(' ');
                }

                accents = 0;
                continue;
            }

            // Format is the direction marks, the zero-width characters and the tags.
            if (kind is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned ||
                rune == Rune.ReplacementChar || DrawsNothing(rune.Value))
            {
                continue;
            }

            accents = kind is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ? accents + 1 : 0;
            if (accents <= 2)
            {
                text.Append(rune);
            }
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>Letters, marks and a symbol by their category, which are drawn as nothing: fillers, joiners, variation selectors and the empty Braille cell.</summary>
    private static bool DrawsNothing(int rune) => rune is
        0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or 0x2800 or 0x3164 or
        (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0100 and <= 0xE01EF);
}
