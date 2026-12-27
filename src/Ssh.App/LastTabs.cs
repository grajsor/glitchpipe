using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>One tab as <c>tabs.json</c> records it: a saved session's name, or a typed target.</summary>
public sealed record LastTab(string Session, string Target, string Protocol)
{
    /// <summary>
    /// A Duplicate's second shell (PLAN.md 3.6): it reopens on the nearest
    /// earlier tab of the same session, sharing its connection. Written only
    /// when true, so an old or plain entry stays short.
    /// </summary>
    public bool Duplicate { get; init; }

    /// <summary>
    /// How a typed target was connected, as <c>sessions.json</c> writes it
    /// (PLAN.md 3.6); empty is the default. Never a password.
    /// </summary>
    public string Auth { get; init; } = string.Empty;

    /// <summary>The chosen key file; empty is the default keys.</summary>
    public string KeyPath { get; init; } = string.Empty;

    /// <summary>The saved session it goes through; empty connects directly.</summary>
    public string Jump { get; init; } = string.Empty;

    /// <summary>A <see cref="ProxySetting"/> as typed; empty connects directly.</summary>
    public string Proxy { get; init; } = string.Empty;

    /// <summary>An rdp target's switches; null is the defaults, which share the clipboard and the printers.</summary>
    public RdpSettings? Rdp { get; init; }

    /// <summary>The same saved session, or the same target reached the same way.</summary>
    public bool NamesSame(LastTab other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Session, other.Session, StringComparison.OrdinalIgnoreCase) &&
            (Session.Length > 0 || (string.Equals(Target, other.Target, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Protocol, other.Protocol, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Jump, other.Jump, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Proxy, other.Proxy, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Rdp?.Gateway ?? string.Empty, other.Rdp?.Gateway ?? string.Empty, StringComparison.OrdinalIgnoreCase)));
    }

    public static LastTab OfSession(string name) => new(name, string.Empty, "ssh");

    public static LastTab OfTarget(string target, bool rdp) => new(string.Empty, target, rdp ? "rdp" : "ssh");

    /// <summary>
    /// The entry of a tab with no saved session, or null when it could not open
    /// again: a proxy or a host the rule for a session refuses, a proxy with a
    /// password in it included, never reaches a file.
    /// </summary>
    public static LastTab? OfTyped(SavedSession typed)
    {
        ArgumentNullException.ThrowIfNull(typed);
        bool rdp = typed.Protocol == SessionProtocol.Rdp;
        string host = typed.Host.Trim();

        // An empty rdp user is asked for (PLAN.md 3.13); ssh takes the Windows user.
        LastTab tab = OfTarget(SavedSession.TargetOf(rdp ? typed.User.Trim() : typed.EffectiveUser, host, typed.Port), rdp) with
        {
            Auth = rdp || typed.Auth == SavedSessionAuth.Key ? string.Empty : SavedSession.AuthName(typed.Auth),
            KeyPath = typed.KeyPath,
            Jump = typed.Jump,
            Proxy = typed.Proxy,
            Rdp = rdp && typed.Rdp != new RdpSettings() ? typed.Rdp : null,
        };
        if (Opens(tab))
        {
            return tab;
        }

        // A user the rule refuses (`name:password`) is not written but asked for.
        tab = tab with { Target = SavedSession.TargetOf(string.Empty, host, typed.Port) };
        return Opens(tab) ? tab : null;

        // The host too: `me@there` still unsplit in the host field is no host.
        bool Opens(LastTab entry) => entry.ToSession([], out _) is { } session && session.Host == host;
    }

    /// <summary>
    /// The unnamed session a typed entry connects with, or null and the reason.
    /// It passes the store's own rule for a session, so an edited or imported
    /// entry brings in no more than <c>sessions.json</c> could.
    /// </summary>
    public SavedSession? ToSession(IReadOnlyList<SavedSession> saved, out string error)
    {
        bool rdp = Protocol == "rdp";
        SavedSessionAuth auth = rdp ? SavedSessionAuth.Password : SavedSessionAuth.Key;
        if (!rdp && Auth.Length > 0)
        {
            // A name that is none of them is refused below, by the rule.
            auth = Enum.GetValues<SavedSessionAuth>()
                .Where(value => string.Equals(SavedSession.AuthName(value), Auth, StringComparison.OrdinalIgnoreCase))
                .DefaultIfEmpty((SavedSessionAuth)(-1))
                .First();
        }

        // `@host`: no user was recorded, so it is asked for.
        bool asks = Target.LastIndexOf('@') == 0;
        string user;
        string host;
        int port;
        try
        {
            (user, host, port) = Ssh.App.Session.ParseTarget(asks ? "user" + Target : Target);
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            error = ex.Message;
            return null;
        }

        SavedSession session = new SavedSession
        {
            // The rule wants a name, and not the jump host's.
            Name = string.Equals(Jump.Trim(), "tab", StringComparison.OrdinalIgnoreCase) ? "typed tab" : "tab",
            Host = host,
            Port = port,
            User = asks ? string.Empty : user,
            AskUser = asks,
            Protocol = rdp ? SessionProtocol.Rdp : SessionProtocol.Ssh,
            Auth = auth,
            KeyPath = KeyPath,
            Jump = Jump,
            Proxy = Proxy,
            Rdp = rdp && Rdp is { } switches ? switches : new RdpSettings(),
        }.Normalized();
        return SavedSession.TryValidate(session, saved, out error) ? session with { Name = string.Empty } : null;
    }

    /// <summary>The built-in local tab (PLAN.md 3.15): its program comes from settings, so it records nothing else.</summary>
    public static LastTab OfLocal() => new(string.Empty, string.Empty, "local");

    /// <summary>
    /// An entry that names nothing: it keeps its place so the layout's indexes
    /// still name the tabs they were written for (vetting C-4).
    /// </summary>
    public static LastTab Missing { get; } = new(string.Empty, string.Empty, string.Empty);
}

/// <summary>
/// One window's tabs in <c>tabs.json</c>: every terminal tab in reading order,
/// its layout and the tab that had the keyboard (PLAN.md 3.6).
/// </summary>
public sealed record LastTabsFile(IReadOnlyList<LastTab> Tabs, LayoutRecord? Layout, int? Keyboard)
{
    public static LastTabsFile Empty { get; } = new([], null, null);
}

/// <summary>One recorded window (PLAN.md 7.2): its tabs and its own placement, when it has one.</summary>
public sealed record LastWindow(LastTabsFile Tabs, WindowPlacement? Placement);

/// <summary>
/// <c>tabs.json</c> version 3 (PLAN.md 3.6, 7.2): every window in open order,
/// with its placement and last-active index. The top-level tabs/layout/keyboard
/// are the first window's copy for older builds.
/// </summary>
public sealed record LastWindowsFile(IReadOnlyList<LastWindow> Windows, int Active)
{
    public static LastWindowsFile Empty { get; } = new([], 0);

    /// <summary>The exe that wrote it; null from an older version.</summary>
    public string? Exe { get; init; }

    /// <summary>The PC it ran on: the settings folder may travel with a roaming profile.</summary>
    public string? Pc { get; init; }

    /// <summary>Whether a tab of a saved session is in it, which only the saved sessions can open.</summary>
    public bool NamesSessions => Windows.Any(window => window.Tabs.Tabs.Any(tab => tab.Session.Length > 0));

    /// <summary>Without the tabs that are open already, one entry for each; the others keep their places.</summary>
    public LastWindowsFile Without(IEnumerable<LastTab> open)
    {
        List<LastTab> gone = [.. open];
        return this with
        {
            Windows = [.. Windows.Select(window => window with
            {
                Tabs = window.Tabs with { Tabs = [.. window.Tabs.Tabs.Select(Left)] },
            })],
        };

        LastTab Left(LastTab tab)
        {
            int at = tab == LastTab.Missing ? -1 : gone.FindIndex(tab.NamesSame);
            if (at < 0)
            {
                return tab;
            }

            gone.RemoveAt(at);
            return LastTab.Missing;
        }
    }
}

/// <summary>
/// The windows, their tabs, layout and keyboard tab in <c>tabs.json</c> beside
/// settings.json and in this exe's own record (PLAN.md 3.6, 7.2). A file tab is not recorded.
/// </summary>
public static class LastTabs
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly object PendingLock = new();
    private static LastWindowsFile? _pending;
    private static Task? _writer;

    public static string FilePath =>
        Path.Combine(Path.GetDirectoryName(AppSettings.FilePath) ?? AppContext.BaseDirectory, "tabs.json");

    /// <summary>This exe's own record: another copy of the app, a test build say, writes <see cref="FilePath"/> too, but never this one.</summary>
    private static string OwnPath =>
        Path.Combine(Path.GetDirectoryName(FilePath)!, $"tabs-{SingleInstance.ThisExe}.json");

    /// <summary>
    /// The recorded windows: this exe's own record, or <c>tabs.json</c> when there is no own one to read, or when it is newer
    /// and not another copy's. It then holds the same, or what only it got: an older version, which names no exe, writes no
    /// other, and the own one may have been held. Missing or unreadable files are nothing.
    /// </summary>
    public static LastWindowsFile ReadAll()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        (LastWindowsFile own, DateTime ownWritten) = Read(OwnPath, watch);
        (LastWindowsFile shared, DateTime sharedWritten) = Read(FilePath, watch);
        bool ours = shared.Exe is null || string.Equals(shared.Exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
        return own.Windows.Count == 0 || (shared.Windows.Count > 0 && ours && sharedWritten > ownWritten) ? shared : own;
    }

    private static (LastWindowsFile File, DateTime Written) Read(string path, System.Diagnostics.Stopwatch watch)
    {
        while (true)
        {
            try
            {
                // Far more than the app writes: a hundred typed remote desktops take 64 KB.
                return File.Exists(path) && new FileInfo(path).Length <= 1024 * 1024
                    ? (Parse(File.ReadAllText(path)), File.GetLastWriteTimeUtc(SafeFile.BehindLink(new FileInfo(path))))
                    : (LastWindowsFile.Empty, default);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && watch.Elapsed < SafeFile.HeldFileWait)
            {
                // A backup or a virus scanner has it for a moment.
                Thread.Sleep(50);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return (LastWindowsFile.Empty, default);
            }
        }
    }

    /// <summary>
    /// Moves the own records of copies that are gone to the Recycle Bin once they were not written for <paramref name="age"/>.
    /// Never throws: the start schedules it off the caller's thread.
    /// </summary>
    public static void RemoveGone(TimeSpan age)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow - age;
            foreach (string path in Directory.EnumerateFiles(Path.GetDirectoryName(FilePath)!, "tabs-exe-*.json"))
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff && IsGone(Read(path, System.Diagnostics.Stopwatch.StartNew()).File))
                {
                    RecycleBin.SendAsync(path, IntPtr.Zero).GetAwaiter().GetResult();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The next start tries again.
        }
    }

    /// <summary>
    /// Whether the exe that wrote it is gone for good. Only a fixed drive of this PC can tell: a stick or a share may be away,
    /// or its letter another one's by now.
    /// </summary>
    private static bool IsGone(LastWindowsFile record) =>
        record.Exe is { } exe && record.Pc == Environment.MachineName && !File.Exists(exe) &&
        Path.GetPathRoot(exe) is [_, ':', '\\'] and var root && new DriveInfo(root) is { DriveType: DriveType.Fixed, IsReady: true };

    /// <summary>The entries as a record, dropping ones with no session or target (shared with layouts.json).</summary>
    internal static LastTabsFile FromEntries(IReadOnlyList<TabEntry>? entries, LayoutRecord? layout, int? keyboard)
    {
        List<LastTab> tabs = [];
        foreach (TabEntry? entry in entries ?? [])
        {
            if (entry is null)
            {
                tabs.Add(LastTab.Missing);
                continue;
            }

            string? session = entry.Session?.Trim();
            string? target = entry.Target?.Trim();
            if (session is { Length: > 0 })
            {
                tabs.Add(LastTab.OfSession(session) with { Duplicate = entry.Duplicate == true });
            }
            else if (string.Equals(entry.Protocol, "local", StringComparison.OrdinalIgnoreCase))
            {
                // An older entry may carry a command line; the program now comes from settings.
                tabs.Add(LastTab.OfLocal() with { Duplicate = entry.Duplicate == true });
            }
            else if (target is { Length: > 0 })
            {
                // An older build wrote the user as typed, `name:password`
                // included, and put the Windows user before a target it had not
                // split (`me@you@host`): the user is asked for instead.
                bool isRdp = string.Equals(entry.Protocol, "rdp", StringComparison.OrdinalIgnoreCase);
                int at = target.LastIndexOf('@');
                if (at > 0 && target.IndexOf('[', 0, at) < 0 &&
                    (target.IndexOf(':', 0, at) >= 0 || (!isRdp && target.IndexOf('@', 0, at) >= 0)))
                {
                    target = target[at..];
                }

                RdpSettings? switches;
                try
                {
                    switches = entry.Rdp?.Deserialize<SavedSessionStore.RdpJson>(SavedSessionStore.JsonOptions) is { } rdp ? SavedSessionStore.RdpOf(rdp) : null;
                }
                catch (JsonException)
                {
                    // Never the defaults, which share the clipboard; and never the whole file.
                    tabs.Add(LastTab.Missing);
                    continue;
                }

                tabs.Add(LastTab.OfTarget(target, isRdp) with
                {
                    Duplicate = entry.Duplicate == true,
                    Auth = entry.Auth?.Trim() ?? string.Empty,
                    KeyPath = entry.KeyPath?.Trim() ?? string.Empty,
                    Jump = entry.Jump?.Trim() ?? string.Empty,
                    Proxy = entry.Proxy?.Trim() ?? string.Empty,
                    Rdp = switches,
                });
            }
            else
            {
                // Its place is kept: dropping it would shift every later index
                // the layout names (vetting C-4).
                tabs.Add(LastTab.Missing);
            }
        }

        return new LastTabsFile(tabs, layout, keyboard);
    }

    /// <summary>The record's tabs as entries, each session or target once (shared with layouts.json).</summary>
    internal static List<TabEntry> ToEntries(IReadOnlyList<LastTab> tabs)
    {
        return
        [
            .. tabs.Select(tab => tab.Session.Length > 0
                ? new TabEntry { Session = tab.Session, Duplicate = tab.Duplicate ? true : null }
                : new TabEntry
                {
                    // A local tab is { "protocol": "local" } only.
                    Target = tab.Protocol == "local" && tab.Target.Length == 0 ? null : tab.Target,
                    Protocol = tab.Protocol,
                    Duplicate = tab.Duplicate ? true : null,
                    Auth = OrNull(tab.Auth),
                    KeyPath = OrNull(tab.KeyPath),
                    Jump = OrNull(tab.Jump),
                    Proxy = OrNull(tab.Proxy),
                    Rdp = tab.Rdp is { } rdp
                        ? JsonSerializer.SerializeToElement(SavedSessionStore.RdpJsonOf(rdp), SavedSessionStore.JsonOptions)
                        : null,
                }),
        ];

        // Only what is not the default is written.
        static string? OrNull(string value) => value.Length > 0 ? value : null;
    }

    /// <summary>The JSON text: version 3, every window, the first window copied to the version 2 fields.</summary>
    internal static string Serialize(LastWindowsFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        LastTabsFile first = file.Windows.Count > 0 ? file.Windows[0].Tabs : LastTabsFile.Empty;
        var written = new WindowsFile
        {
            Version = 3,
            Tabs = ToEntries(first.Tabs),
            Layout = first.Layout,
            Keyboard = first.Keyboard,
            Windows =
            [
                .. file.Windows.Select(window => new WindowFile
                {
                    Left = window.Placement?.Left,
                    Top = window.Placement?.Top,
                    Width = window.Placement?.Width,
                    Height = window.Placement?.Height,
                    Maximized = window.Placement?.Maximized,
                    Tabs = ToEntries(window.Tabs.Tabs),
                    Layout = window.Tabs.Layout,
                    Keyboard = window.Tabs.Keyboard,
                }),
            ],
            Active = file.Active,
            Exe = Environment.ProcessPath,
            Pc = Environment.MachineName,
        };
        return JsonSerializer.Serialize(written, Options);
    }

    /// <summary>The file's windows; bad JSON and missing files are nothing (PLAN.md 7.2).</summary>
    internal static LastWindowsFile Parse(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<WindowsFile>(json, Options) is not { } file)
            {
                return LastWindowsFile.Empty;
            }

            if (file.Version >= 3 && file.Windows is { Count: > 0 })
            {
                List<LastWindow> windows = [];
                foreach (WindowFile? window in file.Windows)
                {
                    // A null window is skipped, not a start that ends the app (review F075).
                    if (window is null)
                    {
                        continue;
                    }

                    LastTabsFile tabs = FromEntries(window.Tabs, window.Layout, window.Keyboard);
                    WindowPlacement? placement = window.Left is double left &&
                        window.Top is double top &&
                        window.Width is double width &&
                        window.Height is double height &&
                        width > 0 &&
                        height > 0
                        ? new WindowPlacement(left, top, width, height, window.Maximized ?? false)
                        : null;
                    windows.Add(new LastWindow(tabs, placement));
                }

                if (windows.Count == 0)
                {
                    return LastWindowsFile.Empty;
                }

                int active = file.Active >= 0 && file.Active < windows.Count ? file.Active : 0;
                return new LastWindowsFile(windows, active) { Exe = file.Exe, Pc = file.Pc };
            }

            // Version 1 had no layout: one strip, the last tab in front.
            LastTabsFile old = file.Version >= 2
                ? FromEntries(file.Tabs, file.Layout, file.Keyboard)
                : FromEntries(file.Tabs, null, null);
            return new LastWindowsFile([new LastWindow(old, null)], 0);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return LastWindowsFile.Empty;
        }
    }

    /// <summary>
    /// Writes every window's record, the own one first: a shared one that is newer then never holds an older list. A write
    /// failure never breaks the app.
    /// </summary>
    public static void Write(LastWindowsFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        string text = Serialize(file);
        foreach (string path in (string[])[OwnPath, FilePath])
        {
            try
            {
                SafeFile.WriteAllText(path, text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Writes the tabs on a background task, latest list wins: a list replaced
    /// before its write began is never written. The UI thread does not wait
    /// (about 15 ms per tab change, 2026-12-10); exit and a crash flush with
    /// <see cref="Flush"/>.
    /// </summary>
    public static void WriteLater(LastWindowsFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        lock (PendingLock)
        {
            _pending = file;
            _writer ??= Task.Run(WritePending);
        }
    }

    /// <summary>
    /// Waits for the writer, then writes any list still pending, on the calling
    /// thread: the window's close and a crash must not lose the last tabs.
    /// </summary>
    public static void Flush()
    {
        // The newest list is taken first, so the running write (an older list)
        // finishes before it and the newest is always written last.
        Task? writer;
        LastWindowsFile? pending;
        lock (PendingLock)
        {
            writer = _writer;
            pending = _pending;
            _pending = null;
        }

        if (writer is not null)
        {
            try
            {
                writer.Wait();
            }
            catch (AggregateException)
            {
                // A failed write never breaks the app; the newest list is written below.
            }
        }

        if (pending is not null)
        {
            Write(pending);
        }
    }

    private static void WritePending()
    {
        while (true)
        {
            LastWindowsFile? next;
            lock (PendingLock)
            {
                next = _pending;
                _pending = null;
                if (next is null)
                {
                    _writer = null;
                    return;
                }
            }

            Write(next);
        }
    }

    internal sealed class WindowsFile
    {
        public int Version { get; init; } = 3;

        public List<TabEntry>? Tabs { get; init; }

        public LayoutRecord? Layout { get; init; }

        public int? Keyboard { get; init; }

        public List<WindowFile>? Windows { get; init; }

        public int Active { get; init; }

        public string? Exe { get; init; }

        public string? Pc { get; init; }
    }

    internal sealed class WindowFile
    {
        public double? Left { get; init; }

        public double? Top { get; init; }

        public double? Width { get; init; }

        public double? Height { get; init; }

        public bool? Maximized { get; init; }

        public List<TabEntry>? Tabs { get; init; }

        public LayoutRecord? Layout { get; init; }

        public int? Keyboard { get; init; }
    }

    internal sealed class TabEntry
    {
        public string? Session { get; init; }

        public string? Target { get; init; }

        public string? Protocol { get; init; }

        public bool? Duplicate { get; init; }

        public string? Auth { get; init; }

        public string? KeyPath { get; init; }

        public string? Jump { get; init; }

        public string? Proxy { get; init; }

        /// <summary>As <c>sessions.json</c> writes it, by that file's own rules for the names in it.</summary>
        public JsonElement? Rdp { get; init; }
    }
}
