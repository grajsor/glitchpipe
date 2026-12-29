using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Ssh.App;

namespace Ssh.Tests;

// The window tests: port forwards, jump hosts and the local program.
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task A_jump_chain_is_made_of_saved_sessions()
    {
        // Part 1: A_jump_host_may_have_its_own_jump_host
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "near", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "mid", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", jump = "near" },
                new { name = "far", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", jump = "mid" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("far");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the chain connects");
        StringAssert.Contains(app.Text("StatusLine"), "via jump near → mid");
        int connects = CountTraceLines(app.KeyTracePath, "ssh-connect");
        Assert.AreEqual(3, connects, "one connection per hop and the target");
        Assert.AreEqual(1, File.ReadAllLines(app.KnownHostsPath).Where(line => line.Trim().Length > 0).Count(), "the server's key is trusted once");
        Term term = await app.ActiveTerminalAsync();
        await term.RunAsync("echo chain-$((20*2))");
        await term.WaitForAsync("chain-40");

        // near now points at far: far → mid → near → far.
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(_directory, "sessions.json")))!;
        root["sessions"]!.AsArray().Single(row => row!["name"]!.GetValue<string>() == "near")!["jump"] = "far";
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), root.ToJsonString());
        await app.OpenSavedInNewTabAsync("far");
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 2 && app.Text("StatusLine").Contains("jump hosts loop: far → mid → near → far", StringComparison.Ordinal),
            Short,
            "the loop is refused in the second tab");
        await AppDriver.PauseAsync(1000); // a negative window: no connection may be made for a refused chain
        Assert.AreEqual(connects, CountTraceLines(app.KeyTracePath, "ssh-connect"), "the refused chain connects nothing");

        // Part 2: Every_hop_of_a_jump_chain_asks_its_own_login
        await app.ClosePillAsync(1);
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222) + KnownHostLine(2223));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "outer", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "mid", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "jump": "outer" },
              { "name": "inner", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2223, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "jump": "mid" } ] }
            """);
        await OpenSavedSessionAsync(app, "inner");
        Term chainTerm = await app.ActiveTerminalAsync();
        await chainTerm.WaitForAsync("Password:"); // outer, the nearest hop, has no saved password
        await chainTerm.TypeAsync(Password);
        await chainTerm.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the connection through the chain");
        StringAssert.Contains(app.Text("StatusLine"), " · via jump outer → mid");
        Assert.AreEqual(1, Occurrences(chainTerm.Text(), "Password:"), "only outer asked");

        // Part 3: A_jump_that_is_not_saved_says_so_on_open
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "jumpy", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", jump = "missing" },
            },
        }));

        await app.OpenSavedAsync("jumpy");
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Pills()[0].Current.ItemStatus.Contains("failed", StringComparison.Ordinal),
            Short,
            "the failed tab");
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "an opened failure opens no dialog");
        StringAssert.Contains(app.Text("StatusLine"), "jump host", "the jump is named");
        StringAssert.Contains(app.Text("StatusLine"), "is not a saved session", "the reason is on the status line");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_forwards_card_adds_removes_and_opens()
    {
        string opened = Path.Combine(_directory, "opened-forward.txt");
        await using var relay = new TcpRelay(2222);
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ');
        File.WriteAllText(
            Path.Combine(_directory, "known_hosts"),
            $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_OPEN_URI"] = opened });
        string status = await app.ConnectAsync($"sshtest@127.0.0.1:{relay.Port}", keyPath: Out("client_ed25519"));
        Assert.IsFalse(status.Contains("fwd L ", StringComparison.Ordinal), "no forward yet");

        await OpenForwardsCardAsync(app);
        int port = FreePort();
        string line = $"L {port}:127.0.0.1:2222";
        string sentence = $"localhost:{port} here → 127.0.0.1:2222 on 127.0.0.1";
        app.SelectCombo("ForwardKindCombo", "local → server");
        app.SetValue("ForwardPortField", port.ToString(CultureInfo.InvariantCulture));
        app.SetValue("ForwardTargetField", "127.0.0.1:2222");
        await AppDriver.WaitAsync(
            () => app.Text("ForwardPreview").Contains(line, StringComparison.Ordinal) &&
                app.Text("ForwardPreview").Contains(sentence, StringComparison.Ordinal),
            Short,
            "the line and its sentence before Add");

        app.Invoke("ForwardAdd");
        AutomationElement row = await WaitForwardRowAsync(app, line);
        await AppDriver.WaitAsync(() => AppDriver.RowText(row).Contains("listening", StringComparison.Ordinal), Short, "the row's state");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains($"fwd L {port}", StringComparison.Ordinal), Short, "the status line");
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
            byte[] banner = new byte[7];
            await client.GetStream().ReadExactlyAsync(banner);
            Assert.AreEqual("SSH-2.0", Encoding.ASCII.GetString(banner), "the added forward carries traffic");
        }

        // A form-typed tab has no saved session, so it is told its changes are
        // unsaved and offered no Save.
        await AppDriver.WaitAsync(() => app.IsShown("ForwardUnsaved"), Short, "the unsaved note");
        Assert.IsFalse(app.IsShown("ForwardSave"), "a form-typed tab has no saved session to save into");

        AppDriver.Click(ForwardButton(row, "ForwardOpen"));
        await AppDriver.WaitAsync(
            () => AppDriver.ReadShared(opened).TrimEnd('\n') == $"http://localhost:{port}/",
            Short,
            "Open in Browser");

        AppDriver.Click(ForwardButton(row, "ForwardRemove"));
        await AppDriver.WaitAsync(() => ForwardRow(app, line) is null, Short, "the removed row");
        await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains($"fwd L {port}", StringComparison.Ordinal), Short, "the status without it");
        using (var refused = new TcpClient())
        {
            try
            {
                await refused.ConnectAsync(System.Net.IPAddress.Loopback, port);
                Assert.Fail("the removed forward still listens");
            }
            catch (SocketException)
            {
                // The listener is gone.
            }
        }

        // Keep one and drop the connection under the open card: its row must
        // say not connected and its buttons must be disabled.
        int kept = FreePort();
        string keptLine = $"L {kept}:127.0.0.1:2222";
        AddLocalForward(app, kept);
        AutomationElement keptRow = await WaitForwardRowAsync(app, keptLine);
        await AppDriver.WaitAsync(() => AppDriver.RowText(keptRow).Contains("listening", StringComparison.Ordinal), Short, "the kept row listens");

        relay.StopListening();
        relay.Drop();
        await AppDriver.WaitAsync(() => app.Get("ForwardAdd").Current.IsEnabled == false, Short, "Add disabled after the connection dropped");
        await AppDriver.WaitAsync(
            () => ForwardRow(app, keptLine) is { } row && AppDriver.RowText(row).Contains("not connected", StringComparison.Ordinal),
            Short,
            "the kept row says not connected");
        Assert.IsFalse(ForwardButton(ForwardRow(app, keptLine)!, "ForwardRemove").Current.IsEnabled, "Remove disabled while disconnected");
    }

    [TestMethod]
    public async Task Saved_forwards_are_listed_and_saved_exactly()
    {
        // Part 1: A_forward_listed_twice_shows_two_rows
        int port = FreePort();
        string line = $"L {port}:127.0.0.1:2222";
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new[]
            {
                new { name = "s", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", forwards = $"{line}\n{line}" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("s");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        StringAssert.Contains(app.Text("StatusLine"), "fwd failed", "the second cannot listen");

        try
        {
            await OpenForwardsCardAsync(app);
        }
        catch (TimeoutException) when (app.HasExited)
        {
            Assert.Fail($"the app closed (exit {app.ExitCode}) while the card opened");
        }

        AutomationElement[] rows = [];
        await AppDriver.WaitAsync(
            () => (rows = ForwardRows(app, line)).Length == 2,
            Short,
            "two rows for the line listed twice");
        string[] texts = [.. rows.Select(AppDriver.RowText)];
        Assert.IsTrue(texts.Any(text => text.Contains("listening", StringComparison.Ordinal)), "one listens, one failed");
        Assert.IsTrue(texts.Any(text => text.Contains("failed:", StringComparison.Ordinal)), "one listens, one failed");

        // The card still works after a refresh that carries the pair.
        int added = FreePort();
        AddLocalForward(app, added);
        await WaitForwardRowAsync(app, $"L {added}:127.0.0.1:2222");
        app.Invoke("ForwardClose");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the card closes");

        // Part 2: an Add is saved at once, and only that forward
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), ForwardSessionsJson("KEEP=1"));
        await app.OpenSavedAsync("s");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenForwardsCardAsync(app);

        // Another tab edits the same session on disk meanwhile.
        File.WriteAllText(app.SessionsPath, ForwardSessionsJson("CHANGED=2"));
        int savePort = FreePort();
        string saveLine = $"L {savePort}:127.0.0.1:2222";
        AddLocalForward(app, savePort);
        await WaitForwardRowAsync(app, saveLine);
        await AppDriver.WaitAsync(
            () => File.ReadAllText(app.SessionsPath).Contains(saveLine, StringComparison.Ordinal),
            Short,
            "the forwards written to sessions.json");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement[] saveRows = [.. document.RootElement.GetProperty("sessions").EnumerateArray()];
            JsonElement saved = saveRows.Single(row => row.GetProperty("name").GetString() == "s");
            Assert.AreEqual(saveLine, saved.GetProperty("forwards").GetString(), "the forward was saved");
            Assert.AreEqual("CHANGED=2", saved.GetProperty("environment").GetString(), "the disk edit survives");
            Assert.AreEqual("OTHER=1", saveRows.Single(row => row.GetProperty("name").GetString() == "other")
                .GetProperty("environment").GetString(), "the other session is untouched");
        }

        await AppDriver.WaitAsync(() => !app.IsShown("ForwardSave") && !app.IsShown("ForwardUnsaved"), Short, "the saved tab is clean");

        // While the file is held the forward works all the same, and Save to Session is offered.
        int heldPort = FreePort();
        string heldLine = $"L {heldPort}:127.0.0.1:2222";
        using (new FileStream(app.SessionsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            AddLocalForward(app, heldPort);
            await WaitForwardRowAsync(app, heldLine);
            await AppDriver.WaitAsync(() => app.IsShown("ForwardUnsaved") && app.IsShown("ForwardSave"), Short, "the note and Save to Session");
        }

        app.Invoke("ForwardSave");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardSave") && !app.IsShown("ForwardUnsaved"), Short, "the set is saved");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement saved = document.RootElement.GetProperty("sessions").EnumerateArray().Single(row => row.GetProperty("name").GetString() == "s");
            Assert.AreEqual($"{saveLine}\n{heldLine}", saved.GetProperty("forwards").GetString(), "Save to Session writes the tab's set");
            Assert.AreEqual("CHANGED=2", saved.GetProperty("environment").GetString(), "and nothing else");
        }
    }

    /// <summary>Every row for one line, scoped to the card's list (one equal pair is two rows).</summary>
    private static AutomationElement[] ForwardRows(AppDriver app, string line) =>
        [.. app.Get("ForwardRows").FindAll(
            TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ForwardRow"),
                new PropertyCondition(AutomationElement.NameProperty, line))).Cast<AutomationElement>()];

    private static bool IsInsideRow(AutomationElement child, AutomationElement row)
    {
        AutomationElement? current = child;
        while (current is not null)
        {
            if (AutomationElement.Equals(current, row))
            {
                return true;
            }

            try
            {
                current = TreeWalker.ControlViewWalker.GetParent(current);
            }
            catch (ElementNotAvailableException)
            {
                return false;
            }
        }

        return false;
    }

    [TestMethod]
    public async Task A_reconnect_restarts_the_tabs_set()
    {
        int first = FreePort();
        int second = FreePort();
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), ReconnectSessionJson(first));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("s");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Assert.IsTrue(app.Text("StatusLine").Contains($"fwd L {first}", StringComparison.Ordinal), "the saved forward started");

        await OpenForwardsCardAsync(app);
        AddLocalForward(app, second);
        await WaitForwardRowAsync(app, $"L {second}:127.0.0.1:2222");
        AutomationElement savedRow = await WaitForwardRowAsync(app, $"L {first}:127.0.0.1:1");
        AppDriver.Click(ForwardButton(savedRow, "ForwardRemove"));
        await AppDriver.WaitAsync(() => ForwardRow(app, $"L {first}:127.0.0.1:1") is null, Short, "the saved forward removed");
        app.Invoke("ForwardClose");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the card closes");

        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab Reconnect");
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the reconnect");
        string status = app.Text("StatusLine");
        StringAssert.Contains(status, $"fwd L {second}", "the tab's set restarted");
        Assert.IsFalse(status.Contains($"fwd L {first}", StringComparison.Ordinal), "the saved forward is not restarted");
        Assert.IsFalse(status.Contains("target refused", StringComparison.Ordinal), "the reconnect starts with no refusal");
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, second);
            byte[] banner = new byte[7];
            await client.GetStream().ReadExactlyAsync(banner);
            Assert.AreEqual("SSH-2.0", Encoding.ASCII.GetString(banner), "the restarted forward carries traffic");
        }

        // Edit Session's edit of the set beats the tab's own set on the reconnect.
        int edited = FreePort();
        await page.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the form after Edit Session");
        string editedLine = $"L {edited}:127.0.0.1:2222";
        await app.SetFormForwardsAsync(editedLine);
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the edited set connects");
        status = app.Text("StatusLine");
        StringAssert.Contains(status, $"fwd L {edited}", "the form's edit is used");
        Assert.IsFalse(status.Contains($"fwd L {second}", StringComparison.Ordinal), "the tab's old set was replaced");
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, edited);
            byte[] banner = new byte[7];
            await client.GetStream().ReadExactlyAsync(banner);
            Assert.AreEqual("SSH-2.0", Encoding.ASCII.GetString(banner), "the edited forward carries traffic");
        }

        // A forward saved in a connected tab's form is still saved once the
        // shell has ended and another field was saved.
        string savedLine = $"L {FreePort()}:127.0.0.1:2222";
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes before Edit Session");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "Edit Session on the connected tab");
        await app.SetFormForwardsAsync(savedLine);
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine").StartsWith("saved s", StringComparison.Ordinal), Short, "the forward is saved");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closes");
        await page.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links again");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the form of the ended tab");
        app.SetValue("FontSizeField", "14");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => File.ReadAllText(app.SessionsPath).Contains("\"fontSize\": 14", StringComparison.Ordinal), Short, "the font size is saved");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        Assert.AreEqual(savedLine, document.RootElement.GetProperty("sessions")[0].GetProperty("forwards").GetString(), "the saved forward stays");
    }

    private static AutomationElement ForwardButton(AutomationElement row, string automationId) =>
        row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
        ?? throw new InvalidOperationException($"the forward row has no {automationId}");

    private static string ReconnectSessionJson(int first) => JsonSerializer.Serialize(new
    {
        version = 4,
        folders = Array.Empty<string>(),
        sessions = new[]
        {
            new { name = "s", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", forwards = $"L {first}:127.0.0.1:1" },
        },
    });

    [TestMethod]
    public async Task Forwards_warn_refuse_and_the_card_follows_the_tab()
    {
        // Part 1: Forwards_beyond_loopback_are_shown_and_warned
        await using AppDriver app = await StartAsync();
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("EditForwardsButton"), Short, "the advanced options");

        await app.SetFormForwardsAsync("L 0.0.0.0:12345:127.0.0.1:2222");
        await AppDriver.WaitAsync(
            () => app.IsShown("ForwardsExposure") &&
                app.Text("ForwardsExposure") == "exposed beyond this machine: L 0.0.0.0:12345",
            Short,
            "the exposed forward note");

        await app.SetFormForwardsAsync("L 127.0.0.2:12345:127.0.0.1:2222");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardsExposure"), Short, "the note for a loopback bind");

        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Parse("127.0.0.2"), 0);
        probe.Start();
        int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        await app.SetFormForwardsAsync($"L 127.0.0.2:{port}:127.0.0.1:2222");
        string status = await app.ConnectAsync(Modern, password: Password);
        StringAssert.Contains(status, $" · fwd L 127.0.0.2:{port}");
        Assert.IsFalse(status.Contains("exposed beyond this machine", StringComparison.Ordinal), "a loopback bind is not exposed");

        // Part 2: A_forward_whose_target_refuses_says_so
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        int refusedPort = FreePort();
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("EditForwardsButton"), Short, "the advanced options");
        await app.SetFormForwardsAsync($"L {refusedPort}:127.0.0.1:1");

        string refusedStatus = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        StringAssert.Contains(refusedStatus, $"fwd L {refusedPort}", "the forward is listening");

        // A row that changes state keeps the keyboard on its own Remove button.
        await OpenForwardsCardAsync(app);
        string forwardLine = $"L {refusedPort}:127.0.0.1:1";
        AutomationElement row = await WaitForwardRowAsync(app, forwardLine);
        await AppDriver.WaitAsync(() => AppDriver.RowText(row).Contains("listening", StringComparison.Ordinal), Short, "the row listens");
        AutomationElement remove = ForwardButton(row, "ForwardRemove");
        remove.SetFocus();
        await AppDriver.WaitAsync(() => remove.Current.HasKeyboardFocus, Short, "the Remove button's focus");

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, refusedPort);
            await AppDriver.WaitAsync(
                () => ForwardRow(app, forwardLine) is { } current && AppDriver.RowText(current).Contains("target refused", StringComparison.Ordinal),
                Short,
                "the row says target refused");
        }

        AutomationElement focused = AutomationElement.FocusedElement
            ?? throw new InvalidOperationException("no focused element");
        AutomationElement? now = ForwardRow(app, forwardLine);
        Assert.AreEqual("ForwardRemove", focused.Current.AutomationId, "the keyboard stayed on the row's Remove");
        Assert.IsTrue(now is not null && IsInsideRow(focused, now), "the keyboard stayed on the row's Remove");
        app.Invoke("ForwardClose");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the card closes");

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, refusedPort);
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains($"fwd L {refusedPort}: target refused", StringComparison.Ordinal),
                Short,
                "the refusal in the status line");
        }

        var clients = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 10; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(System.Net.IPAddress.Loopback, refusedPort);
                clients.Add(client);
            }

            Task<bool>[] closed = [.. clients.Select(async client =>
            {
                try
                {
                    byte[] one = new byte[1];
                    return await client.GetStream().ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) == 0;
                }
                catch (TimeoutException)
                {
                    return false;
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                    return true;
                }
            })];
            Assert.IsTrue((await Task.WhenAll(closed)).All(closedNow => closedNow), "a refused connection stayed open");
        }
        finally
        {
            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }

        // SSH.NET closes the client socket before it raises the forward's
        // Exception; the last RequestReceived can clear it again first.
        string line = string.Empty;
        await AppDriver.WaitAsync(
            () => (line = app.Text("StatusLine")).Contains($"fwd L {refusedPort}: target refused", StringComparison.Ordinal),
            Short,
            "the refusal after the closes");
        int at = line.IndexOf($"fwd L {refusedPort}: target refused", StringComparison.Ordinal);
        Assert.IsTrue(at >= 0, line);
        Assert.AreEqual(-1, line.IndexOf($"fwd L {refusedPort}: target refused", at + 1, StringComparison.Ordinal), "named once, not once per connection");
        StringAssert.Contains(app.Get("StatusLine").Current.HelpText, ": target refused (", "the full reason is in the tooltip");

        await OpenForwardsCardAsync(app);
        AutomationElement refusedRow = await WaitForwardRowAsync(app, $"L {refusedPort}:127.0.0.1:1");
        string rowText = AppDriver.RowText(refusedRow);
        StringAssert.Contains(rowText, "target refused", "the row's state");
        StringAssert.Contains(rowText, " · ", "the row carries the refusal reason");
        app.Invoke("ForwardClose");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the card closes");

        // Part 3: The_forwards_card_closes_when_the_tab_changes
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await app.OpenNewConnectionAsync();
        await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the second tab connects");
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the first tab is active again");

        await OpenForwardsCardAsync(app);
        await app.ChordAsync(0x09, ctrl: true);
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the card closes with the keyboard tab switch");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_jump_host_is_another_saved_session()
    {
        // This test answers the two host-key prompts itself and counts them.
        await using AppDriver app = await StartAsync(trustFixtureHost: false);
        app.SetValue("TargetField", Modern);
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        app.SetValue("FormName", "hop");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("hop");

        // A new session through hop: the drawer's New Session empties the form,
        // whose jump list offers every other saved session.
        await app.ShowDrawerAsync();
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session closes the drawer");
        app.SetValue("TargetField", $"sshtest@{FixtureHost.Address}:2223");
        app.SelectAuth("password");
        app.SetValue("PasswordField", Password);
        app.SetValue("FormName", "inner");
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("JumpCombo"), Short, "the advanced options");
        Assert.AreEqual("none,hop", string.Join(",", app.ComboItems("JumpCombo")));
        app.SelectCombo("JumpCombo", "hop");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("inner");
        await app.EditSavedAsync("inner");

        // Both first connections ask in the terminal (hop's key, then inner's).
        // (Save cleared the password box: it is typed again, as a user would.)
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        Term term = await app.ActiveTerminalAsync();
        await WaitHostKeyAsync(app, term);
        StringAssert.Contains(term.Text(), $"The authenticity of host '[{FixtureHost.Address}]:2222'", "hop's key asks first");
        int prompts = Occurrences(term.Text(), "Accept and save? (y/n):"); // before the answer: the second question may follow it at once
        await term.TypeAsync("y");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Accept and save? (y/n):") > prompts &&
                  app.Pills() is { Length: > 0 } pills &&
                  pills[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            Short,
            "the target's host-key question");
        StringAssert.Contains(term.Text(), $"The authenticity of host '[{FixtureHost.Address}]:2223'", "the target's key asks second");
        await term.TypeAsync("yes");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the tunnel and target connect");
        Assert.IsNull(app.Dialog(), "both questions were in the terminal");
        Assert.AreEqual(2, File.ReadAllLines(app.KnownHostsPath).Length, "one question per host");
        StringAssert.Contains(app.Text("StatusLine"), " · via jump hop");
        await term.RunAsync("echo inner-$((7*6))");
        await term.WaitForAsync("inner-42");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        JsonElement inner = document.RootElement.GetProperty("sessions").EnumerateArray()
            .Single(row => row.GetProperty("name").GetString() == "inner");
        Assert.AreEqual("hop", inner.GetProperty("jump").GetString());

        // Renaming hop renames inner's jump host in the same write (V25).
        await app.EditSavedAsync("hop");
        app.SetValue("FormName", "bastion");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("bastion");
        using (JsonDocument renamed = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement follows = renamed.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(row => row.GetProperty("name").GetString() == "inner");
            Assert.AreEqual("bastion", follows.GetProperty("jump").GetString(), "inner follows the rename");
        }

        // Deleting it says who uses it.
        await app.ShowDrawerAsync();
        AutomationElement bastion = app.DrawerSessionRow("bastion") ?? throw new InvalidOperationException("bastion is not in the drawer");
        ((SelectionItemPattern)bastion.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        bastion.SetFocus();
        await app.KeyAsync(0x2E); // VK_DELETE
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
        Assert.AreEqual("delete bastion? inner uses it as jump host", app.Text("DrawerMessage"));
        Assert.IsTrue(app.Find("SessionDrawer")!.Current.BoundingRectangle.Contains(app.Find("DrawerMessage")!.Current.BoundingRectangle), "the question fits the drawer");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerQuestionCancel"), Short, "Escape keeps it");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_local_tab_runs_a_program_and_restarts_after_it_exits()
    {
        await using AppDriver app = await StartAsync();                     // no sessions: the form opens
        await app.ShowDrawerAsync();                                         // the form's Cancel, then the drawer
        Assert.IsTrue(app.IsShown("DrawerLaunch"), "the drawer has its launch card");
        StringAssert.StartsWith(app.Get("DrawerLaunch").Current.Name, "Launch ", "the card names what one click launches");
        Assert.AreEqual(0, app.DrawerRows().Length, "the card is not a row of the session tree");
        Assert.IsTrue(app.Get("DrawerLaunch").Current.BoundingRectangle.Bottom <= app.Get("DrawerTree").Current.BoundingRectangle.Top + 1,
            "the card is first, above the sessions");
        await app.DrawerLocalMenuAsync("Edit…");
        await AppDriver.WaitAsync(() => app.IsShown("LocalProgramField"), Short, "Edit… opens the local program's box");
        app.SetValue("LocalProgramField", "cmd.exe /q /k prompt $G");
        app.Invoke("LocalProgramSave");
        await AppDriver.WaitAsync(() => app.Find("LocalProgramDialog") is null, Short, "Save closes the box");
        await app.ShowDrawerAsync();
        Assert.AreEqual("Launch Command Prompt (cmd.exe)", app.Text("DrawerLaunchText"), "the card names the program it launches");
        Assert.AreEqual("Launch Command Prompt (cmd.exe)", app.Get("DrawerLaunch").Current.Name, "and is named so");

        // ▾ lists the installed shells, the one the card launches ticked, then Edit… (PLAN.md 3.15).
        app.Invoke("DrawerLaunchMore");
        AutomationElement cmdItem = await app.WaitMenuItemAsync("Command Prompt (cmd.exe)", Short);
        Assert.AreEqual(ToggleState.On, ((TogglePattern)cmdItem.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState, "the card's shell is ticked");
        _ = await app.WaitMenuItemAsync("Edit…", Short);
        await app.EscapeAsync();                                                // closes the list
        await app.ShowDrawerAsync();                                            // still open, or open again
        app.Invoke("DrawerLaunch");                                             // one click launches
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("running · cmd", StringComparison.Ordinal), Short, "the program runs");
        Assert.AreEqual("cmd", app.PillTitle(0), "the tab is named after the program");
        StringAssert.EndsWith(app.Get("StatusLine").Current.HelpText, " · bundled ConPTY", "the published exe carries conpty.dll and OpenConsole.exe");
        Term term = await app.ActiveTerminalAsync();
        await term.TypeAsync("cd"); await term.EnterAsync();
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        await AppDriver.WaitAsync(() => term.Text().Split('\n').Any(line => string.Equals(line.Trim(), profile, StringComparison.OrdinalIgnoreCase)), Short, $"cd prints {profile}: it starts in the profile folder"); // the whole line, not a folder under it
        await term.TypeAsync("echo glitch-ö€"); await term.EnterAsync();
        await term.WaitForAsync("glitch-ö€");                                  // UTF-8 both ways
        SetClipboardText("echo pasted-local");
        await app.ChordAsync(0x56, ctrl: true, shift: true, until: () => term.Text().Contains("echo pasted-local", StringComparison.Ordinal)); // Ctrl+Shift+V
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => term.Text().Split('\n').Any(line => line.Trim() == "pasted-local"), Short, "a paste reaches a local program"); // echo's own output line
        await term.TypeAsync("ping -t 127.0.0.1"); await term.EnterAsync();
        await term.WaitForAsync("127.0.0.1:");                                 // a reply line
        await app.ChordAsync(0x43, ctrl: true, keyUpAfterChar: true, until: () => term.Text().Contains("Control-C", StringComparison.Ordinal)); // a real Ctrl+C key, its ^C before its key-up: win32-input-mode carries the Ctrl state
        await term.WaitForAsync("Control-C");                                  // Ctrl+C reaches the program
        (IntPtr menu, _, string[] items) = await TabMenuAsync(app);           // the class's own helpers, as The_tab_menu_shows_only_what_applies uses them
        Assert.AreEqual("Copy|Paste|Select All|Mark Text|Find…|Send Command|Duplicate Tab|Edit Session…|Close Tab|Terminal|All Tabs|Layouts|Sessions|Search Commands…|Go to Tab…|New Window|Reopen Closed|Settings…|About|Exit",
            string.Join('|', items), "a local tab's menu has no Files, Forwards or Install Public Key");
        await CloseTabMenuAsync(app, menu);
        await term.TypeAsync("exit 3"); await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine") == "ended · cmd exited with code 3", Short, "the exit is reported");
        await term.WaitForAsync("[cmd exited with code 3 · press r to restart]");
        Assert.AreEqual("Restart", app.Text("StatusReconnect"), "a local tab restarts, it does not reconnect");
        await term.TypeAsync("r");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("running · cmd", StringComparison.Ordinal), Short, "r starts it again");
        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes before Edit Session");
        await AppDriver.WaitAsync(() => app.IsShown("LocalProgramField"), Short, "Edit Session on a local tab opens the program's box");
        Assert.AreEqual("cmd.exe /q /k prompt $G", app.Value("LocalProgramField"), "the box shows the saved program");
        Assert.IsNull(app.Find("ConnectDialog"), "a local tab has no connection form");
        app.Invoke("LocalProgramCancel");
        await AppDriver.WaitAsync(() => app.Find("LocalProgramDialog") is null, Short, "Cancel closes the box");

        // The box's font row (PLAN.md 3.15): a refused size says why, a saved
        // one is written and the running local tab takes it at once.
        int columns = Grid(app).Columns;
        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => app.IsShown("LocalFontSizeField"), Short, "the box again, with its font row");
        Assert.AreEqual(string.Empty, app.Value("LocalFontSizeField"), "empty is the default size");
        app.SetValue("LocalFontSizeField", "99");
        app.Invoke("LocalProgramSave");
        await AppDriver.WaitAsync(() => app.Text("LocalProgramMessage") == "font size must be 6–36", Short, "a refused size");
        app.SetValue("LocalFontSizeField", "20");
        app.Invoke("LocalProgramSave");
        await AppDriver.WaitAsync(() => app.Find("LocalProgramDialog") is null, Short, "Save closes the box");
        await AppDriver.WaitAsync(() => Grid(app).Columns < columns, Short, "the running local tab is at 20 pt: fewer columns");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.AreEqual(20, document.RootElement.GetProperty("localFontSize").GetInt32(), "the size is saved");
        }
    }
}
