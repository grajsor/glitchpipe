using System.IO;
using System.Text.Json;

namespace Ssh.App;

/// <summary>One server edit that has not been sent, or is still open (PLAN.md 7.1).</summary>
public sealed record UnsentEdit(string Host, string ServerPath, string Copy)
{
    /// <summary>The app that still has the edit open, or null once it let go.</summary>
    public int? Process { get; init; }

    /// <summary>Its start time, as process ids are reused.</summary>
    public DateTime? Started { get; init; }
}

/// <summary>
/// Edits that exist only here, for the next start: failed or cancelled saves until saved, and what logoff, a crash or
/// Close Without Saving leave.
/// </summary>
public static class UnsentEditStore
{
    public static string FilePath => AppFile.UnsentEdits.FilePath;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Longest a close or crash waits for another app instance.</summary>
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    /// <summary>Skips entries without a copy path (damaged or hand-edited).</summary>
    public static IReadOnlyList<UnsentEdit> Read() => TryRead() ?? [];

    /// <summary>Null when damaged or held open: the content is unknown.</summary>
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

    /// <summary>What a start has to tell: not the edits another app instance has open.</summary>
    public static IReadOnlyList<UnsentEdit> ReadToTell() => [.. Read().Where(edit => !IsHeld(edit))];

    /// <summary>A damaged list, here or in another folder, for the start to report (PLAN.md 7.1). A held one does not count.</summary>
    internal static string? DamagedList() => OldFolders.EarlierEdits.Select(ListIn).Prepend(AppFile.UnsentEdits).FirstOrDefault(IsDamaged)?.FilePath;

    /// <summary>Keeps it as .bad, and the copies it may name for a week.</summary>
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
    /// Copies another folder's edits here; the files stay (PLAN.md 4.7). They leave that list only after
    /// <see cref="Told"/>: else an older version that returns would delete the copies. Edits a running app holds are
    /// skipped.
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
            // The next start tries again.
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

    /// <summary>Or the copy beside the list, when both moved (stick with a new letter, or with the exe).</summary>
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
    /// Adds edits after those already listed, so Close Without Saving and logoff in one run both reach the next start;
    /// a copy is listed once. <param name="held">Still open here: other app instances do not report them.</param>
    /// </summary>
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

    /// <summary>Removes copies whose bytes are on the server now.</summary>
    public static void Remove(params IReadOnlyCollection<string> copies)
    {
        if (copies.Count > 0 && File.Exists(FilePath))
        {
            _ = Change(AppFile.UnsentEdits, list => list.RemoveAll(listed => copies.Any(copy => IsCopy(listed, copy))));
        }
    }

    /// <summary>The notice's text: the count and the first three names.</summary>
    public static string NoticeText(IReadOnlyList<UnsentEdit> edits)
    {
        string text = edits.Count == 1
            ? "1 edit was not saved to the server"
            : $"{edits.Count} edits were not saved to the server";
        IEnumerable<string> names = edits.Take(3).Select(edit => FileWords.Visible($"{Path.GetFileName(edit.Copy)} on {edit.Host}"));
        return $"{text}: {string.Join(", ", names)}{(edits.Count > 3 ? $" and {edits.Count - 3} more" : string.Empty)}";
    }

    /// <summary>The one copy, or the list of them, as folder names say nothing.</summary>
    public static string FileToShow(IReadOnlyList<UnsentEdit> edits)
    {
        string list = Path.Combine(ServerEdits.Root, ServerEdits.NotSavedList);
        return edits.Count > 1 && File.Exists(list) ? list : edits[0].Copy;
    }

    /// <summary>
    /// Writes a list for the user that outlasts the notice. Entries stay while their copies do
    /// (<see cref="ServerEdits.CleanOld"/>).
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
    /// Read, change and write as one step across tabs and app instances. An unreadable list is not an empty one. False
    /// when not written.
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
    /// Keeps a damaged list aside, or throws so it stays. Its copies are unknown, so all get a week, or the start would
    /// delete unlisted old ones.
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

    /// <summary>Sets the folder's time, which <see cref="ServerEdits.CleanOld"/> goes by.</summary>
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

    /// <summary>The start has told of them: they leave the lists, and each copy is kept a week from now.</summary>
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
