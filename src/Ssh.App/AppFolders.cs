using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Ssh.App;

/// <summary>Where the settings are: beside the exe, or in the folder that Windows can take along to other PCs.</summary>
internal enum SettingsPlace
{
    BesideExe,
    Roaming,
}

/// <summary>Which settings stay in use when the place that is moved to has some already.</summary>
internal enum KeepSettings
{
    Mine,
    Others,
}

/// <summary>The settings in one place: when they were changed last (<see cref="DateTime.MinValue"/>: nothing is saved there yet), and how many sessions they hold (null: cannot be read).</summary>
internal sealed record FoundSettings(DateTime ChangedUtc, int? Sessions);

/// <summary>Everything the choice of the folders goes by, so that a trial or a test can give made-up ones.</summary>
/// <param name="ExeFolder">The folder the exe is in; null when Windows does not say.</param>
/// <param name="Local">What belongs to this PC when it cannot be beside the exe.</param>
/// <param name="OldRoaming">The settings folder up to 261227.1.</param>
/// <param name="OldLocal">The folder of this PC up to 261227.1.</param>
/// <param name="Temporary">Folders that Windows or the user empties: an exe opened inside a zip file runs in one.</param>
internal sealed record AppRoots(string? ExeFolder, string Roaming, string Local, string OldRoaming, string OldLocal, params string[] Temporary)
{
    internal const string Name = "GlitchPipe";

    /// <summary>The folder beside the exe.</summary>
    internal string? Beside => ExeFolder is null ? null : Path.Combine(ExeFolder, Name);

    /// <summary>A trial's <c>SSH_FOLDERS</c> stands for %APPDATA% and %LOCALAPPDATA%, so that the real ones are neither looked at nor changed.</summary>
    internal static AppRoots OfThisPc()
    {
        string? given = Environment.GetEnvironmentVariable("SSH_FOLDERS") is { } set && !string.IsNullOrWhiteSpace(set) ? Path.GetFullPath(set) : null;
        string roaming = given is null ? KnownFolder(Environment.SpecialFolder.ApplicationData) : Path.Combine(given, "Roaming");
        string local = given is null ? KnownFolder(Environment.SpecialFolder.LocalApplicationData) : Path.Combine(given, "Local");

        // Not AppContext.BaseDirectory: the exe is one file that unpacks itself elsewhere.
        return new AppRoots(
            Path.GetDirectoryName(BehindLink(Environment.ProcessPath)),
            Path.Combine(roaming, Name),
            Path.Combine(local, Name),
            Path.Combine(roaming, "ssh"),
            Path.Combine(local, "ssh"),
            [Path.Combine(local, "Temp"), .. given is null ? [Path.GetTempPath()] : Array.Empty<string>()]);
    }

    /// <summary>
    /// Windows gives no answer for a folder that is away. Then its place all the same, or a path that can never be read:
    /// from an empty one the settings would be looked for in the current folder, and be none.
    /// </summary>
    private static string KnownFolder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder) is { Length: > 0 } there ? there
        : Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } place ? place
        : NoFolder;

    internal const string NoFolder = @"C:\<unknown>";

    /// <summary>A tool that puts links to programs in one folder starts the exe by its link; the folder is beside the exe.</summary>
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
/// The app's two folders (PLAN.md 4.7): the settings, beside the exe or in %APPDATA%, never in both for one copy of the
/// app, and what belongs to this PC. <see cref="AppFile"/> asks here.
/// </summary>
internal static class AppFolders
{
    private static readonly AppRoots s_ofThisPc = AppRoots.OfThisPc();

    /// <summary>What was chosen by; null until then, and when a variable says where the settings are.</summary>
    private static AppRoots? s_roots;

    /// <summary>The settings, sessions, layouts, favourites, recent lists and remote desktop certificates.</summary>
    internal static string Settings { get; private set; } = s_ofThisPc.Roaming;

    /// <summary>Updates, copies of server files, crash reports, window places, last tabs.</summary>
    internal static string Local { get; private set; } = s_ofThisPc.Local;

    internal static SettingsPlace Place { get; private set; } = SettingsPlace.Roaming;

    /// <summary>
    /// Why settings cannot be saved beside the exe, as the Settings page says it; null when they can. They are read there
    /// all the same when there are some, and none in %APPDATA%.
    /// </summary>
    internal static string? WhyNotBesideExe { get; private set; }

    /// <summary>What is beside the exe and not used as it is another user's, for the start to tell of; null when nothing is.</summary>
    internal static string? OfAnotherUser { get; private set; }

    /// <summary>
    /// At the start, before any of the files is read: finds the folders, and takes over an older version's. With both of
    /// a test's variables nothing is looked at; with one of them nothing is changed.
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

    /// <summary>The same by other roots.</summary>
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
            // Whoever has the turn this long is moving the files: they are looked for all the same, and left as they are.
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

    /// <summary>The settings that are in the place to move to already; null when there are none.</summary>
    internal static FoundSettings? FoundIn(SettingsPlace place)
    {
        if (s_roots is not { } roots)
        {
            return null;
        }

        using IDisposable? turn = TryTurn(roots, SafeFile.DefaultLockTimeout);
        if (turn is not null)
        {
            _ = SettingsMove.Settle(roots); // else those that a failed move put aside, and could not bring back, would be none
        }

        return HomeOf(roots, place) is { } folder && Look(folder) is Held.Sessions or Held.Other ? Describe(folder) : null;
    }

    /// <summary>When the settings in use were changed last, and how many sessions they hold.</summary>
    internal static FoundSettings InUse() => Describe(Path.GetDirectoryName(AppFile.Sessions.FilePath) ?? Settings);

    /// <summary>
    /// Moves the settings, or takes over the ones that are there. Null when done; else why not, and all is as it was.
    /// The files are read anew by the caller.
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

    /// <summary>As before <see cref="Choose()"/>: a test that gave made-up folders leaves none behind.</summary>
    internal static void ResetForTests()
    {
        LetGo();
        s_roots = null;
        (Settings, Local, Place) = (s_ofThisPc.Roaming, s_ofThisPc.Local, SettingsPlace.Roaming);
        WhyNotBesideExe = OfAnotherUser = null;
    }

    private static void Use(string folder, SettingsPlace place) => (Settings, Place) = (folder, place);

    /// <summary>What a folder holds of the settings.</summary>
    internal enum Held
    {
        Nothing,

        /// <summary>Lists only: neither sessions nor settings.</summary>
        Other,
        Sessions,

        /// <summary>It is there and cannot be read, or nobody can say whether it is: never the same as nothing.</summary>
        Unknown,
    }

    /// <summary>One look at a folder. Half a move into it (<see cref="SettingsMove"/>), or one out of it, is nothing.</summary>
    internal static Held Look(string folder)
    {
        try
        {
            if (!File.GetAttributes(folder).HasFlag(FileAttributes.Directory))
            {
                return Held.Nothing;
            }

            // Not File.Exists for each: it says no as well when the folder is away.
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
            return Held.Nothing; // the folder around it is there
        }
        catch (Exception ex) when (IsFault(ex))
        {
            return Held.Unknown;
        }
    }

    /// <summary>The first place with sessions or settings, or that cannot be read now; then one with lists only; then, for a new user, beside the exe.</summary>
    /// <param name="besideReadOnly">Nothing can be saved there: sessions and settings of the user's own go before it, and lists alone do not count.</param>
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

        // Settings alone beside the exe do not hide the sessions in %APPDATA%: a copy of the app that did not see the move saved one there.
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

    /// <summary>On a stick, which has its settings with it on every PC.</summary>
    private static bool IsCarried(string folder) => DriveOf(folder)?.DriveType is DriveType.Removable or DriveType.CDRom or DriveType.Ram;

    /// <summary>The folder of a place; for %APPDATA% the older version's while that one holds the settings and the new one none.</summary>
    private static string? HomeOf(AppRoots roots, SettingsPlace place) =>
        place == SettingsPlace.BesideExe ? (NotOurs(roots) is null ? roots.Beside : null)
        : !OldFolders.IsLink(roots) && Look(roots.OldRoaming) is var old && old != Held.Nothing &&
            Look(roots.Roaming) is var now && (now == Held.Nothing || (now == Held.Other && old != Held.Other)) ? roots.OldRoaming
        : roots.Roaming;

    /// <summary>
    /// Why the folder beside the exe is not even looked into. Settings can name a program to run, so another user's are
    /// not taken. A stick is not asked for its owner: the folder is of a user of the PC it was filled on.
    /// </summary>
    internal static string? NotOurs(AppRoots roots) =>
        roots.Beside is not { } beside ? "the app does not know where its exe is"
        : Same(beside, roots.Roaming) || Same(beside, roots.OldRoaming) ? "the exe is in %APPDATA% itself"
        : roots.Temporary.Any(folder => IsIn(beside, folder)) ? $"the exe is in a folder for temporary files, {roots.ExeFolder}"
        : OthersIn(beside) is not { } others ? null
        : Same(others, beside) ? $"the folder beside the exe is another user's, {beside}"
        : $"a file in the folder beside the exe is another user's, {others}";

    /// <summary>The folder, when it is another user's, or a file of the settings in it that is; null when all are this user's.</summary>
    private static string? OthersIn(string folder)
    {
        try
        {
            // Where others may add files, each file is asked too.
            return !Directory.Exists(folder) ? null
                : IsForeign(folder) ? folder
                : Directory.EnumerateFiles(folder).FirstOrDefault(path => SettingsMove.IsOfTheSettings(Path.GetFileName(path)) && IsForeign(path));
        }
        catch (Exception ex) when (IsFault(ex))
        {
            return null; // the look at it says so
        }
    }

    /// <summary>Tried, not worked out: only that is sure. Makes the folder.</summary>
    /// <param name="readOnly">Windows says no and will at the next start; not so on a stick, whose settings count on every PC, and not when it is a fault of the moment.</param>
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

            // The one just made too: on a server its owner can be one that no later start would take for this user.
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
    /// Makes the folder with the rights that a user's own folders have: copies of server files, sessions and certificates are
    /// in it, and a folder like C:\Tools lets every user of the PC read and change what is made there. A stick gets none, as it
    /// is read on other PCs, and on a server they are its administrators' matter.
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

    /// <summary>The drive of a path; null for one on a server without a letter.</summary>
    private static DriveInfo? DriveOf(string path) => Path.GetPathRoot(Path.GetFullPath(path)) is [_, ':', ..] and var root ? new DriveInfo(root) : null;

    /// <summary>Whether a folder or a file is another user's.</summary>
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
            return false; // away for a moment: the look at it says so
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return true; // who may not even see the owner is not the owner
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

    // One at a time looks for the folders or moves the files, whichever copy of the app it is.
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

    /// <summary>Stands while this copy uses its settings folder, for a copy that wants to move the files.</summary>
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
            // Another one stands there that this copy may not open.
        }
    }

    private static void LetGo()
    {
        s_inUse?.Dispose();
        s_inUse = null;
    }

    /// <summary>Whether another copy of the app uses the settings in this folder (this one has let go of its own).</summary>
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
            return true; // one that runs as an administrator
        }
    }

    // Global: a second login of this user, over remote desktop say, is seen too.
    private static string InUseName(string folder) =>
        $@"Global\glitchpipe-settings-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AsBefore(Full(folder)).ToLowerInvariant())), 0, 8)}";

    /// <summary>
    /// The path a settings file had up to 261227.1. Under it an older version, which reaches the file through the link,
    /// holds the same lock (<see cref="SafeFile.Lock"/>).
    /// </summary>
    internal static string AsBefore(string path)
    {
        AppRoots roots = s_roots ?? s_ofThisPc;
        return Same(path, roots.Roaming) ? roots.OldRoaming
            : IsIn(path, roots.Roaming) ? Path.Combine(roots.OldRoaming, Path.GetRelativePath(roots.Roaming, path))
            : path;
    }

    /// <summary>The locks of several files, or of none when one cannot be had.</summary>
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

    /// <summary>A new folder beside <paramref name="place"/> for what gives way there: nothing the user made is deleted.</summary>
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

    /// <summary>Not a link of the user's own: Windows deletes one whatever is behind it.</summary>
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
            // Something is in it.
        }
    }

    /// <summary>What a disk, a server or Windows' rights can answer.</summary>
    internal static bool IsFault(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException or NotSupportedException;

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool Same(string? one, string? other) =>
        one is not null && other is not null && string.Equals(Full(one), Full(other), StringComparison.OrdinalIgnoreCase);

    private static bool IsIn(string path, string folder) =>
        folder.Length > 0 && Full(path).StartsWith(Path.TrimEndingDirectorySeparator(Full(folder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
