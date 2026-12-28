using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ssh.App;

/// <summary>
/// Moves the settings between folders (PLAN.md 4.7). A note in the new folder tracks progress: the old folder counts
/// until it says the settings are there. So the app can end between any steps; the next start goes back or finishes.
/// </summary>
internal static class SettingsMove
{
    private const string NoteName = "settings-move.json";

    /// <summary>True for a settings file, one that waits to go, or the note, which names files to move.</summary>
    internal static bool IsOfTheSettings(string name) =>
        AppFile.InSettingsFolder.Append(NoteName).Contains(name.EndsWith(Moved, StringComparison.OrdinalIgnoreCase) ? name[..^Moved.Length] : name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The endings of a copy on its way, and of a file that has been copied and is to go.</summary>
    private const string Coming = ".coming", Moved = ".moved";

    /// <param name="From">The folder that they come from.</param>
    /// <param name="Here">They count here from now on.</param>
    /// <param name="Others">The ones that were here stay in use, and those of <paramref name="From"/> are put
    /// aside.</param>
    /// <param name="Aside">Where the files that give way go, from here or from there; null when there are none.</param>
    /// <param name="Had">The files that were here before.</param>
    /// <param name="Files">The files that were there, each with the SHA-256 of its content.</param>
    private sealed record Note(string From, bool Here, bool Others, string? Aside, IReadOnlyList<string> Had, IReadOnlyDictionary<string, string> Files);

    /// <summary>For trials: called before each step, so that one can end the app or hold a file there.</summary>
    internal static Action<string>? AtStep { get; set; }

    /// <summary>Whether a folder with these file names has the settings only in part: they are coming, or they have left.</summary>
    internal static bool IsHalf(string folder, HashSet<string> names) =>
        (names.Contains(NoteName) && Read(folder) is { Here: false }) || AppFile.InSettingsFolder.Any(name => names.Contains(name + Moved));

    /// <summary>
    /// Does the move; the caller holds the turn. Throws when it cannot be done, and then all is as it was.
    /// <paramref name="use"/> says which folder the app reads from now on, and there is no moment in which that folder
    /// lacks a file.
    /// </summary>
    /// <param name="leave">Nothing can be changed in <paramref name="from"/>: its files stay, and from now on those in
    /// <paramref name="to"/> go before them.</param>
    internal static void Start(AppRoots roots, string from, string to, KeepSettings keep, bool leave, Action<string> use)
    {
        _ = Settle(roots);
        if (Read(from) is not null || Read(to) is not null)
        {
            throw new IOException("the last move is not finished yet · another program has a file of it open");
        }

        AppFolders.Held here = AppFolders.Look(to);
        if (here == AppFolders.Held.Unknown || AppFolders.Look(from) == AppFolders.Held.Unknown)
        {
            throw new IOException($"{(here == AppFolders.Held.Unknown ? to : from)} cannot be read now");
        }

        bool others = keep == KeepSettings.Others;
        if (others && here == AppFolders.Held.Nothing)
        {
            throw new IOException($"there are no settings in {to} any more");
        }

        using IDisposable locks = AppFolders.LockAll(
            AppFile.InSettingsFolder.SelectMany(name => new[] { Path.Combine(from, name), Path.Combine(to, name) }),
            SafeFile.DefaultLockTimeout);
        string[] had = FilesIn(to);
        if (leave && others)
        {
            if (AppFolders.Look(to) != AppFolders.Held.Sessions)
            {
                AppFile.Settings.At(Path.Combine(to, "settings.json")).Write("{}"); // lists alone would not go before the others
            }

            use(to);
            return;
        }

        var files = new Dictionary<string, string>();
        foreach (string name in FilesIn(from))
        {
            string path = Path.Combine(from, name);
            if (!others && new FileInfo(path).LinkTarget is { } target)
            {
                throw new IOException($"{name} is a link to {target} · put the file itself in its place first");
            }

            files.Add(name, HashOf(path));
        }

        string? aside = others ? (files.Count > 0 ? AppFolders.NewFolderBefore(from) : null)
            : had.Length > 0 ? AppFolders.NewFolderBefore(to) : null;
        var note = new Note(from, Here: others, others, aside, had, files);
        AtStep?.Invoke("folder");
        Directory.CreateDirectory(to);
        try
        {
            AtStep?.Invoke("note");
            Write(to, note);
            if (!others)
            {
                PutAside(to, had, aside);
                foreach ((string name, string hash) in files)
                {
                    Copy(from, to, name, hash);
                }

                foreach ((string name, string hash) in files)
                {
                    if (HashOf(Path.Combine(from, name)) != hash)
                    {
                        throw new IOException($"{name} was changed meanwhile");
                    }
                }

                AtStep?.Invoke("here");
                if (leave)
                {
                    File.Delete(Path.Combine(to, NoteName));
                }
                else
                {
                    Write(to, note with { Here = true });
                }
            }
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            TryUndo(to, note);
            throw;
        }

        use(to);
        if (leave)
        {
            OldFolders.MendLink(roots);
            return;
        }

        LetGo(from, to, note, use);
        _ = Finish(roots, to, note);
    }

    /// <summary>Throws when the folder cannot be read, which is not the same as no files.</summary>
    private static string[] FilesIn(string folder)
    {
        try
        {
            _ = File.GetAttributes(folder);
        }
        catch (FileNotFoundException)
        {
            return [];
        }

        var names = new HashSet<string>(Directory.EnumerateFiles(folder).Select(path => Path.GetFileName(path)), StringComparer.OrdinalIgnoreCase);
        return [.. AppFile.InSettingsFolder.Where(names.Contains)];
    }

    private static void PutAside(string folder, IEnumerable<string> names, string? aside)
    {
        foreach (string name in names)
        {
            AtStep?.Invoke($"aside {name}");
            Directory.CreateDirectory(aside!);
            Patiently(() => File.Move(Path.Combine(folder, name), Path.Combine(aside!, name)));
        }
    }

    private static void Copy(string from, string to, string name, string hash)
    {
        AtStep?.Invoke($"copy {name}");
        string source = Path.Combine(from, name), target = Path.Combine(to, name);
        using (var stream = new FileStream(target + Coming, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(File.ReadAllBytes(source));
            stream.Flush(flushToDisk: true);
        }

        if (HashOf(target + Coming) != hash)
        {
            throw new IOException($"{name} did not arrive as it was");
        }

        File.SetLastWriteTimeUtc(target + Coming, File.GetLastWriteTimeUtc(source)); // so an open list takes it for the same file
        if (SafeFile.IsReadOnly(source))
        {
            File.SetAttributes(target + Coming, FileAttributes.ReadOnly);
        }

        AtStep?.Invoke($"arrived {name}");
        Patiently(() => File.Move(target + Coming, target));
    }

    /// <summary>
    /// The old files give way: renamed first, which can be undone if a program holds one. If even undoing fails, the
    /// move goes on: every file is in the new folder, as the note says.
    /// </summary>
    private static void LetGo(string from, string to, Note note, Action<string> use)
    {
        List<(string Was, string Now)> done = [];
        try
        {
            foreach (string name in note.Files.Keys)
            {
                AtStep?.Invoke($"away {name}");
                string was = Path.Combine(from, name);
                string now = note.Others ? Path.Combine(Directory.CreateDirectory(note.Aside!).FullName, name) : was + Moved;
                Patiently(() => File.Move(was, now, overwrite: !note.Others));
                done.Add((was, now));
            }
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            try
            {
                foreach ((string was, string now) in done)
                {
                    AtStep?.Invoke($"back {Path.GetFileName(was)}");
                    Patiently(() => File.Move(now, was));
                }

                // Only once all of them are back: until then the new folder has every one.
                AtStep?.Invoke("not here");
                if (note.Others)
                {
                    File.Delete(Path.Combine(to, NoteName));
                    RemoveIfEmpty(note.Aside);
                }
                else
                {
                    Write(to, note);
                }
            }
            catch (Exception again) when (AppFolders.IsFault(again))
            {
                return;
            }

            use(from);
            if (!note.Others)
            {
                TryUndo(to, note);
            }

            throw;
        }
    }

    /// <summary>
    /// Goes back or finishes, when the app ended in the middle or a file was held. Returns the folder that counts while
    /// a move into it is not finished, as the old folder can still have files then. Never throws.
    /// </summary>
    internal static string? Settle(AppRoots roots)
    {
        // A folder beside the exe that is another user's has no say, as a note names files to move.
        string? beside = AppFolders.NotOurs(roots) is null ? roots.Beside : null;
        string? counts = null;
        bool unread = false, noted = false;
        foreach (string to in new[] { beside, roots.Roaming, OldFolders.IsLink(roots) ? null : roots.OldRoaming }.OfType<string>())
        {
            try
            {
                if (Read(to) is { } note)
                {
                    noted = true;
                    if (!note.Here)
                    {
                        TryUndo(to, note);
                    }
                    else if (IsOwn(note) && Finish(roots, to, note))
                    {
                        counts ??= to;
                    }
                }
                else
                {
                    unread |= AppFolders.Look(to) == AppFolders.Held.Unknown;
                }
            }
            catch (Exception ex) when (AppFolders.IsFault(ex))
            {
                unread = true;
            }
        }

        // If the new folder was deleted, with the note in it, the files that were to go are all there is.
        if (counts is null && !unread)
        {
            if (beside is not null)
            {
                TryBring(beside);
            }

            // In %APPDATA% they can belong to another copy's move, which that copy is to finish. So bring them back
            // only when there are no other settings at all.
            string[] places = [.. new[] { beside, roots.Roaming, roots.OldRoaming }.OfType<string>()];
            if (!noted && !Array.Exists(places, place => AppFolders.Look(place) is AppFolders.Held.Sessions or AppFolders.Held.Unknown))
            {
                TryBring(roots.Roaming);
                TryBring(roots.OldRoaming);
            }
        }

        return counts;

        // Another copy of the exe has its own folder beside it, and finishes its own move.
        bool IsOwn(Note note) =>
            AppFolders.Same(note.From, beside) || AppFolders.Same(note.From, roots.Roaming) || AppFolders.Same(note.From, roots.OldRoaming);
    }

    /// <summary>
    /// Undoes half a move: the copies are deleted and what was here comes back. What is neither is put aside, not
    /// deleted.
    /// </summary>
    private static void TryUndo(string to, Note note)
    {
        string? strays = null;
        try
        {
            foreach (string name in AppFile.InSettingsFolder)
            {
                AtStep?.Invoke($"undo {name}");
                string here = Path.Combine(to, name);
                string? kept = note.Aside is null ? null : Path.Combine(note.Aside, name);
                Delete(here + Coming);
                if (File.Exists(here) && (!note.Had.Contains(name) || File.Exists(kept)))
                {
                    string there = Path.Combine(note.From, name);
                    if (note.Files.TryGetValue(name, out string? hash) && HashOf(here) == hash && File.Exists(there) && HashOf(there) == hash)
                    {
                        Delete(here);
                    }
                    else
                    {
                        PutAside(to, [name], strays ??= AppFolders.NewFolderBefore(to));
                    }
                }

                if (File.Exists(kept))
                {
                    Patiently(() => File.Move(kept, here));
                }
            }

            RemoveIfEmpty(note.Aside);
            AtStep?.Invoke("undone");
            Delete(Path.Combine(to, NoteName));
            AppFolders.DeleteIfEmpty(to);
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            // The note stays, and with it the other folder counts: the next start tries again.
        }
    }

    /// <summary>
    /// The settings are here, so the old folder's go. False if not all are here or they were used there since (this
    /// folder away at a start, or another copy brought them back): then both keep everything and the ordinary rule
    /// decides.
    /// </summary>
    private static bool Finish(AppRoots roots, string to, Note note)
    {
        try
        {
            string[] there = FilesIn(note.From);
            bool complete = !(note.Others ? note.Had : note.Files.Keys).Except(FilesIn(to)).Any();
            bool usedSince = Array.Exists(there, name => !note.Files.TryGetValue(name, out string? hash) || HashOf(Path.Combine(note.From, name)) != hash);
            if (!complete || usedSince)
            {
                TryBring(note.From);
                File.Delete(Path.Combine(to, NoteName));
                return false;
            }

            if (AppFolders.IsUsed(note.From))
            {
                return true;
            }

            foreach (string name in AppFile.InSettingsFolder)
            {
                AtStep?.Invoke($"finish {name}");
                string was = Path.Combine(note.From, name);
                Delete(was + Moved);
                if (there.Contains(name) && note.Files.TryGetValue(name, out string? hash) && HashOf(was) == hash) // otherwise somebody has changed it since
                {
                    if (note.Others)
                    {
                        PutAside(note.From, [name], note.Aside);
                    }
                    else
                    {
                        Delete(was);
                    }
                }
            }

            AtStep?.Invoke("link");
            if (AppFolders.Same(to, roots.Beside))
            {
                OldFolders.DropLink(roots);
                AppFolders.DeleteIfEmpty(note.From);
            }
            else
            {
                OldFolders.MendLink(roots);
            }

            AtStep?.Invoke("finished");
            File.Delete(Path.Combine(to, NoteName));
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            // The note stays, and this folder counts: the next start tries again.
        }

        return true;
    }

    /// <summary>Files that were to go get their names again.</summary>
    private static void TryBring(string folder)
    {
        string? strays = null;
        try
        {
            foreach (string name in AppFile.InSettingsFolder)
            {
                string was = Path.Combine(folder, name);
                if (File.Exists(was + Moved))
                {
                    if (File.Exists(was))
                    {
                        PutAside(folder, [name + Moved], strays ??= AppFolders.NewFolderBefore(folder));
                    }
                    else
                    {
                        File.Move(was + Moved, was);
                    }
                }
            }
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            // Left for the next start.
        }
    }

    private static Note? Read(string folder)
    {
        string path = Path.Combine(folder, NoteName);
        Note? note = null;
        try
        {
            Patiently(() => note = File.Exists(path) ? JsonSerializer.Deserialize<Note>(File.ReadAllText(path)) : null);
        }
        catch (JsonException ex)
        {
            throw new IOException($"{path} is damaged", ex);
        }

        return note;
    }

    private static void Write(string folder, Note note) =>
        SafeFile.WriteAllText(Path.Combine(folder, NoteName), JsonSerializer.Serialize(note));

    /// <summary>Tries again for a while: a virus scanner or a backup lets go of a file in moments.</summary>
    private static void Patiently(Action step)
    {
        long begun = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                step();
                return;
            }
            catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException) and not (FileNotFoundException or DirectoryNotFoundException) &&
                System.Diagnostics.Stopwatch.GetElapsedTime(begun) < SafeFile.HeldFileWait)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static string HashOf(string path)
    {
        string hash = string.Empty;
        Patiently(() => hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        return hash;
    }

    /// <summary>Only for a copy of another file, or a file that was copied; the rest is put aside.</summary>
    private static void Delete(string path)
    {
        if (File.Exists(path))
        {
            if (SafeFile.IsReadOnly(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            Patiently(() => File.Delete(path));
        }
    }

    private static void RemoveIfEmpty(string? folder)
    {
        if (folder is not null)
        {
            AppFolders.DeleteIfEmpty(folder);
        }
    }
}
