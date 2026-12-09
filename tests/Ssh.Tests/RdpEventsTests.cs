using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpEventsTests
{
    // CA1861: the argument arrays are constants here, not per-call allocations.
    private static readonly int[] NoArgs = [];
    private static readonly int[] ReconnectArgs = [2308, 3];
    private static readonly int[] DisconnectedArgs = [3];
    private static readonly int[] FatalErrorArgs = [7];

    [TestMethod]
    public void Auto_reconnecting_is_told_to_continue_automatically()
    {
        var events = new RdpEvents();
        (int Reason, int Attempt)? seen = null;
        events.AutoReconnecting += (reason, attempt) => seen = (reason, attempt);

        int hr = DispatchCall.Invoke(events, RdpEvents.EventsIid, 17, ReconnectArgs, byRef: 1, out int after);

        Assert.AreEqual(0, hr);
        Assert.AreEqual(0, after, "0 is autoReconnectContinueAutomatic; 1 stops reconnecting");
        Assert.AreEqual((2308, 3), seen);
    }

    [TestMethod]
    public void Auto_reconnected_is_delivered()
    {
        var events = new RdpEvents();
        int calls = 0;
        events.AutoReconnected += () => calls++;

        int hr = DispatchCall.Invoke(events, RdpEvents.EventsIid, 33, NoArgs, null, out _);

        Assert.AreEqual(0, hr);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void Disconnected_carries_its_reason()
    {
        var events = new RdpEvents();
        int? reason = null;
        events.Disconnected += value => reason = value;

        int hr = DispatchCall.Invoke(events, RdpEvents.EventsIid, 4, DisconnectedArgs, null, out _);

        Assert.AreEqual(0, hr);
        Assert.AreEqual(3, reason);
    }

    [TestMethod]
    public void Connected_login_complete_and_fatal_error_are_delivered()
    {
        var events = new RdpEvents();
        int connected = 0;
        int loginComplete = 0;
        int? error = null;
        events.Connected += () => connected++;
        events.LoginComplete += () => loginComplete++;
        events.FatalError += value => error = value;

        Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 2, NoArgs, null, out _));
        Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 3, NoArgs, null, out _));
        Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 10, FatalErrorArgs, null, out _));

        Assert.AreEqual(1, connected);
        Assert.AreEqual(1, loginComplete);
        Assert.AreEqual(7, error);
    }

    [TestMethod]
    public void Full_screen_requests_are_delivered()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rdp-full-{Guid.NewGuid():N}.txt");
        try
        {
            RdpTrace.Path = path;
            var events = new RdpEvents();
            int go = 0;
            int leave = 0;
            events.RequestGoFullScreen += () => go++;
            events.RequestLeaveFullScreen += () => leave++;

            Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 8, NoArgs, null, out _));
            Assert.AreEqual(1, go, "raises its event once");
            Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 9, NoArgs, null, out _));
            Assert.AreEqual(1, leave, "raises its event once");
            Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 5, NoArgs, null, out _));
            Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 6, NoArgs, null, out _));

            string[] lines = File.ReadAllLines(path);
            Assert.AreEqual(
                "request-go-full-screen|request-leave-full-screen|enter-full-screen|leave-full-screen",
                string.Join('|', lines.Select(line => line[(line.IndexOf(' ') + 1)..])),
                "the four trace lines");
        }
        finally
        {
            RdpTrace.Path = null;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [TestMethod]
    public void The_trace_records_events()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rdp-events-{Guid.NewGuid():N}.txt");
        try
        {
            RdpTrace.Path = path;
            var events = new RdpEvents();

            Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 17, ReconnectArgs, byRef: 1, out _));
            Assert.AreEqual(0, DispatchCall.Invoke(events, RdpEvents.EventsIid, 33, NoArgs, null, out _));

            string[] lines = File.ReadAllLines(path);
            Assert.AreEqual(2, lines.Length);
            StringAssert.EndsWith(lines[0], "auto-reconnecting reason=2308 attempt=3");
            StringAssert.EndsWith(lines[1], "auto-reconnected");
        }
        finally
        {
            RdpTrace.Path = null;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [TestMethod]
    public void Without_a_trace_path_nothing_is_written()
    {
        RdpTrace.Path = null;

        RdpTrace.Write("x");
    }
}
