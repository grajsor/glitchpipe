using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpKeyRoutingTests
{
    private const int VkLWin = 0x5B;
    private const int VkTab = 0x09;
    private const int VkEscape = 0x1B;
    private const int VkSpace = 0x20;
    private const int VkDelete = 0x2E;
    private const int VkAlt = 0x12;
    private const int VkCtrl = 0x11;
    private const int VkC = 0x43;
    private const int VkR = 0x52;
    private const int VkL = 0x4C;

    [TestMethod]
    public void Only_windows_combinations_go_to_the_remote()
    {
        Assert.IsTrue(RdpKeyRouting.IsSent(VkLWin, altDown: false, ctrlDown: false, winDown: false), "Win alone");
        Assert.IsTrue(RdpKeyRouting.IsSent(VkR, altDown: false, ctrlDown: false, winDown: true), "Win+R");
        Assert.IsTrue(RdpKeyRouting.IsSent(VkTab, altDown: true, ctrlDown: false, winDown: false), "Alt+Tab");
        Assert.IsTrue(RdpKeyRouting.IsSent(VkTab, altDown: true, ctrlDown: false, winDown: false), "Alt+Shift+Tab");
        Assert.IsTrue(RdpKeyRouting.IsSent(VkEscape, altDown: true, ctrlDown: false, winDown: false), "Alt+Esc");
        Assert.IsTrue(RdpKeyRouting.IsSent(VkEscape, altDown: false, ctrlDown: true, winDown: false), "Ctrl+Esc");
        Assert.IsTrue(RdpKeyRouting.IsSent(VkSpace, altDown: true, ctrlDown: false, winDown: false), "Alt+Space");

        Assert.IsFalse(RdpKeyRouting.IsSent(VkR, altDown: false, ctrlDown: false, winDown: false), "R");
        Assert.IsFalse(RdpKeyRouting.IsSent(VkAlt, altDown: true, ctrlDown: false, winDown: false), "Alt alone");
        Assert.IsFalse(RdpKeyRouting.IsSent(VkC, altDown: false, ctrlDown: true, winDown: false), "Ctrl+C");
        Assert.IsFalse(RdpKeyRouting.IsSent(VkDelete, altDown: true, ctrlDown: true, winDown: false), "Ctrl+Alt+Del");
        Assert.IsFalse(RdpKeyRouting.IsSent(VkL, altDown: false, ctrlDown: false, winDown: true), "Win+L");

        Assert.AreEqual(
            RdpKeyRoute.Remote,
            RdpKeyRouting.Route(VkLWin, down: true, altDown: false, ctrlDown: false, winDown: false),
            "Win down goes remote");
        Assert.AreEqual(
            RdpKeyRoute.Remote,
            RdpKeyRouting.Route(VkLWin, down: false, altDown: false, ctrlDown: false, winDown: true),
            "Win up stays remote with the held state even when the window lost full screen");
        Assert.AreEqual(
            RdpKeyRoute.Remote,
            RdpKeyRouting.Route(VkR, down: false, altDown: false, ctrlDown: false, winDown: true),
            "the R up of Win+R stays remote with the held state");
        Assert.AreEqual(
            RdpKeyRoute.Here,
            RdpKeyRouting.Route(VkC, down: true, altDown: false, ctrlDown: true, winDown: false),
            "Ctrl+C stays here");
    }
}
