namespace Ssh.App;

/// <summary>The one dialog open over the file tab, and how its feature closes it.</summary>
public partial class FileView
{
    /// <summary>The open dialog, and its feature's close for when the tab closes.</summary>
    private (ModalDialog Dialog, Action Drop)? _open;

    private void ShowDialog(ModalDialog dialog, Action drop)
    {
        _open = (dialog, drop);
        dialog.ShowOver();
    }

    private void TakeDialog(ModalDialog dialog)
    {
        if (_open is not { } open || !ReferenceEquals(open.Dialog, dialog))
        {
            return;
        }

        _open = null;
        _closingKeyHeld = true;
        dialog.CloseForm();
    }

    private void DropDialog()
    {
        if (_open is { } open)
        {
            open.Drop();
        }
    }
}
