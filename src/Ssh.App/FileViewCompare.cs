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
        ShowCompared(again: false);
        LeftPane.MarkSigned();
        RightPane.MarkSigned();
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
            ShowCompared(again: true);
        }
        else
        {
            EndCompare();
        }
    }

    private void ShowCompared(bool again)
    {
        (PaneSign[] left, PaneSign[] right, FolderCounts counts) = FolderCompare.Compare(
            LeftPane.Entries,
            RightPane.Entries,
            ignoreCase: LeftPane.Side is LocalFiles || RightPane.Side is LocalFiles);
        LeftPane.ShowSigns(left);
        RightPane.ShowSigns(right);
        Compared.Show(counts);

        // A copy into the folder has it read again every 2 s: said once it is over.
        if (!again || !_copying)
        {
            Compared.Announce(again);
        }
    }

    /// <summary>The signs and the row go; the marks stay.</summary>
    private void EndCompare()
    {
        bool hadKeyboard = Compared.IsKeyboardFocusWithin;
        _compared = null;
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
