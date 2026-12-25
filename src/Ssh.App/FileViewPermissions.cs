using System.IO;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Changing the permissions of names on the server (PLAN.md 7.1).</summary>
public partial class FileView
{
    private ModalDialog? _permissionsDialog;

    /// <summary>Stops the change that runs; null when none does.</summary>
    private CancellationTokenSource? _permissionsStop;

    /// <summary>How many names it has done; null when none runs, and once it only reads the panes again.</summary>
    private int? _permissionsDone;

    /// <summary>The count is not shown before this: another line is being read.</summary>
    private long _permissionsShownFrom;

    /// <summary>The status line as the count was last shown on it.</summary>
    private string _permissionsLine = string.Empty;

    /// <summary>Opens the dialog for the pane's selected names.</summary>
    private void OpenPermissions(FilePane pane)
    {
        if (pane.Side is not RemoteFiles)
        {
            ShowStatus("only a server's files have permissions to change", "Warn");
            return;
        }

        if (_permissionsStop is not null)
        {
            ShowStatus("permissions are still being changed", "Warn");
            _permissionsShownFrom = Environment.TickCount64 + 2000;
            return;
        }

        IReadOnlyList<FileEntry> selected = pane.Selected;
        if (selected.Count == 0)
        {
            ShowStatus("nothing selected", "Warn");
            return;
        }

        string folder = pane.Folder;
        string[] links = [.. selected.Where(entry => entry.Kind == FileKind.Link).Select(entry => entry.Name)];
        FileEntry[] entries = [.. selected.Where(entry => entry.Kind != FileKind.Link)];
        if (entries.Length == 0)
        {
            ShowStatus(LinksText(links), "Warn");
            return;
        }

        if (_permissionsDialog is not null || Window.GetWindow(this) is not Window owner)
        {
            return;
        }

        var page = new PermissionsPage(entries);
        var dialog = new ModalDialog(owner, page, page.Title, "PermissionsDialog");
        _permissionsDialog = dialog;
        page.ChangeRequested += (change, inside) =>
        {
            ClosePermissionsDialog();
            _ = ChangePermissionsAsync(folder, entries, links, change, inside);
        };
        page.CancelRequested += () => ClosePermissionsDialog();
        dialog.Cancelled += () => ClosePermissionsDialog();
        dialog.ShowOver();
    }

    private void ClosePermissionsDialog(bool focus = true)
    {
        ModalDialog? dialog = _permissionsDialog;
        if (dialog is null)
        {
            return;
        }

        _permissionsDialog = null;
        _closingKeyHeld = true;
        dialog.CloseForm();
        if (focus)
        {
            RefreshFocus();
        }
    }

    /// <summary>The tab closes: its dialog goes, and the change stops where it is.</summary>
    private void StopPermissions()
    {
        ClosePermissionsDialog(focus: false);

        // Not Cancel: the work would go on, and close its channel, on this thread.
        _ = _permissionsStop?.CancelAsync();
    }

    /// <summary>Escape in a list: the change stops after the names it is at.</summary>
    private void StopChangingPermissions()
    {
        _ = _permissionsStop?.CancelAsync();
        _permissionsShownFrom = 0;
        ShowPermissionsDone();
    }

    /// <summary>How far the change is, and that Escape stops it, while that is what the next Escape does.</summary>
    /// <param name="over">Only the panes are read again: there is nothing left to stop.</param>
    private void ShowPermissionsDone(bool over = false)
    {
        if (_disposed || _permissionsDone is not { } done || Environment.TickCount64 < _permissionsShownFrom)
        {
            return;
        }

        bool stopsNext = !over && !_copying && !_viewerOpen && !_activePane.FilterIsOpen && LeftPane.LateFolder is null && RightPane.LateFolder is null;
        string escape = _permissionsStop is { IsCancellationRequested: true } ? " · stopping" : stopsNext ? " · Esc stops" : string.Empty;
        ShowStatus($"changing permissions · {done} done{escape}", "Dim");
        _permissionsLine = StatusLine.Text;
    }

    /// <summary>A copy that begins has the next Escape, and gives it back when it ends: the line says so at once.</summary>
    private void OnCopyStateForPermissions()
    {
        if (_permissionsDone is not null && StatusLine.Text == _permissionsLine)
        {
            ShowPermissionsDone();
        }
    }

    private async Task ChangePermissionsAsync(string folder, FileEntry[] entries, string[] links, PermissionChange change, bool inside)
    {
        if (_disposed || _permissionsStop is not null)
        {
            return;
        }

        var stop = new CancellationTokenSource();
        _permissionsStop = stop;
        _permissionsShownFrom = 0;
        _permissionsDone = 0;
        RemoteFiles files = _files;
        try
        {
            ShowPermissionsDone();

            // Made here, so its reports come back on this thread.
            var progress = new Progress<int>(done =>
            {
                if (_permissionsDone is not null && ReferenceEquals(_permissionsStop, stop))
                {
                    _permissionsDone = done;
                    ShowPermissionsDone();
                }
            });
            var work = new RemotePermissions(change, inside, ex => IsServerGone(files, ex), progress, stop.Token);
            RemotePermissions.Target[] targets =
                [.. entries.Select(entry => new RemotePermissions.Target(files.Join(folder, entry.Name), entry.Name, entry.Kind == FileKind.Folder))];
            string? ended = null;
            bool stopped = false;
            try
            {
                await Task.Run(() => RunOnOwnChannelAsync(files, work, targets), stop.Token).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // Nobody awaits this task: nothing may escape it. Escape stopped it only when it ended early: one that
                // came as the last name was done is not said.
                stopped = ex is OperationCanceledException && stop.IsCancellationRequested && files.HasConnection;
                ended = stopped ? null
                    : !files.HasConnection || ex is SshConnectionException or ObjectDisposedException ? "connection lost"
                    : OneLine(ex.Message);
            }

            if (!stopped && StatusLine.Text == _permissionsLine)
            {
                ShowPermissionsDone(over: true);
            }

            _permissionsDone = null;
            if (_disposed)
            {
                return;
            }

            if (_files.IsConnected)
            {
                // Both may show the folder, or one that is inside it. First, since a
                // pane that is read again says its selection in the status.
                await Task.WhenAll(new[] { LeftPane, RightPane }.Where(pane => pane.Side is RemoteFiles).Select(pane => pane.ReloadAsync())).ConfigureAwait(true);
            }

            if (!_disposed)
            {
                (string text, string brush) = PermissionsResult(work, stopped, ended, [.. links, .. work.Links]);
                ShowStatus(text, brush);
            }
        }
        finally
        {
            _permissionsDone = null;
            _permissionsStop = null;
        }
    }

    private static async Task RunOnOwnChannelAsync(RemoteFiles files, RemotePermissions work, RemotePermissions.Target[] targets)
    {
        SftpClient channel = files.OpenCopyChannel();
        try
        {
            await work.RunAsync(channel, targets).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                channel.Dispose();
            }
            catch (Exception ex) when (ex is SshException or ObjectDisposedException or IOException)
            {
                // The connection is already gone.
            }
        }
    }

    /// <summary>A server that no longer answers counts as gone: each name would wait out its minute.</summary>
    private static bool IsServerGone(RemoteFiles files, Exception ex) =>
        ex is SshConnectionException or SshOperationTimeoutException or ObjectDisposedException || !files.HasConnection;

    /// <summary>The line at the end; a name that had the mode already is not counted as changed.</summary>
    private static (string Text, string Brush) PermissionsResult(RemotePermissions work, bool stopped, string? ended, string[] links)
    {
        IReadOnlyList<CopyProblem> failed = work.Failed;
        bool bad = ended is not null || failed.Count > 0;
        string text = work.Changed switch
        {
            0 when bad || stopped => "no permissions changed",
            0 => "the permissions were already like that",
            1 => $"permissions of {work.LastChanged} changed",
            _ => $"permissions of {work.Changed} names changed",
        };
        if (stopped)
        {
            text = $"stopped · {text}";
        }
        else if (ended is not null)
        {
            text += $" · stopped: {ended}";
        }

        if (failed.Count > 0)
        {
            text += $" · {failed.Count} failed: {failed[0].Name}: {OneLine(failed[0].Reason)}";
        }

        if (links.Length > 0)
        {
            text += $" · {LinksText(links)}";
        }

        return (text, bad ? "Bad" : links.Length > 0 ? "Warn" : "Dim");
    }

    private static string LinksText(string[] links) => links.Length == 1
        ? $"{links[0]}: a link has no permissions of its own"
        : $"{links.Length} links have no permissions of their own";
}
