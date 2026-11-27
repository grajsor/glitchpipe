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
    bool Expanded);

/// <summary>
/// The drawer's rows from the saved sessions, the folders, the filter and the
/// collapsed folders. Sessions without a folder come first, then folders by
/// name; a filter shows only matching sessions under always-open folders and
/// hides empty ones.
/// </summary>
public static class SessionTree
{
    public static IReadOnlyList<SessionTreeRow> Build(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyList<string> folders,
        string filter,
        IReadOnlySet<string> collapsed)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(collapsed);

        string? wanted = filter.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        var collapsedNames = new HashSet<string>(collapsed, StringComparer.OrdinalIgnoreCase);
        var rows = new List<SessionTreeRow>(sessions.Count + folders.Count);

        IEnumerable<SavedSession> topLevel = sessions
            .Where(session => session.Folder.Length == 0 && Matches(session, wanted))
            .OrderBy(session => session.Name, StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession session in topLevel)
        {
            rows.Add(new SessionTreeRow(SessionTreeRowKind.Session, string.Empty, session, 0, false));
        }

        foreach (string folder in KnownFolders(sessions, folders))
        {
            List<SavedSession> matches = sessions
                .Where(session => string.Equals(session.Folder, folder, StringComparison.OrdinalIgnoreCase) && Matches(session, wanted))
                .OrderBy(session => session.Name, StringComparer.OrdinalIgnoreCase)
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

    public static SavedSession? FirstSession(IReadOnlyList<SessionTreeRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows.FirstOrDefault(row => row.Kind == SessionTreeRowKind.Session)?.Session;
    }

    private static bool Matches(SavedSession session, string? filter) =>
        filter is null || SavedSession.MatchesFilter(session, filter);

    /// <summary>
    /// The declared folders plus any a session names but the list lacks (so a
    /// session is never hidden), first spelling kept, sorted ignoring case.
    /// </summary>
    private static IEnumerable<string> KnownFolders(IReadOnlyList<SavedSession> sessions, IReadOnlyList<string> folders)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            string trimmed = folder.Trim();
            if (trimmed.Length > 0)
            {
                names.TryAdd(trimmed, trimmed);
            }
        }

        foreach (SavedSession session in sessions)
        {
            if (session.Folder.Length > 0)
            {
                names.TryAdd(session.Folder, session.Folder);
            }
        }

        return names.Values.OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase);
    }
}
