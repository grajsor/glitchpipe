using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>Shows the selected rows in the status line, and where a server link points (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>How long a server link must be selected before the server is asked where it points.</summary>
    private static readonly TimeSpan LinkAskedAfter = TimeSpan.FromMilliseconds(300);

    /// <summary>The targets are cached as long as the row exists. A reload gives a changed link a new entry.</summary>
    private readonly ConditionalWeakTable<FileEntry, string> _linkTargets = [];

    /// <summary>Only one question runs at a time, so a target that does not answer holds only one channel.</summary>
    private readonly SemaphoreSlim _linkGate = new(1, 1);

    /// <summary>The link that is being or was asked about, even without an answer, or null.</summary>
    private FileEntry? _linkAsked;
    private CancellationTokenSource? _linkStop;

    /// <summary>How many more times the hint to hold the right button is shown. All file tabs share it until the app ends.</summary>
    private static int s_holdHints = 3;

    /// <summary>The line shows the hint until the keyboard or the selection moves.</summary>
    private bool _holdHint;

    /// <summary>
    /// A right click marked a row, or <paramref name="held"/> opened the menu. Someone who held it already knows the
    /// menu.
    /// </summary>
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

    /// <summary>A line that is cut off is shown whole in the tooltip, which is also its help text for a screen reader.</summary>
    private void ShowWholeLine() => StatusLine.ToolTip =
        StatusLine.ActualWidth > 0 && ProgressNotice.WidthOf(StatusLine, StatusLine.Text) > StatusLine.ActualWidth ? StatusLine.Text : null;

    /// <summary>Gives <c> · notes.txt, 4 KB</c> or <c> · 4 selected, 12 KB and 3 folders</c>, or nothing without a selection.</summary>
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
            // A folder that Space has not counted would show 0 B, which would say it is empty.
            int folders = selected.Count(entry => entry.Kind == FileKind.Folder && pane.FolderSizes.SizeOf(entry.Name) is null);
            string uncounted = $"{folders} {(folders == 1 ? "folder" : "folders")}";
            words = folders == selected.Count
                ? $" · {uncounted} selected"
                : $" · {selected.Count} selected, {FileText.Size(pane.SizeOf(selected))}{(folders > 0 ? $" and {uncounted}" : string.Empty)}";
        }

        AskLink(pane, unknown);
        return words;
    }

    /// <summary>The line shows the answer when it comes. A null link gives up a question on its way.</summary>
    private void AskLink(FilePane pane, FileEntry? link)
    {
        if (ReferenceEquals(link, _linkAsked))
        {
            // The same link: only the line is written again.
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
                // It is not cancelled, because the server would go on working and the next question would run beside
                // it.
                string target = await files.LinkTargetAsync(path).ConfigureAwait(true);

                // The same path comes from a server that follows no links, or says nothing about them.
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
            // Nobody awaits this task, so nothing may escape it. If it fails, only the name is shown, and opening the
            // link says why.
        }
    }
}
