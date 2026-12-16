using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class OverlayTests
{
    /// <summary>
    /// A closing drawer is still on screen for its slide-out and must take no press. A
    /// Sheet is used because Drawer and Card install a system-wide mouse hook, which a
    /// unit test must not; the fix is in the code every kind passes through.
    /// </summary>
    [TestMethod]
    public void A_closed_overlay_takes_no_press_until_it_opens_again()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var area = new Grid();
                var window = new Window { Content = area, ShowActivated = false };
                var content = new Border();
                var overlay = new Overlay(window, area, content, OverlayKind.Sheet);
                try
                {
                    overlay.Open();
                    Assert.IsTrue(content.IsHitTestVisible, "an open overlay's content takes presses");
                    overlay.Close();
                    Assert.IsFalse(content.IsHitTestVisible, "a closed overlay's content takes no press, also while a drawer still slides out");
                    overlay.Open();
                    Assert.IsTrue(content.IsHitTestVisible, "reopening gives the content its presses back");
                }
                finally
                {
                    overlay.Close();
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the overlay test did not finish");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
