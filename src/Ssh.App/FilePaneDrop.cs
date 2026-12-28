using System.IO;
using System.Net.Sockets;
using System.Windows;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Where a drop on the list goes: into the folder whose row it is on, else into the folder shown (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>Lights the drop's row as on hover, which a drag does not do.</summary>
    public static readonly DependencyProperty TakesDropProperty = DependencyProperty.RegisterAttached(
        "TakesDrop",
        typeof(bool),
        typeof(FilePane),
        new PropertyMetadata(false));

    private FileRow? _dropRow;

    /// <summary>Set once the drag has looked at the current rows: a drop goes where that look said.</summary>
    private bool _dropSeen;

    /// <summary>The dragged data, held weakly because another program may be waiting for its release.</summary>
    private readonly WeakReference<IDataObject> _dropData = new(null!);

    /// <summary>The link a drag was over last, and whether it leads to a folder; null while that is not known.</summary>
    private FileRow? _dropLink;
    private bool? _dropLinkIsFolder;

    public static bool GetTakesDrop(DependencyObject row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return (bool)row.GetValue(TakesDropProperty);
    }

    public static void SetTakesDrop(DependencyObject row, bool value)
    {
        ArgumentNullException.ThrowIfNull(row);
        row.SetValue(TakesDropProperty, value);
    }

    /// <summary>The returned row is null for the folder shown.</summary>
    private (DragDropEffects Effect, string Folder, FileRow? Row) DropPlace(DragEventArgs e)
    {
        DragDropEffects effect = EffectFor(e);
        FileRow? row = effect == DragDropEffects.None ? null : RowAt(e.OriginalSource);
        bool? isFolder = row is null ? false : LeadsToFolder(row);
        if (row is null || isFolder == false)
        {
            return (effect, Folder, null);
        }

        // No target for a link still being checked, the drive list above a drive's root,
        // or a name ending with a dot, for which Windows would take the neighbour.
        string? into = isFolder is null ? null
            : row.IsUp ? Side.Parent(Folder)
            : Side is LocalFiles && FileNames.LeadsToNeighbour(row.Entry.Name) is not null ? null
            : Side.Join(Folder, row.Entry.Name);
        if (string.IsNullOrEmpty(into))
        {
            OleDrag.ShowsMove = false;
            return (DragDropEffects.None, Folder, null);
        }

        return (effect, into, row);
    }

    private void ForgetDrop()
    {
        LightDrop(null);
        _dropSeen = false;
        _dropLink = null;
    }

    /// <summary>Lights only this row; null lights none.</summary>
    private void LightDrop(FileRow? row)
    {
        if (ReferenceEquals(_dropRow, row))
        {
            return;
        }

        if (_dropRow is not null)
        {
            _dropRow.TakesDrop = false;
        }

        _dropRow = row;
        if (row is not null)
        {
            row.TakesDrop = true;
        }
    }

    /// <summary>True for a folder or a link to one; null while a link is being checked.</summary>
    private bool? LeadsToFolder(FileRow row)
    {
        if (row.Entry.Kind != FileKind.Link)
        {
            return row.IsFolder;
        }

        if (!ReferenceEquals(_dropLink, row))
        {
            // The drag asks over and over while on the row, so a later ask gets the answer.
            _dropLink = row;
            _dropLinkIsFolder = null;
            _ = AskDropLinkAsync(row, Side, Side.Join(Folder, row.Entry.Name));
        }

        return _dropLinkIsFolder;
    }

    private async Task AskDropLinkAsync(FileRow row, IFileSide side, string path)
    {
        bool folder = false;
        try
        {
            folder = side is RemoteFiles remote
                ? await remote.IsFolderAsync(await remote.RealFolderAsync(path).ConfigureAwait(true)).ConfigureAwait(true)
                : await Task.Run(() => Directory.Exists(LocalCopy.FinalPath(path))).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or InvalidOperationException or
            ArgumentException or NotSupportedException or SocketException)
        {
            // It leads nowhere, or where this user may not go.
        }

        if (ReferenceEquals(_dropLink, row))
        {
            _dropLinkIsFolder = folder;
        }
    }
}
