using System.Globalization;
using System.Windows;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Making the two panes' folders alike (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Wider than a form: two files and the arrow between them on a line.</summary>
    private const double SynchroniseWidth = 960;

    private ModalDialog? _synchroniseDialog;

    /// <summary>Stops the reading of the folders.</summary>
    private CancellationTokenSource? _synchroniseStop;

    /// <summary>The question before a list's deletes; it can stay open while the user goes on.</summary>
    private Question? _synchroniseQuestion;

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

        TakeBackSynchroniseQuestion();
        var page = new SynchronisePage(left, right);
        double width = Math.Min(SynchroniseWidth, owner.ActualWidth - 48);

        // Both must be seen, whatever their length: 8 px a character, less the words between them and the ×.
        int each = Math.Max(20, ((int)((width - 70) / 8) - "synchronise  and ".Length) / 2);
        string title = $"synchronise {TitleOf(left, each)} and {TitleOf(right, each)}";
        var dialog = new ModalDialog(owner, page, title, "SynchroniseDialog") { Width = width };
        _synchroniseDialog = dialog;
        page.ReadRequested += () => _ = ReadToSynchroniseAsync(page, left, right);
        page.StartRequested += list =>
        {
            CloseSynchronise();
            BeginSynchronise(list);
        };
        page.CancelRequested += () => CloseSynchronise();
        dialog.Cancelled += () => CloseSynchronise();
        dialog.ShowOver();
        _ = ReadToSynchroniseAsync(page, left, right);
    }

    /// <summary>The panes' folders, called by their sides, or by where they stand when both show the same side.</summary>
    private (SyncSide Left, SyncSide Right) SyncSides()
    {
        bool leftLocal = LeftPane.Side is LocalFiles;
        bool rightLocal = RightPane.Side is LocalFiles;
        string Name(bool local, string place) => leftLocal == rightLocal ? place : local ? "this PC" : _files.Name;
        return (new SyncSide(leftLocal, LeftPane.Folder, Name(leftLocal, "the left side")),
            new SyncSide(rightLocal, RightPane.Folder, Name(rightLocal, "the right side")));
    }

    private string TitleOf(SyncSide side, int most) =>
        FileText.Shortened(FileWords.Visible(side.Local ? side.Folder : $"{_files.Name}:{side.Folder}"), most);

    /// <summary>Reads both folders for the window, from the start; a reading that still runs is stopped.</summary>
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

        // Made here, so its reports come back on this thread.
        var progress = new Progress<int>(ShowRead);
        bool inside = page.Inside;
        try
        {
            SyncList list = await Task.Run(() => FolderSync.ReadAsync(left, right, inside, files, progress, stop.Token, _continued), stop.Token).ConfigureAwait(true);
            if (!stop.IsCancellationRequested)
            {
                page.Show(list);
            }
        }
        catch (Exception ex)
        {
            // Nobody awaits this task: nothing may escape it.
            if (!stop.IsCancellationRequested)
            {
                bool usesServer = !left.Local || !right.Local;
                page.ShowProblem((usesServer && !files.HasConnection) || ex is SshConnectionException or ObjectDisposedException
                    ? "stopped: connection lost"
                    : FileWords.Visible(OneLine(ex.Message)));
            }
        }
    }

    /// <summary>Not Cancel: the reading would go on, and close its channel, on this thread.</summary>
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

    /// <summary>The tab closes: its dialog goes, and the reading stops, a compare's too.</summary>
    private void StopSynchronise()
    {
        _ = _comparing?.CancelAsync();
        CloseSynchronise(focus: false);
    }

    /// <summary>Asks before anything is deleted, then does what the list says.</summary>
    private void BeginSynchronise(SyncList list)
    {
        TakeBackSynchroniseQuestion();
        SyncCounts counts = list.Count();
        if (counts.Deletes == 0)
        {
            Synchronise(list, counts);
        }
        else if (Window.GetWindow(this) is MainWindow window)
        {
            _synchroniseQuestion = new Question
            {
                Text = list.Question(counts),
                Action = "Delete",
                OnYes = () => Synchronise(list, counts),
                Tab = this,
                Source = QuestionSource.User,
            };
            window.Ask(_synchroniseQuestion);
        }
    }

    /// <summary>
    /// An earlier list's question goes: it reads the same as the next one's, which would not be
    /// asked then, and Delete would do the old list.
    /// </summary>
    private void TakeBackSynchroniseQuestion()
    {
        if (_synchroniseQuestion is { } question && Window.GetWindow(this) is MainWindow window)
        {
            window.RemoveQuestion(question);
        }

        _synchroniseQuestion = null;
    }

    private void Synchronise(SyncList list, SyncCounts counts)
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

        // This PC's folder that is written to is read again less often meanwhile (vetting G-6).
        _copyTargetFolder = counts.ToRight > 0 && list.Right.Local ? list.Right.Folder
            : counts.ToLeft > 0 && list.Left.Local ? list.Left.Folder
            : null;
        BeginWork(
            counts.Copies > 0 ? FileWork.Copy : FileWork.Delete,
            string.Create(CultureInfo.InvariantCulture, $"{(counts.Copies > 0 ? "copying" : "deleting")} {(counts.Copies > 0 ? counts.Copies : counts.Deletes):N0}…"));
        _ = Queue().Add(list.Items());
    }
}
