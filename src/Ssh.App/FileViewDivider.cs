using System.IO;
using System.Windows;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>The line between the panes and the command line can be dragged, and a double-click resets it (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The command line's share of the height before anyone has moved the line.</summary>
    private const double UsualLineShare = 0.25;

    /// <summary>The pointer and the line's height when it was pressed, or null when it is not held.</summary>
    private (double Pointer, double Height)? _dividerPressed;

    private double LineShare
    {
        get => LineRow.Height.Value / (PanesRow.Height.Value + LineRow.Height.Value);
        set
        {
            PanesRow.Height = new GridLength(1 - value, GridUnitType.Star);
            LineRow.Height = new GridLength(value, GridUnitType.Star);
        }
    }

    private void InitDivider()
    {
        LineShare = WindowPlacement.Load()?.FilesLineShare is > 0 and < 1 and double kept ? kept : UsualLineShare;
        Divider.MouseLeftButtonDown += Divider_Pressed;
        Divider.MouseMove += Divider_Moved;
        Divider.MouseLeftButtonUp += (_, _) => Divider.ReleaseMouseCapture();
        Divider.LostMouseCapture += Divider_Released;
    }

    private void Divider_Pressed(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            LineShare = UsualLineShare;
            KeepLineShare(0);
            return;
        }

        if (Divider.CaptureMouse())
        {
            _dividerPressed = (e.GetPosition(this).Y, LineRow.ActualHeight);
        }
    }

    private void Divider_Moved(object sender, MouseEventArgs e)
    {
        if (_dividerPressed is not { } pressed)
        {
            return;
        }

        // The line stops at the smallest height, and the pointer must come back to move it again.
        double both = PanesRow.ActualHeight + LineRow.ActualHeight;
        double most = both - PanesRow.MinHeight;
        if (most >= LineRow.MinHeight)
        {
            LineShare = Math.Clamp(pressed.Height + pressed.Pointer - e.GetPosition(this).Y, LineRow.MinHeight, most) / both;
        }
    }

    private void Divider_Released(object sender, MouseEventArgs e)
    {
        if (_dividerPressed is not { } pressed)
        {
            return;
        }

        _dividerPressed = null;
        if (Math.Abs(LineRow.ActualHeight - pressed.Height) >= 1)
        {
            KeepLineShare(LineShare);
        }
    }

    /// <summary>Saved with the window placement for the next file tab, as state and not a setting. 0 is the usual share.</summary>
    private static void KeepLineShare(double share)
    {
        try
        {
            WindowPlacement.Change(current => (current ?? WindowPlacement.Centered(SystemParameters.WorkArea)) with { FilesLineShare = share });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The line stays where it was put, but the next tab will not know.
        }
    }
}
