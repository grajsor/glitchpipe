using System.Windows;

namespace Ssh.App;

/// <summary>
/// The connection form's grid and the dialog that shows it (UI redo design 1
/// and 10, revised 2026-12-01). The widths themselves are the theme's classes;
/// these are the sums the window and the Forwards card are sized from.
/// </summary>
internal static class FormMetrics
{
    /// <summary>The label column (144) and the value column (the theme's 500).</summary>
    public const double GridWidth = 644;

    /// <summary>16 padding and a 1 px border on each side of the dialog.</summary>
    public const double Frame = 34;

    /// <summary>
    /// The dialog: the frame, the form grid and the scroll bar's gutter, so a
    /// form field never runs under the bar when it shows.
    /// </summary>
    public static double Width => Frame + GridWidth + SystemParameters.VerticalScrollBarWidth;
}
