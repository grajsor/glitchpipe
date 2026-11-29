using System.IO;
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
    public void Message_lines_are_polite_live_regions()
    {
        (string File, string Id)[] lines =
        [
            ("SessionView.xaml", "MessageLine"),
            ("SessionDrawer.xaml", "DrawerMessage"),
            ("SettingsPage.xaml", "SettingsMessage"),
            ("ImportSheet.xaml", "ImportMessage"),
            ("ExportSheet.xaml", "ExportMessage"),
        ];
        foreach ((string file, string id) in lines)
        {
            var document = System.Xml.Linq.XDocument.Load(Path.Combine(FixtureHost.RepoRoot, "src", "Ssh.App", file));
            System.Xml.Linq.XElement? element = document.Descendants().FirstOrDefault(candidate =>
                candidate.Attributes().Any(attribute =>
                    attribute.Name.LocalName == "AutomationProperties.AutomationId" && attribute.Value == id));
            Assert.IsNotNull(element, $"{file}: {id}");
            string? live = element.Attributes()
                .FirstOrDefault(attribute => attribute.Name.LocalName == "AutomationProperties.LiveSetting")
                ?.Value;
            Assert.AreEqual("Polite", live, $"{file}: {id} is polite");
        }
    }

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
