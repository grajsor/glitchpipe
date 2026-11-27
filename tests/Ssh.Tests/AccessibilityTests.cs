using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class AccessibilityTests
{
    [TestMethod]
    public void LiveSetting_polite_is_read_by_the_wpf_peer()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var text = new TextBlock { Text = "status" };
                AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
                var peer = new TextBlockAutomationPeer(text);
                Assert.AreEqual(AutomationLiveSetting.Polite, peer.GetLiveSetting());
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the WPF peer test did not finish");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
