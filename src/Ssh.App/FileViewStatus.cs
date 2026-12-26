using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>What the status line says of the selected rows, and where a server's link points (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>How long a server's link is the selected row before the server is asked where it points.</summary>
    private static readonly TimeSpan LinkAskedAfter = TimeSpan.FromMilliseconds(300);

    /// <summary>Where the servers' links point, each remembered as long as its row is there: read again, a link that changed has a new entry.</summary>
    private readonly ConditionalWeakTable<FileEntry, string> _linkTargets = [];

    /// <summary>One question at a time: a target that does not answer holds one channel, not one for each link passed.</summary>
    private readonly SemaphoreSlim _linkGate = new(1, 1);

    /// <summary>The selected link the server is asked about, also when it gave no answer; null when none is.</summary>
    private FileEntry? _linkAsked;
    private CancellationTokenSource? _linkStop;

    /// <summary>How often the line still says that holding the right button opens the menu, in every file tab since the app started.</summary>
    private static int s_holdHints = 3;

    /// <summary>The line says it now, until the keyboard or the selection moves on.</summary>
    private bool _holdHint;

    /// <summary>A right click marked a row, or the button was <paramref name="held"/> and opened the menu: whoever did that knows.</summary>
    private void OnRightUsed(bool held)
    {
        if (held)
        {
            s_holdHints = 0;
        }

        _holdHint = s_holdHints > 0 && SelectionShown;
        if (_holdHint)
        {
            s_holdHints--;
        }

        if (SelectionShown)
        {
            UpdateStatus();
        }
    }

    /// <summary>A line cut at its end is whole in the tooltip, which is also its help text for a screen reader; one that fits has none.</summary>
    private void ShowWholeLine() => StatusLine.ToolTip =
        StatusLine.ActualWidth > 0 && ProgressNotice.WidthOf(StatusLine, StatusLine.Text) > StatusLine.ActualWidth ? StatusLine.Text : null;

    /// <summary><c> · notes.txt, 4 KB</c>, <c> · 4 selected, 12 KB and 3 folders</c>; empty with nothing selected.</summary>
    private string SelectionWords(FilePane pane)
    {
        IReadOnlyList<FileEntry> selected = pane.Selected;
        FileEntry? unknown = null;
        string words = string.Empty;
        if (selected is [var only])
        {
            string? target = only.LinkTarget;
            if (only.Kind == FileKind.Link && target is null && pane.Side is RemoteFiles { IsConnected: true } && !_linkTargets.TryGetValue(only, out target))
            {
                unknown = only;
            }

            bool sized = only.Kind == FileKind.File || pane.FolderSizes.SizeOf(only.Name) is not null;
            words = $" · {only.Name}" +
                (sized ? $", {FileText.Size(pane.SizeOf(selected))}" : string.Empty) +
                (target is { Length: > 0 } ? $" → {target}" : string.Empty);
        }
        else if (selected.Count > 0)
        {
            // A folder has no size until Space has counted it, and 0 B would say that it is empty.
            int folders = selected.Count(entry => entry.Kind == FileKind.Folder && pane.FolderSizes.SizeOf(entry.Name) is null);
            string uncounted = $"{folders} {(folders == 1 ? "folder" : "folders")}";
            words = folders == selected.Count
                ? $" · {uncounted} selected"
                : $" · {selected.Count} selected, {FileText.Size(pane.SizeOf(selected))}{(folders > 0 ? $" and {uncounted}" : string.Empty)}";
        }

        AskLink(pane, unknown);
        return words;
    }

    /// <summary>
    /// Asks the server where this one selected link points; the line says it when the answer comes. Null: there is
    /// none to ask about, and a question still on its way is given up.
    /// </summary>
    private void AskLink(FilePane pane, FileEntry? link)
    {
        if (ReferenceEquals(link, _linkAsked))
        {
            // Only the line is written anew.
            return;
        }

        _ = _linkStop?.CancelAsync();
        _linkStop = null;
        _linkAsked = link;
        if (link is not null && pane.Side is RemoteFiles files)
        {
            _linkStop = new CancellationTokenSource();
            _ = AskLinkAsync(files, files.Join(pane.Folder, link.Name), link, _linkStop.Token);
        }
    }

    private async Task AskLinkAsync(RemoteFiles files, string path, FileEntry link, CancellationToken stop)
    {
        try
        {
            do
            {
                await Task.Delay(LinkAskedAfter, stop).ConfigureAwait(true);
            }
            while (Keyboard.IsKeyDown(Key.Down) || Keyboard.IsKeyDown(Key.Up) || Keyboard.IsKeyDown(Key.PageDown) || Keyboard.IsKeyDown(Key.PageUp));

            await _linkGate.WaitAsync(stop).ConfigureAwait(true);
            try
            {
                // Not given up on the way: the server would work on, and the next question start beside it.
                string target = await files.LinkTargetAsync(path).ConfigureAwait(true);

                // The same path: a server that follows no links, or says nothing of them.
                _linkTargets.AddOrUpdate(link, target == path ? string.Empty : target);
            }
            finally
            {
                _ = _linkGate.Release();
            }

            if (!_disposed && ReferenceEquals(link, _linkAsked) && SelectionShown)
            {
                UpdateStatus();
            }
        }
        catch (Exception)
        {
            // Nobody awaits this task: nothing may escape it. Another row is selected, or the server does not say:
            // the name stands alone then, and opening the link says why.
        }
    }
}
