using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>
/// The favourite folders of the file tabs, in <c>favourites.json</c> (PLAN.md 7.1):
/// this PC's, and each server's by <c>user@host:port</c>, in the order they were
/// added. Paths only, never a secret. A server of null means this PC.
/// </summary>
public sealed class FavouriteFolders
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly AppFile _file;

    /// <summary>What the file held when it was last read or written; null before the first time.</summary>
    private FavouritesFile? _known;

    public FavouriteFolders(string? path = null)
    {
        _file = path is null ? AppFile.Favourites : AppFile.Favourites.At(path);
    }

    /// <summary>The one list every window of this app uses.</summary>
    public static FavouriteFolders Shared { get; } = new();

    /// <summary>The file was read again, or a folder was added or removed.</summary>
    public event Action? Changed;

    /// <summary>The favourites of this PC or of a server, as last read.</summary>
    public IReadOnlyList<string> Of(string? server)
    {
        if (_known is null)
        {
            _ = Read();
        }

        return List(_known!, server) ?? [];
    }

    public bool Contains(string? server, string folder) =>
        Of(server).Any(kept => Same(server is null, kept, folder));

    /// <summary>
    /// Reads the file again, for what another window or build has changed. What to tell
    /// the user when it cannot be read, and the lists are empty then; else null.
    /// </summary>
    public string? Reload()
    {
        string? notice = Read();
        Changed?.Invoke();
        return notice;
    }

    /// <summary>Adds the folder at the end and writes the file; one that cannot be written throws.</summary>
    public void Add(string? server, string folder) => Change(server, folder, add: true);

    /// <summary>Takes the folder out and writes the file; one that cannot be written throws.</summary>
    public void Remove(string? server, string folder) => Change(server, folder, add: false);

    /// <summary>The same folder: this PC's names ignore case, a server's do not, and a separator at the end says nothing.</summary>
    public static bool Same(bool local, string one, string other) => string.Equals(
        Trimmed(local, one),
        Trimmed(local, other),
        local ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Without the separator at the end, which only a top has: <c>C:\</c>, <c>/</c>.</summary>
    private static string Trimmed(bool local, string folder)
    {
        if (local)
        {
            return Path.TrimEndingDirectorySeparator(folder);
        }

        string trimmed = folder.TrimEnd('/');
        return trimmed.Length == 0 && folder.Length > 0 ? "/" : trimmed;
    }

    /// <summary>A host's name ignores case, the user's does not.</summary>
    private static string Key(string server)
    {
        int host = server.LastIndexOf('@') + 1;
        return server[..host] + server[host..].ToLowerInvariant();
    }

    private static List<string>? List(FavouritesFile file, string? server) =>
        server is null ? file.Here : file.Servers!.GetValueOrDefault(Key(server));

    private void Change(string? server, string folder, bool add)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);

        // Read and written as one step against another window's.
        using (_file.Lock())
        {
            FavouritesFile file = ReadFile() ?? KeepBadFile();
            List<string> folders = List(file, server) ?? [];
            _ = folders.RemoveAll(kept => !add && Same(server is null, kept, folder));
            if (add && !folders.Exists(kept => Same(server is null, kept, folder)))
            {
                folders.Add(Trimmed(server is null, folder));
            }

            if (server is not null)
            {
                file.Servers![Key(server)] = folders;
            }

            Write(file);
            _known = file;
        }

        Changed?.Invoke();
    }

    private string? Read()
    {
        _known = Empty();
        string name = _file.Name;
        try
        {
            if (ReadFile() is { } file)
            {
                _known = file;
                return null;
            }

            // Again with the lock: another window may just have put a good file there.
            using (_file.Lock())
            {
                if (ReadFile() is { } written)
                {
                    _known = written;
                    return null;
                }

                _ = KeepBadFile();
            }

            return $"{name} could not be read · it is kept as {name}.bad";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{name} could not be read: {ex.Message}";
        }
    }

    /// <summary>
    /// What the file holds; empty when there is none, null when it is too big or no favourites. One that another program
    /// holds throws: it is not bad, and must not be written over.
    /// </summary>
    private FavouritesFile? ReadFile()
    {
        FileRead read = _file.Read();
        return read.TooLarge ? null : read.Text is { } text ? Parse(text) : Empty();
    }

    private static FavouritesFile? Parse(string text)
    {
        FavouritesFile? file;
        try
        {
            file = JsonSerializer.Deserialize<FavouritesFile>(text, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (file is null)
        {
            return null;
        }

        var servers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach ((string server, List<string>? folders) in file.Servers ?? [])
        {
            string key = Key(server);
            servers[key] = Cleaned(local: false, [.. servers.GetValueOrDefault(key) ?? [], .. folders ?? []]);
        }

        return new FavouritesFile { Here = Cleaned(local: true, file.Here ?? []), Servers = servers };
    }

    /// <summary>A file changed by hand may hold an empty path, or a folder twice.</summary>
    private static List<string> Cleaned(bool local, List<string> folders)
    {
        var cleaned = new List<string>();
        foreach (string folder in folders)
        {
            if (!string.IsNullOrEmpty(folder) && !cleaned.Exists(kept => Same(local, kept, folder)))
            {
                cleaned.Add(folder);
            }
        }

        return cleaned;
    }

    /// <summary>The bad file is kept beside the new one; without that copy it is not written over.</summary>
    private FavouritesFile KeepBadFile()
    {
        return _file.KeepBad() ? Empty() : throw new IOException($"it could not be kept as {Path.GetFileName(_file.BadPath)}");
    }

    private void Write(FavouritesFile file)
    {
        foreach (string server in file.Servers!.Where(kept => kept.Value.Count == 0).Select(kept => kept.Key).ToArray())
        {
            _ = file.Servers!.Remove(server);
        }

        string text = JsonSerializer.Serialize(file, JsonOptions);
        if (!_file.Fits(text))
        {
            throw new IOException($"{_file.Name} is full · remove one first");
        }

        _file.Write(text);
    }

    private static FavouritesFile Empty() => new() { Here = [], Servers = [] };

    private sealed class FavouritesFile
    {
        public int Version { get; init; } = 1;

        public List<string>? Here { get; init; }

        public Dictionary<string, List<string>>? Servers { get; init; }
    }
}
