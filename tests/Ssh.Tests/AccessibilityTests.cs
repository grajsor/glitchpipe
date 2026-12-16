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
    public void Announce_raises_once_per_changed_text()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                System.Reflection.PropertyInfo? seam = typeof(Ssh.App.Live).GetProperty(
                    "Raised", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                var line = new TextBlock();
                int raised = 0;
                Action<TextBlock> count = _ => raised++;
                seam?.SetValue(null, count);
                try
                {
                    line.Text = "a";
                    Ssh.App.Live.Announce(line);
                    Assert.AreEqual(1, raised, "a is announced");
                    Ssh.App.Live.Announce(line);
                    Assert.AreEqual(1, raised, "a again is not");
                    line.Text = "b";
                    Ssh.App.Live.Announce(line);
                    Assert.AreEqual(2, raised, "b is");
                    line.Text = "";
                    Ssh.App.Live.Announce(line);
                    Assert.AreEqual(2, raised, "empty is silent");
                    line.Text = "b";
                    Ssh.App.Live.Announce(line);
                    Assert.AreEqual(3, raised, "empty reset the dedupe");
                }
                finally
                {
                    seam?.SetValue(null, null);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the announcement test did not finish");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    [TestMethod]
    public void A_routine_message_lets_the_same_message_be_announced_again()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                System.Reflection.PropertyInfo? seam = typeof(Ssh.App.Live).GetProperty(
                    "Raised", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                var line = new TextBlock();
                int raised = 0;
                Action<TextBlock> count = _ => raised++;
                seam?.SetValue(null, count);
                try
                {
                    line.Text = "refused";
                    Ssh.App.Live.Announce(line);
                    Assert.AreEqual(1, raised, "the error is announced");
                    line.Text = "saved nas";
                    Ssh.App.Live.Announce(line, routine: true);
                    Assert.AreEqual(1, raised, "a routine message is not announced");
                    line.Text = "refused";
                    Ssh.App.Live.Announce(line);
                    Assert.AreEqual(2, raised, "the same error after a routine message is announced again");
                }
                finally
                {
                    seam?.SetValue(null, null);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the announcement test did not finish");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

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
            ("NewKeyPage.xaml", "NewKeyMessage"),
            ("InstallKeyPage.xaml", "InstallKeyMessage"),
            ("SettingsPage.xaml", "AgentKeysMessage"),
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
