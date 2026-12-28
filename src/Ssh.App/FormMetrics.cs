using System.Windows;

namespace Ssh.App;

/// <summary>
/// Sizes of the connection form's grid and the dialog that shows it. The widths themselves are the theme's classes; the
/// window and the Forwards card are sized from these sums.
/// </summary>
internal static class FormMetrics
{
    /// <summary>The label column (144) and the value column (the theme's 500).</summary>
    public const double GridWidth = 644;

    /// <summary>16 padding and a 1 px border on each side.</summary>
    public const double Frame = 34;

    /// <summary>The dialog's width. It leaves room for the scroll bar, so a form field never runs under the bar when it shows.</summary>
    public static double Width => Frame + GridWidth + SystemParameters.VerticalScrollBarWidth;
}
