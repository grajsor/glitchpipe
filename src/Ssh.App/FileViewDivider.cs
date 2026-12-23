using System.IO;
using System.Windows;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>The line between the panes and the command line: it drags, and a double-click puts it back (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>The command line's part of the height it shares with the panes, before anyone has moved the line.</summary>
    private const double UsualLineShare = 0.25;

    /// <summary>The pointer and the command line's height when the line was pressed; null when it is not held.</summary>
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

        // Past a smallest height the line stops, and the pointer has to come back to it.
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

    /// <summary>For the next file tab: kept beside the window's place, as state and no setting. 0 is the usual share.</summary>
    private static void KeepLineShare(double share)
    {
        try
        {
            WindowPlacement placement = WindowPlacement.Load() ?? WindowPlacement.Centered(SystemParameters.WorkArea);
            WindowPlacement.Save(placement with { FilesLineShare = share });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The line stays where it was put; only the next tab does not know.
        }
    }
}
