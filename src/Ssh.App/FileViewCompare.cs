using System.Windows;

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

    /// <summary>Stops the comparing that still asks this PC's files.</summary>
    private CancellationTokenSource? _comparing;

    /// <summary>The user asked to compare and has no answer yet: what gets a sign is marked then.</summary>
    private bool _markCompared;

    private void InitCompare()
    {
        LeftPane.RowsBuilt += _ => FollowCompare();
        RightPane.RowsBuilt += _ => FollowCompare();
        Compared.CloseRequested += EndCompare;
        Compared.SynchroniseRequested += OpenSynchronise;
    }

    /// <summary>Compares the folders shown, marks what is missing, newer or different, and says why.</summary>
    private void Compare()
    {
        if (_disposed || LeftPane.HoldsRow || RightPane.HoldsRow)
        {
            return;
        }

        if (CompareProblem() is { } problem)
        {
            ShowStatus(problem, "Warn");
            return;
        }

        _compared = (PlaceOf(LeftPane), PlaceOf(RightPane));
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
    /// Works the signs out in the background, as this PC's files are asked one by one, and shows
    /// them only while the panes still have the rows they are for.
    /// </summary>
    private async Task ShowComparedAsync()
    {
        _comparing?.Cancel();
        var stop = new CancellationTokenSource();
        _comparing = stop;
        FolderPlace leftPlace = PlaceOf(LeftPane);
        FolderPlace rightPlace = PlaceOf(RightPane);
        List<FileEntry> left = LeftPane.Entries;
        List<FileEntry> right = RightPane.Entries;
        (PaneSign[] Left, PaneSign[] Right, FolderCounts Counts) found;
        try
        {
            found = await Task.Run(
                () =>
                {
                    bool ignoreCase = leftPlace.Local || rightPlace.Local;
                    (IReadOnlyList<FileEntry> leftNow, IReadOnlyList<FileEntry> rightNow) = FolderCompare.Asked(
                        FolderCompare.Pairs(left, right, ignoreCase),
                        left,
                        leftPlace.Local ? leftPlace.Folder : null,
                        right,
                        rightPlace.Local ? rightPlace.Folder : null,
                        stop.Token);
                    return FolderCompare.Compare(leftNow, rightNow, ignoreCase);
                },
                stop.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // New rows brought a compare of their own, which stopped this one.
        if (stop.IsCancellationRequested || _disposed)
        {
            return;
        }

        if (!Shows(LeftPane, leftPlace) || !Shows(RightPane, rightPlace))
        {
            // The panes were swapped: the rows moved along and nothing was read, so nothing else compares again.
            _ = ShowComparedAsync();
            return;
        }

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

        // A row under a mouse button is being marked or dragged by the user right now.
        if (first && !LeftPane.HoldsRow && !RightPane.HoldsRow)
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
        _comparing?.Cancel();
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
