using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpControlTests
{
    [TestMethod]
    public void The_control_loads_and_takes_its_settings()
    {
        if (!RdpControl.IsAvailable)
        {
            Assert.Inconclusive("the Remote Desktop ActiveX control is not registered on this machine");
        }

        RunOnSta(Run);
    }

    [TestMethod]
    public void Only_controlReconnectStarted_counts_as_started()
    {
        Assert.IsTrue(RdpControl.IsReconnectStarted(0), "controlReconnectStarted is 0");
        Assert.IsTrue(RdpControl.IsReconnectStarted(0u));
        Assert.IsTrue(RdpControl.IsReconnectStarted((short)0));
        Assert.IsTrue(RdpControl.IsReconnectStarted(0L));
        Assert.IsFalse(RdpControl.IsReconnectStarted(1), "controlReconnectBlocked is 1");
        Assert.IsFalse(RdpControl.IsReconnectStarted(2u), "another number is not started");
        Assert.IsFalse(RdpControl.IsReconnectStarted(null), "no status is not started");
        Assert.IsFalse(RdpControl.IsReconnectStarted("0"), "a string is not a status");
        Assert.IsFalse(RdpControl.IsReconnectStarted(0.0), "a non-integral number is not a status");
    }

    [TestMethod]
    public void Reconnect_on_a_control_that_is_not_created_is_blocked_not_thrown()
    {
        if (!RdpControl.IsAvailable)
        {
            Assert.Inconclusive("the Remote Desktop ActiveX control is not registered on this machine");
        }

        RunOnSta(() =>
        {
            using var control = new RdpControl();
            Assert.IsFalse(
                control.Reconnect(new RdpFit(800, 600, 100, 100)),
                "a control that was never created cannot start a reconnect, so the resize is blocked");
        });
    }

    [TestMethod]
    public void A_control_that_is_not_created_does_not_throw_from_resize_or_describe()
    {
        if (!RdpControl.IsAvailable)
        {
            Assert.Inconclusive("the Remote Desktop ActiveX control is not registered on this machine");
        }

        RunOnSta(() =>
        {
            using var control = new RdpControl();
            Assert.IsFalse(control.TryUpdateDisplay(new RdpFit(800, 600, 100, 100)));
            Assert.AreEqual("disconnected (reason 2055)", control.DescribeDisconnect(2055));
        });
    }

    private static void RunOnSta(Action test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                test();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "the control test did not finish");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void Run()
    {
        using var form = new Form();
        using var control = new RdpControl();
        form.Controls.Add(control);
        _ = form.Handle;
        _ = control.Handle;
        form.CreateControl();
        control.CreateControl();

        control.Apply(new RdpConnection(
            "host.lan",
            3390,
            "bmr",
            "CORP",
            "pw",
            new RdpSettings { Drives = true, Clipboard = false, Audio = RdpAudio.Off, Keys = RdpKeys.FullScreen },
            new RdpFit(1280, 800, 125, 100)));

        IReadOnlyDictionary<string, object?> read = control.ReadBack();
        Assert.AreEqual("host.lan", read["Server"]);
        Assert.AreEqual(3390, read["RDPPort"]);
        Assert.AreEqual("bmr", read["UserName"]);
        Assert.AreEqual("CORP", read["Domain"]);
        Assert.AreEqual(1280, read["DesktopWidth"]);
        Assert.AreEqual(800, read["DesktopHeight"]);
        Assert.AreEqual(true, read["RedirectDrives"]);
        Assert.AreEqual(false, read["RedirectClipboard"]);
        Assert.AreEqual(true, read["RedirectPrinters"]);
        Assert.AreEqual(false, read["RedirectSmartCards"]);
        Assert.AreEqual(2, read["AudioRedirectionMode"]);
        Assert.AreEqual(2, read["KeyboardHookMode"]);
        Assert.AreEqual(true, read["EnableCredSspSupport"]);
        Assert.AreEqual(2, read["AuthenticationLevel"]);
        Assert.AreEqual(true, read["EnableAutoReconnect"]);
        Assert.AreEqual(RdpControl.MaxReconnectAttempts, read["MaxReconnectAttempts"], "a lost connection gives up after a few tries");
        Assert.AreEqual(false, read["AllowPromptingForCredentials"],
            "a wrong password ends the tab with a message instead of Windows' credential prompt");
        Assert.AreEqual(125, read["DesktopScaleFactor"]);
        Assert.AreEqual(100, read["DeviceScaleFactor"]);
    }
}
