namespace Ssh.App;

/// <summary>What to do with a file that is already at the destination (PLAN.md 7.1).</summary>
public enum ExistingRule
{
    Ask,
    Overwrite,
    Skip,
    OverwriteOlder,
}

/// <summary>The filter and existing-file rule for one copy or move batch; no options keeps today's behaviour.</summary>
public sealed record CopyOptions(FileFilter Filter, ExistingRule Existing)
{
    public static CopyOptions None { get; } = new(FileFilter.None, ExistingRule.Ask);

    /// <summary>A server file's edit copy or save: its result is the edit's own line or row, not the copy's (PLAN.md 7.1).</summary>
    public static CopyOptions Edit { get; } = None with { ForEdit = true };

    public bool ForEdit { get; init; }
}

/// <summary>
/// The names a copy or move takes and leaves out, parsed once for a batch
/// (PLAN.md 7.1). Patterns are names with <c>*</c> and <c>?</c>, separated by
/// <c>;</c>; a folder pattern in <c>skip</c> ends with a separator.
/// </summary>
public sealed class FileFilter
{
    private readonly string[] _onlyFiles;
    private readonly string[] _skipFiles;
    private readonly string[] _skipFolders;

    private FileFilter(string[] onlyFiles, string[] skipFiles, string[] skipFolders)
    {
        _onlyFiles = onlyFiles;
        _skipFiles = skipFiles;
        _skipFolders = skipFolders;
    }

    public static FileFilter None { get; } = new([], [], []);

    public bool IsEmpty => _onlyFiles.Length == 0 && _skipFiles.Length == 0 && _skipFolders.Length == 0;

    public static bool TryParse(string only, string skip, out FileFilter filter, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(only);
        ArgumentNullException.ThrowIfNull(skip);
        filter = None;
        problem = null;

        var onlyFiles = new List<string>();
        foreach (string raw in only.Split(';'))
        {
            string pattern = raw.Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            if (EndsWithSeparator(pattern))
            {
                problem = $"only is for files: put {pattern} under skip";
                return false;
            }

            if (HasSeparator(pattern))
            {
                problem = $"a pattern is a name, not a path: {pattern}";
                return false;
            }

            onlyFiles.Add(pattern);
        }

        var skipFiles = new List<string>();
        var skipFolders = new List<string>();
        foreach (string raw in skip.Split(';'))
        {
            string pattern = raw.Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            bool folder = EndsWithSeparator(pattern);
            string name = folder ? pattern[..^1] : pattern;
            if (HasSeparator(name))
            {
                problem = $"a pattern is a name, not a path: {pattern}";
                return false;
            }

            if (folder)
            {
                skipFolders.Add(name);
            }
            else
            {
                skipFiles.Add(name);
            }
        }

        filter = new FileFilter([.. onlyFiles], [.. skipFiles], [.. skipFolders]);
        return true;
    }

    /// <summary>A folder is taken unless a folder pattern skips it; everything not a folder is a file.</summary>
    public bool Takes(string name, bool folder)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (folder)
        {
            return !_skipFolders.Any(pattern => FileWords.MatchesWhole(pattern, name, ignoreCase: true));
        }

        if (_onlyFiles.Length > 0 && !_onlyFiles.Any(pattern => FileWords.MatchesWhole(pattern, name, ignoreCase: true)))
        {
            return false;
        }

        return !_skipFiles.Any(pattern => FileWords.MatchesWhole(pattern, name, ignoreCase: true));
    }

    private static bool EndsWithSeparator(string pattern) =>
        pattern.Length > 0 && pattern[^1] is '/' or '\\';

    private static bool HasSeparator(string pattern) => pattern.IndexOfAny('/', '\\') >= 0;
}
