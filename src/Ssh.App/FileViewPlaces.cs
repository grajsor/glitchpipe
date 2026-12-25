namespace Ssh.App;

/// <summary>Swapping the panes, the same folder in both, and folder back and forward (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>
    /// Each pane shows what the other showed; nothing is listed again and the keyboard
    /// stays. A folder still opening in either pane is given up, as by any newer one.
    /// </summary>
    private void SwapSides()
    {
        if (_disposed || LeftPane.HoldsRow || RightPane.HoldsRow)
        {
            // A row under a mouse button belongs to the pane it was pressed in.
            return;
        }

        FilePane.Shown left = OnThisConnection(LeftPane.TakeShown());
        FilePane.Shown right = OnThisConnection(RightPane.TakeShown());

        // Before the rows: the pane with the keyboard says its new row itself.
        _ = _cursors.Remove(LeftPane, out FilePane.FileRow? leftCursor);
        _ = _cursors.Remove(RightPane, out FilePane.FileRow? rightCursor);
        if (rightCursor is not null)
        {
            _cursors[LeftPane] = rightCursor;
        }

        if (leftCursor is not null)
        {
            _cursors[RightPane] = leftCursor;
        }

        LeftPane.PutShown(right);
        RightPane.PutShown(left);

        // The pane in use last: it stands for its side when both show the same one.
        OnPaneFolderChanged(OtherPane(_activePane));
        OnPaneFolderChanged(_activePane);
        OnPaneChanged(_activePane);
        if (right.ReadAgain)
        {
            _ = LeftPane.ReloadAsync();
        }

        if (left.ReadAgain)
        {
            _ = RightPane.ReloadAsync();
        }
    }

    /// <summary>
    /// A reconnect takes the panes one by one: what one of them still has from the
    /// old connection could land in the pane that is already done.
    /// </summary>
    private FilePane.Shown OnThisConnection(FilePane.Shown shown) =>
        shown.Side is RemoteFiles files && !ReferenceEquals(files, _files)
            ? shown with { Side = _files, ReadAgain = true }
            : shown;

    /// <summary>The last line <see cref="SayOpening"/> wrote.</summary>
    private string _openingStatus = string.Empty;

    /// <summary>
    /// A folder that is not there after half a second is said until it is, the pane in use's
    /// first; then the line is the usual one again. An open viewer's line stays.
    /// </summary>
    private void SayOpening()
    {
        if (_disposed || _viewerOpen)
        {
            return;
        }

        if ((_activePane.LateFolder ?? OtherPane(_activePane).LateFolder) is { } folder)
        {
            ShowStatus($"opening {(folder.Length == 0 ? "the drives" : folder)} …", "Dim");
            _openingStatus = StatusLine.Text;
        }
        else if (StatusLine.Text == _openingStatus)
        {
            UpdateStatus();
        }
    }

    /// <summary>The other pane shows the side and folder of the pane in use; the keyboard stays.</summary>
    private async Task ShowSameFolderAsync()
    {
        FilePane pane = OtherPane(_activePane);
        var wanted = new FolderPlace(_activePane.Side is LocalFiles, _activePane.Folder);
        if (!wanted.Is(pane.Side is LocalFiles, pane.Folder))
        {
            _ = await ShowPlaceAsync(pane, wanted.Local, wanted.Folder).ConfigureAwait(true);
        }
        else if (pane.IsOpening)
        {
            // It is about to leave that very folder: read again, which gives up the one on its way.
            _ = await pane.GoAsync(pane.Folder).ConfigureAwait(true);
        }
    }

    /// <summary>The pane's folder before this one, or the one after it.</summary>
    private async Task GoInHistoryAsync(FilePane pane, bool back)
    {
        if (pane.PlaceBeside(back) is not { } place)
        {
            ShowStatus(back ? "no folder to go back to" : "no folder to go forward to", "Warn");
            return;
        }

        if (ReferenceEquals(place, pane.History.Current))
        {
            // Back and at once forward: the folder shown is read again, which gives
            // up the one on its way and keeps the marks.
            _ = await pane.GoAsync(pane.Folder).ConfigureAwait(true);
            return;
        }

        // While the connection is lost no server folder opens: that says nothing about this one.
        if (await ShowPlaceAsync(pane, place.Local, place.Folder, place).ConfigureAwait(true) is false &&
            (place.Local || _files.IsConnected))
        {
            pane.History.Forget(place);
        }
    }

    /// <summary>
    /// Shows a side and folder in a pane without giving it the keyboard. False: it did
    /// not open, the pane stays as it was and the status says why. Null: a newer folder took over.
    /// </summary>
    private async Task<bool?> ShowPlaceAsync(FilePane pane, bool local, string folder, FolderPlace? place = null, string? row = null)
    {
        if (_disposed)
        {
            return null;
        }

        // Counted as a switch of side, so that the next Alt+F1 goes from the side on its way.
        SideSwitch state = SwitchOf(pane);
        state.Local = local;
        int version = ++state.Version;
        bool? shown = local
            ? await pane.ShowSideAsync(_local, folder, place, row).ConfigureAwait(true)
            : await ShowRemoteSideAsync(pane, folder, place, row).ConfigureAwait(true);
        if (state.Version == version)
        {
            _sideSwitches.Remove(pane);
        }

        return shown;
    }
}
