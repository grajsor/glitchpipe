using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class TabLifecycleTests
{
    /// <summary>What each call makes of a tab that is Idle, Connecting, Connected, Waiting, Ended and Closed.</summary>
    [TestMethod]
    [DataRow("ConnectStarted", "Connecting,Connecting,Connected,Connecting,Connecting,Closed")]
    [DataRow("Connected", "Connected,Connected,Connected,Waiting,Ended,Closed")]
    [DataRow("Paused", "Idle,Idle,Idle,Idle,Idle,Closed")]
    [DataRow("WaitsForNextTry", "Waiting,Waiting,Waiting,Waiting,Ended,Closed")]
    [DataRow("Ended", "Ended,Ended,Ended,Ended,Ended,Closed")]
    [DataRow("Closed", "Closed,Closed,Closed,Closed,Closed,Closed")]
    public void Every_call_from_every_state(string call, string expected)
    {
        var after = Enum.GetValues<TabPhase>().Select(from =>
        {
            TabLifecycle tab = In(from);
            Call(tab, call);
            return tab.Phase;
        });

        Assert.AreEqual(expected, string.Join(',', after));
    }

    [TestMethod]
    public void Given_up_goes_with_the_next_call()
    {
        foreach (string next in new[] { "ConnectStarted", "Paused", "Ended", "Closed" })
        {
            TabLifecycle tab = In(TabPhase.Waiting);
            tab.Ended(gaveUp: true);
            Assert.IsTrue(tab.GaveUp);

            Call(tab, next);
            Assert.IsFalse(tab.GaveUp, next);
        }
    }

    private static TabLifecycle In(TabPhase phase)
    {
        var tab = new TabLifecycle();
        if (phase is TabPhase.Connecting or TabPhase.Connected or TabPhase.Waiting)
        {
            tab.ConnectStarted();
        }

        switch (phase)
        {
            case TabPhase.Connected:
                tab.Connected();
                break;
            case TabPhase.Waiting:
                tab.WaitsForNextTry();
                break;
            case TabPhase.Ended:
                tab.Ended();
                break;
            case TabPhase.Closed:
                tab.Closed();
                break;
        }

        Assert.AreEqual(phase, tab.Phase);
        return tab;
    }

    private static void Call(TabLifecycle tab, string call)
    {
        switch (call)
        {
            case "ConnectStarted": tab.ConnectStarted(); break;
            case "Connected": tab.Connected(); break;
            case "Paused": tab.Paused(); break;
            case "WaitsForNextTry": tab.WaitsForNextTry(); break;
            case "Ended": tab.Ended(); break;
            case "Closed": tab.Closed(); break;
            default: throw new ArgumentOutOfRangeException(nameof(call), call, null);
        }
    }
}
