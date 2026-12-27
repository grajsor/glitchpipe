using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>Names and paths on the clipboard and the command line, and a new file (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The selected rows' names or whole paths on the clipboard, one a line.</summary>
    private void CopyNames(bool paths)
    {
        FilePane pane = _activePane;
        List<string> names = SelectedInOrder(pane);
        string text;
        string done;
        if (names.Count > 0)
        {
            text = ClipboardLines(paths ? names.Select(name => pane.Side.Join(pane.Folder, name)) : names);
            string what = paths ? "path" : "name";
            done = names.Count == 1 ? $"copied the {what} of {names[0]}" : $"copied {names.Count} {what}s";
        }
        else if (!paths)
        {
            ShowStatus("select a file to copy its name", "Warn");
            return;
        }
        else if (pane.Folder.Length == 0)
        {
            ShowStatus("select a drive to copy its path", "Warn");
            return;
        }
        else
        {
            text = pane.Folder;
            done = $"copied the path of {pane.Folder}";
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            ShowStatus("another program holds the clipboard · nothing was copied", "Warn");
            return;
        }

        ShowStatus(done, "Dim");
    }

    /// <summary>One a line and none after the last, exactly as they are.</summary>
    internal static string ClipboardLines(IEnumerable<string> lines) => string.Join("\r\n", lines);

    /// <summary>The selected names in the list's order; the selection itself is in the order it was made.</summary>
    private static List<string> SelectedInOrder(FilePane pane) => [.. SelectedEntries(pane).Select(entry => entry.Name)];

    private static List<FileEntry> SelectedEntries(FilePane pane)
    {
        var selected = new HashSet<object>(pane.List.SelectedItems.Cast<object>(), ReferenceEqualityComparer.Instance);
        return selected.Count == 0
            ? []
            : [.. pane.List.Items.OfType<FilePane.FileRow>().Where(row => !row.IsUp && selected.Contains(row)).Select(row => row.Entry)];
    }

    /// <summary>The selected names at the command line's caret, quoted as the line needs them.</summary>
    private void NamesToLine()
    {
        List<string> names = SelectedInOrder(_activePane);
        if (names.Count == 0)
        {
            ShowStatus("select a file to put its name on the command line", "Warn");
            return;
        }

        var quoted = new List<string>(names.Count);
        var refused = new List<string>();
        foreach (string name in names)
        {
            if (FileWords.Quote(name) is { } word)
            {
                quoted.Add(word);
            }
            else
            {
                refused.Add(name);
            }
        }

        Console.InsertNames(quoted);
        if (refused.Count > 0)
        {
            string which = refused.Count == 1 ? refused[0] : $"{refused.Count} names";
            ShowStatus($"{which}: cannot be typed on the command line", "Warn");
        }
    }

    /// <summary>
    /// Goes to the terminal this tab's files belong to, with the line that takes its shell to the pane's folder typed
    /// there. Enter is the user's: a line begun before, or a program that reads what is typed, is seen only there.
    /// </summary>
    private void OpenTerminalHere(FilePane pane)
    {
        if (pane.Side is not RemoteFiles)
        {
            ShowStatus("only a server's folder can be opened in the terminal", "Warn");
            return;
        }

        if (FileWords.ShellLine(pane.Folder) is not { } line)
        {
            ShowStatus($"{pane.Folder}: cannot be typed into a shell", "Warn");
            return;
        }

        string? refusal = _terminalClosed || !Terminal.IsOnServerOf(_files) ? SessionView.NoShell : Terminal.TypeForUser(line);
        if (refusal is not null)
        {
            ShowStatus($"{refusal} · nothing was typed", "Warn");
            return;
        }

        MainWindow.GoTo(Terminal);
    }

    /// <summary>Makes an empty file and opens it as F4 does; one that is there already opens as it is.</summary>
    private async Task MakeAndEditAsync(FilePane pane, IFileSide side, string folder, string name)
    {
        // At once, not when the server has answered: the user may have gone on by then.
        pane.FocusList();
        bool local = side is LocalFiles;
        bool StillThere() => !_disposed && pane.Shows(local, folder);
        string openFolder = folder;
        FileEntry entry;
        bool made;
        try
        {
            (entry, made) = await side.MakeFileAsync(folder, name).ConfigureAwait(true);
            if (entry.Kind == FileKind.Link)
            {
                (openFolder, entry) = await FollowLinkAsync(side, folder, entry).ConfigureAwait(true) ??
                    throw new IOException("already there");
            }

            if (_disposed)
            {
                return;
            }

            await ReloadSideAsync(local, StillThere() ? pane : null, name).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException or ObjectDisposedException or InvalidOperationException)
        {
            ShowStatus($"{name}: {OneLine(ex.Message)}", "Bad");
            NameAgain(pane, side, folder, NameMode.NewFile, entry: null, name);
            return;
        }

        // Whoever has opened another folder or closed the tab meanwhile gets no editor.
        if (StillThere())
        {
            await EditAsync(side, openFolder, entry, made).ConfigureAwait(true);
        }
    }
}
