namespace Ssh.App;

/// <summary>What a dragged session is over when it is let go.</summary>
public enum DropArea
{
    /// <summary>Outside the drawer's tree: the footer, the terminal, another window.</summary>
    Outside,

    /// <summary>The tree: a row, or the empty space below the rows.</summary>
    Tree,

    /// <summary>The "no folder" bar shown during a drag.</summary>
    NoFolderBar,
}

public enum SessionTreeRowKind
{
    Folder,
    Session,
}

/// <summary>
/// One row of the drawer's tree. A folder row carries its name, the sessions
/// shown under it and whether they show; a session row its session and folder
/// (<c>""</c> for no folder).
/// </summary>
public sealed record SessionTreeRow(
    SessionTreeRowKind Kind,
    string Folder,
    SavedSession? Session,
    int Count,
    bool Expanded,
    string Colour = "",
    string FolderColour = "",
    bool CardFirst = false,
    bool CardLast = false)
{
    /// <summary>What typing in the tree looks for: the session's or folder's name.</summary>
    public string RowName => Session?.Name ?? Folder;

    /// <summary>
    /// The row's tooltip: its whole name, which may be cut on the row, and under a session's its target, without
    /// a user where one is asked for.
    /// </summary>
    public string Tip
    {
        get
        {
            if (Session is null)
            {
                return Folder;
            }

            string target = Session.Target;
            bool asks = Session.User.Length == 0 && (Session.AskUser || Session.Protocol == SessionProtocol.Rdp);
            return $"{Session.Name}\n{(asks ? target[(target.LastIndexOf('@') + 1)..] : target)}";
        }
    }

    /// <summary>What a screen reader says after the name: <c>folder, 5 sessions, closed</c> or <c>in work, favourite, connects at startup</c>.</summary>
    public string Help => Session is null
        ? $"folder, {(Count == 1 ? "1 session" : $"{Count} sessions")}, {(Expanded ? "open" : "closed")}"
        : string.Join(", ", new[]
        {
            Folder.Length > 0 ? $"in {Folder}" : string.Empty,
            Session.Favorite ? "favourite" : string.Empty,
            Session.Startup ? "connects at startup" : string.Empty,
        }.Where(part => part.Length > 0));

    public bool HasColour => Colour.Length > 0;

    public bool HasFolderColour => FolderColour.Length > 0;
}

/// <summary>What a drop in the drawer does.</summary>
public enum DropKind
{
    None,
    Into,
    Between,
}

/// <summary>
/// Where a dragged row goes. <c>Into</c>: the bottom of <c>Folder</c> ("" = no
/// folder); <c>Index</c> and <c>Line</c> are -1. <c>Between</c>: <c>Index</c>
/// is the place without the moving row (what MoveTo and MoveFolder take);
/// <c>Line</c> is the row the line is drawn above, <c>rows.Count</c> = below
/// the last row. <c>None</c>: nothing.
/// </summary>
public readonly record struct DropSpot(DropKind Kind, string Folder, int Index, int Line)
{
    public static DropSpot None => new(DropKind.None, string.Empty, -1, -1);
}

/// <summary>
/// The drawer's rows from the saved sessions, the folders, the filter and the
/// collapsed folders. Sessions without a folder come first, then folders by
/// name; a filter shows only matching sessions, and the one whose whole address
/// it is, under always-open folders and hides empty ones.
/// </summary>
public static class SessionTree
{
    public static IReadOnlyList<SessionTreeRow> Build(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<string> folders,
        string filter,
        IReadOnlySet<string> collapsed,
        SavedSession? addressed = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(collapsed);

        string? wanted = filter.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        var collapsedNames = new HashSet<string>(collapsed, StringComparer.OrdinalIgnoreCase);
        var rows = new List<SessionTreeRow>(sessions.Count + folders.Count);

        IEnumerable<SavedSession> topLevel = sessions
            .Where(session => session.Folder.Length == 0 && (Matches(session, wanted) || ReferenceEquals(session, addressed)));
        foreach (SavedSession session in topLevel)
        {
            rows.Add(new SessionTreeRow(SessionTreeRowKind.Session, string.Empty, session, 0, false));
        }

        foreach (string folder in KnownFolders(sessions, folders))
        {
            List<SavedSession> matches = sessions
                .Where(session => string.Equals(session.Folder, folder, StringComparison.OrdinalIgnoreCase) &&
                    (Matches(session, wanted) || ReferenceEquals(session, addressed)))
                .ToList();
            if (wanted is not null && matches.Count == 0)
            {
                continue;
            }

            bool expanded = wanted is not null || !collapsedNames.Contains(folder);
            rows.Add(new SessionTreeRow(SessionTreeRowKind.Folder, folder, null, matches.Count, expanded));
            if (expanded)
            {
                foreach (SavedSession session in matches)
                {
                    rows.Add(new SessionTreeRow(SessionTreeRowKind.Session, folder, session, 0, false));
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// The same rows with each session marked as the first or last of its
    /// card: the run of session rows between two folder headers, or before
    /// the first. Look only; Build's rows are left as they are.
    /// </summary>
    public static IReadOnlyList<SessionTreeRow> WithCards(IReadOnlyList<SessionTreeRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var marked = new List<SessionTreeRow>(rows.Count);
        for (int at = 0; at < rows.Count; at++)
        {
            SessionTreeRow row = rows[at];
            if (row.Kind != SessionTreeRowKind.Session)
            {
                marked.Add(row);
                continue;
            }

            bool first = at == 0 || rows[at - 1].Kind != SessionTreeRowKind.Session;
            bool last = at == rows.Count - 1 || rows[at + 1].Kind != SessionTreeRowKind.Session;
            marked.Add(row with { CardFirst = first, CardLast = last });
        }

        return marked;
    }

    /// <summary>The folder a drop on row <paramref name="index"/> means; past the end or no row is no folder.</summary>
    public static string DropFolder(IReadOnlyList<SessionTreeRow> rows, int index)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return index >= 0 && index < rows.Count ? rows[index].Folder : string.Empty;
    }

    /// <summary>
    /// Where a dragged session from <paramref name="from"/> goes when let go:
    /// on the "no folder" bar, out of its folder; on a row of the tree, that
    /// row's folder (<see cref="DropFolder"/>); anywhere else, including the
    /// empty space below the rows, it stays where it was, so a slip never
    /// moves a session.
    /// </summary>
    public static string DropTarget(IReadOnlyList<SessionTreeRow> rows, int index, DropArea area, string from)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return area switch
        {
            DropArea.NoFolderBar => string.Empty,
            DropArea.Tree when index >= 0 && index < rows.Count => rows[index].Folder,
            _ => from,
        };
    }

    /// <summary>
    /// What a dragged session means at a row: into another folder's header, or
    /// between the rows of the folder under the pointer. <paramref name="index"/>
    /// is the row under the pointer (-1 none), <paramref name="fraction"/> how
    /// far down it the pointer is. A drop that changes nothing is None.
    /// </summary>
    public static DropSpot SessionDrop(
        IReadOnlyList<SessionTreeRow> rows, int index, double fraction, DropArea area, SavedSession moving)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(moving);
        if (area == DropArea.Outside)
        {
            return DropSpot.None;
        }

        if (area == DropArea.NoFolderBar)
        {
            return moving.Folder.Length == 0 ? DropSpot.None : new DropSpot(DropKind.Into, string.Empty, -1, -1);
        }

        if (index < 0 || index >= rows.Count)
        {
            return DropSpot.None;
        }

        SessionTreeRow row = rows[index];
        if (row.Kind == SessionTreeRowKind.Folder)
        {
            return string.Equals(row.Folder, moving.Folder, StringComparison.OrdinalIgnoreCase)
                ? DropSpot.None
                : new DropSpot(DropKind.Into, row.Folder, -1, -1);
        }

        if (row.Session is not { } target)
        {
            return DropSpot.None;
        }

        bool sameFolder = string.Equals(row.Folder, moving.Folder, StringComparison.OrdinalIgnoreCase);
        if (sameFolder && string.Equals(target.Name, moving.Name, StringComparison.OrdinalIgnoreCase))
        {
            return DropSpot.None;
        }

        var inFolder = new List<SessionTreeRow>();
        foreach (SessionTreeRow item in rows)
        {
            if (item.Kind == SessionTreeRowKind.Session &&
                string.Equals(item.Folder, row.Folder, StringComparison.OrdinalIgnoreCase))
            {
                inFolder.Add(item);
            }
        }

        int targetAt = inFolder.FindIndex(item => ReferenceEquals(item, row));
        if (targetAt < 0)
        {
            return DropSpot.None;
        }

        int current = sameFolder
            ? inFolder.FindIndex(item => string.Equals(item.Session?.Name, moving.Name, StringComparison.OrdinalIgnoreCase))
            : -1;
        int reduced = targetAt - (sameFolder && current >= 0 && current < targetAt ? 1 : 0);
        bool before = fraction < 0.5;
        int place = before ? reduced : reduced + 1;
        if (sameFolder && place == current)
        {
            return DropSpot.None;
        }

        return new DropSpot(DropKind.Between, row.Folder, place, before ? index : index + 1);
    }

    /// <summary>
    /// What a dragged folder means at a row: before or after the folder under
    /// the pointer, by which half of that folder's shown rows it is on. A
    /// session without a folder means before the first folder. A drop that
    /// changes nothing is None.
    /// </summary>
    public static DropSpot FolderDrop(
        IReadOnlyList<SessionTreeRow> rows, int index, double fraction, DropArea area, string moving)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(moving);
        if (area != DropArea.Tree || index < 0 || index >= rows.Count)
        {
            return DropSpot.None;
        }

        SessionTreeRow row = rows[index];
        if (row.Kind == SessionTreeRowKind.Session && row.Folder.Length == 0)
        {
            int firstFolder = -1;
            for (int at = 0; at < rows.Count; at++)
            {
                if (rows[at].Kind == SessionTreeRowKind.Folder)
                {
                    firstFolder = at;
                    break;
                }
            }

            return firstFolder < 0 ? DropSpot.None : BeforeFirstFolder(rows, firstFolder, moving);
        }

        string folder = row.Folder;
        if (string.Equals(folder, moving, StringComparison.OrdinalIgnoreCase))
        {
            return DropSpot.None;
        }

        int first = -1;
        for (int at = 0; at < rows.Count; at++)
        {
            if (rows[at].Kind == SessionTreeRowKind.Folder &&
                string.Equals(rows[at].Folder, folder, StringComparison.OrdinalIgnoreCase))
            {
                first = at;
                break;
            }
        }

        if (first < 0)
        {
            return DropSpot.None;
        }

        int count = 1;
        for (int at = first + 1;
            at < rows.Count && rows[at].Kind == SessionTreeRowKind.Session &&
                string.Equals(rows[at].Folder, folder, StringComparison.OrdinalIgnoreCase);
            at++)
        {
            count++;
        }

        bool before = (index - first) + fraction < count / 2.0;
        List<string> folders = FolderNames(rows);
        int movingAt = folders.FindIndex(name => string.Equals(name, moving, StringComparison.OrdinalIgnoreCase));
        List<string> reduced = [.. folders.Where(name => !string.Equals(name, moving, StringComparison.OrdinalIgnoreCase))];
        int targetAt = reduced.FindIndex(name => string.Equals(name, folder, StringComparison.OrdinalIgnoreCase));
        if (targetAt < 0)
        {
            return DropSpot.None;
        }

        int place = before ? targetAt : targetAt + 1;
        if (movingAt == place)
        {
            return DropSpot.None;
        }

        return new DropSpot(DropKind.Between, string.Empty, place, before ? first : first + count);
    }

    private static DropSpot BeforeFirstFolder(IReadOnlyList<SessionTreeRow> rows, int firstFolder, string moving)
    {
        List<string> folders = FolderNames(rows);
        int movingAt = folders.FindIndex(name => string.Equals(name, moving, StringComparison.OrdinalIgnoreCase));
        return movingAt == 0 ? DropSpot.None : new DropSpot(DropKind.Between, string.Empty, 0, firstFolder);
    }

    private static List<string> FolderNames(IReadOnlyList<SessionTreeRow> rows) =>
        [.. rows.Where(row => row.Kind == SessionTreeRowKind.Folder).Select(row => row.Folder)];

    public static SavedSession? FirstSession(IReadOnlyList<SessionTreeRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Session)?.Session;
    }

    private static bool Matches(SavedSession session, string? filter) =>
        filter is null || SavedSession.MatchesFilter(session, filter);

    /// <summary>
    /// The declared folders in their own order, then any a session names but
    /// the list lacks (first spelling kept), so a session is never hidden.
    /// </summary>
    private static List<string> KnownFolders(IReadOnlyList<SavedSession> sessions, IReadOnlyList<string> folders)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(folders.Count);
        foreach (string folder in folders)
        {
            string trimmed = folder.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                names.Add(trimmed);
            }
        }

        foreach (SavedSession session in sessions)
        {
            if (session.Folder.Length > 0 && seen.Add(session.Folder))
            {
                names.Add(session.Folder);
            }
        }

        return names;
    }
}
