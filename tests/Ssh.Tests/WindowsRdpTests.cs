using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The RDP behaviour only a real Windows host shows: the control's own
/// auto-reconnect and give-up, the logon after connect, log-off reasons, a
/// wrong password, the resize paths, and a tunnel through a jump host. The
/// published exe drives a real host like the acceptance tests do; a
/// <see cref="TcpRelay"/> in front of the host makes the network drops.
/// Opt-in (ACCEPTANCE.md, "Against a real Windows host"):
/// <list type="bullet">
/// <item><c>SSH_ACCEPTANCE_EXE</c>: the published <c>GlitchPipe.exe</c>.</item>
/// <item><c>SSH_WINRDP_HOST</c>, <c>SSH_WINRDP_USER</c>, <c>SSH_WINRDP_PASSWORD</c>:
/// a Windows host on 3389 and a local account whose session may be logged off.</item>
/// <item><c>SSH_WINRDP_DOMAIN_USER</c> (optional): the same account as <c>DOMAIN\user</c>
/// (for a local account, <c>COMPUTERNAME\user</c>).</item>
/// <item><c>SSH_WINRDP_JUMP</c> (optional): <c>user@host</c> of an SSH server that
/// reaches the host, with <c>SSH_WINRDP_JUMP_HOSTKEY</c> (<c>type base64</c>),
/// <c>SSH_WINRDP_JUMP_KEY</c> (a key file) and, for an encrypted key,
/// <c>SSH_WINRDP_AGENT</c> (the agent's pipe).</item>
/// <item><c>SSH_WINRDP_OUT</c> (optional): where each test's log and RDP trace go.</item>
/// </list>
/// The host's session is logged off and reconnected repeatedly; use an
/// account nobody is working in.
/// </summary>
[TestClass]
[TestCategory("WindowsRdp")]
public sealed class WindowsRdpTests
{
    private const int RdpPort = 3389;
    private static readonly TimeSpan Connect = TimeSpan.FromSeconds(120);
    private static readonly (int Width, int Height)[] Sizes = [(1100, 800), (900, 650)];

    private string _directory = string.Empty;
    private string _log = string.Empty;
    private string _trace = string.Empty;

    public TestContext TestContext { get; set; } = null!;

    private static string Host => Env("SSH_WINRDP_HOST");

    private static string User => Env("SSH_WINRDP_USER");

    private static string Password => Env("SSH_WINRDP_PASSWORD");

    private static string Exe => Env("SSH_ACCEPTANCE_EXE");

    [TestInitialize]
    public void Initialize()
    {
        if (Host.Length == 0 || User.Length == 0 || Password.Length == 0 || Exe.Length == 0)
        {
            Assert.Inconclusive("set SSH_WINRDP_HOST, SSH_WINRDP_USER, SSH_WINRDP_PASSWORD and SSH_ACCEPTANCE_EXE to run");
        }

        string root = Env("SSH_WINRDP_OUT") is { Length: > 0 } dir ? dir : Path.Combine(Path.GetTempPath(), "ssh-winrdp");
        _directory = Path.Combine(root, $"{TestContext.TestName}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
        Directory.CreateDirectory(_directory);
        _log = Path.Combine(_directory, "test.log");
        _trace = Path.Combine(_directory, "rdp-trace.txt");
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (_trace.Length > 0 && File.Exists(_trace))
        {
            TestContext.WriteLine("rdp trace:\n" + TraceText());
        }
    }

    [TestMethod]
    public async Task A_dialog_password_is_saved_after_the_logon_completes()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "win", "folder": "", "host": {{Json(Host)}}, "port": {{RdpPort}}, "user": {{Json(User)}},
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        await using AppDriver app = await AppDriver.StartAsync(
            Exe, _directory, new Dictionary<string, string> { ["SSH_RDP_TRACE"] = _trace });
        await app.OpenSavedAsync("win");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Connect, "the login dialog");
        // The field reaches UI Automation a moment before the tick beside it.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginSave"), Connect, "the dialog's save tick");
        ((TogglePattern)app.Get("RdpLoginSave").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        app.SetValue("RdpLoginPassword", Password + "-wrong");
        app.Invoke("RdpLoginConnect");
        Assert.IsTrue(await WatchAsync(
            app,
            Connect,
            () => app.IsShown("RdpLoginDialog") && app.Text("RdpLoginMessage").Contains("refused", StringComparison.Ordinal)),
            "the refused password asks again in the dialog");
        Assert.IsNull(app.SavedPassword(SavedSession.RdpCredentialTargetOf(User, Host, RdpPort)), "a refused password stores nothing");

        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        Assert.IsTrue(await WatchAsync(app, Connect, () => TraceText().Contains("login-complete", StringComparison.Ordinal)),
            "Windows confirms the logon");
        // The app traces the logon first and saves a moment after it.
        await AppDriver.WaitAsync(
            () => app.SavedPassword(SavedSession.RdpCredentialTargetOf(User, Host, RdpPort)) == Password,
            TimeSpan.FromSeconds(5),
            "the password to be saved after the confirmed logon");
    }

    /// <summary>The fixture's sshd is the jump host; only Windows refuses the password in a way the app sees.</summary>
    [TestMethod]
    public async Task A_refused_password_does_not_ask_the_jump_host_again()
    {
        string fixture = Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "out");
        string[] hostKey = File.ReadAllText(Path.Combine(fixture, "host_ed25519.pub")).Split(' ');
        string jumpPassword = File.ReadAllText(Path.Combine(fixture, "password")).Trim();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[{FixtureHost.Address}]:2222 {hostKey[0]} {hostKey[1]}\n");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "hop", "folder": "", "host": {{Json(FixtureHost.Address)}}, "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "win", "folder": "", "host": {{Json(Host)}}, "port": {{RdpPort}}, "user": {{Json(User)}},
                "auth": "password", "protocol": "rdp", "jump": "hop", "rdp": {} } ] }
            """);
        await using AppDriver app = await AppDriver.StartAsync(
            Exe, _directory, new Dictionary<string, string> { ["SSH_RDP_TRACE"] = _trace });
        await app.OpenSavedAsync("win");
        await AppDriver.WaitAsync(() => app.Text("RdpLoginTarget").Contains("jump host hop", StringComparison.Ordinal), Connect, "the jump host's login");
        app.SetValue("RdpLoginPassword", jumpPassword);
        app.Invoke("RdpLoginConnect");
        // The save tick is only on the target's page.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginSave"), Connect, "the target's login");
        ((TogglePattern)app.Get("RdpLoginSave").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        app.SetValue("RdpLoginPassword", Password + "-wrong");
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(Connect);
        Assert.IsTrue(await WatchAsync(
            app,
            Connect,
            () => app.IsShown("RdpLoginDialog") && app.Text("RdpLoginMessage").Contains("refused", StringComparison.Ordinal)),
            "the refused password asks again in the dialog");

        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        bool jumpAsked = false;
        bool loggedOn = await WatchAsync(app, Connect, () =>
        {
            jumpAsked |= app.Text("RdpLoginTarget").Contains("jump host", StringComparison.Ordinal);
            return jumpAsked || TraceText().Contains("login-complete", StringComparison.Ordinal);
        });
        Assert.IsFalse(jumpAsked, "the jump host is not asked again");
        Assert.IsTrue(loggedOn, $"Windows confirms the logon: {Status(app)}");
    }

    [TestMethod]
    public async Task Connects_logs_on_and_resizes_in_place()
    {
        await using AppDriver app = await StartAsync(Host, RdpPort, User, Password);
        await ConnectedAsync(app);
        await LoggedOnAsync(app);
        // Its own line, written a moment after the logon's.
        await AppDriver.WaitAsync(
            () => TraceText().Contains("can-auto-reconnect ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            "the logon to report whether the control can reconnect");

        foreach ((int width, int height) in Sizes)
        {
            string before = app.Text("StatusLine");
            app.Resize(width, height);
            Assert.IsTrue(await WatchAsync(app, TimeSpan.FromSeconds(20), () => app.Text("StatusLine") != before),
                $"the status follows a {width}x{height} window: {Status(app)}");
            (int w, int h) = StatusSize(app);
            StringAssert.Contains(TraceText(), $"resize in-place {w}x{h}", "Windows resizes in place");
            Assert.IsFalse(app.Text("StatusLine").Contains("by reconnecting", StringComparison.Ordinal), Status(app));
        }

        await CloseTabAsync(app);
    }

    /// <summary>
    /// Switching to an RDP tab gives the remote desktop the keyboard, so typing
    /// goes there without a click. The keys go to the window with the focus,
    /// which must be the control's input window (IHWindowClass, on the
    /// control's own thread).
    /// </summary>
    [TestMethod]
    public async Task Switching_to_an_rdp_tab_gives_the_remote_desktop_the_keyboard()
    {
        // A second tab appears only when something connects: this one is a
        // saved SSH session whose port refuses, so its tab ends at once.
        int closedPort = ClosedPort();
        string sessions = $$"""
            { "version": 4, "sessions": [
              { "name": "win", "folder": "", "host": {{Json(Host)}}, "port": {{RdpPort}}, "user": {{Json(User)}},
                "auth": "password", "protocol": "rdp", "rdp": {} },
              { "name": "other", "folder": "", "host": "127.0.0.1", "port": {{closedPort}}, "user": {{Json(User)}},
                "auth": "password", "terminal": "xterm-256color" } ] }
            """;
        await using AppDriver app = await StartAsync(Host, RdpPort, User, Password, sessionsJson: sessions);
        AppDriver.SavePasswordFor(_directory, SavedSession.TargetOf(User, "127.0.0.1", closedPort), Password);
        await ConnectedAsync(app);
        await LoggedOnAsync(app);

        // The tab gives the desktop the keyboard when it connects; this also proves
        // the check below can see the control's input window.
        await AppDriver.WaitAsync(() => FocusedClass(app) == InputWindowClass, TimeSpan.FromSeconds(10), "the connected desktop to have the keyboard");

        for (int round = 1; round <= 2; round++)
        {
            if (round == 1)
            {
                await app.OpenSavedAsync("other");
                await AppDriver.WaitAsync(() => app.Pills().Length == 2, TimeSpan.FromSeconds(15), "a second tab");
                await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), TimeSpan.FromSeconds(20), "the other tab's ended state");
                Log("round 1: the other tab ended");
            }
            else
            {
                AppDriver.Click(app.Pills()[1]);
            }

            await AppDriver.WaitAsync(() => FocusedClass(app) != InputWindowClass, TimeSpan.FromSeconds(5), "the other tab to take the keyboard");
            Log($"round {round}, other tab: focus in {FocusedClass(app)}");

            AppDriver.Click(app.Pills()[0]);
            var watch = Stopwatch.StartNew();
            try
            {
                await AppDriver.WaitAsync(
                    () => FocusedClass(app) == InputWindowClass,
                    TimeSpan.FromSeconds(5),
                    $"round {round}: the remote desktop to take the keyboard back");
            }
            catch (TimeoutException)
            {
                // The log line and the assertion below say where the keyboard is.
            }

            Log($"round {round}, rdp tab: focus in {FocusedClass(app)} after {watch.ElapsedMilliseconds} ms");
            Assert.AreEqual(InputWindowClass, FocusedClass(app), $"round {round}: the remote desktop has the keyboard after the switch");
        }

        // A real click on the remote desktop closes the drawer: its input
        // window runs on the control's own thread, and the drawer used to stay
        // open (the user, 2026-12-10). Real input runs only on the build VM.
        if (RealInput.Available)
        {
            RealInput.BringToForeground(new IntPtr(app.Window.Current.NativeWindowHandle));
            await app.ShowDrawerAsync();
            IntPtr input = FindChild(new IntPtr(app.Window.Current.NativeWindowHandle), InputWindowClass);
            await RealInput.ClickAsync(AutomationElement.FromHandle(input), IntPtr.Zero);
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), TimeSpan.FromSeconds(5), $"a real click on the remote desktop to close the drawer; last close: {app.LastOverlayCloseReason()}");
            StringAssert.Contains(app.LastOverlayCloseReason(), "press in the terminal");
        }
    }

    private const string InputWindowClass = "IHWindowClass";

    /// <summary>The host's own end of a session whose account is signing out from the previous connection.</summary>
    private const string SignedOutEnd = "disconnected · you signed out of the remote session";

    internal static string FocusedClass(AppDriver app)
    {
        IntPtr focused = app.FocusedHwnd();
        char[] name = new char[256];
        int length = GetClassName(focused, name, name.Length);
        return new string(name, 0, Math.Max(length, 0));
    }

    [TestMethod]
    public async Task A_resize_while_connecting_waits_for_the_logon()
    {
        // Through the relay the certificate's name does not match, so the
        // control asks before it connects: the moment to resize in.
        await using var relay = new TcpRelay(Host, RdpPort);
        await using AppDriver app = await StartAsync("127.0.0.1", relay.Port, User, Password);
        await AppDriver.WaitAsync(() => app.Dialog() is not null || IsConnected(app), Connect, "the certificate question");
        if (app.Dialog() is null)
        {
            Assert.Inconclusive("the control connected without a certificate question; nothing to resize during");
        }

        Match started = Regex.Match(TraceText(), @"connect (\d+)x(\d+)");
        Assert.IsTrue(started.Success, TraceText());
        app.ResizeWhileModal(1000, 700);
        Log("resized to 1000x700 under the certificate question");
        await ConnectedAsync(app);
        Assert.IsTrue(await WaitLoggedOnAsync(app, TimeSpan.FromSeconds(60)),
            $"the first connection logs on: {Status(app)}");
        string connectSize = $"{started.Groups[1].Value}x{started.Groups[2].Value}";
        Assert.IsTrue(await WatchAsync(app, TimeSpan.FromSeconds(15), () => SizeText(app) != connectSize),
            $"the desktop is fitted to the resized window: {Status(app)}");
        string trace = TraceText();
        StringAssert.Contains(trace, $"resize in-place {SizeText(app)}");
        Assert.IsFalse(trace.Contains("reconnect-blocked", StringComparison.Ordinal), "a resize before the logon waits for it");
        Assert.IsFalse(app.Text("StatusLine").Contains("blocked", StringComparison.Ordinal), Status(app));
    }

    /// <summary>
    /// The control can reconnect: its trace line, as the resize test waits for
    /// (vetting M-5), then 1 s for the session to settle, in place of a fixed
    /// 5 s after the logon (the 2026-12-14 slow-test findings, B).
    /// </summary>
    private async Task AutoReconnectReadyAsync()
    {
        await AppDriver.WaitAsync(
            () => TraceText().Contains("can-auto-reconnect true", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the control's auto-reconnect support");
        await Task.Delay(1000);
    }

    [TestMethod]
    public async Task A_short_drop_reconnects_and_resizes_again()
    {
        await using var relay = new TcpRelay(Host, RdpPort);
        await using AppDriver app = await StartAsync("127.0.0.1", relay.Port, User, Password);
        await ConnectedAsync(app);
        await LoggedOnAsync(app);
        await AutoReconnectReadyAsync();

        relay.Drop();
        bool sawReconnecting = false;
        bool back = await WatchAsync(app, TimeSpan.FromSeconds(150), () =>
        {
            sawReconnecting |= app.Text("StatusLine").StartsWith("reconnecting · attempt ", StringComparison.Ordinal) &&
                app.Text("RdpReconnectingText") == app.Text("StatusLine") && app.IsShown("RdpCancelReconnectButton");
            return (IsConnected(app) && TraceText().Contains("auto-reconnected", StringComparison.Ordinal)) || app.IsShown("StatusReconnect");
        });
        Assert.IsTrue(back && IsConnected(app), $"the tab comes back after a short drop: {Status(app)}");
        Assert.IsTrue(sawReconnecting, "the tab showed its own reconnecting line with a cancel");
        Assert.IsFalse(app.IsShown("RdpReconnectingText"), "the line goes once the desktop is back");
        StringAssert.Contains(TraceText(), "auto-reconnecting reason=", "the control asked whether to continue");

        string before = app.Text("StatusLine");
        app.Resize(1150, 820);
        Assert.IsTrue(await WatchAsync(app, TimeSpan.FromSeconds(30), () => app.Text("StatusLine") != before && IsConnected(app)),
            $"a resize after the reconnect still works: {Status(app)}");
        StringAssert.Contains(TraceText(), $"resize in-place {SizeText(app)}");
    }

    [TestMethod]
    public async Task A_long_drop_ends_the_tab_failed()
    {
        // One failed attempt (about 20 s) shows the same end as the app's own three.
        Assert.AreEqual(3, RdpControl.MaxReconnectAttempts, "the attempts the app ships with");
        await using var relay = new TcpRelay(Host, RdpPort);
        await using AppDriver app = await StartAsync("127.0.0.1", relay.Port, User, Password, new Dictionary<string, string> { ["SSH_RDP_RECONNECT_ATTEMPTS"] = "1" });
        await ConnectedAsync(app);
        await LoggedOnAsync(app);
        await AutoReconnectReadyAsync();

        relay.StopListening();
        relay.Drop();
        await EndsFailedAfterReconnectingAsync(app);
        await AppDriver.WaitAsync(() => TraceText().Contains(" disposed", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20), "closing the control does not freeze the app");

        // A display window left behind crashes the app when the PC is locked.
        await AppDriver.WaitAsync(() => !HasLeftoverDisplay(app.ProcessId),
            TimeSpan.FromSeconds(10), "the control's display window is gone");
    }

    [TestMethod]
    public async Task Cancelling_a_reconnect_closes_the_tab()
    {
        await using var relay = new TcpRelay(Host, RdpPort);
        await using AppDriver app = await StartAsync("127.0.0.1", relay.Port, User, Password);
        await ConnectedAsync(app);
        await LoggedOnAsync(app);
        await AutoReconnectReadyAsync();

        relay.StopListening();
        relay.Drop();
        Assert.IsTrue(await WatchAsync(app, TimeSpan.FromSeconds(30), () => app.IsShown("RdpCancelReconnectButton")),
            $"the reconnecting line offers cancel: {Status(app)}");
        app.Invoke("RdpCancelReconnectButton");
        Assert.IsTrue(await WatchAsync(app, TimeSpan.FromSeconds(10), () => app.IsShown("StatusReconnect")),
            $"cancel ends the tab at once: {Status(app)}");
        Assert.IsTrue(Pill(app).EndsWith("closed", StringComparison.Ordinal), $"cancelling is not a failure: {Status(app)}");
        Assert.AreEqual("disconnected · you stopped reconnecting", app.Text("StatusLine"));
        Assert.IsTrue(app.Get("StatusReconnect").Current.IsEnabled, "Reconnect is usable");
    }

    [TestMethod]
    [DataRow("", "-wrong", DisplayName = "wrong password")]
    [DataRow("-nosuchuser", "", DisplayName = "unknown user")]
    public async Task Wrong_credentials_say_login_failed_with_no_prompt(string userSuffix, string passwordSuffix)
    {
        await using AppDriver app = await StartAsync(Host, RdpPort, User + userSuffix, Password + passwordSuffix);
        // The app's own dialog asks again, a saved password too (review F061);
        // while it is open the pill shows "!", not "failed".
        bool asked = await WatchAsync(app, TimeSpan.FromSeconds(90), () =>
            CredentialPromptOpen() ||
            (app.IsShown("RdpLoginDialog") && app.Text("RdpLoginMessage").Contains("refused", StringComparison.Ordinal)));
        Assert.IsFalse(CredentialPromptOpen(), "Windows' credential prompt stays closed");
        Assert.IsTrue(asked, $"a refused login asks again in the app's dialog: {Status(app)}");
        Assert.AreEqual("disconnected · login failed", app.Text("StatusLine"), TraceText());
    }

    [TestMethod]
    public async Task A_domain_user_finds_its_saved_password()
    {
        string user = Env("SSH_WINRDP_DOMAIN_USER");
        if (user.Length == 0)
        {
            Assert.Inconclusive("set SSH_WINRDP_DOMAIN_USER (DOMAIN\\user, or COMPUTERNAME\\user for a local account)");
        }

        await using AppDriver app = await StartAsync(Host, RdpPort, user, Password);
        bool asked = false;
        await WatchAsync(app, Connect, () =>
        {
            asked |= app.IsShown("RdpLoginDialog");
            return asked || IsConnected(app) || app.IsShown("StatusReconnect");
        });
        Assert.IsFalse(asked, "the saved password under the domain user's target is found");
        Assert.IsTrue(IsConnected(app), $"the domain user connects: {Status(app)}");

        // A session closed between "connected" and the logon is aborted on the
        // host, and the VM then signs that account out for about a minute:
        // the next test's connection is accepted and signed out before its
        // logon. Let this one log on, as a user's session does.
        await LoggedOnAsync(app);
    }

    /// <summary>A log-off or disconnect from inside the session is a normal end, worded by the app.</summary>
    [TestMethod]
    [DataRow("logoff", 12, "you signed out of the remote session")]
    [DataRow("tsdiscon", 11, "the remote session was disconnected from inside it")]
    public async Task Ending_the_session_from_inside_closes_the_tab(string command, int extendedReason, string message)
    {
        await using AppDriver app = await StartAsync(Host, RdpPort, User, Password);
        await ConnectedAsync(app);
        await LoggedOnAsync(app);

        // A fresh logon may still be starting the shell: if Win+R did not land,
        // try once more.
        bool ended = false;
        for (int attempt = 1; attempt <= 2 && !ended; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(8));
            RunInRemote(app, command);
            Log($"typed Win+R, {command}, Enter (attempt {attempt})");
            ended = await WatchAsync(app, TimeSpan.FromSeconds(30), () => app.IsShown("StatusReconnect"));
        }

        Assert.IsTrue(ended, $"{command} ends the tab: {Status(app)}");
        Assert.IsTrue(Pill(app).EndsWith("closed", StringComparison.Ordinal), $"a normal end is not a failure: {Status(app)}");
        Assert.AreEqual($"disconnected · {message}", app.Text("StatusLine"));
        StringAssert.Contains(TraceText(), $"extended-reason {extendedReason}");
    }

    /// <summary>The reconnect path, forced with the test hook against a server that can reconnect.</summary>
    [TestMethod]
    public async Task A_resize_by_reconnecting_lands_at_the_new_size()
    {
        await using AppDriver app = await StartAsync(Host, RdpPort, User, Password, new Dictionary<string, string> { ["SSH_RDP_RESIZE"] = "reconnect" });
        await ConnectedAsync(app);
        await LoggedOnAsync(app);

        // CanAutoReconnect can still be false at login-complete: the app traces
        // it when it turns true, so wait for that event, not 5 s (vetting M-5).
        await AppDriver.WaitAsync(
            () => TraceText().Contains("can-auto-reconnect true", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the control's auto-reconnect support");
        foreach ((int width, int height) in Sizes)
        {
            string before = SizeText(app);
            app.Resize(width, height);
            bool landed = await WatchAsync(app, TimeSpan.FromSeconds(60), () =>
            {
                string status = app.Text("StatusLine");
                Assert.IsFalse(status.StartsWith("reconnecting", StringComparison.Ordinal),
                    $"a resize reconnect says it is resizing, not reconnecting: {Status(app)}");

                // The connected status appends its own suffixes after the resize
                // clause (" · clipboard shared", an unverified certificate's,
                // a jump's " · via …"), so the clause is matched exactly where
                // it sits rather than as the end of the line.
                bool resized = Regex.IsMatch(
                    status, @"^connected · rdp · \d+×\d+ @\d+% · resized by reconnecting(?: · |$)");
                return app.IsShown("StatusReconnect") ||
                    (IsConnected(app) && SizeText(app) != before && resized);
            });
            Assert.IsTrue(landed && IsConnected(app), $"a {width}x{height} window reconnects at its size: {Status(app)}");
            // Every round traces the desktop size it reconnects at (the tab's
            // desktop, smaller than the window): that line, not a sample of the
            // transient status, names the size the round landed at (vetting M-1).
            StringAssert.Contains(TraceText(), $"resize reconnect-started {SizeText(app)}");
        }
    }

    [TestMethod]
    public async Task Through_a_jump_host_a_dropped_tunnel_ends_the_tab_and_closes_its_port()
    {
        string jump = Env("SSH_WINRDP_JUMP");
        if (jump.Length == 0 || !jump.Contains('@', StringComparison.Ordinal))
        {
            Assert.Inconclusive("set SSH_WINRDP_JUMP (user@host), SSH_WINRDP_JUMP_HOSTKEY and SSH_WINRDP_JUMP_KEY");
        }

        string[] parts = jump.Split('@', 2);
        await using var relay = new TcpRelay(parts[1], 22);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{relay.Port} {Env("SSH_WINRDP_JUMP_HOSTKEY")}{Environment.NewLine}");
        string sessions = $$"""
            { "version": 4, "sessions": [
              { "name": "jump", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": {{Json(parts[0])}},
                "auth": "key", "keyPath": {{Json(Env("SSH_WINRDP_JUMP_KEY"))}}, "terminal": "xterm-256color" },
              { "name": "win", "folder": "", "host": {{Json(Host)}}, "port": {{RdpPort}}, "user": {{Json(User)}},
                "auth": "password", "protocol": "rdp", "jump": "jump", "rdp": {} } ] }
            """;
        var env = new Dictionary<string, string>();
        if (Env("SSH_WINRDP_AGENT") is { Length: > 0 } agent)
        {
            env["SSH_AUTH_SOCK"] = agent;
        }

        await using AppDriver app = await StartAsync(Host, RdpPort, User, Password, env, sessions);
        await app.TrustTunnelCertificateAsync(Connect);
        await ConnectedAsync(app);
        await LoggedOnAsync(app);
        Match via = Regex.Match(app.Text("StatusLine"), @" · via jump \(:(\d+)\)");
        Assert.IsTrue(via.Success, Status(app));
        int port = int.Parse(via.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(IsPortOpen(port), "the tunnel listens while the tab is connected");

        relay.StopListening();
        relay.Drop();
        var watch = Stopwatch.StartNew();
        bool ended = await WatchAsync(app, TimeSpan.FromSeconds(15), () => app.IsShown("StatusReconnect"));
        Log($"ended after {watch.Elapsed.TotalSeconds:0.0} s (ended={ended})");
        Assert.IsTrue(ended, $"the tab ends within 15 s of the jump host dropping: {Status(app)}");
        Assert.IsTrue(Pill(app).EndsWith("failed", StringComparison.Ordinal), Status(app));
        StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · jump host jump: ");
        await AppDriver.WaitAsync(() => !IsPortOpen(port), TimeSpan.FromSeconds(10), "the tunnel port to close");
    }

    // ------------------------------------------------------------- helpers

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? string.Empty;

    private static string Json(string value) => JsonSerializer.Serialize(value);

    /// <summary>A loopback port nothing listens on: bound once, then freed.</summary>
    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task<AppDriver> StartAsync(
        string host,
        int port,
        string user,
        string password,
        IDictionary<string, string>? env = null,
        string? sessionsJson = null,
        string openSession = "win")
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), sessionsJson ?? $$"""
            { "version": 4, "sessions": [
              { "name": "win", "folder": "", "host": {{Json(host)}}, "port": {{port}}, "user": {{Json(user)}},
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, SavedSession.RdpCredentialTargetOf(user, host, port), password);
        var all = new Dictionary<string, string>(env ?? new Dictionary<string, string>()) { ["SSH_RDP_TRACE"] = _trace };
        AppDriver app = await AppDriver.StartAsync(Exe, _directory, all);
        Log($"started: {openSession}"); // no address or user: anyone can download a run's log
        await app.OpenSavedAsync(openSession);
        return app;
    }

    private async Task ConnectedAsync(AppDriver app)
    {
        await WatchAsync(app, Connect, () => IsConnected(app) || app.IsShown("StatusReconnect"));
        Assert.IsTrue(IsConnected(app), $"not connected: {Status(app)}");
    }

    /// <summary>
    /// Windows reports the logon. A connection made while the account's
    /// previous session is still signing out is accepted, then signed out
    /// before the logon; the tab offers Reconnect, which is what a user
    /// clicks. The second connection must report the logon just the same.
    /// </summary>
    private async Task LoggedOnAsync(AppDriver app)
    {
        if (await WaitLoggedOnAsync(app, TimeSpan.FromSeconds(60)))
        {
            return;
        }

        // Only the host signing the account's previous session out ends a
        // connection before its logon without being this test's subject; any
        // other end must fail here, not be retried out of sight.
        Assert.AreEqual(SignedOutEnd, app.Text("StatusLine"),
            $"the tab ended before the logon for another reason: {Status(app)}");
        Log("no logon yet: the account's last session is still signing out; reconnecting");
        app.Invoke("StatusReconnect");
        Assert.IsTrue(await WaitLoggedOnAsync(app, Connect), $"Windows reports the logon after reconnecting: {Status(app)}");
    }

    private async Task<bool> WaitLoggedOnAsync(AppDriver app, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (TraceText().Contains("login-complete", StringComparison.Ordinal))
            {
                return true;
            }

            if (app.Dialog() is { } dialog)
            {
                string text = AppDriver.DialogText(dialog);
                Log($"dialog '{dialog.Current.Name}': {text}");
                Assert.IsTrue(app.AnswerRdpCertificateIfShown(), $"an unexpected dialog: {text}");
                await Task.Delay(500);
                continue;
            }

            if (app.IsShown("StatusReconnect"))
            {
                return false;
            }

            await Task.Delay(250);
        }

        return TraceText().Contains("login-complete", StringComparison.Ordinal);
    }

    /// <summary>The control retries, never ends between attempts, then the tab ends failed.</summary>
    private async Task EndsFailedAfterReconnectingAsync(AppDriver app)
    {
        bool sawReconnecting = false;
        var watch = Stopwatch.StartNew();
        bool ended = await WatchAsync(app, TimeSpan.FromMinutes(4), () =>
        {
            string status = app.Text("StatusLine");
            sawReconnecting |= status.StartsWith("reconnecting · attempt ", StringComparison.Ordinal);
            Assert.IsFalse(status.StartsWith("reconnecting · attempt 2", StringComparison.Ordinal), status);
            return app.IsShown("StatusReconnect");
        });
        Log($"gave up after {watch.Elapsed.TotalSeconds:0} s");
        Assert.IsTrue(ended, $"the tab ends once the control gives up, after its one attempt: {Status(app)}");
        Assert.IsTrue(sawReconnecting, "the status showed the reconnect attempts");
        Assert.IsTrue(Pill(app).EndsWith("failed", StringComparison.Ordinal), Status(app));
        string status = app.Text("StatusLine");
        StringAssert.StartsWith(status, "disconnected · ", Status(app));
        Assert.AreNotEqual(string.Empty, status["disconnected · ".Length..], Status(app));
        Assert.IsTrue(app.Get("StatusReconnect").Current.IsEnabled, "Reconnect is usable");

        string[] events = TraceText().Split('\n')
            .Where(line => line.Contains(" auto-reconnecting ", StringComparison.Ordinal) || line.Contains(" disconnected ", StringComparison.Ordinal))
            .ToArray();
        Assert.IsTrue(events.Length >= 2 && events[^1].Contains(" disconnected ", StringComparison.Ordinal) &&
            events[..^1].All(line => line.Contains(" auto-reconnecting ", StringComparison.Ordinal)),
            "the control disconnects only once, after its last attempt:\n" + string.Join('\n', events));
    }

    /// <summary>Samples the tab every 200 ms, logs each change and answers certificate questions; true once <paramref name="done"/>.</summary>
    private async Task<bool> WatchAsync(AppDriver app, TimeSpan timeout, Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        string last = string.Empty;
        while (watch.Elapsed < timeout)
        {
            if (app.Dialog() is { } dialog)
            {
                string text = AppDriver.DialogText(dialog);
                Log($"dialog '{dialog.Current.Name}': {text}");
                Assert.IsTrue(app.AnswerRdpCertificateIfShown(), $"an unexpected dialog: {text}");
                await Task.Delay(500);
                continue;
            }

            string now = Status(app);
            if (now != last)
            {
                Log(now);
                last = now;
            }

            if (done())
            {
                return true;
            }

            await Task.Delay(200);
        }

        return false;
    }

    private static bool IsConnected(AppDriver app) => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal);

    private static string SizeText(AppDriver app) => StatusSize(app) is (int w, int h) ? $"{w}x{h}" : string.Empty;

    private static (int Width, int Height) StatusSize(AppDriver app)
    {
        Match match = Regex.Match(app.Text("StatusLine"), @"^connected · rdp · (\d+)×(\d+) @");
        return match.Success
            ? (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : (0, 0);
    }

    private static string Pill(AppDriver app) => app.Pills() is { Length: > 0 } pills ? AppDriver.PillText(pills[0]) : string.Empty;

    private static string Status(AppDriver app) =>
        $"status='{app.Text("StatusLine")}' pill='{Pill(app)}' ended={app.IsShown("StatusReconnect")}";

    /// <summary>Windows' "Windows Security" credential prompt, which runs in CredentialUIBroker.</summary>
    private static bool CredentialPromptOpen() =>
        AutomationElement.RootElement.FindFirst(TreeScope.Children,
            new PropertyCondition(AutomationElement.ClassNameProperty, "Credential Dialog Xaml Host")) is not null;

    private static async Task CloseTabAsync(AppDriver app)
    {
        string title = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, TimeSpan.FromSeconds(15), "the rdp tab to close");
        Assert.IsTrue(app.IsShown("EmptyState"), "the window shows no connections");
        Assert.IsFalse(app.HasExited);
    }

    private static bool IsPortOpen(int port)
    {
        using var client = new TcpClient();
        try
        {
            return client.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    private string TraceText() => AppDriver.ReadShared(_trace);

    private void Log(string line)
    {
        string stamped = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        File.AppendAllText(_log, stamped + Environment.NewLine);
        TestContext.WriteLine(stamped);
    }

    // ------------------------------------------------- keys into the session

    /// <summary>
    /// Win+R, the command and Enter, posted to the control's input window
    /// (IHWindowClass) as key messages with scan codes; the control sends them
    /// to the remote session without the app needing the foreground.
    /// </summary>
    private static void RunInRemote(AppDriver app, string command)
    {
        IntPtr input = FindChild(new IntPtr(app.Window.Current.NativeWindowHandle), "IHWindowClass");
        Assert.AreNotEqual(IntPtr.Zero, input, "the Remote Desktop control's input window");
        const int WinKey = 0x5B;
        const int Enter = 0x0D;
        Key(input, WinKey, down: true, extended: true);
        Key(input, 'R', down: true);
        Key(input, 'R', down: false);
        Key(input, WinKey, down: false, extended: true);
        Thread.Sleep(2500);
        foreach (char c in command.ToUpperInvariant())
        {
            Key(input, c, down: true);
            Key(input, c, down: false);
            Thread.Sleep(60);
        }

        Thread.Sleep(500);
        Key(input, Enter, down: true);
        Key(input, Enter, down: false);
    }

    private static void Key(IntPtr hwnd, int virtualKey, bool down, bool extended = false)
    {
        uint scan = MapVirtualKey((uint)virtualKey, 0);
        long lParam = 1 | ((long)scan << 16) | (extended ? 1L << 24 : 0) | (down ? 0 : (1L << 30) | (1L << 31));
        _ = PostMessage(hwnd, down ? 0x100u : 0x101u, virtualKey, (nint)lParam);
        Thread.Sleep(20);
    }

    private static bool HasLeftoverDisplay(int processId)
    {
        IntPtr messageOnly = new(-3);
        IntPtr window = IntPtr.Zero;
        while ((window = FindWindowEx(messageOnly, window, "OPContainerClass", null)) != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(window, out uint owner);
            if (owner == (uint)processId)
            {
                return true;
            }
        }

        return false;
    }

    internal static IntPtr FindChild(IntPtr parent, string className)
    {
        IntPtr child = IntPtr.Zero;
        while ((child = FindWindowEx(parent, child, null, null)) != IntPtr.Zero)
        {
            char[] name = new char[256];
            int length = GetClassName(child, name, name.Length);
            if (new string(name, 0, Math.Max(length, 0)) == className)
            {
                return child;
            }

            IntPtr deeper = FindChild(child, className);
            if (deeper != IntPtr.Zero)
            {
                return deeper;
            }
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int capacity);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);

    [TestMethod]
    public async Task Full_screen_resizes_the_remote_desktop_to_the_monitor()
    {
        string seam = Path.Combine(_directory, "keys-seam.txt");
        string sessions = $$"""
            { "version": 4, "sessions": [
              { "name": "win", "folder": "", "host": {{Json(Host)}}, "port": {{RdpPort}}, "user": {{Json(User)}},
                "auth": "password", "protocol": "rdp", "rdp": {} },
              { "name": "keys", "folder": "", "host": {{Json(Host)}}, "port": {{RdpPort}}, "user": {{Json(User)}},
                "auth": "password", "protocol": "rdp", "rdp": { "keys": "fullScreen" } } ] }
            """;
        await using AppDriver app = await StartAsync(
            Host,
            RdpPort,
            User,
            Password,
            env: new Dictionary<string, string> { ["SSH_RDP_KEYS_SEAM"] = seam },
            sessionsJson: sessions,
            openSession: "keys");
        await ConnectedAsync(app);
        await LoggedOnAsync(app);
        (int firstWidth, int firstHeight) = StatusSize(app);
        Rect monitor = FullScreenMonitorPixels(app);
        int expectedWidth = (int)Math.Floor(monitor.Width / 4) * 4;
        int expectedHeight = (int)Math.Floor(monitor.Height / 4) * 4;
        int at = TraceText().Length;

        app.Invoke("TabMenuButton");
        await Task.Delay(300);
        AppDriver.Click(await app.WaitMenuItemAsync("Full Screen", TimeSpan.FromSeconds(10)));
        await AppDriver.WaitAsync(
            () => FullScreenSameRect(app.Window.Current.BoundingRectangle, monitor, 1),
            TimeSpan.FromSeconds(15),
            "the window covers the monitor");
        await AppDriver.WaitAsync(
            () => TraceText()[at..].Contains($"resize in-place {expectedWidth}x{expectedHeight}", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the remote desktop takes the monitor's size");
        Assert.IsFalse(TraceText()[at..].Contains("resize reconnect-started", StringComparison.Ordinal), "it resized in place");
        Assert.IsFalse(ShowsConnectionBar(app), "the control's own connection bar is not shown: the strip is the only bar");

        // Keys full screen only: in full screen the app's hook sends Win+R to
        // the remote desktop, where the Run dialog opens; Escape closes it.
        await AppDriver.WaitAsync(
            () => TraceText()[at..].Contains("keys hook on", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            "the key hook is on in full screen");
        IntPtr window = new(app.Window.Current.NativeWindowHandle);
        IntPtr input = FindChild(window, "IHWindowClass");
        Assert.AreNotEqual(IntPtr.Zero, input, "the Remote Desktop control's input window");
        // Right after the resize the desktop is not drawn yet, and that stands still
        // too, in one colour (nightly 962): wait for a drawn one, still for a second.
        IReadOnlyList<string> beforePixels = [];
        long stillSince = 0;
        await AppDriver.WaitAsync(
            () =>
            {
                (int _, int _, IReadOnlyList<string> now) = AppDriver.WindowPixels(window);
                if (!SamePixels(beforePixels, now))
                {
                    beforePixels = now;
                    stillSince = Environment.TickCount64;
                    return false;
                }

                return Environment.TickCount64 - stillSince >= 1000 &&
                    now.CountBy(pixel => pixel).Max(colour => colour.Value) < now.Count * 0.99;
            },
            TimeSpan.FromSeconds(15),
            "the remote desktop is drawn and still before Win+R");
        int sentAt = TraceText().Length;
        File.AppendAllText(seam, "LWin down\nR down\nR up\nLWin up\n");
        await AppDriver.WaitAsync(
            () => TraceText()[sentAt..].Contains("keys sent LWin R", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10),
            "Win+R is sent to the remote desktop");
        // The dialog changes far more than 30,000 pixels; something else on the desktop
        // once changed 5,341. Escape goes only once it is drawn and still, but for the
        // caret: one sent too early leaves it open.
        int changed = 0;
        Rect dialog = Rect.Empty;
        IReadOnlyList<string> lastPixels = beforePixels;
        stillSince = Environment.TickCount64;
        try
        {
            await AppDriver.WaitAsync(
                () =>
                {
                    (int width, int _, IReadOnlyList<string> now) = AppDriver.WindowPixels(window);
                    if (ChangedPixels(lastPixels, now) > 200)
                    {
                        stillSince = Environment.TickCount64;
                    }

                    lastPixels = now;
                    changed = ChangedPixels(beforePixels, now);
                    dialog = ChangedBounds(width, beforePixels, now);
                    return changed > 30_000 && Environment.TickCount64 - stillSince >= 500;
                },
                TimeSpan.FromSeconds(15),
                "the remote desktop shows the Run dialog");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}; {changed} pixels changed, in {dialog}", ex);
        }

        Log($"Run dialog pixels: {changed} changed, bounds {dialog}");
        Key(input, 0x1B, down: true);
        Key(input, 0x1B, down: false);
        int remaining = int.MaxValue;
        try
        {
            await AppDriver.WaitAsync(
                () =>
                {
                    (int width, int _, IReadOnlyList<string> now) = AppDriver.WindowPixels(window);
                    remaining = ChangedPixelsIn(dialog, width, beforePixels, now);
                    return remaining < Math.Max(200, changed / 4);
                },
                TimeSpan.FromSeconds(15),
                "the Run dialog closes");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}; {remaining} of {changed} changed pixels remain in {dialog}", ex);
        }

        int leaveAt = TraceText().Length;
        // The strip hides three seconds after full screen starts, and Win+R and
        // the Run dialog take longer than that on the build VM: leave with the
        // control's own Ctrl+Alt+Break, which works in every keys mode.
        await SendCtrlAltBreakAsync(app, input);
        await AppDriver.WaitAsync(
            () => TraceText()[leaveAt..].Contains("keys hook off left full screen", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            "the key hook stops leaving full screen");
        await AppDriver.WaitAsync(
            () => TraceText()[at..].Contains($"resize in-place {firstWidth}x{firstHeight}", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the remote desktop goes back to the first size");
        int afterOff = TraceText().Length;
        File.AppendAllText(seam, "LWin down\nLWin up\n");
        // Negative window: the seam file is polled, so this gives lines written
        // with the hook off time to have been sent if the hook were still on.
        await AppDriver.PauseAsync(1000);
        Assert.IsFalse(
            TraceText()[afterOff..].Contains("keys sent", StringComparison.Ordinal),
            "nothing is sent after full screen");
        await CloseTabAsync(app);
    }

    private static int ChangedPixels(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        int count = 0;
        int length = Math.Min(first.Count, second.Count);
        for (int i = 0; i < length; i++)
        {
            if (!string.Equals(first[i], second[i], StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    private static bool SamePixels(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        for (int i = 0; i < first.Count; i++)
        {
            if (!string.Equals(first[i], second[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static Rect ChangedBounds(int width, IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        int left = int.MaxValue;
        int right = -1;
        int top = int.MaxValue;
        int bottom = -1;
        int length = Math.Min(first.Count, second.Count);
        for (int i = 0; i < length; i++)
        {
            if (string.Equals(first[i], second[i], StringComparison.Ordinal))
            {
                continue;
            }

            int x = i % width;
            int y = i / width;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }

        return right < left ? Rect.Empty : new Rect(left, top, right - left + 1, bottom - top + 1);
    }

    private static int ChangedPixelsIn(Rect area, int width, IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        int height = first.Count / width;
        int count = 0;
        for (int y = Math.Max(0, (int)area.Top); y < Math.Min(height, (int)area.Bottom); y++)
        {
            for (int x = Math.Max(0, (int)area.Left); x < Math.Min(width, (int)area.Right); x++)
            {
                int i = (y * width) + x;
                if (i < first.Count && i < second.Count && !string.Equals(first[i], second[i], StringComparison.Ordinal))
                {
                    count++;
                }
            }
        }

        return count;
    }

    [TestMethod]
    public async Task The_full_screen_hotkey_asks_the_app()
    {
        await using AppDriver app = await StartAsync(Host, RdpPort, User, Password);
        await ConnectedAsync(app);
        await LoggedOnAsync(app);
        await AppDriver.WaitAsync(() => FocusedClass(app) == InputWindowClass, TimeSpan.FromSeconds(10), "the remote desktop has the keyboard");
        Rect before = app.Window.Current.BoundingRectangle;
        Rect monitor = FullScreenMonitorPixels(app);
        IntPtr input = FindChild(new IntPtr(app.Window.Current.NativeWindowHandle), "IHWindowClass");
        Assert.AreNotEqual(IntPtr.Zero, input, "the Remote Desktop control's input window");

        await SendCtrlAltBreakAsync(app, input);
        await AppDriver.WaitAsync(
            () => FullScreenSameRect(app.Window.Current.BoundingRectangle, monitor, 1),
            TimeSpan.FromSeconds(15),
            "Ctrl+Alt+Break enters full screen");
        StringAssert.Contains(TraceText(), "request-go-full-screen", "the key reaches the app as a go request");
        // A negative window: the control's own bar would slide in after the
        // window is placed, and it must NOT.
        await AppDriver.PauseAsync(1500);
        Assert.IsFalse(ShowsConnectionBar(app), "the control's own connection bar is not shown after the hotkey");
        await SendCtrlAltBreakAsync(app, input);
        await AppDriver.WaitAsync(
            () => FullScreenSameRect(app.Window.Current.BoundingRectangle, before, 1),
            TimeSpan.FromSeconds(15),
            "Ctrl+Alt+Break leaves full screen");
        StringAssert.Contains(TraceText(), "request-leave-full-screen", "the second key is a leave request");
        await CloseTabAsync(app);
    }

    private static Task SendCtrlAltBreakAsync(AppDriver app, IntPtr input) =>
        app.HoldModifiersAsync(
            () =>
            {
                Key(input, 0x03, down: true, extended: true);
                Key(input, 0x03, down: false, extended: true);
            },
            ctrl: true,
            alt: true,
            timeout: TimeSpan.FromSeconds(2));

    private static Rect FullScreenMonitorPixels(AppDriver app)
    {
        IntPtr monitor = MonitorFromWindow(new IntPtr(app.Window.Current.NativeWindowHandle), 2);
        var info = new FullScreenNativeMonitor { Size = Marshal.SizeOf<FullScreenNativeMonitor>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            return new Rect(
                info.Monitor.Left,
                info.Monitor.Top,
                info.Monitor.Right - info.Monitor.Left,
                info.Monitor.Bottom - info.Monitor.Top);
        }

        throw new AssertFailedException("cannot read the window's monitor");
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    /// <summary>Whether the control's own connection bar (a top-level <c>BBarWindowClass</c> window) is on screen.</summary>
    private static bool ShowsConnectionBar(AppDriver app)
    {
        string[] classes = [.. app.TopLevelWindows().Select(hwnd =>
        {
            string name = AutomationElement.FromHandle(hwnd).Current.ClassName;
            return IsWindowVisible(hwnd) ? name : $"{name} (hidden)";
        })];
        // A class name that never matches anything must not make the negative
        // check pass silently: the classes it looked at are named (vetting M-22).
        Console.WriteLine($"the app's top-level window classes: {string.Join(", ", classes)}");
        return classes.Any(name => string.Equals(name, "BBarWindowClass", StringComparison.Ordinal));
    }

    private static bool FullScreenSameRect(Rect first, Rect second, double tolerance) =>
        Math.Abs(first.Left - second.Left) <= tolerance &&
        Math.Abs(first.Top - second.Top) <= tolerance &&
        Math.Abs(first.Width - second.Width) <= tolerance &&
        Math.Abs(first.Height - second.Height) <= tolerance;

    private struct FullScreenNativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private struct FullScreenNativeMonitor
    {
        public int Size;
        public FullScreenNativeRect Monitor;
        public FullScreenNativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref FullScreenNativeMonitor info);
}
