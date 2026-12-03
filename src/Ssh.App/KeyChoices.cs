namespace Ssh.App;

/// <summary>
/// The connection form's key list (PLAN.md 3.1): <c>default</c>, the
/// <c>~/.ssh/id_*</c> files, then every other key a saved session uses and every
/// file picked since the app started, A–Z, each once.
/// </summary>
public static class KeyChoices
{
    public const string Default = "default";

    private static readonly List<string> PickedFiles = [];

    /// <summary>The files picked with Browse… since the app started, shared by every tab.</summary>
    public static IReadOnlyList<string> Picked => PickedFiles;

    /// <summary>Remembers a picked file for every tab's list.</summary>
    public static void Remember(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string display = Session.DisplayKey(path.Trim());
        if (!PickedFiles.Contains(display, StringComparer.OrdinalIgnoreCase))
        {
            PickedFiles.Add(display);
        }
    }

    /// <summary>The list: default, the ~/.ssh keys in order, then the rest A–Z.</summary>
    public static IReadOnlyList<string> Build(
        IEnumerable<string> sshFolder, IEnumerable<SavedSession> sessions, IEnumerable<string> picked)
    {
        ArgumentNullException.ThrowIfNull(sshFolder);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(picked);
        var result = new List<string> { Default };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Default };
        foreach (string path in sshFolder)
        {
            Add(result, path);
        }

        var others = new List<string>();
        foreach (SavedSession session in sessions)
        {
            Add(others, session.KeyPath);
        }

        foreach (string path in picked)
        {
            Add(others, path);
        }

        others.Sort(StringComparer.OrdinalIgnoreCase);
        result.AddRange(others);
        return result;

        void Add(List<string> list, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            string display = Session.DisplayKey(path.Trim());
            if (display.Length > 0 && seen.Add(display))
            {
                list.Add(display);
            }
        }
    }
}
