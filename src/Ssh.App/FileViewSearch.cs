using System.Windows;
using System.Windows.Threading;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Searching for files in a pane's folder (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The window while it is shown; its page stays for the next time.</summary>
    private ModalDialog? _searchDialog;
    private SearchPage? _searchPage;

    /// <summary>The pane the window was opened for last.</summary>
    private FilePane? _searchPane;

    /// <summary>The folder the page shows after <c>in</c>.</summary>
    private (bool Local, string Folder) _searchIn;

    /// <summary>A search was started in <see cref="_searchIn"/>: what it found is worth keeping.</summary>
    private bool _searched;

    /// <summary>The search that runs; one that was stopped is no longer here, whatever it still finds.</summary>
    private SearchRun? _searchRun;

    /// <summary>The window made room for the viewer, and comes back when that closes.</summary>
    private bool _searchAfterViewer;

    private sealed record SearchRun(FileSearch Search, CancellationTokenSource Stop, DispatcherTimer Timer);

    /// <summary>Opens the search window for the pane's folder, as it was when the pane is still in the folder searched.</summary>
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
        dialog.ShowOver();
    }

    /// <summary>The same folder, or one at any depth in it.</summary>
    internal static bool IsInFolder(bool local, string folder, string top)
    {
        // With its separator: /etc is not in /et. The roots have theirs already.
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

        // Asked for ten times a second and not told of each file: 200,000 of them would hold the window.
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
            // Nobody awaits this task: nothing may escape it.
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

    /// <summary>Stops the search that runs, if any; what it found so far stays. Null: a new one takes its place.</summary>
    private void StopSearch(string? why)
    {
        if (_searchRun is { } run && _searchPage is { } page)
        {
            EndSearch(page, run, why);

            // Not Cancel: the work would go on, and close its channel, on this thread.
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
        if (_searchDialog is null)
        {
            return;
        }

        StopSearch("stopped");
        HideSearch();
        if (focus)
        {
            RefreshFocus();
        }
    }

    private void HideSearch()
    {
        ModalDialog? dialog = _searchDialog;
        _searchDialog = null;
        _closingKeyHeld = true;
        dialog?.CloseForm();
    }

    /// <summary>The tab closes: its window goes, the search stops and nothing is kept.</summary>
    private void DropSearch()
    {
        CloseSearch(focus: false);
        StopSearch("stopped");
        _searchAfterViewer = false;
        _searchPage = null;
    }

    /// <summary>Closes the window and shows the file's folder in the pane, on that file.</summary>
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

    /// <summary>F3 on a found file. What goes wrong is said in the window, which stays open then.</summary>
    private async Task ViewFoundAsync(FoundFile found)
    {
        if (_viewerOpen || _viewerOpening || _searchDialog is not { } dialog || _searchPage is not { } page || _searchPane is not { } pane)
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
            // Such a path leads to another file.
            Say($"{found.Entry.Name}: {problem}", "Bad");
            return;
        }

        await ViewAsync(pane, found.Local ? _local : _files, found.Folder, found.Entry, Say, Wanted).ConfigureAwait(true);
    }

    /// <summary>The viewer opens in the tab, under the window: that makes room, and a search goes on.</summary>
    private void LeaveSearchForViewer()
    {
        if (_searchDialog is not null)
        {
            _searchAfterViewer = true;
            HideSearch();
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
