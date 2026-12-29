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

// The window tests: passwords, keys, the agent and questions in the terminal.
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task Agent_forwarding_needs_the_global_switch()
    {
        string hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ')[..2] is [string type, string blob]
            ? $"[{FixtureHost.Address}]:2222 {type} {blob}\n"
            : throw new InvalidOperationException();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), hostKey);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 4, "sessions": [
              { "name": "agent-pw", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color", "forwardAgent": true } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);

        await using AppDriver app = await StartAsync();
        await app.EditSavedAsync("agent-pw");
        Assert.IsFalse(app.IsShown("ForwardAgentCheck"), "the global switch is off: the choice is hidden, not greyed");
        Assert.IsTrue(app.IsShown("AgentForwardingNote"), "the form says why");

        await OpenSavedSessionAsync(app, "agent-pw");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("agent forwarding off in settings", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the status warning");
        Assert.IsFalse(app.Text("StatusLine").Contains("agent forwarded", StringComparison.Ordinal));

        await app.OpenSettingsAsync();
        Toggle(app, "AgentForwardingCheck");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the settings save");
        await app.EscapeAsync();
        app.Resize(1200, 800);
        await AppDriver.PauseAsync(300);
        StringAssert.Contains(app.Text("StatusLine"), "agent forwarding after a reconnect", "the connected tab never asked its server");
        await app.OpenSavedInNewTabAsync("agent-pw");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("agent forwarded · no key", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the switched-on session forwards");
    }

    [TestMethod]
    public async Task The_editor_forgets_a_saved_password_at_once()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "pw", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "pw2", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
            },
        }));
        string target = $"sshtest@{FixtureHost.Address}:2222";
        await using AppDriver app = await StartAsync();
        app.SavePassword(target, Password);
        await app.EditSavedAsync("pw");
        Assert.AreEqual("saved · leave empty to use it", app.Text("PasswordState"));
        Assert.IsTrue(app.IsShown("ForgetPasswordButton"));

        Rect field = app.Find("PasswordField")!.Current.BoundingRectangle;
        Rect forget = app.Find("ForgetPasswordButton")!.Current.BoundingRectangle;
        Rect column = app.Find("PortField")!.Current.BoundingRectangle; // the value column ends at the port field (SectionValueWidth); the password field is narrower
        Assert.IsTrue(forget.Right <= column.Right + 0.5, $"the button stays in the value column: {forget} in {column}");
        Assert.IsTrue(forget.Top >= field.Bottom, "the button sits below the password field");

        app.Invoke("ForgetPasswordButton");
        await AppDriver.WaitAsync(
            () => app.SavedPassword(target) is null, Short, "forgotten at once, before Save");
        Assert.IsNull(app.SavedPassword(target), "forgotten at once, before Save");
        Assert.AreEqual(string.Empty, app.Text("PasswordState"));
        Assert.IsFalse(app.IsShown("ForgetPasswordButton"));
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "SavePasswordCheck"));

        // The other session with the same target has forgotten it too.
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the editor closed");
        await app.EditSavedAsync("pw2");
        Assert.AreEqual(string.Empty, app.Text("PasswordState"), "the same target is forgotten for both");
        Assert.IsFalse(app.IsShown("ForgetPasswordButton"));
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task An_encrypted_key_asks_its_passphrase_in_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("enc", "sshtest", "key", Out("client_ed25519_enc")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("enc");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Enter passphrase for ssh-fixture:", Short);

        // Enter alone is a wrong passphrase: the prompt comes back and the tab
        // lives on (it escaped the connect: a frozen tab, and from Duplicate a
        // crash, 2026-12-11).
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => term.Text().Contains("Bad passphrase, try again for ssh-fixture:", StringComparison.Ordinal),
            Short,
            "Enter alone asks again");
        await term.TypeAsync("fixture-passphrase");
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the encrypted key logs in");
        Assert.IsFalse(term.Text().Contains("fixture-passphrase", StringComparison.Ordinal), "the passphrase is not in the scrollback");
        await AppDriver.PauseAsync(500); // negative window: a passphrase must never bring the save offer
        Assert.IsFalse(app.IsShown("SaveOfferSave"), "a passphrase is never offered for saving");
        Assert.IsNull(app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "a passphrase is never stored");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_save_offer_saves_only_after_a_login()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("pw", "sshtest", "password"));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("pw");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:", Short);
        await term.TypeAsync("definitely-wrong");
        await term.EnterAsync();
        await term.WaitForAsync("Access denied\nPassword:", Short);
        Assert.IsFalse(app.IsShown("SaveOfferSave"), "no offer before a login");
        Assert.IsNull(app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "a refused password stores nothing");

        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the right password");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer");
        Assert.AreEqual($"save the password for sshtest@{FixtureHost.Address}?", app.Text("SaveOfferText"));
        Assert.IsNull(app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "nothing saved before Save");
        Assert.AreEqual(term.Hwnd, app.FocusedHwnd(), "the terminal keeps the keyboard");

        Rect window = app.Window.Current.BoundingRectangle;
        Rect status = app.Find("StatusLine")!.Current.BoundingRectangle;
        Rect save = app.Find("SaveOfferSave")!.Current.BoundingRectangle;
        Rect notNow = app.Find("SaveOfferNotNow")!.Current.BoundingRectangle;
        Assert.IsTrue(window.Contains(save) && window.Contains(notNow), "the save button sits inside the tab's status bar");
        Assert.IsTrue(save.Left >= status.Right, "the offer sits right of the status text, inside the bar");
        Assert.IsTrue(
            Math.Abs(save.Top - status.Top) <= 8 && Math.Abs(save.Bottom - status.Bottom) <= 8,
            "the offer sits on the status text's row");

        app.Get("SaveOfferSave").SetFocus();
        app.Invoke("SaveOfferSave");
        await AppDriver.WaitAsync(() => !app.IsShown("SaveOfferSave"), Short, "the offer after Save");
        Assert.AreEqual(Password, app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "Save writes it");
        Assert.AreEqual(term.Hwnd, app.FocusedHwnd(), "the terminal keeps the keyboard after Save");

        // Another field saved in the tab's own form, filled before there was a password: it stays.
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes before Edit Session");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "Edit Session");
        app.SetValue("FontSizeField", "14");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine").StartsWith("saved pw", StringComparison.Ordinal), Short, "the form is saved");
        Assert.AreEqual(Password, app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "a box nobody touched forgets nothing");
    }

    [TestMethod]
    public async Task Never_stops_the_save_offer_for_that_user_and_host()
    {
        string target = $"sshtest@{FixtureHost.Address}:2222";
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new[]
            {
                new { name = "pw", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "refused", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("host_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("pw");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:", Short);
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the login");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer");

        Rect window = app.Window.Current.BoundingRectangle;
        Rect status = app.Find("StatusLine")!.Current.BoundingRectangle;
        Rect notNow = app.Find("SaveOfferNotNow")!.Current.BoundingRectangle;
        Assert.IsNotNull(app.Find("SaveOfferNever"), "the Never button exists");
        Rect never = app.Find("SaveOfferNever")!.Current.BoundingRectangle;
        Assert.IsTrue(window.Contains(never), "Never sits inside the tab's status bar");
        Assert.IsTrue(never.Left >= notNow.Right, "Never sits right of Not now on the status row");
        Assert.IsTrue(
            Math.Abs(never.Top - status.Top) <= 8 && Math.Abs(never.Bottom - status.Bottom) <= 8,
            "Never sits on the status text's row");

        app.Get("SaveOfferNever").SetFocus();
        app.Invoke("SaveOfferNever");
        await AppDriver.WaitAsync(() => !app.IsShown("SaveOfferSave"), Short, "the offer after Never");
        Assert.IsNull(app.SavedPassword(target), "Never saves nothing");
        StringAssert.Contains(File.ReadAllText(app.SettingsPath), $"\"{target}\"", "the never mark is in settings.json");
        Assert.AreEqual(term.Hwnd, app.FocusedHwnd(), "the terminal has the keyboard after Never");

        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab links");
        await term.TypeAsync("r");
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: > 0 } pills &&
                  pills[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
                  term.Text().Contains("Password:", StringComparison.Ordinal),
            Short,
            "the reconnect asks for the password in the terminal");
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the reconnect");
        await AppDriver.PauseAsync(500); // negative window: a target marked never must not offer again
        Assert.IsFalse(app.IsShown("SaveOfferSave"), "no offer for a target marked never");

        // Ask again, from the editor, clears the mark and brings the offer back.
        await app.EditSavedAsync("pw");
        Assert.AreEqual("never offered", app.Text("PasswordState"));
        Assert.IsTrue(app.IsShown("AskAgainButton"));
        Rect stateField = app.Find("PasswordField")!.Current.BoundingRectangle;
        Rect ask = app.Find("AskAgainButton")!.Current.BoundingRectangle;
        Assert.IsTrue(ask.Right <= stateField.Right + 0.5, "ask again stays in the value column");
        app.Invoke("AskAgainButton");
        await AppDriver.WaitAsync(MarkGone, Short, "the mark is gone from settings.json");
        Assert.IsFalse(
            File.ReadAllText(app.SettingsPath).Contains(target, StringComparison.Ordinal),
            "the mark is gone from settings.json");
        Assert.AreEqual(string.Empty, app.Text("PasswordState"));
        Assert.IsFalse(app.IsShown("AskAgainButton"));

        bool MarkGone()
        {
            try
            {
                return !File.ReadAllText(app.SettingsPath).Contains(target, StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }

        // The offer comes back for that target.
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the editor closed");
        await app.OpenSavedAsync("pw");
        Term offered = await app.ActiveTerminalAsync();
        await offered.WaitForAsync("Password:", Short);
        await offered.TypeAsync(Password);
        await offered.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the login");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the offer comes back after ask again");

        // A refused key session's Never leaves a mark its own Ask again clears.
        await app.OpenSavedAsync("refused");
        Term refused = await app.ActiveTerminalAsync();
        await refused.WaitForAsync("Password:", Short);
        await refused.TypeAsync(Password);
        await refused.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the password fallback");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer after the fallback");
        app.Invoke("SaveOfferNever");
        await AppDriver.WaitAsync(() => !app.IsShown("SaveOfferSave"), Short, "the offer after Never");
        StringAssert.Contains(File.ReadAllText(app.SettingsPath), $"\"{target}\"", "the mark was stored");

        // The saved session is key auth, but its target now carries a never mark.
        await app.EditSavedAsync("refused");
        Assert.AreEqual("never offered", app.Text("PasswordState"));
        Assert.IsTrue(app.IsShown("AskAgainButton"));
        app.Invoke("AskAgainButton");
        await AppDriver.WaitAsync(
            () => !File.ReadAllText(app.SettingsPath).Contains(target, StringComparison.Ordinal),
            Short,
            "the mark is gone from settings.json");
        Assert.AreEqual(string.Empty, app.Text("PasswordState"));
        Assert.IsFalse(app.IsShown("AskAgainButton"));
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_saved_password_is_asked_or_used()
    {
        // Part 1: A_saved_session_asks_its_password_in_the_terminal
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("pw", "sshtest", "password"));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("pw");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
        await term.WaitForAsync("Username: sshtest", Short);
        await term.WaitForAsync("Password:", Short);
        Assert.IsFalse(app.IsShown("ConnectButton"), "the connect form is not shown");
        Assert.AreEqual(term.Hwnd, app.FocusedHwnd(), "the terminal has the keyboard");
        StringAssert.Contains(app.Pills()[0].Current.ItemStatus, "asks", "the pill says asks");
        // Task 5: the save offer

        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the login");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer");
        app.Get("SaveOfferNotNow").SetFocus();
        app.Invoke("SaveOfferNotNow");
        await AppDriver.WaitAsync(() => !app.IsShown("SaveOfferSave"), Short, "the offer after Not now");
        Assert.IsNull(app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "Not now saves nothing");
        Assert.AreEqual(term.Hwnd, app.FocusedHwnd(), "the terminal keeps the keyboard after Not now");

        // Part 2: Saved_password_connects_and_a_refused_one_asks
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        File.WriteAllText(app.SessionsPath, OneSession("pw", "sshtest", "password"));
        await app.ShowDrawerAsync(); // a fresh read of the file
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pw") is not null, Short, "the saved session");

        // The form saves the password in Credential Manager, never in the file.
        await app.EditSavedAsync("pw");
        await AppDriver.WaitAsync(() => app.Value("UserField") == "sshtest", Short, "the form filled from pw");
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "SavePasswordCheck"));
        app.SetValue("PasswordField", Password);
        Toggle(app, "SavePasswordCheck");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2222") == Password, Short, "the saved password");
        Assert.IsFalse(File.ReadAllText(app.SessionsPath).Contains(Password, StringComparison.Ordinal), "the password never reaches sessions.json");
        await app.EditSavedAsync("pw"); // Save closed the dialog
        StringAssert.StartsWith(app.Text("PasswordState"), "saved");

        // Connect uses it without asking.
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connected with the saved password");
        await app.ExitAsync();

        // A wrong saved password is refused by name and the box waits.
        await app.EditSavedAsync("pw");
        await AppDriver.WaitAsync(() => app.Text("PasswordState").StartsWith("saved", StringComparison.Ordinal), Short, "the saved state");
        app.SetValue("PasswordField", "definitely-wrong");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2222") == "definitely-wrong", Short, "the wrong password saved");
        await app.EditSavedAsync("pw"); // Save closed the dialog
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine") == "authentication failed: the server refused the saved password",
            Short,
            "the refused saved password");
        app.SetValue("PasswordField", Password);
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_typed_password_is_not_traced_or_shown()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("pw", "sshtest", "password"));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("pw");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:", Short);
        int traceOffset = TraceText(app.KeyTracePath).Length;
        // A key-down at the hidden question: recorded by the key trace unless
        // the hidden question suppresses it.
        await term.KeyAsync(0x08, 0x0E);
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the password logs in");

        string trace = TraceText(app.KeyTracePath);
        string added = trace.Length > traceOffset ? trace[traceOffset..] : string.Empty;
        Assert.IsFalse(
            added.Contains("key=", StringComparison.Ordinal),
            $"keys typed at a hidden question are not traced:\n{added}");
        Assert.IsFalse(term.Text().Contains(Password, StringComparison.Ordinal), "the password is not in the scrollback");
    }

    [TestMethod]
    public async Task A_second_hidden_prompt_is_asked_in_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2223));
        await using AppDriver app = await StartAsync();
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "2223");
        app.SetValue("UserField", "sshtest2fa");
        app.SelectAuth("password");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Verification code:", Short);
        await WaitAskingAsync(app, term);
        Assert.IsNull(app.Find("ConfirmText"), "no card asks for the code");
        string code = TotpCode();
        await term.TypeAsync(code);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "Enter sends the code");
        Assert.IsFalse(term.Text().Contains(code, StringComparison.Ordinal), "the code is not in the scrollback");

        await term.RunAsync("echo ended-$((3*4))");
        await term.WaitForAsync("ended-12");
        await term.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the form after Edit Session");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        await term.WaitForAsync("Verification code:", Short);
        await WaitAskingAsync(app, term);
        Assert.IsNull(app.Find("ConfirmText"), "no card asks for the code");
        code = TotpCode();
        await term.TypeAsync(code);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the code sends again");
        Assert.IsFalse(term.Text().Contains(code, StringComparison.Ordinal), "the code is not in the scrollback");

        await term.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links again");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the form before the third login");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        await term.WaitForAsync("Verification code:", Short);
        await WaitAskingAsync(app, term);
        Assert.IsNull(app.Find("ConfirmText"), "no card asks for the code");
        await term.EscapeAsync();
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine") == "authentication failed: keyboard-interactive was cancelled",
            Short,
            "Escape refuses the method");

        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        await term.WaitForAsync("Verification code:", Short);
        await WaitAskingAsync(app, term);
        Assert.IsNull(app.Find("ConfirmText"), "no card asks for the code");
        code = TotpCode();
        await term.TypeAsync(code);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the login after Escape");
        Assert.IsFalse(term.Text().Contains(code, StringComparison.Ordinal), "the code is not in the scrollback");
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        _ = await app.WaitConfirmAsync();
        await app.KeyAsync(0x0D);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "Enter closes the tab: Close is the close question's default");
    }

    [TestMethod]
    public async Task A_2fa_prompt_waits_and_times_out_in_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2223));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new[]
            {
                new { name = "2fa", folder = "", host = FixtureHost.Address, port = 2223, user = "sshtest2fa", auth = "password", keyPath = "", terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_LOGIN_PROMPT_SECONDS"] = "3" });
        await app.OpenSavedAsync("2fa");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:", Short);
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await term.WaitForAsync("Verification code:", Short);
        await WaitAskingAsync(app, term);

        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("no answer within 3 s", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            "the question times out and names the seam's seconds");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab offers Reconnect");
    }

    /// <summary>
    /// The prompt is a new one, not the previous login's line still in the
    /// scrollback: the tab says <c>asks</c> while the terminal shows it.
    /// </summary>
    private static Task WaitAskingAsync(AppDriver app, Term term) => AppDriver.WaitAsync(
        () => app.Pills() is { Length: > 0 } pills &&
              pills[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
              term.Text().Contains("Verification code:", StringComparison.Ordinal),
        Short,
        "the tab asks in its terminal");

    private static string TotpCode() => Totp.Code(
        Totp.Base32(File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "totp_secret")).Trim()),
        DateTimeOffset.UtcNow);

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_agent_logs_in_without_a_key_file_or_password()
    {
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(Out("client_ed25519")));
        string keyDirectory = Path.Combine(_directory, "agent-key-dir");
        _ = Directory.CreateDirectory(keyDirectory);
        File.Copy(Out("client_ed25519_enc"), Path.Combine(keyDirectory, "id_ed25519_enc"));
        File.Copy(Out("client_ed25519_enc.pub"), Path.Combine(keyDirectory, "id_ed25519_enc.pub"));
        await using AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_AUTH_SOCK"] = agent.PipePath,
            ["SSH_KEY_DIR"] = keyDirectory,
        });

        // Settings' agent keys card (PLAN.md 3.10): the agent's key, then an
        // encrypted key added (it asks its passphrase, refuses a wrong one)
        // and removed again, each at once.
        await app.OpenSettingsAsync();
        app.Invoke("SettingsPageConnections");
        await AppDriver.WaitAsync(
            () => app.Text("AgentKeysMessage") == $"agent at {agent.PipePath} · 1 key · changes apply at once, not on OK",
            Short,
            "the card lists the agent");
        Assert.AreEqual("ed25519", app.Text("AgentKeyType"));
        Assert.AreEqual("fixture", app.Text("AgentKeyComment"));
        app.SelectCombo("AgentKeyField", "~/.ssh/id_ed25519_enc");
        app.Invoke("AgentKeyAddButton");
        await AppDriver.WaitAsync(
            () => app.IsShown("AgentKeyPassphrase") && app.Text("AgentKeysMessage") == "the key is encrypted · enter its passphrase and Add again",
            Short,
            "the passphrase is asked");
        app.SetValue("AgentKeyPassphrase", "wrong");
        app.Invoke("AgentKeyAddButton");
        await AppDriver.WaitAsync(() => app.Text("AgentKeysMessage") == "wrong passphrase", Short, "a wrong passphrase is refused");
        app.SetValue("AgentKeyPassphrase", "fixture-passphrase");
        app.Get("AgentKeyPassphrase").SetFocus();
        await app.KeyAsync(0x0D); // Enter is Add, not Settings' OK (2026-12-16)
        await AppDriver.WaitAsync(() => app.Text("AgentKeysMessage") == "added ssh-fixture · 2 keys", Short, "Enter in the passphrase adds the key");
        Assert.IsTrue(app.IsShown("SettingsCard"), "Enter leaves Settings open");
        Assert.AreEqual("ssh-fixture", agent.Added.Single().Comment, "the agent has it, with the .pub's comment");
        Assert.IsFalse(app.IsShown("AgentKeyPassphrase"), "the passphrase box goes");
        var removeAdded = new PropertyCondition(AutomationElement.NameProperty, "Remove ssh-fixture from the agent");
        await AppDriver.WaitAsync(() => app.FindAnywhere(removeAdded) is not null, Short, "the added key's Remove");
        AppDriver.Click(app.FindAnywhere(removeAdded)!);
        await AppDriver.WaitAsync(() => app.Text("AgentKeysMessage") == "removed ssh-fixture · 1 key", Short, "the key is removed");
        Assert.AreEqual(0, agent.Added.Count, "the agent no longer has it");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");

        await EnableAgentForwardingAsync(app);
        await app.OpenNewConnectionAsync();
        app.SetValue("TargetField", Modern);
        app.SelectAuth("agent");
        Assert.IsFalse(app.IsShown("KeyPathField"), "the agent has the keys");
        Assert.IsFalse(app.IsShown("PasswordField"));
        app.SetValue("FormName", "via-agent");
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync("via-agent");
        await app.EditSavedAsync("via-agent");
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
        Assert.AreEqual("ssh-ed25519", agent.Signed.Single(), "the agent signed, once");
        StringAssert.Contains(File.ReadAllText(app.SessionsPath), "\"auth\": \"agent\"");
        Assert.IsFalse(app.Text("StatusLine").Contains("agent forwarded", StringComparison.Ordinal), "off unless asked for");

        // Forwarding it: the status line says so, and the server sees the agent's key.
        await app.ExitAsync();
        await app.EditSessionAsync();
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("ForwardAgentCheck"), Short, "the advanced options");
        Toggle(app, "ForwardAgentCheck");
        app.Invoke("SaveSessionButton");
        await app.EditSavedAsync("via-agent");
        StringAssert.Contains(await app.PressConnectAsync(), " · agent forwarded");
        Term term = await app.ActiveTerminalAsync();
        await term.RunAsync("ssh-add -l | grep -c fixture | sed 's/^/keys-/'");
        await term.WaitForAsync("keys-1");

        // The status line counts the server's signatures through the forwarded
        // agent (S3). This is the acceptance test with a connected, forwarding
        // tab and an agent that holds the session's key; the live test
        // A_forwarded_agent_signs_for_the_server proves both forwarding modes.
        string sign = "ssh -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
            "-o PreferredAuthentications=publickey -p 2222 sshtest@127.0.0.1 ";
        Assert.IsFalse(app.Text("StatusLine").Contains("agent used", StringComparison.Ordinal), "no signature yet");
        await term.RunAsync(sign + "'echo hop-$((6*7))'");
        await term.WaitForAsync("hop-42");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("agent used 1×", StringComparison.Ordinal),
            Short,
            "one signature");
        await term.RunAsync(sign + "'echo twice-$((3*9))'");
        await term.WaitForAsync("twice-27");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("agent used 2×", StringComparison.Ordinal),
            Short,
            "two signatures");

        // Ask before each forwarded signature (Task 5): Deny makes the
        // server's ssh fail, Allow lets the hop through, and both count.
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
        if (ToggleOf(app, "AskBeforeAgentSignsCheck") != ToggleState.On)
        {
            Toggle(app, "AskBeforeAgentSignsCheck");
        }

        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the sign question saved");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closed");

        await term.RunAsync(sign + "'echo denied-$((5*5))'");
        // Somebody types while it comes, a Tab and an Enter among it: that signs nothing.
        for (int press = 0, since = 0; press < 400 && since < 4; press++)
        {
            since += app.IsShown("ConfirmText") ? 1 : 0;
            await app.KeyAsync(since == 0 ? 0x08 : since % 2 == 1 ? 0x09 : 0x0D);
        }

        Assert.IsTrue(app.IsShown("ConfirmText"), "typing on does not answer the sign question");
        StringAssert.Contains(app.Text("ConfirmText"), "asks your agent to sign");
        app.Invoke("ConfirmCancelButton");
        await term.WaitForAsync("Permission denied");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("agent used 3×", StringComparison.Ordinal),
            Short,
            "a refused signature counts");
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the denied question closes");

        await term.RunAsync(sign + "'echo allowed-$((6*7))'");
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the second sign question");
        StringAssert.Contains(app.Text("ConfirmText"), "asks your agent to sign");
        app.Invoke("ConfirmYesButton");
        await term.WaitForAsync("allowed-42");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("agent used 4×", StringComparison.Ordinal),
            Short,
            "an allowed signature counts");

        // Off again, as it was.
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card again");
        Toggle(app, "AskBeforeAgentSignsCheck");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the sign question off");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closed again");

        StringAssert.Contains(File.ReadAllText(app.SessionsPath), "\"forwardAgent\": true");
    }

    [TestMethod]
    public async Task An_encrypted_key_in_the_agent_connects_without_its_passphrase()
    {
        // As ssh(1): the agent holds the key unlocked, so key auth signs with it
        // and never asks for the passphrase, as the default key and as a file.
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(Out("client_ed25519_enc"), "fixture-passphrase"));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_AUTH_SOCK"] = agent.PipePath });
        File.Copy(Out("client_ed25519_enc"), Path.Combine(_directory, "keys", "id_ed25519")); // no .pub beside it
        app.SetValue("TargetField", Modern);
        app.SelectAuth("key");
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected", app.Text("MessageLine"));
        Assert.AreEqual("ssh-ed25519", agent.Signed.Single(), "the agent signed");
        Assert.IsFalse(app.IsShown("PasswordField"), "no passphrase was asked for");

        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the form for the key");
        await app.PickKeyAsync(Out("client_ed25519_enc"));
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected", app.Text("MessageLine"));
        Assert.AreEqual(2, agent.Signed.Count, "a chosen key file the agent holds: the agent again");
    }

    [TestMethod]
    public async Task An_unlocked_key_is_reused_and_asked_in_place()
    {
        // Part 1: Duplicate_reuses_the_unlocked_key
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "enc", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519_enc"), terminal = "xterm-256color", startup = true },
            },
        }));
        await using AppDriver app = await StartAsync();
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Enter passphrase for ssh-fixture:", Short);
        await term.TypeAsync("fixture-passphrase");
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the original connects");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement duplicate = await app.WaitMenuItemAsync("Duplicate Tab", Short);
        AppDriver.Click(duplicate);
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
        // A tab that asks says `asks` on its pill and is not connected; the
        // copy is connected (shared) and no pill ever asks.
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("shared with", StringComparison.Ordinal), Short, "the shared copy");
        await AppDriver.PauseAsync(500); // negative window: the copy must not ask
        Assert.IsFalse(
            app.Pills().Any(pill => pill.Current.ItemStatus.Contains("asks", StringComparison.Ordinal)),
            "the copy does not ask for the passphrase");
        Assert.AreEqual(1, app.SshConnects(2222), "the copy does not connect again");

        // A copy of the copy works after the original has gone (stage 1's
        // rule, restored after four-features removed it): it never asks.
        string originalTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {originalTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the original closed");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement third = await app.WaitMenuItemAsync("Duplicate Tab", Short);
        AppDriver.Click(third);
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the third tab");
        try
        {
            await AppDriver.WaitAsync(
                () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) &&
                    app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the copy of the copy connects");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{ex.Message}; pills [{string.Join(" | ", app.Pills().Select(pill => $"{pill.Current.Name}: {pill.Current.ItemStatus}"))}], " +
                $"status '{app.Text("StatusLine")}', message '{app.Text("MessageLine")}'",
                ex);
        }
        await AppDriver.PauseAsync(500); // negative window: the copy of the copy must not ask
        Assert.IsFalse(
            app.Pills().Any(pill => pill.Current.ItemStatus.Contains("asks", StringComparison.Ordinal)),
            "the copy of the copy does not ask either");

        // Part 2: Encrypted_key_asks_for_its_passphrase_in_place
        { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();

        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519_enc"), expectConnected: false);
        string encrypted = app.Text("MessageLine");
        StringAssert.StartsWith(encrypted, "key is encrypted — enter passphrase for ");
        StringAssert.Contains(encrypted, "client_ed25519_enc");
        Assert.IsTrue(app.IsShown("PasswordField"), "a passphrase field appears under the key");
        Assert.IsTrue(app.IsShown("KeyPathField"), "the key stays visible");
        Assert.IsFalse(app.IsShown("SavePasswordCheck"), "a passphrase is never saved");
        await app.WaitFocusAsync("PasswordField", "the passphrase box has the focus");

        app.SetValue("PasswordField", "not-the-passphrase");
        _ = await app.PressConnectAsync(expectConnected: false);
        Assert.AreEqual("wrong passphrase for the key", app.Text("MessageLine"));
        Assert.IsTrue(app.IsShown("PasswordField"), "a wrong passphrase keeps the field");
        await app.WaitFocusAsync("PasswordField", "the passphrase box keeps the focus");

        app.SetValue("PasswordField", "fixture-passphrase");
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
    }

    private static async Task EnableAgentForwardingAsync(AppDriver app)
    {
        await app.OpenSettingsAsync();
        if (ToggleOf(app, "AgentForwardingCheck") != ToggleState.On)
        {
            Toggle(app, "AgentForwardingCheck");
        }

        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "agent forwarding saved");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Opening_a_session_connects_with_its_settings()
    {
        string keyDir = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keyDir);
        File.Copy(Out("client_ed25519"), Path.Combine(keyDir, "id_ed25519"), overwrite: true);
        var env = new Dictionary<string, string> { ["SSH_KEY_DIR"] = keyDir };
        string sessionJson = $$"""
            { "version": 4, "sessions": [
              { "name": "term", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "", "terminal": "xterm" },
              { "name": "other", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "", "terminal": "xterm" } ] }
            """;

        await using (AppDriver app = await StartAsync(env))
        {
            File.WriteAllText(app.SessionsPath, sessionJson);
            await app.OpenSavedAsync("term");
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the opened tab");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closes");
            Term page = await app.ActiveTerminalAsync();
            await page.RunAsync("echo term-$TERM");
            await page.WaitForAsync("term-xterm");
            Assert.AreEqual(1, app.Pills().Length);

            // Opening the same session while the first is connected adds a tab.
            await app.OpenSavedInNewTabAsync("term");
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "a second tab");
            await AppDriver.WaitAsync(
                () => !app.Pills().Any(pill => AppDriver.PillText(pill).Contains("closed", StringComparison.Ordinal)),
                Short,
                "both tabs live");
            // The second tab connects asynchronously; "exit" typed while it is
            // still connecting is lost. Wait for it like the first tab.
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the second tab connects");

            // Reconnect still uses the linked terminal type.
            Term second = await app.ActiveTerminalAsync();
            await second.RunAsync("exit");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "exit");
            await app.EditSessionAsync();
            app.Invoke("ConnectButton");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "reconnect");
            Term reconnected = await app.ActiveTerminalAsync();
            await reconnected.RunAsync("echo again-$TERM");
            await reconnected.WaitForAsync("again-xterm");

            // Open takes the place of the ended tab in front.
            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first pill is selected");
            Term first = await app.ActiveTerminalAsync();
            await first.RunAsync("exit");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "the first tab ended");
            await app.OpenSavedAsync("other");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "other connects");
            Assert.AreEqual(2, app.Pills().Length, "the ended tab is gone");
            Assert.AreEqual("other", app.PillTitle(0), "the new tab is in the ended tab's place");

            // A connected tab in front is left alone.
            await app.OpenSavedAsync("term");
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "Open adds a tab beside a connected one");

            // A saved session opened outside the form asks in its terminal.
            File.WriteAllText(app.SessionsPath, $$"""
                { "version": 4, "sessions": [
                  { "name": "pw", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                    "auth": "password", "keyPath": "", "terminal": "xterm-256color" } ] }
                """);
            await app.OpenSavedAsync("pw");
            await AppDriver.WaitAsync(
                () => app.Pills() is { Length: 4 } pills && pills.Any(pill =>
                    pill.Current.ItemStatus is { } status && status.StartsWith("on", StringComparison.Ordinal) && status.Contains("asks", StringComparison.Ordinal)),
                Short,
                "the pw tab is in front and asks");
            Term term = await app.ActiveTerminalAsync();
            await term.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
            await term.WaitForAsync("Username: sshtest", Short);
            await term.WaitForAsync("Password:", Short);
            await term.TypeAsync(Password);
            await term.EnterAsync();
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "password session");
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
            string[] properties = document.RootElement.GetProperty("sessions")[0]
                .EnumerateObject().Select(property => property.Name).ToArray();
            CollectionAssert.DoesNotContain(properties, "password");
            CollectionAssert.DoesNotContain(properties, "passphrase");
        }
    }

    [TestMethod]
    public async Task A_refused_password_or_no_user_asks_in_the_terminal()
    {
        // Part 1: A_refused_saved_password_on_open_asks_in_the_terminal
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, OneSession("pw", "sshtest", "password"));
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", "definitely-wrong");
        await app.OpenSavedAsync("pw");

        Term term = await app.ActiveTerminalAsync();
        const string Refused = "the server refused the saved password";
        await term.WaitForAsync($"{Refused}\nPassword:", Short);
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "no dialog for the opened session");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            Short,
            "the pill says asks");

        await term.TypeAsync("wrong-one");
        await term.EnterAsync();
        await term.WaitForAsync("Access denied\nPassword:", Short);
        await term.TypeAsync("wrong-two");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine") == "disconnected · login failed",
            Short,
            "three refused passwords end the tab");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");

        int asked = Occurrences(term.Text(), "Password:");
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Password:") > asked,
            Short,
            "the reconnect asks, and does not send the refused one again");
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the right password connects");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer after the typed password");
        app.Invoke("SaveOfferSave");
        await AppDriver.WaitAsync(() => !app.IsShown("SaveOfferSave"), Short, "the offer after Save");
        Assert.AreEqual(Password, app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "Save replaces the refused saved password");

        // Part 2: A_session_with_no_user_asks_the_user_name_in_the_terminal
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        // A saved session `pw` beside `nouser`, for Escape and the pasted password.
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "nouser", folder = "", host = FixtureHost.Address, port = 2222, user = "", askUser = true, auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "nouser-closed", folder = "", host = FixtureHost.Address, port = 2226, user = "", askUser = true, auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "pw", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
            },
        }));

        // Escape at a login question ends the tab.
        await app.OpenSavedAsync("pw");
        Term asking = await app.ActiveTerminalAsync();
        await asking.WaitForAsync("Password:", Short);
        await asking.EscapeAsync();
        await AppDriver.WaitAsync(() => asking.Text().Contains("^C", StringComparison.Ordinal), Short, "the ^C in the terminal");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's Reconnect");
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "no form after Escape");
        Assert.IsFalse(app.IsShown("PasswordField"), "the form is not shown");
        StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · login cancelled");

        // A pasted password, its line break included, submits at the question.
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => Occurrences(asking.Text(), "Password:") >= 2,
            Short,
            "Reconnect asks for the password again");
        DataObject? clipboard = SnapshotClipboard();
        try
        {
            SetClipboardText(Password + "\r");
            await asking.RightClickAsync(50, 50, shift: true);
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the pasted password logs in without Enter");
            Assert.IsFalse(asking.Text().Contains(Password, StringComparison.Ordinal), "the pasted password is not in the scrollback");
        }
        finally
        {
            RestoreClipboard(clipboard);
        }

        await app.ClosePillAsync(^1);
        _ = await app.WaitConfirmAsync();
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the reconnected tab to close");

        await app.OpenSavedAsync("nouser");

        Term noUserTerm = await app.ActiveTerminalAsync();
        await noUserTerm.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
        await noUserTerm.WaitForAsync("Username:", Short);
        Assert.AreEqual(
            $"connecting to {FixtureHost.Address}:2222",
            app.Text("StatusLine"),
            "no bare @ while the user is unknown");
        await noUserTerm.TypeAsync("sshtest");
        await noUserTerm.EnterAsync();
        await noUserTerm.WaitForAsync("Username: sshtest", Short);
        await noUserTerm.WaitForAsync("Password:", Short);
        await noUserTerm.TypeAsync(Password);
        await noUserTerm.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the user name and password connect");

        // A port that does not answer ends the tab at once, before the question.
        await app.OpenSavedAsync("nouser-closed");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the closed port ends the tab");
        StringAssert.Contains(app.Text("StatusLine"), $"connection refused by [{FixtureHost.Address}]:2226", "the port check's message");
        Term closed = await app.ActiveTerminalAsync();
        Assert.IsFalse(closed.Text().Contains("Username:", StringComparison.Ordinal), "no user name is asked for a port that does not answer");
        Assert.IsFalse(app.IsShown("RdpEndedCard"), "an ssh tab has no card");
    }

    [TestMethod]
    public async Task A_refused_key_falls_back_to_the_password()
    {
        // Part 1: A_refused_key_on_open_asks_the_password_in_the_terminal
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, OneSession("refused", "sshtest", "key", Out("host_ed25519")));
        await app.OpenSavedAsync("refused");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
        await term.WaitForAsync("Username: sshtest", Short);
        await term.WaitForAsync("Password:", Short);
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "no dialog for the opened session");
        StringAssert.Contains(app.Pills()[0].Current.ItemStatus, "asks", "the pill says asks");

        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the password connects");
        Assert.AreEqual(1, app.SshConnects(2222), "one connection for the key and its password");

        // Part 2: Three_wrong_passwords_after_a_refused_key_end_the_tab
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(app.SessionsPath, OneSession("refused", "sshtest", "key", Out("host_ed25519")));
        await app.OpenSavedAsync("refused");

        Term term2 = await app.ActiveTerminalAsync();
        await term2.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
        await term2.WaitForAsync("Password:", Short);
        await term2.TypeAsync("wrong-key-1");
        await term2.EnterAsync();
        await term2.WaitForAsync("Access denied\nPassword:", Short);
        await term2.TypeAsync("wrong-key-2");
        await term2.EnterAsync();
        await AppDriver.WaitAsync(
            () => Occurrences(term2.Text(), "Access denied") == 2,
            Short,
            "the second Access denied");
        await term2.TypeAsync("wrong-key-3");
        await term2.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine") == "disconnected · login failed",
            Short,
            "three refused passwords after a refused key end the tab");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");

        // Part 3: A_refused_key_asks_for_the_password_like_ssh
        await app.ClosePillAsync(0);
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        // The host key is a valid key the server does not accept for login.
        _ = await app.ConnectAsync(Modern, keyPath: Out("host_ed25519"), expectConnected: false);
        StringAssert.StartsWith(app.Text("MessageLine"), "authentication failed: the server refused the key");
        StringAssert.EndsWith(app.Text("MessageLine"), " · enter the password");
        Assert.AreEqual("password", app.ComboSelection("AuthCombo"));
        Assert.IsTrue(app.IsShown("PasswordField"), "the password box is in place of the key");
        await app.WaitFocusAsync("PasswordField", "the password box has the focus");

        app.SetValue("PasswordField", Password);
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");

        // Part 4: R_after_exit_asks_its_password_in_the_terminal
        { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        await app.OpenNewConnectionAsync();
        StringAssert.StartsWith(await app.ConnectAsync(Modern, password: Password), "connected");
        Term term4 = await app.ActiveTerminalAsync();
        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's links");
        await term4.TypeAsync("r");
        await term4.WaitForAsync("Password:", Short);
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "no dialog for a typed password");
        await term4.TypeAsync(Password);
        await term4.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the password reconnects");
    }

    /// <summary>
    /// New Key… opens again after Settings was closed with its × over the new
    /// key box (D24 review: the box's field stayed set and New Key… did nothing
    /// until the app restarted; Settings' window and page are kept between opens).
    /// </summary>
    [TestMethod]
    public async Task New_key_opens_again_after_settings_closed_over_it()
    {
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(Out("client_ed25519")));
        string keyDirectory = Path.Combine(_directory, "new-key-dir");
        _ = Directory.CreateDirectory(keyDirectory);
        await using AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_AUTH_SOCK"] = agent.PipePath,
            ["SSH_KEY_DIR"] = keyDirectory,
        });
        for (int round = 1; round <= 2; round++)
        {
            await app.OpenSettingsAsync();
            app.Invoke("SettingsPageConnections");
            await AppDriver.WaitAsync(() => app.IsShown("AgentKeyField"), Short, "the agent keys card");
            app.SelectCombo("AgentKeyField", "New Key…");
            await AppDriver.WaitAsync(
                () => app.IsShown("NewKeyName"),
                Short,
                round == 1 ? "the new key box" : "the new key box opens again after Settings was closed over it");
            // ModalDialog names its × <automationId>Close.
            await AppDriver.WaitAsync(() => app.IsShown("SettingsDialogClose"), Short, "Settings' ×");
            app.Invoke("SettingsDialogClose");
            await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "Settings closed with its ×");
        }
    }

    /// <summary>
    /// Install Public Key… (PLAN.md 2.3): from a password session's tab menu, a
    /// key made in the box goes into the server's authorized_keys, Use key
    /// switches the saved session to it, and the session then logs in with the
    /// key. On the fixture user kept for it (sshtestkeys), whose ~/.ssh it removes.
    /// </summary>
    [TestMethod]
    public async Task Install_public_key_switches_a_password_session_to_its_key()
    {
        string keyDir = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keyDir);
        const string Home = "/home/sshtestkeys";
        try
        {
            await FixtureHost.RunBashAsync($"sudo -n rm -rf {Home}/.ssh");
            File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
            {
                version = 5,
                folders = Array.Empty<string>(),
                sessions = new object[]
                {
                    new { name = "inst", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtestkeys", auth = "password", keyPath = "" },
                },
            }));
            AppDriver.SavePasswordFor(_directory, $"sshtestkeys@{FixtureHost.Address}:2222", Password);
            await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_KEY_DIR"] = keyDir });
            await app.OpenSavedAsync("inst");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the password session");

            await app.OpenContextMenuAsync(app.Pills()[0]);
            AppDriver.Click(await app.WaitMenuItemAsync("Install Public Key…", Short));
            await AppDriver.WaitAsync(() => app.IsShown("InstallKeyField"), Short, "the install box");
            Assert.AreEqual("default", app.ComboSelection("InstallKeyField"), "no key file yet");
            app.Invoke("InstallKeyInstall");
            await AppDriver.WaitAsync(() => app.Text("InstallKeyMessage") == "pick a key file", Short, "default is no file");

            app.SelectCombo("InstallKeyField", "New Key…");
            await AppDriver.WaitAsync(() => app.IsShown("NewKeyName"), Short, "the new key box in the install box");
            Assert.AreEqual("id_ed25519", app.Value("NewKeyName"));
            app.Invoke("NewKeyMake");
            await AppDriver.WaitAsync(() => app.IsShown("InstallKeyField") && !app.IsShown("NewKeyName"), Short, "back in the install box");
            Assert.AreEqual("~/.ssh/id_ed25519", app.ComboSelection("InstallKeyField"), "the made key is picked");

            app.Invoke("InstallKeyInstall");
            await AppDriver.WaitAsync(
                () => app.Text("InstallKeyMessage") == $"added to sshtestkeys@{FixtureHost.Address}'s authorized_keys",
                TimeSpan.FromSeconds(15),
                "the key added");
            Assert.AreEqual("Use Key for inst", app.Get("InstallKeyUse").Current.Name, "a saved password session may switch");
            app.Invoke("InstallKeyUse");
            await AppDriver.WaitAsync(() => app.Find("InstallKeyDialog") is null, Short, "Use key closes the box");
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
            {
                JsonElement row = document.RootElement.GetProperty("sessions")[0];
                Assert.AreEqual("key", row.GetProperty("auth").GetString(), "the session logs in with a key");
                Assert.AreEqual("~/.ssh/id_ed25519", row.GetProperty("keyPath").GetString(), "the made key");
            }

            // Its password, now unused, is forgotten: the key alone connects.
            Assert.IsNull(app.SavedPassword($"sshtestkeys@{FixtureHost.Address}:2222"), "the unused password is forgotten");
            await app.ClosePillAsync(0);
            Assert.AreEqual("close inst?", await app.WaitConfirmAsync());
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the tab closed");
            await app.OpenSavedAsync("inst");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the key connects");
        }
        finally
        {
            await FixtureHost.RunBashAsync($"sudo -n rm -rf {Home}/.ssh");
        }
    }

    [TestMethod]
    public async Task A_key_used_in_one_session_is_offered_in_another()
    {
        string keyDir = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keyDir);
        string oneKey = Path.Combine(_directory, "one-key");
        File.Copy(Out("client_ed25519"), oneKey, overwrite: true);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "one", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = oneKey },
                new { name = "two", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "" },
            },
        }));
        var env = new Dictionary<string, string> { ["SSH_KEY_DIR"] = keyDir };
        await using AppDriver app = await StartAsync(env);
        await app.EditSavedAsync("two");
        CollectionAssert.Contains(app.ComboItems("KeyPathField"), oneKey, "a saved session's key");
        string picked = Path.Combine(_directory, "picked-key");
        File.Copy(Out("client_ed25519"), picked, overwrite: true);
        await app.PickKeyAsync(picked);
        await app.EditSavedAsync("one");
        CollectionAssert.Contains(app.ComboItems("KeyPathField"), picked, "a picked file");
        Assert.AreEqual(oneKey, app.ComboSelection("KeyPathField"), "the choice stays");
    }
}
