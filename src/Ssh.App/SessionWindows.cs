using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>
/// The places of saved sessions' own windows, in <c>session-windows.json</c>
/// beside settings.json (PLAN.md 7.2). Per-PC state: a missing, unreadable or
/// oversized file is no places.
/// </summary>
internal static class SessionWindows
{
    private const int MaxBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    internal static string FilePath =>
        Path.Combine(Path.GetDirectoryName(AppSettings.FilePath) ?? AppContext.BaseDirectory, "session-windows.json");

    internal static WindowPlacement? Find(string session)
    {
        if (string.IsNullOrEmpty(session))
        {
            return null;
        }

        SessionWindowEntry? entry = ReadEntries().FirstOrDefault(
            item => string.Equals(item.Session, session, StringComparison.OrdinalIgnoreCase));
        return entry is null
            ? null
            : new WindowPlacement(entry.Left, entry.Top, entry.Width, entry.Height, entry.Maximized);
    }

    internal static void Remember(string session, WindowPlacement placement)
    {
        if (string.IsNullOrEmpty(session))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(placement);
        try
        {
            SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
            using IDisposable alone = SafeFile.Lock(FilePath);
            List<SessionWindowEntry> entries = ReadEntries(forWrite: true);
            if (loaded.Error is null)
            {
                entries.RemoveAll(item => !loaded.Sessions.Any(saved =>
                    string.Equals(saved.Name, item.Session, StringComparison.OrdinalIgnoreCase)));
            }

            entries.RemoveAll(item => string.Equals(item.Session, session, StringComparison.OrdinalIgnoreCase));
            entries.Add(new SessionWindowEntry
            {
                Session = session,
                Left = placement.Left,
                Top = placement.Top,
                Width = placement.Width,
                Height = placement.Height,
                Maximized = placement.Maximized,
            });
            Write(entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A window place is a convenience; failing to write it changes nothing.
        }
    }

    internal static void Renamed(string from, string to)
    {
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) ||
            string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
            using IDisposable alone = SafeFile.Lock(FilePath);
            List<SessionWindowEntry> entries = ReadEntries(forWrite: true);
            bool changed = false;
            for (int index = 0; index < entries.Count; index++)
            {
                SessionWindowEntry item = entries[index];
                if (string.Equals(item.Session, from, StringComparison.OrdinalIgnoreCase))
                {
                    entries[index] = new SessionWindowEntry
                    {
                        Session = to,
                        Left = item.Left,
                        Top = item.Top,
                        Width = item.Width,
                        Height = item.Height,
                        Maximized = item.Maximized,
                    };
                    changed = true;
                }
            }

            if (changed)
            {
                if (loaded.Error is null)
                {
                    entries.RemoveAll(item => !loaded.Sessions.Any(saved =>
                        string.Equals(saved.Name, item.Session, StringComparison.OrdinalIgnoreCase)));
                }

                Write(entries);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <param name="forWrite">Written again with what it held: one that another program has open is waited for, and then throws.</param>
    private static List<SessionWindowEntry> ReadEntries(bool forWrite = false)
    {
        try
        {
            var file = new FileInfo(FilePath);
            if (!file.Exists || file.Length > MaxBytes)
            {
                return [];
            }

            SessionWindowFile? document = JsonSerializer.Deserialize<SessionWindowFile>(forWrite ? SafeFile.ReadAllText(file.FullName) : File.ReadAllText(file.FullName), Options);
            return document?.Windows?.Where(IsValid).ToList() ?? [];
        }
        catch (Exception ex) when (ex is JsonException || (!forWrite && ex is IOException or UnauthorizedAccessException))
        {
            return [];
        }
    }

    private static bool IsValid(SessionWindowEntry? item) =>
        item is
        {
            Session: { Length: > 0 },
            Left: var left,
            Top: var top,
            Width: var width,
            Height: var height,
        } &&
        double.IsFinite(left) && double.IsFinite(top) &&
        double.IsFinite(width) && double.IsFinite(height) &&
        width > 0 && height > 0;

    private static void Write(List<SessionWindowEntry> entries) =>
        SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(new SessionWindowFile
        {
            Version = 1,
            Windows = entries,
        }, Options));

    private sealed class SessionWindowFile
    {
        public int Version { get; init; }

        public List<SessionWindowEntry>? Windows { get; init; }
    }

    private sealed class SessionWindowEntry
    {
        public string? Session { get; init; }

        public double Left { get; init; }

        public double Top { get; init; }

        public double Width { get; init; }

        public double Height { get; init; }

        public bool Maximized { get; init; }
    }
}
