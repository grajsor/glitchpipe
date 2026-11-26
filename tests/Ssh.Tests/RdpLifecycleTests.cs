using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpLifecycleTests
{
    [TestMethod]
    public void A_drop_that_reconnects_comes_back()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.AutoReconnecting(1);
        observed.Life.AutoReconnecting(2);
        observed.Life.AutoReconnected();

        Assert.AreEqual("Connected,Reconnecting,Reconnecting,Connected", observed.PhaseText);
        Assert.AreEqual(0, observed.Life.ReconnectAttempt);
        Assert.AreEqual(0, observed.Ends.Count, "a drop that comes back does not end the tab");
        Assert.IsTrue(observed.Life.CanResize);
    }

    [TestMethod]
    public void A_drop_that_gives_up_ends_the_tab()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.AutoReconnecting(1);
        observed.Life.AutoReconnecting(2);
        observed.Life.Disconnected(2308, "The connection was lost.");

        Assert.AreEqual(1, observed.Ends.Count);
        Assert.AreEqual("The connection was lost.|failed", observed.EndedText);
        Assert.AreEqual(RdpPhase.Ended, observed.Life.Phase);
        Assert.IsFalse(observed.Life.CanResize);
        Assert.AreEqual(0, observed.Life.ReconnectAttempt);
    }

    [TestMethod]
    public void Login_complete_after_reconnecting_counts_as_back()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.AutoReconnecting(1);
        observed.Life.LoggedIn();

        Assert.AreEqual(RdpPhase.Connected, observed.Life.Phase);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(3, false)]
    [DataRow(2308, true)]
    [DataRow(516, true)]
    [DataRow(0, true)]
    public void Reasons_one_to_three_are_a_normal_end(int reason, bool failed)
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.Disconnected(reason, "x");

        Assert.AreEqual(1, observed.Ends.Count);
        Assert.AreEqual(failed, observed.Ends[0].Failed);
    }

    [TestMethod]
    public void A_refused_connection_ends_while_connecting()
    {
        var observed = new Observed();

        observed.Life.Disconnected(516, "Remote Desktop can't connect.");

        Assert.AreEqual("Remote Desktop can't connect.|failed", observed.EndedText);
        Assert.AreEqual(RdpPhase.Ended, observed.Life.Phase);
    }

    [TestMethod]
    [DataRow(RdpPhase.Connecting)]
    [DataRow(RdpPhase.Connected)]
    [DataRow(RdpPhase.Reconnecting)]
    [DataRow(RdpPhase.ResizeReconnecting)]
    public void A_fatal_error_ends_from_every_live_phase(RdpPhase phase)
    {
        var observed = new Observed();
        DriveTo(observed.Life, phase);

        observed.Life.FatalError("boom");

        Assert.AreEqual("boom|failed", observed.EndedText);
        Assert.AreEqual(RdpPhase.Ended, observed.Life.Phase);
    }

    [TestMethod]
    public void Nothing_ends_twice()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.Disconnected(3, "a");
        observed.Life.Disconnected(3, "b");
        observed.Life.FatalError("c");

        Assert.AreEqual(1, observed.Ends.Count);
        Assert.AreEqual("a|closed", observed.EndedText);
    }

    [TestMethod]
    public void Closing_is_quiet()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.Close();
        observed.Life.Disconnected(1, "x");
        observed.Life.FatalError("y");

        Assert.AreEqual(0, observed.Ends.Count);
        Assert.AreEqual(RdpPhase.Ended, observed.Life.Phase);
        Assert.AreEqual("Connected", observed.PhaseText, "Close raises no PhaseChanged");
    }

    [TestMethod]
    public void A_resize_reconnect_keeps_the_tab()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.ResizeReconnectStarted();
        observed.Life.Disconnected(1, "x");

        Assert.AreEqual(RdpPhase.ResizeReconnecting, observed.Life.Phase);
        Assert.AreEqual(0, observed.Ends.Count);

        observed.Life.LoggedIn();

        Assert.AreEqual(RdpPhase.Connected, observed.Life.Phase);
    }

    [TestMethod]
    public void A_resize_reconnect_that_never_returns_ends()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.ResizeReconnectStarted();
        observed.Life.ResizeReconnectTimedOut("could not reconnect at 1200×800");

        Assert.AreEqual("could not reconnect at 1200×800|failed", observed.EndedText);
        Assert.AreEqual(RdpPhase.Ended, observed.Life.Phase);
    }

    [TestMethod]
    public void A_resize_reconnect_can_become_an_auto_reconnect()
    {
        var observed = new Observed();

        observed.Life.LoggedIn();
        observed.Life.ResizeReconnectStarted();
        observed.Life.AutoReconnecting(1);

        Assert.AreEqual(RdpPhase.ResizeReconnecting, observed.Life.Phase, "attempt 1 is the resize itself");
        Assert.AreEqual("Connected,ResizeReconnecting", observed.PhaseText);

        observed.Life.AutoReconnecting(2);

        Assert.AreEqual(RdpPhase.Reconnecting, observed.Life.Phase, "attempt 2 is the control reconnecting");
        Assert.AreEqual(2, observed.Life.ReconnectAttempt);

        observed.Life.Disconnected(2308, "lost");

        Assert.AreEqual("lost|failed", observed.EndedText);

        var stopped = new Observed();
        stopped.Life.LoggedIn();
        stopped.Life.ResizeReconnectStarted();
        stopped.Life.AutoReconnecting(1);
        stopped.Life.AutoReconnecting(2);
        stopped.Life.StopReconnecting();

        Assert.AreEqual("you stopped reconnecting|closed", stopped.EndedText);
    }

    [TestMethod]
    public void Resizing_only_while_connected()
    {
        var life = new RdpLifecycle();

        Assert.IsFalse(life.CanResize, "Connecting");

        life.LoggedIn();
        Assert.IsTrue(life.CanResize, "Connected");

        life.AutoReconnecting(1);
        Assert.IsFalse(life.CanResize, "Reconnecting");

        life.LoggedIn();
        life.ResizeReconnectStarted();
        Assert.IsFalse(life.CanResize, "ResizeReconnecting");

        life.FatalError("x");
        Assert.IsFalse(life.CanResize, "Ended");
    }

    [TestMethod]
    public void Descriptions_are_one_line()
    {
        var collapsed = new Observed();
        collapsed.Life.LoggedIn();
        collapsed.Life.Disconnected(3, "The remote\r\nsession   ended. ");
        Assert.AreEqual("The remote session ended.|closed", collapsed.EndedText);

        var emptyDisconnect = new Observed();
        emptyDisconnect.Life.LoggedIn();
        emptyDisconnect.Life.Disconnected(3, string.Empty);
        Assert.AreEqual("disconnected (reason 3)|closed", emptyDisconnect.EndedText);

        var emptyFatal = new Observed();
        emptyFatal.Life.FatalError(string.Empty);
        Assert.AreEqual("the remote desktop failed|failed", emptyFatal.EndedText);
    }

    /// <summary>
    /// Windows describes a log-off or a disconnect from inside the session
    /// (reason 2, extended 12 or 11, seen 2026-11-26 on Windows 11) as "An
    /// internal error has occurred."; a normal end is worded from its extended
    /// reason instead.
    /// </summary>
    [TestMethod]
    [DataRow(12, "you signed out of the remote session")]
    [DataRow(11, "the remote session was disconnected from inside it")]
    [DataRow(5, "another connection took over the remote session")]
    [DataRow(3, "the remote session was disconnected after being idle")]
    [DataRow(2, "the remote session was signed out")]
    [DataRow(1, "the remote session was disconnected")]
    [DataRow(0, "the remote session ended")]
    public void A_normal_end_is_worded_from_its_extended_reason(int extended, string expected) =>
        Assert.AreEqual(expected, RdpLifecycle.NormalEndText(extended));

    /// <summary>Windows has no description for reason 2055 (logon failed, seen 2026-11-26).</summary>
    [TestMethod]
    public void A_rejected_logon_says_login_failed() =>
        Assert.AreEqual("login failed", RdpLifecycle.FailureText(2055));

    [TestMethod]
    public void Other_failures_keep_windows_words() =>
        Assert.IsNull(RdpLifecycle.FailureText(516));

    [TestMethod]
    public void An_unknown_extended_reason_leaves_the_wording_to_windows() =>
        Assert.IsNull(RdpLifecycle.NormalEndText(4360));

    [TestMethod]
    public void Cancelling_a_reconnect_closes_the_tab()
    {
        var observed = new Observed();
        observed.Life.LoggedIn();
        observed.Life.AutoReconnecting(1);
        observed.Life.StopReconnecting();
        Assert.AreEqual("you stopped reconnecting|closed", observed.EndedText);
        Assert.AreEqual(RdpPhase.Ended, observed.Life.Phase);

        // The disconnect the cancel causes does not end the tab twice.
        observed.Life.Disconnected(1, "x");
        Assert.AreEqual(1, observed.Ends.Count);
    }

    [TestMethod]
    [DataRow(RdpPhase.Connecting)]
    [DataRow(RdpPhase.Connected)]
    [DataRow(RdpPhase.ResizeReconnecting)]
    public void Cancelling_outside_a_reconnect_does_nothing(RdpPhase phase)
    {
        var observed = new Observed();
        DriveTo(observed.Life, phase);
        observed.Life.StopReconnecting();
        Assert.AreEqual(phase, observed.Life.Phase);
        Assert.AreEqual(string.Empty, observed.EndedText);
    }

    private static void DriveTo(RdpLifecycle life, RdpPhase phase)
    {
        switch (phase)
        {
            case RdpPhase.Connecting:
                break;
            case RdpPhase.Connected:
                life.LoggedIn();
                break;
            case RdpPhase.Reconnecting:
                life.LoggedIn();
                life.AutoReconnecting(1);
                break;
            case RdpPhase.ResizeReconnecting:
                life.LoggedIn();
                life.ResizeReconnectStarted();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(phase), phase, "no setup for this phase");
        }
    }

    private sealed class Observed
    {
        public Observed()
        {
            Life.PhaseChanged += Phases.Add;
            Life.Ended += Ends.Add;
        }

        public RdpLifecycle Life { get; } = new();

        public List<RdpPhase> Phases { get; } = [];

        public List<RdpEnd> Ends { get; } = [];

        public string PhaseText => string.Join(",", Phases);

        public string EndedText =>
            string.Join(",", Ends.Select(end => $"{end.Message}|{(end.Failed ? "failed" : "closed")}"));
    }
}
