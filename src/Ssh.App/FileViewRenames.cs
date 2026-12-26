using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>Renaming many files at once (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The window while it is open.</summary>
    private RenameWindow? _renames;

    /// <summary>Stops the renaming that runs, which can outlast its window by a few names; null when none does.</summary>
    private CancellationTokenSource? _renameStop;

    /// <summary>The names being changed, in the background; it never fails.</summary>
    private Task _renameWork = Task.CompletedTask;

    /// <param name="Local">This PC's folder; the server's files are asked for each time, as a reconnect replaces them.</param>
    /// <param name="Undo">For each Rename the files it changed, with the names they had before and the one a lost answer may have given them.</param>
    private sealed record RenameWindow(
        ModalDialog Dialog, RenamePage Page, bool Local, string Folder, Stack<List<(int File, string Name, string? MayBe)>> Undo);

    /// <summary>Opens the window for the pane's marked files.</summary>
    private void OpenRenames(FilePane pane)
    {
        if (_renameStop is not null)
        {
            ShowStatus("files are still being renamed", "Warn");
            return;
        }

        if (_disposed || _renames is not null || Window.GetWindow(this) is not Window owner)
        {
            return;
        }

        bool local = pane.Side is LocalFiles;
        var page = new RenamePage(pane.Folder, SelectedEntries(pane), [.. pane.Entries.Select(entry => entry.Name)], local);

        // The Enter that chose it in the row menu may still be held.
        var dialog = new ModalDialog(owner, page, page.Title, "RenameDialog") { Width = 860, SkipsHeldKey = true };
        var window = new RenameWindow(dialog, page, local, pane.Folder, []);
        _renames = window;
        page.RenameRequested += () => _ = RenameManyAsync(window, undo: false);
        page.UndoRequested += () => _ = RenameManyAsync(window, undo: true);
        page.StopRequested += StopRenames;
        page.CloseRequested += () => CloseRenames();
        dialog.Cancelled += () =>
        {
            if (page.LeaveSaving())
            {
                // Held on, the same Escape would close the window as well.
                dialog.SkipsHeldKey = true;
                return;
            }

            CloseRenames();
        };
        dialog.ShowOver();
    }

    /// <summary>Stopped after the name it is at. Not Cancel: the work would go on on this thread.</summary>
    private void StopRenames() => _ = _renameStop?.CancelAsync();

    private void CloseRenames(bool focus = true)
    {
        if (_renames is not { } window)
        {
            return;
        }

        StopRenames();
        _renames = null;
        _closingKeyHeld = true;
        window.Page.StopWorking();
        window.Dialog.CloseForm();
        if (focus)
        {
            RefreshFocus();
        }
    }

    /// <summary>The tab closes: its window goes, and the renaming stops.</summary>
    private void DropRenames()
    {
        CloseRenames(focus: false);
        StopRenames();
    }

    /// <summary>
    /// The app or a window of it closes, and with it the connection: a renaming stops, and a name that
    /// stepped aside for others gets its own first. It is not waited for longer than anyone would.
    /// </summary>
    internal static void FinishRenames(IEnumerable<FileView> views)
    {
        var work = new List<Task>();
        foreach (FileView view in views)
        {
            view.StopRenames();
            work.Add(view._renameWork);
        }

        _ = Task.WaitAll([.. work], TimeSpan.FromSeconds(5));
    }

    /// <summary>Gives the files the names the window shows, or the ones back that they had before the last time.</summary>
    private async Task RenameManyAsync(RenameWindow window, bool undo)
    {
        if (_disposed || _renameStop is not null || (undo && window.Undo.Count == 0))
        {
            return;
        }

        var stop = new CancellationTokenSource();
        _renameStop = stop;
        RemoteFiles files = _files;
        IFileSide side = window.Local ? _local : files;
        RenamePage page = window.Page;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        // The names are changed on the panes' own channel: without it nothing more is.
        bool IsGone(Exception ex) => !window.Local && (!files.IsConnected || IsServerGone(files, ex.InnerException ?? ex));
        try
        {
            page.Begin();
            page.ShowProgress(0, undo ? window.Undo.Peek().Count : page.Planned.Count);
            IReadOnlyList<FileEntry> folder;
            try
            {
                folder = await side.ListAsync(window.Folder).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // Nobody awaits this task: nothing may escape it.
                page.End($"stopped: {(IsGone(ex) ? "connection lost" : OneLine(ex.Message))}", 0, window.Undo.Count > 0);
                return;
            }

            HashSet<string> there = [.. folder.Select(entry => entry.Name)];
            if (!undo && !await page.CheckAgainAsync(there).ConfigureAwait(true))
            {
                page.End(null, 0, window.Undo.Count > 0);
                return;
            }

            List<Renaming> all = undo ? ToUndo(window.Undo.Peek(), page.FilesNow, folder) : page.Planned;
            foreach (Renaming one in all)
            {
                // Only of an undo: the others were just looked at.
                one.Problem = there.Contains(one.From) ? string.Empty : "is no longer there";
            }

            var work = new ManyRenames(side, window.Folder, IsGone, stop.Token);
            if (!stop.IsCancellationRequested)
            {
                List<Renaming> found = all.FindAll(one => one.Problem.Length == 0 && one.From != one.To);
                List<(FilePane Pane, HashSet<string> Names)> marks =
                    [.. new[] { LeftPane, RightPane }.Where(pane => pane.Shows(window.Local, window.Folder)).Select(pane => (pane, pane.MarkedNames))];
                timer.Tick += (_, _) => page.ShowProgress(work.Done, all.Count);
                timer.Start();
                _renameWork = Task.Run(() => work.RunAsync(found));
                await _renameWork.ConfigureAwait(true);
                timer.Stop();
                if (!_disposed)
                {
                    await ShowRenamedAsync(window, marks, all).ConfigureAwait(true);
                }
            }

            KeepForUndo(window.Undo, all, undo);
            (string line, int good) = RenamesResult(all, undo, work.Lost);
            page.Take(all);
            page.End(line, good, window.Undo.Count > 0);
            if (!_disposed && !ReferenceEquals(_renames, window))
            {
                // The window was closed meanwhile: what came of it is said here.
                string wrong = all.Find(one => one.Problem.Length > 0) is { } first ? $" · {first.From}: {OneLine(first.Problem)}" : string.Empty;
                ShowStatus(line + wrong, wrong.Length > 0 ? "Bad" : "Dim");
            }
        }
        finally
        {
            timer.Stop();
            _renameStop = null;
        }
    }

    /// <summary>The panes that show the folder are read again, and their marks go with the names.</summary>
    private async Task ShowRenamedAsync(RenameWindow window, List<(FilePane Pane, HashSet<string> Names)> marks, List<Renaming> all)
    {
        Dictionary<string, string> now = all.Where(one => one.Now != one.From).ToDictionary(one => one.From, one => one.Now, StringComparer.Ordinal);
        if (now.Count == 0 || (!window.Local && !_files.IsConnected))
        {
            return;
        }

        _ = await ReloadSideAsync(window.Local).ConfigureAwait(true);
        foreach ((FilePane pane, HashSet<string> names) in marks)
        {
            // With the window closed the marks are the user's again, who may have set others by now.
            if (!_disposed && ReferenceEquals(_renames, window) && names.Count > 0 && pane.Shows(window.Local, window.Folder))
            {
                pane.MarkNames([.. names.Select(name => now.GetValueOrDefault(name, name))]);
            }
        }
    }

    /// <summary>
    /// What an undo gives back, from the name each file has now: one that did not go back the last time may do so all the
    /// same. A name asked for as the connection was lost is the file's when the one it is known by is gone, no other file
    /// of the window is known by that one, and the folder has it with the file's own size and time.
    /// </summary>
    internal static List<Renaming> ToUndo(
        List<(int File, string Name, string? MayBe)> kept, IReadOnlyList<FileEntry> files, IReadOnlyList<FileEntry> folder)
    {
        HashSet<string> known = [.. files.Select(file => file.Name)];
        var all = new List<Renaming>(kept.Count);
        foreach ((int at, string name, string? mayBe) in kept)
        {
            FileEntry file = files[at];
            string now = file.Name;
            if (mayBe is not null && !known.Contains(mayBe) && !folder.Any(entry => entry.Name == now && entry.Size == file.Size && entry.Changed == file.Changed) &&
                folder.Any(entry => entry.Name == mayBe && entry.Size == file.Size && entry.Changed == file.Changed))
            {
                now = mayBe;
                _ = known.Add(mayBe);
            }

            all.Add(new Renaming(at, now, name));
        }

        return all;
    }

    /// <summary>
    /// What was really changed can be undone, and what may have been. Of an undo stays what was not reached, what lost its
    /// answer, and a file it left without either name; what could not have its name back does not, or the Rename before
    /// this one could never be undone.
    /// </summary>
    internal static void KeepForUndo(Stack<List<(int File, string Name, string? MayBe)>> kept, List<Renaming> all, bool undo)
    {
        List<(int File, string Name, string? MayBe)> next;
        if (undo)
        {
            _ = kept.Pop();
            next = [.. all.Where(one => one.NotReached || one.MayBe is not null || (one.Now != one.From && one.Now != one.To)).Select(one => (one.File, one.To, one.MayBe))];
        }
        else
        {
            next = [.. all.Where(one => one.Now != one.From || one.MayBe is not null).Select(one => (one.File, one.From, one.MayBe))];
        }

        if (next.Count > 0)
        {
            kept.Push(next);
        }
    }

    /// <summary><c>4 renamed · 1 failed · stopped</c>, and how much of it is good.</summary>
    internal static (string Line, int Good) RenamesResult(List<Renaming> all, bool undo, bool lost)
    {
        static string Number(int number) => number.ToString("N0", CultureInfo.InvariantCulture);
        int done = all.Count(one => one.Now == one.To && one.Problem.Length == 0);
        int failed = all.Count(one => one.Problem.Length > 0);
        string line = !undo ? $"{Number(done)} renamed" : done == 1 ? "1 name given back" : $"{Number(done)} names given back";
        int good = line.Length;
        if (failed > 0)
        {
            line += $" · {Number(failed)} failed";
        }

        if (lost)
        {
            line += " · stopped: connection lost";
        }
        else if (all.Exists(one => one.NotReached))
        {
            line += " · stopped";
        }

        return (line, good);
    }
}
