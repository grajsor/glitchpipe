using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Ssh.App;

/// <summary>What a file was like when it was read: a save can tell whether something else changed it since.</summary>
internal readonly record struct FileStamp(bool Exists, long Length, DateTime LastWriteTimeUtc);

/// <summary>A file's text; null when there is none, or when it is larger than the file may be.</summary>
internal readonly record struct FileRead(string? Text, bool TooLarge, FileStamp Stamp);

/// <summary>
/// One of the app's own files (PLAN.md 4.6): where it is, its lock, how it is read, kept aside and written. What stands in
/// it, and what a damaged one means, is its owner's. All of them are named here and nowhere else.
/// </summary>
internal sealed class AppFile
{
    private const int KiB = 1024;

    internal static readonly AppFile Settings = new(() => Place("SSH_SETTINGS", "settings.json"), 256 * KiB);
    internal static readonly AppFile Sessions = new(() => Place("SSH_SESSIONS", "sessions.json"), SavedSessionStore.MaxFileBytes);
    internal static readonly AppFile Layouts = new(() => BesideSettings("layouts.json"), 256 * KiB);
    internal static readonly AppFile Favourites = new(() => Place("SSH_FAVOURITES", "favourites.json"), 256 * KiB);
    internal static readonly AppFile Recent = new(() => Place("SSH_RECENT", "recent.json"), 64 * KiB);
    internal static readonly AppFile RecentSessions = new(() => Place("SSH_RECENT_SESSIONS", "recent-sessions.json"), 64 * KiB);
    internal static readonly AppFile Window = new(() => Place("SSH_WINDOW", "window.json"), 256 * KiB);
    internal static readonly AppFile SessionWindows = new(() => BesideSettings("session-windows.json"), 256 * KiB);
    internal static readonly AppFile Tabs = new(() => BesideSettings("tabs.json"), KiB * KiB);
    internal static readonly AppFile OwnTabs = new(() => BesideSettings($"tabs-{SingleInstance.ThisExe}.json"), KiB * KiB);
    internal static readonly AppFile RdpPins = new(() => Place("SSH_RDP_KNOWN_HOSTS", "rdp_known_hosts"), long.MaxValue);
    internal static readonly AppFile UnsentEdits = new(() => Path.Combine(ServerEdits.Root, "unsent-edits.json"), long.MaxValue);

    private readonly Func<string> _path;
    private readonly long _most;

    private AppFile(Func<string> path, long most)
    {
        _path = path;
        _most = most;
    }

    /// <summary>The settings folder.</summary>
    internal static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh");

    /// <summary>What belongs to this PC: updates, crash reports, copies of server files.</summary>
    internal static string LocalFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ssh");

    /// <summary>Downloads of a new version: an 80 MB exe must not travel with a roaming profile. A test's <c>SSH_SETTINGS</c> folder keeps its own.</summary>
    internal static string UpdatesFolder => Path.Combine(
        Environment.GetEnvironmentVariable("SSH_SETTINGS") is { Length: > 0 } settings && Path.GetDirectoryName(settings) is { Length: > 0 } given ? given : LocalFolder,
        "updates");

    /// <summary>Looked up at each use, so a test's variable counts at once.</summary>
    internal string FilePath => _path();

    internal string Name => Path.GetFileName(FilePath);

    /// <summary>Where a file that was not read whole is kept, beside it.</summary>
    internal string BadPath => FilePath + ".bad";

    /// <summary>The same rules for a file elsewhere: a test's own, or a backup.</summary>
    internal AppFile At(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new AppFile(() => path, _most);
    }

    private static string Place(string variable, string name) =>
        Environment.GetEnvironmentVariable(variable) is { } given && !string.IsNullOrWhiteSpace(given) ? given : Path.Combine(Folder, name);

    private static string BesideSettings(string name) =>
        Path.Combine(Path.GetDirectoryName(Settings.FilePath) ?? AppContext.BaseDirectory, name);

    /// <summary>Held from a read to the write of what was made of it (<see cref="SafeFile.Lock"/>). No await inside: the thread that took it lets it go.</summary>
    internal IDisposable Lock(TimeSpan? timeout = null) => SafeFile.Lock(FilePath, timeout);

    /// <summary>What the file is like now. Never throws: why a file cannot be reached is the read's to say.</summary>
    internal FileStamp Stamp() => StampOf(Found());

    // One look at the disk: another program may take the file away at any moment.
    private static FileStamp StampOf(FileInfo file) => file.Exists ? new FileStamp(true, file.Length, file.LastWriteTimeUtc) : default;

    /// <summary>The file, or the one its link leads to, since that is the one that changes; the link itself when it cannot be followed.</summary>
    private FileInfo Found()
    {
        var file = new FileInfo(FilePath);
        try
        {
            return new FileInfo(SafeFile.BehindLink(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return file;
        }
    }

    /// <summary>When a file was last waited for in vain: the next reads of a start, or of each new tab, do not wait again at once.</summary>
    private static readonly ConcurrentDictionary<string, long> s_inVain = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan NoSecondWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether it may be over in moments: another program has the file open, or is replacing it (Windows then refuses it
    /// too, and a link leads to nothing). A folder or a server that is away is not worth a wait.
    /// </summary>
    private static bool MayPass(Exception ex) =>
        ex is UnauthorizedAccessException or FileNotFoundException || (ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33); // sharing, lock violation

    /// <summary>
    /// The file's text. One that another program has open is waited for, up to <paramref name="wait"/>. One that cannot be
    /// read then, or not be reached, throws an <see cref="IOException"/> or an <see cref="UnauthorizedAccessException"/>,
    /// and so does a link that leads to nothing: it never looks like an empty or a missing one, which a save would write over.
    /// </summary>
    /// <param name="wait">A second unless said, but not again soon after a wait in vain.</param>
    /// <param name="exact">Every byte as that encoding has it, a mark at the start too; else UTF-8 or what the mark says.</param>
    internal FileRead Read(TimeSpan? wait = null, Encoding? exact = null)
    {
        string path = FilePath;
        bool waited = s_inVain.TryGetValue(path, out long last) && Stopwatch.GetElapsedTime(last) < NoSecondWait;
        TimeSpan most = wait ?? (waited ? TimeSpan.Zero : SafeFile.HeldFileWait);
        long begun = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                FileInfo file = Found();
                FileStamp stamp = StampOf(file); // before the text: a change in between is then seen as one
                if (!stamp.Exists)
                {
                    _ = file.Attributes; // throws when nobody can say whether it is there: no right to the folder, a server that is away
                    if (!File.Exists(path))
                    {
                        return default;
                    }

                    // A link to nothing: reading it throws.
                }

                if (stamp.Length > _most)
                {
                    return new FileRead(null, true, stamp);
                }

                string text = exact is null ? File.ReadAllText(path) : exact.GetString(File.ReadAllBytes(path));
                _ = s_inVain.TryRemove(path, out _);
                return new FileRead(text, false, stamp);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(path))
            {
                return default; // gone since the look at it
            }
            catch (Exception ex) when (MayPass(ex) && most > TimeSpan.Zero)
            {
                if (Stopwatch.GetElapsedTime(begun) >= most)
                {
                    s_inVain[path] = Stopwatch.GetTimestamp();
                    throw;
                }

                Thread.Sleep(50);
            }
        }
    }

    /// <summary>Whether the text would be read again: a larger file counts as damaged.</summary>
    internal bool Fits(string text) => Encoding.UTF8.GetByteCount(text) <= _most;

    /// <summary>Keeps the file as it is as <see cref="BadPath"/>, before it is written over; false when there is no file, or no copy could be made.</summary>
    internal bool KeepBad()
    {
        try
        {
            string path = FilePath;
            string bad = path + ".bad";
            if (!File.Exists(path))
            {
                return false;
            }

            // The copy takes a read-only or hidden mark along, and with it no later one could replace it.
            if (File.Exists(bad))
            {
                File.SetAttributes(bad, FileAttributes.Normal);
            }

            File.Copy(path, bad, overwrite: true);
            File.SetAttributes(bad, FileAttributes.Normal);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whole or not at all (<see cref="SafeFile.WriteAllText"/>), and never what could not be read again: the old one stays then.</summary>
    internal void Write(string text, Encoding? encoding = null)
    {
        if (!Fits(text))
        {
            throw new IOException($"{Name} would be larger than it can be");
        }

        SafeFile.WriteAllText(FilePath, text, encoding);
    }
}
