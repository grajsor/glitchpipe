using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>One server edit that was still unsent when the session ended (PLAN.md 7.1).</summary>
public sealed record UnsentEdit(string Host, string ServerPath, string Copy)
{
    /// <summary>The app that listed it while it still had the edit open; null once it had let go of it.</summary>
    public int? Process { get; init; }

    /// <summary>When that one started: a later program can have its number.</summary>
    public DateTime? Started { get; init; }
}

/// <summary>
/// The list of edits that are only here, for the next start, beside the edit copies: a save that failed or was
/// cancelled, from then until it is saved, and what logoff, a crash and Close Without Saving leave.
/// </summary>
public static class UnsentEditStore
{
    public static string FilePath => AppFile.UnsentEdits.FilePath;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>A close or a crash does not wait longer for another copy of the app to finish with the list.</summary>
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    /// <summary>The listed edits; an entry with no copy path (a hand-edited or damaged file) is skipped (F6-9).</summary>
    public static IReadOnlyList<UnsentEdit> Read() => TryRead() ?? [];

    /// <summary>The same, or null when the list is damaged or another program keeps it open: what is on it is not known then.</summary>
    internal static IReadOnlyList<UnsentEdit>? TryRead()
    {
        try
        {
            return ReadList(AppFile.UnsentEdits);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What a start has to tell: not the edits that another copy of the app still has open.</summary>
    public static IReadOnlyList<UnsentEdit> ReadToTell() => [.. Read().Where(edit => !IsHeld(edit))];

    /// <summary>
    /// A list that is damaged, here or in another folder of this PC, for the start to tell of (PLAN.md 7.1); null when there
    /// is none. One that another program holds is none.
    /// </summary>
    internal static string? DamagedList() => OldFolders.EarlierEdits.Select(ListIn).Prepend(AppFile.UnsentEdits).FirstOrDefault(IsDamaged)?.FilePath;

    /// <summary>It was told of: it is kept as .bad, and so are the copies it may have named, for a week.</summary>
    internal static void DamagedListTold(string path)
    {
        try
        {
            AppFile list = AppFile.UnsentEdits.At(path);
            using IDisposable alone = list.Lock(LockWait);
            if (IsDamaged(list))
            {
                _ = KeepBadList(list);
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start tells of it again.
        }
    }

    private static bool IsDamaged(AppFile list)
    {
        try
        {
            return ReadList(list) is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static AppFile ListIn(string folder) => AppFile.UnsentEdits.At(Path.Combine(folder, AppFile.UnsentEdits.Name));

    /// <summary>The copies that the list in this folder names; null when it cannot be read.</summary>
    internal static IReadOnlyList<string>? CopiesIn(string folder)
    {
        try
        {
            return ReadList(ListIn(folder))?.ConvertAll(edit => edit.Copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The edits on another folder's list come on this one too, and their copies stay where they are (PLAN.md 4.7). They leave
    /// that list when the user was told (<see cref="Told"/>): this version can end before, and the older one that comes back
    /// deletes old copies that are not on its list. Those that a running copy of the app has open are its own.
    /// </summary>
    internal static void TakeFrom(string folder)
    {
        AppFile list = ListIn(folder);
        try
        {
            if (!File.Exists(list.FilePath))
            {
                return;
            }

            using IDisposable alone = list.Lock(LockWait);
            UnsentEdit[] free = [.. (ReadList(list) ?? []).Where(edit => !IsHeld(edit))];
            if (free.Length > 0)
            {
                _ = Put(free, process: null, started: null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start.
        }
    }

    /// <summary>Null when it is damaged.</summary>
    private static List<UnsentEdit>? ReadList(AppFile file, TimeSpan? wait = null)
    {
        if (file.Read(wait).Text is not { } text)
        {
            return [];
        }

        try
        {
            return [.. (JsonSerializer.Deserialize<List<UnsentEdit?>>(text, Options) ?? [])
                .OfType<UnsentEdit>().Where(edit => !string.IsNullOrEmpty(edit.Copy))
                .Select(edit => edit with { Copy = CopyNow(edit.Copy, Path.GetDirectoryName(file.FilePath)!) })];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The copy, or the one beside the list when they moved together: on a stick that has another letter now, or with the exe.</summary>
    private static string CopyNow(string copy, string folder) =>
        !File.Exists(copy) && Path.Combine(folder, Path.GetFileName(Path.GetDirectoryName(copy)) ?? string.Empty, Path.GetFileName(copy)) is var beside && File.Exists(beside)
            ? beside
            : copy;

    private static bool IsHeld(UnsentEdit edit)
    {
        if (edit.Process is not { } id || id == Environment.ProcessId)
        {
            return false;
        }

        try
        {
            using var holder = System.Diagnostics.Process.GetProcessById(id);
            return holder.StartTime.ToUniversalTime() == edit.Started;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds edits to the list, after the ones already there (a copy listed
    /// twice is listed once): Close Without Saving and logoff in one run both
    /// reach the next start (F6-1).
    /// </summary>
    /// <param name="held">The edits are still open in this app: another copy of it that starts meanwhile does not tell of them.</param>
    public static void Add(IEnumerable<UnsentEdit> edits, bool held = false)
    {
        UnsentEdit[] added = [.. edits];
        if (added.Length == 0)
        {
            return;
        }

        DateTime? started = null;
        if (held)
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            started = self.StartTime.ToUniversalTime();
        }

        _ = Put(added, held ? Environment.ProcessId : null, started);
    }

    private static bool Put(UnsentEdit[] added, int? process, DateTime? started) =>
        Change(AppFile.UnsentEdits, list =>
        {
            foreach (UnsentEdit edit in added)
            {
                UnsentEdit entry = edit with { Process = process, Started = started };
                int at = list.FindIndex(listed => IsCopy(listed, edit.Copy));
                if (at < 0)
                {
                    list.Add(entry);
                }
                else
                {
                    list[at] = entry;
                }
            }
        });

    /// <summary>These copies' bytes are on the server now.</summary>
    public static void Remove(params IReadOnlyCollection<string> copies)
    {
        if (copies.Count > 0 && File.Exists(FilePath))
        {
            _ = Change(AppFile.UnsentEdits, list => list.RemoveAll(listed => copies.Any(copy => IsCopy(listed, copy))));
        }
    }

    /// <summary>What the start's notice says: how many, and the first three by name.</summary>
    public static string NoticeText(IReadOnlyList<UnsentEdit> edits)
    {
        string text = edits.Count == 1
            ? "1 edit was not saved to the server"
            : $"{edits.Count} edits were not saved to the server";
        IEnumerable<string> names = edits.Take(3).Select(edit => FileWords.Visible($"{Path.GetFileName(edit.Copy)} on {edit.Host}"));
        return $"{text}: {string.Join(", ", names)}{(edits.Count > 3 ? $" and {edits.Count - 3} more" : string.Empty)}";
    }

    /// <summary>What <c>Open Folder</c> selects: the one copy, or the list of them all, as their folders' names say nothing.</summary>
    public static string FileToShow(IReadOnlyList<UnsentEdit> edits)
    {
        string list = Path.Combine(ServerEdits.Root, ServerEdits.NotSavedList);
        return edits.Count > 1 && File.Exists(list) ? list : edits[0].Copy;
    }

    /// <summary>
    /// For the user to read, also after the notice is gone: each edit's place on its server and its copy here. Earlier ones
    /// stay as long as their copies do; it goes with the old copies (<see cref="ServerEdits.CleanOld"/>).
    /// </summary>
    private static void WriteForUser(IReadOnlyList<UnsentEdit> edits)
    {
        string path = Path.Combine(ServerEdits.Root, ServerEdits.NotSavedList);
        string line = Environment.NewLine;
        try
        {
            IEnumerable<string> earlier = !File.Exists(path) ? [] : File.ReadAllText(path)
                .Split(line + line, StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => entry.Split(line) is [_, var copy] && File.Exists(copy.Trim()) && !edits.Any(edit => IsCopy(edit, copy.Trim())));
            SafeFile.WriteAllText(path, string.Concat(edits
                .Select(edit => $"{FileWords.Visible($"{edit.Host}:{edit.ServerPath}")}{line}    {edit.Copy}")
                .Concat(earlier.ToList())
                .Select(entry => entry + line + line)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // The copies are there all the same.
        }
    }

    private static bool IsCopy(UnsentEdit listed, string copy) => string.Equals(listed.Copy, copy, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads, changes and writes the list as one step, whichever tab or copy of the app does the same. A list that cannot be
    /// read for a moment is no empty one: what it holds must not go with it. False when it could not be written.
    /// </summary>
    private static bool Change(AppFile file, Action<List<UnsentEdit>> change)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.FilePath)!);
            using IDisposable alone = file.Lock(LockWait);
            List<UnsentEdit> list = ReadList(file, SafeFile.HeldFileWait) ?? KeepBadList(file);
            change(list);
            if (list.Count == 0)
            {
                File.Delete(file.FilePath);
            }
            else
            {
                file.Write(JsonSerializer.Serialize(list, Options));
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // a notice is not worth failing the close for
        }
    }

    /// <summary>
    /// A damaged list is kept beside the new one, or stays the list. Which copies it named nobody knows: each one here is
    /// kept for a week from now, as the start would delete the old ones that are on no list.
    /// </summary>
    private static List<UnsentEdit> KeepBadList(AppFile file)
    {
        if (!file.KeepBad())
        {
            throw new IOException($"{file.Name} could not be kept");
        }

        foreach (string folder in Directory.EnumerateDirectories(Path.GetDirectoryName(file.FilePath)!))
        {
            KeepForAWeek(folder);
        }

        return [];
    }

    /// <summary><see cref="ServerEdits.CleanOld"/> goes by the folder's time.</summary>
    private static void KeepForAWeek(string folder)
    {
        try
        {
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A copy that is gone, or a damaged entry: the others still get their week.
        }
    }

    /// <summary>
    /// The start tells about them: they leave the list, and each copy is kept for a week from
    /// now, however long ago it was made.
    /// </summary>
    public static void Told(IEnumerable<UnsentEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        UnsentEdit[] told = [.. edits];
        WriteForUser(told);
        foreach (UnsentEdit edit in told)
        {
            KeepForAWeek(Path.GetDirectoryName(edit.Copy)!);
        }

        // A damaged list elsewhere is told of by itself, and stays as it is until then.
        foreach (AppFile file in OldFolders.EarlierEdits.Where(folder => CopiesIn(folder)?.Any(copy => Array.Exists(told, edit => IsCopy(edit, copy))) == true)
            .Select(ListIn).Append(AppFile.UnsentEdits))
        {
            _ = Change(file, list => list.RemoveAll(listed => Array.Exists(told, edit => IsCopy(listed, edit.Copy))));
        }
    }
}
