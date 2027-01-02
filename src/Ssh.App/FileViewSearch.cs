using System.Windows;
using System.Windows.Threading;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Searches for files in a pane's folder (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The search window while it is shown. Its page is kept for the next time.</summary>
    private ModalDialog? _searchDialog;
    private SearchPage? _searchPage;

    /// <summary>The pane that the window was last opened for.</summary>
    private FilePane? _searchPane;

    /// <summary>The folder that the page shows after <c>in</c>.</summary>
    private (bool Local, string Folder) _searchIn;

    /// <summary>A search was started in <see cref="_searchIn"/>, so its results are worth keeping.</summary>
    private bool _searched;

    /// <summary>The running search. A stopped one is removed at once, even if it is still finding.</summary>
    private SearchRun? _searchRun;

    /// <summary>The window closed to make room for the viewer and comes back after it.</summary>
    private bool _searchAfterViewer;

    private sealed record SearchRun(FileSearch Search, CancellationTokenSource Stop, DispatcherTimer Timer);

    /// <summary>Keeps the earlier results if the pane is still inside the searched folder.</summary>
    private void OpenSearch(FilePane pane)
    {
        bool local = pane.Side is LocalFiles;
        if (local && pane.Folder.Length == 0)
        {
            ShowStatus("open a drive to search in it", "Warn");
            return;
        }

        if (_disposed || _viewerOpen || _searchDialog is not null)
        {
            return;
        }

        _searchPane = pane;
        _searchPage ??= MakeSearchPage();
        if (!_searched || _searchIn.Local != local || !IsInFolder(local, pane.Folder, _searchIn.Folder))
        {
            _searched = false;
            _searchIn = (local, pane.Folder);
            _searchPage.ShowFolder(pane.Folder);
        }

        ShowSearch(_searchPage);
    }

    private SearchPage MakeSearchPage()
    {
        var page = new SearchPage();
        page.StartRequested += (name, text, inside) => StartSearch(page, name, text, inside);
        page.StopRequested += () => StopSearch("stopped");
        page.GoRequested += found => _ = GoToFoundAsync(found);
        page.ViewRequested += found => _ = ViewFoundAsync(found);
        page.CloseRequested += () => CloseSearch();
        return page;
    }

    private void ShowSearch(SearchPage page)
    {
        if (Window.GetWindow(this) is not Window owner)
        {
            return;
        }

        page.ShowViewKey(KeyButtonText(AppSettings.Current.KeyMap, KeyCommand.FileView, "_View"));

        // The Escape that closed the viewer may still be held.
        var dialog = new ModalDialog(owner, page, "search", "SearchDialog") { SkipsHeldKey = true };
        _searchDialog = dialog;
        dialog.Cancelled += () => CloseSearch();
        ShowDialog(dialog, () => CloseSearch(focus: false));
    }

    /// <summary>True for the folder itself or any folder inside it.</summary>
    internal static bool IsInFolder(bool local, string folder, string top)
    {
        // The separator is added so that /etc is not counted as inside /et. The roots already have one.
        char separator = local ? '\\' : '/';
        return (folder.TrimEnd(separator) + separator).StartsWith(
            top.TrimEnd(separator) + separator,
            local ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private void StartSearch(SearchPage page, string name, string text, bool inside)
    {
        NameFilter names = NameFilter.Parse(name);
        if (names.IsEmpty && text.Length == 0)
        {
            page.ShowProblem("type a name or a text");
            return;
        }

        StopSearch(null);
        RemoteFiles files = _files;
        bool local = _searchIn.Local;
        var search = new FileSearch(
            local ? _local : files,
            _searchIn.Folder,
            names,
            text,
            inside,
            ex => !local && IsServerGone(files, ex));

        // Results are asked for ten times a second; an update per file would freeze the window at 200,000.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var run = new SearchRun(search, new CancellationTokenSource(), timer);
        timer.Tick += (_, _) => ShowFound(page, run);
        _searched = true;
        _searchRun = run;
        page.Begin();
        timer.Start();
        _ = RunSearchAsync(page, run, local ? null : files);
    }

    private async Task RunSearchAsync(SearchPage page, SearchRun run, RemoteFiles? files)
    {
        string why = string.Empty;
        try
        {
            await Task.Run(() => run.Search.RunAsync(run.Stop.Token)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Nobody awaits this task, so nothing may escape it.
            string reason = files is { HasConnection: false } ? "connection lost"
                : ex is SshOperationTimeoutException ? "the server did not answer"
                : files is not null && IsServerGone(files, ex) ? "connection lost"
                : OneLine(ex.Message);
            why = $"stopped: {reason}";
        }

        if (ReferenceEquals(_searchRun, run))
        {
            EndSearch(page, run, why);
        }
    }

    /// <summary>Keeps what was found so far. A null <paramref name="why"/> means a new search takes its place.</summary>
    private void StopSearch(string? why)
    {
        if (_searchRun is { } run && _searchPage is { } page)
        {
            EndSearch(page, run, why);

            // Not Cancel, because the work would go on, and close its channel, on this thread.
            _ = run.Stop.CancelAsync();
        }
    }

    private void EndSearch(SearchPage page, SearchRun run, string? why)
    {
        _searchRun = null;
        run.Timer.Stop();
        if (why is not null)
        {
            ShowFound(page, run);
            page.End(why);
        }
    }

    private static void ShowFound(SearchPage page, SearchRun run)
    {
        (IReadOnlyList<FoundFile> found, SearchCounts counts) = run.Search.Take();
        page.Add(found, counts);
    }

    private void CloseSearch(bool focus = true)
    {
        if (_searchDialog is not { } dialog)
        {
            return;
        }

        StopSearch("stopped");
        _searchDialog = null;
        TakeDialog(dialog);
        if (_viewerOpening is { } opening && !opening.Wanted())
        {
            // Closing the window gives up the file that was opening from it.
            _viewerOpening = null;
            _searchPage?.ShowNote(string.Empty, "Dim");
        }

        if (focus)
        {
            RefreshFocus();
        }
    }

    private void HideSearch()
    {
        if (_searchDialog is { } dialog)
        {
            _searchDialog = null;
            TakeDialog(dialog);
        }
    }

    /// <summary>Closes the window and selects the file in its folder in the pane.</summary>
    private async Task GoToFoundAsync(FoundFile found)
    {
        if (_searchDialog is null || _searchPane is not { } pane)
        {
            return;
        }

        CloseSearch(focus: false);
        ActivatePane(pane);
        RefreshFocus();
        string name = found.Entry.Name;
        if (await ShowPlaceAsync(pane, found.Local, found.Folder, row: name).ConfigureAwait(true) is true && !_disposed &&
            pane.Shows(found.Local, found.Folder) &&
            !pane.EveryRow.Any(row => !row.IsUp && string.Equals(row.Entry.Name, name, StringComparison.Ordinal)))
        {
            ShowStatus($"{name} is no longer there", "Warn");
        }
    }

    /// <summary>F3 on a found file. A problem is shown in the window, which then stays open.</summary>
    private async Task ViewFoundAsync(FoundFile found)
    {
        if (_viewerOpen || _viewerOpening is not null || _searchDialog is not { } dialog || _searchPage is not { } page || _searchPane is not { } pane)
        {
            return;
        }

        bool Wanted() => !_disposed && ReferenceEquals(_searchDialog, dialog);
        void Say(string text, string brush)
        {
            if (Wanted())
            {
                page.ShowNote(FileWords.Visible(text), brush);
            }
            else if (!_disposed)
            {
                ShowStatus(text, brush);
            }
        }

        if (found.Local && FileNames.WindowsProblem(found.Entry.Name) is { } problem)
        {
            // Such a path would open another file.
            Say($"{found.Entry.Name}: {problem}", "Bad");
            return;
        }

        await ViewAsync(pane, found.Local ? _local : _files, found.Folder, found.Entry, Say, Wanted).ConfigureAwait(true);
    }

    /// <summary>The window makes room for the viewer, and the search goes on.</summary>
    private void LeaveSearchForViewer()
    {
        if (_searchDialog is not null)
        {
            _searchAfterViewer = true;
            HideSearch();

            // The opening line must not stand in the window when it comes back after the viewer.
            _searchPage?.ShowNote(string.Empty, "Dim");
        }
    }

    private void ReturnToSearch()
    {
        if (_searchAfterViewer && _searchPage is { } page)
        {
            _searchAfterViewer = false;
            page.BackToRow();
            ShowSearch(page);
        }
    }
}
