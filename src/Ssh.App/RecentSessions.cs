using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>
/// The most recently connected saved sessions, for the taskbar jump list
/// (PLAN.md 7): newest first, case-insensitive, and the names the user removed
/// from the list, which stay out until that session is connected again.
/// </summary>
public sealed class RecentSessions
{
    public const int Kept = 20;
    public const int Shown = 5;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private List<string> _names = [];
    private List<string> _removed = [];

    public RecentSessions(string? path = null)
    {
        _path = path ?? FilePath;
        Read();
    }

    public static string FilePath =>
        Environment.GetEnvironmentVariable("SSH_RECENT_SESSIONS") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "recent-sessions.json");

    public IReadOnlyList<string> Names => _names;

    public IReadOnlyList<string> RemovedNames => _removed;

    /// <summary>Another program had the file: the names are not known, and nothing is written.</summary>
    public bool Unread { get; private set; }

    public static RecentSessions Load(string? path = null) => new(path);

    /// <summary>Whether the user removed this name from the taskbar menu.</summary>
    public bool IsRemoved(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim();
        return _removed.Any(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Takes a name out of the removed list; writes only when it was there.</summary>
    public void Restored(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim();
        if (_removed.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Write();
        }
    }

    /// <summary>A saved session connected: to the front, out of the removed list, at most twenty.</summary>
    public void Connected(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim();
        _removed.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
        _names.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
        _names.Insert(0, trimmed);
        if (_names.Count > Kept)
        {
            _names.RemoveRange(Kept, _names.Count - Kept);
        }

        Write();
    }

    /// <summary>Names the user removed from the jump list; left out until connected again.</summary>
    public void Removed(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        foreach (string name in names)
        {
            string trimmed = name.Trim();
            if (trimmed.Length == 0 ||
                _removed.Any(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _removed.Add(trimmed);
        }

        Write();
    }

    /// <summary>The saved sessions the list still names, newest first; a renamed or deleted session drops out.</summary>
    public IReadOnlyList<SavedSession> Visible(IReadOnlyList<SavedSession> all)
    {
        ArgumentNullException.ThrowIfNull(all);
        var visible = new List<SavedSession>();
        foreach (string name in _names)
        {
            if (_removed.Any(item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            SavedSession? session = all.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (session is not null)
            {
                visible.Add(session);
            }
        }

        return visible;
    }

    private void Read()
    {
        try
        {
            if (!File.Exists(_path) || new FileInfo(_path).Length > 64 * 1024)
            {
                return;
            }

            RecentFile? file = JsonSerializer.Deserialize<RecentFile>(SafeFile.ReadAllText(_path), JsonOptions);
            if (file is null)
            {
                return;
            }

            _names = [.. (file.Names ?? []).Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(Kept)];
            _removed = [.. (file.Removed ?? []).Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (JsonException)
        {
            // A damaged file begins anew.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Unread = true;
        }
    }

    private void Write()
    {
        if (Unread)
        {
            return; // another program has the file: what is in it is worth more than this one change
        }

        try
        {
            SafeFile.WriteAllText(_path, JsonSerializer.Serialize(new RecentFile { Names = _names, Removed = _removed }, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The jump list is a convenience; a failed write leaves the old file.
        }
    }

    private sealed class RecentFile
    {
        [JsonPropertyName("version")] public int Version { get; init; } = 1;

        [JsonPropertyName("names")] public List<string>? Names { get; init; }

        [JsonPropertyName("removed")] public List<string>? Removed { get; init; }
    }
}
