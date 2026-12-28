using System.Globalization;
using System.Windows;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Makes the two panes' folders alike (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Wide enough for two files and an arrow on one line.</summary>
    private const double SynchroniseWidth = 960;

    private ModalDialog? _synchroniseDialog;

    private CancellationTokenSource? _synchroniseStop;

    /// <summary>The text last typed in <c>skip</c>, kept for this tab.</summary>
    private string _synchroniseSkip = string.Empty;

    /// <summary>Opens the window that lists what differs and which way it goes.</summary>
    private void OpenSynchronise()
    {
        if (_disposed || LeftPane.HoldsRow || RightPane.HoldsRow)
        {
            return;
        }

        (SyncSide left, SyncSide right) = SyncSides();
        if ((CompareProblem() ?? FolderSync.Problem(left, right, left.Folder, right.Folder)) is { } problem)
        {
            ShowStatus(problem, "Warn");
            return;
        }

        if (_synchroniseDialog is not null || Window.GetWindow(this) is not Window owner)
        {
            return;
        }

        var page = new SynchronisePage(left, right, _synchroniseSkip);
        double width = Math.Min(SynchroniseWidth, owner.ActualWidth - 48);

        // Both folder names must fit, at 8 px a character, without the other words and the ×.
        int each = Math.Max(20, ((int)((width - 70) / 8) - "synchronise  and ".Length) / 2);
        string title = $"synchronise {TitleOf(left, each)} and {TitleOf(right, each)}";
        var dialog = new ModalDialog(owner, page, title, "SynchroniseDialog") { Width = width };
        _synchroniseDialog = dialog;
        page.ReadRequested += () =>
        {
            // What was typed last in skip can ask for this after the window has closed.
            if (ReferenceEquals(_synchroniseDialog, dialog))
            {
                _ = ReadToSynchroniseAsync(page, left, right);
            }
        };
        page.StopRequested += StopReadingToSynchronise;
        page.StartRequested += list =>
        {
            Close();
            Synchronise(list);
        };
        page.CancelRequested += Close;
        dialog.Cancelled += Close;

        // The question is a page over the list, so Escape closes only the question and × closes the window.
        page.AskingChanged += asking =>
        {
            if (asking)
            {
                dialog.ShowPage(page, title);
            }
            else
            {
                dialog.ShowForm();
            }
        };
        dialog.PageBackRequested += () =>
        {
            // The same Escape, if still held, would close the window too.
            dialog.SkipsHeldKey = true;
            page.GoBack();
        };
        dialog.ShowOver();
        page.Read();

        void Close()
        {
            _synchroniseSkip = page.SkipText;
            CloseSynchronise();
        }
    }

    /// <summary>The panes are named by side, or as left and right when both show the same side.</summary>
    private (SyncSide Left, SyncSide Right) SyncSides()
    {
        bool leftLocal = LeftPane.Side is LocalFiles;
        bool rightLocal = RightPane.Side is LocalFiles;
        string Name(bool local, string place) => leftLocal == rightLocal ? place : local ? "this PC" : _files.Name;
        string As(bool local) => !local && _files.CommandUser is { } user ? $" as {user}" : string.Empty;
        return (new SyncSide(leftLocal, LeftPane.Folder, Name(leftLocal, "the left side"), As(leftLocal)),
            new SyncSide(rightLocal, RightPane.Folder, Name(rightLocal, "the right side"), As(rightLocal)));
    }

    private string TitleOf(SyncSide side, int most) =>
        FileText.Shortened(FileWords.Visible(side.Local ? side.Folder : $"{(_files.CommandUser is { } user ? user + "@" : string.Empty)}{_files.Name}:{side.Folder}"), most);

    /// <summary>A reading that is still running is stopped first.</summary>
    private async Task ReadToSynchroniseAsync(SynchronisePage page, SyncSide left, SyncSide right)
    {
        StopReadingToSynchronise();
        var stop = new CancellationTokenSource();
        _synchroniseStop = stop;
        RemoteFiles files = _files;
        void ShowRead(int folders)
        {
            if (!stop.IsCancellationRequested)
            {
                page.ShowReading(folders);
            }
        }

        ShowRead(0);

        // It is made here so that the reports come back on this thread.
        var progress = new Progress<int>(ShowRead);
        bool inside = page.Inside;
        FileFilter skip = page.Skip;
        try
        {
            SyncList list = await Task.Run(() => FolderSync.ReadAsync(left, right, inside, files, progress, stop.Token, _continued, skip), stop.Token).ConfigureAwait(true);
            if (!stop.IsCancellationRequested)
            {
                page.Show(list);
            }
        }
        catch (Exception ex)
        {
            // Nobody awaits this task, so nothing may escape it.
            if (!stop.IsCancellationRequested)
            {
                bool usesServer = !left.Local || !right.Local;
                page.ShowProblem((usesServer && !files.HasConnection) || ex is SshConnectionException or ObjectDisposedException
                    ? "stopped: connection lost"
                    : FileWords.Visible(OneLine(ex.Message)));
            }
        }
    }

    /// <summary>Not Cancel, because the reading would go on, and close its channel, on this thread.</summary>
    private void StopReadingToSynchronise()
    {
        _ = _synchroniseStop?.CancelAsync();
        _synchroniseStop = null;
    }

    private void CloseSynchronise(bool focus = true)
    {
        ModalDialog? dialog = _synchroniseDialog;
        if (dialog is null)
        {
            return;
        }

        StopReadingToSynchronise();
        _synchroniseDialog = null;
        _closingKeyHeld = true;
        dialog.CloseForm();
        if (focus)
        {
            RefreshFocus();
        }
    }

    /// <summary>The tab is closing, so the dialog closes and the reading stops, also a compare's.</summary>
    private void StopSynchronise()
    {
        _ = _comparing?.CancelAsync();
        CloseSynchronise(focus: false);
    }

    /// <summary>Does what the list says. The window has already asked about what is lost.</summary>
    private void Synchronise(SyncList list)
    {
        if (_disposed)
        {
            return;
        }

        if (!(list.Left.Local && list.Right.Local) && !_files.IsConnected)
        {
            ShowStatus($"not connected to {_files.Name} · nothing synchronised", "Warn");
            return;
        }

        SyncCounts counts = list.Count();

        // A folder on this PC that is written to is read again less often meanwhile.
        _copyTargetFolder = counts.ToRight > 0 && list.Right.Local ? list.Right.Folder
            : counts.ToLeft > 0 && list.Left.Local ? list.Left.Folder
            : null;
        BeginWork(
            counts.Copies > 0 ? FileWork.Copy : FileWork.Delete,
            string.Create(CultureInfo.InvariantCulture, $"{(counts.Copies > 0 ? "copying" : "deleting")} {(counts.Copies > 0 ? counts.Copies : counts.Deletes):N0}…"));

        // The folders are read again while copying, and the items the list left out are not counted.
        _ = Queue().Add(list.Items(), CopyOptions.None with { Filter = list.Skip });
    }
}
