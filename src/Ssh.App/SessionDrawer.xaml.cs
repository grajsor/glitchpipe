using System.Windows.Controls;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The saved sessions that slide out of the header's <c>&gt;_ ssh</c> corner
/// (PLAN.md 4.2, DESIGNGUIDE 16.3). The tree arrives with the drawer tasks; the
/// shell is the label, the filter and the message line.
/// </summary>
public partial class SessionDrawer : UserControl
{
    public SessionDrawer()
    {
        InitializeComponent();
    }

    /// <summary>Puts the keyboard in the filter, so a new tab works as a launcher.</summary>
    public void FocusFilter() =>
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DrawerFilter.Focus());
}
