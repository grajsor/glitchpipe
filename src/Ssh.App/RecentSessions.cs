using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>
/// The saved sessions connected last, for the taskbar jump list (PLAN.md 7): newest first, case-insensitive. Also the
/// names the user removed from the list, which stay out until connected again.
/// </summary>
public sealed class RecentSessions
{
    public const int Kept = 20;
    public const int Shown = 5;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly AppFile _file;
    private List<string> _names = [];
    private List<string> _removed = [];

    public RecentSessions(string? path = null)
    {
        _file = path is null ? AppFile.RecentSessions : AppFile.RecentSessions.At(path);
        Read();
    }

    public IReadOnlyList<string> Names => _names;

    public IReadOnlyList<string> RemovedNames => _removed;

    /// <summary>True when another program had the file: the names are unknown and nothing is written.</summary>
    public bool Unread { get; private set; }

    public static RecentSessions Load(string? path = null) => new(path);

    public bool IsRemoved(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim();
        return _removed.Any(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Writes only if the name was on the removed list.</summary>
    public void Restored(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim();
        Change(() => _removed.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    public void Connected(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim();
        Change(() =>
        {
            _removed.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
            _names.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
            _names.Insert(0, trimmed);
            if (_names.Count > Kept)
            {
                _names.RemoveRange(Kept, _names.Count - Kept);
            }

            return true;
        });
    }

    public void Removed(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        string[] gone = [.. names.Select(name => name.Trim()).Where(name => name.Length > 0)];
        Change(() =>
        {
            _removed = [.. _removed.Concat(gone).Distinct(StringComparer.OrdinalIgnoreCase)];
            return true;
        });
    }

    /// <summary>Newest first, without the removed names. A renamed or deleted session drops out.</summary>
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
            RecentFile? file = _file.Read().Text is { } text ? JsonSerializer.Deserialize<RecentFile>(text, JsonOptions) : null;
            _names = [.. Cleaned(file?.Names).Take(Kept)];
            _removed = [.. Cleaned(file?.Removed)];
        }
        catch (JsonException)
        {
            // A damaged file begins anew.
            _names = [];
            _removed = [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Unread = true;
        }

        static IEnumerable<string> Cleaned(List<string>? names) => (names ?? []).Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads, changes and writes under one lock, or another copy of the app loses its change. A file another program
    /// holds is left as it is: it is worth more than this change.
    /// </summary>
    /// <param name="change">Returns whether there is something to write.</param>
    private void Change(Func<bool> change)
    {
        if (Unread)
        {
            return;
        }

        try
        {
            using IDisposable alone = _file.Lock();
            Read();
            if (!Unread && change())
            {
                _file.Write(JsonSerializer.Serialize(new RecentFile { Names = _names, Removed = _removed }, JsonOptions));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a convenience; a failed write keeps the old file.
        }
    }

    private sealed class RecentFile
    {
        [JsonPropertyName("version")] public int Version { get; init; } = 1;

        [JsonPropertyName("names")] public List<string>? Names { get; init; }

        [JsonPropertyName("removed")] public List<string>? Removed { get; init; }
    }
}
