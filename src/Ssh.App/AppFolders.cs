using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Ssh.App;

/// <summary>Settings are beside the exe, or in the folder that roams to other PCs.</summary>
internal enum SettingsPlace
{
    BesideExe,
    Roaming,
}

/// <summary>Which settings win when the target place already has some.</summary>
internal enum KeepSettings
{
    Mine,
    Others,
}

/// <summary>
/// The settings in one place. <see cref="DateTime.MinValue"/>: nothing saved there yet. Null Sessions: they cannot be
/// read.
/// </summary>
internal sealed record FoundSettings(DateTime ChangedUtc, int? Sessions);

/// <summary>What the choice of folders depends on, so that tests can make them up.</summary>
/// <param name="ExeFolder">Null when Windows does not say.</param>
/// <param name="Local">This PC's folder when not beside the exe.</param>
/// <param name="OldRoaming">The settings folder up to 261227.1.</param>
/// <param name="OldLocal">The folder of this PC up to 261227.1.</param>
/// <param name="Temporary">Folders that get emptied; an exe opened inside a zip runs in one.</param>
internal sealed record AppRoots(string? ExeFolder, string Roaming, string Local, string OldRoaming, string OldLocal, params string[] Temporary)
{
    internal const string Name = "GlitchPipe";

    internal string? Beside => ExeFolder is null ? null : Path.Combine(ExeFolder, Name);

    /// <summary>A trial's <c>SSH_FOLDERS</c> replaces %APPDATA% and %LOCALAPPDATA%, leaving the real ones alone.</summary>
    internal static AppRoots OfThisPc()
    {
        string? given = Environment.GetEnvironmentVariable("SSH_FOLDERS") is { } set && !string.IsNullOrWhiteSpace(set) ? Path.GetFullPath(set) : null;
        string roaming = given is null ? KnownFolder(Environment.SpecialFolder.ApplicationData) : Path.Combine(given, "Roaming");
        string local = given is null ? KnownFolder(Environment.SpecialFolder.LocalApplicationData) : Path.Combine(given, "Local");

        // Not AppContext.BaseDirectory: the single-file exe unpacks elsewhere.
        return new AppRoots(
            Path.GetDirectoryName(BehindLink(Environment.ProcessPath)),
            Path.Combine(roaming, Name),
            Path.Combine(local, Name),
            Path.Combine(roaming, "ssh"),
            Path.Combine(local, "ssh"),
            [Path.Combine(local, "Temp"), .. given is null ? [Path.GetTempPath()] : Array.Empty<string>()]);
    }

    /// <summary>
    /// Windows gives no answer for an away folder. Its place is then used all the same, or a path that can never be
    /// read: with an empty path the settings would be looked for in the current folder, and none found.
    /// </summary>
    private static string KnownFolder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder) is { Length: > 0 } there ? there
        : Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } place ? place
        : NoFolder;

    internal const string NoFolder = @"C:\<unknown>";

    /// <summary>An exe started through a link counts as in its real folder.</summary>
    private static string? BehindLink(string? exe)
    {
        try
        {
            return exe is null ? null : File.ResolveLinkTarget(exe, returnFinalTarget: true)?.FullName ?? exe;
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            return exe;
        }
    }
}

/// <summary>
/// PLAN.md 4.7: the settings (beside the exe or in %APPDATA%, never both for one copy) and this PC's folder.
/// <see cref="AppFile"/> asks here.
/// </summary>
internal static class AppFolders
{
    private static readonly AppRoots s_ofThisPc = AppRoots.OfThisPc();

    /// <summary>Null before the choice, and when a variable says where the settings are.</summary>
    private static AppRoots? s_roots;

    /// <summary>Settings, sessions, layouts, favourites, recent lists, RDP certificates.</summary>
    internal static string Settings { get; private set; } = s_ofThisPc.Roaming;

    /// <summary>Updates, server file copies, crash reports, window places, last tabs.</summary>
    internal static string Local { get; private set; } = s_ofThisPc.Local;

    internal static SettingsPlace Place { get; private set; } = SettingsPlace.Roaming;

    /// <summary>
    /// Why settings cannot be saved beside the exe, as Settings words it; else null. Settings there are still read when
    /// %APPDATA% has none.
    /// </summary>
    internal static string? WhyNotBesideExe { get; private set; }

    /// <summary>Another user's folder or file beside the exe, left unused; the start tells of it.</summary>
    internal static string? OfAnotherUser { get; private set; }

    /// <summary>
    /// At the start, before any file is read; also takes over an older version's. With both test variables nothing is
    /// looked at, with one nothing is changed.
    /// </summary>
    internal static void Choose()
    {
        bool settings = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSH_SETTINGS"));
        bool sessions = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSH_SESSIONS"));
        if (settings != sessions)
        {
            (Settings, Place) = Find(s_ofThisPc, NotOurs(s_ofThisPc) is null, besideForNew: false);
        }
        else if (!settings)
        {
            Choose(s_ofThisPc);
        }
    }

    /// <summary>With other roots.</summary>
    internal static void Choose(AppRoots roots)
    {
        s_roots = roots;
        string? foreign = NotOurs(roots);
        bool readOnly = false;
        string? why = foreign ?? NotWritable(roots, out readOnly);
        OfAnotherUser = foreign is not null && roots.Beside is { } beside && OthersIn(beside) is { } others && Look(beside) is Held.Sessions or Held.Unknown ? others : null;
        Local = why is null ? roots.Beside! : roots.Local;
        using (IDisposable? turn = TryTurn(roots, TimeSpan.FromSeconds(30)))
        {
            // A turn held this long means files are being moved: they are looked for anyway, but left as they are.
            string? moved = turn is null ? null : SettingsMove.Settle(roots);
            (string folder, SettingsPlace place) = moved is null
                ? Find(roots, foreign is null, besideForNew: why is null, readOnly)
                : (moved, Same(moved, roots.Beside) ? SettingsPlace.BesideExe : SettingsPlace.Roaming);
            if (turn is not null && place == SettingsPlace.Roaming)
            {
                folder = OldFolders.TakeOver(roots, folder);
            }

            Use(folder, place);
            WhyNotBesideExe = why;
            HoldInUse();
        }

        OldFolders.TakeLocal(roots);
    }

    /// <summary>The settings already in the target place; null when there are none.</summary>
    internal static FoundSettings? FoundIn(SettingsPlace place)
    {
        if (s_roots is not { } roots)
        {
            return null;
        }

        using IDisposable? turn = TryTurn(roots, SafeFile.DefaultLockTimeout);
        if (turn is not null)
        {
            _ = SettingsMove.Settle(roots); // or settings that a failed move left aside would be missed
        }

        return HomeOf(roots, place) is { } folder && Look(folder) is Held.Sessions or Held.Other ? Describe(folder) : null;
    }

    internal static FoundSettings InUse() => Describe(Path.GetDirectoryName(AppFile.Sessions.FilePath) ?? Settings);

    /// <summary>
    /// Moves the settings or takes over those there; the caller reads them anew. Null when done, else why not, with
    /// nothing changed.
    /// </summary>
    internal static string? MoveTo(SettingsPlace place, KeepSettings keep)
    {
        if (s_roots is not { } roots)
        {
            return "SSH_SETTINGS or SSH_SESSIONS says where the settings are";
        }

        if (place == Place)
        {
            return null;
        }

        SessionView.FinishForwardWrites();
        try
        {
            using IDisposable turn = Turn(roots, SafeFile.DefaultLockTimeout);
            bool leave = false;
            WhyNotBesideExe = NotOurs(roots) ?? NotWritable(roots, out leave);
            if (place == SettingsPlace.BesideExe && WhyNotBesideExe is { } why)
            {
                return why;
            }

            LetGo();
            try
            {
                string home = HomeOf(roots, place)!;
                if (OldFolders.IsOldVersionRunning(roots) || (!leave && IsUsed(Settings)) || IsUsed(home))
                {
                    return "close the other GlitchPipe first";
                }

                SettingsPlace was = Place;
                string to = Same(home, roots.OldRoaming) ? OldFolders.TakeOver(roots, home) : home;
                SettingsMove.Start(roots, Settings, to, keep, leave, folder => Use(folder, Same(folder, to) ? place : was));
                return null;
            }
            finally
            {
                HoldInUse();
            }
        }
        catch (Exception ex) when (IsFault(ex))
        {
            return $"nothing was moved · {ex.Message}";
        }
    }

    /// <summary>Undoes <see cref="Choose()"/> after a test with made-up folders.</summary>
    internal static void ResetForTests()
    {
        LetGo();
        s_roots = null;
        (Settings, Local, Place) = (s_ofThisPc.Roaming, s_ofThisPc.Local, SettingsPlace.Roaming);
        WhyNotBesideExe = OfAnotherUser = null;
    }

    private static void Use(string folder, SettingsPlace place) => (Settings, Place) = (folder, place);

    internal enum Held
    {
        Nothing,

        /// <summary>Lists only, no sessions or settings.</summary>
        Other,
        Sessions,

        /// <summary>There but unreadable, or unknown whether there: never the same as nothing.</summary>
        Unknown,
    }

    /// <summary>A half-done move into or out of the folder (<see cref="SettingsMove"/>) counts as nothing.</summary>
    internal static Held Look(string folder)
    {
        try
        {
            if (!File.GetAttributes(folder).HasFlag(FileAttributes.Directory))
            {
                return Held.Nothing;
            }

            // File.Exists would also say no for an away folder.
            var names = new HashSet<string>(Directory.EnumerateFileSystemEntries(folder).Select(path => Path.GetFileName(path)), StringComparer.OrdinalIgnoreCase);
            if (SettingsMove.IsHalf(folder, names))
            {
                return Held.Nothing;
            }

            return names.Contains("sessions.json") || names.Contains("settings.json") || names.Contains("sessions.json.bak") ? Held.Sessions
                : AppFile.InSettingsFolder.Any(names.Contains) ? Held.Other
                : Held.Nothing;
        }
        catch (FileNotFoundException)
        {
            return Held.Nothing; // its parent exists
        }
        catch (Exception ex) when (IsFault(ex))
        {
            return Held.Unknown;
        }
    }

    /// <summary>First place with sessions or settings, or unreadable; then lists only; then, for a new user, beside the exe.</summary>
    /// <param name="besideReadOnly">Nothing can be saved beside the exe, so the user's sessions and settings elsewhere
    /// come first, and lists beside it do not count.</param>
    private static (string Folder, SettingsPlace Place) Find(AppRoots roots, bool besideToo, bool besideForNew, bool besideReadOnly = false)
    {
        List<(string Folder, SettingsPlace Place, Held Held)> places = [];
        if (besideToo)
        {
            places.Add((roots.Beside!, SettingsPlace.BesideExe, Look(roots.Beside!)));
        }

        places.Add((roots.Roaming, SettingsPlace.Roaming, Look(roots.Roaming)));
        if (!OldFolders.IsLink(roots))
        {
            places.Add((roots.OldRoaming, SettingsPlace.Roaming, Look(roots.OldRoaming)));
        }

        // Settings alone beside the exe do not hide sessions in %APPDATA%: a copy that missed the move saved them.
        if (besideToo && places[0].Held == Held.Sessions && !HasSessions(places[0].Folder) && !IsCarried(places[0].Folder) &&
            places.Find(found => found.Place == SettingsPlace.Roaming && found.Held == Held.Sessions && HasSessions(found.Folder)) is { Folder: not null } sessions)
        {
            return (sessions.Folder, sessions.Place);
        }

        if (besideReadOnly && besideToo && places[0] is { Held: not Held.Unknown } beside)
        {
            places.RemoveAt(0);
            if (beside.Held == Held.Sessions && !places.Exists(found => found.Held is Held.Sessions or Held.Unknown))
            {
                return (beside.Folder, beside.Place);
            }
        }

        foreach ((string folder, SettingsPlace place, Held held) in places.OrderByDescending(found => found.Held is Held.Sessions or Held.Unknown))
        {
            if (held != Held.Nothing)
            {
                return (folder, place);
            }
        }

        return besideForNew ? (roots.Beside!, SettingsPlace.BesideExe) : (roots.Roaming, SettingsPlace.Roaming);
    }

    private static bool HasSessions(string folder) => File.Exists(Path.Combine(folder, "sessions.json")) || File.Exists(Path.Combine(folder, "sessions.json.bak"));

    /// <summary>A stick carries its settings to every PC.</summary>
    private static bool IsCarried(string folder) => DriveOf(folder)?.DriveType is DriveType.Removable or DriveType.CDRom or DriveType.Ram;

    /// <summary>For %APPDATA%: the old folder while it holds the settings and the new one none.</summary>
    private static string? HomeOf(AppRoots roots, SettingsPlace place) =>
        place == SettingsPlace.BesideExe ? (NotOurs(roots) is null ? roots.Beside : null)
        : !OldFolders.IsLink(roots) && Look(roots.OldRoaming) is var old && old != Held.Nothing &&
            Look(roots.Roaming) is var now && (now == Held.Nothing || (now == Held.Other && old != Held.Other)) ? roots.OldRoaming
        : roots.Roaming;

    /// <summary>
    /// Why not to look beside the exe; null if fine. Settings can name a program to run, so another user's are refused.
    /// A stick's owner is not checked: it would be a user of the PC that filled it.
    /// </summary>
    internal static string? NotOurs(AppRoots roots) =>
        roots.Beside is not { } beside ? "the app does not know where its exe is"
        : Same(beside, roots.Roaming) || Same(beside, roots.OldRoaming) ? "the exe is in %APPDATA% itself"
        : roots.Temporary.Any(folder => IsIn(beside, folder)) ? $"the exe is in a folder for temporary files, {roots.ExeFolder}"
        : OthersIn(beside) is not { } others ? null
        : Same(others, beside) ? $"the folder beside the exe is another user's, {beside}"
        : $"a file in the folder beside the exe is another user's, {others}";

    /// <summary>The folder, or a settings file in it, that is another user's; null if none.</summary>
    private static string? OthersIn(string folder)
    {
        try
        {
            // Others may add files, so check each.
            return !Directory.Exists(folder) ? null
                : IsForeign(folder) ? folder
                : Directory.EnumerateFiles(folder).FirstOrDefault(path => SettingsMove.IsOfTheSettings(Path.GetFileName(path)) && IsForeign(path));
        }
        catch (Exception ex) when (IsFault(ex))
        {
            return null; // the look reports it
        }
    }

    /// <summary>Makes the folder and tries a write, as only that is sure.</summary>
    /// <param name="readOnly">True when the next start will be refused too; false on a stick or for a passing
    /// fault.</param>
    private static string? NotWritable(AppRoots roots, out bool readOnly)
    {
        readOnly = false;
        string beside = roots.Beside!;
        bool made = !Directory.Exists(beside);
        try
        {
            if (made)
            {
                MakeOwn(beside);
            }

            // The folder just made is checked too: a server may give it an owner that later starts reject.
            if (!made || !IsForeign(beside))
            {
                string path = Path.Combine(beside, $".{Guid.NewGuid():N}.tmp");
                using var tried = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                if (!IsForeign(path))
                {
                    return null;
                }
            }
        }
        catch (Exception ex) when (IsFault(ex))
        {
            readOnly = (ex is UnauthorizedAccessException || (ex.HResult & 0xFFFF) == 19) && !IsCarried(beside); // 19: write-protected
        }

        if (made)
        {
            DeleteIfEmpty(beside);
        }

        return $"the app may not write beside its exe, {roots.ExeFolder}";
    }

    /// <summary>
    /// With a user folder's own rights, as it holds server files, sessions and certificates, and a folder like C:\Tools
    /// is open to all users. None on a stick (read on other PCs) or a server (its administrators' matter).
    /// </summary>
    private static void MakeOwn(string folder)
    {
        if (DriveOf(folder) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS" or "ReFS" })
        {
            _ = Directory.CreateDirectory(folder);
            return;
        }

        using var user = WindowsIdentity.GetCurrent();
        var rights = new DirectorySecurity();
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (SecurityIdentifier who in new[] { user.User!, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null) })
        {
            rights.AddAccessRule(new FileSystemAccessRule(
                who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        new DirectoryInfo(folder).Create(rights);
    }

    /// <summary>Null for a server path without a letter.</summary>
    private static DriveInfo? DriveOf(string path) => Path.GetPathRoot(Path.GetFullPath(path)) is [_, ':', ..] and var root ? new DriveInfo(root) : null;

    private static bool IsForeign(string path)
    {
        try
        {
            if (IsCarried(path) || DriveOf(path) is { DriveType: DriveType.Fixed, DriveFormat: not ("NTFS" or "ReFS") }) // it knows no owners
            {
                return false;
            }

            using var user = WindowsIdentity.GetCurrent();
            FileSystemSecurity security = Directory.Exists(path)
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
            return security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
                !(owner == user.User || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        }
        catch (IOException)
        {
            return false; // away for a moment
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return true; // not even allowed to see the owner, so not ours
        }
    }

    private static FoundSettings Describe(string folder)
    {
        DateTime[] changed = [.. TimesOf(["sessions.json", "settings.json"])];
        if (changed.Length == 0)
        {
            changed = [.. TimesOf(AppFile.InSettingsFolder)];
        }

        SavedSessionLoadResult sessions = new SavedSessionStore(Path.Combine(folder, "sessions.json")).Load();
        return new FoundSettings(changed.DefaultIfEmpty(DateTime.MinValue).Max(), sessions.Error is null ? sessions.Sessions.Count : null);

        IEnumerable<DateTime> TimesOf(IEnumerable<string> names) =>
            names.Select(name => new FileInfo(Path.Combine(folder, name))).Where(file => file.Exists).Select(file => file.LastWriteTimeUtc);
    }

    // One copy at a time looks for folders or moves files.
    private static IDisposable Turn(AppRoots roots, TimeSpan wait) => SafeFile.Lock(roots.OldRoaming, wait);

    private static IDisposable? TryTurn(AppRoots roots, TimeSpan wait)
    {
        try
        {
            return Turn(roots, wait);
        }
        catch (Exception ex) when (IsFault(ex))
        {
            return null;
        }
    }

    /// <summary>Exists while this copy uses its settings folder; a move looks for it.</summary>
    private static EventWaitHandle? s_inUse;

    private static void HoldInUse()
    {
        LetGo();
        try
        {
            s_inUse = new EventWaitHandle(false, EventResetMode.ManualReset, InUseName(Settings));
        }
        catch (Exception ex) when (IsFault(ex) || ex is WaitHandleCannotBeOpenedException)
        {
            // Another's event that this copy may not open.
        }
    }

    private static void LetGo()
    {
        s_inUse?.Dispose();
        s_inUse = null;
    }

    /// <summary>Whether another copy uses this folder's settings; this one must have let go of its own first.</summary>
    internal static bool IsUsed(string folder)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(InUseName(folder), out EventWaitHandle? found))
            {
                found.Dispose();
                return true;
            }

            return false;
        }
        catch (Exception ex) when (IsFault(ex))
        {
            return true; // held by a copy that runs as an administrator
        }
    }

    // Global, to see this user's other logins too.
    private static string InUseName(string folder) =>
        $@"Global\glitchpipe-settings-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AsBefore(Full(folder)).ToLowerInvariant())), 0, 8)}";

    /// <summary>
    /// The path up to 261227.1. Older versions reach the file through the link and lock that path
    /// (<see cref="SafeFile.Lock"/>).
    /// </summary>
    internal static string AsBefore(string path)
    {
        AppRoots roots = s_roots ?? s_ofThisPc;
        return Same(path, roots.Roaming) ? roots.OldRoaming
            : IsIn(path, roots.Roaming) ? Path.Combine(roots.OldRoaming, Path.GetRelativePath(roots.Roaming, path))
            : path;
    }

    /// <summary>Locks all the files or none.</summary>
    internal static IDisposable LockAll(IEnumerable<string> paths, TimeSpan wait)
    {
        var held = new Locks();
        try
        {
            foreach (string path in paths)
            {
                held.Push(SafeFile.Lock(path, wait));
            }

            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    private sealed class Locks : Stack<IDisposable>, IDisposable
    {
        public void Dispose()
        {
            while (TryPop(out IDisposable? held))
            {
                held.Dispose();
            }
        }
    }

    /// <summary>A new folder for what gives way at <paramref name="place"/>, as nothing the user made is deleted.</summary>
    internal static string NewFolderBefore(string place)
    {
        string name = Path.Combine(
            Path.GetDirectoryName(Full(place))!,
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{AppRoots.Name} before {DateTime.Now:yyyy-MM-dd}"));
        string free = name;
        for (int number = 2; Path.Exists(free); number++)
        {
            free = $"{name} {number}";
        }

        return free;
    }

    /// <summary>A link is kept: Windows would delete it whatever is behind it.</summary>
    internal static void DeleteIfEmpty(string folder)
    {
        try
        {
            if (new DirectoryInfo(folder).LinkTarget is null)
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (IsFault(ex))
        {
            // Not empty.
        }
    }

    /// <summary>What disks, servers and Windows' rights can throw.</summary>
    internal static bool IsFault(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException or NotSupportedException;

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool Same(string? one, string? other) =>
        one is not null && other is not null && string.Equals(Full(one), Full(other), StringComparison.OrdinalIgnoreCase);

    private static bool IsIn(string path, string folder) =>
        folder.Length > 0 && Full(path).StartsWith(Path.TrimEndingDirectorySeparator(Full(folder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
