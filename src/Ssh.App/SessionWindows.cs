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
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    internal static WindowPlacement? Find(string session)
    {
        if (string.IsNullOrEmpty(session))
        {
            return null;
        }

        try
        {
            return ReadEntries(TimeSpan.Zero).Find(item => string.Equals(item.Session, session, StringComparison.OrdinalIgnoreCase)) is { } entry
                ? new WindowPlacement(entry.Left, entry.Top, entry.Width, entry.Height, entry.Maximized)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // held: the window opens without waiting for its place
        }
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
            using IDisposable alone = AppFile.SessionWindows.Lock();
            List<SessionWindowEntry> entries = ReadEntries();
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
            using IDisposable alone = AppFile.SessionWindows.Lock();
            List<SessionWindowEntry> entries = ReadEntries();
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

    /// <summary>One that another program holds throws: what is written builds on it.</summary>
    private static List<SessionWindowEntry> ReadEntries(TimeSpan? wait = null)
    {
        try
        {
            return AppFile.SessionWindows.Read(wait).Text is { } text
                ? JsonSerializer.Deserialize<SessionWindowFile>(text, Options)?.Windows?.Where(IsValid).ToList() ?? []
                : [];
        }
        catch (JsonException)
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
        AppFile.SessionWindows.Write(JsonSerializer.Serialize(new SessionWindowFile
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
