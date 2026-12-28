using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Ssh.App;

/// <summary>A file as read, so a save can tell whether something changed it since.</summary>
internal readonly record struct FileStamp(bool Exists, long Length, DateTime LastWriteTimeUtc);

/// <summary>Text is null when there is no file, or it is too large.</summary>
internal readonly record struct FileRead(string? Text, bool TooLarge, FileStamp Stamp);

/// <summary>
/// One of the app's own files (PLAN.md 4.6): path, lock, reading, keeping aside and writing. Its owner decides what the
/// content means. All are named here only.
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
    internal static readonly AppFile Window = new(() => Given("SSH_WINDOW") ?? Path.Combine(AppFolders.Local, "window.json"), 256 * KiB);
    internal static readonly AppFile SessionWindows = new(() => OnThisPc("session-windows.json"), 256 * KiB);
    internal static readonly AppFile Tabs = new(() => OnThisPc("tabs.json"), KiB * KiB);
    internal static readonly AppFile OwnTabs = new(() => OnThisPc($"tabs-{SingleInstance.ThisExe}.json"), KiB * KiB);
    internal static readonly AppFile RdpPins = new(() => Place("SSH_RDP_KNOWN_HOSTS", "rdp_known_hosts"), long.MaxValue);
    internal static readonly AppFile UnsentEdits = new(() => Path.Combine(ServerEdits.Root, "unsent-edits.json"), long.MaxValue);

    /// <summary>All names in the settings folder, which move with it (PLAN.md 4.7).</summary>
    internal static readonly string[] InSettingsFolder =
    [
        "sessions.json", "sessions.json.bak", "sessions.json.bad", "sessions.v4.json",
        "settings.json", "settings.json.bad",
        "layouts.json", "layouts.json.bad",
        "favourites.json", "favourites.json.bad",
        "recent.json", "recent-sessions.json",
        "rdp_known_hosts",
    ];

    /// <summary>
    /// These stay on this PC but were in the settings folder up to 261227.1. Each exe copy also has a
    /// <c>tabs-….json</c>.
    /// </summary>
    internal static readonly string[] OfThisPc = ["tabs.json", "session-windows.json", "window.json"];

    private readonly Func<string> _path;
    private readonly long _most;

    private AppFile(Func<string> path, long most)
    {
        _path = path;
        _most = most;
    }

    /// <summary>
    /// Downloaded updates stay out of a roaming profile, as the exe is 80 MB. A test's <c>SSH_SETTINGS</c> folder has
    /// its own.
    /// </summary>
    internal static string UpdatesFolder => OnThisPc("updates");

    /// <summary>Looked up each time, so a test's variable counts at once.</summary>
    internal string FilePath => _path();

    internal string Name => Path.GetFileName(FilePath);

    /// <summary>Where a file that was not read whole is kept.</summary>
    internal string BadPath => FilePath + ".bad";

    /// <summary>The same rules at another path (a test's file, a backup).</summary>
    internal AppFile At(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new AppFile(() => path, _most);
    }

    private static string? Given(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { } given && !string.IsNullOrWhiteSpace(given) ? given : null;

    private static string Place(string variable, string name) => Given(variable) ?? Path.Combine(AppFolders.Settings, name);

    /// <summary>In this PC's folder, or beside a test's <c>SSH_SETTINGS</c> file.</summary>
    private static string OnThisPc(string name) =>
        Path.Combine(Given("SSH_SETTINGS") is { } settings && Path.GetDirectoryName(settings) is { Length: > 0 } given ? given : AppFolders.Local, name);

    private static string BesideSettings(string name) =>
        Path.Combine(Path.GetDirectoryName(Settings.FilePath) ?? AppContext.BaseDirectory, name);

    /// <summary>Hold from the read to the write (<see cref="SafeFile.Lock"/>). No await inside: the same thread must release it.</summary>
    internal IDisposable Lock(TimeSpan? timeout = null)
    {
        while (true)
        {
            string path = FilePath;
            IDisposable held = SafeFile.Lock(path, timeout);
            if (path == FilePath)
            {
                return held;
            }

            held.Dispose(); // the settings moved during the wait
        }
    }

    /// <summary>Never throws: the read says why a file cannot be reached.</summary>
    internal FileStamp Stamp() => StampOf(Found());

    // One look at the disk, as the file may vanish at any moment.
    private static FileStamp StampOf(FileInfo file) => file.Exists ? new FileStamp(true, file.Length, file.LastWriteTimeUtc) : default;

    /// <summary>The file, or the one its link leads to, as that one changes; the link itself if it cannot be followed.</summary>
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

    /// <summary>When waiting for a file last failed, so that the next reads do not wait again at once.</summary>
    private static readonly ConcurrentDictionary<string, long> s_inVain = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan NoSecondWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// True when it may pass in moments: another program has the file open or is replacing it. A missing folder or
    /// server is not worth a wait.
    /// </summary>
    private static bool MayPass(Exception ex) =>
        ex is UnauthorizedAccessException or FileNotFoundException || (ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33); // sharing, lock violation

    /// <summary>
    /// Waits up to <paramref name="wait"/> for a file held by another program. A file or link that then cannot be read
    /// throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>: it must never look empty or
    /// missing, or a save would write over it.
    /// </summary>
    /// <param name="wait">One second by default, none soon after a wait in vain.</param>
    /// <param name="exact">Every byte in this encoding, a byte order mark too; else UTF-8 or what the mark
    /// says.</param>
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
                FileStamp stamp = StampOf(file); // taken before the text, so a change in between shows
                if (!stamp.Exists)
                {
                    _ = file.Attributes; // throws when nobody can tell whether it exists
                    if (!File.Exists(path))
                    {
                        return default;
                    }

                    // A link to nothing: reading throws.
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
                return default; // gone meanwhile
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

    /// <summary>A larger file counts as damaged.</summary>
    internal bool Fits(string text) => Encoding.UTF8.GetByteCount(text) <= _most;

    /// <summary>Copies to <see cref="BadPath"/> before an overwrite. False without a file or if the copy fails.</summary>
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

            // A copied read-only or hidden mark would block the next copy.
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

    /// <summary>
    /// Whole or not at all (<see cref="SafeFile.WriteAllText"/>). Text too large to read back is refused, keeping the
    /// old file.
    /// </summary>
    internal void Write(string text, Encoding? encoding = null)
    {
        if (!Fits(text))
        {
            throw new IOException($"{Name} would be larger than it can be");
        }

        SafeFile.WriteAllText(FilePath, text, encoding);
    }
}
