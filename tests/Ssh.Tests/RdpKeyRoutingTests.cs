using System.Windows;
using System.Windows.Threading;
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
    private const int VkLCtrl = 0xA2;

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

    /// <summary>
    /// D30: Win+L in RDP full screen locks this PC. The Win already sent to the
    /// remote is released there after a Ctrl press (no Start menu), and L, its
    /// repeats and both releases are swallowed here; stopping the hook sends no
    /// second release. The lock is injected: never LockWorkStation in a test.
    /// </summary>
    [TestMethod]
    public void Win_L_locks_here_and_releases_the_remote_win_once()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new Window();
                var sent = new List<string>();
                int locks = 0;
                var hook = new RdpKeyHook(
                    window,
                    () => { },
                    keys =>
                    {
                        sent.AddRange(keys.Select(key => Format(key.ScanCode, key.Extended, key.Up)));
                        return true;
                    },
                    () => locks++);
                hook.StartWithoutHook();
                bool Press(int vk, bool down)
                {
                    (ushort scan, bool extended) = RdpKeyRouting.ScanAndExtended(vk);
                    bool swallowed = hook.ProcessKey(vk, down, scan, extended);
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    return swallowed;
                }

                string winDown = Code(VkLWin, up: false);
                string released = string.Join(", ", winDown, Code(VkLCtrl, up: false), Code(VkLCtrl, up: true), Code(VkLWin, up: true));
                Assert.IsTrue(Press(VkLWin, down: true), "Win goes remote");
                Assert.AreEqual(winDown, string.Join(", ", sent), "Win down reached the remote");
                Assert.IsTrue(Press(VkL, down: true), "Win+L's L is swallowed here");
                Assert.AreEqual(1, locks, "Win+L locks this PC");
                Assert.AreEqual(released, string.Join(", ", sent), "the remote gets a Ctrl press, so no Start menu, and the Win release");
                Assert.IsTrue(Press(VkL, down: true), "a repeat of L is swallowed");
                Assert.IsTrue(Press(VkL, down: false), "L up is swallowed");
                Assert.IsTrue(Press(VkLWin, down: false), "Win up is swallowed: Windows never saw its down");
                hook.Stop("test");
                Assert.AreEqual(1, locks, "one lock for one Win+L");
                Assert.AreEqual(released, string.Join(", ", sent), "no stray release, not even when the hook stops");

                // The hook stops (the lock takes the front) before the queued releases run.
                sent.Clear();
                hook.StartWithoutHook();
                Assert.IsTrue(Press(VkLWin, down: true), "Win goes remote again");
                (ushort lScan, bool lExtended) = RdpKeyRouting.ScanAndExtended(VkL);
                Assert.IsTrue(hook.ProcessKey(VkL, down: true, lScan, lExtended), "Win+L again");
                hook.Stop("left the front");
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Assert.AreEqual(released, string.Join(", ", sent), "the hook stopped right after Win+L: the remote still gets the Ctrl press and the Win release");
                Assert.AreEqual(2, locks, "and this PC still locks");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the hook thread finished");
        if (failure is UnitTestAssertException assertion)
        {
            throw assertion;
        }

        if (failure is not null)
        {
            throw new AssertFailedException(failure.ToString(), failure);
        }
    }

    private static string Code(int vk, bool up)
    {
        (ushort scan, bool extended) = RdpKeyRouting.ScanAndExtended(vk);
        return Format(scan, extended, up);
    }

    private static string Format(ushort scan, bool extended, bool up) => $"{scan:X2}{(extended ? "e" : "")}{(up ? "^" : "v")}";
}
