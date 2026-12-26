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
    public static string FilePath => Path.Combine(ServerEdits.Root, "unsent-edits.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>A close or a crash does not wait longer for another copy of the app to finish with the list.</summary>
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    /// <summary>The listed edits; an entry with no copy path (a hand-edited or damaged file) is skipped (F6-9).</summary>
    public static IReadOnlyList<UnsentEdit> Read()
    {
        try
        {
            return ReadList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>What a start has to tell: not the edits that another copy of the app still has open.</summary>
    public static IReadOnlyList<UnsentEdit> ReadToTell() => [.. Read().Where(edit => !IsHeld(edit))];

    private static List<UnsentEdit> ReadList()
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            List<UnsentEdit?>? read = JsonSerializer.Deserialize<List<UnsentEdit?>>(File.ReadAllText(FilePath), Options);
            return read is null
                ? []
                : [.. read.OfType<UnsentEdit>().Where(edit => !string.IsNullOrEmpty(edit.Copy))];
        }
        catch (JsonException)
        {
            return [];
        }
    }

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

        Change(list =>
        {
            foreach (UnsentEdit edit in added)
            {
                UnsentEdit entry = edit with { Process = held ? Environment.ProcessId : null, Started = started };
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
    }

    /// <summary>These copies' bytes are on the server now.</summary>
    public static void Remove(params IReadOnlyCollection<string> copies)
    {
        if (copies.Count > 0 && File.Exists(FilePath))
        {
            Change(list => list.RemoveAll(listed => copies.Any(copy => IsCopy(listed, copy))));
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
    /// read for a moment is no empty one: what it holds must not go with it.
    /// </summary>
    private static void Change(Action<List<UnsentEdit>> change)
    {
        try
        {
            Directory.CreateDirectory(ServerEdits.Root);
            using IDisposable alone = SafeFile.Lock(FilePath, LockWait);
            List<UnsentEdit> list = ReadHeldList();
            change(list);
            if (list.Count == 0)
            {
                File.Delete(FilePath);
            }
            else
            {
                SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(list, Options));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A notice is not worth failing the close for.
        }
    }

    private static List<UnsentEdit> ReadHeldList()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return ReadList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && watch.Elapsed < SafeFile.HeldFileWait)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// The start tells about them: they leave the list, and each copy is kept for a week from
    /// now, however long ago it was made (<see cref="ServerEdits.CleanOld"/> goes by its folder's time).
    /// </summary>
    public static void Told(IEnumerable<UnsentEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        UnsentEdit[] told = [.. edits];
        WriteForUser(told);
        foreach (UnsentEdit edit in told)
        {
            try
            {
                Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(edit.Copy)!, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A copy that is gone, or a damaged entry: the others still get their week.
            }
        }

        Change(list => list.RemoveAll(listed => Array.Exists(told, edit => IsCopy(listed, edit.Copy))));
    }
}
