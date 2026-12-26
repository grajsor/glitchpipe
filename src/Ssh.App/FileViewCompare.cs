using System.IO;
using System.Windows;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Comparing the two panes' folders (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The least height of the panes' part, as FileView.xaml has it.</summary>
    private const double LeastPanes = 150;

    /// <summary>One of the rows over the key row, with the gap above it.</summary>
    private const double NoticeHeight = 38;

    /// <summary>The two folders whose signs are shown, whichever pane each is in; null when none are.</summary>
    private (FolderPlace One, FolderPlace Other)? _compared;

    /// <summary>Stops the comparing that still asks this PC's files; null when none does.</summary>
    private CancellationTokenSource? _comparing;

    /// <summary>What the files said since the user asked to compare.</summary>
    private CompareAnswers _answers = new();

    /// <summary>The user asked to compare and has no answer yet: what gets a sign is marked then.</summary>
    private bool _markCompared;

    /// <summary>The user asked to compare, and both folders are being read again first.</summary>
    private bool _readingToCompare;

    private void InitCompare()
    {
        LeftPane.RowsBuilt += _ => FollowCompare();
        RightPane.RowsBuilt += _ => FollowCompare();
        Compared.CloseRequested += EndCompare;
        Compared.SynchroniseRequested += OpenSynchronise;
    }

    /// <summary>
    /// Reads both folders again, as nobody tells what changed on the server; then compares the
    /// folders shown, marks what is missing, newer or different, and says why.
    /// </summary>
    private async Task CompareAsync()
    {
        if (_disposed || _readingToCompare || LeftPane.HoldsRow || RightPane.HoldsRow)
        {
            return;
        }

        if (CompareProblem() is { } problem)
        {
            ShowStatus(problem, "Warn");
            return;
        }

        FolderPlace left = PlaceOf(LeftPane);
        FolderPlace right = PlaceOf(RightPane);
        ShowStatus("comparing…", "Dim");
        string reading = StatusLine.Text;
        _readingToCompare = true;
        try
        {
            await Task.WhenAll(LeftPane.ReloadAsync(), RightPane.ReloadAsync()).ConfigureAwait(true);

            // A copy that ended meanwhile, or Ctrl+R, reads them anew: that is waited for, once.
            await Task.WhenAll(LeftPane.NewestReload, RightPane.NewestReload).ConfigureAwait(true);
        }
        finally
        {
            _readingToCompare = false;
            if (!_disposed && StatusLine.Text == reading)
            {
                UpdateStatus();
            }
        }

        if (_disposed || LeftPane.KeepsRows || RightPane.KeepsRows || LeftPane.HasOldRows || RightPane.HasOldRows ||
            !LeftPane.Shows(left.Local, left.Folder) || !RightPane.Shows(right.Local, right.Folder) ||
            LeftPane.LastFailure is not null || RightPane.LastFailure is not null)
        {
            // The user has gone on to something else, or a folder could not be read, which the line says.
            return;
        }

        if (CompareProblem() is { } since)
        {
            ShowStatus(since, "Warn");
            return;
        }

        _compared = (left, right);
        StopComparing();
        _answers = new CompareAnswers();
        _markCompared = true;
        _ = ShowComparedAsync();
    }

    private string? CompareProblem()
    {
        FolderPlace left = PlaceOf(LeftPane);
        FolderPlace right = PlaceOf(RightPane);
        if (left.Is(local: true, string.Empty) || right.Is(local: true, string.Empty))
        {
            return "the drives cannot be compared";
        }

        if (LeftPane.Side is RemoteFiles { IsConnected: false } || RightPane.Side is RemoteFiles { IsConnected: false })
        {
            return $"not connected to {_files.Name} · nothing compared";
        }

        if (LeftPane.IsReading || RightPane.IsReading)
        {
            return "a folder is still being read · nothing compared";
        }

        return left.Is(right.Local, right.Folder) ? "both panes show the same folder" : null;
    }

    /// <summary>A pane has new rows: the signs are worked out anew, or go when it shows another folder.</summary>
    private void FollowCompare()
    {
        if (_compared is not { } compared)
        {
            return;
        }

        if ((Shows(LeftPane, compared.One) && Shows(RightPane, compared.Other)) ||
            (Shows(LeftPane, compared.Other) && Shows(RightPane, compared.One)))
        {
            if (Compared.Visibility == Visibility.Visible)
            {
                // A new row keeps the room for its sign until the answer is there: its name would jump.
                foreach (FilePane.FileRow row in LeftPane.EveryRow.Concat(RightPane.EveryRow))
                {
                    row.Sign ??= PaneSign.None;
                }
            }

            _ = ShowComparedAsync();
        }
        else
        {
            EndCompare();
        }
    }

    /// <summary>
    /// Works the signs out in the background, as this PC's files are asked one by one, and shows them
    /// for the rows on screen. New rows do not stop it, or a folder that keeps changing would never
    /// get its signs: what is new among them is asked in one more turn.
    /// </summary>
    private async Task ShowComparedAsync()
    {
        if (_comparing is not null)
        {
            // The one that runs looks at the rows itself.
            return;
        }

        var stop = new CancellationTokenSource();
        _comparing = stop;
        CompareAnswers answers = _answers;
        try
        {
            for (int turn = 1; ; turn++)
            {
                ComparedRows rows = RowsNow();
                (string Left, string Right) real = (rows.Left.Folder, rows.Right.Folder);
                (PaneSign[] Left, PaneSign[] Right, FolderCounts Counts) found = await Task.Run(
                    async () =>
                    {
                        real = (await RealFolderAsync(rows.LeftSide, rows.Left.Folder, stop.Token).ConfigureAwait(false),
                            await RealFolderAsync(rows.RightSide, rows.Right.Folder, stop.Token).ConfigureAwait(false));
                        return WorkOut(rows, real, answers.Ask, stop.Token);
                    },
                    stop.Token).ConfigureAwait(true);
                if (stop.IsCancellationRequested || _disposed)
                {
                    return;
                }

                bool onScreen = rows.AreIn(LeftPane, RightPane);
                if (!onScreen)
                {
                    ComparedRows now = RowsNow();
                    if (turn == 1 || !now.Left.Is(rows.Left.Local, rows.Left.Folder))
                    {
                        // New rows, or the panes were swapped.
                        continue;
                    }

                    // The rows change faster than the files answer: until the next turn, a file not asked yet counts as it is listed.
                    found = WorkOut(now, real, answers.Known, CancellationToken.None);
                }

                ShowSigns(found);
                if (onScreen)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Another folder, the ×, a new compare or a closed tab.
        }
        finally
        {
            if (ReferenceEquals(_comparing, stop))
            {
                _comparing = null;
            }
        }
    }

    private void StopComparing()
    {
        _ = _comparing?.CancelAsync();
        _comparing = null;
    }

    /// <summary>What the panes show at one moment.</summary>
    private sealed record ComparedRows(
        IFileSide LeftSide, FolderPlace Left, object LeftRows, List<FileEntry> LeftEntries, IFileSide RightSide, FolderPlace Right, object RightRows, List<FileEntry> RightEntries)
    {
        /// <summary>False once a pane has new rows, or the other one's.</summary>
        public bool AreIn(FilePane left, FilePane right) => ReferenceEquals(LeftRows, left.EveryRow) && ReferenceEquals(RightRows, right.EveryRow);
    }

    private ComparedRows RowsNow() => new(
        LeftPane.Side, PlaceOf(LeftPane), LeftPane.EveryRow, LeftPane.Entries, RightPane.Side, PlaceOf(RightPane), RightPane.EveryRow, RightPane.Entries);

    /// <summary>A server's folder with every link in its path followed, as a half file is remembered; asked only while there is one.</summary>
    private async Task<string> RealFolderAsync(IFileSide side, string folder, CancellationToken stop)
    {
        if (side is not RemoteFiles files || !_continued.HasHalf)
        {
            return folder;
        }

        try
        {
            // The dot keeps a blank at the end of the folder's name.
            return await files.ResolveAsync(".", folder).WaitAsync(stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            return folder;
        }
    }

    private (PaneSign[] Left, PaneSign[] Right, FolderCounts Counts) WorkOut(
        ComparedRows rows, (string Left, string Right) real, Func<string, FileEntry, FileEntry> ask, CancellationToken stop)
    {
        bool ignoreCase = CopyQueue.IgnoresCase(rows.Left.Local, rows.Left.Folder) || CopyQueue.IgnoresCase(rows.Right.Local, rows.Right.Folder);
        (IReadOnlyList<FileEntry> left, IReadOnlyList<FileEntry> right) = FolderCompare.Asked(
            FolderCompare.Pairs(rows.LeftEntries, rows.RightEntries, ignoreCase),
            rows.LeftEntries,
            rows.Left.Local ? rows.Left.Folder : null,
            rows.RightEntries,
            rows.Right.Local ? rows.Right.Folder : null,
            ask,
            stop);
        return FolderCompare.Compare(left, right, ignoreCase, _continued.HasHalf ? IsHalf : null);

        bool IsHalf(bool onLeft, FileEntry entry) =>
            !(onLeft ? rows.Left : rows.Right).Local && _continued.IsHalf(SeenFolder.Join(local: false, onLeft ? real.Left : real.Right, entry.Name));
    }

    private void ShowSigns((PaneSign[] Left, PaneSign[] Right, FolderCounts Counts) found)
    {
        LeftPane.ShowSigns(found.Left);
        RightPane.ShowSigns(found.Right);
        Compared.Show(found.Counts);

        // A copy into the folder has it read again every 2 s: said once it is over.
        bool first = _markCompared;
        _markCompared = false;
        if (first || !_copying)
        {
            Compared.Announce(onlyNews: !first);
        }

        // A row under a mouse button is being marked or dragged by the user right now, and an open row menu is for what is marked.
        if (first && !LeftPane.KeepsRows && !RightPane.KeepsRows)
        {
            LeftPane.MarkSigned();
            RightPane.MarkSigned();
        }
    }

    /// <summary>The signs and the row go; the marks stay.</summary>
    private void EndCompare()
    {
        bool hadKeyboard = Compared.IsKeyboardFocusWithin;
        _compared = null;
        _markCompared = false;
        StopComparing();
        LeftPane.ClearSigns();
        RightPane.ClearSigns();
        Compared.Visibility = Visibility.Collapsed;
        if (hadKeyboard)
        {
            RefreshFocus();
        }
    }

    /// <summary>
    /// Three rows over the key row would leave the smallest panes nothing but their
    /// headings: with all three the panes' part is at least one row higher.
    /// </summary>
    private void KeepPanesInSight()
    {
        double least = LeastPanes + (Notices.Children.OfType<UIElement>().All(row => row.Visibility == Visibility.Visible) ? NoticeHeight : 0);
        if (PanesRow.MinHeight != least)
        {
            PanesRow.MinHeight = least;
        }
    }

    private static FolderPlace PlaceOf(FilePane pane) => new(pane.Side is LocalFiles, pane.Folder);

    private static bool Shows(FilePane pane, FolderPlace place) => place.Is(pane.Side is LocalFiles, pane.Folder);
}
