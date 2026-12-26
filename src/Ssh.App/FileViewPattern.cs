using System.Windows;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>Marking by pattern, and the counted folders in the status (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The pattern's window while it is open, and what it was opened for.</summary>
    private PatternWindow? _pattern;

    /// <summary>The key that closed a dialog or the favourites may still be held.</summary>
    private bool _closingKeyHeld;

    /// <summary>The status <see cref="UpdateStatus"/> wrote last; a count renews only that, never a message.</summary>
    private string _selectionStatus = string.Empty;

    /// <summary>The line is the selection's: no command's word, edit or viewer stands there.</summary>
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
        dialog.ShowOver();
    }

    /// <summary>Marks, or unmarks, every row that fits, and closes the window; a pattern that cannot be used keeps it open.</summary>
    private void MarkPattern(string pattern)
    {
        if (_pattern is not { } window)
        {
            return;
        }

        // Read as the pane's filter; but that takes every text, and a path would only fit nothing.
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
            // A folder that was still opening, or a reconnect that went home.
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
            // Marking took the keyboard to a row behind it.
            FocusViewer();
        }
    }

    /// <summary>Closes the pattern's window; the keyboard goes back to the pane it was opened over.</summary>
    private void ClosePattern(bool focus = true)
    {
        if (_pattern is not { } window)
        {
            return;
        }

        _pattern = null;
        _closingKeyHeld = true;
        window.Dialog.CloseForm();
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

    /// <summary>
    /// The Enter or Escape that closed a dialog or the favourites, still held: it neither
    /// opens the row's file nor stops a copy.
    /// </summary>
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
