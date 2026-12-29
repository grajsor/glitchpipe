namespace Ssh.App;

/// <summary>Swaps the panes, shows the same folder in both, and goes back and forward (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>Swaps what the panes show without listing again, and the keyboard stays. A folder still opening is given up.</summary>
    private void SwapSides()
    {
        if (_disposed || LeftPane.HoldsRow || RightPane.HoldsRow)
        {
            // A row being pressed belongs to the pane it was pressed in.
            return;
        }

        FilePane.Shown left = OnThisConnection(LeftPane.TakeShown());
        FilePane.Shown right = OnThisConnection(RightPane.TakeShown());

        // The cursors move before the rows, so that the pane with the keyboard announces its new row itself.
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

        // The active pane comes last, so it stands for its side when both show the same one.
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

    /// <summary>A reconnect updates the panes one at a time, so old data from one pane could land in a pane already updated.</summary>
    private FilePane.Shown OnThisConnection(FilePane.Shown shown)
    {
        if (shown.Now.Side is not RemoteFiles files || ReferenceEquals(files, _files))
        {
            return shown;
        }

        PaneContent now = shown.Now.Copy();
        now.Side = _files;
        return shown with { Now = now, ReadAgain = true };
    }

    /// <summary>
    /// Says after half a second that a folder is opening, then shows the usual line or why it failed. An open viewer's
    /// line stays, and so does the active pane's message while only the other pane opens.
    /// </summary>
    private void SayOpening()
    {
        if (!_disposed && !_viewerOpen && (_activePane.LateFolder is not null || SelectionShown))
        {
            UpdateStatus();
        }
    }

    /// <summary>The keyboard stays where it is.</summary>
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
            // The pane is about to leave that folder, so it is read again, which gives up the pending one.
            _ = await pane.GoAsync(pane.Folder).ConfigureAwait(true);
        }
    }

    private async Task GoInHistoryAsync(FilePane pane, bool back)
    {
        if (pane.PlaceBeside(back) is not { } place)
        {
            ShowStatus(back ? "no folder to go back to" : "no folder to go forward to", "Warn");
            return;
        }

        if (ReferenceEquals(place, pane.History.Current))
        {
            // Back and at once forward reads the shown folder again, which gives up the pending one and keeps the
            // marks.
            _ = await pane.GoAsync(pane.Folder).ConfigureAwait(true);
            return;
        }

        // While the connection is lost, a folder that does not open says nothing about itself.
        if (await ShowPlaceAsync(pane, place.Local, place.Folder, place).ConfigureAwait(true) is false &&
            (place.Local || _files.IsConnected))
        {
            pane.History.Forget(place);
        }
    }

    /// <summary>
    /// Does not give the pane the keyboard. False means it did not open, the pane is unchanged and the status says why.
    /// Null means a newer folder took over.
    /// </summary>
    private async Task<bool?> ShowPlaceAsync(FilePane pane, bool local, string folder, FolderPlace? place = null, string? row = null)
    {
        if (_disposed)
        {
            return null;
        }

        // This counts as a switch of side, so an older one still on its way ends here.
        SideSwitch state = SwitchOf(pane);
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
