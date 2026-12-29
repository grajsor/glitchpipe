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

// The window tests: the connection form and how a connect ends.
public sealed partial class AcceptanceTests
{
    [TestCategory("Release")]
    [TestMethod]
    public async Task A_new_key_type_for_a_known_host_asks_in_the_card()
    {
        await using AppDriver app = await StartAsync();
        // The fixture has no P-521 host key: it will present ed25519 for a host
        // known_hosts only knows by an ECDSA key.
        byte[] other = new byte[40];
        Random.Shared.NextBytes(other);
        string known = $"[{FixtureHost.Address}]:2222 ecdsa-sha2-nistp521 {Convert.ToBase64String(other)}";
        File.WriteAllText(app.KnownHostsPath, known + "\n");

        app.SetValue("TargetField", Modern);
        app.SelectAuth("password");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        string question = await app.WaitConfirmAsync("the question about the new type"); // Cancel is the default
        StringAssert.Contains(question, $"known_hosts has ECDSA for [{FixtureHost.Address}]:2222, but the server sent a new ED25519 key SHA256:");
        StringAssert.EndsWith(question, "· trust the new key too?");
        Assert.AreEqual("Add", app.Text("ConfirmYesButton"));
        StringAssert.StartsWith(app.Text("StatusLine"), $"new type of host key for [{FixtureHost.Address}]:2222 — server sent ED25519 SHA256:");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText") && app.IsShown("StatusReconnect"), Short, "Cancel leaves an ended tab");
        Assert.AreEqual(known, File.ReadAllLines(app.KnownHostsPath).Single(), "Cancel must not append");

        app.Invoke("StatusReconnect");
        _ = await app.WaitConfirmAsync("the question again after Reconnect");
        app.ConfirmYes();
        // The Cancel before it forgot the typed password.
        Term added = await app.ActiveTerminalAsync();
        await added.WaitForAsync("Password:", Short);
        Assert.IsFalse(added.Text().Contains("Accept and save?", StringComparison.Ordinal), "nothing about the key in the terminal");
        await added.TypeAsync(Password);
        await added.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "Add connects again");
        string[] lines = File.ReadAllLines(app.KnownHostsPath);
        Assert.AreEqual(2, lines.Length, "the new key beside the old one");
        Assert.AreEqual(known, lines[0], "the old line stays");
        StringAssert.StartsWith(lines[1], $"[{FixtureHost.Address}]:2222 ssh-ed25519 ");
    }

    [TestMethod]
    public async Task Startup_does_not_wait_for_an_unreachable_host()
    {
        await using var slow = new TcpRelay(2222, holdUpstream: true);
        string hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ')[..2] is [string type, string blob] ? $"[{FixtureHost.Address}]:2222 {type} {blob}\n" : throw new InvalidOperationException();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), hostKey);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "a-slow", folder = "", host = "127.0.0.1", port = slow.Port, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b-fast", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "both startup tabs are created");
        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10),
            "the reachable tab connects while the first is held");
    }

    [TestMethod]
    public async Task A_failed_startup_tab_opens_no_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "a-good", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "b-bad", folder = "", host = FixtureHost.Address, port = 1, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);

        await using AppDriver app = await StartAsync();
        bool sawDialog = false;
        await AppDriver.WaitAsync(
            () =>
            {
                sawDialog |= app.Find("ConnectDialog") is not null;
                AutomationElement[] pills = app.Pills();
                return pills.Length == 2 && pills[1].Current.ItemStatus.Contains("failed", StringComparison.Ordinal);
            },
            TimeSpan.FromSeconds(30),
            "the bad startup tab fails");

        Assert.IsFalse(sawDialog, "no dialog for a failed startup tab");
        Assert.AreEqual(2, app.Pills().Length, "both startup tabs");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.Contains("failed", StringComparison.Ordinal), "the bad tab is failed");
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(
            () =>
            {
                sawDialog |= app.Find("ConnectDialog") is not null;
                return app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal);
            },
            Short,
            "the good startup tab is connected");
        Assert.IsFalse(sawDialog, "no dialog while the good tab connected");

        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the failed tab's links");
        StringAssert.Contains(app.Text("StatusLine"), "connection refused by", "the refusal is on the status line");
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "still no dialog");

        await app.EditSessionAsync();
        Assert.AreEqual(1, app.ConnectDialogCount(), "exactly one connection dialog");
    }

    [TestMethod]
    [TestCategory("Release")]
    public async Task The_form_and_host_keys()
    {
        // Part 1: Connect_from_the_dialog_adds_the_tab_and_closes_it
        await using var relay = new TcpRelay(2222, holdUpstream: true);
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ');
        File.WriteAllText(
            Path.Combine(_directory, "known_hosts"),
            $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        await using AppDriver app = await StartAsync();
        AutomationElement? dialog = null;
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the dialog at start");

        app.SetValue("TargetField", $"sshtest@127.0.0.1:{relay.Port}");
        app.SetValue("PortField", relay.Port.ToString(CultureInfo.InvariantCulture));
        app.SetValue("UserField", "sshtest");
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        app.Invoke("ConnectButton");

        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the tab appears at once");
        await AppDriver.WaitAsync(
            () => app.Find("ConnectDialog") is not null && app.IsShown("CancelConnectButton"),
            Short,
            "the dialog stays with its busy line while connecting");
        relay.Release();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal) && app.Find("ConnectDialog") is null,
            Short,
            "the dialog closes once connected");

        // Part 2: Host_key_prompt_and_every_key_type
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "known_hosts"));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        // This test is about the host-key question itself.

        // First connection asks in the terminal; an empty answer asks again,
        // a non-answer asks again, and n declines without writing known_hosts.
        app.SetValue("TargetField", Modern);
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        app.Invoke("ConnectButton");
        Term term = await app.ActiveTerminalAsync();
        await WaitHostKeyAsync(app, term);
        StringAssert.Contains(term.Text(), $"The authenticity of host '[{FixtureHost.Address}]:2222' can't be established.");
        StringAssert.Contains(term.Text(), "ED25519 key fingerprint is SHA256:");
        Assert.IsNull(app.Dialog(), "no system dialog for the host key");

        int prompts = Occurrences(term.Text(), "Accept and save? (y/n):");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Please type y or n:") == 1, Short, "an empty answer asks again");
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Accept and save? (y/n):") > prompts, Short, "the question asks again");
        await term.TypeAsync("maybe");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Please type y or n:") == 2, Short, "a non-answer asks again");
        await term.TypeAsync("n");
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("MessageLine").Contains("was not trusted", StringComparison.Ordinal), Short, "the not-trusted message");
        Assert.AreEqual($"host key for [{FixtureHost.Address}]:2222 was not trusted", app.Text("MessageLine"));
        Assert.IsFalse(File.Exists(app.KnownHostsPath), "declining must not write known_hosts");

        // The next connection accepts in the terminal, and remembers the key.
        app.Invoke("ConnectButton");
        await WaitHostKeyAsync(app, term);
        await term.TypeAsync("yes");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "yes accepts and saves");
        string firstStatus = app.Text("StatusLine");
        StringAssert.StartsWith(firstStatus, $"connected · {FixtureHost.Address}:2222");
        string firstHelp = app.Get("StatusLine").Current.HelpText;
        StringAssert.Contains(firstHelp, $" · mlkem768x25519-sha256 · {AllowList.Cipher[0]} · ssh-ed25519 SHA256:");
        StringAssert.Matches(firstHelp, new System.Text.RegularExpressions.Regex(@" · \d+×\d+$"));
        Assert.AreEqual($"{FixtureHost.Address} tab", app.Pills()[0].Current.Name);
        Assert.IsFalse(app.IsShown("TargetField"), "a connected tab has no connect row");
        string[] lines = File.ReadAllLines(app.KnownHostsPath);
        Assert.AreEqual(1, lines.Length);
        StringAssert.StartsWith(lines[0], $"[{FixtureHost.Address}]:2222 ssh-ed25519 ");

        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnect");
        await app.EditSessionAsync();

        // Every key type connects; only the first connection asked.
        foreach (string key in new[] { "client_ecdsa384", "client_rsa3072" })
        {
            string status = await app.ConnectAsync(Modern, keyPath: Out(key));
            StringAssert.StartsWith(status, $"connected · {FixtureHost.Address}:2222");
            string help = app.Get("StatusLine").Current.HelpText;
            StringAssert.Contains(help, $" · mlkem768x25519-sha256 · {AllowList.Cipher[0]} · ssh-ed25519 SHA256:");
            StringAssert.Matches(help, new System.Text.RegularExpressions.Regex(@" · \d+×\d+$"));
            Assert.AreEqual($"{FixtureHost.Address} tab", app.Pills()[0].Current.Name);
            Assert.IsFalse(app.IsShown("TargetField"), "a connected tab has no connect row");
            await app.ExitAsync();
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnect");
            await app.EditSessionAsync();
        }

        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        Assert.AreEqual(1, File.ReadAllLines(app.KnownHostsPath).Length);

        // A new tab to the same host does not ask either.
        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        Term fresh = await app.ActiveTerminalAsync();
        Assert.IsFalse(fresh.Text().Contains("Accept and save? (y/n):", StringComparison.Ordinal), "a remembered key is not asked again");

        // Part 3: Password_keyboard_interactive_and_wrong_passwords
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();

        foreach (string target in new[] { Modern, Keyboard })
        {
            _ = await app.ConnectAsync(target, password: "definitely-wrong", expectConnected: false);
            Assert.AreEqual("authentication failed: the server refused the password", app.Text("MessageLine"), target);
            Assert.IsTrue(AppDriver.PillText(app.Pills()[0]).EndsWith("failed", StringComparison.Ordinal), target);

            string status = await app.ConnectAsync(target, password: Password);
            StringAssert.StartsWith(status, "connected", target);
            Assert.AreEqual(string.Empty, app.Text("MessageLine"), "a success clears the message");
            await app.ExitAsync();
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnect");

            // The ended tab keeps its terminal (UI redo stage 2); the next target
            // starts as a user would: close the tab, then New Connection in the
            // empty window. Its tab is again the only one, so Pills()[0] is it.
            await app.ClosePillAsync(0);
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the ended tab closed");
            app.Invoke("EmptyNewConnection");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from New Connection");
        }

        // Part 4: Changed_key_and_legacy_server_fail_inline_without_a_prompt
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        byte[] other = new byte[51];
        Random.Shared.NextBytes(other);
        File.WriteAllText(app.KnownHostsPath, $"[{FixtureHost.Address}]:2222 ssh-ed25519 {Convert.ToBase64String(other)}\n");

        app.SetValue("TargetField", Modern);
        app.SelectAuth("password");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        string question = await app.WaitConfirmAsync("the replace question");
        Assert.IsNull(app.Find("ConnectDialog"), "the form closed");
        Assert.IsFalse(app.IsShown("TargetField"), "no form inline in the tab");
        StringAssert.StartsWith(app.Text("StatusLine"), $"host key changed for [{FixtureHost.Address}]:2222 — server sent ED25519 SHA256:");
        StringAssert.Contains(app.Text("StatusLine"), ", stored SHA256:");
        StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "failed");
        StringAssert.Contains(question, $"the host key of [{FixtureHost.Address}]:2222 changed · stored SHA256:");
        StringAssert.EndsWith(question, "· replace the stored key?");
        await app.WaitFocusAsync("ConfirmCancelButton", "Cancel is the default");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect") && app.IsShown("StatusEditSession"), Short, "Cancel leaves an ended tab");
        Assert.IsFalse(app.IsShown("TargetField"), "still no form inline");
        app.SavePassword($"sshtest@{FixtureHost.Address}:2222", Password);
        app.Invoke("StatusReconnect");
        question = await app.WaitConfirmAsync("the question again after Reconnect");
        StringAssert.EndsWith(question, "· replace the stored key?");
        app.ConfirmYes();
        // The Cancel before it forgot the typed password, and the saved one does not go to the new key by itself (PLAN.md 2.4).
        Term replaced = await app.ActiveTerminalAsync();
        await replaced.WaitForAsync("Send it? (y/n):", Short);
        await replaced.TypeAsync("n");
        await replaced.EnterAsync();
        await replaced.WaitForAsync("Password:", Short);
        await replaced.TypeAsync(Password);
        await replaced.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "Replace connects again");
        string[] lines4 = File.ReadAllLines(app.KnownHostsPath);
        Assert.AreEqual(1, lines4.Length, "one line for the host");
        Assert.IsFalse(lines4[0].Contains(Convert.ToBase64String(other), StringComparison.Ordinal), "the old key is gone");
        await app.ExitAsync();

        // The legacy half needs a form again: the ended tab's own (added here;
        // the old test went straight from one connect to the next).
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the form on the ended tab");
        await AppDriver.WaitAsync(() => app.Text("HostKeyState") == "host keys known · ED25519", Short, "the form says which keys are known");
        app.Invoke("ForgetHostKeysButton");
        await AppDriver.WaitAsync(() => !app.IsShown("HostKeyStateRow"), Short, "forgotten at once");
        Assert.AreEqual(0, File.ReadAllLines(app.KnownHostsPath).Length, "known_hosts holds no line for the host");

        _ = await app.ConnectAsync(Legacy, password: Password, expectConnected: false);
        string legacy = app.Text("MessageLine");
        StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "failed");
        Assert.AreEqual("no common key exchange: server offers only diffie-hellman-group14-sha1 · too old for this app", legacy, legacy);
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_failed_connect_keeps_the_dialog_and_cancel_removes_the_tab()
    {
        await using AppDriver app = await StartAsync();
        AutomationElement? dialog = null;
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the dialog at start");

        app.SetValue("TargetField", Modern);
        app.SetValue("PortField", "2222");
        app.SetValue("UserField", "sshtest");
        app.SelectAuth("password");
        app.SetValue("PasswordField", "definitely-wrong");
        app.Invoke("ConnectButton");

        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the tab appears for the attempt");
        await AppDriver.WaitAsync(
            () => app.Find("ConnectDialog") is not null &&
                app.Text("MessageLine").StartsWith("authentication failed", StringComparison.Ordinal),
            Short,
            "the dialog keeps the failure");
        StringAssert.Contains(app.Pills()[0].Current.ItemStatus, "failed", "the pill says the connect failed");

        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "Cancel removes the tab it added");
        Assert.IsTrue(app.IsShown("EmptyState"), "the empty state");
    }

    [TestMethod]
    public async Task Cancel_stops_a_reconnect_from_edit_session()
    {
        await using var relay = new TcpRelay(2222);
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ');
        File.WriteAllText(
            Path.Combine(_directory, "known_hosts"),
            $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog at start");
        app.SetValue("TargetField", "127.0.0.1");
        app.SetValue("PortField", relay.Port.ToString(CultureInfo.InvariantCulture));
        app.SetValue("UserField", "sshtest");
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
        Assert.AreEqual(1, app.Pills().Length, "one tab after connect");

        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("echo cancel-keep-$((6*7))");
        await page.WaitForAsync("cancel-keep-42");
        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's links");

        // Cancel keeps an ended tab: a refused reconnect's dialog leaves it, its
        // links and its output alone.
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from Edit Session");
        app.SetValue("PortField", "1");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine").Length > 0 && app.Find("ConnectDialog") is not null,
            Short,
            "the failed connect keeps the dialog");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        Assert.AreEqual(1, app.Pills().Length, "the ended tab is not removed with the dialog");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab keeps its Reconnect");
        Assert.IsTrue(page.Text().Contains("cancel-keep-42", StringComparison.Ordinal), "the ended tab keeps its output");

        relay.HoldNext();
        await app.EditSessionAsync();
        app.SetValue("PortField", relay.Port.ToString(CultureInfo.InvariantCulture));
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => relay.Accepted == 2, Short, "the held second connection");

        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        Assert.AreEqual(1, app.Pills().Length, "the ended tab is still there");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab still offers Reconnect");
        StringAssert.Contains(page.Text(), "cancel-keep-42", "the ended tab keeps its pre-exit output");

        // The held login is allowed to complete late: the cancelled attempt is
        // disposed when it succeeds instead of being kept (PLAN.md 3.1).
        relay.Release();
        await AppDriver.WaitAsync(() => relay.Open == 0, Short, "the cancelled connection disposed after the late success");
        await AppDriver.PauseAsync(1000); // negative window: a cancelled connect never comes back
        Assert.IsFalse(app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), "no connection after Cancel");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task An_ended_tab_keeps_its_terminal_and_offers_reconnect()
    {
        // A lost connection retries every second, so the part at the end is quick.
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RECONNECT_INTERVAL"] = "1" });
        AutomationElement? dialog = null;
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the dialog at start");
        await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("echo kept-$((6*7))");
        await page.WaitForAsync("kept-42");

        await page.RunAsync("exit");
        await AppDriver.WaitAsync(
            () => app.IsShown("StatusReconnect") && app.Find("ConnectDialog") is null,
            Short,
            "the ended tab's Reconnect and no dialog");
        Assert.IsTrue(app.IsShown("StatusEditSession"), "Edit Session is offered");
        StringAssert.Contains(page.Text(), "kept-42", "the terminal keeps its output");
        Assert.AreEqual(1, app.Pills().Length, "the tab stays");

        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "Reconnect reconnects in the same tab");
        Assert.AreEqual(1, app.Pills().Length, "the same tab, no new pill");

        // r after exit reconnects in the same tab, as after a loss.
        Term reconnected = await app.ActiveTerminalAsync();
        await reconnected.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab again");
        await reconnected.TypeAsync("r");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "r reconnects after exit");
        Assert.AreEqual(1, app.Pills().Length, "still the same tab");

        // A lost connection says so, keeps its scrollback, retries, and comes back.
        await reconnected.RunAsync("echo before-$((1+1))");
        await reconnected.WaitForAsync("before-2");
        await reconnected.RunAsync("kill -9 $PPID");
        await reconnected.WaitForAsync("[connection lost: ", TimeSpan.FromSeconds(10));
        StringAssert.Contains(reconnected.Text(), "reconnecting in 1 s · r retries now");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("retrying", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            "the tab says retrying while the timer runs");
        // The connection r had made was lost within a minute, so its attempt still counts (PLAN.md 3.7).
        await reconnected.WaitForAsync("[reconnected after 2 attempts]", TimeSpan.FromSeconds(15));
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connected again");
        StringAssert.Contains(reconnected.Text(), "before-2", "the scrollback stays");
    }

    [TestMethod]
    public async Task A_background_tab_ending_opens_no_dialog()
    {
        await using AppDriver app = await StartAsync();
        AutomationElement? dialog = null;
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the dialog at start");
        await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));

        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => (dialog = app.Find("ConnectDialog")) is not null, Short, "the second tab's dialog");
        await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "two connected tabs");
        Term second = await app.ActiveTerminalAsync();

        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the first tab active");
        Term first = await app.ActiveTerminalAsync();
        await second.RunAsync("exit");

        await AppDriver.WaitAsync(
            () => AppDriver.PillText(app.Pills()[1]).Contains("closed", StringComparison.Ordinal) ||
                AppDriver.PillText(app.Pills()[1]).Contains("retrying", StringComparison.Ordinal),
            Short,
            "the background tab ended");
        Assert.IsNull(app.Find("ConnectDialog"), "a background tab ending opens no dialog");
        Assert.IsTrue(app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), "the active tab still shows its session");
        Assert.AreEqual(app.FocusedHwnd(), first.Hwnd, "the first tab still has the keyboard");
    }

    [TestMethod]
    public async Task A_closed_port_asks_no_password()
    {
        const int closedPort = 2226;
        Assert.IsFalse(IsPortOpen(closedPort), $"{closedPort} is closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new[]
            {
                new { name = "gone", folder = "", host = FixtureHost.Address, port = closedPort, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("gone");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the failed tab links");
        Term term = await app.ActiveTerminalAsync();
        Assert.IsFalse(term.Text().Contains("Password:", StringComparison.Ordinal), "nothing is asked before the server answers");
        await app.EditSessionAsync();
        Assert.AreEqual(string.Empty, ((ValuePattern)app.Get("PasswordField").GetCurrentPattern(ValuePattern.Pattern)).Current.Value, "no secret is in the form");

        // A refused port reaches the form's message line and connects nothing.
        app.SetValue("PortField", "0");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine").StartsWith("port must be", StringComparison.Ordinal),
            Short,
            "the form's port error");

        app.SetValue("PortField", "2222");
        app.Get("ConnectButton").SetFocus();
        await app.WaitFocusAsync("ConnectButton", "the keyboard on Connect");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "password is empty", Short, "the empty form password");
        // The empty password leaves the focus in the password box, not on Connect.
        await app.WaitFocusAsync("PasswordField", "the password box's focus");
        Assert.AreEqual(0, app.SshConnects(2222), "no secret reached the server: nothing connected to 2222");
        Assert.AreEqual(1, app.SshConnects(2226), "the closed port was tried once");
    }

    [TestMethod]
    public async Task A_sleeping_host_is_woken_then_connected()
    {
        // A loopback SSH port that is closed until the relay below starts, and
        // a UDP port to catch the magic packet.
        var picker = new TcpListener(IPAddress.Loopback, 0);
        picker.Start();
        int sleepy = ((IPEndPoint)picker.LocalEndpoint).Port;
        picker.Stop();
        int wakePort;
        using (var free = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            wakePort = ((IPEndPoint)free.Client.LocalEndPoint!).Port;
        }

        // The session dials 127.0.0.1, so its host key is listed under that name
        // (the fixture's own address differs on the build VM).
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{sleepy} {hostKey[0]} {hostKey[1]}\n");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "sleeper", folder = "", host = "127.0.0.1", port = sleepy, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", wakeMac = "9c:6b:00:86:08:9e", wakeWait = 30 },
            },
        }));

        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, wakePort));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_WAKE_BROADCAST"] = $"127.0.0.1:{wakePort}" });

        await app.OpenSavedAsync("sleeper");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("waking 127.0.0.1", StringComparison.Ordinal),
            Short,
            "the status says it is waking the host");

        UdpReceiveResult received = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(Wake.MagicPacket("9c:6b:00:86:08:9e"), received.Buffer, "the magic packet for the session's MAC");
        Assert.AreEqual(0, app.SshConnects(sleepy), "no connection before the port answers");

        // Greyed, not hidden: the menu keeps its items whatever the tab's state (PLAN.md 7).
        (IntPtr waking, _, string[] wakingItems) = await TabMenuAsync(app);
        CollectionAssert.Contains(wakingItems, "Edit Session…", "the menu keeps Edit Session");
        Assert.IsFalse((await app.WaitMenuItemAsync("Edit Session…", Short)).Current.IsEnabled, "a tab still connecting has Edit Session greyed");
        await CloseTabMenuAsync(app, waking);

        // The host wakes: the relay starts listening on its port.
        await using var relay = new TcpRelay(2222, listenPort: sleepy);

        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            "the woken host is connected");
        Assert.AreEqual(1, app.SshConnects(sleepy), "one connection, after the wake");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Connect_screen_saves_and_connects()
    {
        await using AppDriver app = await StartAsync();

        // Every option is on the first screen; user@host:port splits into its fields.
        app.SetValue("TargetField", Modern);
        app.SetValue("FormName", "lab");
        app.SetValue("FormFolder", "home");
        app.SelectAuth("password");
        Assert.IsFalse(app.IsShown("KeyPathField"), "password auth has no key field");
        app.SetValue("PasswordField", Password);
        Toggle(app, "SavePasswordCheck");
        app.SelectCombo("TerminalCombo", "xterm");
        app.Invoke("SaveConnectButton");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "Save & Connect");
        (IntPtr editMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(editMenu), Short, "the menu closes before Edit Session");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "Edit Session opens the form on a connected tab");
        Assert.AreEqual("lab", app.Value("FormName"), "the tab's own session");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine").EndsWith(" · the font and colours change now, the rest at the next connect", StringComparison.Ordinal), Short, "Save says when it applies");
        app.Invoke("ConnectButton");
        Assert.AreEqual("reconnect lab with these settings?", await app.WaitConfirmAsync("the reconnect question"), "Connect asks first");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "Cancel");
        Assert.IsNotNull(app.Find("ConnectDialog"), "Cancel keeps the form");
        StringAssert.StartsWith(app.Text("StatusLine"), "connected", "and the connection");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "Escape closes the form");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions")[0];
            Assert.AreEqual("lab", row.GetProperty("name").GetString());
            Assert.AreEqual("home", row.GetProperty("folder").GetString());
            Assert.AreEqual(FixtureHost.Address, row.GetProperty("host").GetString());
            Assert.AreEqual(2222, row.GetProperty("port").GetInt32());
            Assert.AreEqual("sshtest", row.GetProperty("user").GetString());
            Assert.AreEqual("password", row.GetProperty("auth").GetString());
            Assert.AreEqual("xterm", row.GetProperty("terminal").GetString());
            Assert.IsFalse(row.GetProperty("startup").GetBoolean());
        }

        Assert.AreEqual(Password, app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"));
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("echo form-$TERM");
        await page.WaitForAsync("form-xterm");

        // Connect on a connected tab, answered Yes: the tab reconnects with the
        // form as it stands (not saved, so the saved row keeps xterm).
        (IntPtr againMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(againMenu), Short, "the menu closes before Edit Session");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "Edit Session opens the form again");
        app.SelectCombo("TerminalCombo", "xterm-direct");
        app.Invoke("ConnectButton");
        Assert.AreEqual("reconnect lab with these settings?", await app.WaitConfirmAsync("the reconnect question"), "Connect asks first");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "Reconnect closes the form");
        page = await app.ActiveTerminalAsync();
        await page.WaitForAsync("[reconnected after", Short);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects again");
        await page.RunAsync("echo form-$TERM");
        await page.WaitForAsync("form-xterm-direct");
        await app.ExitAsync();

        // Back on the connect screen: the drawer's Edit fills the form; Connect
        // uses the saved password.
        await app.WaitSavedAsync("lab");
        await app.ShowDrawerAsync();
        Assert.IsNotNull(app.DrawerFolderRow("home"), "the folder row");
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session closes the drawer");
        Assert.AreEqual(string.Empty, app.Value("TargetField"));
        Assert.AreEqual("22", app.Value("PortField"));
        await app.EditSavedAsync("lab");
        await AppDriver.WaitAsync(() => app.Value("TargetField") == FixtureHost.Address, Short, "the form from lab");
        Assert.AreEqual("2222", app.Value("PortField"));
        Assert.AreEqual("sshtest", app.Value("UserField"));
        Assert.AreEqual("password", app.ComboSelection("AuthCombo"));
        Assert.AreEqual("xterm", app.ComboSelection("TerminalCombo"));
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connected without typing the password");
        await app.ExitAsync();
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the form on the ended tab");
        app.SetValue("PortField", "1");
        app.Invoke("SaveConnectButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "Save & Connect closes the form at once");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect") && app.IsShown("StatusEditSession"), TimeSpan.FromSeconds(20), "the failure lands in the tab");
        StringAssert.EndsWith(AppDriver.PillText(app.Pills()[^1]), "failed");
        using (JsonDocument saved = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            Assert.AreEqual(1, saved.RootElement.GetProperty("sessions")[0].GetProperty("port").GetInt32(), "the save happened first");
        }

        // Rename, key auth, connect at startup: one Save.
        await app.WaitSavedAsync("lab");
        await app.EditSavedAsync("lab");
        app.SetValue("FormName", "lab2");
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        Toggle(app, "StartupCheck");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("lab2");
        await app.WaitSavedAsync("lab", present: false);
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions").EnumerateArray().Single();
            Assert.AreEqual("lab2", row.GetProperty("name").GetString());
            Assert.AreEqual("key", row.GetProperty("auth").GetString());
            Assert.AreEqual(Out("client_ed25519"), row.GetProperty("keyPath").GetString());
            Assert.IsTrue(row.GetProperty("startup").GetBoolean());
        }

        Assert.IsNull(app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "key auth forgets the saved password");
    }

    [TestMethod]
    public async Task A_lost_connection_retries_then_waits_for_r()
    {
        // The schedule is the setting's: 1 s then 3 s, the last repeating; 16 s
        // to give up, long enough for the stepped status lines to show (the
        // give-up override is still the test's switch).
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "reconnectDelaysSeconds": [1, 3] }""");
        var env = new Dictionary<string, string> { ["SSH_RECONNECT_GIVEUP"] = "16" };
        await using AppDriver app = await StartAsync(env);
        StringAssert.StartsWith(await app.ConnectAsync(Modern, keyPath: Out("client_ed25519")), "connected");
        Term term = await app.ActiveTerminalAsync();

        // The connection is cut: the terminal says so, keeps its scrollback and reconnects.
        await term.RunAsync("echo before-$((1+1))");
        await term.WaitForAsync("before-2");
        await term.RunAsync("kill -9 $PPID");
        await term.WaitForAsync("[connection lost: ", TimeSpan.FromSeconds(10));
        StringAssert.Contains(term.Text(), "reconnecting in 1 s · r retries now");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("retrying", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            "the tab says retrying while the timer runs");
        await term.WaitForAsync("[reconnected after 1 attempt]", TimeSpan.FromSeconds(15));
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connected again");
        StringAssert.Contains(term.Text(), "before-2", "the scrollback stays");

        // The server stays away: the connection lasted less than a minute, so the
        // schedule goes on at its second step, 3 s, then 3 s; after the give-up
        // time, which counts from the first loss, the tab waits for r.
        StopFixture();
        try
        {
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("attempt 2 · next in 3 s", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15),
                "the second delay, and the first try counted");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("attempt 3 · next in 3 s", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "the last delay repeats");
            await term.WaitForAsync("[could not reconnect for 16 s: ", TimeSpan.FromSeconds(30));
            Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");
            StringAssert.Contains(app.Pills()[0].Current.ItemStatus, "closed", "the given-up tab says closed");
            Assert.IsFalse(app.IsShown("ConnectButton"), "the terminal stays, not the connect screen");

            // r starts the schedule again; Escape and Stop each end the wait for the next try, and nothing is tried after that.
            const string Stopped = "disconnected · reconnect stopped · press r to reconnect";
            foreach (string way in new[] { "Escape", "Stop" })
            {
                await term.TypeAsync("r");
                await AppDriver.WaitAsync(
                    () => app.Text("StatusLine").Contains("attempt 2 · next in 3 s", StringComparison.Ordinal) && app.IsShown("StatusStop"),
                    TimeSpan.FromSeconds(15),
                    $"r tries again, and waits for its third try, before {way}");
                if (way == "Escape")
                {
                    await term.EscapeAsync();
                }
                else
                {
                    app.Invoke("StatusStop");
                }

                await AppDriver.WaitAsync(() => app.Text("StatusLine") == Stopped, Short, $"{way} ends the wait");
                Assert.IsFalse(app.IsShown("StatusStop"), $"nothing is left to stop after {way}");
                Assert.IsTrue(app.IsShown("StatusReconnect"), $"Reconnect stays after {way}");
            }

            await AppDriver.PauseAsync(3500); // negative window: longer than the 3 s the stopped try had left
            Assert.AreEqual(Stopped, app.Text("StatusLine"), "a stopped tab tries nothing by itself");
        }
        finally
        {
            await StartFixtureAsync();
        }

        await term.TypeAsync("r");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), TimeSpan.FromSeconds(20), "r reconnects");

        // exit is not a loss: the connect screen, no retry.
        await term.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab Reconnect");
        StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · connection closed");

        // With the switch off a loss waits for r and retries nothing.
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "Reconnect reconnects the ended tab");
        await app.OpenSettingsAsync();
        app.Invoke("SettingsPageConnections");
        Toggle(app, "ReconnectCheck");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the reconnect switch saved");
        StringAssert.Contains(
            File.ReadAllText(Path.Combine(_directory, "settings.json")),
            "\"reconnectAutomatically\": false",
            "the switch is off in the file");
        await app.EscapeAsync();

        Term off = await app.ActiveTerminalAsync();
        await off.RunAsync("kill -9 $PPID");
        // The scrollback already holds earlier losses, so the wait is on the
        // status line's new state, not on the terminal's old text.
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").EndsWith("· press r to reconnect", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            "the off loss waits for r");
        StringAssert.Contains(off.Text(), "· press r to reconnect]");

        // Negative window, anchored on the loss's own status: 1.5 s is longer
        // than the first delay (1 s), so a retry would have counted an attempt
        // on the status line by now.
        await AppDriver.PauseAsync(1500);
        Assert.IsFalse(app.Text("StatusLine").Contains("attempt", StringComparison.Ordinal), "nothing retries while reconnect is off");

        await off.TypeAsync("r");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "r reconnects with reconnect off");
    }

    [TestMethod]
    public async Task Reconnect_asks_for_the_proxy_password()
    {
        using var proxy = new HttpConnectProxy("px", "proxy-pw");
        await using AppDriver app = await StartAsync();
        app.SetValue("TargetField", Modern);
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("ProxyField"), Short, "the advanced options");
        app.SetValue("ProxyField", $"http://px@127.0.0.1:{proxy.Port}");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine") == $"enter the password for proxy http 127.0.0.1:{proxy.Port}",
            Short,
            "the proxy password asked for");
        app.SetValue("ProxyPasswordField", "proxy-pw");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connected through the proxy");
        Term term = await app.ActiveTerminalAsync();

        StopFixture();
        bool started = false;
        try
        {
            await term.WaitForAsync("[connection lost: ", TimeSpan.FromSeconds(10));
            await term.TypeAsync("r");
            await term.WaitForAsync("Password for proxy px@", Short);
            await term.TypeAsync("proxy-pw");
            await StartFixtureAsync();
            started = true;
            await term.EnterAsync();
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "reconnected through the proxy");
        }
        finally
        {
            // Started once: a second up.sh after a pass cost 2.2 s (the
            // 2026-12-14 slow-test findings, B).
            if (!started)
            {
                await StartFixtureAsync();
            }
        }
    }

    [TestMethod]
    public async Task The_form_connects_refuses_and_asks()
    {
        // Part 1: A_failed_connect_puts_the_keyboard_on_connect
        await using AppDriver app = await StartAsync();
        app.SetValue("TargetField", "127.0.0.1");
        app.SetValue("PortField", "1");
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine").Contains("connection refused", StringComparison.Ordinal),
            Short,
            "the refusal");
        await app.WaitFocusAsync("ConnectButton", "the retry action has the keyboard");

        // The first refusal's message still stands: the second attempt is counted.
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.SshConnects(1) == 2, Short, "the retry action tries again");
        await AppDriver.WaitAsync(
            () => app.Get("ConnectButton").Current.IsEnabled && app.Text("MessageLine").Contains("connection refused", StringComparison.Ordinal),
            Short,
            "the second refusal");

        // Part 2: Rdp_a_refused_connection_says_why
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        app.SelectCombo("ProtocolCombo", "rdp");
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "3399");
        app.SetValue("UserField", "sshtest");
        app.SetValue("PasswordField", "not-used");
        app.Invoke("ConnectButton");

        await AppDriver.WaitAsync(() => !app.Text("MessageLine").StartsWith("saved", StringComparison.Ordinal) &&
                                        app.Text("MessageLine").Length > 0 &&
                                        !app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30), "the refused connection's message");
        Assert.IsTrue(app.IsShown("ConnectButton"), "the connect screen is back");
        Assert.IsTrue(app.Get("ConnectButton").Current.IsEnabled, "Connect is enabled again");
        Assert.IsTrue(AppDriver.PillText(app.Pills()[0]).EndsWith("failed", StringComparison.Ordinal),
            "a refused connection is a failure");

        // Part 3: Reconnect_asks_for_the_passphrase
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closed");
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519_enc"), expectConnected: false);
        StringAssert.StartsWith(app.Text("MessageLine"), "key is encrypted — enter passphrase for ");
        app.SetValue("PasswordField", "fixture-passphrase");
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
        Term term = await app.ActiveTerminalAsync();

        // The connection is cut from the server's side, as the lost-connection
        // test does: no restart of the whole fixture (two up.sh runs, ~6.5 s;
        // the 2026-12-14 slow-test findings, B). A typed passphrase is not kept,
        // so nothing reconnects until r.
        await term.RunAsync("kill -9 $PPID");
        await term.WaitForAsync("[connection lost: ", TimeSpan.FromSeconds(10));
        await term.TypeAsync("r");
        await term.WaitForAsync("Enter passphrase for ssh-fixture:", Short);
        await term.TypeAsync("fixture-passphrase");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "reconnected with the passphrase");

        // Part 4: Empty_user_asks_like_putty_and_kerberos_is_offered
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();

        // "if empty: ask": Connect asks "login as" in the form and waits.
        Assert.AreEqual($"Windows user ({Environment.UserName})", app.ComboSelection("UserModeCombo"), "the default, as ssh");
        app.SetValue("TargetField", $"{FixtureHost.Address}:2222");
        app.SetValue("UserField", string.Empty);
        app.SelectCombo("UserModeCombo", "ask (login as)");
        app.SelectAuth("password");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "login as: enter the user name", Short, "login as");
        await app.WaitFocusAsync("UserField", "the user field waits for the name");
        app.SetValue("UserField", "sshtest");
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
        await app.ExitAsync();

        // Kerberos needs neither key nor password; SSPI has no ticket for the
        // fixture realm, so the message comes from the Kerberos step.
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the connect screen");
        app.SetValue("TargetField", $"{FixtureHost.Address}:2225");
        app.SelectAuth("kerberos");
        Assert.IsFalse(app.IsShown("KeyPathField"), "kerberos has no key field");
        Assert.IsFalse(app.IsShown("PasswordField"), "kerberos has no password field");
        await app.PressConnectAsync(expectConnected: false, $"{FixtureHost.Address}:2225");
        StringAssert.StartsWith(app.Text("MessageLine"), "kerberos: ");

        // Saved with an empty user and "Windows user": both kept as typed.
        app.SetValue("UserField", string.Empty);
        app.SelectCombo("UserModeCombo", $"Windows user ({Environment.UserName})");
        app.SetValue("FormName", "krb");
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("DelegateKerberosCheck"), Short, "the advanced options");
        Toggle(app, "DelegateKerberosCheck");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("krb");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        JsonElement row = document.RootElement.GetProperty("sessions").EnumerateArray().Single();
        Assert.AreEqual("kerberos", row.GetProperty("auth").GetString());
        Assert.AreEqual(string.Empty, row.GetProperty("user").GetString());
        Assert.IsFalse(row.GetProperty("askUser").GetBoolean());
        Assert.IsTrue(row.GetProperty("delegateKerberos").GetBoolean(), "delegation is saved with the session");
        Assert.AreEqual(string.Empty, row.GetProperty("keyPath").GetString());
    }

    [TestMethod]
    public async Task A_network_key_path_asks_before_opening()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "folders": [], "sessions": [
              { "name": "net", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "\\\\127.0.0.1\\nope\\key", "terminal": "xterm-256color" } ] }
            """);
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("net");

        string title = app.PillTitle(0);
        string question = await app.WaitConfirmAsync();
        Assert.AreEqual($@"{title}: the key is on a network share (\\127.0.0.1\nope\key) · open it?", question);
        await app.WaitFocusAsync("ConfirmCancelButton", "Cancel is the default");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the cancelled tab links");
        Assert.AreEqual("connect cancelled", app.Text("StatusLine"), "the cancellation on the status line");
        StringAssert.Contains(app.Pills()[0].Current.ItemStatus, "failed", "the pill says failed");
        Assert.IsNull(app.Dialog(), "no system dialog");
    }

    [TestMethod]
    public async Task The_form_advanced_proxy_and_cancel()
    {
        // Part 1: Advanced_options_reach_the_server_and_are_kept
        await using AppDriver app = await StartAsync();

        // Hidden until asked for; "default" names the settings page's value.
        Assert.IsFalse(app.IsShown("EnvironmentField"));
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("EnvironmentField"), Short, "the advanced options");

        app.SetValue("EnvironmentField", "no equals here");
        app.SetValue("TargetField", Modern);
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine").StartsWith("environment: ", StringComparison.Ordinal), Short, "a refused line");

        app.SetValue("EnvironmentField", "LC_FKSHH_UI=from the form\nFKSHH_NOT_ACCEPTED=1");
        app.SelectCombo("CompressionCombo", "zlib");
        app.SetValue("KeepAliveField", "10");
        int forward;
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            forward = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }

        await app.SetFormForwardsAsync($"L {forward}:127.0.0.1:2222");
        using var x = new FakeXServer();
        app.SetValue("X11Field", $"127.0.0.1:{x.Number}");
        app.SetValue("LoginCommandsField", "echo login-$((6*7))");
        string status = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        StringAssert.Contains(status, " · env not accepted: FKSHH_NOT_ACCEPTED");
        StringAssert.Contains(status, $" · zlib · fwd L {forward}");
        StringAssert.Contains(status, $" · X11 to 127.0.0.1:{x.Number}");
        using (var client = new System.Net.Sockets.TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, forward);
            byte[] banner = new byte[7];
            await client.GetStream().ReadExactlyAsync(banner);
            Assert.AreEqual("SSH-2.0", System.Text.Encoding.ASCII.GetString(banner), "the forward reaches the server's sshd");
        }

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("login-42");
        await term.RunAsync("echo \"ui-$LC_FKSHH_UI\"");
        await term.WaitForAsync("ui-from the form");
        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("SaveSessionButton"), Short, "the connect screen");

        // Saved with the session; a folder move, then Edit: every advanced field is in the form.
        app.SetValue("FormName", "adv");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("adv");
        await app.ShowDrawerAsync();
        await app.DrawerMoreAsync("DrawerNewFolder");
        app.SetValue("DrawerNewFolderField", "lab");
        await app.TypeIntoFocusAsync(string.Empty, enter: true);
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab") is not null, Short, "the lab folder");
        await app.MoveSavedToAsync("adv", "lab");
        await AppDriver.WaitAsync(
            () => File.ReadAllText(app.SessionsPath).Contains("\"folder\": \"lab\"", StringComparison.Ordinal),
            Short,
            "the move");
        await app.EditSavedAsync("adv");
        Assert.AreEqual("10", app.Value("KeepAliveField"));
        Assert.AreEqual("zlib", app.ComboSelection("CompressionCombo"));
        Assert.AreEqual("LC_FKSHH_UI=from the form\nFKSHH_NOT_ACCEPTED=1", app.Value("EnvironmentField"));
        Assert.AreEqual("echo login-$((6*7))", app.Value("LoginCommandsField"));
        AutomationElement[] forwards = app.FormForwardRows();
        Assert.AreEqual(1, forwards.Length, "the form's one forward");
        Assert.AreEqual($"L {forward}:127.0.0.1:2222", forwards[0].Current.Name, "the form's forward");
        Assert.AreEqual($"127.0.0.1:{x.Number}", app.Value("X11Field"));
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        JsonElement row = document.RootElement.GetProperty("sessions").EnumerateArray().Single();
        Assert.AreEqual(10, row.GetProperty("keepAlive").GetInt32());
        Assert.IsTrue(row.GetProperty("compression").GetBoolean());
        Assert.AreEqual("LC_FKSHH_UI=from the form\nFKSHH_NOT_ACCEPTED=1", row.GetProperty("environment").GetString());
        Assert.AreEqual($"L {forward}:127.0.0.1:2222", row.GetProperty("forwards").GetString());
        Assert.AreEqual($"127.0.0.1:{x.Number}", row.GetProperty("x11").GetString());
        Assert.AreEqual("echo login-$((6*7))", row.GetProperty("loginCommands").GetString());

        // Part 2: A_proxy_with_a_password_connects_and_keeps_it_in_credential_manager
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the form closed");
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        using var proxy = new HttpConnectProxy("px", "proxy-pw");
        app.SetValue("TargetField", Modern);
        app.SelectAuth("key");
        await app.PickKeyAsync(Out("client_ed25519"));
        app.SetValue("FormName", "via-proxy");
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("ProxyField"), Short, "the advanced options");

        // A proxy with a user needs its password before anything is sent.
        app.SetValue("ProxyField", $"http://px@127.0.0.1:{proxy.Port}");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == $"enter the password for proxy http 127.0.0.1:{proxy.Port}", Short, "the proxy password asked for");
        await app.WaitFocusAsync("ProxyPasswordField", "the proxy password box has the focus");

        app.SetValue("ProxyPasswordField", "proxy-pw");
        app.Invoke("SaveConnectButton");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connected through the proxy");
        StringAssert.Contains(app.Text("StatusLine"), $" · via http 127.0.0.1:{proxy.Port}");
        Assert.AreEqual($"{FixtureHost.Address}:2222", proxy.LastTarget);

        // Saved: the proxy in sessions.json, its password only in Credential Manager.
        Assert.AreEqual("proxy-pw", app.SavedPassword($"proxy:px@127.0.0.1:{proxy.Port}"));
        string json = File.ReadAllText(app.SessionsPath);
        StringAssert.Contains(json, $"\"proxy\": \"http://px@127.0.0.1:{proxy.Port}\"");
        Assert.IsFalse(json.Contains("proxy-pw", StringComparison.Ordinal), "no proxy password in the file");

        // Again, with the box empty: the saved password.
        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the connect screen");
        Assert.AreEqual(string.Empty, ((ValuePattern)app.Get("ProxyPasswordField").GetCurrentPattern(ValuePattern.Pattern)).Current.Value, "the box was cleared");
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
        await app.ExitAsync();

        // Part 3: Connecting_can_be_cancelled
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        await using var relay = new TcpRelay(2222, holdUpstream: true);

        void FillConnectForm()
        {
            app.SetValue("TargetField", "127.0.0.1");
            app.SetValue("UserField", "sshtest");
            app.SetValue("PortField", relay.Port.ToString(CultureInfo.InvariantCulture));
            app.SelectAuth("password");
            app.SetValue("PasswordField", Password);
            app.Invoke("ConnectButton");
        }

        FillConnectForm();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog stays while connecting");
        await AppDriver.WaitAsync(() => relay.Accepted == 1, Short, "the relay connection");
        Assert.IsTrue(app.IsShown("CancelConnectButton"), "Cancel while connecting");

        // The dialog's Cancel cancels the attempt and takes the tab it added.
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the connecting tab removed");
        Assert.IsTrue(app.IsShown("EmptyState"), "the empty state");
        Assert.IsFalse(app.HasExited, "the app is still up");
        // A cancel closes the socket at once (PLAN.md 2; it stayed until the
        // 10 s connect timeout before 2026-12-14): 3 s, not 10.
        await AppDriver.WaitAsync(() => relay.Open == 0, TimeSpan.FromSeconds(3), "the app closed its relay pair");

        // A tab opened from the drawer connects without the dialog; closing it
        // while connecting asks nothing and leaves the app up.
        File.WriteAllText(app.SessionsPath, JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "held", folder = "", host = "127.0.0.1", port = relay.Port, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"sshtest@127.0.0.1:{relay.Port}", Password);
        await app.OpenSavedAsync("held");
        await AppDriver.WaitAsync(() => relay.Accepted == 2, Short, "the held relay connection");
        Assert.AreEqual(1, app.Pills().Length, "the opened tab");
        await app.ClosePillAsync(0);
        Assert.IsNull(app.Dialog(), "closing a connecting tab asks nothing");
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "no header question either");
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the connecting tab closed");
        Assert.IsFalse(app.HasExited, "the app is still up");
        // A cancel closes the socket at once (PLAN.md 2; it stayed until the
        // 10 s connect timeout before 2026-12-14): 3 s, not 10.
        await AppDriver.WaitAsync(() => relay.Open == 0, TimeSpan.FromSeconds(3), "the app closed its relay pair");

        // An RDP connect through a jump host that does not answer can be cancelled too (V13).
        File.WriteAllText(app.SessionsPath, $$"""
            { "version": 4, "sessions": [
              { "name": "hop-held", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm-256color" },
              { "name": "rdp-held", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "hop-held", "rdp": {} } ] }
            """);
        int accepted = relay.Accepted;
        await app.ShowDrawerAsync(); // a fresh read of the file
        await app.OpenSavedAsync("rdp-held");
        await AppDriver.WaitAsync(() => relay.Accepted == accepted + 1, Short, "the jump host's connection");
        Assert.IsTrue(app.IsShown("CancelConnectButton"), "Cancel while the rdp tab's jump host connects");
        app.Invoke("CancelConnectButton");
        // A tab opened from the drawer has no dialog: the cancel ends it the way
        // every cancelled connect there ends, with the reason on its status line.
        await AppDriver.WaitAsync(() => app.Text("StatusLine") == "connect cancelled", Short, "the rdp connect is cancelled");
        Assert.IsFalse(app.IsShown("CancelConnectButton"), "the attempt is over");
        Assert.IsTrue(app.IsShown("RdpEndedReconnect"), "the tab offers the ways on");
        // A jump client that never finished connecting is SSH.NET's to close:
        // its session is not reachable from Dispose until the connect returns, so
        // the socket goes when its own connection timeout (10 s) does.
        // The jump host's connect is cancelled the same way: 5 s, not 25.
        await AppDriver.WaitAsync(() => relay.Open == 0, TimeSpan.FromSeconds(5), "the jump connection is closed");
    }

    [TestMethod]
    public async Task Connect_form_key_field_lists_default_and_keys()
    {
        string keyDir = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keyDir);
        File.Copy(Out("client_ed25519"), Path.Combine(keyDir, "id_ed25519"), overwrite: true);
        File.Copy(Out("client_rsa3072"), Path.Combine(keyDir, "id_rsa"), overwrite: true);
        File.Copy(Out("client_ed25519.pub"), Path.Combine(keyDir, "id_ed25519.pub"), overwrite: true);
        var env = new Dictionary<string, string> { ["SSH_KEY_DIR"] = keyDir };

        await using AppDriver app = await StartAsync(env);
        CollectionAssert.Contains(app.ComboItems("KeyPathField"), "default");
        CollectionAssert.Contains(app.ComboItems("KeyPathField"), "~/.ssh/id_ed25519");
        CollectionAssert.Contains(app.ComboItems("KeyPathField"), "~/.ssh/id_rsa");
        CollectionAssert.DoesNotContain(app.ComboItems("KeyPathField"), "~/.ssh/id_ed25519.pub");

        // New Key… is last and makes a key in ~/.ssh, picked at once (PLAN.md 2.3).
        Assert.AreEqual("New Key…", app.ComboItems("KeyPathField")[^1], "New Key… is last");
        app.SelectCombo("KeyPathField", "New Key…");
        await AppDriver.WaitAsync(() => app.IsShown("NewKeyName"), Short, "the new key box");
        Assert.AreEqual("id_ed25519_2", app.Value("NewKeyName"), "the first free name");
        app.SetValue("NewKeyPassphrase", "one");
        app.SetValue("NewKeyAgain", "two");
        app.Invoke("NewKeyMake");
        await AppDriver.WaitAsync(() => app.Text("NewKeyMessage") == "the passphrases differ", Short, "two passphrases that differ");
        app.SetValue("NewKeyPassphrase", "one"); // every Make key empties both boxes (D24)
        app.SetValue("NewKeyAgain", "one");
        app.Invoke("NewKeyMake");
        await AppDriver.WaitAsync(() => app.IsShown("KeyPathField") && !app.IsShown("NewKeyName"), Short, "back on the form");
        Assert.AreEqual("~/.ssh/id_ed25519_2", app.ComboSelection("KeyPathField"), "the new key is picked");
        Assert.AreEqual("New Key…", app.ComboItems("KeyPathField")[^1], "New Key… stays last");
        Assert.AreEqual("ssh-ed25519", File.ReadAllText(Path.Combine(keyDir, "id_ed25519_2.pub")).Split(' ')[0], "its .pub beside it");
        _ = new Renci.SshNet.PrivateKeyFile(Path.Combine(keyDir, "id_ed25519_2"), "one");

        app.SetValue("TargetField", "typed.lan");
        app.SetValue("FormName", "typed");
        app.SetValue("UserField", "bmr");
        string picked = Path.Combine(_directory, "picked-key");
        File.Copy(Out("client_ed25519"), picked, overwrite: true);
        await app.PickKeyAsync(picked, "BrowseKeyButton");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("typed");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            Assert.AreEqual(picked, document.RootElement.GetProperty("sessions")[0]
                .GetProperty("keyPath").GetString());
        }

        // Password auth forgets the key path.
        await app.EditSavedAsync("typed");
        app.SelectAuth("password");
        string beforePasswordSave = File.ReadAllText(app.SessionsPath);
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(
            () => File.ReadAllText(app.SessionsPath) != beforePasswordSave,
            Short,
            "the second save to reach the sessions file");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions")[0];
            Assert.AreEqual("password", row.GetProperty("auth").GetString());
            Assert.AreEqual("", row.GetProperty("keyPath").GetString());
        }
    }

    [TestMethod]
    public async Task Edit_from_the_drawer_saves_through_the_form()
    {
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, JsonSerializer.Serialize(new
        {
            version = 4,
            folders = new List<string> { "home" },
            sessions = new object[]
            {
                new { name = "nas", folder = "home", host = FixtureHost.Address, port = 2222, user = "bmr", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "other", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        // Edit fills the form; the form's Save writes the changed fields.
        await app.EditSavedAsync("nas");
        Assert.AreEqual("none", app.ComboSelection("FormColour"), "a saved session has no colour");
        app.SelectCombo("FormColour", "red");
        app.SetValue("TargetField", "nas2.lan");
        app.SetValue("PortField", "2200");
        app.SetValue("UserField", "root");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => File.ReadAllText(app.SessionsPath).Contains("nas2.lan", StringComparison.Ordinal), Short, "the edit in the file");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions")[0];
            Assert.AreEqual("nas", row.GetProperty("name").GetString());
            Assert.AreEqual("home", row.GetProperty("folder").GetString(), "the folder is kept");
            Assert.AreEqual("nas2.lan", row.GetProperty("host").GetString());
            Assert.AreEqual(2200, row.GetProperty("port").GetInt32());
            Assert.AreEqual("root", row.GetProperty("user").GetString());
            Assert.AreEqual("red", row.GetProperty("colour").GetString(), "the colour is saved");
        }

        await app.ShowDrawerAsync();
        AutomationElement? nasRow = app.DrawerSessionRow("nas");
        Assert.IsNotNull(nasRow, "the edited row");
        AutomationElement? stripe = nasRow.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerRowColour"));
        Assert.IsNotNull(stripe, "the drawer row has its colour");
        Assert.AreEqual("red", stripe.Current.Name, "the drawer stripe is red");
        AutomationElement? otherRow = app.DrawerSessionRow("other");
        Assert.IsNotNull(otherRow, "the unedited row");
        Assert.IsNull(otherRow.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerRowColour")), "an uncoloured row has no stripe");
        await app.HideDrawerAsync();
        await app.OpenSavedAsync("nas");
        await AppDriver.WaitAsync(() => app.Find("TabColour") is not null, Short, "the pill's colour");
        Assert.AreEqual("red", app.Get("TabColour").Current.Name, "the pill has a TabColour named red");
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect pill = app.Pills()[0].Current.BoundingRectangle;
        Rect strip = app.Get("TabColour").Current.BoundingRectangle;
        Assert.AreEqual(2 * scale, strip.Width, 1, "the mark is 2 wide");
        Assert.AreEqual(14 * scale, strip.Height, 1, "the mark is 14 high");
        Assert.IsTrue(pill.Contains(strip), $"the mark is inside its pill: {strip} in {pill}");
        Rect pillTitle = app.Pills()[0].FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabTitleText")).Current.BoundingRectangle;
        Assert.IsTrue(strip.Right <= pillTitle.Left, $"the mark is before the name: {strip} then {pillTitle}");

        await app.OpenSavedInNewTabAsync("other");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the other tab");
        AutomationElement otherPill = app.Pills()[1];
        Assert.IsNull(otherPill.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabColour")), "an uncoloured session has no strip");

        await app.ShowDrawerAsync();
        await app.OpenContextMenuAsync(app.DrawerFolderRow("home")!);
        AutomationElement colourMenu = await app.WaitMenuItemAsync("Colour", Short);
        ((ExpandCollapsePattern)colourMenu.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AutomationElement blueItem = await app.WaitMenuItemAsync("blue", Short);
        await AppDriver.WaitAsync(() => !blueItem.Current.IsOffscreen, Short, "the blue item is shown");
        AppDriver.Click(blueItem);
        await AppDriver.WaitAsync(
            () => app.Pills()[1].FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabColour")) is { } mark && mark.Current.Name == "blue",
            Short,
            "a folder's colour reaches an open tab");
        StringAssert.StartsWith(app.Text("StatusLine"), "connected");
        Assert.AreEqual("blue", app.DrawerSessionRow("other")!.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerRowColour"))!.Current.Name, "the drawer row takes the folder's colour");
        Assert.AreEqual("red", app.DrawerSessionRow("nas")!.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerRowColour"))!.Current.Name, "its own colour wins");
        Assert.AreEqual("blue", app.DrawerFolderRow("home")!.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderColour"))!.Current.Name, "the folder row shows its colour");

        await app.HideDrawerAsync();
        AppDriver.Click(app.Pills()[1]);
        (IntPtr editMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => app.IsShown("FormColour"), Short, "the edit form");
        app.SelectCombo("FormColour", "green");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(
            () => app.Pills()[1].FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabColour")) is { } mark && mark.Current.Name == "green",
            Short,
            "the stripe follows the save");
        StringAssert.StartsWith(app.Text("StatusLine"), "connected");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the edit form closed");

        await app.ShowDrawerAsync();
        await app.OpenContextMenuAsync(app.DrawerFolderRow("home")!);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Colour", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("none", Short));
        await AppDriver.WaitAsync(
            () => app.DrawerFolderRow("home")!.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderColour")) is null,
            Short,
            "the folder has no colour again");

        // A session's own menu sets its colour too: violet, then none.
        await app.OpenContextMenuAsync(app.DrawerSessionRow("other")!);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Colour", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("violet", Short));
        await AppDriver.WaitAsync(
            () => app.Pills()[1].FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabColour")) is { } mark && mark.Current.Name == "violet",
            Short,
            "the row menu's colour reaches the open tab");
        using (JsonDocument coloured = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement otherRowJson = coloured.RootElement.GetProperty("sessions").EnumerateArray().Single(row => row.GetProperty("name").GetString() == "other");
            Assert.AreEqual("violet", otherRowJson.GetProperty("colour").GetString(), "the row menu saves the colour");
        }

        await app.OpenContextMenuAsync(app.DrawerSessionRow("other")!);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Colour", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("none", Short));
        await AppDriver.WaitAsync(
            () => app.Pills()[1].FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabColour")) is null,
            Short,
            "no colour leaves no mark");
        await app.HideDrawerAsync();

        AppDriver.Click(app.Pills()[0]);
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmCancelButton") || app.Pills().Length == 1, Short, "the first coloured tab to ask or close");
        if (app.IsShown("ConfirmCancelButton"))
        {
            app.ConfirmYes();
        }

        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the first coloured tab closed");
        await app.ClosePillAsync(0);
        _ = await app.WaitConfirmAsync("the connected tab's close");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the coloured tabs closed");

        // A bad port is refused and nothing is written.
        string before = File.ReadAllText(app.SessionsPath);
        await app.ShowDrawerAsync();
        await app.EditSavedAsync("nas");
        app.SetValue("PortField", "0");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "port must be 1–65535", Short, "the bad port");
        Assert.AreEqual(before, File.ReadAllText(app.SessionsPath), "invalid edits are not written");

        // New Session in the picked row's folder, saved there; a taken name is refused.
        await app.ShowDrawerAsync();
        ((SelectionItemPattern)app.DrawerFolderRow("home")!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session closes the drawer");
        Assert.AreEqual("home", app.Value("FormFolder"), "the picked folder");
        Assert.AreEqual(string.Empty, app.Value("TargetField"), "the form is empty");
        app.SetValue("TargetField", "inner.lan");
        app.SetValue("FormName", "nas");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine").Contains("already exists", StringComparison.Ordinal),
            Short,
            "a taken name");
        app.SetValue("FormName", "inner");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("inner");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            Assert.AreEqual("home", document.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(row => row.GetProperty("name").GetString() == "inner").GetProperty("folder").GetString());
        }

        // An empty host names the rule; an empty name is filled from the target.
        await app.ShowDrawerAsync();
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session again");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine") == "host is empty",
            Short,
            "the empty host");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Saved_sessions_round_trip_edit_and_delete()
    {
        await using (AppDriver app = await StartAsync())
        {
            app.SetValue("TargetField", Modern);
            app.SelectAuth("password");
            app.SetValue("FormName", "nas");
            app.Invoke("SaveSessionButton");
            await app.WaitSavedAsync("nas");

            await app.ShowDrawerAsync();
            app.Invoke("DrawerNewSession");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session");
            app.SetValue("TargetField", Keyboard);
            app.SelectAuth("key");
            await app.PickKeyAsync(Out("client_ed25519"));
            app.SetValue("FormName", "kbd");
            app.Invoke("SaveSessionButton");
            await app.WaitSavedAsync("kbd");

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
            Assert.AreEqual(5, document.RootElement.GetProperty("version").GetInt32());
            JsonElement[] sessions = document.RootElement.GetProperty("sessions").EnumerateArray().ToArray();
            JsonElement kbd = sessions.Single(session => session.GetProperty("name").GetString() == "kbd");
            Assert.AreEqual("key", kbd.GetProperty("auth").GetString());
            StringAssert.EndsWith(kbd.GetProperty("keyPath").GetString(), "client_ed25519");
            Assert.AreEqual("", kbd.GetProperty("folder").GetString());
            string[] properties = sessions[0].EnumerateObject().Select(property => property.Name).ToArray();
            CollectionAssert.DoesNotContain(properties, "password");
            CollectionAssert.DoesNotContain(properties, "passphrase");
            CollectionAssert.DoesNotContain(properties, "keyMaterial");

            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "Save closes the form");

            // Edit in the form renames; Delete asks in the drawer's message line.
            await app.EditSavedAsync("nas");
            app.SetValue("FormName", "nas2");
            app.Invoke("SaveSessionButton");
            await app.WaitSavedAsync("nas2");
            await app.WaitSavedAsync("nas", present: false);

            await app.DrawerMenuAsync("kbd", "Delete");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("DrawerQuestionCancel"), Short, "Cancel keeps the profile");
            await app.WaitSavedAsync("kbd");

            await app.DrawerMenuAsync("kbd", "Delete");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionYes"), Short, "the question again");
            app.Invoke("DrawerQuestionYes");
            await app.WaitSavedAsync("kbd", present: false);
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("kbd") is null, Short, "the deleted row");
            Assert.IsNotNull(app.DrawerSessionRow("nas2"), "the other profile stays");
        }
    }
}
