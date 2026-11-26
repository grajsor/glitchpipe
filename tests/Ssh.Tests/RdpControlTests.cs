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

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Run();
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
        Assert.AreEqual(0x24, read["HotKeyFocusReleaseLeft"], "Ctrl+Alt+Home gives the keyboard back to the app");
        Assert.AreEqual(false, read["AllowPromptingForCredentials"],
            "a wrong password ends the tab with a message instead of Windows' credential prompt");
        Assert.AreEqual(125, read["DesktopScaleFactor"]);
        Assert.AreEqual(100, read["DeviceScaleFactor"]);
    }
}
