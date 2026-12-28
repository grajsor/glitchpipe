using System.IO;
using System.Security.Cryptography;

namespace Ssh.App;

/// <summary>A failed save waiting for the user (PLAN.md 7.1). The names and reason are raw, not yet made visible.</summary>
public sealed record FailedSave(string Name, string Copy, string Reason);

/// <summary>
/// A server file in a local editor (PLAN.md 7.1): F4 copies it to <c>&lt;root&gt;\&lt;8 hex&gt;\&lt;name&gt;</c>, and
/// every save is uploaded through the tab's <see cref="CopyQueue"/>. It asks first if the server's file is gone or
/// changed since the open or last upload.
/// </summary>
public sealed class ServerEdits(Func<Task<(RemoteFiles Files, CopyQueue Queue)>> current, string host) : IDisposable
{
    /// <summary>Bigger files are refused, so an accidental F4 cannot download a 4 GB disk image.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>Quiet time before a save is uploaded.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a save waits for the editor to unlock the copy.</summary>
    private static readonly TimeSpan InUseWait = TimeSpan.FromSeconds(10);

    // _edits, _pending, _disposed and each edit's Failure are touched only under lock (_edits);
    // _disposed is read elsewhere with Volatile.Read.
    private readonly Dictionary<string, Edit> _edits = new(StringComparer.Ordinal);

    // Paths downloading now: a second F4 must not start another copy.
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>One at a time: the card refuses a second question with the same words, which is not a Cancel.</summary>
    private readonly SemaphoreSlim _asking = new(1, 1);

    /// <summary>Restarts allowed when the copy is rewritten during a save.</summary>
    private const int MostAttempts = 5;

    /// <summary><c>SSH_EDIT_DIR</c> when set, else <c>edit</c> in the folder of this PC (PLAN.md 4.7).</summary>
    public static string Root =>
        Environment.GetEnvironmentVariable("SSH_EDIT_DIR") is { Length: > 0 } given
            ? given
            : Path.Combine(AppFolders.Local, "edit");

    /// <summary>The tab's current files and queue. A reconnect replaces both.</summary>
    private Task<(RemoteFiles Files, CopyQueue Queue)> CurrentAsync() => current();

    /// <summary>The question card with the action's word: true is the action, false is Cancel.</summary>
    public Func<string, string, Task<bool>>? Ask { get; set; }

    /// <summary>The tab's status line then belongs to the edits (PLAN.md 7.1).</summary>
    public bool AnyOpen
    {
        get
        {
            lock (_edits)
            {
                return _edits.Count > 0;
            }
        }
    }

    /// <summary>Shows a line in the tab's status; the second argument is its style.</summary>
    public Action<string, string?>? Status { get; set; }

    /// <summary>
    /// <see cref="FailedSaves"/> changed: true when a save just failed, false
    /// when one was saved, cancelled or dismissed. Called on any thread, after
    /// the change and never under the lock.
    /// </summary>
    public Action<bool>? FailedSavesChanged { get; set; }

    /// <summary>Failed and not dismissed, in the order the files were opened (PLAN.md 7.1).</summary>
    public IReadOnlyList<FailedSave> FailedSaves
    {
        get
        {
            lock (_edits)
            {
                return [.. _edits.Values.Where(edit => edit.Failure is not null).Select(edit => edit.Failure! with { Name = Called(edit) })];
            }
        }
    }

    /// <summary>
    /// F4: fetches the file into a new folder and opens it. An open file reuses its copy unless that is stale
    /// (<see cref="IsPastAsync"/>).
    /// </summary>
    /// <param name="madeNow">The file was just made, so an open copy of that name is of a deleted one.</param>
    public async Task OpenAsync(string folder, FileEntry entry, bool madeNow = false)
    {
        ArgumentNullException.ThrowIfNull(entry);
        (RemoteFiles files, CopyQueue queue) = await CurrentAsync().ConfigureAwait(true);
        string name = entry.Name;
        string serverPath = files.Join(folder, name);
        if (entry.Kind is not FileKind.File)
        {
            Say("only a file can be edited", "Warn");
            return;
        }

        Edit? open;
        Edit? past = null;
        lock (_edits)
        {
            _edits.TryGetValue(serverPath, out open);
        }

        if (open is not null && !madeNow && await IsPastAsync(files, open).ConfigureAwait(true))
        {
            past = open;
        }

        bool coming;
        lock (_edits)
        {
            if (_edits.TryGetValue(serverPath, out open) && (madeNow || open == past))
            {
                // The old copy stays listed until the new one arrives, in case it never does.
                open = null;
            }

            coming = open is null && _pending.Contains(serverPath);
            if (open is null && !coming && entry.Size < MaxBytes)
            {
                _pending.Add(serverPath);
            }
        }

        if (open is not null)
        {
            StartEditor(open);
            return;
        }

        if (coming)
        {
            // Its copy is still coming; the first F4 opens it.
            SayIfHeldUp(queue, $"{FileWords.Visible(name)} opens");
            return;
        }

        if (entry.Size >= MaxBytes)
        {
            Say($"{FileWords.Visible(name)}: 64 MB or more · too big to edit here", "Bad");
            return;
        }

        bool claimed = true;
        try
        {
            string editFolder = Path.Combine(Root, Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant());
            string copy = Path.Combine(editFolder, name);
            try
            {
                Directory.CreateDirectory(editFolder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Say($"{FileWords.Visible(name)}: {OneLine(ex.Message)}", "Bad");
                return;
            }

            CopyReport report;
            string realFolder;
            try
            {
                realFolder = await files.RealFolderAsync(folder).ConfigureAwait(true);
                int attempt = 0;
                do
                {
                    SayIfHeldUp(queue, $"{FileWords.Visible(name)} opens");
                    report = await queue.Add([new CopyItem(CopyDirection.ToHere, folder, entry, editFolder, Overwrite: true)], CopyOptions.Edit).ConfigureAwait(true);
                }
                while (report.NeverBegan && ++attempt < MostAttempts && !Volatile.Read(ref _disposed)); // the copy before it was stopped, not this
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Renci.SshNet.Common.SshException or ObjectDisposedException or InvalidOperationException)
            {
                Say($"{FileWords.Visible(name)}: {OneLine(ex.Message)}", "Bad");
                return;
            }

            if (report.Copied == 0 || !File.Exists(copy))
            {
                string why = report.Failed.Count > 0 ? report.Failed[0].Reason
                    : report.Skipped.Count > 0 ? report.Skipped[0].Reason
                    : "it did not copy";
                Say($"{FileWords.Visible(name)}: {OneLine(why)}", "Bad");
                return;
            }

            var edit = new Edit
            {
                Name = name,
                ServerFolder = folder,
                ServerPath = serverPath,
                RealFolder = realFolder,
                Folder = editFolder,
                Copy = copy,
                // As fetched: the listing may be older, which is nobody's change.
                Known = report.Fetched is { } fetched
                    ? entry with { Size = fetched.Size, Changed = fetched.Changed, Permissions = report.FetchedPermissions ?? entry.Permissions }
                    : entry,
                Sent = Stamp(copy),
            };
            edit.Watcher = new FileSystemWatcher(editFolder, name)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            edit.Watcher.Changed += (_, _) => Wake(edit);
            edit.Watcher.Created += (_, _) => Wake(edit);
            edit.Watcher.Renamed += (_, _) => Wake(edit);
            edit.Watcher.Error += (_, _) => Wake(edit);
            bool disposed;
            lock (_edits)
            {
                disposed = _disposed;
                if (!disposed)
                {
                    if (_edits.Remove(serverPath, out Edit? old))
                    {
                        // Its editor may still be open: keep watching it, so a save asks or fails.
                        _edits[$"{serverPath}\0{old.Folder}"] = old;
                    }

                    _edits[serverPath] = edit;
                }

                _pending.Remove(serverPath);
                claimed = false;
            }

            // A row of another file with this name now shows its full path.
            FailedSavesChanged?.Invoke(false);
            if (disposed)
            {
                // The tab closed during the download.
                edit.Stopped = true;
                try
                {
                    edit.Watcher.Dispose();
                    Directory.Delete(editFolder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    // CleanOld finds it.
                }

                return;
            }

            _ = Task.Run(() => WatchAsync(edit));
            Say($"editing {Called(edit)} · each save goes back to {host}", null);
            StartEditor(edit);
        }
        finally
        {
            if (claimed)
            {
                lock (_edits)
                {
                    _pending.Remove(serverPath);
                }
            }
        }
    }

    /// <summary>
    /// True when F4 should fetch anew: the copy is gone; the folder is a link that moved on (a release's "current"); or
    /// the server's file changed and the user added nothing. If the server does not answer soon, an existing copy
    /// opens.
    /// </summary>
    private async Task<bool> IsPastAsync(RemoteFiles files, Edit edit)
    {
        // A save holding the gate changes the server itself. A finished one has updated Known.
        bool saving = edit.UploadGate.CurrentCount == 0;
        FileEntry known = edit.Known;
        FileEntry? there = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2)); // for both answers
        try
        {
            if (!IsSameFolder(await files.RealFolderAsync(edit.ServerFolder, limit.Token).ConfigureAwait(false), edit))
            {
                return true;
            }

            there = await files.FindAsync(edit.ServerFolder, edit.Name, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or Renci.SshNet.Common.SshException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // Nothing is known of it, then.
        }

        if (!File.Exists(edit.Copy))
        {
            return true;
        }

        if (there is not { Kind: FileKind.File } || saving || edit.UploadGate.CurrentCount == 0 ||
            edit.Known.Size != known.Size || edit.Known.Changed != known.Changed)
        {
            return false;
        }

        // Its permissions can be others by now.
        edit.Known = known with { Permissions = there.Permissions };
        if ((there.Size == known.Size && there.Changed == known.Changed) || edit.CutThere || IsLastTry(edit, there))
        {
            return false;
        }

        if (!IsUnsent(edit) && !HasFailure(edit) && there.Size < MaxBytes)
        {
            return true;
        }

        Say($"{Called(edit)} changed on {host} meanwhile · this is your copy", "Warn");
        return false;
    }

    private static bool IsSameFolder(string realFolder, Edit edit) =>
        string.Equals(realFolder, edit.RealFolder, CopyQueue.ServerPathCase(realFolder));

    /// <summary>Lists for the user the edits that are only here.</summary>
    internal const string NotSavedList = "not saved.txt";

    /// <summary>Deletes old edit folders, except those holding a copy in <paramref name="keep"/> (unsent edits). Never throws.</summary>
    public static void CleanOld(string root, TimeSpan age, IReadOnlyCollection<string>? keep = null)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow - age;
            foreach (string folder in Directory.EnumerateDirectories(root))
            {
                try
                {
                    DateTime newest = Directory.GetLastWriteTimeUtc(folder);
                    foreach (string file in Directory.EnumerateFiles(folder))
                    {
                        DateTime written = File.GetLastWriteTimeUtc(file);
                        if (written > newest)
                        {
                            newest = written;
                        }
                    }

                    string inside = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
                    if (newest >= cutoff ||
                        keep?.Any(copy => copy.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) == true)
                    {
                        continue;
                    }

                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Still in use or gone meanwhile: the next start tries again.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No edit folder to clean is not a failure.
        }

        try
        {
            string list = Path.Combine(root, NotSavedList);
            if (File.Exists(list) && File.GetLastWriteTimeUtc(list) < DateTime.UtcNow - age)
            {
                File.Delete(list);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Somebody has it open: try at the next start.
        }
    }

    public void Dispose()
    {
        Edit[] edits;
        lock (_edits)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            edits = [.. _edits.Values];
            _edits.Clear();
        }

        var settled = new List<string>();
        foreach (Edit edit in edits)
        {
            edit.Stopped = true;
            edit.Wake.Dispose();
            try
            {
                edit.Watcher.EnableRaisingEvents = false;
                edit.Watcher.Dispose();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or ArgumentException)
            {
                // Already gone.
            }

            // Only a copy equal to what was sent holds nothing new.
            try
            {
                bool there = File.Exists(edit.Copy);
                bool sent = there && Stamp(edit.Copy) == edit.Sent;
                if (sent || (edit.Listed && !there))
                {
                    // Saved, or deleted by the user: nothing to report next start.
                    settled.Add(edit.Copy);
                }

                if (sent)
                {
                    Directory.Delete(edit.Folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The copy stays for CleanOld.
            }
        }

        UnsentEditStore.Remove(settled);
    }

    public bool HasUnsent => Snapshot().Any(IsUnsent);

    public int UnsentCount => Snapshot().Count(IsUnsent);

    /// <summary>
    /// Editors often hand a file to an open window, so a process ending proves nothing. Only a file that no editor was
    /// started for, and nothing was sent of, is known to be closed.
    /// </summary>
    public int OpenCount => Snapshot().Count(edit => Volatile.Read(ref edit.Editors) > 0 || edit.LastTry is not null);

    /// <summary>The names of the edits with unsent work, in the order they were opened.</summary>
    public IReadOnlyList<string> UnsentNames => [.. Snapshot().Where(IsUnsent).Select(Called)];

    /// <summary>
    /// True when unsent work has a save that failed or was cancelled: the close question then also offers Close Without
    /// Saving.
    /// </summary>
    public bool UnsentAfterFailedSave => Snapshot().Any(edit => edit.SaveFailed && IsUnsent(edit));

    public IReadOnlyList<UnsentEdit> UnsentEdits =>
        [.. Snapshot().Where(IsUnsent).Select(edit => new UnsentEdit(host, edit.ServerPath, edit.Copy))];

    /// <summary>In the order opened; used outside the lock.</summary>
    private Edit[] Snapshot()
    {
        lock (_edits)
        {
            return [.. _edits.Values];
        }
    }

    private static bool IsUnsent(Edit edit)
    {
        try
        {
            return File.Exists(edit.Copy) && Stamp(edit.Copy) != edit.Sent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Uploads all unsent edits, for Save and Close; conflicts still ask. False when any was left behind, so the tab
    /// stays open.
    /// </summary>
    public async Task<bool> SaveUnsentAsync()
    {
        Edit[] unsent = [.. Snapshot().Where(IsUnsent)];

        bool saved = true;
        foreach (Edit edit in unsent)
        {
            if (edit.Stopped || Volatile.Read(ref _disposed))
            {
                saved = false;
                continue;
            }

            saved &= await UploadAsync(edit, SaveBy.Close).ConfigureAwait(true);
        }

        return saved;
    }

    /// <summary>The row's Try Again: retries each failed save in turn, off the UI thread. Never throws.</summary>
    public Task RetryFailedAsync() => Task.Run(async () =>
    {
        Edit[] failed;
        lock (_edits)
        {
            failed = [.. _edits.Values.Where(edit => edit.Failure is not null)];
        }

        foreach (Edit edit in failed)
        {
            try
            {
                _ = await UploadAsync(edit, SaveBy.Retry).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(edit, ex.Message);
            }
        }
    });

    /// <summary>Hides the failures. The copies stay unsent, so closing the tab still asks.</summary>
    public void DismissFailed()
    {
        bool any = false;
        lock (_edits)
        {
            foreach (Edit edit in _edits.Values)
            {
                any |= edit.Failure is not null;
                edit.Failure = null;
            }
        }

        if (any)
        {
            FailedSavesChanged?.Invoke(false);
        }
    }

    /// <summary>A change was seen: notes the time and wakes the worker.</summary>
    private static void Wake(Edit edit)
    {
        Interlocked.Exchange(ref edit.LastChangeTicks, Environment.TickCount64);
        try
        {
            edit.Wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A save is already waiting; it reads the file as it is by then.
        }
        catch (ObjectDisposedException)
        {
            // The tab closed.
        }
    }

    /// <summary>One save at a time; a change during an upload starts another, so the last bytes win.</summary>
    private async Task WatchAsync(Edit edit)
    {
        while (!edit.Stopped)
        {
            try
            {
                await edit.Wake.WaitAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (edit.Stopped || Volatile.Read(ref _disposed))
            {
                return;
            }

            // Wait for 500 ms of quiet, so a double write is one upload. Counted from the change itself, so a second
            // event does not cost another full 500 ms.
            while (!edit.Stopped)
            {
                long since = Environment.TickCount64 - Interlocked.Read(ref edit.LastChangeTicks);
                if (since >= (long)Quiet.TotalMilliseconds)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds((long)Quiet.TotalMilliseconds - since)).ConfigureAwait(false);
            }

            try
            {
                // One write often wakes twice. All changes so far go up now: a leftover wake would resend a save the
                // user stops.
                _ = edit.Wake.Wait(0);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            // A failed save must not end the watch: the copy stays, and the
            // next save tries again (PLAN.md 7.1).
            try
            {
                _ = await UploadAsync(edit, SaveBy.Watcher).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(edit, ex.Message);
            }
        }
    }

    /// <summary>One save of this edit, once no other one runs; false when its work is still only here.</summary>
    private async Task<bool> UploadAsync(Edit edit, SaveBy by)
    {
        await edit.UploadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // The wait may have settled it: the tab closed, or the other upload sent these bytes. Nothing is sent
            // twice, and a closed tab saves nothing.
            if (edit.Stopped || Volatile.Read(ref _disposed))
            {
                return false;
            }

            if (!IsUnsent(edit))
            {
                Settled(edit);
                return true;
            }

            // The user answered Cancel to the other upload's question, so the failure is gone: do not ask again.
            if (by == SaveBy.Retry && !HasFailure(edit))
            {
                return false;
            }

            // Cancelled for these very bytes: the watcher does not ask again; a new change or Save and Close does
            // (PLAN.md 7.1).
            if (by == SaveBy.Watcher && edit.Declined is { } declined && declined == StampOrNone(edit.Copy))
            {
                return false;
            }

            return await UploadCoreAsync(edit).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // Report before the gate opens, or a later successful upload would get this failure.
            Fail(edit, ex.Message);
            return false;
        }
        finally
        {
            _ = edit.UploadGate.Release();
        }
    }

    private async Task<bool> UploadCoreAsync(Edit edit)
    {
        edit.Answered = false;
        for (int attempt = 1; ; attempt++)
        {
            if (await TryUploadAsync(edit, last: attempt == MostAttempts).ConfigureAwait(false) is { } done)
            {
                return done;
            }
        }
    }

    /// <summary>One try. Null when another is needed, as the copy or the server's file changed meanwhile.</summary>
    private async Task<bool?> TryUploadAsync(Edit edit, bool last)
    {
        string name = Called(edit);
        (RemoteFiles files, CopyQueue queue) = await CurrentAsync().ConfigureAwait(false);
        FileEntry? copy = await ReadableCopyAsync(edit).ConfigureAwait(false);
        if (copy is null)
        {
            Fail(edit, "the file is in use");
            return false;
        }

        string realFolder;
        FileEntry? there;
        try
        {
            realFolder = await files.RealFolderAsync(edit.ServerFolder).ConfigureAwait(false);
            there = await files.FindAsync(edit.ServerFolder, edit.Name).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or Renci.SshNet.Common.SshException or ObjectDisposedException or InvalidOperationException)
        {
            Fail(edit, ex.Message);
            return false;
        }

        // A link could point the save elsewhere (PLAN.md 7.1). The queue checks again before writing.
        string? elsewhere = !IsSameFolder(realFolder, edit) ? CopyQueue.FolderElsewhere
            : there is not null and not { Kind: FileKind.File } ? CopyQueue.NoFileNow(there.Kind == FileKind.Link)
            : null;
        if (elsewhere is not null)
        {
            Fail(edit, elsewhere);
            return false;
        }

        if (there is not null && IsLastTry(edit, there))
        {
            // The last save arrived and only its answer was lost, so nobody else has changed the file.
            edit.Known = there;
            edit.CutThere = false;
        }

        string? question = there is null
            ? $"{name} is no longer on {host} · put your copy there?"
            : there.Size == edit.Known.Size && there.Changed == edit.Known.Changed
                ? null
                : edit.CutThere
                    ? $"the last save of {name} to {host} stopped half way · replace it with your copy?"
                    : $"{name} changed on {host} since it was opened here · replace it with your copy?";
        if (there is not null)
        {
            // Take the new permissions for a later put-back; keep the old size and time, so the change still shows.
            edit.Known = question is null ? there : edit.Known with { Permissions = there.Permissions };
        }

        FileEntry known = edit.Known;
        if (question is not null)
        {
            (long Length, DateTime LastWriteUtc) asked = Stamp(edit.Copy);
            if (!await AskAsync(question, there is null ? "Put" : "Replace").ConfigureAwait(true))
            {
                edit.Declined = asked;
                Cancelled(edit);
                return false;
            }

            // The tab may have reconnected meanwhile.
            (files, queue) = await CurrentAsync().ConfigureAwait(false);
            if (there is not null)
            {
                // Replace means the file as it is now: a question can stand long, and logs keep changing. Put is only
                // for a free name: a file that has appeared is asked about.
                edit.Answered = true;
                there = await files.FindAsync(edit.ServerFolder, edit.Name).ConfigureAwait(false);
                edit.Known = there is { Kind: FileKind.File } ? there : edit.Known;
                edit.CutThere = false;
            }
        }

        (long Length, DateTime LastWriteUtc) sending;
        CopyReport report;
        int waits = 0;
        try
        {
            while (true)
            {
                sending = Stamp(edit.Copy);
                edit.LastTry = sending;
                SayIfHeldUp(queue, $"{name} is saved");
                report = await queue.Add(
                    [new CopyItem(CopyDirection.ToServer, edit.Folder, copy, edit.ServerFolder, Overwrite: true,
                        Expected: there is null ? null : (there.Size, there.Changed))
                    {
                        ExpectedFolder = edit.RealFolder,
                        Permissions = there is null && edit.Known.Permissions.Length > 0 ? edit.Known.Permissions : null,
                    }],
                    CopyOptions.Edit).ConfigureAwait(true);
                if (!report.NeverBegan || ++waits == MostAttempts || edit.Stopped || Volatile.Read(ref _disposed))
                {
                    break;
                }

                // The copy ahead was stopped, not this one. The tab may have reconnected too.
                (files, queue) = await CurrentAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Renci.SshNet.Common.SshException or ObjectDisposedException or InvalidOperationException)
        {
            Fail(edit, ex.Message);
            return false;
        }

        if (report.Copied == 0 || report.Failed.Count > 0)
        {
            string why = report.Failed.Count > 0 ? report.Failed[0].Reason
                : there is null && report.Skipped.Count > 0 ? CopyQueue.ChangedWhileSaving // one of its name came meanwhile
                : "the upload did not happen";
            if (why.StartsWith(CopyQueue.Incomplete, StringComparison.Ordinal))
            {
                await NoteCutAsync(files, edit).ConfigureAwait(false);
            }
            else if (report.Stopped)
            {
                edit.Known = known with { Permissions = edit.Known.Permissions }; // the stop takes a Replace back: the next save asks again
            }

            if (!last && !edit.Stopped && !Volatile.Read(ref _disposed))
            {
                // Ask only once, or a constantly changing file asks forever.
                if (why is CopyQueue.ChangedWhileSaving or CopyQueue.ChangedOnServer && !edit.Answered)
                {
                    return null;
                }

                if (!report.Stopped && StampOrNone(edit.Copy) is { } now && now != sending)
                {
                    await Task.Delay(Quiet).ConfigureAwait(false);
                    return null;
                }
            }

            Fail(edit, why);
            return false;
        }

        edit.Sent = sending;
        edit.CutThere = false;

        // The copy here has no permissions: keep the old ones for a put-back.
        FileEntry saved = copy with { Permissions = edit.Known.Permissions };
        try
        {
            edit.Known = await files.FindAsync(edit.ServerFolder, edit.Name).ConfigureAwait(false) ?? saved;
        }
        catch (Exception ex) when (ex is IOException or Renci.SshNet.Common.SshException or ObjectDisposedException or InvalidOperationException)
        {
            edit.Known = saved;
        }

        Settled(edit);
        string time = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        if (report.PermissionsRefused)
        {
            Say($"{name} saved, with the server's own permissions · {time}", "Warn");
        }
        else
        {
            Say($"{name} saved to {host} · {time}", "Ok");
        }

        return true;
    }

    /// <summary>Same size and time as the last try sent; the server keeps whole seconds.</summary>
    private static bool IsLastTry(Edit edit, FileEntry there) =>
        edit.LastTry is { } sent && there.Size == sent.Length &&
        there.Changed.Ticks / TimeSpan.TicksPerSecond == sent.LastWriteUtc.Ticks / TimeSpan.TicksPerSecond;

    /// <summary>
    /// The half-written file is our own doing: only later changes are somebody else's. Without an answer, CutThere
    /// stays set.
    /// </summary>
    private static async Task NoteCutAsync(RemoteFiles files, Edit edit)
    {
        edit.CutThere = true;
        try
        {
            if (await files.FindAsync(edit.ServerFolder, edit.Name).ConfigureAwait(false) is { } left)
            {
                edit.Known = left;
                edit.CutThere = false;
            }
        }
        catch (Exception ex) when (ex is IOException or Renci.SshNet.Common.SshException or ObjectDisposedException or InvalidOperationException)
        {
            // Connection lost too.
        }
    }

    private async Task<bool> AskAsync(string question, string action)
    {
        await _asking.WaitAsync().ConfigureAwait(true);
        try
        {
            return !Volatile.Read(ref _disposed) && Ask is { } ask && await ask(question, action).ConfigureAwait(true);
        }
        finally
        {
            _ = _asking.Release();
        }
    }

    /// <summary>The name, or full path if two share it. A superseded copy adds when it was opened.</summary>
    private string Called(Edit edit)
    {
        lock (_edits)
        {
            string name = FileWords.Visible(_edits.Values.Any(other => !ReferenceEquals(other, edit) && other.Name == edit.Name)
                ? edit.ServerPath
                : edit.Name);

            // A pending one beside it is a newer copy that is downloading.
            return _pending.Contains(edit.ServerPath) || (_edits.TryGetValue(edit.ServerPath, out Edit? newest) && !ReferenceEquals(newest, edit))
                ? $"{name} (opened {edit.Opened.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)})"
                : name;
        }
    }

    private void SayIfHeldUp(CopyQueue queue, string what)
    {
        if (queue.HoldsUpAnEdit)
        {
            Say($"{what} when the running copy is done", null);
        }
    }

    /// <summary>The copy as a local entry, once the editor has let go of it (waits up to 10 s).</summary>
    private static async Task<FileEntry?> ReadableCopyAsync(Edit edit)
    {
        DateTime deadline = DateTime.UtcNow + InUseWait;
        do
        {
            try
            {
                if (LocalFiles.Entry(edit.Copy) is { Kind: FileKind.File } entry)
                {
                    using var stream = new FileStream(edit.Copy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    return entry;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still open by the editor: wait and try again.
            }

            await Task.Delay(500).ConfigureAwait(false);
        }
        while (DateTime.UtcNow < deadline && !edit.Stopped);

        return null;
    }

    private void Say(string text, string? brush) => Status?.Invoke(text, brush);

    /// <summary>
    /// Marked before anyone is told, so a close question asked next offers Close Without Saving. A gone copy has
    /// nothing to send, so it is no failure, though Save and Close counts it unsaved: an editor replacing its file
    /// removes it briefly.
    /// </summary>
    private void Fail(Edit edit, string reason)
    {
        if (!File.Exists(edit.Copy))
        {
            ClearFailure(edit);
            return;
        }

        PutOnList(edit);
        lock (_edits)
        {
            if (_disposed)
            {
                // The tab closed: no row or window to tell.
                return;
            }

            edit.Failure = new FailedSave(edit.Name, edit.Copy, OneLine(reason));
        }

        FailedSavesChanged?.Invoke(true);
    }

    /// <summary>
    /// The user answered Cancel to this save's question. That is news for the status line, not for the row, and it
    /// answers a failure that stood there too (PLAN.md 7.1), unless a save was cut half way. Marked first, as in
    /// <see cref="Fail"/>.
    /// </summary>
    private void Cancelled(Edit edit)
    {
        PutOnList(edit);
        if (!edit.CutThere)
        {
            ClearFailure(edit);
        }

        Say($"{Called(edit)} was not saved to {host} · the save was cancelled", "Bad");
    }

    /// <summary>Listed at once: a power cut or Task Manager gives no warning.</summary>
    private void PutOnList(Edit edit)
    {
        if (Volatile.Read(ref _disposed))
        {
            return; // the closed tab listed it already; now it would look held by this app
        }

        edit.SaveFailed = true;
        UnsentEditStore.Add([new UnsentEdit(host, edit.ServerPath, edit.Copy)], held: true);
        edit.Listed = true;
    }

    /// <summary>Saved. It stays listed if the editor saved again since, or the copy is briefly gone while the editor replaces it.</summary>
    private void Settled(Edit edit)
    {
        ClearFailure(edit);
        if ((edit.Listed || Volatile.Read(ref _disposed)) && StampOrNone(edit.Copy) == edit.Sent)
        {
            edit.Listed = false;
            UnsentEditStore.Remove(edit.Copy);
        }
    }

    private bool HasFailure(Edit edit)
    {
        lock (_edits)
        {
            return edit.Failure is not null;
        }
    }

    private void ClearFailure(Edit edit)
    {
        lock (_edits)
        {
            if (edit.Failure is null)
            {
                return;
            }

            edit.Failure = null;
        }

        FailedSavesChanged?.Invoke(false);
    }

    /// <summary>Opens the copy in the editor. A failure to start goes only to this tab's status line.</summary>
    private void StartEditor(Edit edit)
    {
        Interlocked.Increment(ref edit.Editors);
        EditorLauncher.Open(edit.Copy, reason =>
        {
            Interlocked.Decrement(ref edit.Editors);
            Say($"the editor did not start: {reason}", "Bad");
        });
    }

    /// <summary>The copy's (length, last write), which a save changes (a folder's time does not).</summary>
    private static (long Length, DateTime LastWriteUtc) Stamp(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc);
    }

    /// <summary>The stamp, or null when the copy is gone or locked.</summary>
    private static (long Length, DateTime LastWriteUtc)? StampOrNone(string path)
    {
        try
        {
            return File.Exists(path) ? Stamp(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string OneLine(string message)
    {
        string line = FileWords.Reason(message);
        return line.Length == 0 ? "it did not work" : line;
    }

    /// <summary>What started an upload.</summary>
    private enum SaveBy
    {
        /// <summary>The copy changed.</summary>
        Watcher,

        /// <summary>The row's Try Again.</summary>
        Retry,

        /// <summary>Save and Close.</summary>
        Close,
    }

    /// <summary>One server file's edit: its copy, where, the server's entry, and its wake-up.</summary>
    private sealed class Edit
    {
        public required string Name { get; init; }

        public required string ServerFolder { get; init; }

        public required string ServerPath { get; init; }

        /// <summary>The server's folder with every link followed, as of the opening. No save goes to another one.</summary>
        public required string RealFolder { get; init; }

        public required string Folder { get; init; }

        public required string Copy { get; init; }

        public required FileEntry Known { get; set; }

        /// <summary>Local time, to tell two copies of one file apart.</summary>
        public DateTime Opened { get; } = DateTime.Now;

        /// <summary>The copy's (length, last write) as last sent; anything else is the user's work.</summary>
        public (long Length, DateTime LastWriteUtc) Sent { get; set; }

        public FileSystemWatcher Watcher { get; set; } = null!;

        public SemaphoreSlim Wake { get; } = new(0, 1);

        /// <summary>One upload at a time, shared by the watcher and Save and Close.</summary>
        public SemaphoreSlim UploadGate { get; } = new(1, 1);

        /// <summary><see cref="Environment.TickCount64"/> of the watcher's last report.</summary>
        public long LastChangeTicks;

        /// <summary>Editor starts, not counting failed ones.</summary>
        public int Editors;

        public volatile bool Stopped;

        /// <summary>True once a save of this edit failed or was cancelled in this run.</summary>
        public volatile bool SaveFailed;

        /// <summary>On the list of unsent edits (<see cref="UnsentEditStore"/>).</summary>
        public volatile bool Listed;

        /// <summary>Replace or Put was chosen in the running save.</summary>
        public volatile bool Answered;

        /// <summary>A save was cut half way, and what it left on the server is unknown.</summary>
        public volatile bool CutThere;

        /// <summary>The copy's stamp when last sent, successful or not.</summary>
        public (long Length, DateTime LastWriteUtc)? LastTry { get; set; }

        /// <summary>Shown until a save, Cancel or × (PLAN.md 7.1); under the owner's lock.</summary>
        public FailedSave? Failure { get; set; }

        /// <summary>The copy's stamp when Cancel was answered: the watcher leaves those bytes alone.</summary>
        public (long Length, DateTime LastWriteUtc)? Declined;
    }
}
