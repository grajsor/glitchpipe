using System.IO;
using System.Security.Cryptography;

namespace Ssh.App;

/// <summary>A save that failed and waits for the user (PLAN.md 7.1): the names and the reason as they came, not yet made visible.</summary>
public sealed record FailedSave(string Name, string Copy, string Reason);

/// <summary>
/// A server file edited in a local editor (PLAN.md 7.1): F4 copies it to
/// <c>&lt;root&gt;\&lt;8 hex&gt;\&lt;name&gt;</c>, opens it, and every save is uploaded back
/// through the tab's <see cref="CopyQueue"/> — asking first when the server's
/// file changed since it was opened or last uploaded, or is gone.
/// </summary>
public sealed class ServerEdits(Func<Task<(RemoteFiles Files, CopyQueue Queue)>> current, string host) : IDisposable
{
    /// <summary>Files this big are refused: an accidental F4 on a disk image must not start a 4 GB download.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>How long the copy must be quiet before a save is uploaded.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    /// <summary>How long the copy may stay locked by the editor before a save gives up.</summary>
    private static readonly TimeSpan InUseWait = TimeSpan.FromSeconds(10);

    // _edits, _pending, _disposed and each edit's Failure are touched only under lock (_edits);
    // _disposed is read elsewhere with Volatile.Read.
    private readonly Dictionary<string, Edit> _edits = new(StringComparer.Ordinal);

    // Paths whose download is on its way: a second F4 before it lands must not
    // start a second copy and watcher (F-8).
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>One question at a time: the card takes no second one of the same words, and that is no Cancel.</summary>
    private readonly SemaphoreSlim _asking = new(1, 1);

    /// <summary>A save that finds its copy written anew under it starts again this often before it is a failure.</summary>
    private const int MostAttempts = 5;

    /// <summary><c>SSH_EDIT_DIR</c> when set, else <c>%LOCALAPPDATA%\ssh\edit</c>.</summary>
    public static string Root =>
        Environment.GetEnvironmentVariable("SSH_EDIT_DIR") is { Length: > 0 } given
            ? given
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ssh", "edit");

    /// <summary>The tab's files and queue as they are now: a reconnect replaces both.</summary>
    private Task<(RemoteFiles Files, CopyQueue Queue)> CurrentAsync() => current();

    /// <summary>The question card, as FileView shows it, with the action's word: true is the action, false is Cancel.</summary>
    public Func<string, string, Task<bool>>? Ask { get; set; }

    /// <summary>Whether any edit is open; the tab's status line then belongs to it (PLAN.md 7.1).</summary>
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

    /// <summary>A line for the tab's status; the second word is its style.</summary>
    public Action<string, string?>? Status { get; set; }

    /// <summary>
    /// <see cref="FailedSaves"/> changed: true when a save just failed, false
    /// when one was saved, cancelled or dismissed. Called on any thread, after
    /// the change and never under the lock.
    /// </summary>
    public Action<bool>? FailedSavesChanged { get; set; }

    /// <summary>The saves that failed and are not dismissed, in the order the files were opened (PLAN.md 7.1).</summary>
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
    /// F4 on a server file: the copy in a new folder, opened in the editor; the same copy when it is already open, or a
    /// new one when that is of no use any more (<see cref="IsPastAsync"/>).
    /// <paramref name="madeNow"/>: the file has just been made, so a copy of that name is of one that is gone.
    /// </summary>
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
                // It keeps its place until the new one is here: when that does not come, the next F4 still finds it.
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
            // Its copy is still coming: the first F4 owns it (F-8).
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
                // As it was fetched: the list it was opened from can be older, and that is no change of somebody else's.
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
                        // Its editor may still have it: watched on under its own name, a save of it asks first, or fails.
                        _edits[$"{serverPath}\0{old.Folder}"] = old;
                    }

                    _edits[serverPath] = edit;
                }

                _pending.Remove(serverPath);
                claimed = false;
            }

            // A row of another file of this name says its whole path from now on.
            FailedSavesChanged?.Invoke(false);
            if (disposed)
            {
                // The tab closed while the copy came: the watcher and folder go (F-8).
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
    /// Whether an open edit's copy is not what F4 is to open: its folder is a link that has moved on (a release's
    /// "current"), so the row is another file now; the server's file has changed, and the copy holds nothing the user
    /// added; or the copy is gone. False when the server cannot be asked, or does not answer soon: the copy here opens then.
    /// </summary>
    private async Task<bool> IsPastAsync(RemoteFiles files, Edit edit)
    {
        // A save that runs or waits its turn has the gate, and what it changes there is no change of somebody else's; one
        // that has ended before this has left what it saw there in Known.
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

    /// <summary>The start's list of edits that are only here, for the user to read.</summary>
    internal const string NotSavedList = "not saved.txt";

    /// <summary>
    /// Deletes edit folders older than <paramref name="age"/>, except one that
    /// holds a copy in <paramref name="keep"/> (an unsent edit the next start
    /// tells about, review F023); never throws.
    /// </summary>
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
            // Somebody has it open: the next start.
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

            // Only a copy that still matches what was sent holds nothing the user added.
            try
            {
                bool there = File.Exists(edit.Copy);
                bool sent = there && Stamp(edit.Copy) == edit.Sent;
                if (sent || (edit.Listed && !there))
                {
                    // Saved, or deleted by the user: the next start has nothing to tell of it, whoever listed it.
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

    /// <summary>Whether any edit holds work the server has not been sent yet (vetting F-7).</summary>
    public bool HasUnsent => Snapshot().Any(IsUnsent);

    /// <summary>How many edits hold unsent work.</summary>
    public int UnsentCount => Snapshot().Count(IsUnsent);

    /// <summary>
    /// How many files an editor may still have. An editor often hands its file to a window that is open already, so the end
    /// of what was started tells nothing: only a file no editor started for, and nothing was sent of, is known to have none.
    /// </summary>
    public int OpenCount => Snapshot().Count(edit => Volatile.Read(ref edit.Editors) > 0 || edit.LastTry is not null);

    /// <summary>The names of the edits with unsent work, in the order they were opened.</summary>
    public IReadOnlyList<string> UnsentNames => [.. Snapshot().Where(IsUnsent).Select(Called)];

    /// <summary>
    /// Whether an unsent edit's save already failed or was cancelled in this
    /// run: its close question then also offers Close Without Saving (F6-1).
    /// </summary>
    public bool UnsentAfterFailedSave => Snapshot().Any(edit => edit.SaveFailed && IsUnsent(edit));

    /// <summary>The unsent edits with what the logoff notice needs (host, path, copy).</summary>
    public IReadOnlyList<UnsentEdit> UnsentEdits =>
        [.. Snapshot().Where(IsUnsent).Select(edit => new UnsentEdit(host, edit.ServerPath, edit.Copy))];

    /// <summary>The open edits as they are now, in the order they were opened; read outside the lock.</summary>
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
    /// Uploads every edit that still holds work, as the close question's Save
    /// and Close does; the conflict rule still asks first (vetting F-7). False
    /// when any edit was left behind, so its tab stays open (T67-6).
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

    /// <summary>
    /// The row's Try Again: every save in <see cref="FailedSaves"/> once more,
    /// one after the other. Runs off the UI thread, as the watcher's saves do;
    /// never throws.
    /// </summary>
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

    /// <summary>The row's ×: hides the failures. The copies stay unsent, so closing the tab still asks.</summary>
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

    /// <summary>A change was seen: the worker wakes, and returns here for each further change.</summary>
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

    /// <summary>One save at a time: a change during an upload starts one more after it, and the last bytes win.</summary>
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

            // 500 ms of quiet after the last change, so a save that writes
            // twice is one upload. Counted from the change's own time: a save's
            // second event a moment after the first restarted a whole 500 ms,
            // about 1 s in all (the 2026-12-14 slow-test findings, E5).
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
                // One write often wakes twice. What came before this moment goes up now: left over, it would send a save
                // again that the user stops.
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
            // What it waited for may have settled it: the tab closed, or the
            // other upload (the watcher's, or Save and Close) sent these bytes.
            // Nothing is sent twice, and a closed tab saves nothing (F6-7).
            if (edit.Stopped || Volatile.Read(ref _disposed))
            {
                return false;
            }

            if (!IsUnsent(edit))
            {
                Settled(edit);
                return true;
            }

            // The failure this retry was for went while it waited: the user
            // answered Cancel to the other upload's question about this file,
            // and is not asked the same again.
            if (by == SaveBy.Retry && !HasFailure(edit))
            {
                return false;
            }

            // The user answered Cancel for these very bytes: the watcher does
            // not ask again (one write often fires the watcher twice); a new
            // change or Save and Close does (PLAN.md 7.1).
            if (by == SaveBy.Watcher && edit.Declined is { } declined && declined == StampOrNone(edit.Copy))
            {
                return false;
            }

            return await UploadCoreAsync(edit).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // Told before the gate opens: after it, another upload may already
            // have saved these bytes, and this would put its failure back.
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

    /// <summary>One try; null when there is another one to make: the copy was saved again under it, or the server's file changed.</summary>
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

        // Whoever may write in that folder could point the save at another file with a link (PLAN.md 7.1).
        // The queue looks once more, right before it writes.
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
            // The last save had arrived whole, and only its answer did not: nobody else has changed it.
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
            // Its permissions can be others by now, and are what it gets when it is gone later. What was opened stays that.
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

            // The tab can have connected anew while the question stood.
            (files, queue) = await CurrentAsync().ConfigureAwait(false);
            if (there is not null)
            {
                // Replace is for the file as it is now: a question can stand for long, and a log is written every second.
                // Put is only for the name being free: a file that has come there meanwhile is asked about.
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

                // The copy before it was stopped, not this; the tab can have connected anew, too.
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
                // Asked about, as when it was seen before the save; once, or a file that changes all the time asks without end.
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

        // What the server says of it now, or what was sent, with the permissions it had: the copy here has none, and a file
        // that is put back later gets them.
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

    /// <summary>
    /// What the last try sent is what is there: the same size, and the time it gives the file (the server keeps whole seconds).
    /// </summary>
    private static bool IsLastTry(Edit edit, FileEntry there) =>
        edit.LastTry is { } sent && there.Size == sent.Length &&
        there.Changed.Ticks / TimeSpan.TicksPerSecond == sent.LastWriteUtc.Ticks / TimeSpan.TicksPerSecond;

    /// <summary>
    /// A save was cut and left the server's file half written. As it is now is this app's own doing, so only a change after
    /// this is somebody else's; when the server cannot be asked, the next save says what it knows.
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
            // The connection went with it.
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

    /// <summary>
    /// The file's name, or its whole path while another file of that name is open here too. An earlier copy of a file that
    /// was fetched again says when it was opened.
    /// </summary>
    private string Called(Edit edit)
    {
        lock (_edits)
        {
            string name = FileWords.Visible(_edits.Values.Any(other => !ReferenceEquals(other, edit) && other.Name == edit.Name)
                ? edit.ServerPath
                : edit.Name);

            // Pending beside it is a newer copy that is on its way.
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

    /// <summary>The copy as a local entry, once the editor has let go of it (up to 10 s).</summary>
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
    /// A save of this edit failed: marked before anyone is told, so a close
    /// question asked after it offers Close Without Saving (F6-1). A copy that is
    /// gone meanwhile has nothing to send, so nothing failed. (A Save and Close
    /// still counts it as not saved: an editor replacing its file is without one
    /// for a moment.)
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
                // The tab closed during the save: no row to show it in, and no window to call for.
                return;
            }

            edit.Failure = new FailedSave(edit.Name, edit.Copy, OneLine(reason));
        }

        FailedSavesChanged?.Invoke(true);
    }

    /// <summary>
    /// The user answered Cancel to this save's question: the status line's news,
    /// not the row's, and a failure that stood there is answered too (PLAN.md
    /// 7.1). Marked first, as in <see cref="Fail"/>.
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

    /// <summary>Not saved: on the list for the next start from now on, since a power cut or Task Manager ends the app without a word.</summary>
    private void PutOnList(Edit edit)
    {
        if (Volatile.Read(ref _disposed))
        {
            return; // the closed tab has listed it already, for the next start; now it would look as if this app still had it
        }

        edit.SaveFailed = true;
        UnsentEditStore.Add([new UnsentEdit(host, edit.ServerPath, edit.Copy)], held: true);
        edit.Listed = true;
    }

    /// <summary>
    /// Saved. Not what the editor has saved since: it stays on the list, for the next save or, when the tab has closed, the
    /// next start. Nor a copy that is gone: an editor that replaces its file is without one for a moment.
    /// </summary>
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

    /// <summary>Opens the copy in the editor; one that could not start says so in this tab's line, and only this tab's.</summary>
    private void StartEditor(Edit edit)
    {
        Interlocked.Increment(ref edit.Editors);
        EditorLauncher.Open(edit.Copy, reason =>
        {
            Interlocked.Decrement(ref edit.Editors);
            Say($"the editor did not start: {reason}", "Bad");
        });
    }

    /// <summary>A copy's (length, last write): the pair a save changes, unlike a folder's time.</summary>
    private static (long Length, DateTime LastWriteUtc) Stamp(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc);
    }

    /// <summary>The copy's stamp, or null when it cannot be read now (gone, locked).</summary>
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

        /// <summary>The server's folder with every link followed, when the file was opened: no save goes to another one.</summary>
        public required string RealFolder { get; init; }

        public required string Folder { get; init; }

        public required string Copy { get; init; }

        public required FileEntry Known { get; set; }

        /// <summary>By the clock here, to tell two copies of one file.</summary>
        public DateTime Opened { get; } = DateTime.Now;

        /// <summary>The copy's (length, last write) as last sent to the server; anything else is the user's work.</summary>
        public (long Length, DateTime LastWriteUtc) Sent { get; set; }

        public FileSystemWatcher Watcher { get; set; } = null!;

        public SemaphoreSlim Wake { get; } = new(0, 1);

        /// <summary>One upload at a time: the watcher and Save and Close share this (T67-14).</summary>
        public SemaphoreSlim UploadGate { get; } = new(1, 1);

        /// <summary>When the watcher last reported a change (<see cref="Environment.TickCount64"/>).</summary>
        public long LastChangeTicks;

        /// <summary>How often an editor was started with the copy, without the times it did not start.</summary>
        public int Editors;

        public volatile bool Stopped;

        /// <summary>True once a save of this edit failed or was cancelled in this run (F6-1).</summary>
        public volatile bool SaveFailed;

        /// <summary>On the list of unsent edits (<see cref="UnsentEditStore"/>).</summary>
        public volatile bool Listed;

        /// <summary>The user has said Replace, or Put, in the save that runs.</summary>
        public volatile bool Answered;

        /// <summary>A save was cut half way, and the app could not see what it left on the server.</summary>
        public volatile bool CutThere;

        /// <summary>The copy's stamp when it was last sent, whatever became of that.</summary>
        public (long Length, DateTime LastWriteUtc)? LastTry { get; set; }

        /// <summary>The failure the row shows, until a save, a Cancel or the row's × (PLAN.md 7.1); under the owner's lock.</summary>
        public FailedSave? Failure { get; set; }

        /// <summary>The copy's stamp when its save was answered Cancel: the watcher leaves those bytes alone.</summary>
        public (long Length, DateTime LastWriteUtc)? Declined;
    }
}
