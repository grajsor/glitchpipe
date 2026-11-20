using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

public enum SavedSessionAuth
{
    Key,
    Password,
}

/// <summary>
/// A named connection profile. It holds only what the user typed: host/user,
/// auth choice and the key <em>path</em>. Passwords, passphrases and key bytes
/// have no field here and are never persisted.
/// </summary>
public sealed record SavedSession
{
    public string Name { get; init; } = string.Empty;

    public string Target { get; init; } = string.Empty;

    public SavedSessionAuth Auth { get; init; } = SavedSessionAuth.Key;

    public string KeyPath { get; init; } = string.Empty;

    [JsonIgnore]
    public string AuthDisplay => Auth == SavedSessionAuth.Key ? "key" : "password";

    public static bool TryValidate(SavedSession session, out string error)
    {
        ArgumentNullException.ThrowIfNull(session);

        string name = session.Name.Trim();
        if (name.Length is 0 or > 60)
        {
            error = "session name must be 1–60 characters";
            return false;
        }

        if (name.Any(char.IsControl))
        {
            error = "session name contains a control character";
            return false;
        }

        string target = session.Target.Trim();
        if (target.Length is 0 or > 512)
        {
            error = "target must be 1–512 characters";
            return false;
        }

        try
        {
            _ = Session.ParseTarget(target);
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            error = "target must be user@host[:port]";
            return false;
        }

        if (session.Auth == SavedSessionAuth.Key)
        {
            if (session.KeyPath.Length is 0 or > 1024)
            {
                error = "key path must be 1–1024 characters";
                return false;
            }

            if (session.KeyPath.Any(char.IsControl))
            {
                error = "key path contains a control character";
                return false;
            }
        }
        else if (session.KeyPath.Length != 0)
        {
            error = "a password session cannot store a key path";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public SavedSession Normalized() => this with
    {
        Name = Name.Trim(),
        Target = Target.Trim(),
        KeyPath = Auth == SavedSessionAuth.Key ? KeyPath.Trim() : string.Empty,
    };
}

public sealed record SavedSessionLoadResult(
    IReadOnlyList<SavedSession> Sessions,
    string? Error,
    bool FileExists);

/// <summary>
/// Reads and writes <c>%APPDATA%\ssh\sessions.json</c>. The file is metadata
/// only; <see cref="Ssh.App.SavedSession"/> has no secret fields. A malformed
/// file is reported, never silently replaced.
/// </summary>
public sealed class SavedSessionStore
{
    public const int CurrentVersion = 1;
    public const int MaxSessions = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public SavedSessionStore(string? filePath = null)
    {
        FilePath = Path.GetFullPath(filePath ?? DefaultPath);
    }

    public string FilePath { get; }

    public static string DefaultPath
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("SSH_SESSIONS");
            return string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "ssh",
                    "sessions.json")
                : overridePath;
        }
    }

    public SavedSessionLoadResult Load()
    {
        if (!File.Exists(FilePath))
        {
            return new SavedSessionLoadResult([], null, FileExists: false);
        }

        string text;
        try
        {
            text = File.ReadAllText(FilePath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SavedSessionLoadResult([], $"could not read {FileName}: {ex.Message}", FileExists: true);
        }

        SavedSessionFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SavedSessionFile>(text, JsonOptions);
        }
        catch (JsonException)
        {
            return new SavedSessionLoadResult([], $"{FileName} is not valid saved-session JSON", FileExists: true);
        }

        if (file is null || file.Version != CurrentVersion || file.Sessions is null)
        {
            return new SavedSessionLoadResult([], $"{FileName} has an unsupported version", FileExists: true);
        }

        var sessions = new List<SavedSession>(file.Sessions.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession session in file.Sessions)
        {
            SavedSession normalized = session.Normalized();
            if (!SavedSession.TryValidate(normalized, out string error))
            {
                return new SavedSessionLoadResult([], $"{FileName}: {error}", FileExists: true);
            }

            if (!names.Add(normalized.Name))
            {
                return new SavedSessionLoadResult([], $"{FileName}: duplicate session name '{normalized.Name}'", FileExists: true);
            }

            sessions.Add(normalized);
        }

        if (sessions.Count > MaxSessions)
        {
            return new SavedSessionLoadResult([], $"{FileName} has more than {MaxSessions} sessions", FileExists: true);
        }

        return new SavedSessionLoadResult(sessions, null, FileExists: true);
    }

    public void Save(IReadOnlyList<SavedSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count > MaxSessions)
        {
            throw new InvalidOperationException($"at most {MaxSessions} saved sessions are supported");
        }

        var normalized = new List<SavedSession>(sessions.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession session in sessions)
        {
            SavedSession clean = session.Normalized();
            if (!SavedSession.TryValidate(clean, out string error))
            {
                throw new InvalidOperationException(error);
            }

            if (!names.Add(clean.Name))
            {
                throw new InvalidOperationException($"a saved session named '{clean.Name}' already exists");
            }

            normalized.Add(clean);
        }

        string json = JsonSerializer.Serialize(
            new SavedSessionFile { Version = CurrentVersion, Sessions = normalized },
            JsonOptions);
        string directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        string temp = FilePath + ".tmp";
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private string FileName => Path.GetFileName(FilePath);

    private sealed class SavedSessionFile
    {
        public int Version { get; init; }

        public List<SavedSession>? Sessions { get; init; }
    }
}
