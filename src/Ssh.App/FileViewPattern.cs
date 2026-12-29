using System.Windows;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>Marks files by pattern, and shows counted folders in the status (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The pattern window while it is open, or null.</summary>
    private PatternWindow? _pattern;

    /// <summary>The key that closed a dialog or the favourites may still be held.</summary>
    private bool _closingKeyHeld;

    /// <summary>The status <see cref="UpdateStatus"/> wrote last. A count updates only that line, never a message.</summary>
    private string _selectionStatus = string.Empty;

    /// <summary>True if the line shows the selection, not a message, an edit or the viewer.</summary>
    private bool SelectionShown => StatusLine.Text == _selectionStatus;

    private sealed record PatternWindow(ModalDialog Dialog, PatternPage Page, FilePane Pane, bool Local, string Folder, bool Mark);

    private void OpenPattern(bool mark)
    {
        FilePane pane = _activePane;
        bool local = pane.Side is LocalFiles;
        if (local && pane.Folder.Length == 0)
        {
            ShowStatus("a drive cannot be marked", "Warn");
            return;
        }

        if (_pattern is not null || Window.GetWindow(this) is not Window owner)
        {
            return;
        }

        var page = new PatternPage(mark, LastPatterns.All);
        var dialog = new ModalDialog(owner, page, page.Title, "PatternDialog") { Width = 320, Over = pane };
        _pattern = new PatternWindow(dialog, page, pane, local, pane.Folder, mark);
        page.MarkRequested += MarkPattern;
        page.CancelRequested += () => ClosePattern();
        dialog.Cancelled += () => ClosePattern();
        ShowDialog(dialog, () => ClosePattern(focus: false));
    }

    /// <summary>A pattern that cannot be used keeps the window open.</summary>
    private void MarkPattern(string pattern)
    {
        if (_pattern is not { } window)
        {
            return;
        }

        // The pattern is read as the pane's filter reads it, but that accepts any text and a path would match nothing.
        // So it is checked too.
        NameFilter filter = NameFilter.Parse(pattern);
        if (!FileFilter.TryParse(string.Empty, pattern, out _, out string? problem) || filter.IsEmpty)
        {
            window.Page.ShowProblem(problem ?? "the pattern is empty");
            return;
        }

        ClosePattern();
        FilePane pane = window.Pane;
        if (!IsSide(pane.Side, window.Local) || !string.Equals(pane.Folder, window.Folder, StringComparison.Ordinal))
        {
            // A folder was still opening, or a reconnect took the pane home.
            ShowStatus("the pane shows another folder now · nothing was marked", "Warn");
            return;
        }

        LastPatterns.Add(pattern);
        if (pane.MarkFitting(filter, window.Mark))
        {
            UpdateStatus();
        }
        else
        {
            ShowStatus($"nothing fits {pattern}", "Warn");
        }

        if (_viewerOpen)
        {
            // Marking moved the keyboard to a row behind the viewer.
            FocusViewer();
        }
    }

    /// <summary>The keyboard goes back to the pane the window was opened over.</summary>
    private void ClosePattern(bool focus = true)
    {
        if (_pattern is not { } window)
        {
            return;
        }

        _pattern = null;
        TakeDialog(window.Dialog);
        if (!focus || !IsActive)
        {
            return;
        }

        if (_viewerOpen)
        {
            FocusViewer();
            return;
        }

        ActivatePane(window.Pane);
        window.Pane.FocusRow();
    }

    /// <summary>The Enter or Escape that closed a dialog or the favourites, while still held, opens no file and stops no copy.</summary>
    private bool StillCloses(KeyEventArgs e)
    {
        _closingKeyHeld &= e.IsRepeat;
        return _closingKeyHeld;
    }

    private void OnFolderCounted()
    {
        if (SelectionShown)
        {
            UpdateStatus();
        }
    }
}
