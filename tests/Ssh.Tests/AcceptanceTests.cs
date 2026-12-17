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

/// <summary>
/// ACCEPTANCE.md, automated: the real exe against the WSL sshd fixture. Windows
/// open on the desktop while these run, so they only run when asked:
/// <c>$env:SSH_ACCEPTANCE=1; dotnet test --filter TestCategory=Acceptance</c>.
/// No OS keystrokes or mouse input are sent; see <see cref="AppDriver"/>.
/// </summary>
[TestClass]
[TestCategory("Acceptance")]
public sealed partial class AcceptanceTests
{
    private static string Modern => $"sshtest@{FixtureHost.Address}:2222";
    private static string Keyboard => $"sshtest@{FixtureHost.Address}:2223";
    private static string Legacy => $"sshtest@{FixtureHost.Address}:2224";

    private static readonly object FixtureGate = new();
    private static bool fixtureUp;
    private static bool fixtureStopped;
    private string _directory = string.Empty;

    public TestContext TestContext { get; set; } = null!;

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? current = new(AppContext.BaseDirectory);
            while (current is not null && !File.Exists(Path.Combine(current.FullName, "tests", "sshd", "up.sh")))
            {
                current = current.Parent;
            }

            return current?.FullName ?? throw new InvalidOperationException("repository root not found");
        }
    }

    private static string Out(string name) => Path.Combine(RepoRoot, "tests", "sshd", "out", name);

    private static string Password => File.ReadAllText(Out("password")).Trim();

    /// <summary>
    /// The exe under test: <c>SSH_ACCEPTANCE_EXE</c> if set (build.ps1 points
    /// it at the published single-file exe), else the newest Ssh.App.exe
    /// built for this configuration, with or without a runtime identifier.
    /// </summary>
    private static string Exe
    {
        get
        {
            if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } exe)
            {
                return Path.GetFullPath(exe);
            }

            string bin = Path.Combine(RepoRoot, "src", "Ssh.App", "bin",
#if DEBUG
                "Debug");
#else
                "Release");
#endif
            return new DirectoryInfo(bin).EnumerateFiles("Ssh.App.exe", SearchOption.AllDirectories)
                .Where(file => !file.FullName.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName
                ?? throw new InvalidOperationException($"no Ssh.App.exe under {bin}; build first");
        }
    }

    /// <summary>
    /// Per process, so one acceptance lane's class cleanup cannot delete a
    /// directory another lane is still using.
    /// </summary>
    private static string TempRoot => Path.Combine(
        Path.GetTempPath(),
        "ssh-acceptance",
        Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

    [ClassCleanup]
    public static void ClassCleanup()
    {
        // Any profile a test could not delete (WebView2 still exiting) goes now.
        TryDelete(TempRoot);
    }

    /// <summary>
    /// WebView2 child processes hold the profile for a moment after the app
    /// exits; retry for a few seconds rather than leave 10+ MB per test behind.
    /// </summary>
    private static void TryDelete(string directory)
    {
        for (int attempt = 0; attempt < 20 && Directory.Exists(directory); attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
    }

    [TestInitialize]
    public void Initialize()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE") != "1")
        {
            Assert.Inconclusive("set SSH_ACCEPTANCE=1 to run the acceptance tests (they open windows)");
        }

        if (!File.Exists(Out("password")))
        {
            Assert.Inconclusive(FixtureHost.Remote is null
                ? $"the WSL sshd fixture could not be started. Run: wsl.exe -e bash tests/sshd/up.sh"
                : $"the fixture container at {FixtureHost.Address} is down; no out/password");
        }

        EnsureFixture();
        _directory = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        // Every test gives the user's clipboard back: the copy tests write it,
        // and a test that sets a sentinel must not leave it there (vetting
        // L-18). Best effort: a clipboard that cannot be read now is a note,
        // and then nothing is put back.
        try
        {
            _clipboardBefore = SnapshotClipboard();
            _clipboardSaved = true;
        }
        catch (InvalidOperationException ex)
        {
            _clipboardBefore = null;
            _clipboardSaved = false;
            Note($"the clipboard could not be read at the start, so it is not restored: {ex.Message}");
        }
    }

    /// <summary>The clipboard as it was when the test started, put back in Cleanup.</summary>
    private DataObject? _clipboardBefore;

    /// <summary>Whether <see cref="_clipboardBefore"/> was read; an empty clipboard is null too.</summary>
    private bool _clipboardSaved;

    /// <summary>
    /// The fixture is a service for the whole class: starting it once is enough,
    /// and every test still fails if it cannot connect. Only
    /// <see cref="StopFixture"/>/<see cref="StartFixtureAsync"/> change it.
    /// </summary>
    private static void EnsureFixture()
    {
        lock (FixtureGate)
        {
            if (fixtureUp)
            {
                return;
            }

            // build.ps1 checked the fixture just before it started this run;
            // every test after this one still connects to it. Not once a test
            // in this run stopped it: a test that failed before starting it
            // again leaves it down, and the next one must start it.
            if (!fixtureStopped && Environment.GetEnvironmentVariable("SSH_FIXTURE_UP") == "1")
            {
                fixtureUp = true;
                return;
            }

            if (!Fixture("up.sh").Contains("fixture is up", StringComparison.Ordinal))
            {
                Assert.Inconclusive(FixtureHost.Remote is null
                    ? "the WSL sshd fixture could not be started"
                    : $"the fixture container at {FixtureHost.Address} is down");
            }

            fixtureUp = true;
        }
    }

    /// <summary>Stops the fixture for a test that proves the server going away; <see cref="StartFixtureAsync"/> must follow.</summary>
    private void StopFixture()
    {
        lock (FixtureGate)
        {
            fixtureUp = false;
            fixtureStopped = true;
            Note(Fixture("down.sh").Trim());
        }
    }

    /// <summary>
    /// Starts the fixture and waits until its modern sshd actually answers with
    /// an SSH banner. up.sh returns while the daemons are still settling (the
    /// modern log can show a kex closed by the restarting sshd), so a client that
    /// reconnects immediately can lose the race; the reconnect tests did.
    /// </summary>
    private static async Task StartFixtureAsync()
    {
        lock (FixtureGate)
        {
            StringAssert.Contains(Fixture("up.sh"), "fixture is up");
        }

        await AppDriver.WaitAsync(
            () =>
            {
                try
                {
                    using var client = new System.Net.Sockets.TcpClient();
                    if (!client.ConnectAsync(FixtureHost.Address, 2222).Wait(TimeSpan.FromMilliseconds(500)) ||
                        !client.Connected)
                    {
                        return false;
                    }

                    client.ReceiveTimeout = 500;
                    using System.Net.Sockets.NetworkStream stream = client.GetStream();
                    byte[] banner = new byte[7];
                    int read = 0;
                    while (read < banner.Length)
                    {
                        int got = stream.Read(banner, read, banner.Length - read);
                        if (got <= 0)
                        {
                            return false;
                        }

                        read += got;
                    }

                    return System.Text.Encoding.ASCII.GetString(banner).StartsWith("SSH-2.0", StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or AggregateException or IOException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(15),
            "the fixture's sshd to answer after a restart");

        lock (FixtureGate)
        {
            fixtureUp = true;
        }
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (_clipboardSaved)
        {
            DataObject? clipboard = _clipboardBefore;
            _clipboardBefore = null;
            _clipboardSaved = false;
            TryRestoreClipboard(clipboard);
        }

        if (_directory.Length > 0)
        {
            TryDelete(_directory);
        }
    }

    private static string Fixture(string script, params string[] arguments)
    {
        // One command line for the paths that take a string (the proxy, cmd.exe);
        // FixtureHost takes the arguments itself.
        string command = arguments.Length == 0
            ? script
            : script + " " + string.Join(' ', arguments.Select(argument =>
                argument.Any(char.IsWhiteSpace) ? "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'" : argument));

        // A write-restricted managed test host may be refused WSL's pipe
        // (Wsl/E_ACCESSDENIED); this session's harness starts a localhost
        // proxy that runs the same scripts.
        if (Environment.GetEnvironmentVariable("SSH_FIXTURE_PROXY") is { Length: > 0 } proxy &&
            int.TryParse(proxy, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
        {
            return ProxyFixture(port, command);
        }

        // A managed test host behind a write-restricted token may be refused
        // WSL's pipe (Wsl/E_ACCESSDENIED). With SSH_FIXTURE_DIRECT=1 the
        // fixture has already been started outside the test run and the
        // scripts that only report state use the fixture's SSH port.
        if (Environment.GetEnvironmentVariable("SSH_FIXTURE_DIRECT") == "1")
        {
            return DirectFixture(command);
        }

        if (FixtureHost.Remote is not null)
        {
            return FixtureHost.Run(script, arguments);
        }

        // Through cmd.exe: a managed test host whose token is write-restricted
        // can be refused WSL's pipe (Wsl/E_ACCESSDENIED), while a native cmd
        // child is not. The command and its output are the same.
        var info = new ProcessStartInfo("cmd.exe", $"/c wsl.exe -e bash tests/sshd/{command}")
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private static string ProxyFixture(int port, string script)
    {
        using var client = new System.Net.Sockets.TcpClient();
        client.Connect("127.0.0.1", port);
        client.ReceiveTimeout = 120_000;
        using NetworkStream stream = client.GetStream();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        using var reader = new StreamReader(stream, Encoding.UTF8);
        writer.WriteLine(script);
        return reader.ReadToEnd();
    }

    private static string DirectFixture(string script)
    {
        if (script == "up.sh")
        {
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                return client.ConnectAsync(FixtureHost.Address, 2222).Wait(TimeSpan.FromSeconds(2)) && client.Connected
                    ? "fixture is up (direct)"
                    : "fixture is down";
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or AggregateException)
            {
                return "fixture is down: " + ex.Message;
            }
        }

        if (script == "rdp_size.sh")
        {
            return DirectRdpSize();
        }

        throw new InvalidOperationException($"the direct fixture cannot run {script}");
    }

    /// <summary>
    /// The xrdp display size over the fixture's SSH port, for a session that
    /// cannot start WSL (see <see cref="DirectFixture"/>).
    /// </summary>
    private static string DirectRdpSize()
    {
        string repo = RepoRoot;
        string wslScript = $"/mnt/{char.ToLowerInvariant(repo[0])}{repo[2..].Replace('\\', '/')}/tests/sshd/rdp_size.sh";
        using var key = new PrivateKeyFile(Out("client_ed25519"));
        using var client = new SshClient(FixtureHost.Address, 2222, "sshtest", key);
        client.Connect();
        using SshCommand command = client.RunCommand($"bash {wslScript}");
        return command.Result.Trim();
    }

    /// <summary>
    /// Starts the app, with the fixture's host key trusted first unless the test
    /// is about the host-key question. The native prompt it would otherwise get
    /// costs a dialog and a 200 ms wait in every test that connects, and the
    /// question has its own tests (Host_key_prompt_and_every_key_type,
    /// A_new_key_type_for_a_known_host_is_announced_with_no_as_default,
    /// A_jump_host_is_another_saved_session, Five_tabs_and_a_server_going_away).
    /// A test that has written its own known_hosts keeps it.
    /// </summary>
    private async Task<AppDriver> StartAsync(
        IDictionary<string, string>? env = null,
        bool clipboardNoticed = true,
        IReadOnlyList<string>? args = null,
        bool trustFixtureHost = true)
    {
        if (trustFixtureHost)
        {
            string knownHosts = Path.Combine(_directory, "known_hosts");
            if (!File.Exists(knownHosts))
            {
                File.WriteAllText(knownHosts, string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            }
        }

        return await AppDriver.StartAsync(Exe, _directory, env, clipboardNoticed, TestContext.TestName, args);
    }

    private void Note(string text) => TestContext.WriteLine(text);

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    /// <summary>The fixture's sshd ports, trusted up front unless a test says otherwise.</summary>
    private static readonly int[] FixturePorts = [2222, 2223, 2224, 2225];
    private const int ResizeDebounceMs = 300; // RdpView.ResizeDebounce; waits add a margin past it (the timer starts when the resize arrives).

    /// <summary>The control's own reasons that mean the session ended normally.</summary>
    private static readonly int[] NormalRdpEndReasons = [1, 2, 3];

    // ================================================== connect and auth


    /// <summary>
    /// Types a path into a pane's path field, presses Enter and waits for the
    /// new folder's listing. The field holds the typed text before the pane has
    /// moved, so the wait is on the list (vetting L-15, V34-1): a row only the
    /// new folder has (<paramref name="expectRow"/>, absent before Enter), or,
    /// for a folder with no such row (an empty one), rows other than the old
    /// folder's. <paramref name="listed"/> false returns right after Enter: only
    /// for a step that must come while the folder is still opening.
    /// </summary>
    private static async Task NavigateAsync(AppDriver app, string field, string path, string? expectRow = null, bool listed = true)
    {
        string list = field switch
        {
            "LocalPath" => "LocalFiles",
            "RemotePath" => "RemoteFiles",
            _ => throw new ArgumentException($"no list belongs to {field}", nameof(field)),
        };
        string Rows() => string.Join('\n', app.Get(list)
            .FindAll(TreeScope.Descendants, new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)))
            .Cast<AutomationElement>()
            .Select(row => row.Current.Name));

        string before = string.Empty;
        if (listed && expectRow is not null && HasRow(app, list, expectRow))
        {
            // The old folder has that row too (a file another test left in the
            // shared home): the wait is then on the listing changing.
            expectRow = null;
        }

        if (listed && expectRow is null)
        {
            // The old folder's rows are what must change: wait until they are there.
            await AppDriver.WaitAsync(() => Rows().Length > 0, Short, $"{list} lists its folder before {path} is typed");
            before = Rows();
        }

        app.SetValue(field, path);
        app.Get(field).SetFocus();
        await app.KeyAsync(0x0D);
        if (!listed)
        {
            return;
        }

        if (expectRow is { } expected)
        {
            await AppDriver.WaitAsync(() => app.Value(field) == path && HasRow(app, list, expected), Short, $"{list} shows {expected} of {path}");
        }
        else
        {
            await AppDriver.WaitAsync(() => app.Value(field) == path && Rows() != before, Short, $"{list} lists {path}");
        }
    }


    /// <summary>
    /// Waits for an RDP tab's connected status while answering Windows' own
    /// certificate question if it shows: that dialog blocks the connect until
    /// answered, so one helper answers it inside the wait (vetting L-6).
    /// <paramref name="connected"/> is the state to wait for, the connected
    /// RDP status by default; a slow VM's late question is still answered.
    /// </summary>
    private static async Task ConnectedRdpAsync(AppDriver app, Func<bool>? connected = null, string what = "the rdp connection", TimeSpan? timeout = null)
    {
        connected ??= () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal);
        await AppDriver.WaitAsync(
            () => app.AnswerRdpCertificateIfShown() is var _ && connected(),
            timeout ?? TimeSpan.FromSeconds(30),
            what);
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Host_key_prompt_and_every_key_type()
    {
        // This test is about the host-key question itself.
        await using AppDriver app = await StartAsync(trustFixtureHost: false);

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
        Assert.AreEqual(0, app.HostKeyPrompts, "no system message box for the host key");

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
        Assert.AreEqual(0, app.HostKeyPrompts, "a remembered key must not open a message box");
        Assert.AreEqual(1, File.ReadAllLines(app.KnownHostsPath).Length);

        // A new tab to the same host does not ask either.
        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        Term fresh = await app.ActiveTerminalAsync();
        Assert.IsFalse(fresh.Text().Contains("Accept and save? (y/n):", StringComparison.Ordinal), "a remembered key is not asked again");
        Assert.AreEqual(0, app.HostKeyPrompts);
    }

    [TestMethod]
    public async Task A_dev_build_says_how_long_ago_it_was_built()
    {
        string version = AppVersion.Label(FileVersionInfo.GetVersionInfo(Exe).ProductVersion);
        await using AppDriver app = await StartAsync();

        if (version.StartsWith("dev", StringComparison.Ordinal))
        {
            await AppDriver.WaitAsync(() => app.IsShown("BuildAge"), Short, $"{version}: the build's age shows");
            StringAssert.Matches(app.Text("BuildAge"), new Regex(@"^built (just now|((\d+d )?\d+h )?\d+m ago)$"), "the age reads as time since the build");
            Assert.IsFalse(app.IsShown("UpdatePill"), "a dev build has no update pill");
        }
        else
        {
            await AppDriver.PauseAsync(1000);
            Assert.IsFalse(app.IsShown("BuildAge"), $"{version}: a release build shows no build age");
        }
    }

    [TestMethod]
    public async Task Encrypted_key_asks_for_its_passphrase_in_place()
    {
        await using AppDriver app = await StartAsync();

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

    [TestCategory("Release")]
    [TestMethod]
    public async Task Password_keyboard_interactive_and_wrong_passwords()
    {
        await using AppDriver app = await StartAsync();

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
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Changed_key_and_legacy_server_fail_inline_without_a_prompt()
    {
        await using AppDriver app = await StartAsync();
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
        app.Invoke("StatusReconnect");
        question = await app.WaitConfirmAsync("the question again after Reconnect");
        StringAssert.EndsWith(question, "· replace the stored key?");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "Replace connects again");
        string[] lines = File.ReadAllLines(app.KnownHostsPath);
        Assert.AreEqual(1, lines.Length, "one line for the host");
        Assert.IsFalse(lines[0].Contains(Convert.ToBase64String(other), StringComparison.Ordinal), "the old key is gone");
        await app.ExitAsync();

        // The legacy half needs a form again: the ended tab's own (added here;
        // the old test went straight from one connect to the next).
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the form on the ended tab");
        await AppDriver.WaitAsync(() => app.Text("HostKeyState") == "host keys known · ED25519", Short, "the form says which keys are known");
        app.Invoke("ForgetHostKeysButton");
        await AppDriver.WaitAsync(() => !app.IsShown("HostKeyStateRow"), Short, "forgotten at once");
        Assert.AreEqual(0, File.ReadAllLines(app.KnownHostsPath).Length, "known_hosts holds no line for the host");
        Assert.AreEqual(0, app.HostKeyPrompts);

        _ = await app.ConnectAsync(Legacy, password: Password, expectConnected: false);
        string legacy = app.Text("MessageLine");
        StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "failed");
        Assert.AreEqual("no common key exchange: server offers only diffie-hellman-group14-sha1", legacy, legacy);
        Assert.AreEqual(0, app.HostKeyPrompts);
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_new_key_type_for_a_known_host_is_announced_with_no_as_default()
    {
        await using AppDriver app = await StartAsync();
        // The fixture has no P-521 host key: it will present ed25519 for a host
        // known_hosts only knows by an ECDSA key.
        byte[] other = new byte[40];
        Random.Shared.NextBytes(other);
        File.WriteAllText(app.KnownHostsPath, $"[{FixtureHost.Address}]:2222 ecdsa-sha2-nistp521 {Convert.ToBase64String(other)}\n");

        app.SetValue("TargetField", Modern);
        app.SelectAuth("password");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        Term term = await app.ActiveTerminalAsync();
        await WaitHostKeyAsync(app, term);
        string text = term.Text();
        StringAssert.Contains(text, $"known_hosts has ECDSA for [{FixtureHost.Address}]:2222, but the server sent a new ED25519 key SHA256:");
        StringAssert.Contains(text, "This is expected only if the server's keys were changed on purpose.");
        Assert.IsFalse(text.Contains("The authenticity of host", StringComparison.Ordinal), "this is not a first connection");
        Assert.IsNull(app.Dialog(), "no system dialog for the host key");

        // An empty answer asks again; n declines and known_hosts keeps one line.
        int prompts = Occurrences(text, "Accept and save? (y/n):");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Please type y or n:") == 1, Short, "an empty answer asks again");
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Accept and save? (y/n):") > prompts, Short, "the question asks again");
        await term.TypeAsync("n");
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("MessageLine").Contains("was not trusted", StringComparison.Ordinal), Short, "the not-trusted message");
        Assert.AreEqual(1, File.ReadAllLines(app.KnownHostsPath).Length, "declining must not append");
        Assert.AreEqual(0, app.HostKeyPrompts, "no system message box for the host key");
    }

    // ============================================================ terminal

    private static readonly string[] Ansi16 =
    [
        "#000000", "#CD0000", "#00CD00", "#CDCD00", "#0000EE", "#CD00CD", "#00CDCD", "#E5E5E5",
        "#7F7F7F", "#FF0000", "#00FF00", "#FFFF00", "#5C5CFF", "#FF00FF", "#00FFFF", "#FFFFFF",
    ];

    private static string Xterm256(int index)
    {
        if (index < 16)
        {
            return Ansi16[index];
        }

        if (index >= 232)
        {
            int grey = 8 + (10 * (index - 232));
            return $"#{grey:X2}{grey:X2}{grey:X2}";
        }

        int[] levels = [0, 95, 135, 175, 215, 255];
        int cube = index - 16;
        return $"#{levels[cube / 36]:X2}{levels[cube / 6 % 6]:X2}{levels[cube % 6]:X2}";
    }

    private async Task<(AppDriver App, Term Page)> ConnectedAsync(IDictionary<string, string>? env = null)
    {
        AppDriver app = await StartAsync(env);
        _ = await app.ConnectAsync(Modern, password: Password);
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
        await page.WaitForAsync("ready-42");
        return (app, page);
    }

    [TestMethod]
    public async Task Ansi_256_and_truecolor_render_exactly()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            await page.RunAsync(
                "clear; for i in 0 1 2 3 4 5 6 7; do printf \"\\e[4${i}m  \"; done; printf \"\\e[0m\\n\"; " +
                "for i in 0 1 2 3 4 5 6 7; do printf \"\\e[10${i}m  \"; done; printf \"\\e[0m\\n\"; echo pal-$((1+1))");
            await page.WaitForAsync("pal-2");
            // The buffer holds the text before a software renderer paints it:
            // read until the last swatch is painted, then check every one.
            TerminalPixels shot = await PixelsAsync(
                () => page.CaptureAsync("pal-2", 0, 2).GetAwaiter().GetResult(),
                s => s.Cell(14, 1) == Ansi16[15],
                "the palette is painted");
            for (int i = 0; i < 16; i++)
            {
                Assert.AreEqual(Ansi16[i], shot.Cell(2 * (i % 8), i / 8), $"ANSI colour {i}");
            }

            await page.RunAsync("clear; for i in $(seq 0 255); do printf \"\\e[48;5;${i}m \"; done; printf \"\\e[0m\\n\"; echo cube-$((2+2))");
            await page.WaitForAsync("cube-4");
            int columns = Grid(app).Columns;
            shot = await PixelsAsync(
                () => page.CaptureAsync("cube-4", 0, (255 / columns) + 1).GetAwaiter().GetResult(),
                s => s.Cell(255 % columns, 255 / columns) == Xterm256(255),
                "the 256 colours are painted");
            for (int i = 0; i < 256; i++)
            {
                Assert.AreEqual(Xterm256(i), shot.Cell(i % columns, i / columns), $"256-colour index {i}");
            }

            await page.RunAsync(
                "clear; awk 'BEGIN{for(i=0;i<80;i++)printf \"\\033[48;2;%d;%d;%dm \",i*3,255-i*3,128;print \"\\033[0m\"}'; " +
                "printf '\\e[38;2;255;100;0mTRUE\\e[0m\\n'; echo grad-$((3+3))");
            await page.WaitForAsync("grad-6");
            shot = await PixelsAsync(
                () => page.CaptureAsync("grad-6", 0, 2).GetAwaiter().GetResult(),
                s => s.Cell(79, 0) == $"#{79 * 3:X2}{255 - (79 * 3):X2}80",
                "the gradient is painted");
            for (int i = 0; i < 80; i++)
            {
                Assert.AreEqual($"#{i * 3:X2}{255 - (i * 3):X2}80", shot.Cell(i, 0), $"24-bit cell {i}");
            }

            // Glyph strokes of TRUE (row 1) are drawn in the exact 24-bit colour.
            Assert.IsTrue(
                Enumerable.Range(0, 4).SelectMany(c => shot.CellPixels(c, 1)).Contains("#FF6400"),
                "TRUE is pure orange");
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Keywords_are_coloured_in_the_output()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            JsonSerializer.Serialize(new
            {
                highlightKeywords = true,
                colorScheme = "campbell",
                highlightRed = "error",
                highlightYellow = string.Empty,
                highlightGreen = string.Empty,
                highlightCyan = string.Empty,
            }));
        await using AppDriver app = await StartAsync();
        _ = await app.ConnectAsync(Modern, password: Password);
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("printf 'build ERROR here errors\\n'; echo kw-$((2+2))");
        await page.WaitForAsync("kw-4");
        TerminalPixels shot = await PixelsAsync(
            () => page.CaptureAsync("build ERROR here errors", 0, 0).GetAwaiter().GetResult(),
            s => Enumerable.Range(6, 5).SelectMany(c => s.CellPixels(c, 0)).Contains("#E74856"),
            "ERROR is red");
        Assert.IsTrue(
            Enumerable.Range(6, 5).SelectMany(c => shot.CellPixels(c, 0)).Contains("#E74856"),
            "ERROR is red");
        Assert.IsFalse(
            Enumerable.Range(17, 6).SelectMany(c => shot.CellPixels(c, 0)).Contains("#E74856"),
            "errors is not");

        await app.OpenSettingsAsync();
        Toggle(app, "HighlightCheck");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closed");
        TerminalPixels off = await PixelsAsync(
            () => page.CaptureAsync("build ERROR here errors", 0, 0).GetAwaiter().GetResult(),
            s => !Enumerable.Range(6, 5).SelectMany(c => s.CellPixels(c, 0)).Contains("#E74856"),
            "off takes the colour away at once");
        Assert.IsFalse(
            Enumerable.Range(6, 5).SelectMany(c => off.CellPixels(c, 0)).Contains("#E74856"),
            "off takes the colour away at once");
    }

    [TestMethod]
    public async Task The_cursor_follows_its_setting()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            // A fixed prompt puts the cursor at a known column (8) for the
            // pixel reads, with no timing between the command and the capture.
            await page.RunAsync("PS1='PROMPT> '");
            await page.RunAsync("clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the prompt");

            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
            await AppDriver.WaitAsync(
                () => app.Find("CursorShapeCombo") is not null && app.Find("CursorBlinkCheck") is not null,
                Short,
                "the cursor rows");
            Rect card = app.Find("SettingsCard")!.Current.BoundingRectangle;
            Rect shape = app.Find("CursorShapeCombo")!.Current.BoundingRectangle;
            Rect blink = app.Find("CursorBlinkCheck")!.Current.BoundingRectangle;
            Assert.IsTrue(card.Contains(shape) && card.Contains(blink), "the cursor rows are inside the settings card");
            Assert.AreEqual(shape.Left, blink.Left, 0.5, "the cursor rows line up");
            app.SelectCombo("CursorShapeCombo", "bar");
            if (ToggleOf(app, "CursorBlinkCheck") == ToggleState.On)
            {
                Toggle(app, "CursorBlinkCheck");
            }

            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "settings saved");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");

            await page.RunAsync("clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the cleared prompt");
            TerminalPixels? previousBar = null;
            TerminalPixels bar = await PixelsAsync(
                () => page.CaptureAsync("PROMPT>", 0, 0).GetAwaiter().GetResult(),
                shot =>
                {
                    (string[] pixels, int width) = CursorCell(shot, 8);
                    bool stable = previousBar is not null && PromptRow(shot) == PromptRow(previousBar);
                    previousBar = shot;
                    return stable && PromptPainted(shot) && BarColumn(pixels, width) >= 0;
                },
                "the bar cursor is painted");
            (string[] barPixels, int barWidth) = CursorCell(bar, 8);
            AssertBarCursor(barPixels, barWidth, $"{bar}; line '{page.Text().Trim()}'");

            // The server resets the cursor (a shell's prompt, vim's exit): the setting's
            // bar comes back, not the terminal's built-in default (the user, 2026-12-08).
            // Its own prompt: the wait is false until the reset has run.
            await page.RunAsync("PS1='RESETS> '; printf '\\033[0 q'; clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "RESETS>", Short, "the reset prompt");
            TerminalPixels? previousReset = null;
            TerminalPixels afterReset = await PixelsAsync(
                () => page.CaptureAsync("RESETS>", 0, 0).GetAwaiter().GetResult(),
                shot =>
                {
                    (string[] pixels, int width) = CursorCell(shot, 8);
                    bool stable = previousReset is not null && PromptRow(shot) == PromptRow(previousReset);
                    previousReset = shot;
                    return stable && PromptPainted(shot) && BarColumn(pixels, width) >= 0;
                },
                "the bar cursor after a reset");
            (string[] resetPixels, int resetWidth) = CursorCell(afterReset, 8);
            AssertBarCursor(resetPixels, resetWidth, $"after a reset: {afterReset}; line '{page.Text().Trim()}'");
            await page.RunAsync("PS1='PROMPT> '; clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the prompt back after the reset");

            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card again");
            // Scope the second page by its card: a closed page must not answer.
            AutomationElement cardAgain = app.Find("SettingsCard")!;
            SelectComboItem(InCard(cardAgain, "CursorShapeCombo"), "underline");
            ((InvokePattern)InCard(cardAgain, "ApplySettingsButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await AppDriver.WaitAsync(
                () => File.ReadAllText(app.SettingsPath).Contains("\"cursorShape\": \"underline\"", StringComparison.Ordinal),
                Short,
                "the underline is saved");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed again");

            await page.RunAsync("clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the cleared prompt again");
            TerminalPixels? previousUnderline = null;
            TerminalPixels underline = await PixelsAsync(
                () => page.CaptureAsync("PROMPT>", 0, 0).GetAwaiter().GetResult(),
                shot =>
                {
                    (string[] pixels, int width) = CursorCell(shot, 8);
                    bool stable = previousUnderline is not null && PromptRow(shot) == PromptRow(previousUnderline);
                    previousUnderline = shot;
                    return stable && PromptPainted(shot) && HasUnderline(pixels, width);
                },
                "the underline cursor is painted");
            (string[] underlinePixels, int underlineWidth) = CursorCell(underline, 8);
            AssertUnderlineCursor(underlinePixels, underlineWidth, $"{underline}; line '{page.Text().Trim()}'");
        }
    }

    /// <summary>
    /// The capture shows the cleared prompt, not a stale frame: cell 6 is the
    /// painted <c>&gt;</c>, cell 7 is its blank space, and cell 8 is the
    /// cursor. An old prompt's glyph at 7 or at 8 fails this, so the wait
    /// keeps capturing until the renderer catches up (the build VM raced the
    /// clear, 2026-12-03).
    /// </summary>
    /// <summary>The pixels of the prompt's row (cells 0–8: <c>PROMPT&gt;</c> and the cursor).</summary>
    private static string PromptRow(TerminalPixels shot) =>
        string.Join('|', Enumerable.Range(0, 9).Select(column => string.Join(',', shot.CellPixels(column, 0))));

    private static bool PromptPainted(TerminalPixels shot)
    {
        int width = (int)Math.Round(shot.CellWidth);
        if (width < 1)
        {
            return false;
        }

        string[] space = [.. shot.CellPixels(7, 0)];
        int middle = (((space.Length / width) / 2) * width) + (width / 2);
        return middle < space.Length &&
               space[middle] == "#000000" &&
               shot.CellPixels(6, 0).Any(pixel => pixel != "#000000") &&
               shot.CellPixels(8, 0).Distinct().Count() > 1;
    }

    /// <summary>One cell's pixels and its pixel width, for the cursor assertions.</summary>
    private static (string[] Pixels, int Width) CursorCell(TerminalPixels shot, int column) =>
        ([.. shot.CellPixels(column, 0)], (int)Math.Round(shot.CellWidth));

    private static AutomationElement InCard(AutomationElement card, string automationId) =>
        card.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
        ?? throw new InvalidOperationException($"{automationId} is not in the settings card");

    private static void SelectComboItem(AutomationElement combo, string name)
    {
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement item = combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name))
            ?? throw new InvalidOperationException($"{name} is not in the combo");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    /// <summary>
    /// A steady bar: a full-height pixel column in the cell's left quarter is
    /// the cursor colour, and the cell's middle column is not. The column is
    /// searched for, not assumed to be the first: the cell's pixel bounds are
    /// rounded, so at some scalings the bar starts one pixel in (the build VM,
    /// 2026-12-03).
    /// </summary>
    /// <summary>The first full-height, non-background column in the cell's left quarter, or -1.</summary>
    private static int BarColumn(string[] pixels, int width)
    {
        int rows = pixels.Length / width;
        for (int x = 0; x <= width / 4; x++)
        {
            string top = pixels[x];
            if (top != "#000000" && Enumerable.Range(0, rows).All(y => pixels[(y * width) + x] == top))
            {
                return x;
            }
        }

        return -1;
    }

    private static void AssertBarCursor(string[] pixels, int width, string context)
    {
        int rows = pixels.Length / width;
        int column = BarColumn(pixels, width);
        Assert.IsTrue(column >= 0, $"a bar cursor is a thin line at the left of its cell: no full-height column in the left quarter of {width}×{rows}:\n{CellMap(pixels, width)}\n{context}");
        for (int y = 0; y < rows; y++)
        {
            Assert.AreEqual("#000000", pixels[(y * width) + (width / 2)], "the middle of the cell is not the cursor");
        }
    }

    /// <summary>The cell as rows of <c>.</c> (background) and <c>#</c>, for a failure message.</summary>
    private static string CellMap(string[] pixels, int width) =>
        string.Join('\n', Enumerable.Range(0, pixels.Length / width)
            .Select(y => new string([.. Enumerable.Range(0, width).Select(x => pixels[(y * width) + x] == "#000000" ? '.' : '#')])));

    /// <summary>
    /// A line across the whole cell in its bottom quarter, with the middle
    /// row background. The whole line counts: the <c>c</c> of the typed
    /// <c>clear</c> also has an empty middle and a painted bottom (the build
    /// VM, 2026-12-03).
    /// </summary>
    private static bool HasUnderline(string[] pixels, int width)
    {
        int rows = pixels.Length / width;
        int middle = rows / 2;
        if (pixels[(middle * width) + (width / 2)] != "#000000")
        {
            return false;
        }

        for (int bottom = rows - 1; bottom >= (rows * 3) / 4; bottom--)
        {
            string cursor = pixels[(bottom * width) + (width / 2)];
            if (cursor != "#000000")
            {
                return Enumerable.Range(0, width).All(x => pixels[(bottom * width) + x] == cursor);
            }
        }

        return false;
    }

    /// <summary>A steady underline: a cursor row in the cell's bottom quarter, the middle row is not.</summary>
    private static void AssertUnderlineCursor(string[] pixels, int width, string context)
    {
        int rows = pixels.Length / width;
        int middle = rows / 2;
        Assert.AreEqual("#000000", pixels[(middle * width) + (width / 2)], "the middle of the cell is not the cursor");
        int bottom = rows - 1;
        while (bottom > middle && pixels[(bottom * width) + (width / 2)] == "#000000")
        {
            bottom--;
        }

        Assert.IsTrue(bottom >= (rows * 3) / 4, $"an underline cursor is a line at the bottom of its cell\n{context}");
        string cursor = pixels[(bottom * width) + (width / 2)];
        Assert.AreNotEqual("#000000", cursor, "an underline cursor is a line at the bottom of its cell");
        for (int x = 0; x < width; x++)
        {
            Assert.AreEqual(cursor, pixels[(bottom * width) + x], $"the underline's row:\n{CellMap(pixels, width)}\n{context}");
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Programs_keys_paste_and_wide_characters()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            // The fixture's /tmp and tmux sockets are shared by every run; this
            // test's own names cannot collide with another run's (vetting L-16).
            // Three characters: tmux truncates its status line, and the check
            // below waits for the socket's name in it.
            string suffix = Guid.NewGuid().ToString("N")[..3];
            string textPath = $"/tmp/acc-{suffix}.txt";
            string bigPath = $"/tmp/big-{suffix}.txt";
            string socket = $"acc-{suffix}";
            try
            {
                await page.RunAsync("echo \"$TERM $COLORTERM\"");
                await page.WaitForAsync("xterm-256color truecolor");

                // vim: Esc must reach it, or ':wq' would be typed into the file.
                await page.RunAsync($"rm -f {textPath}; vim -u NONE {textPath}");
                // vim draws its ~ lines before it has finished asking the terminal
                // its questions; keys typed then can be taken as the answers. Its
                // "[New File]" message comes once it is ready for typing.
                await page.WaitForAsync("[New File]");
                await page.TypeAsync("ihello-vim");
                await page.EscapeAsync();
                await page.RunAsync(":wq");
                await page.RunAsync($"cat {textPath}; echo vim-$((2+3))");
                await page.WaitForAsync("vim-5");
                Assert.IsTrue(await page.ContainsAsync("\nhello-vim"), "vim saved what was typed: Esc reached it");

                // less on a large file, to the end and out again.
                await page.RunAsync($"seq 1 $((100000*2)) > {bigPath}; less {bigPath}");
                await page.WaitForAsync("\n20\n");
                await page.TypeAsync("G");
                await page.WaitForAsync("200000");
                await page.TypeAsync("q");
                await page.RunAsync("echo less-$((5+5))");
                await page.WaitForAsync("less-10");

                await page.RunAsync("htop");
                await page.WaitForAsync("Load average");
                await page.TypeAsync("q");
                await page.RunAsync("echo htop-$((6+6))");
                await page.WaitForAsync("htop-12");

                await page.RunAsync($"tmux -L {socket} kill-server 2>/dev/null; tmux -L {socket} new -s {socket}");
                await page.WaitForAsync($"[{socket}]");
                await page.RunAsync($"tmux -L {socket} kill-server");
                // The probe reads the active buffer: tmux's status line lives on the
                // alternate screen, so it disappears as soon as tmux has exited.
                var tmuxGone = Stopwatch.StartNew();
                while (await page.ContainsAsync($"[{socket}]"))
                {
                    Assert.IsTrue(tmuxGone.Elapsed < Short, "tmux did not exit");
                    await AppDriver.PauseAsync(100);
                }

                Note($"tmux gone after {tmuxGone.ElapsedMilliseconds} ms");
                await page.RunAsync("echo tmux-$((7+1))");
                await page.WaitForAsync("tmux-8");

                // Ctrl+C interrupts.
                await page.RunAsync("sleep 30");
                await AppDriver.PauseAsync(300);
                var watch = Stopwatch.StartNew();
                await page.CtrlAsync('c');
                await page.RunAsync("echo intr-$((7+7))");
                await page.WaitForAsync("intr-14", TimeSpan.FromSeconds(5));
                Note($"Ctrl+C on sleep → prompt: {watch.ElapsedMilliseconds} ms");

                // Bracketed paste (Shift+right-click, through the paste box): nothing runs until Enter.
                DataObject? clipboard = SnapshotClipboard();
                try
                {
                    SetClipboardText("echo p-$((8+8))\necho q-$((9+9))");
                    (double px, double py) = page.CellCenter("intr-14", 0);
                    await page.RightClickAsync(px, py, shift: true);
                    await PasteBoxAsync(app);
                    AppDriver.Click(app.Find("PasteBoxPaste")!);
                    await page.WaitForAsync("echo p-");

                    // A negative check: the pasted text is shown before a wrongly
                    // executed line would print its output, so give it time to.
                    await AppDriver.PauseAsync(700);
                }
                finally
                {
                    RestoreClipboard(clipboard);
                }
                Assert.IsFalse(await page.ContainsAsync("p-16"), "a pasted newline must not execute");
                await page.EnterAsync();
                await page.WaitForAsync("q-18");
                Assert.IsTrue(await page.ContainsAsync("p-16"));

                // The server may set the clipboard (OSC 52) by default, as in Windows
                // Terminal; with the setting off it is blocked and the status says so.
                DataObject? beforeOsc = SnapshotClipboard();
                try
                {
                    SetClipboardText("before-osc");
                    await page.RunAsync("printf '\\033]52;c;b3NjNTItcHJvYmUtb2s=\\a'; echo sent-$((20+3))");
                    await page.WaitForAsync("sent-23");
                    await AppDriver.WaitAsync(() => ClipboardText() == "osc52-probe-ok", Short, "by default the server's OSC 52 sets the clipboard");
                    Assert.IsFalse(
                        app.Text("StatusLine").Contains("clipboard write blocked", StringComparison.Ordinal),
                        "nothing is blocked by default");

                    await app.OpenSettingsAsync();
                    Toggle(app, "ServerSetsClipboardCheck");
                    app.Invoke("OkSettingsButton");
                    await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
                    await page.ClickAsync(5, 2);
                    SetClipboardText("before-osc");
                    await page.RunAsync("printf '\\033]52;c;b3NjNTItcHJvYmUtb2s=\\a'; echo sent-$((30+3))");
                    await page.WaitForAsync("sent-33");
                    // The status is the app saying it handled and refused the
                    // sequence: waiting for it anchors the negative check and
                    // makes the pause unnecessary (vetting L-4).
                    await AppDriver.WaitAsync(
                        () => app.Text("StatusLine").Contains("clipboard write blocked", StringComparison.Ordinal),
                        Short,
                        "the block is said in the status");
                    Assert.AreEqual("before-osc", ClipboardText(), "with the setting off the server's OSC 52 does not reach the clipboard");
                    Assert.IsTrue(
                        page.Text().Split('\n').Any(line => line.Trim() == "sent-33"),
                        "the cancelled sequence leaves nothing on the screen before the next output");
                    await AppDriver.WaitAsync(
                        () => app.Text("StatusLine").Contains("clipboard write blocked", StringComparison.Ordinal),
                        Short,
                        "the status line says the clipboard write was blocked");
                }
                finally
                {
                    RestoreClipboard(beforeOsc);
                }

                // Wide characters take two cells. Ask the terminal where the cursor
                // ended up (DSR 6): after W, :, A, two cells for the emoji, B, two
                // for the CJK character and C, it must be on column 10.
                // The word is split in the command ("co""l-"), so only the answer,
                // not the echoed command line, can satisfy the wait (full gate 492
                // read the screen before the answer had come).
                await page.RunAsync("printf '\\rW%s:A\\U0001F642B\\u6F22C\\e[6n' ''; read -s -d R pos; echo \" co\"\"l-${pos##*;}\"");
                await page.WaitForAsync(" col-");
                StringAssert.Contains(page.Text(), " col-10", "the emoji and the CJK character take two cells each");

                // Resize: the remote sees the new grid.
                (int beforeColumns, int beforeRows) = Grid(app);
                app.Resize(1000, 640);
                await AppDriver.WaitAsync(() => Grid(app) != (beforeColumns, beforeRows), Short, "the grid to follow the window");
                (int cols, int rows) = Grid(app);
                await page.RunAsync("echo size-$(stty size | tr ' ' x)");
                await page.WaitForAsync($"size-{rows}x{cols}");
                StringAssert.EndsWith(app.Get("StatusLine").Current.HelpText, $" · {cols}×{rows}");

                // exit closes the tab cleanly and keeps the scrollback.
                await page.RunAsync("exit");
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnected");
                Assert.AreEqual("disconnected · connection closed · press r to reconnect", app.Text("StatusLine"));
                StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "closed");
                Assert.IsTrue(await page.ContainsAsync("intr-14"), "the scrollback stays readable");
                await page.WaitForAsync("[connection closed · press r to reconnect]"); // the terminal says how to come back
            }
            finally
            {
                // On the fixture itself, not typed into the tab: the shell has
                // exited on a pass, and on a failure it may be in vim or less.
                // The files and the tmux server are sshtest's (/tmp is sticky),
                // hence sudo (vetting V12-7). A cleanup that fails is a note: it
                // must not hide the test's own result.
                try
                {
                    string left = await FixtureHost.RunBashAsync(
                        $"sudo -n rm -f {textPath} {bigPath}; sudo -n -u sshtest tmux -L {socket} kill-server 2>/dev/null; true");
                    if (left.Length > 0)
                    {
                        Note($"the fixture cleanup said: {left}");
                    }
                }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Note($"the fixture cleanup of {textPath}, {bigPath} and tmux {socket} failed: {ex.Message}");
                }
            }
        }
    }

    // ========================================================= tabs, window

    [TestMethod]
    public async Task Five_tabs_and_a_server_going_away()
    {
        // This test answers the one host-key prompt in the terminal and counts
        // the message boxes (none).
        await using AppDriver app = await StartAsync(trustFixtureHost: false);
        var pages = new List<Term>();
        for (int i = 0; i < 5; i++)
        {
            if (i > 0)
            {
                await app.OpenNewConnectionAsync();
            }

            if (i == 0)
            {
                app.SetValue("TargetField", Modern);
                app.SelectAuth("password");
                app.SetValue("PasswordField", Password);
                app.Invoke("ConnectButton");
                Term first = await app.ActiveTerminalAsync();
                await WaitHostKeyAsync(app, first);
                await first.TypeAsync("yes");
                await first.EnterAsync();
                await AppDriver.WaitAsync(
                    () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short,
                    "the first tab connects after the host key");
            }
            else
            {
                _ = i % 2 == 0
                    ? await app.ConnectAsync(Modern, password: Password)
                    : await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
            }

            Term page = await app.ActiveTerminalAsync();
            Assert.IsFalse(pages.Contains(page), "each tab has its own terminal");
            pages.Add(page);
            await page.RunAsync($"PS1='$ '; echo tab-{i}-$(({i}*100+1)); top -d 1");
            await page.WaitForAsync("load average");
        }

        Assert.AreEqual(0, app.HostKeyPrompts, "the host key was asked in the terminal, not a message box");
        Note($"five connected tabs running top: {app.WorkingSetMb():0} MB working set, {app.WorkingSetMb(privateBytes: true):0} MB private (one process)");

        // Every tab kept its program and output while hidden.
        for (int i = 0; i < 5; i++)
        {
            AppDriver.Click(app.Pills()[i]);
            await WaitActiveAsync(app, pages[i]);
            Assert.IsTrue(await pages[i].ContainsAsync("load average"), $"tab {i} still runs top");
        }

        // A hidden tab keeps receiving output at full speed.
        await pages[4].TypeAsync("q");
        await pages[4].RunAsync("seq 1 300000; echo bg-$((12+12))");
        AppDriver.Click(app.Pills()[0]);
        var watch = Stopwatch.StartNew();
        await pages[4].WaitForAsync("bg-24", TimeSpan.FromSeconds(60));
        Note($"300 000 lines in a hidden tab: {watch.ElapsedMilliseconds} ms");

        // Switching away from a full-screen program and back keeps it. (The
        // Ctrl+Tab / Ctrl+Shift+T/W shortcuts need real modifier keys, which
        // posted messages cannot fake: they are in ACCEPTANCE.md's manual list.)
        await pages[0].TypeAsync("q");
        await pages[0].RunAsync("vim -u NONE");
        await pages[0].WaitForAsync("\n~\n");
        AppDriver.Click(app.Pills()[1]);
        await WaitActiveAsync(app, pages[1]);
        AppDriver.Click(app.Pills()[0]);
        await WaitActiveAsync(app, pages[0]);
        Assert.IsTrue(await pages[0].ContainsAsync("\n~\n"), "vim is still there");

        // The + pill opens the dialog, not a sixth tab; middle-click asks
        // before closing a connected one.
        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(
            () => app.Find("ConnectDialog") is not null && app.Pills().Length == 5,
            Short,
            "the new-connection dialog with five tabs");
        Assert.AreEqual("new connection", app.Text("ConnectDialogTitle"), "the dialog title");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        // (The pill's close button and menu are in
        // Connected_tab_is_all_terminal_and_tab_completes; middle-click
        // and Ctrl+Shift+W need real input. Closing the window is below.)

        // The server goes away: every tab says so and keeps its scrollback.
        StopFixture();
        try
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Take(5).All(p =>
                {
                    string text = AppDriver.PillText(p);
                    return text.EndsWith("closed", StringComparison.Ordinal) ||
                        text.EndsWith("retrying", StringComparison.Ordinal);
                }),
                TimeSpan.FromSeconds(30),
                "every connected tab to say closed or retrying");
            StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "closed", "a typed password waits for r");
            StringAssert.EndsWith(AppDriver.PillText(app.Pills()[1]), "retrying", "a key tab retries on its own");
            AppDriver.Click(app.Pills()[0]);
            // The click and the tab switch are separate UI Automation steps; on a
            // slow (locked) desktop the read can still see the previous tab's
            // "not connected". Wait for the state the assertion is about.
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("disconnected · ", StringComparison.Ordinal),
                Short,
                "the first tab's disconnected status");
            StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · ");
            // Tab 1 was in vim (alternate screen) when the server went away: the
            // tab must return to the normal screen, where the scrollback is.
            // (top cleared the screen that held its echo; top's last frame is
            // what the normal screen shows.)
            await pages[0].WaitForAsync("load average", TimeSpan.FromSeconds(5));
            Assert.IsFalse(await pages[0].ContainsAsync("\n~\n"), "vim's alternate screen is gone");
        }
        finally
        {
            await StartFixtureAsync();
        }

        // Reconnecting one tab leaves the others closed. The password is asked
        // again in the tab's terminal: it is never kept.
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");
        await pages[0].TypeAsync("r");
        await pages[0].WaitForAsync("Password:", Short);
        await pages[0].TypeAsync(Password);
        await pages[0].EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the reconnect");
        Assert.IsTrue(await pages[0].ContainsAsync("load average"), "the old output is still there");
        // The others are as they were: a typed password (tabs 2 and 4) still
        // waits for r, and a key tab (1 and 3) retries on its own, so with the
        // 5 s first retry (PLAN.md 3.7, 2026-12-11) it may be back already.
        foreach (int other in new[] { 2, 4 })
        {
            StringAssert.EndsWith(AppDriver.PillText(app.Pills()[other]), "closed", $"tab {other}'s typed password still waits for r");
        }

        foreach (int other in new[] { 1, 3 })
        {
            Assert.IsFalse(AppDriver.PillText(app.Pills()[other]).EndsWith("closed", StringComparison.Ordinal), $"key tab {other} retries on its own, or is back");
        }

        // The key tabs come back on their own (the schedule's 5, 15, 30 s);
        // the typed-password tabs wait for r. Then three sessions are open.
        bool Back(int tab) => app.Pills()[tab].Current.ItemStatus is { } status &&
            !status.Contains("retrying", StringComparison.Ordinal) && !status.Contains("closed", StringComparison.Ordinal);
        await AppDriver.WaitAsync(() => Back(1) && Back(3), TimeSpan.FromSeconds(90), "the key tabs reconnected on their own");

        // Reconnect All (PLAN.md 3.7): the two tabs that wait for r both ask for
        // their password again, from one click; then no tab shows Reconnect.
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement reconnectAll = await app.WaitMenuItemAsync("Reconnect All", Short);
        Assert.IsTrue(reconnectAll.Current.IsEnabled, "two tabs show Reconnect");
        AppDriver.Click(reconnectAll);
        await AppDriver.WaitAsync(
            () => app.Pills()[2].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
                  app.Pills()[4].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            Short,
            "both typed-password tabs ask again");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.IsFalse((await app.WaitMenuItemAsync("Reconnect All", Short)).Current.IsEnabled, "no tab shows Reconnect now");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(
            () => app.FindAnywhere(new PropertyCondition(AutomationElement.NameProperty, "Reconnect All")) is null,
            Short,
            "the menu closed");

        // Closing the window asks once with the count; No keeps it.
        app.Close();
        Assert.AreEqual("3 sessions open · close all?", await app.WaitConfirmAsync(step: "the first close"));
        Assert.AreEqual("Close All", app.Text("ConfirmYesButton"));
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the close question to go");
        Assert.IsFalse(app.HasExited);
        app.Close();
        _ = await app.WaitConfirmAsync(step: "the second close");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
    }

    private static async Task WaitActiveAsync(AppDriver app, Term page)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Short)
        {
            if (ReferenceEquals(await app.ActiveTerminalAsync(), page))
            {
                return;
            }

            await AppDriver.PauseAsync(100);
        }

        throw new TimeoutException("the expected tab did not become active");
    }

    /// <summary>The activity mark inside a pill, if it is in the UI Automation tree and visible.</summary>
    private static AutomationElement? ActivityMark(AutomationElement pill) =>
        pill.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "TabActivityMark")) is { Current.IsOffscreen: false } mark
            ? mark
            : null;

    private static bool HasActivityMark(AutomationElement pill) => ActivityMark(pill) is not null;

    /// <summary>
    /// Whether the mark's pixels hold the checkmark's green or the exclamation
    /// point's blue, and how wide each colour runs (the check is wide, the
    /// exclamation narrow, so the shapes are distinguishable from a dot).
    /// </summary>
    private static (bool Green, bool Blue, int GreenWidth, int BlueWidth) MarkColours(AppDriver app, AutomationElement pill)
    {
        (int width, _, IReadOnlyList<string> pixels) = app.ElementPixels(
            ActivityMark(pill) ?? throw new InvalidOperationException("the pill has no visible activity mark"));
        int greenLeft = int.MaxValue, greenRight = -1, blueLeft = int.MaxValue, blueRight = -1;
        for (int i = 0; i < pixels.Count; i++)
        {
            string pixel = pixels[i];
            (int r, int g, int b) = (Convert.ToInt32(pixel[1..3], 16), Convert.ToInt32(pixel[3..5], 16), Convert.ToInt32(pixel[5..7], 16));
            int x = i % width;
            if (g > r + 30 && g > b + 20)
            {
                greenLeft = Math.Min(greenLeft, x);
                greenRight = Math.Max(greenRight, x);
            }

            if (b > r + 30 && b > g + 30)
            {
                blueLeft = Math.Min(blueLeft, x);
                blueRight = Math.Max(blueRight, x);
            }
        }

        return (greenRight >= 0, blueRight >= 0, greenLeft > greenRight ? 0 : greenRight - greenLeft + 1, blueLeft > blueRight ? 0 : blueRight - blueLeft + 1);
    }

    /// <summary>
    /// Tab groups (design 2026-12-11, PLAN.md 7): a tab moves to a group of its
    /// own by keys, both front terminals are on screen and do not overlap, the
    /// keyboard goes between groups, sending to all tabs reaches every group's
    /// tabs, closing the last tab of a group leaves no empty group, Join All
    /// Tabs puts them back, Arrange Tabs… spreads them, and a split on group
    /// 1's left keeps each strip's own tabs. (A shown tab's marks are
    /// A_background_tab_shows_new_output's.)
    /// </summary>
    [TestCategory("Release")]
    [TestMethod]
    public async Task Tabs_split_into_groups_and_join_again()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a opens");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b opens");
        await app.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c opens");

        // c has the keyboard; Ctrl+Alt+Shift+Right moves it into a group of its own on the right.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "a second group strip");
        Assert.AreEqual("a tab,b tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "the first group keeps a and b");
        Assert.AreEqual("c tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "the moved tab has a group of its own");
        Assert.IsTrue(app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "c has the keyboard");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal), "b is its group's front tab");
        Assert.IsTrue(app.Pills()[0].Current.ItemStatus.StartsWith("off", StringComparison.Ordinal), "a is behind b");

        // Both front tabs are on screen, and side by side.
        await AppDriver.WaitAsync(() => app.ShownTerminals().Length == 2, Short, "both groups' front terminals on screen");
        AutomationElement[] shown = app.ShownTerminals();
        Assert.AreEqual(2, shown.Length, "both groups' front terminals are on screen");
        Rect left = shown[0].Current.BoundingRectangle;
        Rect right = shown[1].Current.BoundingRectangle;
        Assert.IsFalse(left.IntersectsWith(right), $"the two terminals do not overlap ({left} and {right})");
        await AppDriver.WaitAsync(() => app.ShownTabSurfaces().Length == 2, Short, "both groups' tab surfaces");
        AutomationElement[] surfaces = app.ShownTabSurfaces();
        Rect leftGroup = surfaces[0].Current.BoundingRectangle;
        Rect rightGroup = surfaces[1].Current.BoundingRectangle;

        // Each group's tabs sit in the title bar over that group, and the bar
        // around them still drags the window (HTCAPTION, 2).
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect cPill = app.GroupPills(1)[0].Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(cPill.Left - right.Left) <= 12 * scale, $"c's pill starts over its group: pill {cPill}, group {right}");
        Rect bPill = app.GroupPills(0)[^1].Current.BoundingRectangle;
        Rect firstPlus = app.Get("NewTabButton").Current.BoundingRectangle;
        Rect secondPlus = app.Get("GroupNewTabButton").Current.BoundingRectangle;
        Assert.IsTrue(firstPlus.Left >= bPill.Right && firstPlus.Left - bPill.Right <= 10 * scale, $"group 1's + follows its last pill: {bPill} then {firstPlus}");
        Assert.IsTrue(secondPlus.Left >= cPill.Right && secondPlus.Left - cPill.Right <= 10 * scale, $"group 2's + follows its last pill: {cPill} then {secondPlus}");
        double gapX = firstPlus.Right + (20 * scale);
        double gapY = bPill.Top + (bPill.Height / 2);
        Assert.IsTrue(gapX < cPill.Left - (20 * scale), $"an empty stretch of the bar after group 1's +: {firstPlus} then {cPill}");
        Assert.AreEqual(2, app.HitTest(gapX, gapY), $"the empty title bar after group 1's + drags the window ({gapX:0},{gapY:0})");

        // Ctrl+Alt+Left gives the other group the keyboard and shows b.
        await app.ChordAsync(0x25, ctrl: true, alt: true);
        await WaitChordAsync(
            app,
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) &&
                  app.Pills()[2].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal),
            "the keyboard goes left, leaving c shown");
        Term b = await app.ActiveTerminalAsync();
        await b.RunAsync("echo left-$((2*21))");
        await b.WaitForAsync("left-42");

        // The keyboard group's terminal takes typing; the other one is not told.
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the keyboard goes right");
        Term c = await app.ActiveTerminalAsync();
        Assert.IsFalse(c.Text().Contains("left-42", StringComparison.Ordinal), "c did not receive b's typing");

        // A press in the other group's terminal gives it the keyboard, without
        // changing either group's front tab; Ctrl+Shift+T and the drawer follow it.
        (double bx, double by) = b.CellCenter("left-42", 1);
        await b.ClickAsync(bx, by);
        await AppDriver.WaitAsync(
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) &&
                  app.Pills()[2].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal),
            Short,
            "a press in the other group's terminal gives it the keyboard");
        await b.RunAsync("echo here-$((6*7))");
        await b.WaitForAsync("here-42");
        Assert.IsFalse(c.Text().Contains("here-42", StringComparison.Ordinal), "typing goes where the press was");
        await app.ChordAsync(0x54, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "Ctrl+Shift+T opens the drawer in the group the press chose");
        Rect pressDrawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(
            Math.Abs(pressDrawer.Left - leftGroup.Left) <= 2 * scale,
            $"Ctrl+Shift+T opens the drawer in the group the press chose: drawer {pressDrawer}, group {leftGroup}");
        Assert.IsTrue(
            Math.Abs(pressDrawer.Top - leftGroup.Top) <= 2 * scale,
            $"Ctrl+Shift+T opens the drawer in the group the press chose: drawer {pressDrawer}, group {leftGroup}");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "c has the keyboard again");

        // A group's + opens the new tab in that group: group 1 takes the keyboard, then the launcher opens.
        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) && app.IsShown("SessionDrawer"),
            Short,
            "group 1's + gives b the keyboard and opens the launcher");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the keyboard goes right again");

        // The drawer opens where the keyboard group's next tab will go
        // (PLAN.md 7, drawerPlacement): inside the right group by default.
        double tolerance = 2 * scale;
        app.Invoke("GroupNewTabButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer opens for the right group's +");
        Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(drawer.Left - rightGroup.Left) <= tolerance, $"the drawer opens inside the right group: drawer {drawer}, group {rightGroup}");
        Assert.IsTrue(Math.Abs(drawer.Top - rightGroup.Top) <= tolerance, $"the drawer opens inside the right group: drawer {drawer}, group {rightGroup}");
        Assert.IsTrue(Math.Abs(drawer.Bottom - rightGroup.Bottom) <= tolerance, $"the drawer opens inside the right group: drawer {drawer}, group {rightGroup}");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");

        // under the +: left at that group's +, clamped to keep 300 on screen.
        await app.OpenSettingsAsync();
        app.SelectCombo("DrawerPlacementCombo", "under the +");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "settings saved");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");
        Rect plus = app.Get("GroupNewTabButton").Current.BoundingRectangle;
        app.Invoke("GroupNewTabButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer hangs under the right group's +");
        drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        double expectedLeft = Math.Min(plus.Left, right.Right - (300 * scale));
        Assert.IsTrue(Math.Abs(drawer.Left - expectedLeft) <= tolerance, $"the drawer hangs under the right group's +: drawer {drawer}, + {plus}, group {rightGroup}");
        Assert.IsTrue(Math.Abs(drawer.Top - rightGroup.Top) <= tolerance, $"the drawer hangs under the right group's +: drawer {drawer}, group {rightGroup}");
        Assert.IsTrue(drawer.Height < rightGroup.Height - (40 * scale), $"under the + the drawer is as tall as its short list, not the group: drawer {drawer}, group {rightGroup}");
        Rect newSession = app.Get("DrawerNewSession").Current.BoundingRectangle;
        Assert.IsTrue(drawer.Contains(newSession), "the drawer's buttons stay in view under the +");
        // The list itself shows, not only the parts around it (the user, 2026-12-16: two rows of many).
        await AppDriver.WaitAsync(
            () => app.DrawerRows().Count(row => !row.Current.IsOffscreen && row.Current.BoundingRectangle.Height > 0 && drawer.Contains(row.Current.BoundingRectangle)) == 3,
            Short,
            "under the + the list shows its sessions");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");

        // The drawer button is not a new tab: it opens the classic drawer, at the
        // window's left edge and full height with no mark, whatever the setting
        // (the user, 2026-12-16).
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer button opens the drawer");
        drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(drawer.Left - leftGroup.Left) <= tolerance, $"the drawer button opens the classic drawer: drawer {drawer}, left {leftGroup}");
        Assert.IsTrue(Math.Abs(drawer.Height - leftGroup.Height) <= tolerance, $"the drawer button opens the classic drawer: drawer {drawer}, left {leftGroup}");
        Assert.IsFalse(app.IsShown("DrawerTarget"), "the drawer button marks no group");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed");

        // full height, marked: as before, with the right group marked while open.
        await app.OpenSettingsAsync();
        app.SelectCombo("DrawerPlacementCombo", "full height, marked");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "settings saved");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");
        app.Invoke("GroupNewTabButton");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer opens for the right group's +");
        drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(Math.Abs(drawer.Left - leftGroup.Left) <= tolerance, $"the full-height drawer as before: drawer {drawer}, left {leftGroup}");
        Assert.IsTrue(Math.Abs(drawer.Height - leftGroup.Height) <= tolerance, $"the full-height drawer as before: drawer {drawer}, left {leftGroup}");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerTarget"), Short, "the target group is marked");
        Rect target = app.Get("DrawerTarget").Current.BoundingRectangle;
        Assert.IsTrue(
            Math.Abs(target.Left - rightGroup.Left) <= tolerance &&
            Math.Abs(target.Top - rightGroup.Top) <= tolerance &&
            Math.Abs(target.Right - rightGroup.Right) <= tolerance &&
            Math.Abs(target.Bottom - rightGroup.Bottom) <= tolerance,
            $"the target group is marked: target {target}, group {rightGroup}");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerTarget"), Short, "the mark goes with the drawer");

        // Sending to all tabs reaches the tabs of every group, shown or not.
        (IntPtr sendMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(sendMenu), Short, "the send menu closed");
        await c.RunAsync("echo all-$((3*3))");
        await c.WaitForAsync("all-9");
        // Each read waits for the clicked tab's own terminal: right after the
        // click the focus can still be in the tab that already shows all-9
        // (vetting L-2).
        Term previous = c;
        foreach (string tab in new[] { "a", "b" })
        {
            AppDriver.Click(app.Pills().First(pill => pill.Current.Name == tab + " tab"));
            await AppDriver.WaitAsync(
                () => app.Pills().First(pill => pill.Current.Name == tab + " tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                Short,
                $"{tab} has the keyboard");
            Term reader = await app.ActiveTerminalAfterAsync(previous.Hwnd);
            await reader.WaitForAsync("all-9");
            previous = reader;
        }

        (IntPtr offMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(offMenu), Short, "sending is off again");

        // Closing the last tab of c's group leaves one group, and the keyboard goes to b.
        AppDriver.Click(app.Pills().First(pill => pill.Current.Name == "c tab"));
        await AppDriver.WaitAsync(() => app.Pills().First(pill => pill.Current.Name == "c tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "c has the keyboard");
        await app.ChordAsync(0x57, ctrl: true, shift: true); // Ctrl+Shift+W
        Assert.AreEqual("close c?", await app.WaitConfirmAsync(step: "closing a connected tab"));
        app.Invoke("ConfirmYesButton");
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is null, Short, "the emptied group is gone");
        Assert.AreEqual(2, app.Pills().Length, "two tabs are left");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "b took the keyboard");

        // Split again and join: one strip, in reading order, b in front.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "a second group again");
        Assert.IsTrue(app.IsShown("JoinTabsButton"), "the join button shows while there are groups");
        app.Invoke("JoinTabsButton");
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is null, Short, "joining leaves one strip");
        Assert.AreEqual("a tab,b tab", string.Join(',', app.Pills().Select(pill => pill.Current.Name)), "the tabs join in reading order");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "b keeps the keyboard");
        Assert.IsFalse(app.IsShown("JoinTabsButton"), "the join button hides with one group");

        // Arrange Tabs… (PLAN.md 7): four tabs; the keyboard tab takes the first
        // slot of the shape, and a shape with more slots than tabs is not made.
        await app.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c opens again");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 4, Short, "a fourth tab");
        // Its name, read now: the arrangements below rebuild the strips, and an
        // element read after that may be gone (UIA ElementNotAvailable).
        string keyboard = app.Pills().First(pill => pill.Current.ItemStatus.StartsWith("on", StringComparison.Ordinal)).Current.Name;

        (IntPtr arrangeMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Arrange Tabs…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(arrangeMenu), Short, "the tab menu closes");
        await AppDriver.WaitAsync(() => app.Find("ArrangeGrid") is not null, Short, "the arrange picker");
        app.Invoke("ArrangeGrid");
        await AppDriver.WaitAsync(() => app.AllStrips().Length == 4, Short, "the grid's four strips");
        Assert.AreEqual(1, app.GroupPills(0).Length, "the keyboard tab alone in the top-left group");
        Assert.AreEqual(4, app.Pills().Length, "every tab is in the grid");
        Assert.IsTrue(app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the keyboard tab fronts the first slot");
        Assert.AreEqual(keyboard, app.Pills()[0].Current.Name, "the keyboard tab is the first slot's");

        // One strip: every tab back in one strip, the keyboard tab in front.
        (IntPtr pickerMenu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Arrange Tabs…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(pickerMenu), Short, "the tab menu closes again");
        await AppDriver.WaitAsync(() => app.Find("ArrangeOneStrip") is not null, Short, "the picker again");
        app.Invoke("ArrangeOneStrip");
        await AppDriver.WaitAsync(() => app.AllStrips().Length == 1, Short, "one strip again");
        Assert.AreEqual(4, app.Pills().Length, "the four tabs in the one strip");
        Assert.IsTrue(app.Pills().Any(pill => pill.Current.Name == keyboard && pill.Current.ItemStatus.StartsWith("on", StringComparison.Ordinal)), "the keyboard tab is on");

        // A split on group 1's left: the new group is the first, and each strip
        // shows its own group's tabs (the first strip is not the old one's list).
        string[] joined = [.. app.Pills().Select(pill => pill.Current.Name)];
        int on = Array.FindIndex(app.Pills(), pill => pill.Current.ItemStatus.StartsWith("on", StringComparison.Ordinal));
        await app.ChordAsync(0x25, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "a group split off on the left");
        Assert.AreEqual(joined[on], string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "the keyboard tab alone in the new left group");
        Assert.AreEqual(
            string.Join(',', joined.Where((_, index) => index != on)),
            string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)),
            "the other tabs stay in their group, in order");
    }

    [TestMethod]
    public async Task Closing_a_window_closes_its_tabs_and_exit_asks_once()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        await second.OpenSavedAsync("b");
        await AppDriver.WaitAsync(() => second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");  // a menu opened while b connects can lose its item
        await second.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(
            () => second.PillNames() is ["b tab", "c tab"] && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "b and c connect in the second window");
        await AppDriver.WaitAsync(() => app.LocalPortsTo(2222).Length == 3, Short, "three connections");
        second.PostClose();
        Assert.AreEqual("2 sessions open · close all?", await second.WaitConfirmAsync(step: "closing the second window"), "closing a window asks about its own tabs");
        Assert.IsFalse(app.IsShown("ConfirmText"), "the first window asks nothing");
        second.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the closed window goes");
        await AppDriver.WaitAsync(() => app.LocalPortsTo(2222).Length == 1, Short, "its tabs close with it");
        Assert.IsFalse(app.HasExited, "the app stays with its other window");
        Assert.AreEqual("a tab", string.Join('|', app.PillNames()), "the first window keeps its tab");

        before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver third = await app.WaitNewAppWindowAsync(before, "a third window");
        await third.OpenSavedAsync("b");  // wait connected
        await AppDriver.WaitAsync(() => third.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the third window");
        string title = third.PillTitle(0);
        await third.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await third.WaitConfirmAsync());
        third.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "a window whose last tab closes goes, while another is open");

        before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver fourth = await app.WaitNewAppWindowAsync(before, "a fourth window");
        await fourth.OpenSavedAsync("c");  // wait connected
        await AppDriver.WaitAsync(() => fourth.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c connects in the fourth window");
        (_, _, string[] items) = await TabMenuAsync(app);
        Assert.AreEqual("Exit", items[^1], "Exit is the tab menu's last item");
        AppDriver.Click(await app.WaitMenuItemAsync("Exit", Short));
        Assert.AreEqual("2 sessions open · close all?", await app.WaitConfirmAsync(step: "Exit"), "Exit asks once, counting every window's tabs");
        Assert.IsFalse(fourth.IsShown("ConfirmText"), "the other window asks nothing");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, Short, "Exit closes every window and the app");
    }

    [TestMethod]
    public async Task Closing_the_only_window_saves_its_place_and_tabs()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, false), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");  // a menu opened while a connects can lose its item
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        double scale = app.Scale();
        Rect work = app.WorkArea();
        app.Place(new Rect(work.Left + (140 * scale), work.Top + (120 * scale), 1000 * scale, 600 * scale));
        app.PostClose();
        _ = await app.WaitConfirmAsync(step: "closing the only window");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, Short, "the app exits with its only window");
        Assert.IsFalse(Directory.Exists(Path.Combine(_directory, "crash")) && Directory.EnumerateFiles(Path.Combine(_directory, "crash")).Any(), "the close leaves no crash report");
        WindowPlacement saved = WindowPlacement.Load(Path.Combine(_directory, "window.json"))!;
        Assert.AreEqual((work.Left / scale) + 140, saved.Left, 2, "the only window's place is saved");
        Assert.AreEqual((work.Top / scale) + 120, saved.Top, 2, "the only window's place is saved (top)");
        Assert.AreEqual("a|b", RecordedSessions(Path.Combine(_directory, "tabs.json")), "the only window's tabs are recorded");
    }

    [TestMethod]
    public async Task Settings_is_one_dialog_for_every_window()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");  // wait connected and app.PillNames()[0] == "a tab"
        await AppDriver.WaitAsync(() => app.PillNames().FirstOrDefault() == "a tab" && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        await second.OpenSavedAsync("b");  // wait connected and second.PillNames()[0] == "b tab"
        await AppDriver.WaitAsync(() => second.PillNames().FirstOrDefault() == "b tab" && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the second window");
        await app.OpenSettingsAsync();
        _ = await TabMenuAsync(second);
        AppDriver.Click(await second.WaitMenuItemAsync("Settings", Short));
        await AppDriver.WaitAsync(
            () => app.TopLevelWithId("SettingsDialog") is [var only] && AppDriver.OwnerOf(new IntPtr(only.Current.NativeWindowHandle)) == second.MainWindowHandle,
            Short, "Settings from the second window brings the one dialog to it");
        Assert.IsTrue(app.Window.Current.IsEnabled, "the first window takes input again");
        Assert.IsFalse(second.Window.Current.IsEnabled, "the second window is under the dialog");
        second.SelectCombo("TabTitleCombo", "user@name");
        second.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => second.Text("SettingsMessage") == "saved", Short, "settings saved");
        await second.EscapeAsync();
        await AppDriver.WaitAsync(() => !second.IsShown("SettingsCard"), Short, "Escape closes the moved dialog");
        await AppDriver.WaitAsync(() => app.PillNames()[0] == "sshtest@a tab", Short, "a Save reaches the first window's tabs");
        await AppDriver.WaitAsync(() => second.PillNames()[0] == "sshtest@b tab", Short, "and the second window's");

        // Shown in one window, opened at a page from the other: the moved dialog shows that page.
        await app.OpenSettingsAsync();
        Assert.IsFalse(((SelectionItemPattern)app.Get("SettingsPageCommands").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected, "precondition: Settings opens on another page");
        _ = await TabMenuAsync(second);
        ((ExpandCollapsePattern)(await second.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await second.WaitMenuItemAsync("Edit Commands…", Short));
        await AppDriver.WaitAsync(
            () => app.TopLevelWithId("SettingsDialog") is [var moved] && AppDriver.OwnerOf(new IntPtr(moved.Current.NativeWindowHandle)) == second.MainWindowHandle &&
                ((SelectionItemPattern)second.Get("SettingsPageCommands").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
            Short, "Edit Commands from the second window brings the dialog there on the Commands page");
    }

    [TestMethod]
    public async Task A_second_start_goes_to_the_window_used_last()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        await second.OpenSavedAsync("b");  // wait connected
        await AppDriver.WaitAsync(() => second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the second window");
        second.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == second.MainWindowHandle, Short, "the second window is in front");
        Assert.AreEqual(0, await app.StartSecondCopyAsync("c"), "the second copy hands over and exits");
        await AppDriver.WaitAsync(() => string.Join('|', second.PillNames()) == "b tab|c tab", Short, "the handed-over session opens in the window used last");
        Assert.AreEqual("a tab", string.Join('|', app.PillNames()), "not in the first window");
        Assert.AreEqual(2, app.AppWindowHandles().Length, "a handoff opens no window");
        app.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front");
        await AppDriver.WaitAsync(() => second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c connects in the window behind");
        await AppDriver.PauseAsync(500); // negative window: a focus taken by c's connect would show within it
        IntPtr front = AppDriver.ForegroundWindow();
        if (front != app.MainWindowHandle)
        {
            string what;
            try
            {
                AutomationElement.AutomationElementInformation info = AutomationElement.FromHandle(front).Current;
                what = $"class '{info.ClassName}' name '{info.Name}' pid {info.ProcessId} (the app's is {app.ProcessId})";
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or ArgumentException or InvalidOperationException)
            {
                what = ex.GetType().Name;
            }

            Assert.Fail($"a tab connecting in the window behind leaves the front alone: front 0x{front:X} is {what}; first 0x{app.MainWindowHandle:X}, second 0x{second.MainWindowHandle:X}");
        }
        Assert.AreEqual(0, await app.StartSecondCopyAsync("--new"), "the second copy exits");
        try
        {
            await AppDriver.WaitAsync(
                () => app.TopLevelWithId("ConnectDialog") is [var form] && AppDriver.OwnerOf(new IntPtr(form.Current.NativeWindowHandle)) == app.MainWindowHandle,
                Short, "--new opens its dialog over the window used last, now the first");
        }
        catch (TimeoutException ex)
        {
            string forms = string.Join(", ", app.TopLevelWithId("ConnectDialog").Select(form => $"0x{AppDriver.OwnerOf(new IntPtr(form.Current.NativeWindowHandle)):X}"));
            throw new TimeoutException($"{ex.Message}; dialog owners [{forms}], first 0x{app.MainWindowHandle:X}, second 0x{second.MainWindowHandle:X}, foreground 0x{AppDriver.ForegroundWindow():X}, pills '{string.Join('|', app.PillNames())}' / '{string.Join('|', second.PillNames())}'", ex);
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = false)] // bounds a frozen app, not the test's own waits
    public async Task A_live_terminal_tab_moves_to_a_second_window()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        int port = FreePort();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", forwards = $"L {port}:127.0.0.1:2222" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        Note($"app pid {app.ProcessId}");  // the process to end if this run times out
        await app.OpenSavedAsync("a");  // wait: connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        Term a = await app.ActiveTerminalAsync();
        await a.RunAsync("echo top-$((2*3)); seq 1 120; echo before-$((6*7))");
        await a.WaitForAsync("before-42");
        // a's pill menu → Duplicate Tab; wait 2 pills, connected
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a's Duplicate connects");
        Term copy = await app.ActiveTerminalAfterAsync(a.Hwnd);
        await app.OpenSavedInNewTabAsync("b");  // wait 3 pills, connected
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        int[] ports = app.LocalPortsTo(2222);

        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "Ctrl+Shift+N opens a window");
        await AppDriver.WaitAsync(() => second.IsShown("SessionDrawer"), Short, "the new window opens on its launcher");
        Assert.AreEqual(0, second.PillCount(), "the new window has no tab");
        IntPtr[] two = app.AppWindowHandles();
        _ = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("New Window", Short));
        AppDriver third = await app.WaitNewAppWindowAsync(two, "the tab menu's New Window opens a window");
        third.PostClose();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 2, Short, "an empty window closes without a question");

        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        await DragPillToAsync(app, "a tab", TitleBarPoint(secondRect, scale), () => second.PillCount() == 1, "a's pill onto the second window", dragTrace);
        Assert.IsTrue(await app.PostedMessagesTakenAsync(TimeSpan.FromSeconds(5)), "the app answers after the move");
        Assert.AreEqual("a tab", string.Join('|', second.PillNames()), "a is in the second window");
        Assert.AreEqual("a tab|b tab", string.Join('|', app.PillNames()), "the Duplicate and b stay in the first");
        Assert.IsTrue(AppDriver.IsChildOf(second.MainWindowHandle, a.Hwnd), "a's terminal window is in the second window");
        Assert.IsFalse(AppDriver.IsChildOf(app.MainWindowHandle, a.Hwnd), "and no longer in the first");
        await AppDriver.WaitAsync(
            () => app.FocusedHwnd() == a.Hwnd && AppDriver.ForegroundWindow() == second.MainWindowHandle,
            Short, "the moved tab has the keyboard, its new window in front");
        StringAssert.Contains(a.Text(), "top-6", "the scrollback above the screen came with it");
        StringAssert.Contains(a.Text(), "before-42", "the screen came with it");
        await a.RunAsync("echo after-$((7*7))");
        await a.WaitForAsync("after-49");
        StringAssert.StartsWith(second.Text("StatusLine"), "connected", "the moved tab is still connected");
        CollectionAssert.AreEquivalent(ports, app.LocalPortsTo(2222), "nothing reconnected");
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            byte[] banner = new byte[7];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.GetStream().ReadExactlyAsync(banner, timeout.Token);
            Assert.AreEqual("SSH-2.0", Encoding.ASCII.GetString(banner), "the moved tab's forward still carries");
        }

        AppDriver.Click(app.Pills()[0]);  // wait: its ItemStatus starts "on"
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the Duplicate has the keyboard");
        await copy.RunAsync("echo copy-$((5*5))");
        await copy.WaitForAsync("copy-25");  // the Duplicate left behind still works on the shared connection
        _ = await TabMenuAsync(second);
        AppDriver.Click(await second.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => app.TopLevelWithId("ConnectDialog").Length == 1, Short, "a's form opens");
        IntPtr form = new(app.TopLevelWithId("ConnectDialog")[0].Current.NativeWindowHandle);
        Assert.AreEqual(second.MainWindowHandle, AppDriver.OwnerOf(form), "the moved tab's form is owned by its new window");
        second.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.TopLevelWithId("ConnectDialog").Length == 0, Short, "the form closes");
        await DragPillToAsync(second, "a tab", AfterLastPill(app), () => app.PillCount() == 3, "a's pill back onto the first window", dragTrace);
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the window whose last tab moved away closes");
        Assert.AreEqual("a tab|b tab|a tab", string.Join('|', app.PillNames()), "a lands after b, where it was dropped");
        await a.RunAsync("echo back-$((9*9))");
        await a.WaitForAsync("back-81");
    }

    [TestMethod]
    public async Task A_question_moves_with_its_tab()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");  // wait 2 pills, connected
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        app.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == app.MainWindowHandle, Short, "the first window is in front");
        AppDriver.Click(app.Pills()[0]);  // wait: a "on"
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "a has the keyboard");
        Term a = await app.ActiveTerminalAsync();
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        Assert.AreEqual("close a?", await app.WaitConfirmAsync(step: "closing a"));
        await DragPillToAsync(app, "a tab", TitleBarPoint(secondRect, scale), () => second.PillCount() == 1, "a's pill, its question open, onto the second window", dragTrace);
        Assert.AreEqual("close a?", await second.WaitConfirmAsync(step: "the moved tab's question"), "the question moved with its tab");
        Assert.IsFalse(app.IsShown("ConfirmText"), "the first window no longer asks it");
        second.ConfirmCancel();
        await AppDriver.WaitAsync(
            () => AppDriver.ForegroundWindow() == second.MainWindowHandle && second.FocusedHwnd() == a.Hwnd,
            Short, "answered in the new window, the keyboard stays there, on the moved tab");
        await second.ChordAsync(0x57, ctrl: true, shift: true);
        Assert.AreEqual("close a?", await second.WaitConfirmAsync(step: "closing a in the new window"));
        second.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "answered in the new window: a closes, and its window with it");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays");
    }

    [TestMethod]
    public async Task A_window_under_a_dialog_takes_no_tab()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        double scale = app.Scale();
        second.BringToFront();
        await AppDriver.WaitAsync(() => AppDriver.ForegroundWindow() == second.MainWindowHandle, Short, "the second window is in front");
        _ = await TabMenuAsync(second);
        AppDriver.Click(await second.WaitMenuItemAsync("Settings", Short));
        await AppDriver.WaitAsync(() => !second.Window.Current.IsEnabled, Short, "the second window is under its Settings dialog");
        (_, Rect secondRect) = StackWindows(app, second);
        await DragPillToAsync(app, "a tab", TitleBarPoint(secondRect, scale),
            () => TraceText(dragTrace).Contains("tab drop window=2 target=modal", StringComparison.Ordinal),
            "a's pill onto the window under a dialog", dragTrace);
        Assert.AreEqual("a tab|b tab", string.Join('|', app.PillNames()), "the tab goes back to its place");
        Assert.AreEqual(0, second.PillCount(), "a window under a dialog takes no tab");
    }

    [TestMethod]
    public async Task A_pill_dropped_outside_every_window_opens_a_window_there()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        Term a = await app.ActiveTerminalAsync();
        await app.OpenSavedInNewTabAsync("b");  // wait 2 pills, connected
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "b connects");
        double scale = app.Scale();
        Rect work = app.WorkArea();
        app.Place(new Rect(work.Left, work.Top, 900 * scale, 520 * scale));
        Rect first = app.WindowRect();
        var drop = new Point(first.Right + (150 * scale), first.Top + (300 * scale));
        Assert.IsTrue(drop.X + (50 * scale) < work.Right, $"precondition: room right of the window: work {work}, window {first}");
        IntPtr[] before = app.AppWindowHandles();
        bool outline = false;
        await DragPillToAsync(app, "a tab", drop, () => app.AppWindowHandles().Length == 2, "a's pill outside every window", dragTrace,
            whileHeld: async () => outline = await SeenAsync(() => app.IsShown("TearOffOutline"), TimeSpan.FromSeconds(2)));
        AppDriver torn = await app.WaitNewAppWindowAsync(before, "the torn-off window");
        Assert.IsTrue(outline, "while held outside every window, an outline shows where the window will open");
        Assert.IsFalse(app.IsShown("TearOffOutline"), "the outline goes with the drop");
        Rect placed = torn.WindowRect();
        Rect area = AppDriver.WorkAreaAt(drop);
        Assert.IsTrue(placed.Left >= area.Left - 1 && placed.Top >= area.Top - 1 && placed.Right <= area.Right + 1 && placed.Bottom <= area.Bottom + 1, $"the new window lies inside the drop point's work area: {placed} in {area}");
        Assert.AreEqual(Math.Min(drop.X, area.Right - placed.Width), placed.Left, 2, "its left is the drop point's, shifted only as far as the work area needs");
        Assert.AreEqual(Math.Min(drop.Y, area.Bottom - placed.Height), placed.Top, 2, "its top is the drop point's, shifted only as far as the work area needs");
        Assert.AreEqual("a tab", string.Join('|', torn.PillNames()), "it holds the dropped tab");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == a.Hwnd, Short, "the torn-off tab has the keyboard");
        await a.RunAsync("echo torn-$((8*8))");
        await a.WaitForAsync("torn-64");
        _ = StackWindows(app, torn);
        await DragPillToAsync(torn, "a tab", AfterLastPill(app), () => app.PillCount() == 2, "a's pill back", dragTrace);
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the torn-off window closes when its tab leaves");
        Assert.AreEqual("b tab|a tab", string.Join('|', app.PillNames()), "a lands where it was dropped");
    }

    [TestMethod]
    public async Task A_pill_dropped_on_another_program_over_a_window_opens_a_window()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        string dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_DRAG_TRACE"] = dragTrace });
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");  // wait 2 pills, connected
        await AppDriver.WaitAsync(
            () => app.PillNames() is ["a tab", "b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short, "a and b connect");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        Point drop = TitleBarPoint(secondRect, scale);
        using (AppDriver.ForeignWindowOver(new Rect(drop.X - (120 * scale), secondRect.Top + (2 * scale), 240 * scale, 60 * scale)))
        {
            before = app.AppWindowHandles();
            await DragPillToAsync(app, "a tab", drop, () => app.AppWindowHandles().Length == 3, "a's pill onto another program in front of the second window", dragTrace);
        }

        AppDriver torn = await app.WaitNewAppWindowAsync(before, "the torn-off window");
        Assert.AreEqual("a tab", string.Join('|', torn.PillNames()), "the drop opens a window holding the tab");
        Assert.AreEqual(0, second.PillCount(), "the window behind the other program takes nothing");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays");
    }

    [TestMethod]
    public async Task An_unused_first_window_in_the_record_is_not_restored()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        // A stale window.json from a maximised run: the record's placement wins, maximised or not.
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, true) { ImportOffered = true }, Path.Combine(_directory, "window.json"));
        File.WriteAllText(Path.Combine(_directory, "tabs.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            tabs = new object[] { new { session = "gone" } },
            windows = new object[]
            {
                new { left = 40, top = 40, width = 1000, height = 560, tabs = new object[] { new { session = "gone" } } },
                new { left = 160, top = 60, width = 1000, height = 560, tabs = new object[] { new { session = "b" } } },
            },
            active = 1,
        }));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.PillNames() is ["b tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second record's tab opens in the first window");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the connect: no second window follows
        Assert.AreEqual(1, app.AppWindowHandles().Length, "the record's unused first window opens no window");
        Assert.AreEqual("Maximize", app.Find("MaximizeButton")!.Current.Name, "the record's normal state wins over a stale maximised window.json");
        double scale = app.Scale();
        Rect placed = app.WindowRect();
        Assert.AreEqual(160 * scale, placed.Left, 2, "at the record's left");
        Assert.AreEqual(60 * scale, placed.Top, 2, "at the record's top");
    }

    [TestMethod]
    public async Task A_window_with_a_notice_stays_when_its_last_tab_closes()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "terminalFontSize": 99 }""");
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the settings notice");
        string notice = app.Text("ConfirmText");
        await app.OpenSavedAsync("a");  // wait connected
        await AppDriver.WaitAsync(() => app.PillNames() is ["a tab"] && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects under the notice");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        _ = await app.WaitNewAppWindowAsync(before, "a second window");
        app.BringToFront();
        await app.ClosePillAsync(0);
        Assert.AreEqual("close a?", await app.WaitConfirmAsync(step: "closing a"));
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("ConfirmText") && app.Text("ConfirmText") == notice, Short, "the notice comes back once the tab is closed");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the notice: the window does not close
        Assert.AreEqual(2, app.AppWindowHandles().Length, "a window still asking keeps its notice instead of closing empty");
        Assert.AreEqual(notice, app.Text("ConfirmText"), "the notice is still there to answer");
    }

    [TestMethod]
    public async Task Every_window_comes_back_at_the_next_start()
    {
        Assert.IsTrue(SystemParameters.WorkArea.Width >= 1180 && SystemParameters.WorkArea.Height >= 640, $"precondition: room for the recorded window: {SystemParameters.WorkArea}");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, false) { ImportOffered = true }, Path.Combine(_directory, "window.json"));
        File.WriteAllText(Path.Combine(_directory, "tabs.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            tabs = new object[] { new { session = "a" } },
            windows = new object[]
            {
                new { tabs = new object[] { new { session = "a" } } },
                new { left = 160, top = 60, width = 1000, height = 560, tabs = new object[] { new { session = "b" }, new { session = "a", duplicate = true } } },
            },
            active = 1,
        }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 2, Short, "both recorded windows open");
            AppDriver second = app.InWindow(app.AppWindowHandles()[1]);
            await AppDriver.WaitAsync(() => string.Join('|', second.PillNames()) == "b tab|a tab", Short, "the second window's tabs, the Duplicate after b");
            Assert.AreEqual("a tab", string.Join('|', app.PillNames()), "the first window's tab");
            double scale = second.Scale();
            Rect placed = second.WindowRect();
            Assert.AreEqual(160 * scale, placed.Left, 2, "the second window's left");
            Assert.AreEqual(60 * scale, placed.Top, 2, "the second window's top");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
            string trace = TraceText(app.KeyTracePath);
            int built = trace.IndexOf("startup phase=restore-built ", StringComparison.Ordinal);
            int connects = trace.IndexOf("startup phase=restore-connects ", StringComparison.Ordinal);
            Assert.IsTrue(built >= 0 && connects > built, $"every window is built before the first connect starts (PLAN.md 7.2): built at {built}, connects at {connects}");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(second.Pills()[index]);
                await AppDriver.WaitAsync(
                    () => second.Pills()[index].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short, $"the second window's tab {index} connects");
            }

            Assert.AreEqual(2, app.LocalPortsTo(2222).Length, "a Duplicate shares its original's connection across windows");
            _ = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Exit", Short));
            _ = await app.WaitConfirmAsync(step: "Exit");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "Exit closes the app");
        }

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "tabs.json"))))
        {
            JsonElement root = document.RootElement;
            JsonElement windows = root.GetProperty("windows");
            Assert.AreEqual(2, windows.GetArrayLength(), "Exit records every window, once");
            Assert.AreEqual("b|a*", Sessions(windows[1].GetProperty("tabs")), "the second window's tabs");
            Assert.AreEqual("a", Sessions(root.GetProperty("tabs")), "the version 2 fields hold the first window's");
            Assert.AreEqual(160, windows[1].GetProperty("left").GetDouble(), 2, "the second window's place");
        }

        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = false }));
        string crashDirectory = Path.Combine(_directory, "crash");
        Directory.CreateDirectory(crashDirectory);
        string report = Path.Combine(crashDirectory, "crash-20261217-101500.txt");
        File.WriteAllText(report, "any text");
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            StringAssert.Contains(app.Text("ConfirmText"), "3 tabs were open", "the notice counts every window's tabs");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 2, Short, "Reopen brings back every window");
            AppDriver second = app.InWindow(app.AppWindowHandles()[1]);
            await AppDriver.WaitAsync(() => string.Join('|', second.PillNames()) == "b tab|a tab", Short, "with its tabs");
            Assert.IsFalse(second.IsShown("ConfirmText"), "the restored window shows no notice of its own");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(second.Pills()[index]);
                await AppDriver.WaitAsync(
                    () => second.Pills()[index].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal) && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short, $"the reopened tab {index} connects, so closing its window asks");
            }

            // Closing one window leaves the others' state alone.
            WindowPlacement kept = WindowPlacement.Load(Path.Combine(_directory, "window.json"))!;
            second.PostClose();
            _ = await second.WaitConfirmAsync(step: "closing the second window");
            second.ConfirmYes();
            await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the second window closes");
            await AppDriver.WaitAsync(
                () => RecordedWindows(Path.Combine(_directory, "tabs.json")) == "a",
                Short, "the record keeps the other window, and only it");
            WindowPlacement after = WindowPlacement.Load(Path.Combine(_directory, "window.json"))!;
            Assert.AreEqual((kept.Left, kept.Top, kept.CrashNoticed, kept.ImportOffered), (after.Left, after.Top, after.CrashNoticed, after.ImportOffered), "closing a window that is not the last leaves window.json alone");
            Assert.IsTrue(after.ImportOffered, "the app flags written before are kept");

            // Logoff with two windows records both.
            IntPtr[] before = app.AppWindowHandles();
            await app.ChordAsync(0x4E, ctrl: true, shift: true);
            AppDriver again = await app.WaitNewAppWindowAsync(before, "a new second window");
            await again.OpenSavedAsync("b");  // wait connected
            await AppDriver.WaitAsync(() => again.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the new second window");
            await app.EndWindowsSessionAsync();
        }

        Assert.AreEqual("a/b", RecordedWindows(Path.Combine(_directory, "tabs.json")), "logoff records every window, once");
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = false)] // bounds a frozen app, not the test's own waits
    public async Task A_live_rdp_tab_moves_to_a_second_window()
    {
        if (AppDriver.DesktopIsLocked()) { Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)"); }
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "xrdp", folder = string.Empty, host = FixtureHost.Address, port = 3390, user = "sshtest", auth = "password", protocol = "rdp", rdp = new { } },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string rdpTrace = Path.Combine(_directory, "rdp-trace.txt"), dragTrace = Path.Combine(_directory, "drag-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = rdpTrace, ["SSH_DRAG_TRACE"] = dragTrace });
        Note($"app pid {app.ProcessId}");  // the process to end if this run times out
        await app.OpenSavedAsync("b");  // wait connected
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        await app.OpenSavedInNewTabAsync("xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        (int w0, int h0, _) = await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30));
        if (app.IsShown("ConfirmText") && app.Text("ConfirmText").Contains("clipboard shared", StringComparison.Ordinal))
        {
            app.ConfirmYes();
        }

        string rdpPill = app.Pills()[1].Current.Name;
        IntPtr[] before = app.AppWindowHandles();
        _ = await TabMenuAsync(app);   // not the key: the remote desktop has the keyboard
        AppDriver.Click(await app.WaitMenuItemAsync("New Window", Short));
        AppDriver second = await app.WaitNewAppWindowAsync(before, "New Window");
        double scale = app.Scale();
        (_, Rect secondRect) = StackWindows(app, second);
        (int w1, int h1, _) = await WaitForRdpSizeAsync(app, (w0, h0), TimeSpan.FromSeconds(30));
        app.BringToFront();
        await AppDriver.WaitAsync(() => WindowsRdpTests.FocusedClass(app) == "IHWindowClass", Short, "precondition: the remote desktop has the keyboard before the move");

        // the input probe at (41, 37) and the repaint probe with 00C000, in the first window
        IntPtr input = WindowsRdpTests.FindChild(app.MainWindowHandle, "IHWindowClass");
        Assert.AreNotEqual(IntPtr.Zero, input, "precondition: the remote desktop's input window is there");
        _ = GetClientRect(input, out FullScreenRect inputClient);
        double k = w1 / (double)(inputClient.Right - inputClient.Left);
        AppDriver.PostMove(input, 41, 37);
        await AppDriver.WaitAsync(
            () =>
            {
                (int x, int y) = RemotePointer();
                return Math.Abs(x - (41 * k)) <= 3 && Math.Abs(y - (37 * k)) <= 3;
            },
            TimeSpan.FromSeconds(10),
            "precondition: a posted move reaches the remote pointer before the move");
        PaintRemote("00C000");
        await AppDriver.WaitAsync(
            () => PixelsNear(app, "00C000") >= 500,
            TimeSpan.FromSeconds(10),
            "precondition: the remote desktop repaints before the move");

        await DragPillToAsync(app, rdpPill, TitleBarPoint(secondRect, scale), () => second.PillCount() == 1, "the rdp pill onto the second window", dragTrace);
        Assert.IsTrue(await app.PostedMessagesTakenAsync(TimeSpan.FromSeconds(5)), "the app answers after the move");
        Assert.AreEqual("b tab", string.Join('|', app.PillNames()), "b stays in the first window");
        Rect work = app.WorkArea();
        second.Place(new Rect(work.Left, work.Top, secondRect.Width, secondRect.Height));
        second.BringToFront();
        (int w2, int h2, string remote) = await WaitForRdpSizeAsync(second, (w1, h1), TimeSpan.FromSeconds(30));
        Assert.AreEqual($"{w2}x{h2}", remote, "the server's display follows the moved tab");
        await AppDriver.WaitAsync(
            () => WindowsRdpTests.FocusedClass(second) == "IHWindowClass" && AppDriver.IsChildOf(second.MainWindowHandle, second.FocusedHwnd()),
            Short, "the moved remote desktop has the keyboard, inside its new window");

        // the input probe at (137, 91) in the second window
        IntPtr movedInput = WindowsRdpTests.FindChild(second.MainWindowHandle, "IHWindowClass");
        Assert.AreNotEqual(IntPtr.Zero, movedInput, "the moved remote desktop's input window is there");
        _ = GetClientRect(movedInput, out FullScreenRect movedClient);
        double movedK = w2 / (double)(movedClient.Right - movedClient.Left);
        AppDriver.PostMove(movedInput, 137, 91);
        await AppDriver.WaitAsync(
            () =>
            {
                (int x, int y) = RemotePointer();
                return Math.Abs(x - (137 * movedK)) <= 3 && Math.Abs(y - (91 * movedK)) <= 3;
            },
            TimeSpan.FromSeconds(10),
            "a posted move reaches the remote pointer after the move");

        // the repaint probe with 0000C0 in the second window
        PaintRemote("0000C0");
        await AppDriver.WaitAsync(
            () => PixelsNear(second, "0000C0") >= 500,
            TimeSpan.FromSeconds(10),
            "the moved remote desktop repaints");

        string title = second.PillTitle(0);
        await second.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await second.WaitConfirmAsync());
        second.ConfirmYes();
        await AppDriver.WaitAsync(() => app.AppWindowHandles().Length == 1, Short, "the moved rdp tab closes within the close wait, and its window with it");
        Assert.IsTrue(await app.PostedMessagesTakenAsync(TimeSpan.FromSeconds(5)), "the app answers after the close");
        Assert.IsFalse(app.HasExited, "the app is still up");
    }

    /// <summary>
    /// An RDP tab that ends in a group without the keyboard leaves the keyboard
    /// where it is (D17: its Reconnect took it); its Reconnect gets the keyboard
    /// when its group does.
    /// </summary>
    [TestMethod]
    public async Task An_ended_background_rdp_tab_leaves_the_keyboard_alone()
    {
        await using var relay = new TcpRelay(2222, holdUpstream: true);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        string key = JsonSerializer.Serialize(Out("client_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "a", "folder": "", "host": {{JsonSerializer.Serialize(FixtureHost.Address)}}, "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{key}}, "terminal": "xterm-256color" },
              { "name": "b", "folder": "", "host": {{JsonSerializer.Serialize(FixtureHost.Address)}}, "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{key}}, "terminal": "xterm-256color" },
              { "name": "hop-held", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": "sshtest",
                "auth": "key", "keyPath": {{key}}, "terminal": "xterm-256color" },
              { "name": "rdp-held", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "hop-held", "rdp": {} } ] }
            """);

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a opens");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b opens");
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "b in a group of its own");
        await app.OpenSavedInNewTabAsync("rdp-held");
        await AppDriver.WaitAsync(() => relay.Accepted == 1, Short, "the rdp tab's jump host connection");
        await app.ChordAsync(0x25, ctrl: true, alt: true);
        await WaitChordAsync(app, () => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "group 1 takes the keyboard");

        Assert.IsFalse(app.IsShown("RdpEndedReconnect"), "precondition: the rdp tab is still connecting when group 1 takes the keyboard");
        relay.Drop();
        await AppDriver.WaitAsync(() => app.IsShown("RdpEndedReconnect"), Short, "the background rdp tab ends with its card");
        // Focus() runs in the same dispatcher operation that shows the card, so no wait is needed for a steal.
        Assert.IsFalse(app.Get("RdpEndedReconnect").Current.HasKeyboardFocus, "the ended background tab's Reconnect does not take the keyboard");
        Assert.IsTrue(app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "a keeps the keyboard");
        await app.ChordAsync(0x27, ctrl: true, alt: true);
        await app.WaitFocusAsync("RdpEndedReconnect", "the ended tab's Reconnect takes the keyboard when its group does");
    }

    [TestMethod]
    public async Task A_background_tab_shows_new_output()
    {
        string bellTrace = Path.Combine(_directory, "bell.trace");
        // A window with room to grow: the default size already fills a 1280x752
        // desktop (the build laptop), and maximizing gained nothing (gate 685).
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 600, false), Path.Combine(_directory, "window.json"));
        (AppDriver app, Term first) = await ConnectedAsync(new Dictionary<string, string> { ["SSH_BELL_TRACE"] = bellTrace });
        await using (app)
        {
            app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        StringAssert.StartsWith(await app.ConnectAsync(Modern, password: Password), "connected");
            Term second = await app.ActiveTerminalAsync();

            // B is active; A is connected and quiet, so it shows a green check.
            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus == "off",
                Short,
                "the quiet background tab");
            Assert.IsTrue(HasActivityMark(app.Pills()[0]), "the quiet tab shows its mark");
            (bool quietGreen, bool quietBlue, int checkWidth, _) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Green || m.Blue, "the quiet mark is painted");
            Assert.IsTrue(quietGreen, "the quiet tab's mark is green");
            Assert.IsFalse(quietBlue, "the quiet tab's mark is not blue");
            Assert.IsTrue(checkWidth >= 4, $"the checkmark is {checkWidth} px wide");

            // A prints after a delay while B is the active tab.
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            // 1.5 s covers the switch to B; a print before it fails the wait
            // below instead of passing it (the 2026-12-14 slow-test findings, D).
            await first.RunAsync("PS1='$ '; sleep 1.5; echo done-42");
            await first.WaitForAsync("sleep 1.5; echo done-42");
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);

            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus == "off · new output",
                TimeSpan.FromSeconds(10),
                "the background tab's new output");
            Assert.AreEqual("on", app.Pills()[1].Current.ItemStatus, "the active tab is on");
            Assert.IsTrue(HasActivityMark(app.Pills()[0]), "the background tab shows its mark");
            (bool newGreen, bool newBlue, _, int bangWidth) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Blue, "the new-output mark is painted");
            Assert.IsTrue(newBlue, "the new-output mark is blue");
            Assert.IsFalse(newGreen, "the new-output mark is not green");
            Assert.IsTrue(bangWidth + 2 < checkWidth, $"the exclamation point is {bangWidth} px wide, the checkmark {checkWidth} px");

            // Looking at it clears the mark.
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus == "on",
                Short,
                "the mark to clear on activation");
            Assert.AreEqual("off", app.Pills()[1].Current.ItemStatus, "B is only off, not new output");
            (bool clearedGreen, bool clearedBlue, _, _) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Green, "the cleared mark is painted");
            Assert.IsTrue(clearedGreen && !clearedBlue, "the mark is a green check again");

            // A full-screen program redraws the alternate screen; that is not
            // output to read on the normal screen, however long it runs. htop
            // (unlike this top) really holds the alternate screen.
            await first.RunAsync("htop -d 5");
            await first.WaitForAsync("Tasks");
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);
            await AppDriver.PauseAsync((int)TimeSpan.FromSeconds(2).TotalMilliseconds); // negative window: 1.5-2 s still covers several redraws (vetting L-3)
            Assert.AreEqual("off", app.Pills()[0].Current.ItemStatus, "htop's redraws are not activity");

            // A bell on the alternate screen (htop is still up in A) while B is
            // active marks A's pill, and does not flash a tab that is not shown.
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await first.TypeAsync("q"); // htop ends
            // As above: a bell before B is active would fail the wait, not pass it.
            await first.RunAsync("tput smcup; sleep 1.5; printf '\\a'; sleep 20; tput rmcup");
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "off · bell", TimeSpan.FromSeconds(10), "a bell on the alternate screen marks the background tab");
            Assert.IsTrue(app.Pills()[0].FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabBellMark")) is { Current.IsOffscreen: false }, "the bell mark shows");
            StringAssert.Contains(File.ReadAllText(bellTrace), " · mark", "the trace has the mark");
            Assert.IsFalse(File.ReadAllText(bellTrace).Contains(" · flash", StringComparison.Ordinal), "a background tab does not flash");

            // Maximized, the terminal is over 75 % of the screen's area, where a
            // WPF popup stops: the flash must still cover all of it, and go.
            Rect normal = second.Element.Current.BoundingRectangle;
            app.Invoke("MaximizeButton");
            await AppDriver.WaitAsync(
                () => second.Element.Current.BoundingRectangle.Height > normal.Height + 100,
                Short,
                "the maximized terminal");
            Rect terminal = second.Element.Current.BoundingRectangle;
            using (var watching = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                Task<(Rect Flash, TimeSpan Shown)> flashWatch = Task.Run(() => WatchFlash(app, terminal, watching.Token));
                await second.RunAsync("printf '\\a'");
                await AppDriver.WaitAsync(() => File.ReadAllText(bellTrace).Contains(" · flash", StringComparison.Ordinal), Short, "the active tab flashes (the default)");
                (Rect flash, TimeSpan shown) = await flashWatch;
                Assert.IsFalse(flash.IsEmpty, "the flash shows over the terminal");
                Assert.IsTrue(
                    flash.Left <= terminal.Left + 2 && flash.Top <= terminal.Top + 2 &&
                    flash.Right >= terminal.Right - 2 && flash.Bottom >= terminal.Bottom - 2,
                    $"the flash covers the terminal: flash {flash}, terminal {terminal}");
                Assert.IsTrue(shown < TimeSpan.FromSeconds(1), $"the flash goes within a second; it stayed {shown.TotalMilliseconds:0} ms");
            }

            app.Invoke("MaximizeButton");
            await AppDriver.WaitAsync(
                () => second.Element.Current.BoundingRectangle.Height < terminal.Height - 100,
                Short,
                "the restored window");
            Assert.IsFalse(File.ReadAllText(bellTrace).Contains(" · beep", StringComparison.Ordinal), "flash is silent");

            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "looking clears the bell");
            await first.CtrlAsync('c'); // end the tput sequence's sleep before typing at the prompt

            // The tone and its length are settings; Play sounds the typed values.
            await app.OpenSettingsAsync();
            app.SelectCombo("BellCombo", "beep");
            app.SetValue("BellToneField", "440");
            app.SetValue("BellLengthField", "300");
            app.Invoke("PlayBellToneButton");
            await AppDriver.WaitAsync(
                () => File.Exists(bellTrace) && File.ReadAllText(bellTrace).Contains("bell settings · play 440 Hz 300 ms", StringComparison.Ordinal),
                Short,
                "Play sounds the typed values");
            app.Invoke("OkSettingsButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
            {
                Assert.AreEqual(440, document.RootElement.GetProperty("bellToneHertz").GetInt32(), "the tone's pitch is saved");
                Assert.AreEqual(300, document.RootElement.GetProperty("bellToneMilliseconds").GetInt32(), "the tone's length is saved");
                Assert.AreEqual("beep", document.RootElement.GetProperty("bell").GetString(), "the bell is beep");
            }

            await first.RunAsync("printf '\\a'");
            await AppDriver.WaitAsync(
                () => File.ReadAllText(bellTrace).Contains(" · beep 440 Hz 300 ms", StringComparison.Ordinal),
                Short,
                "a bell sounds the saved tone");

            // + opens the dialog; no unconnected tab is made.
            app.Invoke("NewTabButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the new-connection dialog");
            Assert.AreEqual(2, app.Pills().Length, "no third tab before Connect");
            app.Invoke("CancelDialogButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");

            // Tab groups (PLAN.md 7): a tab that is shown, without the
            // keyboard, is being looked at, so output that lands while it is
            // shown raises no mark. B prints on a delay; A moves to a group of
            // its own, which leaves B as group 1's front and shown.
            AppDriver.Click(app.Pills()[1]);
            await WaitActiveAsync(app, second);
            // The typed line does not contain the marker, so the wait for the
            // line cannot pass on the command itself (vetting L-1).
            await second.RunAsync("sleep 3; printf 'shown-%s\\n' out");
            AppDriver.Click(app.Pills()[0]);
            await WaitActiveAsync(app, first);
            await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
            await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "A's group of its own");
            await AppDriver.WaitAsync(
                () => app.Pills()[0].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal) &&
                      app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                Short,
                "B shown beside the keyboard's group");
            // The delayed output lands while B is shown but not front: wait for
            // it in B's own readable buffer, then the mark must still be quiet
            // (vetting L-1: a wait, not a fixed pause).
            await second.WaitForAsync("shown-out", Short);
            (bool shownGreen, bool shownBlue, _, _) = await PixelsAsync(() => MarkColours(app, app.Pills()[0]), m => m.Green || m.Blue, "the shown tab's mark is painted");
            Assert.IsTrue(shownGreen, "the shown tab's mark is the quiet checkmark");
            Assert.IsFalse(shownBlue, "a shown tab takes no new-output mark");
            Assert.IsFalse(
                app.Pills()[0].Current.ItemStatus.Contains("new output", StringComparison.Ordinal),
                $"a shown tab's status has no new output ({string.Join(" | ", app.Pills().Select(p => p.Current.Name + "=" + p.Current.ItemStatus))})");

            // The output did arrive while it was shown: its terminal has it.
            await app.ChordAsync(0x25, ctrl: true, alt: true);
            await WaitChordAsync(app, () => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "B takes the keyboard");
            Term shownAgain = await app.ActiveTerminalAsync();
            await shownAgain.WaitForAsync("shown-out");
        }
    }

    /// <summary>
    /// WPF's Clipboard is STA-only. The test host can be MTA, so every touch
    /// goes through a short-lived STA thread.
    /// </summary>
    private static T OnSta<T>(Func<T> action)
    {
        AwaitPendingRestore();
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        // A background thread and a bound: a clipboard owner that does not
        // answer must fail the test, not wedge the run or keep the process
        // alive (vetting M-21's principle; a locked session's clipboard chain
        // can stall).
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(15)))
        {
            throw new InvalidOperationException("the clipboard operation did not finish in 15 s");
        }

        if (error is not null)
        {
            throw new InvalidOperationException("clipboard operation failed", error);
        }

        return result;
    }

    /// <summary>
    /// The class-level restore is best effort: a clipboard that will not answer
    /// must not fail a test that never touched it. A restore that does not
    /// finish in 5 s is cancelled: it does not write if it has not begun, and
    /// one already inside the clipboard call cannot be stopped, so every later
    /// clipboard call waits for it first (<see cref="AwaitPendingRestore"/>)
    /// and it can never land on a later test's copy or sentinel (vetting L-18).
    /// </summary>
    private static void TryRestoreClipboard(DataObject? saved)
    {
        try
        {
            AwaitPendingRestore();
        }
        catch (InvalidOperationException)
        {
            return; // an earlier restore still holds the clipboard: this one is skipped
        }

        int cancelled = 0;
        var thread = new Thread(() =>
        {
            try
            {
                if (Volatile.Read(ref cancelled) != 0)
                {
                    return;
                }

                if (saved is null || saved.GetFormats().Length == 0)
                {
                    Clipboard.Clear();
                }
                else
                {
                    Clipboard.SetDataObject(saved, copy: true);
                }
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ThreadStateException)
            {
                // The clipboard stayed with its owner.
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5)))
        {
            Volatile.Write(ref cancelled, 1);
            lock (ClipboardGate)
            {
                _pendingRestore = thread;
            }
        }
    }

    private static readonly object ClipboardGate = new();

    /// <summary>A class-level restore that had not finished when its test ended.</summary>
    private static Thread? _pendingRestore;

    /// <summary>
    /// Waits for a cancelled restore that was already inside its clipboard call,
    /// so it ends before any later clipboard read or write; one that never ends
    /// fails the clipboard call that waited for it, naming it.
    /// </summary>
    private static void AwaitPendingRestore()
    {
        Thread? pending;
        lock (ClipboardGate)
        {
            pending = _pendingRestore;
        }

        if (pending is null)
        {
            return;
        }

        if (!pending.Join(TimeSpan.FromSeconds(15)))
        {
            throw new InvalidOperationException("an earlier test's clipboard restore is still inside the clipboard after 20 s");
        }

        lock (ClipboardGate)
        {
            if (ReferenceEquals(_pendingRestore, pending))
            {
                _pendingRestore = null;
            }
        }
    }

    private static string? ClipboardText()
    {
        try
        {
            return OnSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            // Another process owns the clipboard for a moment.
            return null;
        }
    }

    private static void SetClipboardText(string text) =>
        _ = OnSta(() =>
        {
            Clipboard.SetText(text);
            return 0;
        });

    /// <summary>
    /// A copy of every format on the clipboard (text, images, files, …), so
    /// the test can put back whatever the user had, not only text.
    /// </summary>
    private static DataObject? SnapshotClipboard() => OnSta<DataObject?>(() =>
    {
        IDataObject? data = Clipboard.GetDataObject();
        if (data is null)
        {
            return null;
        }

        var copy = new DataObject();
        foreach (string format in data.GetFormats(autoConvert: false))
        {
            try
            {
                if (data.GetData(format, autoConvert: false) is { } value)
                {
                    copy.SetData(format, value, autoConvert: false);
                }
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
                // A format the owner renders lazily and cannot hand over now.
            }
        }

        return copy;
    });

    private static void RestoreClipboard(DataObject? saved) =>
        _ = OnSta(() =>
        {
            if (saved is null || saved.GetFormats().Length == 0)
            {
                Clipboard.Clear();
            }
            else
            {
                Clipboard.SetDataObject(saved, copy: true);
            }

            return 0;
        });

    [TestMethod]
    public async Task Input_scrolls_back_to_the_bottom_unless_turned_off()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            await page.RunAsync("seq 1 3000; printf 'end-of-%s' output");
            await page.WaitForAsync("end-of-output");
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            await AppDriver.WaitAsync(
                () => app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal),
                Short,
                "the view is scrolled back");
            await page.WheelAsync(up: false, ctrl: false);
            Assert.IsTrue(
                app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal),
                "one notch down is still scrolled back");

            SetClipboardText("pasted-$((6*7))");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => app.Get("ScrollSeam").Current.HelpText == "terminal"); // Ctrl+Shift+V
            await AppDriver.WaitAsync(
                () => app.Get("ScrollSeam").Current.HelpText == "terminal",
                Short,
                "the keyboard paste jumps to the bottom");
            await page.CtrlAsync('U');

            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            await app.ChordAsync(
                0x2D,
                shift: true,
                until: () => app.Get("ScrollSeam").Current.HelpText == "terminal"); // Shift+Insert
            await AppDriver.WaitAsync(
                () => app.Get("ScrollSeam").Current.HelpText == "terminal",
                Short,
                "Shift+Insert jumps to the bottom");
            await page.CtrlAsync('U');

            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            string scrolled = app.Get("ScrollSeam").Current.HelpText;
            await app.ChordAsync(0x43, ctrl: true, shift: true, until: () => true); // Ctrl+Shift+C
            await app.ChordAsync(0x10, shift: true, until: () => true); // Shift alone
            Assert.AreEqual(scrolled, app.Get("ScrollSeam").Current.HelpText, "copy and Shift do not move the view");

            await app.OpenSettingsAsync();
            Toggle(app, "ScrollToBottomOnInputCheck");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the setting off");
            await app.EscapeAsync();
            await page.CtrlAsync('U');
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            SetClipboardText("kept-scroll-$((4*4))");
            await AppDriver.WaitAsync(
                () => ClipboardText() == "kept-scroll-$((4*4))",
                Short,
                "the paste payload");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => page.Text().Contains("kept-scroll-$((4*4))", StringComparison.Ordinal));
            await AppDriver.PauseAsync(300); // negative window: a paste must not move the view in this time
            Assert.IsTrue(app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal), "off: a paste keeps the view");
            await page.CtrlAsync('U');
            await page.TypeAsync("x");
            await AppDriver.PauseAsync(300); // negative window: typing must not move the view in this time
            Assert.IsTrue(app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal), "off: typing keeps the view");

            await app.OpenSettingsAsync();
            Toggle(app, "ScrollToBottomOnInputCheck");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the setting back on");
            await app.EscapeAsync();

            // The terminal's answers to the app (a cursor-position reply to
            // \e[6n) are not input: they must not pull a scrolled-back view down.
            string Seam() => app.Get("ScrollSeam").Current.HelpText;
            // A marker of its own: the host already printed `3000` above, so a
            // wait for it would be true before this command's output arrives.
            // The sleep 2 lets the view be scrolled back before the first query;
            // a pull-down by any reply stays, so the queries need no gap between
            // them (0.2 s each was 3 s; the 2026-12-14 slow-test findings, B).
            await page.RunAsync(
                "seq 1 3000; echo cpr-marker-$((3*4)); sleep 2; n=0; for i in $(seq 1 15); do printf '\\e[6n'; if IFS= read -rsd R -t 2 r; then n=$((n+1)); fi; done; echo replies-$n");
            await page.WaitForAsync("cpr-marker-12");
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            try
            {
                await AppDriver.WaitAsync(() => Seam().Contains("scrolled back", StringComparison.Ordinal), Short, "scrolled back");
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(
                    $"{ex.Message}; seam={Seam()}; wheel presses:\n{TraceTail(app.TracePath(".press.txt"), 10, "msg=0x020A")}",
                    ex);
            }

            await page.WaitForAsync("replies-15", TimeSpan.FromSeconds(15));
            Assert.IsTrue(Seam().Contains("scrolled back", StringComparison.Ordinal), "a cursor-position report pulled the view down");

            await page.KeyAsync(0x58, 0x2D);
            await AppDriver.WaitAsync(() => Seam() == "terminal", Short, "a typed key snaps");
            await page.CtrlAsync('u');

            // A paste in the alternate screen is harmless: it closes nothing.
            await page.RunAsync("printf '\\e[?1049h'");
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            SetClipboardText("alt-paste-$((3*3))");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => page.Text().Contains("alt-paste-$((3*3))", StringComparison.Ordinal));
            await AppDriver.PauseAsync(300);
            await page.RunAsync("printf '\\e[?1049l'");
            StringAssert.StartsWith(app.Text("StatusLine"), "connected", "a paste in the alternate screen closes nothing");
            Assert.IsTrue(app.Get("ScrollSeam").Current.HelpText.StartsWith("terminal", StringComparison.Ordinal));
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Clicking_a_tab_shows_its_terminal()
    {
        (AppDriver app, Term first) = await ConnectedAsync();
        await using (app)
        {
            await first.RunAsync("echo tab-one");
            await first.WaitForAsync("tab-one");

            app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
            Term second = await app.ActiveTerminalAsync();
            Assert.AreNotEqual(first.Hwnd, second.Hwnd);

            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first pill is selected");
            Term shown = await app.ActiveTerminalAsync();
            Assert.AreEqual(first.Hwnd, shown.Hwnd, "the first tab's terminal");
            StringAssert.Contains(shown.Text(), "tab-one");

            AppDriver.Click(app.Pills()[1]);
            await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus == "on", Short, "the second pill is selected");
            Assert.AreEqual(second.Hwnd, (await app.ActiveTerminalAsync()).Hwnd, "the second tab's terminal");
        }
    }

    [TestMethod]
    public async Task The_scrollback_follows_the_setting()
    {
        (AppDriver app, Term oldTab) = await ConnectedAsync();
        await using (app)
        {
            await oldTab.RunAsync("seq 1 6000; echo old-end");
            await oldTab.WaitForAsync("old-end");
            await app.OpenSettingsAsync();
            app.SetValue("ScrollbackLinesField", "2000");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the scrollback setting");
            await app.EscapeAsync();

            app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
            Term newTab = await app.ActiveTerminalAsync();
            await newTab.RunAsync("seq 1 6000; echo new-end");
            await newTab.WaitForAsync("new-end");

            Assert.AreNotEqual(oldTab.Hwnd, newTab.Hwnd, "each tab has its own terminal");
            int rows = Grid(app).Rows;
            int newOldest = OldestNumber(newTab.Text());
            Assert.IsTrue(
                Math.Abs(newOldest - (4003 - rows)) <= 3,
                $"new tab oldest {newOldest}, expected {4003 - rows} ± 3");

            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first pill is selected");
            Term shown = await app.ActiveTerminalAsync();
            Assert.AreEqual(oldTab.Hwnd, shown.Hwnd, "the first tab is shown");
            Assert.AreEqual(1, OldestNumber(shown.Text()), "the tab opened before the change keeps 10,000");
            Assert.AreNotEqual(newTab.Text(), shown.Text(), "two tabs, two buffers");

            await app.OpenSettingsAsync();
            app.SetValue("ScrollbackLinesField", "10000");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the setting restored");
        }
    }

    [TestMethod]
    public async Task A_card_opened_after_a_terminal_double_click_stays_open()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            await page.RunAsync("clear; printf 'alpha beta-gamma delta\\n'");
            await page.WaitForAsync("alpha beta-gamma delta");
            (double x, double y) = page.CellCenter("beta-gamma", 5);
            // The windows below are anchored on the double-click's own copy:
            // once it is on the clipboard the app has taken the double-click's
            // messages. Nothing is written to the clipboard while that copy is
            // pending (nightly 519); the class's cleanup gives the user's
            // clipboard back (vetting L-18/L-19).
            const string sentinel = "ssh-copy-sentinel";
            SetClipboardText(sentinel);
            // The second press and release are posted together: their
            // messages can still be queued when the card opens.
            await page.DoubleClickAsync(x, y, quick: true);
            await OpenForwardsCardAsync(app);
            _ = await WaitCopiedAsync(sentinel, "the double-click to copy");
            await AppDriver.PauseAsync(500); // negative window, anchored on the copy
            Assert.IsTrue(
                app.IsShown("ForwardsCard"),
                $"the card closed after a terminal double-click; last overlay close: {app.LastOverlayCloseReason()}");

            // A press made after it opened is not queued: it still light-dismisses
            // the card, as a user's click must.
            await page.ClickAsync(x, y);
            await AppDriver.WaitAsync(() => !app.IsShown("ForwardsCard"), Short, "the card to close on a press in the terminal");
            StringAssert.Contains(app.LastOverlayCloseReason(), "press in the terminal");

            // A quick double-click, its copy, then an open: the double-click's
            // messages have been taken before the card opens, and the card
            // must not need a timing window to survive the control's own pick.
            SetClipboardText(sentinel);
            await page.DoubleClickAsync(x, y, quick: true);
            _ = await WaitCopiedAsync(sentinel, "the second double-click to copy");
            await OpenForwardsCardAsync(app);
            await AppDriver.PauseAsync(500); // negative window, anchored on the copy and the open card
            Assert.IsTrue(
                app.IsShown("ForwardsCard"),
                $"the card closed after a delayed open; last overlay close: {app.LastOverlayCloseReason()}");

            // A press in the window outside the card closes it.
            var main = new IntPtr(app.Window.Current.NativeWindowHandle);
            await AppDriver.PostClickAsync(main, app.Get("TabStrip"));
            await AppDriver.WaitAsync(() => !app.IsShown("ForwardsCard"), Short, "the card to close on a window click");
            StringAssert.Contains(app.LastOverlayCloseReason(), "press in the window");
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Mouse_reporting_double_click_goes_to_the_program_and_shift_selects()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            await page.RunAsync("clear; printf 'alpha beta-gamma delta\\n'; printf '\\e[?1000h\\e[?1006h'; cat -v");
            await page.WaitForAsync("alpha beta-gamma delta");
            await AppDriver.PauseAsync(300);
            (double x, double y) = page.CellCenter("alpha beta-gamma delta", 13);
            SetClipboardText("kept-2");
            int before = Occurrences(page.Text(), "^[[<0;");

            await page.DoubleClickAsync(x, y);
            await AppDriver.WaitAsync(
                () => Occurrences(page.Text(), "^[[<0;") == before + 4,
                Short,
                "the program received both presses and releases");
            Assert.AreEqual("kept-2", ClipboardText(), "a plain double-click does not copy");
            Assert.AreEqual(string.Empty, page.SelectionText(), "a plain double-click does not select");

            await app.HoldModifiersAsync(
                () => page.DoubleClickNow(x, y, shift: true),
                until: () => ClipboardText() == "gamma",
                shift: true);
            await AppDriver.WaitAsync(() => ClipboardText() == "gamma", Short, "Shift+double-click copies gamma");
            Assert.AreEqual("gamma", page.SelectionText());
            Assert.AreEqual(before + 4, Occurrences(page.Text(), "^[[<0;"), "the selection was not reported to the program");
            Assert.IsTrue(app.ModifiersClear(), "the held Shift was released");

            await page.CtrlAsync('c');
            await page.RunAsync("printf '\\e[?1000l\\e[?1006l'; echo mouse-$((4+4))");
            await page.WaitForAsync("mouse-8");
        }
    }

    private static int Occurrences(string text, string needle)
    {
        int count = 0;
        for (int at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [TestMethod]
    public async Task The_click_drift_setting_decides_when_a_move_is_a_drag()
    {
        string pressTrace = Path.Combine(_directory, "press-trace.txt");
        string clipboardTrace = Path.Combine(_directory, "clipboard-trace.txt");
        (AppDriver app, Term page) = await ConnectedAsync(new Dictionary<string, string>
        {
            ["SSH_PRESS_TRACE"] = pressTrace,
            ["SSH_CLIPBOARD_TRACE"] = clipboardTrace,
        });
        await using (app)
        {
            // A delimiter setting applied while a tab is open reaches it.
            await page.RunAsync("clear; printf 'alpha beta-gamma delta\\n'");
            await page.WaitForAsync("alpha beta-gamma delta");
            await app.OpenSettingsAsync();
            app.SetValue("WordDelimitersField", AppSettings.DefaultWordDelimiters.Replace("-", string.Empty, StringComparison.Ordinal));
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the delimiter setting");
            await app.EscapeAsync();

            (double dx, double dy) = page.CellCenter("beta-gamma", 5);
            string withDash = await CopiedByAsync(() => page.DoubleClickAsync(dx, dy), "double-click");
            Assert.AreEqual("beta-gamma", withDash, "an open tab gets the new delimiters");

            await app.OpenSettingsAsync();
            app.SetValue("WordDelimitersField", AppSettings.DefaultWordDelimiters);
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the delimiters restored");
            await app.EscapeAsync();

            await page.RunAsync("clear; printf 'alpha%s three\\n' ''");
            await page.WaitForAsync("alpha three");
            (double x, double y) = page.CellCenter("alpha", 1);

            async Task DragAsync(double toX)
            {
                await page.MouseAsync(Term.WmLButtonDown, x, y, 1);
                await page.MouseAsync(Term.WmMouseMove, toX, y, 1);
                await page.MouseAsync(Term.WmLButtonUp, toX, y, 0);
            }

            async Task WaitGestureAsync(int beforeGestures, int beforeCopies, string what)
            {
                await AppDriver.WaitAsync(
                    () => TraceCount(pressTrace, "gesture mouse-up") > beforeGestures,
                    Short,
                    what);
                if (LastTraceLine(pressTrace, "gesture mouse-up").Contains("copy=True", StringComparison.Ordinal))
                {
                    await AppDriver.WaitAsync(
                        () => TraceCount(pressTrace, "gesture copy-done") > beforeCopies,
                        Short,
                        what + " to copy");
                }
            }

            // Default 5 px: a 20 px move is a drag and copies.
            string copied = await CopiedByAsync(() => DragAsync(x + 20), "a 20 px drag");
            Assert.IsFalse(string.IsNullOrEmpty(copied), "a 20 px move is a drag at the default");

            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ClickDriftField"), Short, "the settings card");
            app.SetValue("ClickDriftField", "40");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the click drift setting");
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
            {
                Assert.AreEqual(40, document.RootElement.GetProperty("clickDriftPixels").GetInt32());
            }

            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ClickDriftField"), Short, "back to the tab");

            // A real drag at 40 px sets the last gesture to a drag. The 20 px
            // press that follows at once is still a click; it must not be
            // counted as a double-click with the drag's press.
            SetClipboardText("kept-drift");
            int gestures = TraceCount(pressTrace, "gesture mouse-up");
            int copies = TraceCount(pressTrace, "gesture copy-done");
            await DragAsync(x + 60);
            await WaitGestureAsync(gestures, copies, "the 60 px drag");
            Assert.IsTrue(
                TraceCount(pressTrace, "gesture copy-done") > copies,
                "the 60 px drag copied");

            SetClipboardText("kept-drift");
            gestures = TraceCount(pressTrace, "gesture mouse-up");
            copies = TraceCount(pressTrace, "gesture copy-done");
            await DragAsync(x + 20);
            await WaitGestureAsync(gestures, copies, "the 20 px press");

            Assert.AreEqual(
                "kept-drift",
                ClipboardText(),
                $"press trace:\n{TraceText(pressTrace)}\nclipboard trace:\n{TraceText(clipboardTrace)}");
            StringAssert.Contains(
                LastTraceLine(pressTrace, "gesture mouse-up"),
                "copy=False clicks=1 drift=40 distance=20",
                "the 20 px press was a click, so it did not copy");
            Assert.AreEqual(
                copies,
                TraceCount(pressTrace, "gesture copy-done"),
                $"the 20 px press copied nothing; clipboard trace:\n{TraceText(clipboardTrace)}");
        }
    }

    [TestMethod]
    public async Task A_double_click_leaves_the_word_selected()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            await page.RunAsync("clear; printf 'alpha%s beta-gamma delta\\n' ''");
            await page.WaitForAsync("alpha beta-gamma delta");
            (double x, double y) = page.CellCenter("beta-gamma", 5);
            string copied = await CopiedByAsync(() => page.DoubleClickAsync(x, y), "double-click");
            Assert.AreEqual("gamma", copied);
            Assert.AreEqual("gamma", page.SelectionText(), "the word stays selected after copy");
            await AppDriver.PauseAsync(250);
            Assert.AreEqual("gamma", page.SelectionText(), "and it is still selected a moment later");

            // A Shift+drag's selection stays after it copies.
            await page.RunAsync("clear; printf 'alpha%s one\\n' ''");
            await page.WaitForAsync("alpha one");
            (double fromX, double fromY) = page.CellCenter("alpha", 0);
            (double toX, double toY) = page.CellCenter("alpha", 5);
            string dragged = await CopiedByAsync(
                () => page.ShiftDragAsync(fromX, fromY, toX, toY),
                "Shift+drag");
            Assert.AreEqual("alpha", dragged, "the Shift+drag copies");
            Assert.AreEqual("alpha", page.SelectionText(), "the Shift+drag's selection");
            await AppDriver.PauseAsync(1000); // negative window, anchored on the copy
            Assert.AreEqual("alpha", page.SelectionText(), "the selection stays after the drag copied");

            // A press that moves 4 px is a click, not a drag: it copies nothing.
            await page.RunAsync("clear; printf 'alpha%s two\\n' ''");
            await page.WaitForAsync("alpha two");
            SetClipboardText("kept-1");
            (double clickX, double clickY) = page.CellCenter("alpha", 1);
            await page.MouseAsync(Term.WmLButtonDown, clickX, clickY, 1);
            await page.MouseAsync(Term.WmMouseMove, clickX + 4, clickY, 1);
            await page.MouseAsync(Term.WmLButtonUp, clickX + 4, clickY, 0);
            await AppDriver.PauseAsync(300);
            Assert.AreEqual("kept-1", ClipboardText(), "a 4 px move is a click: nothing was copied");

            // A double-click drag extends the selection word by word.
            await page.RunAsync("clear; printf 'alpha%s beta-gamma delta\\n' ''");
            await page.WaitForAsync("alpha beta-gamma delta");
            (double dragFromX, double dragFromY) = page.CellCenter("beta-gamma", 0);
            (double dragToX, double dragToY) = page.CellCenter("delta", 2);
            string extended = await CopiedByAsync(
                () => page.DoubleClickAndDragAsync(dragFromX, dragFromY, dragToX, dragToY),
                "double-click drag");
            Assert.AreEqual("beta-gamma delta", extended, "the double-click drag copies whole words");
            Assert.AreEqual("beta-gamma delta", page.SelectionText(), "the double-click drag's selection");
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Double_click_and_shift_gestures_copy_the_selection()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            // The test writes the real clipboard: keep all of it, not just text.
            DataObject? original = SnapshotClipboard();
            try
            {
                // Typed commands never contain their marker (printf '%s'), or a
                // wait could end on the echo of the typing, before the output.
                await page.RunAsync("clear; printf 'Copy%sWord other\\n' ''");
                await page.WaitForAsync("CopyWord");
                (double x, double y) = await CellAsync(page, "CopyWord", 3);
                Assert.AreEqual("CopyWord", await CopiedByAsync(() => page.DoubleClickAsync(x, y), "double-click"));

                // (Shift gestures, delimiters and pasting:
                // Copy_and_paste_work_like_securecrt.)

                // A program that asked for the mouse (SGR, 1006) gets a plain
                // click as a report: press and release on the cell clicked.
                // The tty echoes it, so the screen shows ^[[<0;7;1M^[[<0;7;1m.
                // Shift+double-click selection while reporting is on is
                // covered by Mouse_reporting_double_click_goes_to_the_program_
                // and_shift_selects with HoldModifiersAsync.
                await page.RunAsync("clear; printf 'click%s here\\n' ''; printf '\\e[?1000h\\e[?1006h'; cat -v");
                await page.WaitForAsync("click here");
                await AppDriver.PauseAsync(300);
                (double cx, double cy) = await CellAsync(page, "click here", 6);
                await page.MouseAsync(Term.WmLButtonDown, cx, cy, 1);
                await page.MouseAsync(Term.WmLButtonUp, cx, cy, 0);
                await page.WaitForAsync("^[[<0;7;1M^[[<0;7;1m");
                await page.CtrlAsync('c');
                await page.RunAsync("printf '\\e[?1000l\\e[?1006l'; echo mouse-$((3+3))");
                await page.WaitForAsync("mouse-6");
            }
            finally
            {
                RestoreClipboard(original);
            }
        }
    }

    /// <summary>Runs a gesture and returns what it put on the clipboard.</summary>
    private static async Task<string> CopiedByAsync(Func<Task> gesture, string what)
    {
        const string sentinel = "ssh-copy-sentinel";
        SetClipboardText(sentinel);
        await gesture();
        string copied = await WaitCopiedAsync(sentinel, what + " to copy");
        return copied.Trim();
    }

    /// <summary>
    /// Waits until the clipboard holds a copy: text that is neither the
    /// sentinel the test put there nor empty. The app never copies empty text
    /// (SessionView.CopyText), so an empty read is a write still in progress
    /// (build VM run 59), not the copy.
    /// </summary>
    private static async Task<string> WaitCopiedAsync(string sentinel, string what)
    {
        string? copied = null;
        await AppDriver.WaitAsync(
            () => (copied = ClipboardText()) is { Length: > 0 } text && text != sentinel,
            Short,
            what);
        return copied!;
    }

    private static Task<(double X, double Y)> CellAsync(Term page, string needle, int offset) =>
        Task.FromResult(page.CellCenter(needle, offset));

    /// <summary>Columns x rows, from the status line's HelpText (`... · 120×40`).</summary>
    private static (int Columns, int Rows) Grid(AppDriver app)
    {
        string help = app.Get("StatusLine").Current.HelpText;
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(help, @" · (\d+)×(\d+)(?: ·|$)");
        Assert.IsTrue(match.Success, $"the grid is in HelpText: '{help}'");
        return (
            int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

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
        StringAssert.Contains(app.Text("StatusLine"), "agent forwarding off in settings", "the connected tab keeps its connection state");
        await app.OpenSavedInNewTabAsync("agent-pw");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("agent forwarded · no key", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the switched-on session forwards");
    }

    [TestMethod]
    public async Task A_chord_reaches_the_app_without_os_input()
    {
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog at start");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        Assert.AreEqual("no connections", app.Text("EmptyState"), "the empty state");

        // Ctrl+Shift+T opens the dialog from the empty state.
        await app.ChordAsync(0x54, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.Find("ConnectDialog") is not null, "the chord opened the dialog");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");

        // Shift+Tab, the drawer's key by default, toggles the drawer: an app key
        // handled through the attached-thread key state, no OS input.
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SessionDrawer"), "the chord opened the drawer");
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => !app.IsShown("SessionDrawer"), "the chord closed the drawer");

        // A connected tab: Ctrl+Shift+W asks under its pill, naming it; Cancel keeps it.
        app.Invoke("EmptyNewConnection");
        await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        string title = app.PillTitle(0);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("ConfirmText"), "the chord asked to close the tab");
        Assert.AreEqual($"close {title}?", app.Text("ConfirmText"), "the close question");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the tab");

        // Ctrl+Shift+D duplicates the active tab.
        await app.ChordAsync(0x44, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.Pills().Length == 2, "the chord duplicated the tab");
        await AppDriver.WaitAsync(() => app.PillTitle(1) == title, Short, "the copy has the tab's title");

        // From a connected terminal Shift+Tab is the drawer's too, not the shell's CSI Z.
        Term term = await app.ActiveTerminalAsync();
        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SessionDrawer"), "Shift+Tab from the terminal opened the drawer");
        await app.TypeIntoFocusAsync("zz", enter: false);
        await AppDriver.WaitAsync(() => app.Value("DrawerFilter") == "zz", Short, "the drawer's filter has the keyboard, not the terminal");
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "Escape closes a drawer that Shift+Tab opened from the terminal");
        Assert.IsFalse(app.HasExited, "and only the drawer");
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SessionDrawer"), "Shift+Tab from the terminal opened the drawer again");
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => !app.IsShown("SessionDrawer"), "Shift+Tab closed it again");

        // Settings → Keyboard: a field takes the next key pressed in it, and a
        // changed row is marked with its way back.
        await app.OpenSettingsAsync();
        Assert.AreEqual("Shift+Tab", app.Value("Key_sessions"), "the sessions key's default");
        // Inside the card, in one call: an absent id searched the whole window
        // and its popups (the 2026-12-14 slow-test findings, B).
        Assert.IsFalse(app.ShownIdsIn("SettingsCard").Contains("KeyChanged_sessions"), "a default row is not marked");
        app.Get("Key_closeTab").SetFocus();
        await app.ChordAsync(0x51, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Value("Key_closeTab") == "Ctrl+Shift+Q", Short, "the field took Ctrl+Shift+Q");
        Assert.IsTrue(app.IsShown("KeyChanged_closeTab"), "the changed row is marked");
        Assert.IsTrue(app.IsShown("KeyReset_closeTab"), "the changed row has its way back");

        // A clash is said at once; OK refuses it and shows the Keyboard page.
        app.Get("Key_find").SetFocus();
        await app.ChordAsync(0x54, ctrl: true, shift: true);
        await AppDriver.WaitAsync(
            () => app.Text("SettingsMessage") == "find: Ctrl+Shift+T is already new tab", Short, "the clash is named");
        app.Invoke("SettingsPageAppearance");
        await AppDriver.WaitAsync(() => !app.ShownIdsIn("SettingsCard").Contains("Key_find"), Short, "another page shows");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => app.IsShown("Key_find"), Short, "OK refused and showed the Keyboard page");
        Assert.IsTrue(app.IsShown("SettingsCard"), "the dialog stays");
        app.Invoke("KeyReset_find");
        await AppDriver.WaitAsync(() => app.Value("Key_find") == "Ctrl+Shift+F", Short, "↺ put find's key back");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            JsonElement keys = document.RootElement.GetProperty("keys");
            Assert.AreEqual(1, keys.EnumerateObject().Count(), $"only the changed key is saved: {keys}");
            Assert.AreEqual("Ctrl+Shift+Q", keys.GetProperty("closeTab").GetString(), "close tab's key is saved");
        }

        // The old key is no longer the app's; the new one is, from the terminal too.
        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await AppDriver.PauseAsync(500); // A negative window: the old key must not ask.
        Assert.IsFalse(app.IsShown("ConfirmText"), "Ctrl+Shift+W no longer closes a tab");
        await app.ChordAsync(0x51, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("ConfirmText"), "Ctrl+Shift+Q asked to close the tab");
        Assert.AreEqual($"close {title}?", app.Text("ConfirmText"), "the close question");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the tab");

        // Cancel keeps nothing: the next open shows the saved keys.
        await app.OpenSettingsAsync();
        Assert.AreEqual("Ctrl+Shift+Q", app.Value("Key_closeTab"), "close tab keeps its saved key");
        Assert.IsTrue(app.IsShown("KeyChanged_closeTab"), "close tab is still marked");
        app.Get("Key_sessions").SetFocus();
        await app.ChordAsync(0x4F, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Value("Key_sessions") == "Ctrl+Shift+O", Short, "the field took Ctrl+Shift+O");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "Cancel closes the card");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.IsFalse(document.RootElement.GetProperty("keys").TryGetProperty("sessions", out _), "Cancel saved nothing");
        }

        await app.OpenSettingsAsync();
        Assert.AreEqual("Shift+Tab", app.Value("Key_sessions"), "the sessions key is the saved one");
        Assert.IsFalse(app.IsShown("KeyChanged_sessions"), "and not marked");

        // Put back every key, then OK: no key is saved and Ctrl+Shift+W asks again.
        app.Invoke("KeysPutBackButton");
        await AppDriver.WaitAsync(() => !app.IsShown("KeyChanged_closeTab"), Short, "every mark is gone");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.IsTrue(
                !document.RootElement.TryGetProperty("keys", out JsonElement keys) || !keys.EnumerateObject().Any(),
                "no key is saved");
        }

        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("ConfirmText"), "Ctrl+Shift+W asks again");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the tab");

        // Backspace in a key box is no key; a command that had none takes one.
        await app.OpenSettingsAsync();
        app.Get("Key_sessions").SetFocus();
        await app.ChordAsync(0x08);
        await AppDriver.WaitAsync(() => app.Value("Key_sessions") == "none", Short, "Backspace set the sessions key to none");
        Assert.IsTrue(app.IsShown("KeyChanged_sessions"), "no key is a change from Shift+Tab");
        AutomationElement keyList = app.Get("KeyboardScroll");
        var keyScroll = (ScrollPattern)keyList.GetCurrentPattern(ScrollPattern.Pattern);
        foreach (double percent in new[] { 0.0, 25.0, 50.0, 75.0, 100.0 })
        {
            // Key_settings is far down the list: scroll it into view first.
            keyScroll.SetScrollPercent(ScrollPattern.NoScroll, percent);
            await AppDriver.PauseAsync(200);
            Rect settingsBox = app.Get("Key_settings").Current.BoundingRectangle;
            if (!settingsBox.IsEmpty && keyList.Current.BoundingRectangle.Contains(settingsBox))
            {
                break;
            }
        }

        app.Get("Key_settings").SetFocus();
        await app.ChordAsync(0x53, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Value("Key_settings") == "Ctrl+Shift+S", Short, "the field took Ctrl+Shift+S");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            JsonElement keys = document.RootElement.GetProperty("keys");
            Assert.AreEqual(2, keys.EnumerateObject().Count(), $"only the two changed keys are saved: {keys}");
            Assert.AreEqual("none", keys.GetProperty("sessions").GetString(), "the sessions key is saved as none");
            Assert.AreEqual("Ctrl+Shift+S", keys.GetProperty("settings").GetString(), "the settings key is saved");
        }

        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x09, shift: true);
        await AppDriver.PauseAsync(500); // A negative window: the drawer must not open.
        Assert.IsFalse(app.IsShown("SessionDrawer"), "Shift+Tab is the shell's again");
        await app.ChordAsync(0x53, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SettingsCard"), "Ctrl+Shift+S opened Settings");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "Cancel closes the card");
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        Assert.AreEqual("Ctrl+Shift+S", (await app.WaitMenuItemAsync("Settings", Short)).Current.AcceleratorKey, "the tab menu names the new key");
        await CloseTabMenuAsync(app, menu);
    }

    /// <summary>A chord's wait, with what the chord saw in the timeout.</summary>
    private static async Task WaitChordAsync(AppDriver app, Func<bool> condition, string what)
    {
        try
        {
            await AppDriver.WaitAsync(condition, Short, what);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}; chord evidence: {app.LastChordDiagnostics}", ex);
        }
    }

    [TestMethod]
    public async Task Tabs_move_with_ctrl_shift_page_keys()
    {
        string hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ')[..2] is [string type, string blob]
            ? $"[{FixtureHost.Address}]:2222 {type} {blob}\n"
            : throw new InvalidOperationException();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), hostKey);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
        await AppDriver.WaitAsync(
            () => string.Join(",", app.PillNames()) == "a tab,b tab,c tab",
            TimeSpan.FromSeconds(20),
            "the three names");

        // The right-most startup tab is active now; select the first one
        // before the chord so its expected orders stay the same.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "the first tab is active");
        Term first = await app.ActiveTerminalAsync();
        await first.MouseAsync(Term.WmLButtonDown, 20, 20, 1);
        await first.MouseAsync(Term.WmLButtonUp, 20, 20, 0);
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == first.Hwnd, Short, "the terminal has the keyboard");
        await app.ChordAsync(
            0x22,
            ctrl: true,
            shift: true,
            until: () => string.Join(",", app.PillNames()) == "b tab,a tab,c tab"); // PageDown
        await AppDriver.WaitAsync(
            () => string.Join(",", app.PillNames()) == "b tab,a tab,c tab",
            Short,
            "the active tab moved one place");
        Assert.AreEqual("on", app.Pills()[1].Current.ItemStatus, "the moved tab stays active");

        AppDriver.Click(app.Pills()[1]);
        app.Window.SetFocus();
        await AppDriver.PauseAsync(100);
        await app.ChordAsync(
            0x21,
            ctrl: true,
            shift: true,
            until: () => string.Join(",", app.PillNames()) == "a tab,b tab,c tab"); // PageUp
        await AppDriver.PauseAsync(500);
        TestContext.WriteLine($"after PageUp: {string.Join(",", app.PillNames())}, active status {string.Join(",", app.Pills().Select(p => p.Current.ItemStatus))}");
        await AppDriver.WaitAsync(
            () => string.Join(",", app.PillNames()) == "a tab,b tab,c tab",
            Short,
            "PageUp restores the order");

        // PageUp left the moved tab, a, active at the left end: the chord
        // below must find it there, or "changes nothing" would hold for any
        // tab (vetting L-21). A click on it would change nothing to wait for.
        await AppDriver.WaitAsync(
            () => app.PillNames()[0] == "a tab" && app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "a is active at the left end");
        await app.ChordAsync(0x21, ctrl: true, shift: true, until: () => true);
        await AppDriver.PauseAsync(200); // negative window, anchored on the chord's own marker
        Assert.AreEqual("a tab,b tab,c tab", string.Join(",", app.PillNames()), "PageUp at the left end changes nothing");
    }

    [TestMethod]
    public async Task A_huge_paste_asks_first()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            string title = app.PillTitle(0);
            string before = page.Text();
            SetClipboardText(new string('x', 2 * 1024 * 1024));
            await AppDriver.WaitAsync(
                () => ClipboardText() is { Length: 2 * 1024 * 1024 },
                Short,
                "the 2 MiB clipboard payload before the paste");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => app.IsShown("ConfirmText")); // Ctrl+Shift+V
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the huge-paste question");
            StringAssert.StartsWith(app.Text("ConfirmText"), "paste 2.0 MiB (");
            StringAssert.EndsWith(app.Text("ConfirmText"), $" into {title}?");
            await app.WaitFocusAsync("ConfirmCancelButton", "Cancel is the default");
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the question closes");
            await AppDriver.PauseAsync(300);
            Assert.AreEqual(before, page.Text(), "Cancel sends nothing");

            await page.RunAsync(
                "stty -icanon -echo min 1; echo ready-$((2+2)); timeout --foreground 30 head -c 2097152 | wc -c | sed 's/^ */got-/'; stty sane");
            await page.WaitForAsync("ready-4");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => app.IsShown("ConfirmText"));
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the huge-paste question again");
            StringAssert.StartsWith(app.Text("ConfirmText"), "paste 2.0 MiB (");
            StringAssert.EndsWith(app.Text("ConfirmText"), $" into {title}?");
            app.ConfirmYes();

            await AppDriver.WaitAsync(
                () => page.Text().Split('\n').Any(line => line.Trim().StartsWith("got-", StringComparison.Ordinal) && !line.Contains("sed", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(60),
                "the byte count");
            string got = page.Text().Split('\n')
                .Select(line => line.Trim())
                .Last(line => line.StartsWith("got-", StringComparison.Ordinal) && !line.Contains("sed", StringComparison.Ordinal));
            Assert.AreEqual("got-2097152", got);
            await page.RunAsync("echo after-$((5+5))");
            await page.WaitForAsync("after-10");
        }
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
    public async Task The_viewer_covers_the_panes_and_follows_the_window()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "modern", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(Path.Combine(local, "folder"));
        File.WriteAllBytes(Path.Combine(local, "art.nfo"), [0xDB, 0xDB, 0xB2, 0xB1, 0xB0, 0x20, 0xC4, 0xC4, 0x0D, 0x0A, 0x73, 0x63, 0x65, 0x6E, 0x65, 0x0D, 0x0A]);
        File.WriteAllText(Path.Combine(local, "here.txt"), "local-ok");
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-view-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}'");
        try
        {
            await OpenFilesTabAsync(app);
            app.Resize(900, 520);
            await NavigateAsync(app, "LocalPath", local, "art.nfo");
            await NavigateAsync(app, "RemotePath", remote);
            await WaitRowAsync(app, "LocalFiles", "art.nfo");
            Rect localList = app.Get("LocalPane").Current.BoundingRectangle;
            Rect remoteList = app.Get("RemotePane").Current.BoundingRectangle;
            SelectRow(app, "LocalFiles", "art.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the viewer");
            Assert.AreEqual("██▓▒░ ──\nscene", app.Value("ViewerText"), "the cp437 art and its line");
            Assert.AreEqual($"art.nfo · {FileText.Size(17)} · 100 % · cp437 · wrap off", app.Text("StatusLine"), "the viewer's status");
            Assert.AreEqual("Esc Close", app.Get("ViewerClose").Current.Name);
            Assert.AreEqual("W Wrap", app.Get("ViewerWrap").Current.Name);
            Assert.AreEqual("E Encoding", app.Get("ViewerEncoding").Current.Name);

            Rect viewer = app.Get("ViewerText").Current.BoundingRectangle;
            Rect close = app.Get("ViewerClose").Current.BoundingRectangle;
            Rect wrap = app.Get("ViewerWrap").Current.BoundingRectangle;
            Rect encoding = app.Get("ViewerEncoding").Current.BoundingRectangle;
            Rect keys = Rect.Union(Rect.Union(close, wrap), encoding);
            Rect status = app.Get("StatusLine").Current.BoundingRectangle;
            Assert.IsTrue(
                viewer.Left <= localList.Left + 1 && viewer.Top <= localList.Top + 1 &&
                viewer.Right >= remoteList.Right - 1 && viewer.Bottom > localList.Bottom,
                $"the viewer covers the panes: {viewer} over {localList}/{remoteList}");
            Assert.IsTrue(keys.Bottom <= status.Top + 1, $"the key row ends above the status: {keys} vs {status}");
            Rect window = app.Window.Current.BoundingRectangle;
            foreach (Rect button in new[] { close, wrap, encoding })
            {
                Assert.IsTrue(button.Left >= window.Left && button.Right <= window.Right && button.Top >= window.Top && button.Bottom <= window.Bottom, $"the button is in the window: {button} in {window}");
            }

            app.Resize(1000, 600);
            await AppDriver.WaitAsync(
                () =>
                {
                    Rect resized = app.Get("ViewerText").Current.BoundingRectangle;
                    Rect local = app.Get("LocalPane").Current.BoundingRectangle;
                    Rect remote = app.Get("RemotePane").Current.BoundingRectangle;
                    return Math.Abs(resized.Left - local.Left) <= 1 && Math.Abs(resized.Top - local.Top) <= 1 && Math.Abs(resized.Right - remote.Right) <= 1;
                },
                Short,
                "the viewer follows a resize");

            Rect beforeMoveWindow = app.Window.Current.BoundingRectangle;
            Rect beforeMoveViewer = app.Get("ViewerText").Current.BoundingRectangle;
            ((TransformPattern)app.Window.GetCurrentPattern(TransformPattern.Pattern)).Move(beforeMoveWindow.Left + 40, beforeMoveWindow.Top + 30);
            await AppDriver.WaitAsync(
                () =>
                {
                    Rect moved = app.Get("ViewerText").Current.BoundingRectangle;
                    Rect windowNow = app.Window.Current.BoundingRectangle;
                    return Math.Abs((moved.Left - beforeMoveViewer.Left) - (windowNow.Left - beforeMoveWindow.Left)) <= 1 &&
                        Math.Abs((moved.Top - beforeMoveViewer.Top) - (windowNow.Top - beforeMoveWindow.Top)) <= 1;
                },
                Short,
                "the viewer follows the window");

            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "the viewer leaves with its tab");
            AppDriver.Click(app.Pills()[1]);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText") && app.Value("ViewerText") == "██▓▒░ ──\nscene", Short, "and comes back with it");

            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Escape closes the viewer");
            await AppDriver.WaitAsync(() => app.Find("LocalFiles") is not null, Short, "the panes are reachable again");
            Assert.IsTrue(app.IsShown("RemoteFiles"), "the panes are back");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "art.nfo"), "the selection stays");
            await AppDriver.WaitAsync(() => app.Get("LocalFiles").Current.HasKeyboardFocus, Short, "this PC's pane has the keyboard");

            SelectRow(app, "LocalFiles", "here.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the second viewer");
            Assert.AreEqual("local-ok", app.Value("ViewerText"));
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes it");

            SelectRow(app, "LocalFiles", "folder\\");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => VisibleStatus(app) == "only a file can be viewed", Short, "a folder is not viewed");

            SelectRow(app, "LocalFiles", "art.nfo");
            await app.OpenContextMenuAsync(Row(app, "LocalFiles", "art.nfo"));
            AppDriver.Click(await app.WaitMenuItemAsync("View", Short));
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the row menu's View");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "F3 closes it");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task F3_views_a_file_in_the_file_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "modern", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-view-{Guid.NewGuid():N}";
        await page.RunAsync(
            $"mkdir -p '{remote}' && printf '\\333\\333\\262\\261\\260 \\304\\304\\r\\nscene\\r\\n' > '{remote}/art.nfo' && " +
            $"seq -f 'line-%03g' 1 300 > '{remote}/long.txt' && " +
            $"seq -f 'line-%04g' 1 2000 | sed 's/$/ {new string('0', 90)}/' > '{remote}/rows.nfo' && " +
            $"seq -s '' 1 120 > '{remote}/wide.txt' && " +
            $"printf x > '{remote}/secret.txt' && chmod 000 '{remote}/secret.txt' && " +
            $"head -c 41943040 /dev/zero | tr '\\0' 'x' > '{remote}/big.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "RemotePath", remote, "art.nfo");

            SelectRow(app, "RemoteFiles", "art.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the viewer");
            Assert.AreEqual("██▓▒░ ──\nscene", app.Value("ViewerText"), "the server art in cp437");
            Assert.AreEqual($"art.nfo · {FileText.Size(17)} · 100 % · cp437 · wrap off", app.Text("StatusLine"), "the server file's status");

            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("windows-1252", StringComparison.Ordinal), Short, "E goes to 1252");
            Assert.IsFalse(app.Value("ViewerText").Contains('█'), "the art is not cp437 now");
            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("utf-8", StringComparison.Ordinal), Short, "E goes to utf-8");
            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("cp437", StringComparison.Ordinal), Short, "E comes back to cp437");
            Assert.AreEqual("██▓▒░ ──\nscene", app.Value("ViewerText"), "the art again");

            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Escape closes it");
            Assert.IsTrue(IsSelected(app, "RemoteFiles", "art.nfo"), "the server row is still selected");
            await AppDriver.WaitAsync(() => app.Get("RemoteFiles").Current.HasKeyboardFocus, Short, "the server pane has the keyboard");

            await WaitRowAsync(app, "RemoteFiles", "long.txt");
            SelectRow(app, "RemoteFiles", "long.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the long file");
            Assert.IsTrue(app.Value("ViewerText").StartsWith("line-001", StringComparison.Ordinal), "starts at the top");
            StringAssert.Contains(app.Text("StatusLine"), "utf-8 · wrap on");
            await app.KeyAsync(0x23);
            await AppDriver.WaitAsync(() => app.Value("ViewerText").EndsWith("line-300", StringComparison.Ordinal), Short, "End reaches the last line");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("100 %", StringComparison.Ordinal), Short, "End is the whole file");
            await app.KeyAsync(0x24);
            await AppDriver.WaitAsync(() => app.Value("ViewerText").StartsWith("line-001", StringComparison.Ordinal), Short, "Home goes back");
            Assert.IsFalse(app.Text("StatusLine").Contains("100 %", StringComparison.Ordinal), "Home is not the end");
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes it");


            await WaitRowAsync(app, "RemoteFiles", "rows.nfo");
            SelectRow(app, "RemoteFiles", "rows.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the rows file");
            for (int press = 0; press < 40; press++)
            {
                await app.KeyAsync(0x22);
            }

            int firstRow = 0;
            await AppDriver.WaitAsync(
                () =>
                {
                    string[] shown = app.Value("ViewerText").Split('\n');
                    return shown.Length > 0 && shown[0].Length >= 9 && shown[0].StartsWith("line-", StringComparison.Ordinal) &&
                        int.TryParse(shown[0][5..9], out firstRow) && firstRow > 649;
                },
                TimeSpan.FromSeconds(30), // 40 queued pages at ~250 ms each on 100-column rows (the 2026-12-14 slow-test findings, E3)
                "past the first 64 KiB");
            string[] rowLines = app.Value("ViewerText").Split('\n');
            for (int at = 0; at < rowLines.Length; at++)
            {
                Assert.IsTrue(rowLines[at].StartsWith("line-", StringComparison.Ordinal), $"line {at} keeps its text");
                Assert.AreEqual(firstRow + at, int.Parse(rowLines[at][5..9], System.Globalization.CultureInfo.InvariantCulture), "no line is lost at a piece's edge");
            }

            for (int press = 0; press < 40; press++)
            {
                await app.KeyAsync(0x21);
            }

            await AppDriver.WaitAsync(
                () => app.Value("ViewerText").StartsWith("line-0001", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30), // 40 queued pages at ~250 ms each on 100-column rows (the 2026-12-14 slow-test findings, E3)
                "PgUp comes back to the top");

            // The scroll bar: shown for a file longer than the screen, at the
            // top now, and setting it goes to that place in the file.
            Assert.IsTrue(app.IsShown("ViewerScroll"), "a long file has a scroll bar");
            var bar = (RangeValuePattern)app.Get("ViewerScroll").GetCurrentPattern(RangeValuePattern.Pattern);
            Assert.AreEqual(0, bar.Current.Value, "the bar is at the top");
            AutomationElement thumb = app.Get("ViewerScroll").FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Thumb))
                ?? throw new AssertFailedException("the viewer's scroll bar has no thumb");
            double viewerScale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Assert.IsTrue(thumb.Current.BoundingRectangle.Height >= (56 * viewerScale) - 1, $"the thumb is at least 56 px in a long file: {thumb.Current.BoundingRectangle}");
            double thumbFirst = thumb.Current.BoundingRectangle.Height;
            bar.SetValue(Math.Floor(bar.Current.Maximum / 2));
            await AppDriver.WaitAsync(
                () => app.Value("ViewerText").Length >= 9 && int.TryParse(app.Value("ViewerText")[5..9], out int middle) && middle is > 900 and < 1100,
                TimeSpan.FromSeconds(10),
                "the bar at its middle shows the file's middle");
            double thumbAtTop = thumbFirst;
            Assert.AreEqual(thumbAtTop, thumb.Current.BoundingRectangle.Height, 1, "the thumb keeps its length in the middle");
            bar.SetValue(bar.Current.Maximum);
            await AppDriver.WaitAsync(
                () =>
                {
                    string[] shown = app.Value("ViewerText").Split('\n');
                    return shown.Length > 5 && shown[^1].StartsWith("line-2000", StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10),
                "the bar at its end shows the last line at the bottom, not alone at the top");
            Assert.AreEqual(thumbAtTop, thumb.Current.BoundingRectangle.Height, 1, "the thumb keeps its length at the end");
            await app.KeyAsync(0x24);
            await AppDriver.WaitAsync(
                () => app.Value("ViewerText").StartsWith("line-0001", StringComparison.Ordinal) &&
                    ((RangeValuePattern)app.Get("ViewerScroll").GetCurrentPattern(RangeValuePattern.Pattern)).Current.Value == 0,
                TimeSpan.FromSeconds(10),
                "Home, and the bar follows the keys");

            // A drag over the text selects it; Ctrl+C copies it with CR LF.
            SetClipboardText("before-viewer-copy");
            await app.DragAsync(app.Get("ViewerText"), 120, 60);
            await app.ChordAsync(0x43, ctrl: true);
            await AppDriver.WaitAsync(() => ClipboardText() is { Length: > 0 } copied && copied != "before-viewer-copy", Short, "Ctrl+C copies the selection");
            string copiedText = ClipboardText()!;
            StringAssert.Contains(copiedText, "\r\n", "more than one line was selected");
            StringAssert.Contains(app.Value("ViewerText").Replace("\n", "\r\n", StringComparison.Ordinal), copiedText, "what was copied is what is shown");
            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("cp437", StringComparison.Ordinal), Short, "E stays cp437");
            await app.KeyAsync(0x23);
            await AppDriver.WaitAsync(
                () =>
                {
                    string[] shown = app.Value("ViewerText").Split('\n');
                    return shown.Length > 1 && shown[^1].StartsWith("line-2000", StringComparison.Ordinal);
                },
                Short,
                "End shows a screenful from the last line");
            StringAssert.Contains(app.Text("StatusLine"), "cp437");
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes the rows");

            string wide = string.Concat(Enumerable.Range(1, 120));
            await WaitRowAsync(app, "RemoteFiles", "wide.txt");
            SelectRow(app, "RemoteFiles", "wide.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the wide file");
            StringAssert.Contains(app.Text("StatusLine"), "wrap on");
            string[] wrapped = app.Value("ViewerText").Split('\n');
            Assert.IsTrue(wrapped.Length >= 2, "the wide line wraps");
            Assert.AreEqual(wide, string.Concat(wrapped), "wrapping loses no character");
            await app.KeyAsync(0x57);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("wrap off", StringComparison.Ordinal), Short, "W turns wrap off");
            string unwrapped = app.Value("ViewerText");
            Assert.AreEqual(1, unwrapped.Split('\n').Length, "one line without wrap");
            Assert.IsTrue(unwrapped.Length < wide.Length, "cut at the viewer's width");
            Assert.IsTrue(wide.StartsWith(unwrapped, StringComparison.Ordinal), "and a prefix of it");
            await app.KeyAsync(0x27);
            await AppDriver.WaitAsync(
                () => wide[8..].StartsWith(app.Value("ViewerText"), StringComparison.Ordinal),
                Short,
                "Right scrolls eight columns");
            await app.KeyAsync(0x25);
            await AppDriver.WaitAsync(() => app.Value("ViewerText").StartsWith("1234", StringComparison.Ordinal), Short, "Left comes back");
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes the wide file");

            await WaitRowAsync(app, "RemoteFiles", "secret.txt");
            SelectRow(app, "RemoteFiles", "secret.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("secret.txt: ", StringComparison.Ordinal), Short, "a file that cannot be read says so");
            Assert.IsFalse(app.IsShown("ViewerText"), "and the viewer is not shown");
            Assert.IsFalse(app.HasExited, "the app survives it");
            SelectRow(app, "RemoteFiles", "art.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "a good file still opens");
            Assert.IsFalse(app.IsShown("ViewerScroll"), "a file that fits has no scroll bar");
            await app.KeyAsync(0x1B);

            await WaitRowAsync(app, "RemoteFiles", "big.txt");
            SelectRow(app, "RemoteFiles", "big.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(
                () => app.IsShown("ViewerText") && app.Value("ViewerText").StartsWith("xxxx", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5),
                "the 40 MB file opens without reading it and shows its first bytes");
            await app.KeyAsync(0x23);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("100 %", StringComparison.Ordinal), TimeSpan.FromSeconds(5), "End of the big file");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "F3 closes it");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task The_viewer_setting_opens_a_program()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "modern", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "viewer": "C:\\Tools\\look.exe" }""");
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "run.bat"), "echo view");
        string seam = Path.Combine(_directory, "viewer-seam.txt");
        string view = Path.Combine(_directory, "view");
        await using AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_OPEN_EDITOR"] = seam,
            ["SSH_VIEW_DIR"] = view,
        });
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-vset-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}' && printf view-me > '{remote}/note.txt' && printf x > '{remote}/bad\\name.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "RemotePath", remote, "note.txt");
            SelectRow(app, "RemoteFiles", "note.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => File.Exists(seam) && File.ReadAllLines(seam).Length == 1, TimeSpan.FromSeconds(10), "the seam's one line");
            string[] line = File.ReadAllLines(seam)[0].Split('\t');
            Assert.AreEqual(@"C:\Tools\look.exe", line[0], "the program from Settings");
            StringAssert.StartsWith(line[1], view, "the copy lives under the view folder");
            StringAssert.EndsWith(line[1], "\\note.txt", "and is named for the file");
            Assert.AreEqual("view-me", File.ReadAllText(line[1]), "the bytes that were viewed");
            Assert.AreEqual("viewing note.txt in look.exe", app.Text("StatusLine"), "the viewer's line");
            Assert.IsFalse(app.IsShown("ViewerText"), "the app's own viewer is not opened");

            await NavigateAsync(app, "LocalPath", local, "run.bat");
            SelectRow(app, "LocalFiles", "run.bat");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => File.ReadAllLines(seam).Length == 2, TimeSpan.FromSeconds(10), "the seam's second line");
            string[] second = File.ReadAllLines(seam)[1].Split('\t');
            Assert.AreEqual(@"C:\Tools\look.exe", second[0], "the same program");
            Assert.AreEqual(Path.Combine(local, "run.bat"), second[1], "a file here is handed over where it is, never run");
            Assert.IsFalse(app.IsShown("ViewerText"), "still no internal viewer");

            Term console = await app.FilesTerminalAsync();
            console.Element.SetFocus();
            await AppDriver.WaitAsync(() => console.Element.Current.HasKeyboardFocus, Short, "the command line has the keyboard");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => File.ReadAllLines(seam).Length == 3, TimeSpan.FromSeconds(10), "one F3, one start");
            await AppDriver.PauseAsync(500);
            Assert.AreEqual(3, File.ReadAllLines(seam).Length, "one F3 starts the viewer once");

            await WaitRowAsync(app, "RemoteFiles", "bad\\name.txt");
            SelectRow(app, "RemoteFiles", "bad\\name.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("bad\\name.txt: ", StringComparison.Ordinal), Short, "the unholdable name says so");
            await AppDriver.PauseAsync(500);
            Assert.AreEqual(3, File.ReadAllLines(seam).Length, "the refused name starts nothing");
            Assert.AreEqual(0, Directory.GetFiles(view, "name.txt", SearchOption.AllDirectories).Length, "nothing was written outside the view folder's own names");

        }

        finally
        {
            await page.RunAsync($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task Rdp_full_screen_covers_the_monitor_and_the_strip_leaves_it()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = new object[]
            {
                new { name = "xrdp", folder = string.Empty, host = FixtureHost.Address, port = 3390, user = "sshtest", auth = "password", protocol = "rdp", rdp = new { } },
                new { name = "ssh", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string windowPath = Path.Combine(_directory, "window.json");
        // Small enough for a 1280x752 desktop (1920x1200 at 150%, the build laptop): a
        // bigger window is moved by Windows and its saved place differs (gate 685).
        WindowPlacement.Save(new WindowPlacement(100, 100, 1000, 600, false) { RdpStripPinned = true }, windowPath);
        string tracePath = Path.Combine(_directory, "rdp-full-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });
        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(app, what: "the RDP session connects");
        if (app.IsShown("ConfirmText") && app.Text("ConfirmText").Contains("clipboard shared", StringComparison.Ordinal))
        {
            await app.EscapeAsync();
        }

        (int Width, int Height, string _) = await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(() => app.Pills().Length > 0, Short, "the RDP pill");
        Rect before = app.Window.Current.BoundingRectangle;
        string title = app.PillTitle(0);
        Rect monitor = MonitorPixels(app);
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        app.BringToFront();
        await AppDriver.PauseAsync(300);

        await WaitRdpReadyAsync(app, "the first menu");
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AutomationElement normalItem = await app.WaitMenuItemAsync("Full Screen", Short);
        Assert.IsFalse(normalItem.Current.IsOffscreen, "a connected RDP tab offers Full Screen");
        await CloseTabMenuAsync(app, menu);

        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "the window covers the monitor");

        Assert.IsFalse(app.IsShown("DrawerButton"), "the header is gone");
        Assert.IsFalse(app.IsShown("StatusLine"), "the status line is gone");
        Rect surfaceRect = app.Get("RdpSurface").Current.BoundingRectangle;
        Assert.IsTrue(SameRect(surfaceRect, monitor, 1), $"the remote desktop covers the monitor; surface={surfaceRect} monitor={monitor} window={app.Window.Current.BoundingRectangle}");
        (int FitWidth, int FitHeight, string Remote) = await WaitForRdpSizeAsync(app, (Width, Height), TimeSpan.FromSeconds(15));
        int expectedWidth = (int)Math.Floor(monitor.Width / 4) * 4;
        int expectedHeight = (int)Math.Floor(monitor.Height / 4) * 4;
        Assert.AreEqual($"{expectedWidth}x{expectedHeight}", Remote, "the remote size is the monitor's, rounded to 4");

        Rect strip = app.Get("RdpStrip").Current.BoundingRectangle;
        Assert.AreEqual(monitor.Top, strip.Top, 1, "the strip is at the monitor's top");
        Assert.AreEqual(28 * scale, strip.Height, 1, "the strip is 28");
        Assert.AreEqual(520 * scale, strip.Width, 1, "the strip is 520");
        Assert.AreEqual(monitor.Left + (monitor.Width / 2), strip.Left + (strip.Width / 2), 1, "the strip is centred");
        Rect stripTitle = app.Get("RdpStripTitle").Current.BoundingRectangle;
        Rect stripStatus = app.Get("RdpStripStatus").Current.BoundingRectangle;
        Rect stripPin = app.Get("RdpStripPin").Current.BoundingRectangle;
        Rect stripExit = app.Get("RdpExitFullScreen").Current.BoundingRectangle;
        foreach (Rect element in new[] { stripTitle, stripStatus, stripPin, stripExit })
        {
            Assert.IsTrue(element.Left >= strip.Left && element.Right <= strip.Right && element.Top >= strip.Top && element.Bottom <= strip.Bottom, $"inside the strip: {element} in {strip}");
        }

        Assert.IsTrue(stripTitle.Right <= stripStatus.Left && stripStatus.Right <= stripPin.Left && stripPin.Right <= stripExit.Left, "title, status, pin, exit, left to right");
        Assert.AreEqual(title, app.Text("RdpStripTitle"), "the strip names the tab");
        StringAssert.StartsWith(app.Text("RdpStripStatus"), "connected");
        Assert.AreEqual("Exit Full Screen", app.Get("RdpExitFullScreen").Current.Name, "the exit's name");
        Assert.IsFalse(ShowsWindowOfClass(app, "BBarWindowClass"), "the control's own connection bar is not shown: the strip is the only bar");

        app.Invoke("RdpExitFullScreen");
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), TimeSpan.FromSeconds(15), "the window is back");
        Assert.IsTrue(app.IsShown("DrawerButton"), "the header is back");
        Assert.IsTrue(app.IsShown("StatusLine"), "the status line is back");
        Assert.IsFalse(app.IsShown("RdpStrip"), "the strip is gone");
        (int BackWidth, int BackHeight, string _) = await WaitForRdpSizeAsync(app, (FitWidth, FitHeight), TimeSpan.FromSeconds(15));
        Assert.AreEqual((Width, Height), (BackWidth, BackHeight), "the remote size is back");

        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Maximized);
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized,
            Short,
            "the window is maximised");
        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "maximised, then full screen");
        // The strip opens on the next full-screen tick, a moment after the window
        // covers the monitor: the build laptop got here first (gate 684).
        await AppDriver.WaitAsync(() => app.Find("RdpExitFullScreen") is not null, Short, "the strip's exit");
        app.Invoke("RdpExitFullScreen");
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized,
            TimeSpan.FromSeconds(15),
            "leaving full screen keeps the maximised window");

        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Normal);
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Normal,
            Short,
            "the window is normal before the SSH tab");
        // The state changes before the window has moved back: the drawer's row
        // is clicked where it will be.
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), Short, "the normal window is back in place");
        // A double click on the row opens it in a new tab beside the connected
        // RDP tab. Just after full screen the remote desktop's control can still
        // hold the keyboard, so the row menu's Menu key missed it (gate runs 375
        // and 407, focus runs 500 and 502); a real mouse double click does not
        // depend on the keyboard (a posted one did nothing on the drawer's own
        // window). Open in New Tab is Drawer_row_menu_acts's.
        await app.ShowDrawerAsync();
        AutomationElement sshRow = app.DrawerSessionRow("ssh") ?? throw new InvalidOperationException("the ssh row is not in the drawer");
        System.Windows.Rect rowRect = sshRow.Current.BoundingRectangle;
        string shotBefore = AppDriver.ScreenShot("before-double-click");
        await RealInput.DoubleClickAsync(sshRow, IntPtr.Zero);
        try
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the double click opens ssh in a new tab");
        }
        catch (TimeoutException ex)
        {
            string trace = TraceText(tracePath);
            string shotAfter = AppDriver.ScreenShot("after-double-click");
            throw new TimeoutException($"{ex.Message}; row at {rowRect}, screenshots '{shotBefore}' and '{shotAfter}'; status '{app.Text("StatusLine")}', pill '{app.Pills()[0].Current.ItemStatus}'; rdp trace tail:\n{trace[Math.Max(0, trace.Length - 4000)..]}", ex);
        }
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the SSH tab connects");
        (menu, _, _) = await TabMenuAsync(app);
        AutomationElement? sshItem = app.Find("TabMenuFullScreen");
        Assert.IsTrue(sshItem is null || sshItem.Current.IsOffscreen, "an SSH tab has no Full Screen");
        await CloseTabMenuAsync(app, menu);

        // Tab groups (PLAN.md 7): the SSH tab in a group of its own beside the
        // RDP tab, so the last full screen starts from a split window.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is not null, Short, "the SSH tab in a group of its own");
        AppDriver.Click(app.Pills()[0]);

        // Both groups' status lines are on screen now, so the RDP tab's pill
        // says when it has the keyboard ("on", with no state word: connected).
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus == "on",
            TimeSpan.FromSeconds(15),
            "the RDP tab has the keyboard, connected");
        await AppDriver.PauseAsync(300);
        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Maximized);
        await AppDriver.WaitAsync(
            () => ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized,
            Short,
            "maximised before the last full screen");
        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "full screen for the close");
        await AppDriver.WaitAsync(
            () => SameRect(app.Get("RdpSurface").Current.BoundingRectangle, monitor, 1),
            Short,
            $"from a split, the remote desktop still covers the monitor: {app.Get("RdpSurface").Current.BoundingRectangle} in {monitor}");
        Assert.AreEqual(0, app.ShownTerminals().Length, "the other group's terminal is hidden in full screen");

        app.Close();
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(5), "the window closes");
        WindowPlacement saved = WindowPlacement.Load(windowPath)!;
        Assert.IsTrue(saved.Maximized, "the maximised state is saved");
        Assert.AreEqual(100, saved.Left, 1, "the normal left is saved");
        Assert.AreEqual(100, saved.Top, 1, "the normal top is saved");
        Assert.AreEqual(1000, saved.Width, 1, "the normal width is saved");
        Assert.AreEqual(600, saved.Height, 1, "the normal height is saved");
        Assert.IsTrue(saved.RdpStripPinned, "the pin is kept at close");
    }

    [TestMethod]
    public async Task Rdp_full_screen_ends_with_the_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        WindowPlacement.Save(new WindowPlacement(100, 100, 1280, 840, false), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(app, what: "the RDP session connects");
        if (app.IsShown("ConfirmText") && app.Text("ConfirmText").Contains("clipboard shared", StringComparison.Ordinal))
        {
            await app.EscapeAsync();
        }

        Rect before = app.Window.Current.BoundingRectangle;
        Rect monitor = MonitorPixels(app);
        IntPtr menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "the window covers the monitor");

        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Minimized);
        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Normal);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), TimeSpan.FromSeconds(15), "minimising leaves full screen");
        Assert.IsTrue(app.IsShown("DrawerButton"), "the header is back after minimising");
        Assert.IsTrue(app.IsShown("StatusLine"), "the status line is back after minimising");

        menu = await ClickFullScreenAsync(app);
        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, monitor, 1), TimeSpan.FromSeconds(15), "full screen again");

        var watch = Stopwatch.StartNew();
        TimeSpan nextLogOff = TimeSpan.Zero;
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            app.AnswerRdpCertificateIfShown();
            if (app.IsShown("StatusReconnect") && app.Text("StatusLine").StartsWith("disconnected · ", StringComparison.Ordinal))
            {
                break;
            }

            if (watch.Elapsed >= nextLogOff)
            {
                Note($"rdp_end.sh at {watch.Elapsed.TotalSeconds:0.0}s: {Fixture("rdp_end.sh").Trim()}");
                nextLogOff = watch.Elapsed + TimeSpan.FromSeconds(2);
            }

            await Task.Delay(200);
        }

        await AppDriver.WaitAsync(() => SameRect(app.Window.Current.BoundingRectangle, before, 1), TimeSpan.FromSeconds(15), "the tab's end leaves full screen");
        Assert.IsTrue(app.IsShown("RdpEndedCard"), "the ended card is shown");
        Assert.IsTrue(app.IsShown("RdpEndedReconnect"), "its Reconnect is shown");
        Assert.IsFalse(app.IsShown("RdpStrip"), "the strip is gone");
    }

    [TestMethod]
    public async Task Saved_commands_are_sent_from_the_tab_menu()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new[]
            {
                new { name = "fixture", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", commands = "both = echo own-$((50+5))" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
        {
            commands = "stamp = echo app-$((40+2))\nboth = echo app-both",
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("fixture");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the first tab");
        Term first = await app.ActiveTerminalAsync();
        await app.OpenSavedInNewTabAsync("fixture");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second tab");
        Term second = await app.ActiveTerminalAsync();
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first tab is active");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AutomationElement parent = await app.WaitMenuItemAsync("Send Command", Short);
        Assert.IsTrue(parent.Current.IsEnabled, $"Send Command is enabled; type={parent.Current.ControlType.ProgrammaticName}");
        ((ExpandCollapsePattern)parent.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AutomationElement stampItem = await app.WaitMenuItemAsync("stamp", Short);
        AutomationElement[] subItems = [.. parent.FindAll(TreeScope.Subtree, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem)).Cast<AutomationElement>()];
        string[] names = [.. subItems.Select(item => item.Current.Name).Where(name => name is "both" or "stamp" or "Edit Commands…")];
        Assert.AreEqual("both, stamp, Edit Commands…", string.Join(", ", names), "the submenu's names and order");
        AppDriver.Click(stampItem);
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the command menu closed");
        await first.WaitForAsync("app-42");
        await AppDriver.PauseAsync(1000); // a negative window: the second tab must not have received it
        Assert.IsFalse(second.Text().Contains("app-42", StringComparison.Ordinal), "the second tab got nothing");

        (menu, _, _) = await TabMenuAsync(app);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("both", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the merged menu closed");
        await first.WaitForAsync("own-55");

        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        (menu, _, _) = await TabMenuAsync(app);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("stamp", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the broadcast menu closed");
        await second.WaitForAsync("app-42");

        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the broadcast menu closed");
        AppDriver.Click(app.Pills()[1]);
        await second.RunAsync("exit");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the second tab ended");
        (menu, _, _) = await TabMenuAsync(app);
        AutomationElement endedSend = await app.WaitMenuItemAsync("Send Command", Short);
        Assert.IsTrue(endedSend.Current.IsEnabled == false, "Send Command is shown and not enabled");

        AppDriver.Click(app.Pills()[0]);
        (menu, _, _) = await TabMenuAsync(app);
        ((ExpandCollapsePattern)(await app.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Commands…", Short));
        await AppDriver.WaitAsync(() => app.Find("SettingsCommands") is not null && app.Get("SettingsCommands").Current.HasKeyboardFocus, Short, "Edit Commands opens Settings focused on commands");
        Assert.IsTrue(((SelectionItemPattern)app.Get("SettingsPageCommands").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected, "the Commands page is selected");
    }

    [TestMethod]
    public async Task A_jump_host_may_have_its_own_jump_host()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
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
    }

    [TestMethod]
    public async Task A_deleted_session_can_be_brought_back()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = new List<string> { "lab" },
            folderColours = new Dictionary<string, string> { ["lab"] = "blue" },
            sessions = new object[]
            {
                new { name = "box", folder = "lab", host = "127.0.0.1", port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "nas", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = string.Empty, terminal = "xterm-256color" },
            },
        }));
        string target = $"sshtest@{FixtureHost.Address}:2222";
        AppDriver.SavePasswordFor(_directory, target, Password);
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_CRASH_DIR"] = Path.Combine(Path.GetTempPath(), "seven-crash") });
        await app.ShowDrawerAsync();

        await app.DrawerFolderMenuAsync("lab", "Delete Folder");
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "lab removed · 1 session moved to the top level",
            Short,
            "the folder's ungroup message");
        Assert.IsTrue(app.IsShown("DrawerUndo"), "the folder delete offers Undo");
        app.Invoke("DrawerUndo");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "lab is back", Short, "the folder is back");
        CollectionAssert.Contains(FileFolders(app), "lab");
        Assert.AreEqual("lab", SessionFolder(app, "box"), "the session is back in its folder");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement root = document.RootElement;
            string? colour = root.TryGetProperty("folderColours", out JsonElement colours) &&
                             colours.ValueKind == JsonValueKind.Object &&
                             colours.TryGetProperty("lab", out JsonElement lab)
                ? lab.GetString()
                : null;
            Assert.AreEqual("blue", colour, "undo brings the folder's colour back");
        }

        Assert.IsFalse(app.IsShown("DrawerUndo"), "the offer is over");

        await app.DrawerMenuAsync("nas", "Delete");
        app.Invoke("DrawerQuestionYes");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "deleted nas", Short, "the session is deleted");
        Assert.IsTrue(app.IsShown("DrawerUndo"), "the session delete offers Undo");
        Rect message = app.Get("DrawerMessage").Current.BoundingRectangle;
        Rect undo = app.Get("DrawerUndo").Current.BoundingRectangle;
        Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
        Assert.IsTrue(
            Math.Abs(((undo.Top + undo.Bottom) / 2) - ((message.Top + message.Bottom) / 2)) <= 1,
            $"Undo is centred on the message row: {undo} vs {message}");
        Assert.IsTrue(undo.Left >= message.Right - 1, $"Undo is right of the message: {undo} after {message}");
        Assert.IsTrue(undo.Right <= drawer.Right, $"Undo is inside the drawer: {undo} in {drawer}");
        Assert.IsTrue(AppDriver.HasPasswordFor(_directory, target), "the password is not forgotten while Undo is offered");
        app.Invoke("DrawerUndo");
        await app.WaitSavedAsync("nas");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "nas is back", Short, "the session is back");
        Assert.IsTrue(AppDriver.HasPasswordFor(_directory, target), "the password came back with it");

        // A new folder is another write: it ends the offer, and a deleted
        // session without a password is not brought back by a later Undo.
        await app.DrawerMenuAsync("box", "Delete");
        app.Invoke("DrawerQuestionYes");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "deleted box", Short, "box is deleted");
        Assert.IsTrue(app.IsShown("DrawerUndo"), "box's delete offers Undo");
        app.Invoke("DrawerNewFolder");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerNewFolderField"), Short, "the new-folder field");
        app.SetValue("DrawerNewFolderField", "tmp");
        await app.TypeIntoFocusAsync(string.Empty, enter: true);
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("tmp") is not null, Short, "the tmp folder");
        Assert.IsFalse(app.IsShown("DrawerUndo"), "a new folder ends the offer");
        Assert.IsNull(app.DrawerSessionRow("box"), "and box is not brought back");

        await app.DrawerMenuAsync("nas", "Delete");
        app.Invoke("DrawerQuestionYes");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "deleted nas", Short, "deleted again");
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closes by its button");
        Assert.IsFalse(app.HasExited, "the app is alive after hiding the drawer");
        await AppDriver.WaitAsync(() => app.Find("DrawerButton") is not null, Short, "the window is reachable after the drawer closes");
        await AppDriver.WaitAsync(() => !AppDriver.HasPasswordFor(_directory, target), Short, "the offer's end forgets the password");
        await app.ShowDrawerAsync();
        Assert.IsFalse(app.IsShown("DrawerUndo"), "no Undo after the offer ended");
        Assert.IsNull(app.DrawerSessionRow("nas"), "and no nas row");
    }

    [TestMethod]
    public async Task A_bad_sessions_file_offers_its_backup()
    {
        string sessionsPath = Path.Combine(_directory, "sessions.json");
        var seed = new SavedSessionStore(sessionsPath);
        SavedSession nas = new() { Name = "nas", Host = FixtureHost.Address, Port = 2222, User = "sshtest", KeyPath = Out("client_ed25519"), Terminal = "xterm-256color" };
        SavedSession kbd = nas with { Name = "kbd" };
        seed.Save([nas]);
        seed.Save([nas, kbd]);
        File.WriteAllText(sessionsPath, "not json");
        await using AppDriver app = await StartAsync();
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage").StartsWith("saved sessions could not be read", StringComparison.Ordinal), Short, "the read error");
        Assert.IsTrue(app.IsShown("DrawerUseBackup"), "the backup is offered");
        app.Invoke("DrawerUseBackup");
        await app.WaitSavedAsync("nas");
        Assert.AreEqual("backup in use · the unreadable file is kept as sessions.json.bad", app.Text("DrawerMessage"), "the backup's message");
        Assert.AreEqual("not json", File.ReadAllText(Path.Combine(_directory, "sessions.json.bad")), "the bad file is kept");
        Assert.IsFalse(app.IsShown("DrawerUseBackup"), "the offer is over");
    }

    [TestMethod]
    public async Task A_crash_offers_to_reopen_its_tabs()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "one", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "two", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "tabs.json"), """{"version":1,"tabs":[{"session":"one"},{"session":"two"}]}""");
        var gone = new SavedSession
        {
            Name = "gone",
            Host = FixtureHost.Address,
            Port = 2222,
            User = "sshtest",
            Auth = SavedSessionAuth.Password,
            Terminal = "xterm-256color",
        };
        string goneTarget = $"sshtest@{FixtureHost.Address}:2222";
        AppDriver.SavePasswordFor(_directory, goneTarget, Password);
        string windowPath = Path.Combine(_directory, "window.json");
        WindowPlacement.Save(
            new WindowPlacement(100, 100, 1280, 840, false) { ForgetAtStart = SavedSessionStore.ToJson(gone) },
            windowPath);
        string crashDirectory = Path.Combine(_directory, "crash");
        Directory.CreateDirectory(crashDirectory);
        string report = Path.Combine(crashDirectory, "crash-20261209-101500.txt");
        File.WriteAllText(report, "any text");
        var env = new Dictionary<string, string> { ["SSH_CRASH_DIR"] = crashDirectory };
        await using (AppDriver app = await StartAsync(env))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            string notice = app.Text("ConfirmText");
            Assert.AreEqual(
                $"the last session ended with an error · 2 tabs were open · report in {report}",
                notice,
                "the notice counts the recorded tabs");
            Assert.AreEqual("Reopen 2 Tabs", app.Get("ConfirmYesButton").Current.Name, "the action reopens them");
            Assert.AreEqual("Open Folder", app.Get("ConfirmMore1").Current.Name, "and the report can be opened");
            Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "the offer has no Cancel");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the two tabs reopen");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(app.Pills()[index]);
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"tab {index} connects");
            }

            Assert.IsNull(app.Find("ConnectDialog"), "the start opens no empty form");
            Assert.IsFalse(AppDriver.HasPasswordFor(_directory, goneTarget), "the pending removal is done");
            Assert.IsNull(WindowPlacement.Load(windowPath)!.ForgetAtStart, "the removal is done once and not written back");
        }

        await using (AppDriver app = await StartAsync(env))
        {
            // The notice is raised when the window is first drawn, and the start
            // waits for its answer before it opens anything; with saved sessions
            // and no startup tabs the start ends in the drawer's launcher. Once
            // that is shown, the window below covers a notice's own arrival
            // rather than the launch (vetting L-11).
            try
            {
                await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the start's launcher");
            }
            catch (TimeoutException)
            {
                Assert.IsFalse(app.IsShown("ConfirmText"), "the same report is offered once");
                throw;
            }

            await AppDriver.PauseAsync(1000); // negative window, anchored on the launcher
            Assert.IsFalse(app.IsShown("ConfirmText"), "the same report is offered once");
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_crash_writes_a_report_and_the_next_start_says_so()
    {
        string crashDirectory = Path.Combine(_directory, "crash");
        var crashEnv = new Dictionary<string, string>
        {
            ["SSH_TEST_CRASH"] = "ui",
            ["SSH_CRASH_DIR"] = crashDirectory,
        };
        await using (AppDriver app = await StartAsync(crashEnv))
        {
            await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(10), "the crash to end the app");
            Assert.AreEqual(3, app.ExitCode, "the fatal exit code");
        }

        string[] reports = Directory.GetFiles(crashDirectory, "crash-*.txt");
        Assert.AreEqual(1, reports.Length, "one report");
        string reportText = File.ReadAllText(reports[0]);
        StringAssert.Contains(reportText, "InvalidOperationException");
        Assert.IsFalse(reportText.Contains(Password, StringComparison.Ordinal), "no password in the report");

        var noticeEnv = new Dictionary<string, string> { ["SSH_CRASH_DIR"] = crashDirectory };
        // A report older than 30 days goes at the next start; a recent one and
        // this start's own report stay (Task 2).
        string oldReport = Path.Combine(crashDirectory, "crash-20250101-000000.txt");
        File.WriteAllText(oldReport, "old report");
        File.SetLastWriteTimeUtc(oldReport, DateTime.UtcNow.AddDays(-40));
        string recentReport = Path.Combine(crashDirectory, "crash-20261210-000000.txt");
        File.WriteAllText(recentReport, "recent report");
        File.SetLastWriteTimeUtc(recentReport, DateTime.UtcNow.AddDays(-1));
        await using (AppDriver app = await StartAsync(noticeEnv))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            string notice = app.Text("ConfirmText");
            StringAssert.Contains(notice, "the last session ended with an error · report in");
            Assert.IsTrue(notice.Contains(reports[0], StringComparison.Ordinal));
            Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a notice has one action");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the crash notice");
            await AppDriver.WaitAsync(
                () => !File.Exists(oldReport),
                Short,
                "the report older than 30 days is recycled at start");
            Assert.IsTrue(File.Exists(recentReport), "a report younger than 30 days stays");
            Assert.IsTrue(File.Exists(reports[0]), "the report this start noticed stays");
        }

        await using (AppDriver app = await StartAsync(noticeEnv))
        {
            // The notice is raised when the window is first drawn, and the start
            // waits for its answer before it opens anything; with no saved
            // sessions the start ends in the connection dialog. Once that is
            // up, the window below covers a notice's own arrival rather than
            // the launch (vetting L-11).
            try
            {
                await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the start's connection dialog");
            }
            catch (TimeoutException)
            {
                Assert.IsFalse(app.IsShown("ConfirmText"), "the same report is noticed only once");
                throw;
            }

            await AppDriver.PauseAsync(1000); // negative window, anchored on the dialog
            Assert.IsFalse(app.IsShown("ConfirmText"), "the same report is noticed only once");
        }

        // A settings file with one bad value: the start says what was not
        // read, keeps the file aside, and the rest of it is in use.
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "terminalFontSize": 99, "terminalFont": "Consolas" }""");
        await using (AppDriver app = await StartAsync(noticeEnv))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the settings notice");
            Assert.AreEqual(
                "settings.json: terminalFontSize not read · its default is in use · the file is kept as settings.json.bad",
                app.Text("ConfirmText"),
                "the notice names the value that was not read");
            Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a notice has one action");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the settings notice");
            Assert.IsTrue(File.Exists(Path.Combine(_directory, "settings.json.bad")), "the file is kept beside it");
            await app.OpenSettingsAsync();
            Assert.AreEqual("Consolas", app.ComboSelection("TerminalFontCombo"), "the rest of the file is kept");
        }
    }

    [TestMethod]
    public async Task Settings_card_keeps_its_actions_in_view()
    {
        await using AppDriver app = await StartAsync();
        app.Resize(900, 520);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
        app.Invoke("SettingsPageTerminal");
        await AppDriver.WaitAsync(() => app.IsShown("WordDelimitersField"), Short, "the Terminal page");

        // The page is taller than the content area at the minimum window: it
        // scrolls under the rule, and the action row stays on screen.
        Assert.IsFalse(app.Get("ApplySettingsButton").Current.IsOffscreen, "Apply at 900 × 520");
        Assert.IsFalse(app.Get("CancelSettingsButton").Current.IsOffscreen, "Cancel at 900 × 520");
        Assert.IsFalse(app.Get("WordDelimitersField").Current.IsOffscreen, "the first field");

        AutomationElement scroll = app.Get("FormScroll");
        var pattern = (ScrollPattern)scroll.GetCurrentPattern(ScrollPattern.Pattern);
        Assert.IsTrue(pattern.Current.VerticallyScrollable, "the form scrolls at 900 × 520");
        Assert.IsTrue(pattern.Current.VerticalScrollPercent < 100, "the form starts at the top");
        pattern.SetScrollPercent(ScrollPattern.NoScroll, 100);
        await AppDriver.WaitAsync(
            () => pattern.Current.VerticalScrollPercent >= 99,
            Short,
            "the form scrolled to the bottom");
        Assert.IsFalse(app.Get("ApplySettingsButton").Current.IsOffscreen, "Apply after scrolling");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the saved message");
        Assert.IsFalse(app.Get("SettingsMessage").Current.IsOffscreen, "the message row at 900 × 520");

        // The saved message has a row of its own: outside the scrolled form,
        // and above the action row.
        Rect message = app.Get("SettingsMessage").Current.BoundingRectangle;
        Rect form = app.Get("FormScroll").Current.BoundingRectangle;
        Rect apply = app.Get("ApplySettingsButton").Current.BoundingRectangle;
        // Every field is inside the scrolled form, which clips them: a field's
        // own bounds go on below it when it is scrolled out of view.
        Assert.IsFalse(
            message.IntersectsWith(form),
            $"the saved message {message} overlaps the form {form} (Apply is {apply})");
        // SCREENS.md 7.5: the message line sits above the action row, under the rule.
        Assert.IsTrue(
            message.Bottom <= apply.Top,
            $"the saved message {message} is not above the action row (Apply is {apply})");

        // A short page does not scroll through the tallest page's room (PLAN.md 5;
        // the user, 2026-12-13: at a small window Files and Commands scrolled off).
        // Each wait is on a state that is false on the Terminal page before the switch.
        app.Invoke("SettingsPageFiles");
        await AppDriver.WaitAsync(
            () => app.IsShown("EditorField") && !pattern.Current.VerticallyScrollable,
            Short,
            "the Files page, which does not scroll at 900 × 520");
        app.Invoke("SettingsPageTerminal");
        await AppDriver.WaitAsync(() => pattern.Current.VerticallyScrollable, Short, "the Terminal page scrolls again");

        // Another page is shown from its top, not at the last page's offset (the
        // user, 2026-12-13). Connections is taller than the area here too.
        pattern.SetScrollPercent(ScrollPattern.NoScroll, 100);
        await AppDriver.WaitAsync(() => pattern.Current.VerticalScrollPercent >= 99, Short, "Terminal scrolled to its bottom");
        app.Invoke("SettingsPageConnections");
        await AppDriver.WaitAsync(
            () => app.IsShown("KeepAliveDefaultField") && pattern.Current.VerticallyScrollable && pattern.Current.VerticalScrollPercent <= 0.5,
            Short,
            "the Connections page, shown from its top");
        app.Invoke("SettingsPageCommands");
        await AppDriver.WaitAsync(
            () => app.IsShown("SettingsCommands") && !pattern.Current.VerticallyScrollable,
            Short,
            "the Commands page, which does not scroll at 900 × 520");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Settings_ok_apply_cancel_and_defaults()
    {
        await using AppDriver app = await StartAsync();
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");

        // OK saves and closes.
        app.SetValue("ClickDriftField", "40");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after OK");
        Assert.AreEqual(40, SavedClickDrift(app), "OK saved the click drift");

        // Escape with a drop-down open closes the drop-down, not Settings, and
        // keeps the unsaved edit (vetting J-1).
        await app.OpenSettingsAsync();
        app.SetValue("ClickDriftField", "41");
        app.Invoke("SettingsPageAppearance");
        await AppDriver.WaitAsync(() => app.Find("ColorSchemeCombo") is not null, Short, "the appearance page");
        AutomationElement scheme = app.Get("ColorSchemeCombo");
        ((ExpandCollapsePattern)scheme.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        await AppDriver.WaitAsync(
            () => app.Find("ColorSchemeCombo") is { } open &&
                ((ExpandCollapsePattern)open.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState == ExpandCollapseState.Expanded,
            Short,
            "the scheme drop-down is open");
        await app.ChordAsync(0x1B);
        await AppDriver.WaitAsync(
            () =>
            {
                if (app.Find("ColorSchemeCombo") is not { } combo)
                {
                    return true; // the dialog went: the assertion below says so
                }

                return ((ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState == ExpandCollapseState.Collapsed;
            },
            Short,
            "the Escape closes the drop-down");
        Assert.IsTrue(app.IsShown("SettingsCard"), "Escape closed the drop-down, not Settings");
        Assert.AreEqual("41", app.Value("ClickDriftField"), "the unsaved edit is kept");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after the drop-down leg");

        // Defaults fills the built-in values but writes nothing; Cancel closes
        // without saving, so the saved 40 is untouched.
        await app.OpenSettingsAsync();
        app.SetValue("BellToneField", "440");
        app.SetValue("BellLengthField", "300");
        app.Invoke("DefaultsSettingsButton");
        Assert.AreEqual("5", app.Value("ClickDriftField"), "Defaults fills the built-in click drift");
        Assert.AreEqual("800", app.Value("BellToneField"), "Defaults fills the built-in tone");
        Assert.AreEqual("120", app.Value("BellLengthField"), "and its length");
        Assert.AreEqual(string.Empty, app.Value("LogFolderField"), "Defaults empties the log folder");
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "LogTimestampsCheck"), "Defaults unticks timestamps");
        Assert.AreEqual(40, SavedClickDrift(app), "Defaults writes nothing");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after Cancel");
        Assert.AreEqual(40, SavedClickDrift(app), "Cancel writes nothing");

        // The window is reused now: a reopen fills the saved values again, so
        // the 5 that Defaults filled before Cancel never shows.
        await app.OpenSettingsAsync();
        Assert.AreEqual("40", app.Value("ClickDriftField"), "a reopened Settings shows the saved click drift, not the cancelled edit");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after the reopen");

        // A refused tone keeps the card open, switches to Terminal and focuses the field.
        await app.OpenSettingsAsync();
        // Play refuses a bad length as Save would: the message and the field.
        app.SetValue("BellLengthField", "5");
        app.SetValue("BellToneField", "800");
        Assert.IsFalse(app.Get("BellLengthField").Current.HasKeyboardFocus, "the length isn't focused before Play");
        app.Invoke("PlayBellToneButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "bell length must be 20–1000 ms", Short, "Play refuses a bad length");
        await app.WaitFocusAsync("BellLengthField", "Play's refusal focuses the length");
        app.SetValue("BellLengthField", "120");
        app.SetValue("BellToneField", "99");
        app.Invoke("SettingsPageAppearance");
        Assert.IsFalse(app.IsShown("BellToneField"), "the tone is on the Terminal page");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "bell tone must be 200–4000 Hz", Short, "the tone's refusal");
        await app.WaitFocusAsync("BellToneField", "a refused tone selects its page and its field");
        app.SetValue("BellToneField", "800");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the tone's card closes");

        // A refused value keeps the card open, with its message and the field.
        await app.OpenSettingsAsync();
        app.SetValue("TerminalFontSizeField", "99");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "font size must be 6–36", Short, "the refusal");
        Assert.IsTrue(app.IsShown("SettingsCard"), "a refused OK leaves the card open");

        // Apply saves and stays open; Escape then closes.
        app.SetValue("TerminalFontSizeField", "10");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
        Assert.IsTrue(app.IsShown("SettingsCard"), "Apply leaves the card open");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "Escape closes the card");

        // Reopened after a close: the last open's message is cleared and the
        // saved values are filled again.
        await app.OpenSettingsAsync();
        Assert.AreEqual(string.Empty, app.Text("SettingsMessage"), "no message from the last open is left");
        Assert.AreEqual("10", app.Value("TerminalFontSizeField"), "the saved font size is filled again");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after the second reopen");

        static int SavedClickDrift(AppDriver app)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath));
            return document.RootElement.GetProperty("clickDriftPixels").GetInt32();
        }
    }

    [TestMethod]
    public async Task A_window_that_starts_maximized_keeps_its_edges_on_screen()
    {
        File.WriteAllText(Path.Combine(_directory, "window.json"), """{"Left":100,"Top":100,"Width":1000,"Height":600,"Maximized":true}""");
        await using AppDriver app = await StartAsync();
        Rect work = app.WorkArea();
        await AppDriver.WaitAsync(() => app.Find("CloseButton") is { } close && !close.Current.BoundingRectangle.IsEmpty, Short, "the caption is drawn");
        Rect close = app.Find("CloseButton")!.Current.BoundingRectangle;
        Rect drawer = app.Find("DrawerButton")!.Current.BoundingRectangle;
        Assert.AreEqual("Restore", app.Find("MaximizeButton")!.Current.Name, "a maximized window offers Restore");
        Assert.IsTrue(close.Right <= work.Right + 1 && close.Top >= work.Top - 1, $"the close button is on screen: {close} in {work}");
        Assert.IsTrue(drawer.Left >= work.Left - 1, $"the left edge is on screen: {drawer} in {work}");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_window_comes_back_where_it_was()
    {
        File.WriteAllText(Path.Combine(_directory, "window.json"), """{"Left":100,"Top":100,"Width":1000,"Height":600,"Maximized":false}""");
        await using (AppDriver app = await StartAsync())
        {
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Rect bounds = app.Window.Current.BoundingRectangle;
            Assert.AreEqual(100 * scale, bounds.Left, 2, "the saved left");
            Assert.AreEqual(100 * scale, bounds.Top, 2, "the saved top");
            Assert.AreEqual(1000 * scale, bounds.Width, 2, "the saved width");
            Assert.AreEqual(600 * scale, bounds.Height, 2, "the saved height");

            // Physical pixels: UI Automation's Resize takes them too, and at
            // 150% an unscaled 1100 is below the window's minimum width.
            app.ResizeWhileModal((int)Math.Round(1100 * scale), (int)Math.Round(650 * scale));
            await AppDriver.WaitAsync(
                () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (1100 * scale)) <= 2,
                Short,
                "the resized window");
            app.Close();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
        }

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "window.json"))))
        {
            Assert.AreEqual(1100, document.RootElement.GetProperty("Width").GetDouble(), 2);
            Assert.AreEqual(650, document.RootElement.GetProperty("Height").GetDouble(), 2);
        }

        await using (AppDriver app = await StartAsync())
        {
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Assert.AreEqual(1100 * scale, app.Window.Current.BoundingRectangle.Width, 2, "the second start uses the saved size");
            Assert.AreEqual(650 * scale, app.Window.Current.BoundingRectangle.Height, 2, "the second start uses the saved height");
        }
    }

    [TestMethod]
    public async Task Minimum_window_fits_the_connect_row_and_status_line()
    {
        await using AppDriver app = await StartAsync();
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("EnvironmentField"), Short, "the advanced options");
        app.SetValue("EnvironmentField", "FKSHH_NOT_ACCEPTED=1");
        using var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        taken.Start();
        int takenPort = ((System.Net.IPEndPoint)taken.LocalEndpoint).Port;
        await app.SetFormForwardsAsync($"L {takenPort}:127.0.0.1:2222");
        _ = await app.ConnectAsync(Modern, password: Password);
        {
            // UI Automation works in physical pixels; the window minimum is in DIPs.
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            app.Resize(1, 1);
            await AppDriver.WaitAsync(
                () => Math.Abs(app.Window.Current.BoundingRectangle.Width - (900 * scale)) <= 2,
                Short,
                "the minimum width");
            await AppDriver.WaitAsync(
                () => Math.Abs(app.Window.Current.BoundingRectangle.Height - (520 * scale)) <= 2,
                Short,
                "the minimum height");
            Rect window = app.Window.Current.BoundingRectangle;
            Note($"smallest window: {window.Width / scale:0}×{window.Height / scale:0} DIP at {scale * 100:0}%");
            Assert.AreEqual(900, window.Width / scale, 2, "minimum width");
            Assert.AreEqual(520, window.Height / scale, 2, "minimum height");
            void Inside(params string[] ids)
            {
                foreach (string id in ids)
                {
                    Rect bounds = app.Get(id).Current.BoundingRectangle;
                    Assert.IsTrue(bounds.Width > 0 && window.Contains(bounds), $"{id} {bounds} is outside the window {window}");
                }
            }

            Inside("StatusLine");
            string status = app.Text("StatusLine");
            string help = app.Get("StatusLine").Current.HelpText;
            Note($"status at 900 px: {status}");
            Assert.IsTrue(status.Length > 80, "the long status line is still the full text (ellipsized on screen)");
            StringAssert.StartsWith(status, "connected · ", "the visible line starts with the host");
            StringAssert.Contains(status, " · env not accepted", "the refused variable is visible before the details");
            Assert.IsTrue(status.IndexOf("fwd failed", StringComparison.Ordinal) is >= 0 and < 120, "the failed forward is in the first 120 characters");
            Assert.IsFalse(status.Contains("SHA256:", StringComparison.Ordinal), "the visible line carries no fingerprint");
            StringAssert.Matches(help, new System.Text.RegularExpressions.Regex("SHA256:[A-Za-z0-9+/=]{40,}"), "the whole fingerprint is in HelpText");
            Assert.IsTrue(help.Length > status.Length, "the whole line is in HelpText");

            await app.ExitAsync();
            await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("TargetField"), Short, "the connect row in the dialog");
            Inside("TargetField", "AuthCombo", "ConnectButton", "SaveSessionButton", "StatusLine");
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    private static string OneSession(string name, string user, string auth, string keyPath = "", string terminal = "xterm-256color", string folder = "") =>
        JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new[] { new { name, folder, host = FixtureHost.Address, port = 2222, user, auth, keyPath, terminal } },
        });

    private static string TwoSessions(string first, string second)
    {
        object Session(string name) => new
        {
            name,
            folder = "",
            host = FixtureHost.Address,
            port = 2222,
            user = "sshtest",
            auth = "key",
            keyPath = Out("client_ed25519"),
            terminal = "xterm-256color",
        };

        return JsonSerializer.Serialize(new { version = 2, sessions = new[] { Session(first), Session(second) } });
    }

    /// <summary>The fixture's known host line, so a test that connects at startup is not asked.</summary>
    private static string KnownHostLine(int port = 2222)
    {
        string[] parts = File.ReadAllText(Out("host_ed25519.pub")).Split(' ');
        return $"[{FixtureHost.Address}]:{port} {parts[0]} {parts[1]}\n";
    }

    /// <summary>The host field is an editable combo box: the focus is in its text box.</summary>
    private static Task WaitHostFieldFocusAsync(AppDriver app) =>
        AppDriver.WaitAsync(
            () => AutomationElement.FocusedElement is { } focused &&
                (focused.Current.AutomationId == "TargetField" ||
                 TreeWalker.ControlViewWalker.GetParent(focused)?.Current.AutomationId == "TargetField"),
            Short,
            "the host field to have the focus");

    private static void ToggleFolder(AppDriver app, string name)
    {
        AutomationElement row = app.DrawerFolderRow(name)
            ?? throw new InvalidOperationException($"folder {name} is not in the drawer");
        AutomationElement toggle = row.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderToggle"))
            ?? throw new InvalidOperationException($"folder {name} has no toggle");
        ((TogglePattern)toggle.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
    }

    [TestMethod]
    public async Task A_refused_key_asks_for_the_password_like_ssh()
    {
        await using AppDriver app = await StartAsync();
        // The host key is a valid key the server does not accept for login.
        _ = await app.ConnectAsync(Modern, keyPath: Out("host_ed25519"), expectConnected: false);
        StringAssert.StartsWith(app.Text("MessageLine"), "authentication failed: the server refused the key");
        StringAssert.EndsWith(app.Text("MessageLine"), " · enter the password");
        Assert.AreEqual("password", app.ComboSelection("AuthCombo"));
        Assert.IsTrue(app.IsShown("PasswordField"), "the password box is in place of the key");
        await app.WaitFocusAsync("PasswordField", "the password box has the focus");

        app.SetValue("PasswordField", Password);
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Copy_and_paste_work_like_securecrt()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            DataObject? original = SnapshotClipboard();
            try
            {
                await page.RunAsync("clear; printf 'alpha%s beta-gamma pi5.lan delta\\n' ''");
                await page.WaitForAsync("alpha beta-gamma pi5.lan delta");

                // Copy at once: Shift+click and Shift+double-click take the word,
                // split at SecureCRT's delimiters; Shift+drag the range.
                (double bx, double by) = page.CellCenter("beta-gamma", 1);
                Assert.AreEqual("beta", await CopiedByAsync(
                    async () =>
                    {
                        await page.MouseAsync(Term.WmLButtonDown, bx, by, 1 | 4);
                        await page.MouseAsync(Term.WmLButtonUp, bx, by, 4);
                    },
                    "Shift+click"));
                (double dx, double dy) = page.CellCenter("delta", 2);
                // Quick: its release is in the queue while the word is being picked,
                // and must still be the one swallowed, not the drag's below.
                Assert.AreEqual("delta", await CopiedByAsync(() => page.DoubleClickAsync(dx, dy, shift: true, quick: true), "Shift+double-click"));
                (double fromX, double fromY) = page.CellCenter("alpha", 0);
                (double toX, double toY) = page.CellCenter("beta-gamma", 10); // the space after: the cell under the pointer is not selected
                Assert.AreEqual("alpha beta-gamma", await CopiedByAsync(() => page.ShiftDragAsync(fromX, fromY, toX, toY), "Shift+drag"));

                // The drag left its selection on screen. The first right press
                // confirms the copy by clearing the marker and pastes nothing;
                // the next right press pastes.
                Assert.AreEqual("alpha beta-gamma", page.SelectionText().Trim(), "the drag's selection");
                (double rx, double ry) = page.CellCenter("delta", 0);
                SetClipboardText("echo r-$((5+5))");
                await page.RightClickAsync(rx, ry, shift: true);
                await AppDriver.WaitAsync(() => page.SelectionText().Length == 0, Short, "the first Shift+right-click clears the selection");
                await AppDriver.PauseAsync(500);
                Assert.IsFalse(await page.ContainsAsync("echo r-"), "the clearing press does not paste");
                Assert.AreEqual("alpha beta-gamma", ClipboardText()?.Trim(), "the press confirmed the marked text's copy");

                // A plain right-click pastes by default.
                SetClipboardText("echo r-$((5+5))");
                await page.RightClickAsync(rx, ry);
                await page.EnterAsync();
                await page.WaitForAsync("r-10");

                // Turned off, a plain right-click does not paste.
                await app.OpenSettingsAsync();
                await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
                Toggle(app, "RightClickPastesCheck");
                app.Invoke("ApplySettingsButton");
                await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "right-click paste off");
                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("RightClickPastesCheck"), Short, "back to the tab");
                SetClipboardText("echo w-$((7+8))");
                await page.RightClickAsync(rx, ry);
                await AppDriver.PauseAsync(500);
                Assert.IsFalse(await page.ContainsAsync("echo w-"), "with the setting off, a plain right-click does not paste");

                // Shift+right-click still pastes, one line at once.
                SetClipboardText("echo q-$((2+3))");
                await page.RightClickAsync(rx, ry, shift: true);
                await page.EnterAsync();
                await page.WaitForAsync("q-5");
                CollectionAssert.Contains(page.Text().Split('\n'), "q-5", "pasted once, by the Shift+right-click");

                // More than one line: the paste box, edited, then Paste. Bracketed,
                // so nothing runs until Enter.
                SetClipboardText("echo m-$((1+1))\necho n-$((2+2))");
                await page.RightClickAsync(rx, ry, shift: true);
                AutomationElement box = await PasteBoxAsync(app);
                StringAssert.StartsWith(app.Find("PasteBoxTitle")!.Current.Name, "paste 2 lines");
                var value = (ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern);
                Assert.AreEqual("echo m-$((1+1))\necho n-$((2+2))", value.Current.Value.ReplaceLineEndings("\n"));
                value.SetValue("echo m-$((1+1))\r\necho n-$((3+3))");
                AppDriver.Click(app.Find("PasteBoxPaste")!);
                await AppDriver.WaitAsync(() => app.Find("PasteBoxText") is null, Short, "the box closes");
                await page.WaitForAsync("echo m-");

                // A negative check: give a wrongly executed line time to print.
                await AppDriver.PauseAsync(500);
                Assert.IsFalse(await page.ContainsAsync("n-6"), "a pasted line break must not execute");
                await page.EnterAsync();
                await page.WaitForAsync("n-6");
                Assert.IsTrue(await page.ContainsAsync("m-2"));

                // Cancel sends nothing.
                SetClipboardText("echo c-$((4+4))\necho d-$((5+5))");
                await page.RightClickAsync(rx, ry, shift: true);
                _ = await PasteBoxAsync(app);
                AppDriver.Click(app.Find("PasteBoxCancel")!);
                await AppDriver.WaitAsync(() => app.Find("PasteBoxText") is null, Short, "Cancel closes the box");
                await page.RunAsync("echo after-$((2*3))");
                await page.WaitForAsync("after-6");
                Assert.IsFalse(await page.ContainsAsync("c-8"), "Cancel pastes nothing");

                // All three are settings: only a space as delimiter, a plain
                // right-click that pastes, and multi-line pastes sent straight.
                await app.OpenSettingsAsync();
                await AppDriver.WaitAsync(() => app.IsShown("WordDelimitersField"), Short, "the settings card");
                app.SetValue("WordDelimitersField", " ");
                Toggle(app, "RightClickPastesCheck");
                Toggle(app, "EditMultiLinePasteCheck");
                app.Invoke("ApplySettingsButton");
                await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
                using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
                {
                    Assert.AreEqual(" ", document.RootElement.GetProperty("wordDelimiters").GetString());
                    Assert.IsTrue(document.RootElement.GetProperty("rightClickPastes").GetBoolean());
                    Assert.IsFalse(document.RootElement.GetProperty("editMultiLinePaste").GetBoolean());
                }

                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("WordDelimitersField"), Short, "back to the tab");
                await page.RunAsync("clear; printf 'host%s pi5.lan:22/x-y end\\n' ''");
                await page.WaitForAsync("host pi5.lan:22/x-y end");
                (double px, double py) = page.CellCenter("pi5.lan", 2);
                Assert.AreEqual("pi5.lan:22/x-y", await CopiedByAsync(() => page.DoubleClickAsync(px, py), "double-click"));

                (double ex, double ey) = page.CellCenter("end", 0);
                Assert.AreEqual("pi5.lan:22/x-y", page.SelectionText().Trim(), "the double-click's selection");
                await page.RightClickAsync(ex, ey);
                await AppDriver.WaitAsync(() => page.SelectionText().Length == 0, Short, "the first plain right-click clears the selection");
                await AppDriver.PauseAsync(700);
                Assert.AreEqual("pi5.lan:22/x-y", ClipboardText()?.Trim(), "the clearing press re-copied the selection");
                Assert.IsNull(app.Find("PasteBoxText"), "the clearing press opens no box");

                // The plain right-click that pastes: nothing is selected now.
                SetClipboardText("echo s-$((6+6))\necho t-$((7+7))");
                await page.RightClickAsync(ex, ey);
                // The pasted line is the positive signal; the box and the
                // "not executed" checks follow it (vetting L-9).
                await page.WaitForAsync("echo s-");
                // Negative window, anchored on the pasted echo: a second line
                // run wrongly would print t-14 after it (vetting L-9).
                await AppDriver.PauseAsync(500);
                Assert.IsNull(app.Find("PasteBoxText"), "no box, the setting sends it straight");
                Assert.IsTrue(await page.ContainsAsync("echo s-"), "the paste reached the terminal");
                Assert.IsFalse(await page.ContainsAsync("t-14"), "still bracketed");
                await page.EnterAsync();
                await page.WaitForAsync("t-14");
            }
            finally
            {
                RestoreClipboard(original);
            }
        }
    }

    [TestMethod]
    public async Task The_paste_box_takes_the_keyboard()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            DataObject? original = SnapshotClipboard();
            try
            {
                await page.RunAsync("cat > /tmp/paste-$$.txt");
                SetClipboardText("one\ntwo");
                await app.ChordAsync(
                    0x56,
                    ctrl: true,
                    shift: true,
                    until: () => app.Find("PasteBoxText") is not null); // Ctrl+Shift+V
                AutomationElement box = await PasteBoxAsync(app);
                Assert.AreEqual(
                    PasteBoxWindow(app),
                    app.FocusedHwnd(),
                    "the paste box's window has the focus");
                Assert.IsTrue(app.Get("PasteBoxPaste").Current.HasKeyboardFocus, "Paste is pre-selected");

                await app.KeyAsync(0x0D);
                await AppDriver.WaitAsync(
                    () => app.Find("PasteBoxText") is null,
                    Short,
                    "Enter pastes");

                // cat's last line has no line terminator: Enter completes it,
                // then Ctrl+D is the only EOF the shell never sees.
                await page.EnterAsync();
                await page.CtrlAsync('d');
                await page.RunAsync("echo cat-done-$((1+1))");
                await page.WaitForAsync("cat-done-2");
                await page.RunAsync(
                    "echo one-$(grep -c '^one$' /tmp/paste-$$.txt) two-$(grep -c '^two$' /tmp/paste-$$.txt)");
                await page.WaitForAsync("one-1 two-1");

                await page.RunAsync("cat > /tmp/paste-$$.txt");
                SetClipboardText("three\nfour");
                await app.ChordAsync(
                    0x56,
                    ctrl: true,
                    shift: true,
                    until: () => app.Find("PasteBoxText") is not null); // Ctrl+Shift+V
                box = await PasteBoxAsync(app);
                box.SetFocus();
                await app.KeyAsync(0x0D);
                // The posted Enter may still be queued: wait for the third line
                // rather than read once (vetting L-10).
                await AppDriver.WaitAsync(
                    () => ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).Current.Value
                        .ReplaceLineEndings("\n").Split('\n').Length == 3,
                    Short,
                    "Enter in the text adds a line");
                Assert.IsNotNull(app.Find("PasteBoxText"), "Enter in the text adds a line");
                string edited = ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
                Assert.AreEqual(
                    3,
                    edited.ReplaceLineEndings("\n").Split('\n').Length,
                    "Enter in the text adds a line");
                await app.ChordAsync(0x0D, ctrl: true);
                await AppDriver.WaitAsync(
                    () => app.Find("PasteBoxText") is null,
                    Short,
                    "Ctrl+Enter pastes");

                await page.EnterAsync();
                await page.CtrlAsync('d');
                await page.RunAsync("echo cat-done-$((2+2))");
                await page.WaitForAsync("cat-done-4");
                await page.RunAsync(
                    "echo three-$(grep -c '^three$' /tmp/paste-$$.txt) four-$(grep -c '^four$' /tmp/paste-$$.txt)");
                await page.WaitForAsync("three-1 four-1");
                await page.CtrlAsync('c');

                // Escape closes the paste box and sends nothing.
                SetClipboardText("pasted-x-7\npasted-y-7");
                await app.ChordAsync(
                    0x56,
                    ctrl: true,
                    shift: true,
                    until: () => app.Find("PasteBoxText") is not null); // Ctrl+Shift+V
                _ = await PasteBoxAsync(app);
                await app.KeyAsync(0x1B);
                await AppDriver.WaitAsync(
                    () => app.Find("PasteBoxText") is null,
                    Short,
                    "Escape cancels the box");

                // A paste would sit in the shell's line editor; clear it so its
                // echo is the only trace left on screen.
                await page.CtrlAsync('c');
                await page.RunAsync("echo esc-$((40+2))");
                await page.WaitForAsync("esc-42");
                Assert.IsFalse(page.Text().Contains("pasted-", StringComparison.Ordinal), "Escape sent nothing");
                Assert.AreEqual(page.Hwnd, app.FocusedHwnd(), "the terminal has the keyboard again");
            }
            finally
            {
                RestoreClipboard(original);
            }
        }
    }

    /// <summary>The top-level window the paste box is in.</summary>
    private static IntPtr PasteBoxWindow(AppDriver app)
    {
        foreach (IntPtr hwnd in app.TopLevelWindows())
        {
            try
            {
                if (AutomationElement.FromHandle(hwnd).FindFirst(
                        TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "PasteBoxText")) is not null)
                {
                    return hwnd;
                }
            }
            catch (ElementNotAvailableException)
            {
                // Closed while looking.
            }
        }

        Assert.Fail("the paste box's window is not found");
        return IntPtr.Zero;
    }

    /// <summary>The paste box's text field, once it shows.</summary>
    private static async Task<AutomationElement> PasteBoxAsync(AppDriver app)
    {
        AutomationElement? box = null;
        await AppDriver.WaitAsync(() => (box = app.Find("PasteBoxText")) is not null, Short, "the paste box");
        return box!;
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Saved_password_connects_and_a_refused_one_asks()
    {
        await using AppDriver app = await StartAsync();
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

    [TestMethod]
    public async Task The_editor_forgets_a_saved_password_at_once()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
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

    [TestMethod]
    public async Task A_settings_write_failure_keeps_the_offer_and_the_app()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("pw", "sshtest", "password"));
        string blocked = Path.Combine(_directory, "settings-blocked");
        Directory.CreateDirectory(blocked);
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_SETTINGS"] = blocked });
        await app.OpenSavedAsync("pw");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:", Short);
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the login");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer");

        app.Get("SaveOfferNever").SetFocus();
        app.Invoke("SaveOfferNever");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("settings could not be saved", StringComparison.Ordinal),
            Short,
            "the failed settings write is reported");
        Assert.IsFalse(app.HasExited, "the app is still up after the failed write");
        Assert.IsTrue(app.IsShown("SaveOfferSave"), "the offer stays because nothing was stored");
    }

    [TestMethod]
    public async Task A_failed_startup_tab_opens_no_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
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

    [TestCategory("Release")]
    [TestMethod]
    public async Task Command_line_errors_end_their_tabs_without_dialogs()
    {
        await using AppDriver app = await StartAsync(args: ["user:pw@example.invalid", "--bogus"]);
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 2 && app.Pills().All(pill => pill.Current.ItemStatus.Contains("failed", StringComparison.Ordinal)),
            Short,
            "two failed command-line tabs");

        Assert.AreEqual(0, app.ConnectDialogCount(), "no dialog for a command-line error");

        // The first tab's own message, before the status line is asked for it:
        // a command-line tab that never connected has no terminal to read, so
        // its status line carries it (the moved test read the status line).
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("a password cannot go on the command line", StringComparison.Ordinal),
            Short,
            "the first tab's refusal");

        // Each tab's status line shows once its click has selected it (the
        // build VM got slower than an immediate read after its update).
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("a password cannot go on the command line", StringComparison.Ordinal), Short, "the first tab's status");
        StringAssert.Contains(app.Text("StatusLine"), "a password cannot go on the command line · type it in the tab", "the first message");
        // The deleted test asserted the whole status line; a Contains would let
        // a pill or port suffix slip in.
        Assert.AreEqual(
            "a password cannot go on the command line · type it in the tab",
            app.Text("StatusLine"),
            "the refusal on the status line");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the first tab offers Reconnect");
        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("unknown option --bogus", StringComparison.Ordinal), Short, "the second tab's status");
        StringAssert.Contains(app.Text("StatusLine"), "unknown option --bogus", "the second message");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the second tab offers Reconnect");
    }
    private static void Select(AutomationElement item) =>
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();

    private static ToggleState ToggleOf(AppDriver app, string automationId) =>
        ((TogglePattern)app.Get(automationId).GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;

    private static void Toggle(AppDriver app, string automationId) =>
        ((TogglePattern)app.Get(automationId).GetCurrentPattern(TogglePattern.Pattern)).Toggle();

    /// <summary>The drawer's sessions file for <see cref="ClicksInOwnPopupsKeepThemOpenAsync"/>.</summary>
    internal static readonly string OneFolderedSession =
        $$"""{"version":4,"folders":["home"],"sessions":[{"name":"nas","folder":"home","host":"{{FixtureHost.Address}}","port":2222,"user":"sshtest","auth":"password"}]}""";

    /// <summary>
    /// A row menu and a drop-down are windows of their own. A press in one
    /// used to count as a press outside the drawer or the settings card and
    /// closed it, so Delete's question, a rename and every settings
    /// drop-down were lost to a real click. The press is posted to the
    /// popup's own window: WPF may ignore it, the overlay's filter sees it.
    /// Needs the saved session <see cref="OneFolderedSession"/>.
    /// </summary>
    internal static async Task ClicksInOwnPopupsKeepThemOpenAsync(AppDriver app)
    {
        TimeSpan wait = TimeSpan.FromSeconds(10);
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("nas") is not null, wait, "the nas row");
        IntPtr[] before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.DrawerSessionRow("nas")!);
        AutomationElement duplicate = await app.WaitMenuItemAsync("Duplicate", wait);
        IntPtr menu = await NewWindowAsync(app, before, "the row menu");
        // A close records its reason at once (the drawer may still slide out
        // while IsShown reads it): a new reason is the overlay closing.
        string closeBefore = app.LastOverlayCloseReason();
        await AppDriver.PostClickAsync(menu, duplicate);
        // The arrival's proof is the overlay's own filter having taken the
        // press, whether or not the item ran: a marker posted after the click
        // comes back through the same filters only after it (vetting L-8). A
        // press that closed the drawer fails with its reason first.
        bool taken = await app.PostedMessagesTakenAsync(Short);
        Assert.AreEqual(closeBefore, app.LastOverlayCloseReason(), "a press in the row menu closed the drawer");
        if (!taken)
        {
            AssertPostedInputTaken("the press in the row menu");
        }

        Assert.IsTrue(app.IsShown("SessionDrawer"), $"a click in the row menu closed the drawer; last overlay close: {app.LastOverlayCloseReason()}");

        await app.OpenSettingsAsync();
        AutomationElement combo = app.Get("CompressionDefaultCombo");
        before = app.TopLevelWindows();
        ((ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        IntPtr dropDown = await NewWindowAsync(app, before, "the compression drop-down");
        // The item that is not selected yet: its selection is then false
        // before the click, and true only when the click landed (vetting L-8).
        string current = app.ComboSelection("CompressionDefaultCombo");
        AutomationElement item = combo.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>()
            .FirstOrDefault(listed => listed.Current.Name != current)
            ?? throw new InvalidOperationException($"no item other than '{current}' in the compression drop-down");
        string target = item.Current.Name;
        await AppDriver.PostClickAsync(dropDown, item);
        // The arrival's proof is the same as the row menu's: a marker posted
        // after the click comes back only after the UI thread took the press.
        // A posted click does not always select a WPF drop-down's item (nightly
        // focus run, 2026-12-12), so the selection is not the proof; the card
        // staying open after the press is what L-8 checks.
        bool pressTaken = await app.PostedMessagesTakenAsync(Short);
        Assert.IsTrue(app.IsShown("SettingsCard"), "a click in the card's drop-down closed the settings card");
        if (!pressTaken)
        {
            AssertPostedInputTaken($"the click on the drop-down's '{target}'");
        }
    }

    /// <summary>
    /// A posted click whose arrival was not proven: Inconclusive only when the
    /// desktop is locked (Windows then drops posted mouse input), with that
    /// reason; on an unlocked desktop it fails (vetting L-8).
    /// </summary>
    private static void AssertPostedInputTaken(string what)
    {
        if (AppDriver.DesktopIsLocked())
        {
            Assert.Inconclusive($"{what} never arrived: the desktop is locked");
        }

        Assert.Fail($"{what} never arrived, on an unlocked desktop");
    }

    private static async Task<IntPtr> NewWindowAsync(AppDriver app, IntPtr[] before, string what)
    {
        IntPtr[] fresh = [];
        await AppDriver.WaitAsync(() => (fresh = [.. app.TopLevelWindows().Except(before)]).Length == 1, TimeSpan.FromSeconds(5), what);
        return fresh[0];
    }

    [TestMethod]
    public async Task Clicks_in_the_drawers_menus_and_the_cards_drop_downs_keep_them_open()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneFolderedSession);
        await using AppDriver app = await StartAsync();
        await ClicksInOwnPopupsKeepThemOpenAsync(app);
    }

    /// <summary>The window's tab menu, opened from its header button.</summary>
    /// <summary>
    /// The tab menu shows Full Screen only while the RDP tab is connected when
    /// it opens. A resize (maximising) makes the fixture's server reconnect a
    /// moment later, so the menu may open in that moment without the item
    /// (full gate 499: the VM's trace shows the menu opening ~1 s after the
    /// maximise; focus run 501: the menu listed the item, then closed before
    /// the click). The menu opens once the RDP pill says "on"; a menu without
    /// the item, or one that closes before the click, is opened again once the
    /// tab is back, as a user would, and a second miss fails with what it had.
    /// </summary>
    private static async Task WaitRdpReadyAsync(AppDriver app, string what) =>
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus == "on",
            TimeSpan.FromSeconds(30),
            $"the RDP tab connected, with the keyboard, before {what}");

    private static async Task<IntPtr> ClickFullScreenAsync(AppDriver app)
    {
        string first = string.Empty;
        for (int attempt = 1; ; attempt++)
        {
            await WaitRdpReadyAsync(app, attempt == 1 ? "Full Screen" : "Full Screen, again");
            (IntPtr menu, _, string[] items) = await TabMenuAsync(app);
            AutomationElement? item = null;
            if (items.Contains("Full Screen"))
            {
                // Null when the menu closed under the click: the reconnect took the keyboard.
                item = await app.WaitMenuItemOrCloseAsync(menu, "Full Screen", TimeSpan.FromSeconds(3));
            }

            if (item is not null)
            {
                AppDriver.Click(item);
                return menu;
            }

            string seen = $"[{string.Join(" | ", items)}], pill '{app.Pills()[0].Current.ItemStatus}'";
            Assert.AreEqual(1, attempt, $"the tab menu offers Full Screen once the RDP tab is back: first {first}, then {seen}");
            first = seen;
            if (app.TopLevelWindows().Contains(menu))
            {
                await CloseTabMenuAsync(app, menu);
            }

            await AppDriver.PauseAsync(1000); // the resize's reconnect starts a moment later: let it begin
        }
    }

    private static async Task<(IntPtr Handle, AutomationElement Root, string[] Items)> TabMenuAsync(AppDriver app)
    {
        IntPtr[] before = app.TopLevelWindows();
        app.Invoke("TabMenuButton");
        IntPtr menu = await NewWindowAsync(app, before, "the tab menu");
        AutomationElement root = AutomationElement.FromHandle(menu);
        string[] items = [.. root
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name)];
        return (menu, root, items);
    }

    private static async Task CloseTabMenuAsync(AppDriver app, IntPtr menu)
    {
        await AppDriver.EscapeWindowAsync(menu);
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "Escape closes the tab menu");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task The_tab_menu_acts_on_the_active_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        // The bindable "send command" key (vetting B-4): a free chord.
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """{ "keys": { "sendCommand": "Ctrl+Alt+Shift+F11" } }""");
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the first tab connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second tab connects");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "Duplicate Tab adds a third tab");
        Assert.AreEqual("b", AppDriver.PillText(app.Pills()[2]).Split(' ')[0], "the third tab duplicates the active b");
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes before its action");
        // The keyboard part below asks for Duplicate Tab on the active tab; a
        // duplicate that is still connecting has no such item. Wait for it.
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the duplicated tab connects");

        Term page = await app.ActiveTerminalAsync();
        IntPtr[] beforeMenu = app.TopLevelWindows();
        app.BringToFront();
        AutomationElement tabMenuButton = app.Get("TabMenuButton");
        Assert.IsTrue(tabMenuButton.Current.IsKeyboardFocusable, $"the tab menu button is focusable (enabled={tabMenuButton.Current.IsEnabled}, offscreen={tabMenuButton.Current.IsOffscreen}, type={tabMenuButton.Current.ControlType.ProgrammaticName}, bounds={tabMenuButton.Current.BoundingRectangle})");
        tabMenuButton.SetFocus();
        await app.KeyAsync(0x0D);
        AutomationElement duplicate = await app.WaitMenuItemAsync("Duplicate Tab", Short);
        Assert.IsNotNull(duplicate, "Enter opens the tab menu");
        IntPtr keyboardMenu = await NewWindowAsync(app, beforeMenu, "the keyboard-opened tab menu");
        await AppDriver.EscapeWindowAsync(keyboardMenu);
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(keyboardMenu), Short, "Escape closes the keyboard-opened menu");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "Escape returns the keyboard to the terminal");

        // Activate a, then close it from the menu: a is gone and b's tabs remain.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a active");
        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Close Tab", Short));
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmYesButton"), Short, "closing a connected tab asks");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "a is closed");
        Assert.IsTrue(app.Pills().All(pill => AppDriver.PillText(pill).Split(' ')[0] == "b"), "only b's tabs remain");

        // The bound "send command" key opens the tab menu's Send Command
        // submenu (vetting B-4). With no saved commands, Edit Commands… is
        // the submenu's item.
        await app.ChordAsync(0x7A, ctrl: true, alt: true, shift: true);
        AutomationElement? sendItem = null;
        try
        {
            sendItem = await app.WaitMenuItemAsync("Edit Commands…", Short);
        }
        catch (TimeoutException)
        {
        }

        Assert.IsNotNull(sendItem, "the send-command key opens Send Command");
    }

    [TestMethod]
    public async Task The_pill_menu_is_the_tab_menu()
    {
        int port = FreePort();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", forwards = $"L {port}:127.0.0.1:2222" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "b connects and is the active tab");

        // a is the first pill and is not active; the menu key on it opens the tab menu.
        IntPtr[] before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        IntPtr menu = await NewWindowAsync(app, before, "a's pill menu");
        AutomationElement root = AutomationElement.FromHandle(menu);
        string[] items = [.. root
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name)];
        Assert.AreEqual(
            "Copy|Paste|Select All|Find…|Forwards…|Files (SFTP)|Install Public Key…|Log to File|Reset Screen and Scrollback|Send Command|Duplicate Tab|Edit Session…|Send Input to All Tabs|Leave This Tab Out|Join All Tabs|Reconnect All|Arrange Tabs…|Save Layout…|Close Tab",
            string.Join('|', items),
            "a pill's menu is the tab menu");
        int separators = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Separator)).Count;
        Assert.AreEqual(2, separators, "the tab menu's two separators");

        // Duplicate Tab acts on a's tab without switching to it.
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "Duplicate Tab adds a third tab");
        // A Duplicate opens right after its original, in its group (PLAN.md 7).
        Assert.IsTrue(
            AppDriver.PillText(app.Pills()[1]).StartsWith('a'),
            $"the pill after a's is the duplicate: {AppDriver.PillText(app.Pills()[1])}");
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the duplicate connects");

        // Forwards… makes a's tab active first, so the card shows a's set.
        before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        menu = await NewWindowAsync(app, before, "a's pill menu again");
        AppDriver.Click(await app.WaitMenuItemAsync("Forwards…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes");
        await AppDriver.WaitAsync(() => app.IsShown("ForwardAdd"), Short, "the Forwards card");
        await WaitForwardRowAsync(app, $"L {port}:127.0.0.1:2222");
    }

    [TestMethod]
    public async Task The_tab_menu_shows_only_what_applies()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "a", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "{{Out("client_ed25519").Replace("\\", "\\\\")}}", "terminal": "xterm-256color" },
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string rdpTrace = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = rdpTrace });
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");

        (IntPtr menu, AutomationElement root, string[] items) = await TabMenuAsync(app);
        Assert.AreEqual("Copy|Paste|Select All|Find…|Forwards…|Files (SFTP)|Install Public Key…|Log to File|Reset Screen and Scrollback|Send Command|Duplicate Tab|Edit Session…|Send Input to All Tabs|Leave This Tab Out|Join All Tabs|Reconnect All|Arrange Tabs…|Save Layout…|Close Tab|New Window|Settings|About|Exit", string.Join('|', items), "an SSH tab's items are the same in the same places");
        Assert.IsFalse((await app.WaitMenuItemAsync("Copy", Short)).Current.IsEnabled, "Copy is greyed without a selection");
        Assert.IsFalse((await app.WaitMenuItemAsync("Leave This Tab Out", Short)).Current.IsEnabled, "leave-out is greyed while sending is off");
        string[] greyedBeforeSelection = ["Copy", "Leave This Tab Out", "Join All Tabs", "Reconnect All"];
        foreach (string name in items.Except(greyedBeforeSelection))
        {
            Assert.IsTrue((await app.WaitMenuItemAsync(name, Short)).Current.IsEnabled, $"{name} is enabled");
        }
        int separators = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Separator)).Count;
        Assert.AreEqual(4, separators, "separators around Reset, before New Window and before Exit");
        await CloseTabMenuAsync(app, menu);

        // A right-click on the title bar's free space opens the same menu as the
        // menu button, not Windows' window menu (PLAN.md 7).
        IntPtr[] beforeTitle = app.TopLevelWindows();
        System.Windows.Point clicked = app.PostTitleBarRightClick(0.4);
        IntPtr titleMenu = await NewWindowAsync(app, beforeTitle, "the title bar's menu");
        Rect titleBounds = AutomationElement.FromHandle(titleMenu).Current.BoundingRectangle;
        Assert.AreEqual(clicked.X, titleBounds.Left, 2, "the menu opens where the title bar was clicked (x)");
        Assert.AreEqual(clicked.Y, titleBounds.Top, 2, "the menu opens where the title bar was clicked (y)");
        string[] titleItems = [.. AutomationElement.FromHandle(titleMenu)
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name)];
        Assert.AreEqual(string.Join('|', items), string.Join('|', titleItems), "the title bar opens the menu button's menu");
        await CloseTabMenuAsync(app, titleMenu);
        // A second right-click elsewhere opens it there too: the click's own
        // position, not WPF's idea of the mouse (it has none over the title bar
        // once a menu has closed, and the menu went to the top-left corner).
        beforeTitle = app.TopLevelWindows();
        clicked = app.PostTitleBarRightClick(0.6);
        titleMenu = await NewWindowAsync(app, beforeTitle, "the title bar's second menu");
        titleBounds = AutomationElement.FromHandle(titleMenu).Current.BoundingRectangle;
        Assert.AreEqual(clicked.X, titleBounds.Left, 2, "a second right-click opens the menu where it was (x)");
        Assert.AreEqual(clicked.Y, titleBounds.Top, 2, "a second right-click opens the menu where it was (y)");
        await CloseTabMenuAsync(app, titleMenu);

        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("printf 'MenuCopyWord\\n'");
        await page.WaitForAsync("MenuCopyWord");
        (double x, double y) = page.CellCenter("MenuCopyWord", 3);
        await page.DoubleClickAsync(x, y);
        (menu, _, items) = await TabMenuAsync(app);
        Assert.AreEqual("Copy|Paste|Select All|Find…|Forwards…|Files (SFTP)|Install Public Key…|Log to File|Reset Screen and Scrollback|Send Command|Duplicate Tab|Edit Session…|Send Input to All Tabs|Leave This Tab Out|Join All Tabs|Reconnect All|Arrange Tabs…|Save Layout…|Close Tab|New Window|Settings|About|Exit", string.Join('|', items), "a selection adds Copy");
        Assert.IsTrue((await app.WaitMenuItemAsync("Copy", Short)).Current.IsEnabled, "a selection enables Copy");
        await CloseTabMenuAsync(app, menu);

        // No unconnected tab or RDP form exists any more: the form is a
        // dialog, and a tab is only made by Connect. Closing the last tab
        // leaves the empty state, where the tab menu has no tab to act on.
        string lastTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {lastTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last tab closed");
        (menu, _, items) = await TabMenuAsync(app);
        Assert.AreEqual("New Window|Settings|About|Exit", string.Join('|', items), "no tab: New Window, Settings and About");
        AppDriver.Click(await app.WaitMenuItemAsync("Settings", Short));
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is not null, Short, "Settings opens from the tab menu");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Escape closes Settings");
        (menu, _, items) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("About", Short));
        await AppDriver.WaitAsync(() => app.Find("AboutDialog") is not null, Short, "About opens");
        Assert.IsTrue(app.Window.Current.IsEnabled, "About leaves the main window taking input");
        Assert.AreEqual("Gryzor / Skid Row", app.Text("AboutMadeBy"), "who made it");
        StringAssert.Matches(app.Text("AboutBuilt"), new Regex(@"^\d{4}-\d\d-\d\d \d\d:\d\d$"), "the build's date and time");
        Rect about = app.Get("AboutDialog").Current.BoundingRectangle;
        foreach (string id in new[] { "AboutVersion", "AboutExe", "AboutRuntime", "AboutRunning", "AboutCloseButton" })
        {
            Assert.IsTrue(about.Contains(app.Get(id).Current.BoundingRectangle), $"{id} is inside the box");
        }

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.Find("AboutDialog") is null, Short, "Escape closes About");
        Assert.AreEqual("no connections", app.Text("EmptyState"), "the empty state");

        // An RDP tab has only the tab items.
        await app.OpenSavedAsync("xrdp");
        await app.AnswerRdpCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the RDP tab connects");
        string rdpTitle = app.PillTitle(0);
        (menu, _, items) = await TabMenuAsync(app);
        Assert.AreEqual("Duplicate Tab|Edit Session…|Full Screen|Join All Tabs|Reconnect All|Arrange Tabs…|Save Layout…|Close Tab|New Window|Settings|About|Exit", string.Join('|', items), "an RDP tab has only the tab items");
        await CloseTabMenuAsync(app, menu);

        // Edit Session on the connected RDP tab: Reconnect uses the form, so
        // the clipboard setting it now carries is what the new connect has.
        (menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes before Edit Session");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "Edit Session opens the RDP form");
        Assert.AreEqual(ToggleState.On, ToggleOf(app, "RdpClipboardCheck"), "the rdp row starts with the clipboard shared");
        Toggle(app, "RdpClipboardCheck");
        app.Invoke("ConnectButton");
        Assert.AreEqual($"reconnect {rdpTitle} with these settings?", await app.WaitConfirmAsync("the RDP reconnect question"), "RDP Connect asks first");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "Reconnect closes the form");
        await AppDriver.WaitAsync(
            () => TraceCount(rdpTrace, " connect ") >= 2,
            TimeSpan.FromSeconds(30),
            "the RDP reconnect starts");
        // The certificate pin counts for its own connection, so a new connect asks again.
        await app.AnswerRdpCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => TraceLineCount(TraceText(rdpTrace), "connected") >= 2,
            TimeSpan.FromSeconds(30),
            "the RDP tab reconnects");
        StringAssert.EndsWith(LastTraceLine(rdpTrace, " connect ").TrimEnd(), " clipboard=off", "the reconnect used the form's clipboard setting");
        Assert.IsTrue(TraceLineCount(TraceText(rdpTrace), "clipboard=on") >= 1, $"the first connect had it on:\n{TraceText(rdpTrace)}");

        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the RDP tab closed");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Connect_from_the_dialog_adds_the_tab_and_closes_it()
    {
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
        Assert.AreEqual("no connections", app.Text("EmptyState"), "the empty state");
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
        await reconnected.WaitForAsync("[reconnected after 1 attempt]", TimeSpan.FromSeconds(15));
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
    }

    [TestMethod]
    public async Task Never_stops_the_save_offer_for_that_user_and_host()
    {
        string target = $"sshtest@{FixtureHost.Address}:2222";
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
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
    public async Task Ctrl_click_opens_a_link_and_nothing_else()
    {
        string opened = Path.Combine(_directory, "opened.txt");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_OPEN_URI"] = opened });
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("printf 'see https://example.com/x now\\n'; printf 'file:///C:/Windows/win.ini\\n'");
        await page.WaitForAsync("file:///C:/Windows/win.ini");

        (double x, double y) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmLButtonDown, x, y, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, x, y, 8);
        await AppDriver.WaitAsync(
            () => File.Exists(opened) && File.ReadAllText(opened).Contains("https://example.com/x", StringComparison.Ordinal),
            Short,
            "the https link");
        string one = File.ReadAllText(opened);
        StringAssert.Contains(one, "https://example.com/x");
        Assert.IsFalse(one.Contains("file:", StringComparison.Ordinal), "only the https line opened");

        (double fx, double fy) = page.CellCenter("file:///C:/Windows/win.ini", 8);
        await page.MouseAsync(Term.WmLButtonDown, fx, fy, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, fx, fy, 8);
        await AppDriver.PauseAsync(500);
        StringAssert.Contains(File.ReadAllText(opened), "https://example.com/x");
        Assert.IsFalse(File.ReadAllText(opened).Contains("file:", StringComparison.Ordinal), "file: never opens");

        await page.MouseAsync(Term.WmLButtonDown, x, y, 1);
        await page.MouseAsync(Term.WmLButtonUp, x, y, 0);
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(File.ReadAllText(opened).Contains("example.com/x\nhttps", StringComparison.Ordinal), "a plain click opens nothing");

        await page.RunAsync("printf '\\e[?1000h'; cat -v");
        await AppDriver.PauseAsync(300);
        (double tx, double ty) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmLButtonDown, tx, ty, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, tx, ty, 8);
        await AppDriver.WaitAsync(
            () => Occurrences(File.ReadAllText(opened), "https://example.com/x") >= 2,
            Short,
            "a Ctrl+click on a link opens it in a tracking program");

        (double nx, double ny) = page.CellCenter("now", 0);
        await page.MouseAsync(Term.WmLButtonDown, nx, ny, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, nx, ny, 8);
        await AppDriver.WaitAsync(
            () => Occurrences(page.Text(), "^[[M") >= 2,
            Short,
            "a Ctrl+click off a link still goes to the program");
        Assert.AreEqual(2, Occurrences(page.Text(), "^[[M"), "the link's click never reached the program");
        await page.RunAsync("printf '\\e[?1000l'");
    }

    [TestMethod]
    public async Task Hovering_a_link_underlines_it_and_shows_the_hand()
    {
        string hoverTrace = Path.Combine(_directory, "hover.txt");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        // Smaller than a 1280 x 752 desktop, so the window moves off the real
        // pointer and still shows its bottom row, which the test hovers (focus 705).
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 600, false), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_HOVER_TRACE"] = hoverTrace });
        app.MoveOffRealPointer();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        // After a clear, on the top rows, and built from pieces so only the
        // output holds the text the pictures and the hover find: on a
        // 1280 x 752 desktop the hover missed the link otherwise (gate 694).
        await page.RunAsync(
            "clear; printf 'see https://example.com/%s now\\n' x; " +
            "printf '\\e]8;;https://osc.example/y\\e\\\\%s here\\e]8;;\\e\\\\ plain\\n' click");
        await page.WaitForAsync("click here plain");

        int[] urlCells = [.. Enumerable.Range(0, 21)];
        int[] oscCells = [.. Enumerable.Range(0, 10)];
        // The buffer holds the text before the renderer has painted it (the
        // VM's software renderer lags): the "before" pictures wait for paint.
        int[] urlInked = [.. urlCells, 22, 23, 24];
        TerminalPixels urlBefore = await PaintedAsync(() => Shot(page, "https://example.com/x"), urlInked, [21], "the URL line is painted");
        string[][] urlBeforeCells = CellsOf(urlBefore, urlCells);
        TerminalPixels oscBefore = await PaintedAsync(() => Shot(page, "click here"), [0, 1, 2, 3, 4, 6, 7, 8, 9, 11, 12, 13, 14, 15], [10], "the OSC 8 line is painted");
        string[][] oscBeforeCells = CellsOf(oscBefore, oscCells);

        (double ux, double uy) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmMouseMove, ux, uy, 0);
        try
        {
            await AppDriver.WaitAsync(
                () => AllCellsDiffer(urlBeforeCells, Shot(page, "https://example.com/x"), urlCells),
                Short,
                "the whole link is underlined");
        }
        catch (TimeoutException timeout)
        {
            // What the test saw, for the next time (nightly 703).
            TerminalPixels seen = Shot(page, "https://example.com/x");
            string changed = string.Join(",", urlCells.Where(column => !CellPixels(seen, column).SequenceEqual(urlBeforeCells[column])));
            throw new TimeoutException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{timeout.Message}; mouse at ({ux:F1}, {uy:F1}); changed cells: [{changed}]; hover trace: {LastTraceLine(hoverTrace)}; {app.RealPointerReport()}; {seen.Geometry}; screen: {AppDriver.ScreenShot("underline")}; capture: {seen.SaveForFailure("underline")}"), timeout);
        }
        TerminalPixels urlHovered = Shot(page, "https://example.com/x");
        Assert.IsTrue(
            CellPixels(urlHovered, 22).SequenceEqual(CellPixels(urlBefore, 22)),
            "the underline ends with the link; " + DiffReport(urlBefore, urlHovered, [0, 6, 20, 21, 22, 23, 24]));
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor hand", Short, "the hand over a link");

        (double nx, double ny) = page.CellCenter("now", 1);
        await page.MouseAsync(Term.WmMouseMove, nx, ny, 0);
        await AppDriver.WaitAsync(
            () => AllCellsMatch(urlBeforeCells, Shot(page, "https://example.com/x"), urlCells),
            Short,
            "moving off takes the underline away");
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor default", Short, "the arrow off a link");

        (double ox, double oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await AppDriver.WaitAsync(
            () => AllCellsDiffer(oscBeforeCells, Shot(page, "click here"), oscCells),
            Short,
            "the whole link is underlined (OSC 8)");
        TerminalPixels oscHovered = Shot(page, "click here");
        Assert.IsTrue(
            CellPixels(oscHovered, 11).SequenceEqual(CellPixels(oscBefore, 11)),
            "the underline ends with the link (OSC 8)");
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor hand", Short, "the hand over a link (OSC 8)");

        (double px, double py) = page.CellCenter("click here plain", 11);
        await page.MouseAsync(Term.WmMouseMove, px, py, 0);
        await AppDriver.WaitAsync(
            () => AllCellsMatch(oscBeforeCells, Shot(page, "click here"), oscCells),
            Short,
            "moving off takes the underline away (OSC 8)");
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor default", Short, "the arrow off a link (OSC 8)");

        // The underline goes on leaving the window, on a key, and on a scroll:
        // the mouse leaving, Ctrl (a modifier), Shift+Tab, and a wheel notch.
        await page.RunAsync(
            "clear; PS1=$'\\x68over> '; seq 1 200; printf 'see https://example.com/x now\\n'; echo tail-$((50+2))");
        await page.WaitForAsync("hover>");
        TerminalPixels urlLine = await PaintedAsync(() => page.CaptureVisible("https://example.com/x"), [.. urlCells, 22, 23, 24], [21], "the URL line is painted");
        (double lx, double ly) = page.VisibleCellCenter("https://example.com/x", 6);
        string[][] urlLineCells = CellsOf(urlLine, urlCells);

        // Hover the bottom row's link and wait for its underline; a timeout says
        // what the test saw (nightly 703: one of these steps failed unexplained).
        async Task UnderlinedAsync(string what)
        {
            await page.MouseAsync(Term.WmMouseMove, lx, ly, 0);
            try
            {
                await AppDriver.WaitAsync(
                    () => AllCellsDiffer(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
                    Short,
                    what);
            }
            catch (TimeoutException timeout)
            {
                TerminalPixels seen = page.CaptureVisible("https://example.com/x");
                string changed = string.Join(",", urlCells.Where(column => !CellPixels(seen, column).SequenceEqual(urlLineCells[column])));
                throw new TimeoutException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{timeout.Message}; mouse at ({lx:F1}, {ly:F1}); changed cells: [{changed}]; hover trace: {TraceTail(hoverTrace, 5).Replace("\n", " | ", StringComparison.Ordinal)}; {app.RealPointerReport()}; {seen.Geometry}; screen: {AppDriver.ScreenShot("underline")}; capture: {seen.SaveForFailure("underline")}"), timeout);
            }
        }

        await UnderlinedAsync("the whole link is underlined on the bottom row");

        await page.KeyAsync(0x11, 0x1D);
        await AppDriver.PauseAsync(500); // negative window: Ctrl is a modifier and must keep the underline
        Assert.IsTrue(
            AllCellsDiffer(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
            "Ctrl keeps the underline");

        await page.MouseAsync(0x2A3, 0, 0, 0); // WM_MOUSELEAVE
        try
        {
            await AppDriver.WaitAsync(
                () => AllCellsMatch(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
                Short,
                "leaving takes the underline away");
        }
        catch (TimeoutException)
        {
            Assert.Fail("leaving takes the underline away; " +
                DiffReport(urlLine, page.CaptureVisible("https://example.com/x"), [0, 6, 20, 21, 22]) +
                "; hover trace: " + TraceTail(hoverTrace, 5).Replace("\n", " | ", StringComparison.Ordinal));
        }

        await UnderlinedAsync("the whole link is underlined again after leaving");
        await page.KeyAsync(0x58, 0x2D);
        await AppDriver.WaitAsync(
            () => AllCellsMatch(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
            Short,
            "a key takes the underline away");
        await page.CtrlAsync('u');

        await UnderlinedAsync("the whole link is underlined again after a key");
        await page.WheelAsync(up: true, ctrl: false);
        await AppDriver.WaitAsync(
            () => !page.VisibleText().Contains("see https", StringComparison.Ordinal),
            Short,
            "the link scrolls off screen");
        await page.WheelAsync(up: false, ctrl: false);
        await AppDriver.WaitAsync(
            () => page.VisibleText().Contains("see https", StringComparison.Ordinal),
            Short,
            "the link scrolls back");
        await AppDriver.WaitAsync(
            () => AllCellsMatch(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
            Short,
            "scrolling takes the underline away");
    }

    [TestMethod]
    public async Task An_osc8_link_says_where_it_goes()
    {
        string hoverTrace = Path.Combine(_directory, "hover.txt");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_HOVER_TRACE"] = hoverTrace });
        Console.WriteLine(app.RealPointerReport());
        app.MoveOffRealPointer();
        Console.WriteLine(app.RealPointerReport());
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync(
            "printf 'see https://example.com/x now\\n'; " +
            "printf '\\e]8;;https://osc.example/y\\e\\\\click here\\e]8;;\\e\\\\ plain\\n'; " +
            "printf '\\e]8;;file:///C:/x.txt\\e\\\\file link\\e]8;;\\e\\\\ tail\\n'");
        await page.WaitForAsync("file link tail");

        (double ox, double oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, $"the link 'click here' at column 3 (x={ox:0}, y={oy:0})", "an OSC 8 link shows where it goes");
        Assert.AreEqual(
            "https://osc.example/y · Ctrl+click to open",
            app.Get("LinkTip").Current.Name,
            "the address and the hint");

        System.Windows.Rect tip = TipWindow(app.Get("LinkTip"));
        System.Windows.Rect terminal = page.Element.Current.BoundingRectangle;
        System.Windows.Rect link = page.RectOf("click here");
        double cellWidth = page.CellWidth("click here");
        var cell = new System.Windows.Rect(
            ox - (cellWidth / 2), oy - (link.Height / 2), cellWidth, link.Height);
        cell.Offset(terminal.X, terminal.Y);
        Assert.IsTrue(terminal.Contains(tip), "the tip stays inside the terminal");
        Assert.IsFalse(tip.IntersectsWith(cell), "the tip never covers the link");

        (double px, double py) = page.CellCenter("click here plain", 11);
        await page.MouseAsync(Term.WmMouseMove, px, py, 0);
        await AppDriver.WaitAsync(() => app.Find("LinkTip") is null, Short, "moving off hides the tip");

        (double ux, double uy) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmMouseMove, ux, uy, 0);
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor hand", Short, "the hand over the detected URL");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the hand: twice the tip's delay
        Assert.IsNull(app.Find("LinkTip"), "a detected URL has no tooltip");

        (double fx, double fy) = page.CellCenter("file link", 5);
        await page.MouseAsync(Term.WmMouseMove, fx, fy, 0);
        page.AskCursor();
        await AppDriver.WaitAsync(
            () => LastTraceLine(hoverTrace) == "cursor default",
            Short,
            "a link that cannot open has no hand");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the arrow: twice the tip's delay
        Assert.IsNull(app.Find("LinkTip"), "a link that cannot open has no tooltip");

        (ox, oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, $"the link 'click here' at column 3 (x={ox:0}, y={oy:0})", "the tip comes back");
        await page.MouseAsync(0x2A3, 0, 0, 0); // WM_MOUSELEAVE
        await AppDriver.WaitAsync(() => app.Find("LinkTip") is null, Short, "leaving hides the tip");

        (ox, oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, $"the link 'click here' at column 3 (x={ox:0}, y={oy:0})", "the tip before the tab change");

        await app.OpenNewConnectionAsync();
        _ = await app.ConnectAsync(Modern, password: Password);
        Term second = await app.ActiveTerminalAsync();
        Assert.AreNotEqual(page.Hwnd, second.Hwnd, "the second tab has its own terminal");
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the first tab is back");
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, "the link 'click here' on the first tab", "the tip on the first tab again");
        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Find("LinkTip") is null, Short, "changing the tab hides the tip");
    }

    /// <summary>A LinkTip wait's timeout, plus the hover trace and the cell the mouse was moved to.</summary>
    private static async Task WaitForLinkTipAsync(AppDriver app, string hoverTrace, string where, string what)
    {
        try
        {
            await AppDriver.WaitAsync(() => app.Find("LinkTip") is not null, Short, what);
        }
        catch (TimeoutException exception)
        {
            string trace = TraceTail(hoverTrace, 5);
            throw new AssertFailedException(
                $"{exception.Message}{Environment.NewLine}the mouse was over {where}; the last five hover trace lines:" +
                $"{Environment.NewLine}{trace}{Environment.NewLine}the real pointer: {app.RealPointerReport()}");
        }
    }

    private static TerminalPixels Shot(Term page, string reference) =>
        page.CaptureAsync(reference, 0, 0).GetAwaiter().GetResult();

    /// <summary>The rectangle of the top-level window holding an element (the tip's card, not just its text).</summary>
    private static System.Windows.Rect TipWindow(AutomationElement element)
    {
        AutomationElement walk = element;
        while (walk.Current.NativeWindowHandle == 0)
        {
            AutomationElement? parent = TreeWalker.RawViewWalker.GetParent(walk);
            if (parent is null || parent == AutomationElement.RootElement)
            {
                break;
            }

            walk = parent;
        }

        return walk.Current.BoundingRectangle;
    }

    private static string[] CellPixels(TerminalPixels shot, int column) => [.. shot.CellPixels(column, 0)];

    private static string[][] CellsOf(TerminalPixels shot, int[] columns) =>
        [.. columns.Select(column => CellPixels(shot, column))];

    private static bool AllCellsDiffer(string[][] before, TerminalPixels now, int[] columns)
    {
        for (int i = 0; i < columns.Length; i++)
        {
            if (before[i].SequenceEqual(now.CellPixels(columns[i], 0)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads pixels until <paramref name="ready"/> holds, and returns that read.
    /// What is on screen trails the state (a software renderer, a WPF repaint),
    /// so a check reads the painted state, never the first frame after the
    /// change. The caller's assertions then run on what was returned.
    /// </summary>
    private static async Task<T> PixelsAsync<T>(Func<T> read, Func<T, bool> ready, string what)
    {
        T last = default!;
        await AppDriver.WaitAsync(
            () =>
            {
                last = read();
                return ready(last);
            },
            Short,
            what);
        return last;
    }

    /// <summary>
    /// A capture once the row is painted as expected: every <paramref name="inked"/>
    /// cell has more than one colour, every <paramref name="blank"/> cell has one,
    /// and two captures in a row agree on all of them.
    /// </summary>
    private static async Task<TerminalPixels> PaintedAsync(Func<TerminalPixels> shot, int[] inked, int[] blank, string what)
    {
        TerminalPixels? last = null;
        TerminalPixels? painted = null;
        int[] all = [.. inked, .. blank];
        await AppDriver.WaitAsync(
            () =>
            {
                TerminalPixels now = shot();
                bool done = last is not null &&
                    all.All(column => last.CellPixels(column, 0).SequenceEqual(now.CellPixels(column, 0))) &&
                    inked.All(column => now.CellPixels(column, 0).Distinct().Count() > 1) &&
                    blank.All(column => now.CellPixels(column, 0).Distinct().Count() == 1);
                last = now;
                painted = done ? now : null;
                return done;
            },
            Short,
            what).ContinueWith(
                wait =>
                {
                    if (wait.Exception?.InnerException is TimeoutException timeout && last is { } seen)
                    {
                        // Which cells were not as expected, for the next time (gate 694).
                        string unpainted = string.Join(",", inked.Where(column => seen.CellPixels(column, 0).Distinct().Count() <= 1));
                        string inkedBlank = string.Join(",", blank.Where(column => seen.CellPixels(column, 0).Distinct().Count() > 1));
                        throw new TimeoutException($"{timeout.Message}; blank where ink was expected: [{unpainted}], ink where blank was expected: [{inkedBlank}]; {seen.Geometry}; screen: {AppDriver.ScreenShot("unpainted")}; capture: {seen.SaveForFailure("unpainted")}", timeout);
                    }

                    wait.GetAwaiter().GetResult();
                },
                TaskScheduler.Default).ConfigureAwait(false);
        return painted!;
    }

    /// <summary>
    /// For a failure message: per cell, how many pixels differ strongly (a
    /// channel moves more than 96, as background to text) and weakly (1–96,
    /// as anti-aliasing), and the widest strong run in one pixel row.
    /// </summary>
    private static string DiffReport(TerminalPixels before, TerminalPixels now, int[] columns)
    {
        var parts = new List<string> { $"capture {now}" };
        foreach (int column in columns)
        {
            string[] a = [.. before.CellPixels(column, 0)];
            string[] b = [.. now.CellPixels(column, 0)];
            int strong = 0, weak = 0;
            int width = Math.Max(1, (int)Math.Round(now.CellWidth));
            int widest = 0, run = 0;
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                if (i % width == 0)
                {
                    run = 0;
                }

                int delta = Delta(a[i], b[i]);
                if (delta > 96)
                {
                    strong++;
                    run++;
                    widest = Math.Max(widest, run);
                }
                else
                {
                    run = 0;
                    if (delta > 0)
                    {
                        weak++;
                    }
                }
            }

            parts.Add($"cell {column}: {a.Length}/{b.Length} px, strong {strong}, weak {weak}, widest strong run {widest}");
        }

        return string.Join("; ", parts);
    }

    private static int Delta(string a, string b)
    {
        int max = 0;
        for (int i = 1; i < 7; i += 2)
        {
            max = Math.Max(max, Math.Abs(Convert.ToInt32(a.Substring(i, 2), 16) - Convert.ToInt32(b.Substring(i, 2), 16)));
        }

        return max;
    }

    private static bool AllCellsMatch(string[][] before, TerminalPixels now, int[] columns)
    {
        for (int i = 0; i < columns.Length; i++)
        {
            if (!before[i].SequenceEqual(now.CellPixels(columns[i], 0)))
            {
                return false;
            }
        }

        return true;
    }

    private static string LastTraceLine(string path)
    {
        try
        {
            return File.ReadAllLines(path).LastOrDefault() ?? string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task An_rdp_session_asks_its_password_in_a_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });
        await app.OpenSavedAsync("xrdp");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the RDP login dialog");
        Assert.IsFalse(app.Text("StatusLine").StartsWith("connecting to", StringComparison.Ordinal), "nothing is contacted yet");
        Assert.IsFalse(app.IsShown("ConnectButton"), "the RDP form is not shown");
        StringAssert.Contains(app.Text("RdpLoginTarget"), $"sshtest@{FixtureHost.Address}:3390");
        Assert.AreEqual("sshtest", app.Value("RdpLoginUser"));
        await app.WaitFocusAsync("RdpLoginPassword", "the password box has the focus");
        Assert.IsTrue(app.IsShown("RdpLoginSave"), "a saved RDP session offers save");
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "RdpLoginSave"), "save starts unticked");

        // An empty Connect says so and keeps the dialog.
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.Text("RdpLoginMessage") == "enter the password", Short, "the empty password message");
        Assert.IsTrue(app.IsShown("RdpLoginDialog"), "the dialog stays for an empty password");

        // An empty user is refused the same way: the password must not be
        // carried into a later connect under another user.
        app.SetValue("RdpLoginUser", "");
        app.SetValue("RdpLoginPassword", "leak-check");
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.Text("RdpLoginMessage") == "enter the user", Short, "the empty user message");
        Assert.IsTrue(app.IsShown("RdpLoginDialog"), "the dialog stays for an empty user");
        app.SetValue("RdpLoginUser", "sshtest");
        app.SetValue("RdpLoginPassword", Password);

        Rect dialog = app.Find("RdpLoginDialog")!.Current.BoundingRectangle;
        foreach (string id in new[] { "RdpLoginTarget", "RdpLoginUser", "RdpLoginPassword", "RdpLoginSave", "RdpLoginConnect", "RdpLoginCancel" })
        {
            Assert.IsTrue(dialog.Contains(app.Find(id)!.Current.BoundingRectangle), $"{id} sits inside the dialog");
        }

        Rect user = app.Find("RdpLoginUser")!.Current.BoundingRectangle;
        Rect password = app.Find("RdpLoginPassword")!.Current.BoundingRectangle;
        Assert.AreEqual(user.Left, password.Left, 0.5, "the fields line up");
        Rect connect = app.Find("RdpLoginConnect")!.Current.BoundingRectangle;
        Rect cancel = app.Find("RdpLoginCancel")!.Current.BoundingRectangle;
        Assert.AreEqual(connect.Top, cancel.Top, 0.5, "Connect and Cancel sit on one row");
        Assert.IsTrue(cancel.Left >= connect.Right - 0.5, "Cancel sits after Connect");
        Assert.IsTrue(connect.Right > dialog.Left + (dialog.Width / 2), "the actions sit at the bottom right");
        double dialogScale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Assert.IsTrue(connect.Bottom <= dialog.Bottom && dialog.Bottom - connect.Bottom <= 24 * dialogScale, "the actions sit at the bottom");

        Toggle(app, "RdpLoginSave");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await ConnectedRdpAsync(
            app,
            () => app.Text("StatusLine").StartsWith("connected · rdp", StringComparison.Ordinal),
            "the RDP login");
        await AppDriver.WaitAsync(() => TraceText(tracePath).Contains("logon assumed", StringComparison.Ordinal), Short, "the assumed xrdp logon");
        Assert.IsNull(app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "xrdp never confirms the logon, so nothing is saved");
        StringAssert.Contains(app.Text("StatusLine"), "password not saved yet: the server has not confirmed the logon");
        await app.ClosePillAsync(0);
        _ = await app.WaitConfirmAsync();
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the tab closes");
        Assert.IsNull(app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "closing the tab stores nothing either");
    }

    [TestMethod]
    public async Task A_background_rdp_tab_asks_when_shown()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "a-rdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {}, "startup": true },
              { "name": "b-rdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {}, "startup": true },
              { "name": "c-key", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "startup": true } ] }
            """);
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
        await AppDriver.WaitAsync(
            () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the key tab is active");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
                  app.Pills()[1].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "both background RDP tabs say asks");

        await AppDriver.PauseAsync(1000); // negative window: a tab that is not shown must not open a dialog
        Assert.IsNull(app.Find("RdpLoginDialog"), "no dialog for a background tab");

        // Tab groups (PLAN.md 7): a tab that is shown but does not have the
        // keyboard keeps its question waiting. The key tab moves to a group of
        // its own; the RDP tab left as group 1's front is shown, and still asks.
        await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
        await WaitChordAsync(app, () => app.Find("GroupTabStrip") is not null, "the key tab's own group");
        await AppDriver.WaitAsync(
            () => app.Pills().Any(pill => pill.Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal) && pill.Current.ItemStatus.Contains("asks", StringComparison.Ordinal)),
            Short,
            "a shown RDP tab keeps asks");
        string statuses = string.Join(" | ", app.Pills().Select(pill => pill.Current.Name + "=" + pill.Current.ItemStatus));
        Assert.IsTrue(
            app.Pills()[1].Current.ItemStatus.StartsWith("shown", StringComparison.Ordinal) &&
            app.Pills()[1].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            $"the second RDP tab is shown and still asks: {statuses}");
        await AppDriver.PauseAsync(1000); // negative window: a shown tab without the keyboard opens nothing
        Assert.IsNull(app.Find("RdpLoginDialog"), "no dialog while the RDP tab is only shown");

        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the shown RDP tab asks");
        Assert.AreEqual("sshtest", app.Value("RdpLoginUser"));
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("failed", StringComparison.Ordinal), Short, "the cancelled tab");

        // Cancel ends the tab, and Reconnect asks again.
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("login cancelled", StringComparison.Ordinal), Short, "the cancelled login");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's Reconnect");
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "Reconnect asks again");
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("login cancelled", StringComparison.Ordinal) && !app.IsShown("RdpLoginDialog"),
            Short,
            "the cancelled reconnect");
        Assert.IsFalse(app.IsShown("RdpLoginDialog"), "the reconnect's dialog is gone");

        // The second tab was waiting without ever being shown; closing it
        // must not open a dialog for a tab that is gone.
        int waiting = Array.FindLastIndex(app.Pills(), pill => pill.Current.ItemStatus.Contains("asks", StringComparison.Ordinal));
        await app.ClosePillAsync(waiting);
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the waiting tab closes");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the closed tab
        Assert.IsNull(app.Find("RdpLoginDialog"), "a tab closed while it waits opens nothing");
    }

    [TestMethod]
    public async Task An_rdp_tab_asks_its_jump_host_key_in_its_dialog()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Empty); // the jump host is unknown
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "the jump host's key dialog");
        StringAssert.Contains(
            app.Text("RdpHostKeyText"),
            $"The authenticity of host '[{FixtureHost.Address}]:2222' can't be established.");
        Assert.IsNull(app.Dialog(), "no system dialog for the jump host's key");
        await app.WaitFocusAsync("RdpHostKeyCancel", "Cancel is the default");

        Rect dialog = app.Find("RdpHostKeyDialog")!.Current.BoundingRectangle;
        foreach (string id in new[] { "RdpHostKeyText", "RdpHostKeyAccept", "RdpHostKeyCancel" })
        {
            Assert.IsTrue(dialog.Contains(app.Find(id)!.Current.BoundingRectangle), $"{id} sits inside the dialog");
        }

        Rect accept = app.Find("RdpHostKeyAccept")!.Current.BoundingRectangle;
        Rect cancel = app.Find("RdpHostKeyCancel")!.Current.BoundingRectangle;
        Assert.AreEqual(accept.Top, cancel.Top, 0.5, "Accept and Cancel sit on one row");
        Assert.IsTrue(cancel.Left >= accept.Right - 0.5, "Cancel sits after Accept");
        Assert.IsTrue(accept.Right > dialog.Left + (dialog.Width / 2), "the actions sit at the bottom right");
        double dialogScale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Assert.IsTrue(accept.Bottom <= dialog.Bottom && dialog.Bottom - accept.Bottom <= 24 * dialogScale, "the actions sit at the bottom");

        // Declining writes nothing and ends the tab as the box did.
        app.Invoke("RdpHostKeyCancel");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("was not trusted", StringComparison.Ordinal), Short, "the declined key's ending");
        StringAssert.Contains(app.Text("StatusLine"), $"host key for [{FixtureHost.Address}]:2222 was not trusted");
        Assert.IsFalse(
            File.Exists(app.KnownHostsPath) && File.ReadAllText(app.KnownHostsPath).Length > 0,
            "declining writes nothing");

        // Reconnect asks again; accepting saves the jump host's key and the
        // saved RDP password reaches the connected tab (no login dialog).
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "Reconnect asks the key again");
        app.Invoke("RdpHostKeyAccept");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the connected rdp tab");
        string[] lines = File.ReadAllLines(app.KnownHostsPath);
        Assert.AreEqual(1, lines.Length, "one line for the jump host's key");
        StringAssert.Contains(lines[0], $"[{FixtureHost.Address}]:2222");
        Assert.AreEqual(0, app.HostKeyPrompts);
    }

    [TestMethod]
    public async Task A_background_rdp_tab_waits_with_its_jump_host_key()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Empty); // the jump host is unknown
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "a-rdp", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {}, "startup": true },
              { "name": "b-key", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "startup": true } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "two startup tabs");
        await AppDriver.WaitAsync(
            () => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the key tab is active");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the background RDP tab says asks");

        await AppDriver.PauseAsync(1000); // negative window: a tab that is not shown must not open a page
        Assert.IsNull(app.Find("RdpHostKeyDialog"), "no page for a background tab");

        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "the shown RDP tab asks");
        app.Invoke("RdpHostKeyCancel");
    }

    [TestMethod]
    public async Task A_closed_port_asks_no_password()
    {
        const int closedPort = 2226;
        Assert.IsFalse(IsPortOpen(closedPort), $"{closedPort} is closed");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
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

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_saved_session_asks_its_password_in_the_terminal()
    {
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
    }

    [TestMethod]
    public async Task A_session_with_no_user_asks_the_user_name_in_the_terminal()
    {
        // A saved session `pw` beside `nouser`, for Escape and the pasted password.
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "nouser", folder = "", host = FixtureHost.Address, port = 2222, user = "", askUser = true, auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "nouser-closed", folder = "", host = FixtureHost.Address, port = 2226, user = "", askUser = true, auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "pw", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();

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

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
        await term.WaitForAsync("Username:", Short);
        Assert.AreEqual(
            $"connecting to {FixtureHost.Address}:2222",
            app.Text("StatusLine"),
            "no bare @ while the user is unknown");
        await term.TypeAsync("sshtest");
        await term.EnterAsync();
        await term.WaitForAsync("Username: sshtest", Short);
        await term.WaitForAsync("Password:", Short);
        await term.TypeAsync(Password);
        await term.EnterAsync();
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

    [TestMethod]
    public async Task Three_wrong_passwords_after_a_refused_key_end_the_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, OneSession("refused", "sshtest", "key", Out("host_ed25519")));
        await app.OpenSavedAsync("refused");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
        await term.WaitForAsync("Password:", Short);
        await term.TypeAsync("wrong-key-1");
        await term.EnterAsync();
        await term.WaitForAsync("Access denied\nPassword:", Short);
        await term.TypeAsync("wrong-key-2");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Access denied") == 2,
            Short,
            "the second Access denied");
        await term.TypeAsync("wrong-key-3");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine") == "disconnected · login failed",
            Short,
            "three refused passwords after a refused key end the tab");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");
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
    public async Task The_tab_menu_selects_all()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("seq 1 2000; echo end-$((6*7))");
        await page.WaitForAsync("end-42");
        string first = page.Text().Split('\n').First(line => line.Trim().Length > 0).TrimEnd();

        DataObject? clipboard = SnapshotClipboard();
        try
        {
            SetClipboardText("ssh-select-all-sentinel");
            (IntPtr menu, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Select All", Short));
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes after Select All");
            await app.ChordAsync(0x43, ctrl: true, shift: true);
            string copied = await WaitCopiedAsync("ssh-select-all-sentinel", "the Select All copy");
            string all = copied.TrimEnd();
            string lastLine = page.Text().TrimEnd().Split('\n').Last(line => line.Trim().Length > 0).TrimEnd();
            StringAssert.StartsWith(all, first, "the copy starts at the first line the terminal holds");
            StringAssert.Contains(all, "end-42", "the copy reaches the output end");
            StringAssert.EndsWith(all, lastLine, "the copy reaches the buffer's last line");

            // The menu's Find… opens the find field with the keyboard.
            (menu, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Find…", Short));
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes after Find");
            await AppDriver.WaitAsync(() => app.IsShown("FindField"), Short, "the find field");
            await app.WaitFocusAsync("FindField", "the find field's focus");
            Note(app.FocusDiagnosis());
            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("FindField"), Short, "Escape closes the find");

            // The menu's Copy copies the selection and Paste pastes the clipboard.
            await page.RunAsync("clear; printf 'Menu%s\\n' CopyWord");
            await page.WaitForAsync("MenuCopyWord");
            (double wordX, double wordY) = page.CellCenter("MenuCopyWord", 3);
            // The double-click copies the word as it selects it, and that write
            // lands a little after the click: wait for it, or it replaces the
            // sentinel below and the menu's own Copy is never what is checked
            // (nightly 519: the late menu Copy then replaced the paste text).
            SetClipboardText("ssh-select-word-sentinel");
            await page.DoubleClickAsync(wordX, wordY);
            Assert.AreEqual("MenuCopyWord", (await WaitCopiedAsync("ssh-select-word-sentinel", "the double-click's copy")).Trim(), "the double-click copies the word");
            SetClipboardText("ssh-menu-sentinel");

            (menu, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Copy", Short));
            string fromMenu = await WaitCopiedAsync("ssh-menu-sentinel", "Copy from the menu");
            Assert.AreEqual(
                "MenuCopyWord",
                fromMenu.Trim(),
                $"clipboard trace:\n{TraceTail(app.TracePath(".clipboard.txt"), 10)}");
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes after Copy");

            SetClipboardText("echo menu-paste-$((8+8))");
            (menu, _, _) = await TabMenuAsync(app);
            AppDriver.Click(await app.WaitMenuItemAsync("Paste", Short));
            await page.WaitForAsync("echo menu-paste-$((8+8))");
            await page.EnterAsync();
            await page.WaitForAsync("menu-paste-16");
            await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes after Paste");
        }
        finally
        {
            RestoreClipboard(clipboard);
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Find_highlights_steps_and_gives_the_keyboard_back()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync(
            "n=nee; for i in $(seq 1 300); do if [ \"$i\" = 50 ] || [ \"$i\" = 250 ]; then echo \"row-$i ${n}dle-a\"; else echo \"row-$i\"; fi; done");
        await page.WaitForAsync("row-300");

        await app.ChordAsync(0x46, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.IsShown("FindField"), Short, "the find field");
        await app.WaitFocusAsync("FindField", "the find field's focus");
        await app.TypeIntoFocusAsync("needle", enter: false);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 2", Short, "the first count");

        await app.KeyAsync(0x0D);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "2 of 2", Short, "Enter steps to the older match");
        Assert.IsTrue(page.VisibleText().Contains("row-50", StringComparison.Ordinal), "the older match is scrolled into view");
        await app.KeyAsync(0x0D);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 2", Short, "the step wraps");

        app.SetValue("FindField", "zzz");
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "no match", Short, "no match");
        Note(app.FocusDiagnosis());
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => !app.IsShown("FindField"), Short, "Escape closes the find bar");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the terminal's keyboard");
        Assert.AreEqual(string.Empty, page.SelectionText(), "closing a find leaves no selection");

        // The case toggle (Task 3): off matches any case, on the exact case.
        // The tab already holds two "needle-a" rows from the loop above, so
        // "needle" is five matches any case and three of the exact case. The
        // typed line must not spell "needle" in any case either, or its echo
        // adds matches: ${e} and ${E} build the printed words only.
        await page.RunAsync("E=EE; e=ee; echo \"N${e}dle n${e}dle N${E}DLE\"");
        await page.WaitForAsync("Needle needle NEEDLE");
        await app.ChordAsync(0x46, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.IsShown("FindField"), Short, "the find field again");
        await app.WaitFocusAsync("FindField", "the find field's focus again");
        app.SetValue("FindField", "needle");
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 5", Short, "five matches, any case");
        await app.ChordAsync(0x43, alt: true); // Alt+C
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 3", Short, "three matches of the exact case");
        ((TogglePattern)app.Get("FindCaseToggle").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        await AppDriver.WaitAsync(
            () => app.Text("FindResult").EndsWith("of 5", StringComparison.Ordinal),
            Short,
            "the toggle re-runs the search");
    }

    [TestMethod]
    public async Task Find_keys_work_from_any_control_in_the_bar()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync(
            "n=nee; for i in $(seq 1 300); do if [ \"$i\" = 50 ] || [ \"$i\" = 250 ]; then echo \"row-$i ${n}dle-a\"; else echo \"row-$i\"; fi; done");
        await page.WaitForAsync("row-300");
        await app.ChordAsync(0x46, ctrl: true, shift: true);
        await app.WaitFocusAsync("FindField", "the find field's focus");
        await app.TypeIntoFocusAsync("needle", enter: false);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 2", Short, "the first count");

        await app.KeyAsync(0x09); // Tab, as a keyboard user leaves the field
        await app.WaitFocusAsync("FindCaseToggle", "Tab moves to Aa");
        await app.KeyAsync(0x20); // Space still presses the focused button
        await AppDriver.WaitAsync(
            () => ((TogglePattern)app.Get("FindCaseToggle").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On,
            Short,
            "Space on Aa still toggles it");
        await app.KeyAsync(0x0D); // Enter on a focused bar button presses it (the user, 2026-12-16)
        await AppDriver.WaitAsync(
            () => ((TogglePattern)app.Get("FindCaseToggle").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.Off,
            Short,
            "Enter on Aa presses it");
        Assert.AreEqual("1 of 2", app.Text("FindResult"), "Enter on a button does not step the find");
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => !app.IsShown("FindField"), Short, "Escape from Aa closes the find bar");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the terminal's keyboard");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_second_start_opens_its_session_in_the_running_window()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "d", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using AppDriver app = await StartAsync();
        // The start selects its right-most tab once every terminal is made: a
        // click before that is undone by it (nightly 319).
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 3 && app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "three startup tabs, the right-most selected");
        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the second tab selected");

        // The user's look (2026-12-03): a jump list item opened its session as
        // the last tab but selected the first tab, whichever tab was active.
        Assert.AreEqual(0, await app.StartSecondCopyAsync("d"), "the second copy hands over and exits");
        await AppDriver.WaitAsync(() => app.Pills().Length == 4, Short, "a tab for d");
        await AppDriver.WaitAsync(
            () => app.Pills()[3].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "the handed-over session's tab is selected");
        Assert.IsFalse(app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "not the first tab");

        int code = await app.StartSecondCopyAsync("a");
        Assert.AreEqual(0, code, "the second copy hands over and exits");
        await AppDriver.WaitAsync(() => app.Pills().Length == 5, Short, "a tab for a");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the handed-over session connects");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");
    }

    [TestMethod]
    public async Task A_second_start_with_new_opens_the_connection_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the startup session");

        // A start with no arguments only brings the window forward.
        Assert.AreEqual(0, await app.StartSecondCopyAsync(), "the second copy exits");
        await AppDriver.PauseAsync(500); // negative window: no tab appears
        Assert.AreEqual(1, app.Pills().Length, "no new tab");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");

        // --drawer opens the drawer.
        Assert.AreEqual(0, await app.StartSecondCopyAsync("--drawer"), "the second copy exits");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");

        // --new opens the connection dialog.
        Assert.AreEqual(0, await app.StartSecondCopyAsync("--new"), "the second copy exits");
        await AppDriver.WaitAsync(
            () => app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "TargetField")) is not null,
            Short,
            "the connection dialog");
        Assert.AreEqual(1, MainWindowCount(app), "no second window");
    }

    /// <summary>The app's top-level windows that hold a tab strip: one, unless a second window slipped in.</summary>
    private static int MainWindowCount(AppDriver app)
    {
        var byProcess = new PropertyCondition(AutomationElement.ProcessIdProperty, app.ProcessId);
        var strip = new PropertyCondition(AutomationElement.AutomationIdProperty, "TabStrip");
        return AutomationElement.RootElement.FindAll(TreeScope.Children, byProcess).Cast<AutomationElement>()
            .Count(window => window.Current.ControlType == ControlType.Window &&
                window.Current.NativeWindowHandle != 0 &&
                window.FindFirst(TreeScope.Descendants, strip) is not null);
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_saved_session_named_on_the_command_line_connects()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "term", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "boot", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync(args: ["term"]);
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the named session connects");
        Assert.AreEqual("term", AppDriver.PillText(app.Pills()[0]).Split(' ')[0], "the named session's tab");
    }

    [TestMethod]
    public async Task A_target_on_the_command_line_connects_unnamed()
    {
        string keys = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keys);
        File.Copy(Out("client_ed25519"), Path.Combine(keys, "id_ed25519"));

        await using AppDriver app = await StartAsync(args: [$"ssh://sshtest@{FixtureHost.Address}:2222"]);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the typed target connects");
        Assert.AreEqual(1, app.Pills().Length);
        Assert.IsFalse(AppDriver.PillText(app.Pills()[0]).StartsWith("term", StringComparison.Ordinal), "no saved name");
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
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Enter keeps a plain question's tab");
        Assert.AreEqual(1, app.Pills().Length, "Enter on a yes/no question still means Cancel");
    }

    [TestMethod]
    public async Task A_2fa_prompt_waits_and_times_out_in_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2223));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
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

    /// <summary>The host-key question is the open one, not an earlier login's line.</summary>
    private static Task WaitHostKeyAsync(AppDriver app, Term term) => AppDriver.WaitAsync(
        () => app.Pills() is { Length: > 0 } pills &&
              pills[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
              term.Text().Contains("Accept and save? (y/n):", StringComparison.Ordinal),
        Short,
        "the host-key question in the terminal");

    private static string TotpCode() => Totp.Code(
        Totp.Base32(File.ReadAllText(Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "totp_secret")).Trim()),
        DateTimeOffset.UtcNow);


    [TestMethod]
    public async Task Focus_returns_after_a_question_or_a_notice()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        await using (AppDriver app = await StartAsync())
        {
            await app.OpenSavedAsync("a");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
            Term first = await app.ActiveTerminalAsync();
            await app.ChordAsync(0x57, ctrl: true, shift: true);
            _ = await app.WaitConfirmAsync();
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == first.Hwnd, Short, "Cancel returns the keyboard");

            await app.ChordAsync(0x57, ctrl: true, shift: true);
            _ = await app.WaitConfirmAsync();
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Enter answers the close question");
            Assert.AreEqual(1, app.Pills().Length, "Enter on the close question keeps the tab open");

            await app.OpenSavedInNewTabAsync("b");
            await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
            await app.ChordAsync(0x57, ctrl: true, shift: true);
            _ = await app.WaitConfirmAsync();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "b closes");
            Term remaining = await app.ActiveTerminalAsync();
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == remaining.Hwnd, Short, "Yes returns the keyboard to the remaining tab");
        }

        File.WriteAllText(Path.Combine(_directory, "sessions.json"),
            JsonSerializer.Serialize(new
            {
                version = 2,
                sessions = new[]
                {
                    new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                    new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                },
            }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer");
            AutomationElement row = app.DrawerSessionRow("a") ?? throw new InvalidOperationException("the a row");
            ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            row.SetFocus();
            await app.DrawerMenuAsync("a", "Delete");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
            app.Invoke("DrawerQuestionCancel");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a")?.Current.HasKeyboardFocus == true, Short, "Cancel returns the keyboard to the row");
            await app.KeyAsync(0x28);
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("b")?.Current.HasKeyboardFocus == true, Short, "Down moves the selection");

            await app.DrawerMenuAsync("a", "Delete");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionYes"), Short, "the delete question again");
            app.Invoke("DrawerQuestionYes");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is null, Short, "a is deleted");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("b")?.Current.HasKeyboardFocus == true, Short, "Delete keeps the keyboard in the tree");
        }

        string crashDirectory = Path.Combine(_directory, "crash");
        string openedFolder = Path.Combine(_directory, "opened-folder.txt");
        await using (AppDriver crashed = await StartAsync(new Dictionary<string, string> { ["SSH_TEST_CRASH"] = "ui", ["SSH_CRASH_DIR"] = crashDirectory }))
        {
            await AppDriver.WaitAsync(() => crashed.HasExited, TimeSpan.FromSeconds(10), "the crash to end the app");
        }

        await using (AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_CRASH_DIR"] = crashDirectory,
            ["SSH_OPEN_FOLDER"] = openedFolder,
        }))
        {
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the crash notice");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the notice action dismisses it");
            string newest = Directory.GetFiles(crashDirectory, "crash-*.txt")
                .OrderByDescending(path => path, StringComparer.Ordinal)
                .First();
            Assert.IsTrue(File.Exists(openedFolder), "the notice's action wrote the seam file, not Explorer");
            Assert.AreEqual(newest + "\n", File.ReadAllText(openedFolder), "the action showed the newest report");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the launcher after the notice");
            app.Invoke("DrawerNewSession");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from New Session");
            await WaitHostFieldFocusAsync(app);
        }
    }

    [TestMethod]
    public async Task Reset_screen_and_scrollback_repairs_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();

        await page.RunAsync("seq 1 3000; echo flood-$((3+3))");
        await page.WaitForAsync("flood-6");
        await page.RunAsync("printf '\\e(0'; printf '\\e[?1h'");
        StringAssert.Contains(page.Text(), "2999", "the history holds the flood");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Reset Screen and Scrollback", Short));
        await AppDriver.WaitAsync(() => app.Text("StatusLine") == "screen reset", Short, "the reset status");
        await AppDriver.WaitAsync(() => !page.Text().Contains("2999", StringComparison.Ordinal), Short, "the flood is gone");
        Assert.IsFalse(page.Text().Contains("17", StringComparison.Ordinal), "the reset emptied the scrollback");
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the menu closes after Reset");

        await page.RunAsync("echo ok-$((6*7))");
        await page.WaitForAsync("ok-42");
        await page.KeyAsync(0x26, 0x48, extended: true);
        await page.EnterAsync();
        await AppDriver.WaitAsync(
            () => page.Text().Split("ok-42", StringSplitOptions.None).Length >= 3,
            Short,
            "Up recalls the echo in normal cursor mode");
    }

    [TestMethod]
    public async Task Context_menus_use_the_theme_and_name_their_shortcuts()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");

        IntPtr[] before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.DrawerSessionRow("a")!);
        AutomationElement edit = await app.WaitMenuItemAsync("Edit", Short);
        AutomationElement delete = await app.WaitMenuItemAsync("Delete", Short);
        Assert.AreEqual("F2", edit.Current.AcceleratorKey, "the row menu names Edit's shortcut");
        Assert.AreEqual("Delete", delete.Current.AcceleratorKey, "the row menu names Delete's shortcut");

        IntPtr menu = await NewWindowAsync(app, before, "the row menu");
        // A new window may not have painted yet: read until its top edge has.
        (int width, _, IReadOnlyList<string> pixels) = await PixelsAsync(
            () => AppDriver.WindowPixels(menu),
            shot => shot.Pixels[shot.Width / 2] == "#3B4457",
            "the menu is painted");
        string Pixel(int x, int y) => pixels[(y * width) + x];
        Assert.AreEqual("#3B4457", Pixel(width / 2, 0), "the menu edge is BtnLine");
        Assert.AreEqual("#141922", Pixel(width / 2, 2), "the menu band is Panel");
        AutomationElement menuRoot = AutomationElement.FromHandle(menu);
        Assert.AreEqual((int)Math.Round(menuRoot.Current.BoundingRectangle.Width), width, "no shadow margin");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "Escape closes the row menu");

        // The window theme setting repaints with no restart (PLAN.md 5): a
        // menu opened after Apply has the new shade's Panel.
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("WindowColoursCombo"), Short, "the appearance page");
        app.SelectCombo("WindowColoursCombo", "dark blue");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.AreEqual("darkBlue", document.RootElement.GetProperty("windowColours").GetString(), "the shade is saved");
        }

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("WindowColoursCombo"), Short, "Settings closed");
        await app.ShowDrawerAsync();
        before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.DrawerSessionRow("a")!);
        _ = await app.WaitMenuItemAsync("Edit", Short);
        menu = await NewWindowAsync(app, before, "the row menu again");
        (width, _, pixels) = await PixelsAsync(
            () => AppDriver.WindowPixels(menu),
            shot => shot.Pixels[shot.Width / 2] == "#3B4457",
            "the menu is painted again");
        Assert.AreEqual("#0D1219", Pixel(width / 2, 2), "the menu band is dark blue's Panel, with no restart");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "Escape closes the row menu again");

        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a tab for its menu");
        before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement close = await app.WaitMenuItemAsync("Close Tab", Short);
        Assert.AreEqual("Ctrl+Shift+W", close.Current.AcceleratorKey, "the pill menu names Close Tab's shortcut");
        AutomationElement duplicate = await app.WaitMenuItemAsync("Duplicate Tab", Short);
        Assert.AreEqual("Ctrl+Shift+D", duplicate.Current.AcceleratorKey, "the pill menu names Duplicate Tab's shortcut");
        await app.EscapeAsync();
    }

    /// <summary>The window's header, the ≡ menu and the Settings dialog in one theme, read at fixed points.</summary>
    private static async Task AssertLookAsync(AppDriver app, string panel, string btnLine, string line, string what)
    {
        int top = (int)Math.Round(4 * app.Scale());  // inside the 40 DIP header, above the 32 DIP pills
        (int width, _, IReadOnlyList<string> header) = await PixelsAsync(
            () => AppDriver.WindowPixels(app.MainWindowHandle),
            shot => shot.Pixels[(top * shot.Width) + (shot.Width / 2)] == panel,
            $"{what}: the header is painted");
        Assert.AreEqual(panel, header[(top * width) + (width / 2)], $"{what}: the header is Panel");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        (width, _, IReadOnlyList<string> band) = await PixelsAsync(
            () => AppDriver.WindowPixels(menu),
            shot => shot.Pixels[shot.Width / 2] == btnLine,
            $"{what}: the menu is painted");
        Assert.AreEqual(btnLine, band[width / 2], $"{what}: the menu edge is BtnLine");
        Assert.AreEqual(panel, band[(2 * width) + (width / 2)], $"{what}: the menu band is Panel");
        await CloseTabMenuAsync(app, menu);

        await app.OpenSettingsAsync();
        int caption = (int)Math.Round(10 * app.Scale());  // inside the 36 DIP caption
        (width, _, IReadOnlyList<string> dialog) = await PixelsAsync(
            () => app.ElementPixels(app.Get("SettingsDialog")),
            shot => shot.Pixels[(caption * shot.Width) + (shot.Width / 2)] == panel,
            $"{what}: the dialog is painted");
        Assert.AreEqual(line, dialog[width / 2], $"{what}: the dialog's edge is Line");
        Assert.AreEqual(panel, dialog[(caption * width) + (width / 2)], $"{what}: the dialog's caption is Panel");
    }

    [TestMethod]
    public async Task The_light_theme_paints_the_window_menus_and_settings()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "theme": "light" }""");
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");
            await AssertLookAsync(app, "#ECEFF3", "#A7B1BF", "#C9D1DC", "light");
            await AppDriver.WaitAsync(() => app.IsShown("ThemeCombo"), Short, "the theme row");
            Assert.AreEqual("light", app.ComboSelection("ThemeCombo"), "the row shows the setting");
            Assert.IsFalse(app.Get("WindowColoursCombo").Current.IsEnabled, "the dark shade is greyed in light");
            app.SelectCombo("ThemeCombo", "dark");
            await AppDriver.WaitAsync(() => app.Get("WindowColoursCombo").Current.IsEnabled, Short, "the dark shade is back with dark");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
            {
                Assert.AreEqual("dark", document.RootElement.GetProperty("theme").GetString(), "the theme is saved");
            }

            int caption = (int)Math.Round(10 * app.Scale());
            (int width, _, IReadOnlyList<string> dialog) = await PixelsAsync(
                () => app.ElementPixels(app.Get("SettingsDialog")),
                shot => shot.Pixels[(caption * shot.Width) + (shot.Width / 2)] == "#141922",
                "the open dialog repaints dark");
            Assert.AreEqual("#262D3A", dialog[width / 2], "the dialog's edge is dark Line, with no restart");
        }

        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "theme": "windows" }""");
        File.WriteAllText(Path.Combine(_directory, "windows-theme.txt"), "light");
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");
            await AssertLookAsync(app, "#ECEFF3", "#A7B1BF", "#C9D1DC", "as Windows, Windows light");

            File.WriteAllText(app.WindowsThemePath, "dark");  // Windows goes dark while the app runs
            int top = (int)Math.Round(4 * app.Scale());
            (int width, _, IReadOnlyList<string> header) = await PixelsAsync(
                () => AppDriver.WindowPixels(app.MainWindowHandle),
                shot => shot.Pixels[(top * shot.Width) + (shot.Width / 2)] == "#141922",
                "as Windows follows Windows going dark");
            Assert.AreEqual("#141922", header[(top * width) + (width / 2)], "the header is dark Panel, with no restart");
        }
    }

    [TestMethod]
    public async Task High_contrast_paints_the_app_in_windows_colours()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "theme": "light" }""");  // high contrast wins over it
        File.WriteAllText(Path.Combine(_directory, "windows-theme.txt"), "highContrast");
        static string Hex(System.Windows.Media.Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        string window = Hex(System.Windows.SystemColors.WindowColor), text = Hex(System.Windows.SystemColors.WindowTextColor);
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");
        await AssertLookAsync(app, window, text, text, "high contrast");
        await AppDriver.WaitAsync(() => app.IsShown("ThemeNote"), Short, "the note says why the rows are greyed");
        Assert.AreEqual("high contrast is on in Windows: the app uses its colours", app.Text("ThemeNote"));
        Assert.IsFalse(app.Get("ThemeCombo").Current.IsEnabled, "the theme row is greyed");
        Assert.IsFalse(app.Get("WindowColoursCombo").Current.IsEnabled, "the dark shade is greyed");
        Assert.AreEqual("light", app.ComboSelection("ThemeCombo"), "the setting keeps its value");

        File.WriteAllText(app.WindowsThemePath, "dark");  // high contrast goes off while Settings is open
        await AppDriver.WaitAsync(() => !app.IsShown("ThemeNote"), Short, "the note goes when high contrast goes off");
        Assert.IsTrue(app.Get("ThemeCombo").Current.IsEnabled, "the theme row takes input again");
        Assert.IsFalse(app.Get("WindowColoursCombo").Current.IsEnabled, "the dark shade stays greyed: theme is light");
        int caption = (int)Math.Round(10 * app.Scale());
        (int width, _, IReadOnlyList<string> dialog) = await PixelsAsync(
            () => app.ElementPixels(app.Get("SettingsDialog")),
            shot => shot.Pixels[(caption * shot.Width) + (shot.Width / 2)] == "#ECEFF3",
            "the open dialog repaints in the setting's light");
        Assert.AreEqual("#C9D1DC", dialog[width / 2], "the dialog's edge is light Line");

        File.WriteAllText(app.WindowsThemePath, "highContrast");
        await AppDriver.WaitAsync(() => app.IsShown("ThemeNote"), Short, "the note comes back with high contrast");
        Assert.IsFalse(app.Get("ThemeCombo").Current.IsEnabled, "the theme row is greyed again");
    }

    [TestMethod]
    public async Task Drawer_row_menu_acts()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the launcher's drawer");

        // Open connects in the active new tab.
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the session to connect");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "Open closes the drawer");

        // Open in New Tab always adds a tab.
        await app.OpenSavedInNewTabAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "a new tab");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the second tab connects");

        // Edit opens the dialog filled in; it adds no tab and does not connect.
        AppDriver.Click(app.Pills()[0]);
        await app.EditSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the edit dialog");
        Assert.AreEqual(2, app.Pills().Length, "Edit adds no tab");
        Assert.AreEqual("a", app.Value("FormName"));
        Assert.AreEqual(FixtureHost.Address, app.Value("TargetField"));
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the edit dialog closed");

        // Duplicate writes NAME (2) and selects it.
        await app.ShowDrawerAsync();
        await app.DrawerMenuAsync("a", "Duplicate");
        await app.WaitSavedAsync("a (2)");
        AutomationElement copy = app.DrawerSessionRow("a (2)")
            ?? throw new InvalidOperationException("the duplicate is not in the drawer");
        Assert.IsTrue(
            ((SelectionItemPattern)copy.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
            "the duplicate is selected");
        Assert.AreEqual("duplicated as a (2)", app.Text("DrawerMessage"));

        // Delete asks in the drawer's message line with Cancel the default; Escape keeps it.
        await app.DrawerMenuAsync("a (2)", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
        await AppDriver.WaitAsync(() => app.Get("DrawerQuestionCancel").Current.HasKeyboardFocus, Short, "Cancel as the default");
        Assert.AreEqual("delete a (2)?", app.Text("DrawerMessage"));
        Assert.AreEqual("Delete", app.Text("DrawerQuestionYes"));
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerQuestionCancel"), Short, "Escape cancels the question");
        await AppDriver.PauseAsync(300); // negative window: Escape must not delete the session in this time
        Assert.IsNotNull(app.DrawerSessionRow("a (2)"), "Escape keeps the session");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "and keeps the drawer");

        await app.DrawerMenuAsync("a (2)", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionYes"), Short, "the question again");
        app.Invoke("DrawerQuestionYes");
        await app.WaitSavedAsync("a (2)", present: false);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("a (2)") is null, Short, "the row to go");
        Assert.AreEqual("deleted a (2)", app.Text("DrawerMessage"));

        // Duplicate at the limit says so in the drawer's message line.
        string many = JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = Enumerable.Range(0, 2000).Select(i => new
            {
                name = $"s{i}",
                folder = "",
                host = $"h{i}",
                port = 22,
                user = "bmr",
                auth = "password",
                keyPath = "",
                terminal = "xterm-256color",
            }),
        });
        File.WriteAllText(app.SessionsPath, many);
        app.Invoke("DrawerButton"); // close and reopen: a fresh read of the file
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer to close");
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s0") is not null, Short, "the two thousand rows");
        await app.DrawerMenuAsync("s0", "Duplicate");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "2,000 saved sessions is the limit", Short, "the limit");
    }

    [TestMethod]
    public async Task Two_thousand_saved_sessions_open_and_filter()
    {
        string[] folders = [.. Enumerable.Range(1, 40).Select(f => $"f{f:00}")];
        string many = JsonSerializer.Serialize(new
        {
            version = 5,
            folders,
            sessions = Enumerable.Range(1, 2000).Select(i => new
            {
                name = $"s{i:0000}",
                folder = $"f{((i - 1) / 50) + 1:00}",
                host = $"h{i:0000}.example",
                port = 22,
                user = "bmr",
                auth = "key",
                keyPath = "",
                terminal = "xterm-256color",
            }),
        });
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), many);
        // Under the + a long list fills to the bottom, on every opening (the
        // user, 2026-12-16: the second opening squeezed it to two rows).
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "drawerPlacement": "plus" }""");
        await using AppDriver app = await StartAsync();

        async Task ListFillsTheDrawerAsync(string what)
        {
            await AppDriver.WaitAsync(() => app.IsShown("DrawerTree") && app.DrawerFolderRow("f01") is not null, TimeSpan.FromSeconds(5), what + ": the list");
            Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;
            await AppDriver.WaitAsync(
                () => app.DrawerRows().Count(row => !row.Current.IsOffscreen && row.Current.BoundingRectangle.Height > 0 && drawer.Contains(row.Current.BoundingRectangle)) >= 10,
                Short,
                what + ": under the + the long list shows at least 10 rows");
            Assert.IsTrue(drawer.Contains(app.Get("DrawerNewSession").Current.BoundingRectangle), what + ": New Session stays in view");
        }

        await app.ShowDrawerAsync();
        await ListFillsTheDrawerAsync("the first opening");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed");
        await app.ShowDrawerAsync();
        await ListFillsTheDrawerAsync("the second opening");

        int SavedCount()
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
            return document.RootElement.GetProperty("sessions").GetArrayLength();
        }

        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.IsShown("DrawerTree"), TimeSpan.FromSeconds(5), "the drawer tree");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("f01") is not null, TimeSpan.FromSeconds(5), "the first folder");
        AutomationElement[] rows = app.DrawerRows();
        Assert.IsTrue(rows.Length <= 300, $"the list keeps only what is on screen ({rows.Length} rows)");
        Assert.AreEqual(2000, SavedCount(), "the file loads whole");

        app.SetValue("DrawerFilter", "s1999");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s1999") is not null, TimeSpan.FromSeconds(5), "the filtered session");
        Assert.AreEqual(
            1,
            app.DrawerRows().Count(row => row.Current.AutomationId == "DrawerSession"),
            "exactly one session row is shown");

        // Clear the filter; at 2,000 a duplicate says so and writes nothing.
        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s0001") is not null, TimeSpan.FromSeconds(5), "the rows again");
        await app.DrawerMenuAsync("s0001", "Duplicate");
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "2,000 saved sessions is the limit",
            TimeSpan.FromSeconds(5),
            "the limit");
        Assert.AreEqual(2000, SavedCount(), "a refused duplicate writes nothing");

        // Delete one; a duplicate then works and the file is back at 2,000.
        app.SetValue("DrawerFilter", "s2000");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s2000") is not null, TimeSpan.FromSeconds(5), "the last row");
        await app.DrawerMenuAsync("s2000", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionYes"), TimeSpan.FromSeconds(5), "the delete question");
        app.Invoke("DrawerQuestionYes");
        await app.WaitSavedAsync("s2000", present: false);
        Assert.AreEqual(1999, SavedCount(), "the delete wrote");

        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("s0001") is not null, TimeSpan.FromSeconds(5), "the rows after the delete");
        await app.DrawerMenuAsync("s0001", "Duplicate");
        await app.WaitSavedAsync("s0001 (2)");
        Assert.AreEqual(2000, SavedCount(), "the duplicate now writes");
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
        await AppDriver.WaitAsync(() => app.Text("MessageLine").EndsWith(" · the font changes now, the rest at the next connect", StringComparison.Ordinal), Short, "Save says when it applies");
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
    public async Task Empty_user_asks_like_putty_and_kerberos_is_offered()
    {
        await using AppDriver app = await StartAsync();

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
    public async Task A_lost_connection_retries_then_waits_for_r()
    {
        // The schedule is the setting's: 1 s then 3 s, the last repeating; 12 s
        // to give up, long enough for the stepped status lines to show (the
        // give-up override is still the test's switch).
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "reconnectDelaysSeconds": [1, 3] }""");
        var env = new Dictionary<string, string> { ["SSH_RECONNECT_GIVEUP"] = "12" };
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

        // The server stays away: the schedule steps 1 s, 3 s, then 3 s; after
        // the give-up time the tab waits for r.
        StopFixture();
        try
        {
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("attempt 1 · next in 3 s", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "the second delay after the first try");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("attempt 2 · next in 3 s", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "the last delay repeats");
            await term.WaitForAsync("[could not reconnect for 12 s: ", TimeSpan.FromSeconds(30));
            Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");
            StringAssert.Contains(app.Pills()[0].Current.ItemStatus, "closed", "the given-up tab says closed");
            Assert.IsFalse(app.IsShown("ConnectButton"), "the terminal stays, not the connect screen");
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
    public async Task R_after_exit_asks_its_password_in_the_terminal()
    {
        await using AppDriver app = await StartAsync();
        StringAssert.StartsWith(await app.ConnectAsync(Modern, password: Password), "connected");
        Term term = await app.ActiveTerminalAsync();
        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's links");
        await term.TypeAsync("r");
        await term.WaitForAsync("Password:", Short);
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "no dialog for a typed password");
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the password reconnects");
    }
    [TestMethod]
    public async Task Connecting_can_be_cancelled()
    {
        await using var relay = new TcpRelay(2222, holdUpstream: true);
        await using AppDriver app = await StartAsync();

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
        Assert.AreEqual("no connections", app.Text("EmptyState"), "the empty state");
        Assert.IsFalse(app.HasExited, "the app is still up");
        // A cancel closes the socket at once (PLAN.md 2; it stayed until the
        // 10 s connect timeout before 2026-12-14): 3 s, not 10.
        await AppDriver.WaitAsync(() => relay.Open == 0, TimeSpan.FromSeconds(3), "the app closed its relay pair");

        // A tab opened from the drawer connects without the dialog; closing it
        // while connecting asks nothing and leaves the app up.
        File.WriteAllText(app.SessionsPath, JsonSerializer.Serialize(new
        {
            version = 2,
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
            { "version": 3, "sessions": [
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

    /// <summary>
    /// Closing a tab while the server is still flooding it: the session's
    /// reader kept feeding a terminal whose window was already gone (the
    /// network teardown runs in the background), and the app died (seen
    /// 2026-11-27, against the Pi, on the first close).
    /// </summary>
    [TestMethod]
    public async Task Closing_a_flooding_tab_keeps_the_app_up()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            for (int round = 1; round <= 2; round++) // two rounds: the crash was on the first close (vetting L-7)
            {
                if (round > 1)
                {
                    app.Invoke("EmptyNewConnection");
                    await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the new-connection dialog");
                    _ = await app.ConnectAsync(Modern, password: Password);
                    page = await app.ActiveTerminalAsync();
                }

                await page.RunAsync("cat /dev/urandom | base64");
                // Closing while the server is still flooding it: wait until the
                // screen is full of output instead of guessing 1.5 s.
                await AppDriver.WaitAsync(
                    () => page.VisibleText().Length > 2000,
                    TimeSpan.FromSeconds(5),
                    "the flood to fill the screen");
                string floodTitle = app.PillTitle(app.Pills().Length - 1);
                await app.ClosePillAsync(^1);
                Assert.AreEqual($"close {floodTitle}?", await app.WaitConfirmAsync());
                app.ConfirmYes();
                // The tab going first anchors the window on the teardown, which
                // is what the crash was in (vetting L-7).
                await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the closed tab gone");
                await AppDriver.PauseAsync(1000); // the teardown window
                Assert.IsFalse(app.HasExited, $"the app ended when a flooding tab was closed (round {round})");
            }
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Closing_tabs_on_dead_connections_stays_responsive()
    {
        await using var relay = new TcpRelay(2222);
        // The relay's port is a new host to the app: trust the fixture's key
        // there, as a person would have (since login-prompts stage 2 an unknown
        // key is asked in the terminal, which this test does not answer).
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ');
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        await using AppDriver app = await StartAsync();

        for (int i = 0; i < 3; i++)
        {
            if (i > 0)
            {
                app.Invoke("NewTabButton");
                await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, $"the dialog for tab {i + 1}");
            }

            await app.ConnectAsync($"sshtest@127.0.0.1:{relay.Port}", password: Password);
        }

        relay.Freeze();

        // Two connected tabs close one after another; the frozen sockets must
        // not hold the UI thread while their teardown waits.
        for (int remaining = 2; remaining >= 1; remaining--)
        {
            string title = app.PillTitle(app.Pills().Length - 1);
            await app.ClosePillAsync(^1);
            Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());
            var watch = Stopwatch.StartNew();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == remaining, TimeSpan.FromSeconds(1), "the tab to close");
            watch.Stop();
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(1), $"closing took {watch.Elapsed}");
        }

        // The last connected tab goes with the window; the exit is bounded too.
        app.Close();
        Assert.AreEqual("1 session open · close it?", await app.WaitConfirmAsync());
        var exit = Stopwatch.StartNew();
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(3), "the app to exit");
        exit.Stop();
        Assert.IsTrue(exit.Elapsed < TimeSpan.FromSeconds(3), $"exit took {exit.Elapsed}");
    }

    [TestMethod]
    public async Task Reconnect_asks_for_the_passphrase()
    {
        await using AppDriver app = await StartAsync();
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
    public async Task A_failed_connect_puts_the_keyboard_on_connect()
    {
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

        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine").Contains("connection refused", StringComparison.Ordinal),
            Short,
            "the retry action tries again");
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
    public async Task A_forward_whose_target_refuses_says_so()
    {
        int refusedPort = FreePort();
        await using AppDriver app = await StartAsync();
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("EditForwardsButton"), Short, "the advanced options");
        await app.SetFormForwardsAsync($"L {refusedPort}:127.0.0.1:1");

        string status = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        StringAssert.Contains(status, $"fwd L {refusedPort}", "the forward is listening");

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
    }

    /// <summary>
    /// Watches for the bell's flash: a visible window of the app's, other than the
    /// main one, over the terminal's top-left. Its largest rectangle, and how long it
    /// stayed; an empty rectangle when none showed before the token ends.
    /// </summary>
    private static (Rect Flash, TimeSpan Shown) WatchFlash(AppDriver app, Rect terminal, CancellationToken token)
    {
        Rect largest = Rect.Empty;
        Stopwatch? shown = null;
        while (!token.IsCancellationRequested)
        {
            Rect? flash = app.OtherVisibleWindows()
                .Where(r => r.Contains(new Point(terminal.Left + 4, terminal.Top + 4)))
                .Select(r => (Rect?)r)
                .FirstOrDefault();
            if (flash is { } seen)
            {
                shown ??= Stopwatch.StartNew();
                if (largest.IsEmpty || seen.Height * seen.Width > largest.Height * largest.Width)
                {
                    largest = seen;
                }
            }
            else if (shown is not null)
            {
                return (largest, shown.Elapsed);
            }

            Thread.Sleep(2);
        }

        return (largest, shown?.Elapsed ?? TimeSpan.Zero);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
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
            () => File.Exists(opened) && File.ReadAllText(opened).TrimEnd('\n') == $"http://localhost:{port}/",
            Short,
            "Open in browser");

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
    public async Task The_forwards_card_closes_when_the_tab_changes()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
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

    [TestMethod]
    public async Task Old_logs_are_removed_at_start()
    {
        string logs = Path.Combine(_directory, "logs");
        Directory.CreateDirectory(logs);
        string oldApp = Path.Combine(logs, "old-app.log");
        string oldOther = Path.Combine(logs, "old-other.log");
        File.WriteAllText(oldApp, "== sshtest@127.0.0.1:2222 · started 2020-01-01 00:00:00 ==\nold\n");
        File.WriteAllText(oldOther, "hello\n");
        DateTime tenDaysAgo = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(oldApp, tenDaysAgo);
        File.SetLastWriteTimeUtc(oldOther, tenDaysAgo);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { logFolder = logs, logKeepDays = 7 }));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => !File.Exists(oldApp), TimeSpan.FromSeconds(10), "the old app log is removed at start");
        Assert.IsTrue(File.Exists(oldOther), "a file the app did not write stays");
    }

    [TestMethod]
    public async Task A_session_logs_its_output_to_a_file()
    {
        string logs = Path.Combine(_directory, "logs");
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
        {
            logFolder = logs,
            logTimestamps = false,
        }));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "logged", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", log = true },
                new { name = "plain", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("logged");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the logged tab connects");
        StringAssert.Contains(app.Text("StatusLine"), " · logging", "the log is on the status line");
        StringAssert.Contains(app.Get("StatusLine").Current.HelpText, " · logging to ", "the path is in the tooltip");

        string[] files = Directory.GetFiles(logs, "logged-*.log");
        Assert.AreEqual(1, files.Length, "one log for the tab");
        string[] first = ReadLog(files[0]).Split('\n');
        StringAssert.StartsWith(first[0], "== sshtest@", "the header names the login");
        StringAssert.EndsWith(first[0], " ==", "the header's end");

        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("PS1='$ '; clear");
        await page.RunAsync("printf 'log-%s\\n' $((6*7)); printf '\\033[31mred\\033[0m\\n'");
        await page.WaitForAsync("log-42");

        // Output that keeps coming reaches the file every second (vetting I-2):
        // 20 lines, 4 a second, so the loop runs 5 s.
        await page.RunAsync("for i in $(seq 1 20); do echo tick-$i; sleep 0.25; done");
        await page.WaitForAsync("tick-4");
        await AppDriver.WaitAsync(() => ReadLog(files[0]).Contains("tick-4", StringComparison.Ordinal), TimeSpan.FromMilliseconds(2500), "the log reaches the disk while output keeps coming");
        Assert.IsFalse(page.Text().Contains("tick-20", StringComparison.Ordinal), "the output was still coming when the file had it");
        await page.WaitForAsync("tick-20");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement logItem = await app.WaitMenuItemAsync("Log to File", Short);
        Assert.AreEqual(
            ToggleState.On,
            ((TogglePattern)logItem.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState,
            "a running log shows as checked");
        AppDriver.Click(logItem);
        await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging stops");

        string text = ReadLog(files[0]);
        string[] lines = text.Split('\n');
        Assert.IsTrue(lines.Any(line => line.TrimEnd() == "log-42"), "the output is in the file");
        Assert.IsTrue(lines.Any(line => line.TrimEnd() == "red"), "the coloured line is plain text");
        Assert.IsFalse(text.Contains('\u001b'), "no escape survives into the file");
        Assert.IsTrue(
            lines.Last(line => line.Length > 0).StartsWith("== stopped ", StringComparison.Ordinal),
            $"the stop line ends the file; last line '{lines.Last(line => line.Length > 0)}', {lines.Length} lines");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement stoppedItem = await app.WaitMenuItemAsync("Log to File", Short);
        Assert.AreEqual(
            ToggleState.Off,
            ((TogglePattern)stoppedItem.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState,
            "a stopped log shows as unchecked");
        AppDriver.Click(stoppedItem);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging starts again");
        await page.RunAsync("echo again-$((2*3))");
        await page.WaitForAsync("again-6");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Log to File", Short));
        await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging stops again");

        string[] all = Directory.GetFiles(logs, "logged-*.log");
        Assert.AreEqual(2, all.Length, "a second file for the second log");
        Assert.IsTrue(all.Any(file => ReadLog(file).Contains("again-6", StringComparison.Ordinal)), "the second log has its output");

        await app.OpenSavedInNewTabAsync("plain");
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the plain tab connects");
        Assert.IsFalse(app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), "a session without log does not log");
        Assert.IsFalse(Directory.GetFiles(logs, "plain-*.log").Length > 0, "no file for the plain session");

        await app.OpenContextMenuAsync(app.Pills()[^1]);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the form from Edit Session");
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "LogCheck"), "the form's log box is unticked");
        app.SelectCombo("ProtocolCombo", "rdp");
        await AppDriver.WaitAsync(() => !app.IsShown("LogCheck"), Short, "no log box for rdp");

        // Logoff closes like a confirmed close (vetting B-1): the running log
        // gets its stop line and the window is saved, instead of the close
        // being cancelled and every tab left running.
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ConnectDialog"), Short, "the edit form closed");
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the logged tab is active");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Log to File", Short));
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging on before logoff");
        await page.RunAsync("echo bye-$((3*3))");
        await page.WaitForAsync("bye-9");
        // No window file before the logoff, so one after it is the logoff's
        // save. A time comparison failed by 1 ms on a file written after the
        // logoff: Windows stamps files from a coarser clock (nightly 708).
        string windowPath = Path.Combine(_directory, "window.json");
        File.Delete(windowPath);
        await app.EndWindowsSessionAsync();

        // The tab's log is closed before the process ends: its tail and the
        // stopped line, exactly as SessionLog writes it, end the file (vetting R45-1).
        string lastLog = Directory.GetFiles(logs, "logged-*.log")
            .OrderByDescending(File.GetLastWriteTime)
            .Select(ReadLog)
            .First();
        string lastLine = lastLog.Split('\n').Last(line => line.Length > 0);
        StringAssert.Matches(lastLine, new Regex(@"^== stopped \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} ==$"), "logoff wrote the log's stop line: " + lastLine);
        Assert.IsTrue(lastLog.EndsWith(lastLine + "\n", StringComparison.Ordinal), "the stop line and its newline end the file");
        Assert.IsTrue(lastLog.Split('\n').Any(line => line.TrimEnd() == "bye-9"), "the output just before logoff is in the file");
        string saveTrace = string.Join(" | ", (File.Exists(app.KeyTracePath) ? File.ReadAllLines(app.KeyTracePath) : []).Where(line => line.Contains(" window-save", StringComparison.Ordinal)));
        Assert.IsTrue(File.Exists(windowPath), $"logoff saved the window (trace: {saveTrace})");

        // The app keeps the file open with write access; a reader must share it.
        static string ReadLog(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task A_signed_update_is_offered_and_restarts_into_it()
    {
        const string Tag = "261299.1";
        string copy = Path.Combine(_directory, "Ssh.App.exe");
        File.Copy(Exe, copy, overwrite: true);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));
        byte[] exeBytes = File.ReadAllBytes(Exe);
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        string signature = Convert.ToBase64String(
            key.SignData(exeBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        (HttpListener good, Task goodLoop, string goodUrl) = StartUpdateServer(exeBytes, signature, Tag);
        Process? restarted = null;
        HttpListener? bad = null;
        Task? badLoop = null;
        try
        {
            var env = new Dictionary<string, string>
            {
                ["SSH_UPDATE_URL"] = goodUrl,
                ["SSH_UPDATE_KEY"] = publicKey,
                ["SSH_UPDATE_VERSION"] = "261213.2",
                ["SSH_UPDATE_DELAY_MS"] = "500",
            };
            await using (AppDriver app = await AppDriver.StartAsync(copy, _directory, env, testName: TestContext.TestName))
            {
                await AppDriver.WaitAsync(
                    () => app.IsShown("UpdatePill") && app.AllText().Contains("update " + Tag, StringComparison.Ordinal),
                    TimeSpan.FromSeconds(30),
                    "UpdatePill shows update " + Tag);
                IntPtr[] windows = app.AppWindowHandles();
                await app.ChordAsync(0x4E, ctrl: true, shift: true);
                AppDriver second = await app.WaitNewAppWindowAsync(windows, "a second window");
                await AppDriver.WaitAsync(() => second.IsShown("UpdatePill"), Short, "the update pill shows in every window");
                await AppDriver.WaitAsync(
                    () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    Short,
                    "the startup tab connects");
                _ = await TabMenuAsync(app);
                AppDriver.Click(await app.WaitMenuItemAsync("About", Short));
                await AppDriver.WaitAsync(() => app.Find("AboutDialog") is not null, Short, "About opens");
                await AppDriver.WaitAsync(
                    () => app.Text("AboutVersionNote") == "click to update",
                    Short,
                    "the version row offers the update");
                app.Invoke("AboutUpdateLink");
                await AppDriver.WaitAsync(() => app.Find("AboutDialog") is null, Short, "About closes");
                await AppDriver.WaitAsync(() => app.IsShown("UpdateCard"), Short, "the update card");
                Assert.AreEqual($"GlitchPipe {Tag} is ready", app.Text("UpdateCardTitle"), "the card's title");
                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("UpdateCard"), Short, "Escape closes the update card");
                AppDriver.Click(app.Get("UpdatePill"));
                await AppDriver.WaitAsync(() => app.IsShown("UpdateCard"), Short, "the update card");
                Assert.AreEqual($"GlitchPipe {Tag} is ready", app.Text("UpdateCardTitle"), "the card's title");
                await app.WaitFocusAsync("UpdateRestartButton", "Restart Now is the default button");

                app.Invoke("UpdateRestartButton");
                await AppDriver.WaitAsync(() => File.Exists(copy + ".old"), TimeSpan.FromSeconds(15), "the old exe is set aside");
                await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(15), "the old process exits");
                await AppDriver.WaitAsync(() => !File.Exists(copy + ".old"), TimeSpan.FromSeconds(30), "the new instance deletes the .old exe");
                await AppDriver.WaitAsync(() => ProcessFrom(copy) is not null, Short, "a process runs from the copy's path");
                restarted = ProcessFrom(copy);
                Assert.IsNotNull(restarted, "a process runs from the copy's path");
            }

            // The restarted window would take focus from the next app's menu: close it first.
            CloseRestarted(restarted);
            restarted = null;

            // The bad signature: a fresh copy and a .sig over different bytes
            // must leave no pill, and About must say why.
            string badDirectory = Path.Combine(_directory, "bad");
            Directory.CreateDirectory(badDirectory);
            string badCopy = Path.Combine(badDirectory, "Ssh.App.exe");
            File.Copy(Exe, badCopy, overwrite: true);
            File.WriteAllText(Path.Combine(badDirectory, "known_hosts"), KnownHostLine());
            File.WriteAllText(Path.Combine(badDirectory, "sessions.json"), JsonSerializer.Serialize(new
            {
                version = 2,
                sessions = new object[]
                {
                    new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                },
            }));
            byte[] otherBytes = [.. exeBytes, 7];
            string badSignature = Convert.ToBase64String(
                key.SignData(otherBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            (bad, badLoop, string badUrl) = StartUpdateServer(exeBytes, badSignature, Tag);
            var badEnv = new Dictionary<string, string>
            {
                ["SSH_UPDATE_URL"] = badUrl,
                ["SSH_UPDATE_KEY"] = publicKey,
                ["SSH_UPDATE_VERSION"] = "261213.2",
                ["SSH_UPDATE_DELAY_MS"] = "500",
            };
            await using AppDriver badApp = await AppDriver.StartAsync(badCopy, badDirectory, badEnv, testName: TestContext.TestName);
            // The startup tab's connect focuses its terminal, which would close a menu opened before it.
            await AppDriver.WaitAsync(
                () => badApp.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the startup tab connects");
            (IntPtr menu, _, _) = await TabMenuAsync(badApp);
            AppDriver.Click(await badApp.WaitMenuItemAsync("About", Short));
            await AppDriver.WaitAsync(() => badApp.Find("AboutDialog") is not null, Short, "About opens");
            await AppDriver.WaitAsync(
                () => badApp.Text("AboutVersionNote") == $"(update {Tag} refused: bad signature)",
                Short,
                "the update check finishes");
            // Negative window: a file that never verified must never raise a pill.
            await AppDriver.PauseAsync(3000);
            Assert.IsFalse(badApp.IsShown("UpdatePill"), "no pill for a signature that does not verify");
            Assert.IsNull(badApp.Find("AboutUpdate"), "the updates row is gone");
        }
        finally
        {
            if (bad is not null)
            {
                bad.Stop();
                bad.Close();
                if (badLoop is not null)
                {
                    try
                    {
                        await badLoop;
                    }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
                    {
                    }
                }
            }

            good.Stop();
            good.Close();
            try
            {
                await goodLoop;
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
            {
            }

            if (restarted is null)
            {
                // A failure before the assertion may leave the restarted copy
                // running from the test folder: close it like the happy path.
                restarted = ProcessFrom(copy);
            }

            CloseRestarted(restarted);
        }

        static void CloseRestarted(Process? process)
        {
            if (process is null)
            {
                return;
            }

            if (!process.HasExited)
            {
                process.CloseMainWindow();
                if (!process.WaitForExit(10_000))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5_000);
                }
            }

            process.Dispose();
        }
    }

    /// <summary>A tiny releases API on a free loopback port: releases/latest, the exe and its .sig.</summary>
    internal static (HttpListener Listener, Task Loop, string BaseUrl) StartUpdateServer(byte[] exeBytes, string signature, string tag)
    {
        int port = FreePort();
        string baseUrl = $"http://127.0.0.1:{port}";
        string latest = JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"{baseUrl}/release/{tag}",
            assets = new object[]
            {
                new { name = $"Ssh.App-{tag}.exe", browser_download_url = $"{baseUrl}/Ssh.App-{tag}.exe" },
                new { name = $"Ssh.App-{tag}.exe.sig", browser_download_url = $"{baseUrl}/Ssh.App-{tag}.exe.sig" },
            },
        });
        byte[] latestBytes = Encoding.UTF8.GetBytes(latest);
        byte[] signatureBytes = Encoding.UTF8.GetBytes(signature);
        var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl + "/");
        listener.Start();
        Task loop = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    break;
                }

                try
                {
                    string path = context.Request.Url?.AbsolutePath ?? string.Empty;
                    byte[]? body = path == "/releases/latest" ? latestBytes
                        : path == $"/Ssh.App-{tag}.exe" ? exeBytes
                        : path == $"/Ssh.App-{tag}.exe.sig" ? signatureBytes
                        : null;
                    if (body is null)
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                        continue;
                    }

                    context.Response.StatusCode = 200;
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                {
                    // The client went away or the listener stopped.
                }
            }
        });
        return (listener, loop, baseUrl);
    }

    /// <summary>The app process running from <paramref name="path"/>, if one is still alive.</summary>
    private static Process? ProcessFrom(string path)
    {
        string wanted = Path.GetFullPath(path);
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            try
            {
                if (!process.HasExited && process.MainModule?.FileName is { } name &&
                    string.Equals(Path.GetFullPath(name), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    return process;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Exited while read, or not readable.
            }

            process.Dispose();
        }

        return null;
    }

    [TestMethod]
    public async Task The_last_tabs_reopen_when_asked()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 1 },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the startup tab b");
            await app.OpenSavedInNewTabAsync("a");
            await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a opens");
            await app.OpenSavedInNewTabAsync("c");
            await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c opens");

            // The record is written when a tab knows its session, not only at close.
            string tabsPath = Path.Combine(_directory, "tabs.json");
            await AppDriver.WaitAsync(
                () => File.Exists(tabsPath) && RecordedSessions(tabsPath) == "b|a|c",
                Short,
                "tabs.json lists c once it connects");

            // A Duplicate is a second shell of its session, and it is recorded
            // as one, right where it sits (PLAN.md 3.6, the spec's "record every
            // terminal tab"): b|a|a*|c. The old "each session once" line is
            // replaced on purpose.
            await app.OpenContextMenuAsync(app.Pills()[1]);
            AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
            await AppDriver.WaitAsync(() => app.Pills().Length == 4 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the duplicate connects");

            await AppDriver.WaitAsync(
                () => RecordedSessions(tabsPath) == "b|a|a*|c",
                Short,
                "the record keeps the duplicate where it sits");

            // c goes into a group of its own on the right before the window closes.
            AppDriver.Click(app.Pills().First(pill => pill.Current.Name == "c tab"));
            await AppDriver.WaitAsync(() => app.Pills().First(pill => pill.Current.Name == "c tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "c has the keyboard");
            await app.ChordAsync(0x27, ctrl: true, alt: true, shift: true);
            await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is not null, Short, "c in a group of its own");
            // The split is the group layout, not the session names: wait for
            // that record too (vetting L-5).
            await AppDriver.WaitAsync(() => SplitIntoTwoGroups(tabsPath), Short, "the group layout after the split");
            await AppDriver.WaitAsync(() => RecordedSessions(tabsPath) == "b|a|a*|c", Short, "the record after the split");
        }

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 4 &&
                    app.GroupPills(0).Length == 3 &&
                    app.GroupPills(1).Length == 1 &&
                    app.GroupPills(0)[2].Current.Name == "a tab" &&
                    app.GroupPills(1)[0].Current.Name == "c tab",
                Short,
                "the four tabs came back, c in its own group, the duplicate titled a tab");
            Assert.AreEqual(4, app.Pills().Length, "every terminal tab came back");
            Assert.AreEqual("b tab,a tab,a tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "the first group's tabs, in order");
            Assert.AreEqual("c tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "c came back in its group");
            Assert.IsTrue(app.Pills()[3].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "c has the keyboard again");
            for (int index = 0; index < 3; index++)
            {
                AppDriver.Click(app.GroupPills(0)[index]);
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"group 1's tab {index} connects");
            }

            // The duplicate came back as a second shell on the first a's connection.
            AppDriver.Click(app.GroupPills(0)[2]);
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("shared with a", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15),
                "the duplicate shares a's connection");

            // Opening the recorded tabs again does not shorten the record: this
            // start is one (a start of its own only to check it was ~3 s; the
            // 2026-12-14 slow-test findings, B).
            Assert.AreEqual("b|a|a*|c", RecordedSessions(Path.Combine(_directory, "tabs.json")), "a start does not shorten the record");
        }

        Assert.AreEqual("b|a|a*|c", RecordedSessions(Path.Combine(_directory, "tabs.json")), "nor does its close");

        // A connect-at-startup session the record never named joins the keyboard's
        // group at the end (vetting C-1): d is not in b|a|a*|c, and c has the keyboard.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 1 },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "d", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 2 },
            },
        }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 5, Short, "the startup tab d gets a pill");
            Assert.AreEqual("d tab", app.GroupPills(1).Last().Current.Name, "d joins the keyboard's group at the end");
            AppDriver.Click(app.GroupPills(1).Last());
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "d connects");
        }

        // Restore the sessions for the legs after it.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true, startupOrder = 1 },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = false }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "only the startup tab");
            Assert.AreEqual("b tab", app.Pills()[0].Current.Name, "b alone");
        }

        // A start with no startup sessions still records and reopens tabs.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { reopenTabs = true }));
        string noStartupTabsPath = Path.Combine(_directory, "tabs.json");
        File.Delete(noStartupTabsPath);
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Find("SessionDrawer") is not null || app.Find("ConnectDialog") is not null,
                Short,
                "the launcher or the dialog with no startup sessions");
            await app.OpenSavedAsync("a");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects without startup");
            await app.OpenSavedInNewTabAsync("c");
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "c connects without startup");
            await AppDriver.WaitAsync(
                () => File.Exists(noStartupTabsPath) && RecordedSessions(noStartupTabsPath) == "a|c",
                Short,
                "tabs are recorded without startup sessions");
        }

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 2 && app.Pills()[1].Current.ItemStatus == "on",
                Short,
                "the last tabs came back without startup sessions");
            Assert.AreEqual("a tab", app.Pills()[0].Current.Name, "a first");
            Assert.AreEqual("c tab", app.Pills()[1].Current.Name, "then c");
            for (int index = 0; index < 2; index++)
            {
                AppDriver.Click(app.Pills()[index]);
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"tab {index} connects");
            }
        }

        // A Duplicate waits only for its own original: pw, still asking for a
        // password nobody types, must not hold it (2026-12-11: a layout's
        // Duplicate stayed "new" while another tab asked).
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "pw", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = string.Empty, terminal = "xterm-256color" },
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        File.WriteAllText(noStartupTabsPath, JsonSerializer.Serialize(new
        {
            version = 2,
            tabs = new object[] { new { session = "pw" }, new { session = "a" }, new { session = "a", duplicate = true } },
            keyboard = 1,
        }));
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "pw, a and a's duplicate");
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal), Short, "pw asks in the background");
            AppDriver.Click(app.Pills()[2]);
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("shared with a", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15),
                "the duplicate shares a's connection while pw still asks");
            Assert.IsTrue(app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal), "pw is still asking");
        }

        /// <summary>True once tabs.json's layout has a split: the two groups the chord made (vetting L-5).</summary>
        static bool SplitIntoTwoGroups(string path)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                return document.RootElement.TryGetProperty("layout", out JsonElement layout) &&
                    layout.ValueKind == JsonValueKind.Object &&
                    layout.TryGetProperty("split", out JsonElement split) &&
                    split.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(split.GetString());
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return false;
            }
        }
    }

    [TestMethod]
    public async Task A_saved_layout_opens_its_sessions_in_their_places()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        string layoutsPath = Path.Combine(_directory, "layouts.json");

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Find("SessionDrawer") is not null || app.Find("ConnectDialog") is not null, Short, "the launcher");
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        AppDriver.Click(app.Pills().First(pill => pill.Current.Name == "b tab"));
        await AppDriver.WaitAsync(
            () => app.Pills().First(pill => pill.Current.Name == "b tab").Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            Short,
            "b has the keyboard");
        // b goes into a group below a: its strip is under the title bar.
        await app.ChordAsync(0x28, ctrl: true, alt: true, shift: true);
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is not null, Short, "b in a group of its own below");

        // ≡ → Save Layout…: the suggested name, the rule for an empty one, then pair.
        app.Invoke("TabMenuButton");
        AppDriver.Click(await app.WaitMenuItemAsync("Save Layout…", Short));
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutNameField"), Short, "the layout name field");
        Assert.AreEqual("layout 1", app.Value("DrawerLayoutNameField"), "the suggested name");

        // Cancel beside the field leaves the save: nothing is written.
        app.Invoke("DrawerLayoutNameCancel");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerLayoutNameField"), Short, "Cancel closes the save");
        Assert.IsFalse(File.Exists(layoutsPath), "a cancelled save writes nothing");
        app.Invoke("TabMenuButton");
        AppDriver.Click(await app.WaitMenuItemAsync("Save Layout…", Short));
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutNameField"), Short, "the layout name field again");
        await app.WaitFocusAsync("DrawerLayoutNameField", "the layout name field");
        app.SetValue("DrawerLayoutNameField", string.Empty);
        await app.TypeIntoFocusAsync(string.Empty, enter: true);
        // The posted Enter may still be queued: wait for the refusal line
        // (vetting L-17).
        await AppDriver.WaitAsync(
            () => app.Text("DrawerLayoutMessage") == SavedLayouts.NameRule,
            Short,
            "an empty name is refused, under the field");
        Assert.IsTrue(app.IsShown("DrawerLayoutNameField"), "the field keeps the bad name");
        app.SetValue("DrawerLayoutNameField", "pair");
        app.Invoke("DrawerLayoutSave");
        await AppDriver.WaitAsync(() => app.DrawerLayoutRow("pair") is not null, Short, "Save saves the pair layout");

        AutomationElement pair = app.DrawerLayoutRow("pair")!;
        AutomationElement count = pair.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerLayoutCount"))
            ?? throw new InvalidOperationException("the pair row has no tab count");
        Assert.AreEqual("2", count.Current.Name, "the row counts its tabs");
        Assert.AreEqual("a, b", pair.Current.HelpText, "the tooltip lists the tabs");
        await AppDriver.WaitAsync(() => LayoutNames(layoutsPath) == "pair" && LayoutTabs(layoutsPath, "pair") == 2, Short, "layouts.json holds pair with two tabs");

        // Close both tabs: the layout opens into an empty window. b's question
        // hangs under b's own pill in the lower strip, not under the title bar.
        Rect bPill = app.GroupPills(1)[0].Current.BoundingRectangle;
        await app.ClosePillAsync(1);
        Assert.AreEqual("close b?", await app.WaitConfirmAsync());
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect bCard = Card(app);
        Assert.IsTrue(bCard.Top >= (bPill.Bottom / scale) - 1, $"the question hangs under b's pill in the lower strip: card top {bCard.Top:0}, pill bottom {bPill.Bottom / scale:0}");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "1 tab left");
        await app.ClosePillAsync(0);
        await app.WaitConfirmAsync();
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "no tabs left");

        await app.DrawerLayoutMenuAsync("pair", "Open");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.GroupPills(1).Length == 1, Short, "pair opens in its places");
        Assert.AreEqual("a tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "a came back in group 1");
        Assert.AreEqual("b tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "b came back in its group");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "b has the keyboard again");
        for (int index = 0; index < 2; index++)
        {
            AppDriver.Click(app.Pills()[index]);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"the layout's tab {index} connects");
        }

        // A second open, with tabs open, asks once and replaces them (PLAN.md 4.5,
        // the user 2026-12-11): the beside column is replaced on purpose.
        await app.DrawerLayoutMenuAsync("pair", "Open");
        Assert.AreEqual("2 sessions open · close them and open pair?", await app.WaitConfirmAsync());
        Assert.AreEqual("Open", app.Text("ConfirmYesButton"));
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
        Assert.AreEqual(2, app.Pills().Length, "Cancel keeps the open tabs");
        AutomationElement before = app.Pills()[0];
        await app.DrawerLayoutMenuAsync("pair", "Open");
        await app.WaitConfirmAsync();
        app.ConfirmYes();
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 2 } pills && !pills.Any(pill => Automation.Compare(pill, before)) && app.GroupPills(1).Length == 1,
            Short,
            "the layout replaces the open tabs");
        Assert.AreEqual("a tab", string.Join(',', app.GroupPills(0).Select(pill => pill.Current.Name)), "a in group 1 again");
        Assert.AreEqual("b tab", string.Join(',', app.GroupPills(1).Select(pill => pill.Current.Name)), "b in its group again");
        Assert.IsTrue(app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), "the layout's keyboard tab has it");

        // Saving over pair asks, and Replace writes the joined window: one group.
        await app.ChordAsync(0x26, ctrl: true, alt: true, shift: true); // b back up into a's group
        await AppDriver.WaitAsync(() => app.Find("GroupTabStrip") is null, Short, "one group again");
        // The question is in the layouts section, right under the field, not at
        // the drawer's foot where it went unseen (2026-12-11); Cancel keeps the
        // field and its name, and Replace then writes it.
        await app.SaveLayoutAsync("pair");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutCancel"), Short, "the replace question");
        Assert.AreEqual("replace the layout pair?", app.Text("DrawerLayoutMessage"));
        Assert.AreEqual("Replace", app.Text("DrawerLayoutYes"));
        Rect asked = app.Get("DrawerLayoutMessage").Current.BoundingRectangle;
        Rect field = app.Get("DrawerLayoutNameField").Current.BoundingRectangle;
        Rect tree = app.Get("DrawerTree").Current.BoundingRectangle;
        Assert.IsTrue(asked.Top >= field.Bottom - 1 && asked.Bottom <= tree.Top + 1, $"the question sits between the field and the sessions: field {field}, question {asked}, tree {tree}");
        app.Invoke("DrawerLayoutCancel");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerLayoutCancel"), Short, "the question gone after Cancel");
        Assert.AreEqual("pair", app.Value("DrawerLayoutNameField"), "Cancel keeps the field and its name");
        await app.WaitFocusAsync("DrawerLayoutNameField", "the field has the keyboard again");

        // Clicking the layout's row while saving picks it to save over: its name
        // goes into the field and the question asks; it does not open it
        // (2026-12-11: the click opened the layout).
        app.SetValue("DrawerLayoutNameField", "other");
        await app.DragAsync(app.DrawerLayoutRow("pair")!, 0); // a press and release in place, as the drawer's drag tests reach its rows
        try
        {
            await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutCancel"), Short, "the replace question after the row click");
        }
        catch (TimeoutException ex)
        {
            // Which way it went wrong (full gate 490): the save closed and the
            // click opened the layout, or the click never arrived.
            throw new TimeoutException(
                $"{ex.Message}; name field shown: {app.IsShown("DrawerLayoutNameField")}, layout opened (its question up): {app.IsShown("ConfirmText")}, pills: {app.Pills().Length}",
                ex);
        }
        Assert.AreEqual("replace the layout pair?", app.Text("DrawerLayoutMessage"), "the clicked layout is the one asked about");
        Assert.AreEqual("pair", app.Value("DrawerLayoutNameField"), "the click put its name in the field");
        Assert.IsFalse(app.IsShown("ConfirmText"), "the click did not open the layout");
        app.Invoke("DrawerLayoutYes");
        await AppDriver.WaitAsync(() => LayoutIsOneGroup(layoutsPath, "pair"), Short, "pair holds one group now");

        // Rename through the row menu, then delete: the last one hides the section.
        await app.DrawerLayoutMenuAsync("pair", "Rename…");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutNameField"), Short, "the rename field");
        Assert.AreEqual("pair", app.Value("DrawerLayoutNameField"), "the name is in the field");
        await app.WaitFocusAsync("DrawerLayoutNameField", "the rename field");
        await app.TypeIntoFocusAsync("quad", enter: true);
        await AppDriver.WaitAsync(() => app.DrawerLayoutRow("quad") is not null && app.DrawerLayoutRow("pair") is null, Short, "renamed to quad");

        await app.DrawerLayoutMenuAsync("quad", "Delete");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerLayoutCancel"), Short, "the delete question");
        Assert.AreEqual("delete the layout quad?", app.Text("DrawerLayoutMessage"));
        app.Invoke("DrawerLayoutYes");
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerLayoutsSection"), Short, "the section goes with the last layout");
        await AppDriver.WaitAsync(() => LayoutNames(layoutsPath) == string.Empty, Short, "layouts.json has no layouts");

        static string LayoutNames(string path)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                return string.Join(',', document.RootElement.GetProperty("layouts").EnumerateArray().Select(layout => layout.GetProperty("name").GetString()));
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException)
            {
                return "<none>";
            }
        }

        static int LayoutTabs(string path, string name)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement layout = document.RootElement.GetProperty("layouts").EnumerateArray()
                    .First(item => item.GetProperty("name").GetString() == name);
                return layout.GetProperty("tabs").GetArrayLength();
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return -1;
            }
        }

        static bool LayoutIsOneGroup(string path, string name)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement layout = document.RootElement.GetProperty("layouts").EnumerateArray()
                    .First(item => item.GetProperty("name").GetString() == name).GetProperty("layout");
                return !layout.TryGetProperty("split", out _) && layout.GetProperty("tabs").GetArrayLength() == 2;
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Typed_input_goes_to_every_tab_not_left_out()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "b", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "c", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        await app.OpenSavedInNewTabAsync("b");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects");
        await app.OpenSavedInNewTabAsync("c");
        await AppDriver.WaitAsync(() => app.Pills().Length == 3 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c connects");

        for (int index = 0; index < 3; index++)
        {
            Term prompt = await ShowTabAsync(app, index);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, $"tab {index} connects");
            await prompt.RunAsync("PS1='$ '; clear");
        }

        Term page = await ShowTabAsync(app, 0);

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(
            () => Enumerable.Range(0, 3).All(index => InputMarked(app.Pills()[index])),
            Short,
            "all three pills show the input mark");
        StringAssert.Contains(app.Text("StatusLine"), " · input to 3 tabs", "all three receive");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.AreEqual(ToggleState.On, await ToggleOfAsync(app, "Send Input to All Tabs"), "sending shows as checked");
        await app.EscapeAsync();

        Assert.AreEqual("on", app.Pills()[0].Current.ItemStatus, "a is active before the menu");
        await app.OpenContextMenuAsync(app.Pills()[2]);
        AppDriver.Click(await app.WaitMenuItemAsync("Leave This Tab Out", Short));
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus == "on" && app.Pills()[2].Current.ItemStatus != "on",
            Short,
            "leaving a tab out keeps the active tab");
        await AppDriver.WaitAsync(() => !InputMarked(app.Pills()[2]), Short, "c's mark goes");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · input to 2 tabs", StringComparison.Ordinal), Short, "two receive");

        await app.OpenContextMenuAsync(app.Pills()[2]);
        Assert.AreEqual(ToggleState.On, await ToggleOfAsync(app, "Leave This Tab Out"), "a left-out tab shows as checked");
        await app.EscapeAsync();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.AreEqual(ToggleState.Off, await ToggleOfAsync(app, "Leave This Tab Out"), "a tab still in is not checked");
        await app.EscapeAsync();

        // The pill's mark does the same in one click (PLAN.md 5): c's dimmed
        // mark takes it back, a second click leaves it out again, and neither
        // click changes the active tab.
        Assert.IsNotNull(PillPart(app.Pills()[2], "TabLeftOutMark"), "a left-out tab shows a dimmed mark while sending is on");
        AppDriver.Click(PillPart(app.Pills()[2], "TabInputButton") ?? throw new AssertFailedException("c's pill has no input mark button"));
        await AppDriver.WaitAsync(() => InputMarked(app.Pills()[2]), Short, "the pill's mark takes c back in");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · input to 3 tabs", StringComparison.Ordinal), Short, "three receive again");
        Assert.AreEqual("on", app.Pills()[0].Current.ItemStatus, "the mark's click keeps the active tab");
        AppDriver.Click(PillPart(app.Pills()[2], "TabInputButton") ?? throw new AssertFailedException("c's pill has no input mark button"));
        await AppDriver.WaitAsync(() => !InputMarked(app.Pills()[2]), Short, "a second click leaves c out again");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · input to 2 tabs", StringComparison.Ordinal), Short, "two receive again");

        page = await ShowTabAsync(app, 0);
        await page.RunAsync("echo sent-$((7*6))");
        await page.WaitForAsync("sent-42");
        Term pageB = await ShowTabAsync(app, 1);
        await pageB.WaitForAsync("sent-42");
        // A second receiver in the first group: from tab 1, tab 0 must get it
        // too (vetting L-12: the old check only read the tab beside the sender).
        await pageB.RunAsync("echo back-$((6*7))");
        page = await ShowTabAsync(app, 0);
        await page.WaitForAsync("back-42");
        Term pageC = await ShowTabAsync(app, 2);
        // Negative window: a left-out tab has time to show a relayed line.
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(pageC.Text().Contains("sent-42", StringComparison.Ordinal), "a left-out tab got nothing");
        Assert.IsFalse(pageC.Text().Contains("back-42", StringComparison.Ordinal), "a left-out tab got nothing from the second sender");

        page = await ShowTabAsync(app, 0);
        DataObject? clipboard = SnapshotClipboard();
        try
        {
            SetClipboardText("pasted-1");
            await app.OpenContextMenuAsync(app.Pills()[0]);
            AppDriver.Click(await app.WaitMenuItemAsync("Paste", Short));
            pageB = await ShowTabAsync(app, 1);
            await pageB.WaitForAsync("pasted-1");
        }
        finally
        {
            RestoreClipboard(clipboard);
        }

        // A program's cursor-position question: each terminal answers its own
        // shell once; the answer must not be typed into the other tabs. Input
        // goes to every tab, so the clear typed here clears b too.
        page = await ShowTabAsync(app, 0);
        await page.RunAsync("clear");
        await page.RunAsync("(sleep 1; printf '\\033[6n') & cat -v");
        await page.WaitForAsync("^[[");
        pageB = await ShowTabAsync(app, 1);
        await pageB.WaitForAsync("^[[");
        // Negative window: a relayed answer would arrive after this.
        await AppDriver.PauseAsync(500);
        page = await ShowTabAsync(app, 0);
        Assert.AreEqual(1, Occurrences(page.Text(), "^[["), "a's terminal answered once");
        pageB = await ShowTabAsync(app, 1);
        Assert.AreEqual(1, Occurrences(pageB.Text(), "^[["), "b's terminal answered once");
        page = await ShowTabAsync(app, 0);
        await page.CtrlAsync('c');

        await ShowTabAsync(app, 1);
        await app.OpenContextMenuAsync(app.Pills()[1]);
        AppDriver.Click(await app.WaitMenuItemAsync("Send Input to All Tabs", Short));
        await AppDriver.WaitAsync(() => Enumerable.Range(0, 3).All(index => !InputMarked(app.Pills()[index])), Short, "no pill shows the mark");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        Assert.AreEqual(ToggleState.Off, await ToggleOfAsync(app, "Send Input to All Tabs"), "off shows as unchecked");
        Assert.IsFalse((await app.WaitMenuItemAsync("Leave This Tab Out", Short)).Current.IsEnabled, "leave-out is greyed while sending is off");
        await app.EscapeAsync();
        page = await ShowTabAsync(app, 0);
        await page.RunAsync("echo alone");
        pageB = await ShowTabAsync(app, 1);
        // Negative window: b has time to show a relayed line.
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(pageB.Text().Contains("alone", StringComparison.Ordinal), "sending is off");

        static async Task<ToggleState> ToggleOfAsync(AppDriver app, string name)
        {
            AutomationElement item = await app.WaitMenuItemAsync(name, Short);
            return ((TogglePattern)item.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
        }

        static async Task<Term> ShowTabAsync(AppDriver app, int index)
        {
            // The terminal the click must move away from (vetting L-2/L-12).
            Term before = await app.ActiveTerminalAsync();
            bool already = app.Pills()[index].Current.ItemStatus == "on";
            AppDriver.Click(app.Pills()[index]);
            await AppDriver.WaitAsync(() => app.Pills()[index].Current.ItemStatus == "on", Short, $"tab {index} is active");
            return already ? await app.ActiveTerminalAsync() : await app.ActiveTerminalAfterAsync(before.Hwnd);
        }

        static AutomationElement? PillPart(AutomationElement pill, string automationId) =>
            pill.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId)) is { } part &&
            !part.Current.IsOffscreen ? part : null;

        static bool InputMarked(AutomationElement pill) =>
            pill.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabInputMark")) is { } mark &&
            !mark.Current.IsOffscreen;
    }

    [TestMethod]
    public async Task A_forward_listed_twice_shows_two_rows()
    {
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
    }

    /// <summary>A form forward row's sentence: the first of its two text lines.</summary>
    private static string FormRowSentence(AutomationElement row) =>
        row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            ?.Current.Name ?? string.Empty;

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
    public async Task A_duplicated_tab_keeps_its_unsaved_note()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), ForwardSessionsJson("KEEP=1"));
        // A copy on the shared connection has no Forwards card: this one connects anew.
        await using AppDriver app = await StartAsync(env: new Dictionary<string, string> { ["SSH_MAX_SHARED_SHELLS"] = "1" });
        await app.OpenSavedAsync("s");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenForwardsCardAsync(app);
        int port = FreePort();
        AddLocalForward(app, port);
        await WaitForwardRowAsync(app, $"L {port}:127.0.0.1:2222");
        app.Invoke("ForwardClose");
        await AppDriver.WaitAsync(() => !app.IsShown("ForwardAdd"), Short, "the card closes");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine") is var status
                && (status.StartsWith("new connection: ", StringComparison.Ordinal)
                    || status.StartsWith("connected", StringComparison.Ordinal)),
            Short,
            "the duplicate connects with the tab's set");
        await OpenForwardsCardAsync(app);
        await AppDriver.WaitAsync(() => app.IsShown("ForwardUnsaved"), Short, "the duplicate's changes are unsaved against the saved session");
        Assert.IsTrue(app.IsShown("ForwardSave"), "the duplicate can save them");
    }

    [TestMethod]
    public async Task Save_to_session_writes_only_the_forwards()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), ForwardSessionsJson("KEEP=1"));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("s");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenForwardsCardAsync(app);

        int port = FreePort();
        string line = $"L {port}:127.0.0.1:2222";
        AddLocalForward(app, port);
        await WaitForwardRowAsync(app, line);
        await AppDriver.WaitAsync(() => app.IsShown("ForwardUnsaved"), Short, "the unsaved note");
        await AppDriver.WaitAsync(() => app.IsShown("ForwardSave"), Short, "Save to session");

        // Another tab edits the same session on disk meanwhile.
        File.WriteAllText(app.SessionsPath, ForwardSessionsJson("CHANGED=2"));
        app.Invoke("ForwardSave");
        await AppDriver.WaitAsync(
            () => File.ReadAllText(app.SessionsPath).Contains(line, StringComparison.Ordinal),
            Short,
            "the forwards written to sessions.json");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement[] rows = [.. document.RootElement.GetProperty("sessions").EnumerateArray()];
            JsonElement saved = rows.Single(row => row.GetProperty("name").GetString() == "s");
            Assert.AreEqual(line, saved.GetProperty("forwards").GetString(), "only the forwards were replaced");
            Assert.AreEqual("CHANGED=2", saved.GetProperty("environment").GetString(), "the disk edit survives");
            Assert.AreEqual("OTHER=1", rows.Single(row => row.GetProperty("name").GetString() == "other")
                .GetProperty("environment").GetString(), "the other session is untouched");
        }

        await AppDriver.WaitAsync(() => !app.IsShown("ForwardSave") && !app.IsShown("ForwardUnsaved"), Short, "the saved tab is clean");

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
    }

    private static async Task OpenForwardsCardAsync(AppDriver app)
    {
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Forwards…", Short));
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "the tab menu closes");
        await AppDriver.WaitAsync(() => app.IsShown("ForwardAdd"), Short, "the Forwards card");
    }

    private static AutomationElement? ForwardRow(AppDriver app, string line) => app.FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "ForwardRow"),
        new PropertyCondition(AutomationElement.NameProperty, line)));

    private static async Task<AutomationElement> WaitForwardRowAsync(AppDriver app, string line)
    {
        AutomationElement? row = null;
        await AppDriver.WaitAsync(() => (row = ForwardRow(app, line)) is not null, Short, $"the forward row {line}");
        return row!;
    }

    private static AutomationElement ForwardButton(AutomationElement row, string automationId) =>
        row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
        ?? throw new InvalidOperationException($"the forward row has no {automationId}");

    private static void AddLocalForward(AppDriver app, int port)
    {
        app.SelectCombo("ForwardKindCombo", "local → server");
        app.SetValue("ForwardPortField", port.ToString(CultureInfo.InvariantCulture));
        app.SetValue("ForwardTargetField", "127.0.0.1:2222");
        app.Invoke("ForwardAdd");
    }

    private static string ForwardSessionsJson(string environment) => JsonSerializer.Serialize(new
    {
        version = 4,
        folders = Array.Empty<string>(),
        sessions = new object[]
        {
            new { name = "s", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", forwards = string.Empty, environment },
            new { name = "other", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", forwards = string.Empty, environment = "OTHER=1" },
        },
    });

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
    public async Task Forwards_beyond_loopback_are_shown_and_warned()
    {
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
    }

    [TestMethod]
    public async Task Advanced_options_reach_the_server_and_are_kept()
    {
        await using AppDriver app = await StartAsync();

        // Hidden until asked for; "default" names the settings page's value.
        Assert.IsFalse(app.IsShown("EnvironmentField"));
        app.Invoke("AdvancedButton");
        await AppDriver.WaitAsync(() => app.IsShown("EnvironmentField"), Short, "the advanced options");
        Assert.AreEqual("default (off)", app.ComboSelection("CompressionCombo"));
        Assert.AreEqual("seconds, empty for 30", app.Text("KeepAliveHint"));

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
        app.Invoke("DrawerNewFolder");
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
    }

    [TestMethod]
    public async Task A_proxy_with_a_password_connects_and_keeps_it_in_credential_manager()
    {
        using var proxy = new HttpConnectProxy("px", "proxy-pw");
        await using AppDriver app = await StartAsync();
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
        await term.TypeAsync("y");
        await term.EnterAsync();
        int prompts = Occurrences(term.Text(), "Accept and save? (y/n):");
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
        Assert.AreEqual(0, app.HostKeyPrompts, "both questions were in the terminal");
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

    /// <summary><c>hop</c> asks for its password; <c>inner</c> is a key session through it.</summary>
    private void SeedPasswordJump()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222) + KnownHostLine(2223));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "hop", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "inner", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2223, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "jump": "hop" } ] }
            """);
    }

    [TestMethod]
    public async Task A_jump_host_asks_its_password_in_the_terminal()
    {
        SeedPasswordJump();
        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "inner");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync($"Please enter login information for {FixtureHost.Address}.");
        await term.WaitForAsync("Password:");

        // Escape at the jump host's question ends the tab, before the target.
        await term.EscapeAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab's Reconnect");
        StringAssert.Contains(term.Text(), "^C");
        Assert.AreEqual(1, Occurrences(term.Text(), "Password:"), "only the jump host asked");
        Assert.IsFalse(term.Text().Contains("Accept and save?", StringComparison.Ordinal), "no target question was printed");
        StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · login cancelled");

        // Reconnect: the jump asks again, and its password is not kept.
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Password:") >= 2,
            Short,
            "Reconnect asks the jump host again");
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the connection through the jump");
        StringAssert.Contains(app.Text("StatusLine"), " · via jump hop");
        Assert.IsFalse(term.Text().Contains(Password, StringComparison.Ordinal), "the jump password is not in the scrollback");
        await AppDriver.PauseAsync(500); // negative window: the jump's password is never offered for saving
        Assert.IsFalse(app.IsShown("SaveOfferSave"), "the jump password is never offered for saving");
    }

    [TestMethod]
    public async Task Every_hop_of_a_jump_chain_asks_its_own_login()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222) + KnownHostLine(2223));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "outer", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "mid", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "jump": "outer" },
              { "name": "inner", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2223, "user": "sshtest",
                "auth": "key", "keyPath": {{JsonSerializer.Serialize(Out("client_ed25519"))}}, "terminal": "xterm", "jump": "mid" } ] }
            """);
        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "inner");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:"); // outer, the nearest hop, has no saved password
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the connection through the chain");
        StringAssert.Contains(app.Text("StatusLine"), " · via jump outer → mid");
        Assert.AreEqual(1, Occurrences(term.Text(), "Password:"), "only outer asked");
    }

    [TestMethod]
    public async Task Duplicate_reuses_the_jump_password()
    {
        SeedPasswordJump();
        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "inner");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:");
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the first connection");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
        Term copyTerm = await app.ActiveTerminalAfterAsync(term.Hwnd); // the copy's own, not the first tab's (vetting L-12)
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the copy connects");
        Assert.IsFalse(copyTerm.Text().Contains("Password:", StringComparison.Ordinal), "the copy does not ask for the jump password");
    }

    [TestMethod]
    public async Task A_wrong_jump_password_asks_again_and_three_end_the_tab()
    {
        SeedPasswordJump();
        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "inner");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:");
        int prompts = Occurrences(term.Text(), "Password:");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await term.TypeAsync("definitely-wrong");
            await term.EnterAsync();
            if (attempt < 2)
            {
                await AppDriver.WaitAsync(
                    () => Occurrences(term.Text(), "Password:") > prompts, Short, "the next password prompt");
                prompts = Occurrences(term.Text(), "Password:");
                StringAssert.Contains(term.Text(), "Access denied");
            }
        }

        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the ended tab");
        StringAssert.Contains(app.Text("StatusLine"), "disconnected · login failed");
        Assert.AreEqual(0, app.SshConnects(2223), "the target is never contacted");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Duplicate_opens_a_second_shell_on_the_same_connection()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the startup session");
        await AppDriver.WaitAsync(
            () => Regex.IsMatch(app.Text("StatusLatency"), @"^(<1|\d+) ms$"),
            TimeSpan.FromSeconds(12),
            "the round trip in the status line");
        await AppDriver.WaitAsync(
            () => Regex.IsMatch(app.Find("StatusLatency")?.Current.HelpText ?? string.Empty, @"^smoothed (<1|\d+) ms$"),
            Short,
            "the smoothed round trip in the figure's tooltip");

        Term original = await app.ActiveTerminalAsync();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the shared copy");
        Term copy = await app.ActiveTerminalAfterAsync(original.Hwnd); // the copy's own, not the first tab's (vetting L-12)
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("shared with", StringComparison.Ordinal), Short, $"the shared status: '{app.Text("StatusLine")}'");
        await AppDriver.WaitAsync(
            () => Regex.IsMatch(app.Text("StatusLatency"), @"^(<1|\d+) ms$"),
            Short,
            "the copy's round trip in the status line");
        Assert.IsFalse(copy.Text().Contains("Password:", StringComparison.Ordinal), "the copy does not log in");

        Assert.AreEqual(1, app.SshConnects(2222), "no second connection");

        // A shared tab cannot edit forwards: the menu item is there, disabled,
        // and its tooltip names the tab that holds them.
        int menusBefore = app.TopLevelWindows().Length;
        await app.OpenContextMenuAsync(app.Pills()[^1]);
        AutomationElement? forwards = null;
        try
        {
            await AppDriver.WaitAsync(
                () => (forwards = app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "TabMenuForwards"))) is not null,
                TimeSpan.FromSeconds(3),
                "the Forwards item");
        }
        catch (TimeoutException)
        {
            string items = string.Join(
                " | ",
                AutomationElement.RootElement.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
                    .Cast<AutomationElement>()
                    .Select(item => item.Current.Name));
            Assert.Fail(
                $"the Forwards item: pills [{string.Join(" | ", app.PillNames())}], status '{app.Text("StatusLine")}', menu items [{items}]");
        }

        Assert.IsFalse(forwards!.Current.IsEnabled, "the shared tab cannot edit forwards");
        StringAssert.Contains(
            (string)forwards.GetCurrentPropertyValue(AutomationElement.HelpTextProperty),
            "forwards belong to",
            "the tooltip names the owner");
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => app.TopLevelWindows().Length <= menusBefore, Short, "the menu closed");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Close Tab", Short));
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmYesButton"), Short, "closing a connected tab asks");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the first tab closed");
        await copy.RunAsync("echo kept-$((6*7))");
        await copy.WaitForAsync("kept-42", Short);
    }

    [TestMethod]
    public async Task Duplicate_falls_back_to_a_new_connection_when_refused()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        await using AppDriver app = await StartAsync(env: new Dictionary<string, string> { ["SSH_MAX_SHARED_SHELLS"] = "1" });
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the startup session");

        Term original = await app.ActiveTerminalAsync();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the fallback copy");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("new connection: the server allows no more shells on one", StringComparison.Ordinal),
            Short,
            "the fallback's status");
        await AppDriver.WaitAsync(() => app.SshConnects(2222) == 2, Short, "two connections");
        // The count alone would also accept a second attempt that never
        // connected (the line is written before the connect), so the copy must
        // have a working shell on it, as a user would find: the copy's own
        // terminal, not the first tab's (vetting L-12).
        Term copy = await app.ActiveTerminalAfterAsync(original.Hwnd);
        await copy.RunAsync("echo fallback-42");
        await copy.WaitForAsync("fallback-42", Short);
    }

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
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the sign question");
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
    public async Task Fonts_follow_the_settings_the_session_and_ctrl_wheel()
    {
        await using AppDriver app = await StartAsync();

        async Task<int> ColumnsAsync(string marker)
        {
            Term term = await app.ActiveTerminalAsync();
            await term.RunAsync($"echo {marker}-$(tput cols)");
            await AppDriver.WaitAsync(
                () => System.Text.RegularExpressions.Regex.IsMatch(term.Text(), $@"{marker}-\d+"), Short, marker);
            return int.Parse(System.Text.RegularExpressions.Regex.Match(term.Text(), $@"{marker}-(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        }

        StringAssert.StartsWith(await app.ConnectAsync(Modern, Password), "connected");
        int atDefault = await ColumnsAsync("first");

        // A new default terminal size reaches the connected tab at once.
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("TerminalFontSizeField"), Short, "the settings card");
        Assert.AreEqual("10", app.Value("TerminalFontSizeField"));
        app.SetValue("TerminalFontSizeField", "99");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "font size must be 6–36", Short, "a refused size");
        Assert.IsFalse(File.Exists(app.SettingsPath), "nothing saved");
        app.SetValue("TerminalFontSizeField", "14");
        app.SelectCombo("InterfaceFontCombo", "Consolas");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.AreEqual(14, document.RootElement.GetProperty("terminalFontSize").GetInt32());
            Assert.AreEqual("Consolas", document.RootElement.GetProperty("interfaceFont").GetString());
        }

        // The interface font is applied in place (the Mono resource is dynamic).
        var text = (TextPattern)app.Get("TerminalFontSizeField").GetCurrentPattern(TextPattern.Pattern);
        // UIA reports the family with Theme.xaml's fallbacks: "Consolas, Consolas, Courier New".
        StringAssert.StartsWith((string)text.DocumentRange.GetAttributeValue(TextPattern.FontNameAttribute), "Consolas,");

        // Apply itself redraws the open terminal at the new size, before the
        // card closes: fewer columns at 14 pt than at 10 pt.
        await AppDriver.WaitAsync(() => Grid(app).Columns < atDefault, Short, "the terminal at 14 pt while the card is open");

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("TerminalFontSizeField"), Short, "back to the tab");
        int atFourteen = await ColumnsAsync("second");
        Assert.IsTrue(atFourteen < atDefault, $"14 pt has fewer columns than 10 pt: {atFourteen} vs {atDefault}");

        // A plain wheel scrolls; only Ctrl+wheel zooms.
        Term term = await app.ActiveTerminalAsync();
        (int start, _) = Grid(app);
        await term.WheelAsync(up: true, ctrl: false);
        await AppDriver.PauseAsync(300);
        Assert.AreEqual(start, Grid(app).Columns, "a wheel without Ctrl leaves the font alone");

        await term.WheelAsync(up: true, ctrl: true);
        await AppDriver.WaitAsync(() => Grid(app).Columns < start, Short, "a bigger font");
        int bigger = Grid(app).Columns;

        await term.WheelAsync(up: false, ctrl: true);
        await term.WheelAsync(up: false, ctrl: true);
        await AppDriver.WaitAsync(() => Grid(app).Columns > start, Short, "a smaller font");

        // The server is told the new grid.
        (int cols, int rows) = Grid(app);
        await term.RunAsync("echo zoom-$(stty size | tr ' ' x)");
        await term.WaitForAsync($"zoom-{rows}x{cols}");
        Assert.IsTrue(bigger < start && start < cols, $"columns {bigger} < {start} < {cols}");

        // A session's own size wins over the default, and is saved with it.
        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("FontSizeField"), Short, "the connect screen");
        app.SetValue("FontSizeField", "8");
        StringAssert.StartsWith(await app.ConnectAsync(Modern, Password), "connected");
        int atEight = await ColumnsAsync("third");
        Assert.IsTrue(atEight > atDefault, $"8 pt has more columns than 10 pt: {atEight} vs {atDefault}");
    }

    /// <summary>
    /// The settings' tab title and tab font (PLAN.md 5, 7), on a tab opened from
    /// the saved session <paramref name="name"/> (<paramref name="user"/> at
    /// <paramref name="host"/>) and on one connected by
    /// <paramref name="connectTyped"/> (no saved session). Shared with a probe
    /// that runs it against another server.
    /// </summary>
    internal static async Task TabTitlesFollowTheSettingsAsync(
        AppDriver app, string name, string user, string host, Func<Task> connectTyped)
    {
        TimeSpan wait = TimeSpan.FromSeconds(15);
        string Active() => app.Pills()[^1].Current.Name;

        async Task ChooseAsync(string title, string? font = null, string? width = null)
        {
            await app.OpenSettingsAsync();
            app.SelectCombo("TabTitleCombo", title);
            if (font is not null)
            {
                app.SelectCombo("TabFontCombo", font);
            }

            if (width is not null)
            {
                app.SelectCombo("TabFontWidthCombo", width);
            }

            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", wait, "the settings saved");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), wait, "the settings card closed");
        }

        // The default is the saved session's name.
        await app.OpenSavedAsync(name);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), wait, $"{name} connected");
        await AppDriver.WaitAsync(() => Active() == $"{name} tab", wait, $"the tab titled {name}");

        // Each mode, applied to the open tab when saved.
        await ChooseAsync("user@name");
        await AppDriver.WaitAsync(() => Active() == $"{user}@{name} tab", wait, "user@name");
        await ChooseAsync("host");
        await AppDriver.WaitAsync(() => Active() == $"{host} tab", wait, "host");
        await ChooseAsync("user@host");
        await AppDriver.WaitAsync(() => Active() == $"{user}@{host} tab", wait, "user@host");

        // The tab font is applied too: the same title is narrower condensed than normal.
        double TitleWidth()
        {
            AutomationElement pill = app.Pills()[^1];
            AutomationElement text = pill.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, $"{user}@{host}")))
                ?? throw new InvalidOperationException("no title text in the pill");
            return text.Current.BoundingRectangle.Width;
        }

        await ChooseAsync("user@host", "Bahnschrift", "normal");
        double normal = TitleWidth();
        await ChooseAsync("user@host", "Bahnschrift", "condensed");
        double condensed = TitleWidth();
        Assert.IsTrue(condensed < normal * 0.95, $"a condensed tab font is narrower: {condensed:0} against {normal:0} px");

        // A tab with no saved session falls back to the host in the name modes.
        await ChooseAsync("name");
        await app.OpenNewConnectionAsync();
        await connectTyped();
        await AppDriver.WaitAsync(() => Active() == $"{host} tab", wait, "a typed connection titled by its host");
    }

    [TestMethod]
    public async Task Tab_titles_and_the_tab_font_follow_the_settings()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "nas", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await TabTitlesFollowTheSettingsAsync(app, "nas", "sshtest", FixtureHost.Address, () => app.ConnectAsync(Modern, keyPath: Out("client_ed25519")));
    }

    [TestMethod]
    public async Task Background_startup_tabs_connect()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "a-key", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b-key", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
            },
        }));

        // The terminal deadline is 5 s here (the app's own is 15 s), and the
        // window below ends 10 s after the start: a background terminal that
        // never loads fails inside it only when the app applies the seam, so
        // an app that ignored it could not show the bug here (vetting L-13).
        var sinceStart = Stopwatch.StartNew();
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_TERMINAL_LOAD_DEADLINE_MS"] = "5000" });
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "both startup tabs");

        // The right-most tab is active now, so the first tab is the one in the
        // background. Negative window: past the terminal deadline the test set,
        // before selecting the background tab (a selection would let its
        // terminal load and hide the bug).
        while (sinceStart.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (app.Pills()[0].Current.ItemStatus.Contains("failed", StringComparison.Ordinal))
            {
                break;
            }

            await AppDriver.PauseAsync(100);
        }

        Assert.IsFalse(
            app.Pills()[0].Current.ItemStatus.Contains("failed", StringComparison.Ordinal),
            "the background startup tab connects without being selected");
        foreach (AutomationElement pill in app.Pills())
        {
            AppDriver.Click(pill);
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                $"the tab '{pill.Current.Name}' connects");
        }
    }
    [TestMethod]
    public async Task Startup_makes_the_right_most_tab_active()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = true },
                new { name = "d", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup = false },
            },
        }));

        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
            await AppDriver.WaitAsync(
                () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "the right-most startup tab is active");
            await AppDriver.WaitAsync(
                () => app.Pills()[1].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
                Short,
                "every waiting tab says asks");
            Term c = await app.ActiveTerminalAsync();
            Assert.AreEqual(c.Hwnd, app.FocusedHwnd(), "the right-most tab's terminal has the keyboard");

            // The Startup page orders them: today's order first, only d addable.
            string Items() => string.Join(", ", app.ListItems("StartupList"));
            AutomationElement Row(string name) => app.Get("StartupList").FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, name)))
                ?? throw new InvalidOperationException($"no Startup row {name}");
            void SelectRow(string name) =>
                ((SelectionItemPattern)Row(name).GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            string Selected() => ((SelectionPattern)app.Get("StartupList").GetCurrentPattern(SelectionPattern.Pattern))
                .Current.GetSelection().FirstOrDefault()?.Current.Name ?? string.Empty;
            bool Enabled(string id) => app.Get(id).Current.IsEnabled;

            await app.OpenSettingsAsync();
            app.Invoke("SettingsPageStartup");
            await AppDriver.WaitAsync(() => app.IsShown("StartupList"), Short, "the Startup page");
            Assert.AreEqual("a, b, c", Items(), "today's order");
            Assert.AreEqual("d", string.Join(", ", app.ComboItems("StartupAddCombo")), "only a session not in the list");
            Assert.IsFalse(Enabled("StartupUpButton"), "Up needs a selection");
            Assert.IsFalse(Enabled("StartupDownButton"), "Down needs a selection");
            Assert.IsFalse(Enabled("StartupRemoveButton"), "Remove needs a selection");

            // Moving a row and then Escape: nothing is written.
            SelectRow("c");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "a, c, b", Short, "c moved up once");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "c, a, b", Short, "c moved up twice");
            Assert.AreEqual("c", Selected(), "the moved row stays selected");
            Assert.IsFalse(Enabled("StartupUpButton"), "c is at the top");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "Escape closes Settings");
            Assert.IsFalse(
                File.ReadAllText(app.SessionsPath).Contains("startupOrder", StringComparison.Ordinal),
                "Cancel writes nothing");
            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("StartupList"), Short, "Settings opens on Startup");
            Assert.AreEqual("a, b, c", Items(), "the old order after a cancel");

            // The real order: c, a, b, then OK writes it.
            SelectRow("c");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "a, c, b", Short, "c up once again");
            app.Invoke("StartupUpButton");
            await AppDriver.WaitAsync(() => Items() == "c, a, b", Short, "c up twice again");
            SelectRow("b");
            app.Invoke("StartupRemoveButton");
            await AppDriver.WaitAsync(() => Items() == "c, a", Short, "b removed");
            app.SelectCombo("StartupAddCombo", "b");
            app.Invoke("StartupAddButton");
            await AppDriver.WaitAsync(() => Items() == "c, a, b", Short, "b added at the end");
            Assert.AreEqual("b", Selected(), "the added row is selected");
            app.Invoke("OkSettingsButton");
            await AppDriver.WaitAsync(() => app.Find("SettingsDialog") is null, Short, "OK closes Settings");
            using (JsonDocument saved = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
            {
                JsonElement RowFor(string name) => saved.RootElement.GetProperty("sessions").EnumerateArray()
                    .First(session => session.GetProperty("name").GetString() == name);
                Assert.AreEqual(1, RowFor("c").GetProperty("startupOrder").GetInt32(), "c first");
                Assert.AreEqual(2, RowFor("a").GetProperty("startupOrder").GetInt32(), "a second");
                Assert.AreEqual(3, RowFor("b").GetProperty("startupOrder").GetInt32(), "b third");
                Assert.IsFalse(RowFor("d").GetProperty("startup").GetBoolean(), "d is not at startup");
                Assert.IsFalse(RowFor("d").TryGetProperty("startupOrder", out _), "d has no place");
            }
        }

        // A start on the same folder opens c, a, b, and b is active.
        await using (AppDriver again = await StartAsync())
        {
            await AppDriver.WaitAsync(() => again.Pills().Length == 3, Short, "three startup tabs after the order");
            Assert.AreEqual("c tab, a tab, b tab", string.Join(", ", again.PillNames()), "the new order");
            await AppDriver.WaitAsync(
                () => again.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "the right-most tab is active");

            await again.OpenSettingsAsync();
            again.Invoke("SettingsPageStartup");
            await AppDriver.WaitAsync(() => again.IsShown("StartupList"), Short, "the Startup page again");
            AutomationElement Row(string name) => again.Get("StartupList").FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, name)))
                ?? throw new InvalidOperationException($"no Startup row {name}");
            AutomationElement? Mark(string name)
            {
                AutomationElement? mark = Row(name).FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "StartupActiveMark"));
                return mark is not null && !mark.Current.IsOffscreen ? mark : null;
            }
            void SelectRow(string name) =>
                ((SelectionItemPattern)Row(name).GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            bool Enabled(string id) => again.Get(id).Current.IsEnabled;

            Assert.IsNotNull(Mark("b"), "no choice: the last row shows the active mark");
            Assert.IsNull(Mark("a"), "only the last row shows the mark");
            Assert.IsNull(Mark("c"), "only the last row shows the mark");
            Assert.IsFalse(Enabled("StartupActiveButton"), "Make Active needs a selection");
            SelectRow("a");
            again.Invoke("StartupActiveButton");
            await AppDriver.WaitAsync(() => Mark("a") is not null && Mark("b") is null, Short, "a is marked active");
            Assert.IsFalse(Enabled("StartupActiveButton"), "Make Active is greyed on the chosen row");
            Assert.IsNull(Mark("c"), "only a is marked");
            again.Invoke("OkSettingsButton");
            await AppDriver.WaitAsync(() => again.Find("SettingsDialog") is null, Short, "OK closes Settings");
            using (JsonDocument saved = JsonDocument.Parse(File.ReadAllText(again.SessionsPath)))
            {
                JsonElement RowFor(string name) => saved.RootElement.GetProperty("sessions").EnumerateArray()
                    .First(session => session.GetProperty("name").GetString() == name);
                Assert.IsTrue(RowFor("a").GetProperty("startupActive").GetBoolean(), "a is marked active");
                Assert.IsFalse(RowFor("b").TryGetProperty("startupActive", out _), "b has no startupActive");
                Assert.IsFalse(RowFor("c").TryGetProperty("startupActive", out _), "c has no startupActive");
            }
        }

        // A third start on the same folder opens c, a, b, and the chosen a is active.
        await using AppDriver chosen = await StartAsync();
        await AppDriver.WaitAsync(() => chosen.Pills().Length == 3, Short, "three startup tabs after the choice");
        Assert.AreEqual("c tab, a tab, b tab", string.Join(", ", chosen.PillNames()), "the order is kept");
        await AppDriver.WaitAsync(
            () => chosen.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20),
            "the chosen tab is active");
        Term active = await chosen.ActiveTerminalAsync();
        Assert.AreEqual(active.Hwnd, chosen.FocusedHwnd(), "the chosen tab's terminal has the keyboard");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Startup_sessions_connect_in_their_own_tabs()
    {
        // Known host keys for every fixture port, so no host-key prompt hides
        // the login question.
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "a-key", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm", startup = true },
                new { name = "b-saved", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "c-ask", folder = "", host = FixtureHost.Address, port = 2223, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "d-not", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color", startup = false },
            },
        }));

        // The saved password exists before the app starts.
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);
        AppDriver? app = null;
        try
        {
            app = await StartAsync();
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "three startup tabs");
            await AppDriver.WaitAsync(
                () => app.Pills().Count(pill => pill.Current.Name is "a-key tab" or "b-saved tab") == 2,
                TimeSpan.FromSeconds(20),
                "two tabs connected, titled by their sessions' names (the default tab title)");
            Assert.AreEqual("c-ask tab", app.Pills()[2].Current.Name, "the asking session is titled by its name before it connects");
            await AppDriver.WaitAsync(
                () => app.Pills()[2].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
                Short,
                "the asking tab says asks");
            // c-ask is the right-most startup tab, so it is active and its
            // terminal already has the keyboard (goal 7).
            await AppDriver.WaitAsync(
                () => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal),
                Short,
                "c-ask selected");
            Term ask = await app.ActiveTerminalAsync();
            await ask.WaitForAsync($"Please enter login information for {FixtureHost.Address}.", Short);
            await ask.WaitForAsync("Username: sshtest", Short);
            await ask.WaitForAsync("Password:", Short);
            Note($"focused before the terminal check: '{AutomationElement.FocusedElement?.Current.AutomationId}'");
            Assert.AreEqual(ask.Hwnd, app.FocusedHwnd(), "the asking tab's terminal has the keyboard");
            await ask.TypeAsync(Password);
            await ask.EnterAsync();
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "c-ask connects");
            await AppDriver.WaitAsync(
                () => !app.Pills()[2].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
                Short,
                "the asking state is cleared once connected");
        }
        finally
        {
            if (app is not null)
            {
                await app.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// The arrow keys and the navigation cluster are the shell's too. Left to
    /// WPF, Up was focus navigation and moved the focus to the header's
    /// Settings. The page's shell has <c>PS1='$ '</c>.
    /// </summary>
    internal static async Task ArrowKeysReachTheShellAsync(AppDriver app, Term page)
    {
        (int Vk, int Scan)[] keys = [(0x26, 0x48), (0x28, 0x50), (0x27, 0x4D), (0x25, 0x4B), (0x24, 0x47), (0x23, 0x4F), (0x21, 0x49), (0x22, 0x51)];
        await page.RunAsync("read -rsn26 k; printf 'keys:%q\\n' \"$k\"");
        foreach ((int vk, int scan) in keys)
        {
            await page.KeyAsync(vk, scan, extended: true);
        }

        await page.WaitForAsync(@"keys:$'\E[A\E[B\E[C\E[D\E[H\E[F\E[5~\E[6~'");
        Assert.AreEqual(page.Hwnd, app.FocusedHwnd(), "an arrow key moved the focus out of the terminal");

        // The control's own encoding is kept: application cursor mode sends ESC O A.
        // The key waits for app-5, printed after the mode switch: sent before
        // the terminal has seen \e[?1h, it would still go out as ESC [ A (a race
        // a slower machine lost, 2026-11-28).
        await page.RunAsync("printf '\\e[?1h'; echo app-$((2+3)); read -rsn3 k; printf '\\e[?1l'; printf 'app:%q\\n' \"$k\"");
        await page.WaitForAsync("\napp-5");
        await page.KeyAsync(0x26, 0x48, extended: true);
        await page.WaitForAsync(@"app:$'\EOA'");

        // And what the user does: Up brings back the last command.
        await page.RunAsync("echo hist-$((6*7))");
        await page.WaitForAsync("\nhist-42");
        await page.KeyAsync(0x26, 0x48, extended: true);
        await page.EnterAsync();
        await AppDriver.WaitAsync(() => page.Text().Split('\n').Count(line => line == "hist-42") == 2, TimeSpan.FromSeconds(10), "Up and Enter ran the command again");
        Assert.AreEqual(page.Hwnd, app.FocusedHwnd(), "the focus is still in the terminal");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Connected_tab_is_all_terminal_and_tab_completes()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            // Console first: no connect row or message line above the terminal.
            Assert.IsFalse(app.IsShown("TargetField"), "connect row");
            Assert.IsFalse(app.IsShown("MessageLine"), "message line");
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Rect window = app.Window.Current.BoundingRectangle;
            Rect card = AutomationElement.FromHandle(page.Hwnd).Current.BoundingRectangle;
            double gap = (card.Top - window.Top) / scale;
            Note($"terminal starts {gap:0} DIP below the window top (header 48)");
            Assert.IsTrue(gap <= 48 + 16, $"the terminal starts right under the header, not {gap:0} DIP down");
            double side = (card.Left - window.Left) / scale;
            Assert.IsTrue(side is >= 6 and <= 8, $"the border is thin, and the window's edge can still be grabbed: {side:0.#} DIP");

            // Nothing on a connected tab takes the keyboard, so a Tab key press
            // is the shell's: bash completes `ech`, and the focus stays put.
            await page.TypeAsync("ech");
            await page.TabAsync();
            await AppDriver.PauseAsync(300); // negative window: Tab must not move the focus out in this time
            AutomationElement focused = AutomationElement.FocusedElement;
            Assert.AreEqual(page.Hwnd, app.FocusedHwnd(),
                $"Tab moved the focus out of the terminal, to {focused.Current.ControlType.ProgrammaticName} '{focused.Current.Name}' ({focused.Current.AutomationId})");
            await page.TypeAsync(" tab-$((6*7))");
            await page.EnterAsync();
            await page.WaitForAsync("tab-42");

            await ArrowKeysReachTheShellAsync(app, page);

            // Duplicate tab connects a second tab like the first; the copy
            // reuses the typed password from memory and does not ask.
            await app.OpenContextMenuAsync(app.Pills()[0]);
            AutomationElement duplicate = await app.WaitMenuItemAsync("Duplicate Tab", Short);
            AppDriver.Click(duplicate);
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
            Term copy = await app.ActiveTerminalAfterAsync(page.Hwnd); // the copy's own, not the first tab's (vetting L-12)
            await AppDriver.PauseAsync(500); // negative window: the copy must not ask
            Assert.IsFalse(copy.Text().Contains("Password:", StringComparison.Ordinal), "the duplicated tab does not ask");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the duplicated tab connects");
            await copy.RunAsync("echo copy-$((1+1))");
            await copy.WaitForAsync("copy-2");

            // Only the active pill has a close button (PLAN.md 7: the others
            // stay narrow); a connected tab asks first.
            AutomationElement[] closers = app.CloseTabButtons();
            Assert.AreEqual(1, closers.Length, "only the active tab shows its ×");
            Rect copyPill = app.Pills()[1].Current.BoundingRectangle;
            Rect closer = closers[0].Current.BoundingRectangle;
            Assert.IsTrue(copyPill.Contains(new Point(closer.Left + (closer.Width / 2), closer.Top + (closer.Height / 2))), $"the × is the active copy's: {closer} in {copyPill}");
            string copyTitle = app.PillTitle(1);
            AppDriver.Click(closers[0]);
            Assert.AreEqual($"close {copyTitle}?", await app.WaitConfirmAsync());
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the closed tab");

            // + opens the dialog; no unconnected tab is made.
            app.Invoke("NewTabButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the new-connection dialog");
            app.Invoke("CancelDialogButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
            Assert.AreEqual(1, app.Pills().Length, "no tab was added");
            Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "no header question either");

            // Closing the window asks in the header with the count; Cancel keeps it.
            app.Close();
            Assert.AreEqual("1 session open · close it?", await app.WaitConfirmAsync());
            // The managed UIAutomationClient on this .NET throws for property
            // 30135 (see MAINTENANCE-2-RESULT.md); the XAML sets Polite and the
            // manual NVDA item covers it. The accessible text is still asserted.
            StringAssert.Contains(app.Get("ConfirmText").Current.HelpText, "close", "the question is readable");
            AssertQuestionHangsUnderTheCaptionButtons(app);
            app.ConfirmCancel();
            await AppDriver.PauseAsync(300);
            Assert.IsFalse(app.HasExited);
            app.Close();
            _ = await app.WaitConfirmAsync();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
        }
    }

    [TestMethod]
    public async Task Duplicate_reuses_the_unlocked_key()
    {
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
    }

    /// <summary>
    /// Closing the last tab leaves a fresh one: only the window's own close
    /// quits the app (PLAN.md 7). Needs no server.
    /// </summary>
    [TestCategory("Release")]
    [TestMethod]
    public async Task Closing_the_last_tab_leaves_the_empty_state()
    {
        await using AppDriver app = await StartAsync(args: ["sshtest@127.0.0.1:1"]);
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the command-line tab");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the failed tab's links");
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "a command-line failure opens no dialog");

        await app.ClosePillAsync(0);
        Assert.IsNull(app.Dialog(), "closing a failed tab asks nothing");
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "no header question either");
        await AppDriver.WaitAsync(
            () => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"),
            Short,
            "the empty state after the last tab");
        Assert.IsFalse(app.HasExited, "the app is up");
        Assert.AreEqual("no connections", app.Text("EmptyState"), "the empty state");
        Assert.IsTrue(app.IsShown("EmptySavedSessions"), "its Saved Sessions action");

        app.Invoke("EmptyNewConnection");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from New Connection");
        await WaitHostFieldFocusAsync(app);
        Assert.AreEqual(string.Empty, app.Value("TargetField"), "the new form is empty");
    }

    /// <summary>
    /// The drawer opens over the running session and closes again; neither
    /// opening nor closing it resizes the session, so the server sees no WINCH
    /// (PLAN.md 4.2, SCREENS.md 7.6).
    /// </summary>
    [TestMethod]
    public async Task Drawer_opens_over_a_session_without_resizing_it()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            // This desktop is shorter than the window's default height; a window
            // taller than the screen would make WPF move the drawer up to keep
            // it on screen, hiding the placement under test. The resize happens
            // before the WINCH trap is set, so it is not what the test watches.
            app.Resize(1200, 700);
            await AppDriver.PauseAsync(ResizeDebounceMs + 500);

            await page.RunAsync("trap 'echo winch-$((40+2))' WINCH; echo size-before; stty size");
            string before = await SizeAfterAsync(page, "size-before");

            await app.ShowDrawerAsync();
            await app.WaitFocusAsync("DrawerFilter", "the drawer's filter");

            Assert.AreEqual("on", app.Get("DrawerButton").Current.ItemStatus);
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Rect window = app.Window.Current.BoundingRectangle;
            Rect drawer = app.Get("SessionDrawer").Current.BoundingRectangle;

            Assert.IsTrue(
                drawer.Left - window.Left <= 16,
                $"the drawer starts at the content area's left edge, {drawer.Left - window.Left:0} px in");
            Assert.IsTrue(
                drawer.Top >= window.Top + (38 * scale),
                $"the drawer starts below the header, {drawer.Top - window.Top:0} px down");
            Assert.AreEqual(300, drawer.Width / scale, 2, "the drawer is 300 DIP wide");
            Assert.IsTrue(
                Math.Abs((window.Bottom - drawer.Bottom) / scale - 2) <= 3,
                $"the drawer reaches the content area's bottom, {(window.Bottom - drawer.Bottom) / scale:0} DIP above it");

            await AppDriver.PauseAsync(ResizeDebounceMs + 500); // past the 300 ms resize debounce
            await app.HideDrawerAsync();
            Assert.AreEqual("off", app.Get("DrawerButton").Current.ItemStatus);
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the terminal's keyboard focus");

            // A real click on the terminal closes it (the user, 2026-12-10: it
            // stayed open). Real input runs only on the build VM.
            if (RealInput.Available)
            {
                RealInput.BringToForeground(app.MainWindowHandle);
                await app.ShowDrawerAsync();
                await RealInput.ClickAsync(AutomationElement.FromHandle(page.Hwnd), IntPtr.Zero);
                await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, $"a real click on the terminal to close the drawer; last close: {app.LastOverlayCloseReason()}");
                StringAssert.Contains(app.LastOverlayCloseReason(), "press in the terminal");
            }

            // The header button toggles it; + closes it and the new tab's ×
            // closes that tab (no saved sessions, so nothing reopens it).
            app.Invoke("DrawerButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer");
            app.Invoke("DrawerButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed again");
            await app.ShowDrawerAsync();
            app.Invoke("NewTabButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed by the new tab");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the connection dialog");
            app.Invoke("CancelDialogButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
            Assert.AreEqual(1, app.Pills().Length, "no tab was added before Connect");

            // The settings card and the import sheet sit over the live session too.

            await app.OpenSettingsAsync();
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close");

            await app.OpenImportAsync();
            app.Invoke("ImportCancelButton");
            await AppDriver.WaitAsync(() => !app.IsShown("ImportSheet"), Short, "the sheet to close");

            await app.HideDrawerAsync();
            await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the keyboard back in the terminal");

            await page.RunAsync("echo size-after; stty size");
            Assert.AreEqual(before, await SizeAfterAsync(page, "size-after"), "opening and closing the drawer did not resize the session");
            Assert.IsFalse(page.Text().Contains("winch-42", StringComparison.Ordinal), "the server never saw a WINCH");
        }
    }

    /// <summary>The <c>rows cols</c> line that follows the marker's own output line.</summary>
    private static async Task<string> SizeAfterAsync(Term page, string marker)
    {
        string[] lines = [];
        await AppDriver.WaitAsync(
            () =>
            {
                lines = [.. page.Text().Split('\n').Select(line => line.TrimEnd())];
                int at = Array.FindIndex(lines, line => line.Trim() == marker);
                return at >= 0 && lines.Skip(at + 1).Any(IsSizeLine);
            },
            Short,
            $"the terminal size after {marker}");
        int markerAt = Array.FindIndex(lines, line => line.Trim() == marker);
        return lines.Skip(markerAt + 1).First(IsSizeLine);
    }

    private static bool IsSizeLine(string line) => Regex.IsMatch(line.Trim(), @"^\d+ \d+$");

    /// <summary>
    /// A posted mouse gesture that never started (no ghost, no moved pill
    /// after three tries) is skipped (Inconclusive), not failed: posted mouse
    /// input does not reach a locked desktop (the WSL machine's remote
    /// session, TOOLING.md "Machines"), and on the development machine it
    /// often missed an unlocked one too (2026-11-27). Drags are checked by
    /// hand (ACCEPTANCE.md). Once a gesture has started, what it does is
    /// asserted strictly.
    /// </summary>
    private static void AssertPostedMouseLanded(bool landed, string what)
    {
        if (!landed)
        {
            string why = AppDriver.DesktopIsLocked() ? "the desktop is locked" : "posted mouse input did not reach the app";
            Assert.Inconclusive($"{what} never started: {why}; drag by hand (ACCEPTANCE.md)");
        }
    }

    /// <summary>
    /// Dragging in the drawer (PLAN.md 4.2): onto a folder header moves a
    /// session there; released where it started or below the rows, nothing
    /// moves; onto the no-folder bar, it leaves its folder. Posted drags:
    /// skipped on a locked desktop.
    /// </summary>
    private static readonly string[] HomeAndWork = ["home", "work"];
    private static readonly string[] HomeOnly = ["home"];

    [TestMethod]
    public async Task Alt_up_and_down_move_a_session_and_keep_it()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "a", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "b", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "c", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));

        await using (AppDriver app = await StartAsync())
        {
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("c") is not null, Short, "the c row");
            SelectDrawerRow(app, "c");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "a,c,b", Short, "c one place up");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "c,a,b", Short, "c at the top");
            await app.ChordAsync(0x28, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "a,c,b", Short, "c one place down");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.WaitAsync(() => DrawerNames(app) == "c,a,b", Short, "c back at the top");
            // The order is written to the file after the drawer shows it: wait
            // for the file, not a single read (vetting L-21).
            await AppDriver.WaitAsync(() => SavedNames(app) == "c,a,b", Short, "the file keeps the drawer's order");
            await app.ChordAsync(0x26, alt: true, until: () => true);
            await AppDriver.PauseAsync(200); // negative window: the top row cannot move
            Assert.AreEqual("c,a,b", DrawerNames(app), "Alt+Up on the top row does nothing");
        }

        await using (AppDriver restarted = await StartAsync())
        {
            await restarted.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => restarted.DrawerSessionRow("c") is not null, Short, "the restarted drawer");
            Assert.AreEqual("c,a,b", DrawerNames(restarted), "the order survives a restart");
        }
    }

    [TestMethod]
    public async Task A_folder_sorts_its_sessions_on_demand()
    {
        // `home`, `work` and `lab` (with `lab1` in it): the folder moves need
        // a third folder, `lab`, to move among `home` and `work`.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = HomeWorkAndLab,
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "zeta", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "alpha", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "Mid", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "lab1", folder = "lab", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("home") is not null, Short, "the home folder");
        await app.OpenContextMenuAsync(app.DrawerFolderRow("home")!);
        AppDriver.Click(await app.WaitMenuItemAsync("Sort A–Z", Short));
        await AppDriver.WaitAsync(() => HomeNames(app) == "alpha,Mid,zeta", Short, "the A–Z sort");
        await app.OpenContextMenuAsync(app.DrawerFolderRow("home")!);
        AppDriver.Click(await app.WaitMenuItemAsync("Sort Z–A", Short));
        await AppDriver.WaitAsync(() => HomeNames(app) == "zeta,Mid,alpha", Short, "the Z–A sort");
        Assert.AreEqual("scratch", app.DrawerSessionRow("scratch")?.Current.Name, "the top level is unchanged");
        Assert.AreEqual("dc", app.DrawerSessionRow("dc")?.Current.Name, "the other folder is unchanged");

        // A filtered row does not move, and nothing is written.
        app.SetValue("DrawerFilter", "alpha");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is null, Short, "the filtered rows");
        SelectDrawerRow(app, "alpha");
        await app.ChordAsync(0x26, alt: true, until: () => true);
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "clear the filter to move sessions", Short, "the filter refusal");
        Assert.AreEqual("scratch,zeta,Mid,alpha,dc,lab1", SavedNames(app), "nothing moved");
        app.SetValue("DrawerFilter", "");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab") is not null, Short, "the rows again");

        // Alt+Up/Down moves a folder among the folders too (the user found the
        // drawer's keyboard moves dead with a real keyboard, 2026-12-03), and the
        // folder order is kept in the file.
        // A folder moves among the folders with the same keys.
        AutomationElement lab = app.DrawerFolderRow("lab")!;
        ((SelectionItemPattern)lab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        lab.SetFocus();
        await app.ChordAsync(0x26, alt: true, until: () => true);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "home,lab,work", Short, "lab one place up");
        await app.ChordAsync(0x26, alt: true, until: () => true);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "lab,home,work", Short, "lab at the top");
        await app.ChordAsync(0x28, alt: true, until: () => true);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "home,lab,work", Short, "lab one place down");
    }

    [TestMethod]
    public async Task A_new_session_goes_to_the_bottom()
    {
        // A saved session `before`, typed into the form, check that Save does
        // not connect; then the two sessions the order is asserted on.
        await using (AppDriver first = await StartAsync())
        {
            first.SetValue("TargetField", Modern);
            first.SelectAuth("password");
            await SetNameTypedAsync(first, "before");
            string firstForm = FormState(first);
            first.Invoke("SaveSessionButton");
            try
            {
                await AppDriver.WaitAsync(
                    () => File.Exists(first.SessionsPath) && File.ReadAllText(first.SessionsPath).Contains("\"before\"", StringComparison.Ordinal),
                    Short,
                    "the name typed into the form is saved");
            }
            catch (TimeoutException exception)
            {
                throw new AssertFailedException(SaveState(first, exception, firstForm));
            }
            Assert.IsFalse(first.Text("StatusLine").StartsWith("connect", StringComparison.Ordinal), "Save does not connect");
            // The pending form's status line is gone once Save closes it: a tab
            // is the observable a Save that started a connect would add.
            Assert.AreEqual(0, first.PillCount(), "Save adds no tab");
        }

        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = HomeOnly,
            sessions = new object[]
            {
                new { name = "b", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "a", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenNewConnectionAsync();
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "2222");
        app.SetValue("UserField", "sshtest");
        await SetNameTypedAsync(app, "new");
        app.SetValue("FormFolder", "home");
        Assert.AreEqual("home", app.Value("FormFolder"), "the form has the folder");
        string newForm = FormState(app);
        app.Invoke("SaveSessionButton");
        try
        {
            await app.WaitSavedAsync("new");
        }
        catch (TimeoutException exception)
        {
            throw new AssertFailedException(SaveState(app, exception, newForm));
        }
        Assert.AreEqual("b,a,new", SavedNames(app), "the saved order");
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(
            () => HomeNames(app) == "b,a,new", Short, "the new session at the folder's bottom");
    }

    /// <summary>The name field filled the way a keyboard fills it: typed into whatever has the focus.</summary>
    private static async Task SetNameTypedAsync(AppDriver app, string name)
    {
        app.Get("FormName").SetFocus();
        await app.WaitFocusAsync("FormName", "the name field");
        await app.TypeIntoFocusAsync(name, enter: false);
        await AppDriver.WaitAsync(() => app.Value("FormName") == name, Short, "the typed name");
    }

    /// <summary>A save wait's timeout, plus the form before Save and as it is when the wait runs out.</summary>
    private static string SaveState(AppDriver app, TimeoutException exception, string beforeSave)
    {
        string saved = File.Exists(app.SessionsPath) ? SavedNames(app) : "none";
        return $"{exception.Message}{Environment.NewLine}" +
            $"before Save:{Environment.NewLine}{beforeSave}{Environment.NewLine}" +
            $"at the timeout:{Environment.NewLine}{FormState(app)}{Environment.NewLine}" +
            $"saved sessions: {saved}";
    }

    /// <summary>The save dialog's shown state, as a save wait's failure message reports it.</summary>
    private static string FormState(AppDriver app) =>
        $"FormName: '{FieldValue(app, "FormName")}'{Environment.NewLine}" +
        $"MessageLine: '{app.Text("MessageLine")}'{Environment.NewLine}" +
        $"StatusLine: '{app.Text("StatusLine")}'";

    /// <summary>An element's value when it is in the tree, without the dialog guard <see cref="AppDriver.Get"/> applies.</summary>
    private static string FieldValue(AppDriver app, string automationId)
    {
        try
        {
            AutomationElement? element = app.Find(automationId);
            if (element is null)
            {
                return "(not shown)";
            }

            return element.TryGetCurrentPattern(ValuePattern.Pattern, out object? pattern)
                ? ((ValuePattern)pattern).Current.Value
                : element.Current.Name;
        }
        catch (ElementNotAvailableException)
        {
            return "(not available)";
        }
    }

    [TestMethod]
    public async Task A_start_deletes_an_old_unpacked_copy_of_the_app()
    {
        string old = Path.Combine(Path.GetTempPath(), ".net", "Ssh.App", "test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(old);
        await File.WriteAllTextAsync(Path.Combine(old, "app.dll"), "old");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        try
        {
            await using AppDriver app = await StartAsync();
            await AppDriver.WaitAsync(() => !Directory.Exists(old), Short, "the old copy deleted");
        }
        finally
        {
            if (Directory.Exists(old))
            {
                Directory.Delete(old, recursive: true);
            }
        }
    }

    private static readonly string[] ThreeFolders = ["one", "two", "three"];

    private static readonly string[] HomeWorkAndLab = ["home", "work", "lab"];

    /// <summary>The folders in the saved file's order.</summary>
    private static string SavedFolders(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return string.Join(',', document.RootElement.GetProperty("folders").EnumerateArray().Select(folder => folder.GetString()));
    }

    /// <summary>Selects a drawer row the way a click does, and gives the tree the keyboard.</summary>
    private static void SelectDrawerRow(AppDriver app, string name)
    {
        AutomationElement row = app.DrawerSessionRow(name)
            ?? throw new InvalidOperationException($"the {name} row");
        ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        row.SetFocus();
    }

    /// <summary>The drawer's rows in order: session names and folder headers.</summary>
    private static string DrawerNames(AppDriver app) =>
        string.Join(',', app.DrawerRows().Select(row => row.Current.Name));

    /// <summary>The home folder's session rows in order.</summary>
    private static string HomeNames(AppDriver app) =>
        string.Join(',', app.DrawerRows().Select(row => row.Current.Name).Where(name => name is "alpha" or "Mid" or "zeta" or "a" or "b" or "new"));

    /// <summary>The sessions' names in the saved file's order.</summary>
    private static string SavedNames(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return string.Join(',', document.RootElement.GetProperty("sessions").EnumerateArray()
            .Select(session => session.GetProperty("name").GetString()));
    }

    private async Task<AppDriver> RealDrawerAsync(string[] folders, params (string Name, string Folder)[] sessions) =>
        await RealDrawerAsync(520, folders, sessions);

    /// <summary>The drawer open and standing still, with the app in front, for the real mouse.</summary>
    private async Task<AppDriver> RealDrawerAsync(double height, string[] folders, params (string Name, string Folder)[] sessions)
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders,
            sessions = sessions.Select(item => new
            {
                name = item.Name,
                folder = item.Folder,
                host = FixtureHost.Address,
                port = 2222,
                user = "sshtest",
                auth = "password",
            }),
        }));
        AppDriver app = await StartAsync();
        try
        {
            // UI Automation's Resize takes physical pixels; the sizes here are DIPs
            // (at 150% an unscaled 600 fell under the window's 520 DIP minimum, gate 678).
            double scale = LayoutTests.Scale(app);
            app.Resize(900 * scale, height * scale);
            RealInput.BringToForeground(app.MainWindowHandle); // before the drawer opens: losing the front closes it
            await app.ShowDrawerAsync();
            await DrawerStillAsync(app);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    /// <summary>The drawer's rows in the same place on two reads: the real mouse can aim at them.</summary>
    private static async Task DrawerStillAsync(AppDriver app)
    {
        Rect before = Rect.Empty;
        await AppDriver.WaitAsync(
            () =>
            {
                Rect now = app.DrawerRows().FirstOrDefault()?.Current.BoundingRectangle ?? Rect.Empty;
                bool still = !now.IsEmpty && now == before;
                before = now;
                return still;
            },
            Short,
            "the drawer to stand still");
    }

    /// <summary>A screen point in a drawer row, <paramref name="fraction"/> of the way down it.</summary>
    private static Point InRow(AutomationElement? row, double fraction)
    {
        Rect bounds = row!.Current.BoundingRectangle;
        return new Point(bounds.Left + (bounds.Width / 2), bounds.Top + (bounds.Height * fraction));
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_session_drags_to_its_place()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync(HomeAndWork, ("a", ""), ("b", ""), ("c", ""), ("nas", "home"), ("pi", "home"));
        double scale = LayoutTests.Scale(app);
        Rect a = app.DrawerSessionRow("a")!.Current.BoundingRectangle;
        await RealInput.DragAsync(app.DrawerSessionRow("c")!, InRow(app.DrawerSessionRow("a"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDropLine") is not null, Short, "the line");
            Rect line = app.Find("DrawerDropLine")!.Current.BoundingRectangle;
            Assert.AreEqual(2 * scale, line.Height, 1 * scale, "the line is 2 px high");
            Assert.AreEqual(a.Top, line.Top + (line.Height / 2), 2 * scale, "the line is on the edge it means");
            Assert.AreEqual(a.Left + (10 * scale), line.Left, 2 * scale, "the line starts where the names do");
            Assert.AreEqual(a.Right - (8 * scale), line.Right, 2 * scale, "the line ends inside the row");
        });
        await AppDriver.WaitAsync(() => SavedNames(app) == "c,a,b,nas,pi", Short, "c is first");
        await DrawerStillAsync(app);
        Assert.IsNull(app.Find("DrawerDropLine"), "the line goes with the drag");

        await RealInput.DragAsync(app.DrawerSessionRow("a")!, InRow(app.DrawerSessionRow("nas"), 0.75), IntPtr.Zero);
        await AppDriver.WaitAsync(() => SavedNames(app) == "c,b,nas,a,pi", Short, "a is between nas and pi");
        await DrawerStillAsync(app);
        Assert.AreEqual("home", SessionFolder(app, "a"), "and in their folder");

        await RealInput.DragAsync(app.DrawerSessionRow("b")!, InRow(app.DrawerFolderRow("home"), 0.5), IntPtr.Zero);
        await AppDriver.WaitAsync(() => SavedNames(app) == "c,nas,a,pi,b", Short, "a header means the folder's bottom");
        Assert.AreEqual("home", SessionFolder(app, "b"), "b is in home");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_filtered_drag_only_changes_the_folder()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync(HomeAndWork, ("web-a", ""), ("other", ""), ("web-nas", "home"), ("pi", "home"));
        app.SetValue("DrawerFilter", "web");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("other") is null, Short, "the filtered rows");
        bool line = true;
        await RealInput.DragAsync(app.DrawerSessionRow("web-a")!, InRow(app.DrawerSessionRow("web-nas"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, Short, "the drag");
            await AppDriver.PauseAsync(300); // a negative window: no line shows
            line = app.Find("DrawerDropLine") is not null;
        });
        await AppDriver.WaitAsync(() => SessionFolder(app, "web-a") == "home", Short, "web-a is in home");
        Assert.IsFalse(line, "a filtered drag shows no line");
        Assert.AreEqual("other,web-nas,pi,web-a", SavedNames(app), "at the folder's bottom");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_held_drag_opens_a_closed_folder()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync(HomeAndWork, ("a", ""), ("dc", "work"));
        await RealInput.ClickAsync(app.DrawerFolderRow("work")!, IntPtr.Zero);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is null, Short, "work closed");
        await RealInput.DragAsync(
            app.DrawerSessionRow("a")!,
            InRow(app.DrawerFolderRow("work"), 0.5),
            IntPtr.Zero,
            () => AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is not null, Short, "the closed folder opens"));
        await AppDriver.WaitAsync(() => SavedNames(app) == "dc,a", Short, "the drag went on into work");
        Assert.AreEqual("work", SessionFolder(app, "a"), "a is in work");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_drag_lands_where_the_list_has_scrolled_to()
    {
        RealInput.SkipUnlessAvailable();
        (string, string)[] many = [.. Enumerable.Range(1, 30).Select(i => ($"s{i:00}", ""))];
        await using AppDriver app = await RealDrawerAsync([], many);
        Rect tree = app.Get("DrawerTree").Current.BoundingRectangle;
        // In the scroll zone (40), but above the gap the list can leave below its last row.
        var held = new Point(tree.Left + (tree.Width / 2), tree.Bottom - (35 * LayoutTests.Scale(app)));
        await RealInput.DragAsync(app.DrawerSessionRow("s01")!, held, IntPtr.Zero, () => AppDriver.WaitAsync(
            () => app.DrawerSessionRow("s30") is { } last && last.Current.BoundingRectangle.Bottom <= tree.Bottom + 1,
            TimeSpan.FromSeconds(15),
            "the list to scroll to its end"));
        await AppDriver.WaitAsync(() => !SavedNames(app).StartsWith("s01", StringComparison.Ordinal), Short, "s01 moved");
        int place = Array.IndexOf(SavedNames(app).Split(','), "s01");
        Assert.IsTrue(place >= 27, $"s01 lands among the last rows, where the pointer is: place {place}");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_drop_after_an_outside_change_says_so()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync([], ("a", ""), ("b", ""));
        await RealInput.DragAsync(app.DrawerSessionRow("b")!, InRow(app.DrawerSessionRow("a"), 0.25), IntPtr.Zero, () =>
        {
            File.AppendAllText(app.SessionsPath, "\n");
            return Task.CompletedTask;
        });
        await AppDriver.WaitAsync(
            () => app.Text("DrawerMessage") == "saved sessions could not be written · sessions.json changed outside this window · reload to see it",
            Short,
            "the drawer says why");
        Assert.AreEqual("a,b", SavedNames(app), "nothing is written");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_folder_drags_to_its_place()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync(ThreeFolders, ("s1", "one"), ("s2", "two"), ("s3", "three"));

        // Escape ends a drag and letting go clicks nothing.
        await RealInput.DragAsync(app.DrawerFolderRow("three")!, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, Short, "the drag");
            await RealInput.KeyAsync(0x1B); // Escape
            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is null, Short, "Escape ends the drag");
        });
        await AppDriver.PauseAsync(300); // a negative window: letting go does nothing
        Assert.AreEqual("one,s1,two,s2,three,s3", DrawerNames(app), "the drawer is open and no folder closed");
        Assert.AreEqual("one,two,three", SavedFolders(app), "nothing moved");

        // A press on a folder's arrow drags nothing.
        AutomationElement arrow = app.DrawerFolderRow("three")!.FindFirst(
            TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderToggle"));
        bool ghost = true;
        await RealInput.DragAsync(arrow, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.PauseAsync(300); // a negative window: no drag starts
            ghost = app.Find("DrawerDragGhost") is not null;
        });
        Assert.IsFalse(ghost, "the arrow starts no drag");
        Assert.AreEqual("one,two,three", SavedFolders(app), "nothing moved");
        Assert.AreEqual("one,s1,two,s2,three,s3", DrawerNames(app), "a press on the arrow closes no other folder");
        await DrawerStillAsync(app);

        await RealInput.DragAsync(app.DrawerFolderRow("three")!, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDropLine") is not null, Short, "the line");
            Assert.IsFalse(app.IsShown("DrawerNoFolderBar"), "a folder has no use for the no-folder bar");
        });
        await AppDriver.WaitAsync(() => SavedFolders(app) == "three,one,two", Short, "three is first");
        Assert.AreEqual("three,s3,one,s1,two,s2", DrawerNames(app), "a drag opens and closes nothing");

        await DrawerStillAsync(app);
        await RealInput.DragAsync(app.DrawerFolderRow("three")!, InRow(app.DrawerSessionRow("s2"), 0.75), IntPtr.Zero);
        await AppDriver.WaitAsync(() => SavedFolders(app) == "one,two,three", Short, "three is last again");
        await DrawerStillAsync(app);

        await RealInput.ClickAsync(app.DrawerFolderRow("one")!, IntPtr.Zero);
        await AppDriver.WaitAsync(() => DrawerNames(app) == "one,two,s2,three,s3", Short, "a click still closes a folder");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_folder_drag_waits_for_the_filter_to_clear()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await RealDrawerAsync(ThreeFolders, ("web-1", "one"), ("web-2", "two"), ("x3", "three"));
        app.SetValue("DrawerFilter", "web");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("x3") is null, Short, "the filtered rows");
        await RealInput.DragAsync(app.DrawerFolderRow("two")!, InRow(app.DrawerFolderRow("one"), 0.25), IntPtr.Zero, () =>
            AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "clear the filter to move folders", Short, "the refusal"));
        await AppDriver.PauseAsync(300); // a negative window: letting go must not clear the message
        Assert.AreEqual("clear the filter to move folders", app.Text("DrawerMessage"), "the refusal stays after letting go");
        Assert.AreEqual("one,two,three", SavedFolders(app), "nothing moved");
        app.SetValue("DrawerFilter", "");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("x3") is not null, Short, "all rows again");
        Assert.AreEqual("one,web-1,two,web-2,three,x3", DrawerNames(app), "letting go closed no folder");
    }

    private static readonly string[] SmallAndLong = ["small", "long"];

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task The_drop_line_stays_in_the_list_when_its_edge_is_out_of_view()
    {
        RealInput.SkipUnlessAvailable();
        (string, string)[] many = [.. Enumerable.Range(1, 16).Select(i => ($"l{i:00}", "long"))];
        await using AppDriver app = await RealDrawerAsync(600, SmallAndLong, many);
        double scale = LayoutTests.Scale(app);
        Rect tree = app.Get("DrawerTree").Current.BoundingRectangle;
        AutomationElement? last = app.DrawerSessionRow("l16");
        Assert.IsTrue(
            last is null || last.Current.IsOffscreen || last.Current.BoundingRectangle.Bottom > tree.Bottom,
            $"the test needs the long folder's end out of view: the list is {tree.Height} high");
        // In the long folder's lower half, above the 40 DIP zone that scrolls.
        var held = new Point(tree.Left + (tree.Width / 2), tree.Bottom - (50 * scale));
        await RealInput.DragAsync(app.DrawerFolderRow("small")!, held, IntPtr.Zero, async () =>
        {
            await AppDriver.WaitAsync(() => app.Find("DrawerDropLine") is not null, Short, "the line");
            Rect line = app.Find("DrawerDropLine")!.Current.BoundingRectangle;
            Assert.AreEqual(tree.Bottom, line.Bottom, 2 * scale, "the line is at the list's bottom edge");
        });
        await AppDriver.WaitAsync(() => SavedFolders(app) == "long,small", Short, "small is after long");
    }

    [TestMethod]
    public async Task Drawer_drags_sessions_between_folders()
    {
        if (AppDriver.DesktopIsLocked())
        {
            Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)");
        }

        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = HomeAndWork,
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "nas", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "pi", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("dc") is not null, Short, "the dc row");

            // Dragging dc's row onto home's header moves it; a drag released
            // where it started moves nothing. The posted gesture retries, and
            // each attempt waits for the ghost, as the tab strip's drag test does.
            bool dragged = false;
            for (int attempt = 1; attempt <= 3 && !dragged; attempt++)
            {
                app.BringToFront();
                await AppDriver.PauseAsync(150);
                AutomationElement? dc = app.DrawerSessionRow("dc");
                Assert.IsNotNull(
                    dc,
                    $"the dc row is gone before the drag; drawer shown={app.IsShown("SessionDrawer")}, " +
                    $"last overlay close={app.LastOverlayCloseReason()}");
                AutomationElement? home = app.DrawerFolderRow("home");
                Assert.IsNotNull(
                    home,
                    $"the home folder row is gone before the drag; drawer shown={app.IsShown("SessionDrawer")}, " +
                    $"last overlay close={app.LastOverlayCloseReason()}");
                Rect from = dc.Current.BoundingRectangle;
                Rect to = home.Current.BoundingRectangle;
                await app.DragAsync(
                    app.DrawerSessionRow("dc")!,
                    (to.X + (to.Width / 2)) - (from.X + (from.Width / 2)),
                    (to.Y + (to.Height / 2)) - (from.Y + (from.Height / 2)),
                    whileHeld: async () =>
                    {
                        try
                        {
                            await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, TimeSpan.FromSeconds(2), "the drag ghost");
                            dragged = true;
                        }
                        catch (TimeoutException)
                        {
                            Note($"the drawer drag: the posted press did not reach the app (attempt {attempt} of 3)");
                        }
                    });
            }

            AssertPostedMouseLanded(dragged, "the drawer drag of dc");
            await AppDriver.WaitAsync(() => SessionFolder(app, "dc") == "home", Short, "dc moved onto the folder's header");
            await app.DragAsync(app.DrawerSessionRow("pi")!, 0, 0);
            Assert.AreEqual("home", SessionFolder(app, "pi"), "a drag released where it started moves nothing");

            // Out of a folder: the "no folder" bar shows over the filter during
            // a drag, and letting go on it takes the session out. Letting go on
            // the empty space below the rows moves nothing (it used to mean no
            // folder, a thin strip that was hard to hit and showed nothing).
            async Task DragPiToAsync(Func<Rect> target, Func<Task>? whileDragging = null)
            {
                bool started = false;
                for (int attempt = 1; attempt <= 3 && !started; attempt++)
                {
                    app.BringToFront();
                    await AppDriver.PauseAsync(150);
                    Rect from = app.DrawerSessionRow("pi")!.Current.BoundingRectangle;
                    Rect to = target();
                    await app.DragAsync(
                        app.DrawerSessionRow("pi")!,
                        (to.X + (to.Width / 2)) - (from.X + (from.Width / 2)),
                        (to.Y + (to.Height / 2)) - (from.Y + (from.Height / 2)),
                        whileHeld: async () =>
                        {
                            try
                            {
                                await AppDriver.WaitAsync(() => app.Find("DrawerDragGhost") is not null, TimeSpan.FromSeconds(2), "the drag ghost");
                                started = true;
                            }
                            catch (TimeoutException)
                            {
                                Note($"the drawer drag of pi: the posted press did not reach the app (attempt {attempt} of 3)");
                                return;
                            }

                            if (whileDragging is not null)
                            {
                                await whileDragging();
                            }
                        });
                }

                AssertPostedMouseLanded(started, "the drawer drag of pi");
            }

            Rect tree = app.Get("DrawerTree").Current.BoundingRectangle;
            await DragPiToAsync(() => new Rect(tree.X + (tree.Width / 2) - 1, tree.Bottom - 12, 2, 2));
            await AppDriver.PauseAsync(300);
            Assert.AreEqual("home", SessionFolder(app, "pi"), "letting go below the rows moves nothing");
            Assert.IsFalse(app.IsShown("DrawerNoFolderBar"), "the bar is gone after the drag");

            await DragPiToAsync(
                () => app.Get("DrawerFilter").Current.BoundingRectangle,
                whileDragging: () => AppDriver.WaitAsync(
                    () => app.IsShown("DrawerNoFolderBar"),
                    TimeSpan.FromSeconds(2),
                    $"the no-folder bar during a drag (found={app.Find("DrawerNoFolderBar") is not null}, " +
                    $"drawer={app.IsShown("SessionDrawer")}, close={app.LastOverlayCloseReason()})"));
            await AppDriver.WaitAsync(() => SessionFolder(app, "pi") == string.Empty, Short, "pi out of home through the bar");
                }

    /// <summary>
    /// Folder management in the drawer (PLAN.md 4.2): create an empty folder
    /// (it persists), move a session into one, rename, merge, ungroup, and no
    /// folder action loses a session or its password. The drags are
    /// <see cref="Drawer_drags_sessions_between_folders"/>.
    /// </summary>
    [TestMethod]
    public async Task Drawer_folders_create_move_rename_and_ungroup()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "nas", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "pi", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        AppDriver app = await StartAsync();
        try
        {
            // One session's password is saved through the form, so Credential
            // Manager has an entry for its target.
            await app.EditSavedAsync("nas");
            app.SetValue("PasswordField", Password);
            Toggle(app, "SavePasswordCheck");
            app.Invoke("SaveSessionButton");
            await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2222") == Password, Short, "the saved password");

            // An empty folder is created from the footer and persists.
            await app.ShowDrawerAsync();
            app.Invoke("DrawerNewFolder");
            await AppDriver.WaitAsync(() => app.IsShown("DrawerNewFolderField"), Short, "the new-folder field");
            app.SetValue("DrawerNewFolderField", "lab");
            await app.TypeIntoFocusAsync(string.Empty, enter: true);
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab") is not null, Short, "the lab folder");
            StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("lab")!), "lab 0", "an empty folder shows a count of 0");
        }
        finally
        {
            await app.DisposeAsync();
        }

        app = await StartAsync();
        // Disposing the first instance deleted this test's credentials (the
        // driver deletes everything under its SSH_CREDENTIAL_PREFIX); save the
        // password again, so the folder actions below start with it and the
        // final connect shows they did not lose it.
        app.SavePassword($"sshtest@{FixtureHost.Address}:2222", Password);
        try
        {
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab") is not null, Short, "the empty folder after a restart");

            // A name that exists (ignoring case) creates nothing and selects it.
            int folders = FolderRows(app).Length;
            app.Invoke("DrawerNewFolder");
            app.SetValue("DrawerNewFolderField", "HOME");
            await app.TypeIntoFocusAsync(string.Empty, enter: true);
            await AppDriver.WaitAsync(() => !app.IsShown("DrawerNewFolderField"), Short, "the field to close");
            Assert.AreEqual(folders, FolderRows(app).Length, "no second folder for another spelling");
            Assert.IsTrue(Selected(app.DrawerFolderRow("home")!), "the existing folder is selected");

            // A name that breaks the folder rule keeps the field and says why.
            app.Invoke("DrawerNewFolder");
            app.SetValue("DrawerNewFolderField", new string('f', 41));
            await app.TypeIntoFocusAsync(string.Empty, enter: true);
            // The posted Enter may still be queued: wait for the refusal
            // (vetting L-17).
            await AppDriver.WaitAsync(
                () => app.Text("DrawerMessage").Contains("folder must be 1–40 characters", StringComparison.Ordinal),
                Short,
                "the folder rule is said");
            Assert.IsTrue(app.IsShown("DrawerNewFolderField"), "the field keeps the bad name");
            await app.EscapeAsync();
            Assert.IsTrue(app.IsShown("SessionDrawer"), "Escape in the field keeps the drawer");

            // Move to puts scratch in lab.
            await app.MoveSavedToAsync("scratch", "lab");
            await AppDriver.WaitAsync(() => SessionFolder(app, "scratch") == "lab", Short, "scratch in lab");
            StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("lab")!), "lab 1", "the folder's count");

            // dc into home (its drag is Drawer_drags_sessions_between_folders,
            // which a locked desktop skips; this test must not).
            await app.MoveSavedToAsync("dc", "home");
            await AppDriver.WaitAsync(() => SessionFolder(app, "dc") == "home", Short, "dc in home");

            // Rename lab to spare with F2, then spare onto home from the menu: merged.
            AutomationElement lab = app.DrawerFolderRow("lab")
                ?? throw new InvalidOperationException("lab is not in the drawer");
            ((SelectionItemPattern)lab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            lab.SetFocus();
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("lab")?.Current.HasKeyboardFocus == true, Short, "the folder row's focus");
            await app.KeyAsync(0x71); // VK_F2
            AutomationElement field = app.DrawerFolderRenameField("lab")
                ?? throw new InvalidOperationException("lab has no rename field");
            Assert.IsFalse(field.Current.IsOffscreen, "F2 opens the rename field in the row");
            await TypeFolderNameAsync(app, "spare");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("spare") is not null, Short, "the renamed folder");
            CollectionAssert.Contains(FileFolders(app), "spare");

            await RenameFolderFromItsMenuAsync(app, "spare", "home");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("spare") is null, Short, "the merged folder");
            StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("home")!), "home 4", "the merged folder's count");
            string[] merged = ["home", "work"];
            CollectionAssert.AreEqual(merged, FileFolders(app));

            // Delete Folder ungroups without a question, and no session is lost.
            await app.DrawerFolderMenuAsync("home", "Delete Folder");
            Assert.IsFalse(app.IsShown("DrawerQuestionCancel"), "Delete Folder asks nothing");
            await AppDriver.WaitAsync(
                () => app.Text("DrawerMessage") == "home removed · 4 sessions moved to the top level",
                Short,
                "the ungroup message");
            foreach (string name in new[] { "nas", "pi", "dc", "scratch" })
            {
                Assert.AreEqual(string.Empty, SessionFolder(app, name), $"{name} is at the top level");
            }

            Assert.AreEqual(4, SessionCount(app), "no session was lost");
            string[] ungrouped = ["work"];
            CollectionAssert.AreEqual(ungrouped, FileFolders(app));

            // The password saved before every folder action still connects.
            await app.OpenSavedAsync("nas");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "nas connects with its saved password, never asked");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "Open closes the drawer");

            // Collapse and expand with the chevron; the state survives closing and reopening.
            await app.MoveSavedToAsync("pi", "work");
            await AppDriver.WaitAsync(() => SessionFolder(app, "pi") == "work", Short, "pi in work");
            ToggleFolder(app, "work");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is null, Short, "work collapsed");
            await app.HideDrawerAsync();
            await app.ShowDrawerAsync();
            Assert.AreEqual(ToggleState.Off, FolderToggleState(app, "work"), "the collapse state is kept");
            Assert.IsNull(app.DrawerSessionRow("pi"), "and so are its hidden sessions");
            ToggleFolder(app, "work");
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is not null, Short, "work expanded");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static bool Selected(AutomationElement element) =>
        ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;

    private static AutomationElement[] FolderRows(AppDriver app) =>
        [.. app.DrawerRows().Where(row => row.Current.AutomationId == "DrawerFolder")];

    private static ToggleState FolderToggleState(AppDriver app, string name)
    {
        AutomationElement row = app.DrawerFolderRow(name)
            ?? throw new InvalidOperationException($"folder {name} is not in the drawer");
        AutomationElement toggle = row.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderToggle"))
            ?? throw new InvalidOperationException($"folder {name} has no toggle");
        return ((TogglePattern)toggle.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
    }

    private static string SessionFolder(AppDriver app, string name)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return document.RootElement.GetProperty("sessions").EnumerateArray()
            .Single(row => row.GetProperty("name").GetString() == name)
            .GetProperty("folder").GetString() ?? string.Empty;
    }

    private static int SessionCount(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return document.RootElement.GetProperty("sessions").GetArrayLength();
    }

    /// <summary>
    /// Types a folder name into the open rename field and presses Enter, as a
    /// keyboard does (posted characters, no UI Automation value): the field
    /// opens with its text selected, so typing replaces it. Setting the value
    /// through UI Automation once hid that the tree took Enter from the field.
    /// </summary>
    private static Task TypeFolderNameAsync(AppDriver app, string name) => app.TypeIntoFocusAsync(name, enter: true);

    /// <summary>Rename from the folder's menu, typed; waits until the file has the new name.</summary>
    internal static async Task RenameFolderFromItsMenuAsync(AppDriver app, string from, string to)
    {
        await app.DrawerFolderMenuAsync(from, "Rename");
        await AppDriver.WaitAsync(
            () => app.DrawerFolderRenameField(from) is { } field && !field.Current.IsOffscreen && field.Current.HasKeyboardFocus,
            TimeSpan.FromSeconds(10),
            $"{from}'s rename field with the focus");
        await TypeFolderNameAsync(app, to);
        await AppDriver.WaitAsync(
            () => FileFolders(app).Contains(to, StringComparer.OrdinalIgnoreCase) && !FileFolders(app).Contains(from, StringComparer.Ordinal),
            TimeSpan.FromSeconds(10),
            $"{from} renamed to {to} in the file");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "the drawer stays open after a rename");
    }

    /// <summary>
    /// The window's question hangs in the card at the window's right, under
    /// the caption buttons: after a click on the window's ×, its answer is a
    /// short move away, not across the whole header. Its right edge is 10 DIP
    /// inside the window's right edge (6–14 allows rounding and the padding).
    /// </summary>
    internal static void AssertQuestionHangsUnderTheCaptionButtons(AppDriver app)
    {
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect card = Card(app);
        double headerBottom = app.Get("MinimizeButton").Current.BoundingRectangle.Bottom / scale;
        double windowRight = app.Window.Current.BoundingRectangle.Right / scale;
        double gap = windowRight - card.Right;
        Assert.IsTrue(card.Top >= headerBottom, "the window's question hangs below the header");
        Assert.IsTrue(gap >= 6 && gap <= 14, "the window's question hangs at the right, under the caption buttons");
        Rect yes = Dip(app.Get("ConfirmYesButton").Current.BoundingRectangle, scale);
        Rect cancel = Dip(app.Get("ConfirmCancelButton").Current.BoundingRectangle, scale);
        Assert.IsTrue(yes.Right <= cancel.Left, "the action comes before Cancel");
    }

    internal static string[] FileFolders(AppDriver app)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        return [.. document.RootElement.GetProperty("folders").EnumerateArray().Select(folder => folder.GetString() ?? string.Empty)];
    }

    private static async Task<Term> VisibleTerminalAsync(AppDriver app, string what)
    {
        try
        {
            return await app.ActiveTerminalAsync();
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{what}: no visible terminal; pills [{string.Join(" | ", app.PillNames())}], " +
                $"status '{app.Text("StatusLine")}', question card {app.IsShown("ConfirmCancelButton")}",
                ex);
        }
    }

    /// <summary>Window one at its work area's top-left at the minimum size (900 × 520 DIP), the other right
    /// below it at its own size (it may run past the screen): the second's title bar is outside the
    /// first whatever their z-order, so the hit test sees the same window either way.</summary>
    private static (Rect First, Rect Second) StackWindows(AppDriver first, AppDriver second)
    {
        double scale = first.Scale();
        Rect work = first.WorkArea();
        first.Place(new Rect(work.Left, work.Top, 900 * scale, 520 * scale));
        Rect one = first.WindowRect();
        Rect size = second.WindowRect();
        second.Place(new Rect(work.Left, one.Bottom + (8 * scale), size.Width, size.Height));
        Rect two = second.WindowRect();
        Assert.IsTrue(two.Top + (40 * scale) < work.Bottom, $"precondition: the second window's title bar is on screen: work {work}, second {two}");
        return (one, two);
    }

    private static Point TitleBarPoint(Rect window, double scale) => new(window.Left + (300 * scale), window.Top + (17 * scale));

    /// <summary>The right quarter of the last pill: a drop there lands after it.</summary>
    private static Point AfterLastPill(AppDriver app)
    {
        Rect last = app.Pills()[^1].Current.BoundingRectangle;
        return new Point(last.Right - (last.Width / 4), last.Top + (last.Height / 2));
    }

    private async Task DragPillToAsync(AppDriver from, string pill, Point target, Func<bool> landed, string what, string dragTrace, Func<Task>? whileHeld = null)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            int begins = CountTraceLines(dragTrace, "tab begin");
            from.BringToFront();
            await AppDriver.PauseAsync(150);
            AutomationElement element = from.Pills().First(item => item.Current.Name == pill);
            Rect bounds = element.Current.BoundingRectangle;
            await from.DragAsync(element, target.X - (bounds.Left + (bounds.Width / 2)), target.Y - (bounds.Top + (bounds.Height / 2)), whileHeld, horizontalFirst: true);
            if (await SeenAsync(landed, TimeSpan.FromSeconds(5)))
            {
                return;
            }

            if (CountTraceLines(dragTrace, "tab begin") > begins)
            {
                Assert.Fail($"{what}: the drag began but did not land; trace:\n{TraceTail(dragTrace, 20)}");
            }

            Note($"{what}: the posted drag did not reach the app (attempt {attempt} of 3); {from.RealPointerReport()}");
        }

        AssertPostedMouseLanded(false, what);
    }

    private static async Task<bool> SeenAsync(Func<bool> condition, TimeSpan timeout)
    {
        try
        {
            await AppDriver.WaitAsync(condition, timeout, "the state");
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Posts a drag until the expected pill order appears. WPF sometimes drops
    /// mouse messages posted to a window (for instance while the desktop is
    /// locked, or the real pointer is elsewhere); retrying the same gesture
    /// separates that from a broken drag. Three losses skip the test, unless
    /// <paramref name="inputReaches"/>: an earlier drag in the same test landed,
    /// so posted input reaches this window and a drag that moves nothing is the
    /// app's (2026-12-14: a drag past the first pill dropped onto nothing, and
    /// the skip hid it for three days).
    /// </summary>
    private async Task DragPillUntilAsync(AppDriver app, int index, double dx, string[] expected, string what, bool inputReaches = false)
    {
        string[] before = app.PillNames();
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            app.BringToFront();
            await AppDriver.PauseAsync(150);
            await app.DragAsync(app.Pills()[index], dx);
            if (await OrderReachedAsync(app, expected, TimeSpan.FromSeconds(5)))
            {
                return;
            }

            // Any change means the posted drag reached the strip; only a
            // drag that moved nothing is the locked/desktop problem.
            if (!app.PillNames().SequenceEqual(before))
            {
                return;
            }

            Note($"{what}: the posted drag did not reach the app (attempt {attempt} of 3)");
        }

        if (inputReaches)
        {
            Assert.Fail($"{what}: three drags moved nothing, though an earlier drag in this test landed; pills [{string.Join(" | ", app.PillNames())}]");
        }

        AssertPostedMouseLanded(false, $"{what}: three posted drags; pills [{string.Join(" | ", app.PillNames())}]");
    }

    private static async Task<bool> OrderReachedAsync(AppDriver app, string[] expected, TimeSpan timeout)
    {
        try
        {
            await AppDriver.WaitAsync(
                () => string.Join("|", app.PillNames()) == string.Join("|", expected),
                timeout,
                "the pill order");
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// A pill can be pressed, held and dragged to another place in the strip,
    /// and the window's own order moves with it (PLAN.md 7). The
    /// mouse is posted to the app's own window, never sent with SendInput.
    /// The tabs are local programs (the launch card and its list), named after
    /// their programs: the strip drags any tab alike, and three SSH logins with
    /// two saved sessions took half of the test's 42 s (2026-12-14).
    /// </summary>
    [TestMethod]
    public async Task Tab_pills_reorder_by_dragging()
    {
        if (AppDriver.DesktopIsLocked())
        {
            Assert.Inconclusive("the desktop is locked, and posted mouse input cannot reach it; drag by hand (ACCEPTANCE.md)");
        }

        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "localProgram": "ping.exe -t 127.0.0.1" }""");
        await using AppDriver app = await StartAsync();

        // ping from the card, then cmd and powershell from its list: three
        // pills with three names, the last one active.
        await app.ShowDrawerAsync();
        app.Invoke("DrawerLaunch");
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the ping tab");
        await LaunchFromListAsync(app, "Command Prompt (cmd.exe)", 2);
        await LaunchFromListAsync(app, "Windows PowerShell (powershell.exe)", 3);
        string[] started = app.PillNames();
        Assert.AreEqual(3, started.Distinct().Count(), $"three named pills: [{string.Join(" | ", started)}]");
        StringAssert.StartsWith(started[0], "ping", "the card's program is first");
        string[] afterDragging = [started[1], started[2], started[0]];
        string[] afterClosing = [started[0], started[1]];
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("running · powershell", StringComparison.Ordinal), Short, "powershell runs");

        // Posted mouse input needs the app's own window in front; a real
        // press would activate it, a posted one cannot.
        app.BringToFront();
        await AppDriver.PauseAsync(200);

        // A press on × that moves reorders nothing and closes nothing: the
        // active pill's ×, found in the pill, not by searching the window.
        AutomationElement close = app.Pills()[2].FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "TabCloseButton"))
            ?? throw new InvalidOperationException("the active pill has no ×");
        await app.DragAsync(close, 60);
        CollectionAssert.AreEqual(started, app.PillNames(), "after the press on ×: the × did not close or move a tab");
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a moved press on × asks nothing");

        // Past the end: the first pill lands last, and a drag never selects.
        // Sabotage for an unlocked run: drag pill 1 instead of pill 0.
        Rect first = app.Pills()[0].Current.BoundingRectangle;
        Rect last = app.Pills()[2].Current.BoundingRectangle;
        await DragPillUntilAsync(
            app,
            0,
            (last.Right - (first.X + (first.Width / 2))) + 200,
            afterDragging,
            "the dragged pill to land last");
        StringAssert.StartsWith(app.Text("StatusLine"), "running · powershell", "the drag did not select a tab");

        // A click, then the hand moves along the strip with no button held
        // (on its way to Settings, say): nothing is dragged. Once the
        // click left the strip thinking the button was still down, and the
        // pill followed the pointer. Right after a drag that landed, so
        // posted presses are reaching the app and the step tests something.
        Rect clicked = app.Pills()[0].Current.BoundingRectangle;
        await app.ClickThenHoverAsync(app.Pills()[0], app.Pills()[2].Current.BoundingRectangle.Right - clicked.X);
        Rect hovered = app.Pills()[0].Current.BoundingRectangle;
        Assert.AreEqual(clicked.X, hovered.X, 2, $"the clicked pill followed the pointer, from x {clicked.X:0} to {hovered.X:0}");
        CollectionAssert.AreEqual(afterDragging, app.PillNames(), "after a click and a hover");

        // A 3 px move is a click is in ACCEPTANCE.md's By hand list: WPF
        // buttons ignore mouse presses posted to the window (the + button
        // does not react either), so only a real hand can show the click.

        // The window's order moved too: close the middle tab (powershell, the
        // active one) and the tab now at index 1, ping, is shown. With the
        // window's order unmoved it would be cmd.
        string middleTitle = app.PillTitle(1);
        await app.ClosePillAsync(1);
        Assert.AreEqual($"close {middleTitle}?", await app.WaitConfirmAsync(), "a running local tab asks, as a connected one");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the middle tab to close");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("running · ping", StringComparison.Ordinal),
            Short,
            "closing picked the tab now at the same index (ping)");

        // And back to the front: past the first pill, over the app's icon
        // (2026-12-14: that dropped onto nothing and the tab stayed last).
        Rect front = app.Pills()[0].Current.BoundingRectangle;
        Rect moving = app.Pills()[1].Current.BoundingRectangle;
        await DragPillUntilAsync(
            app,
            1,
            -(((moving.X + (moving.Width / 2)) - front.X) + 50),
            afterClosing,
            "the dragged pill to land first",
            inputReaches: true);

        // A tab closed while a pill is held (Ctrl+Shift+W does it from the
        // keyboard; here the third pill's × through UI Automation) ends the
        // drag: nothing moves, and the drop's old places never reach the
        // window's order, where they used to throw and end the app. The
        // held pill has to be seen following the pointer first, or the
        // posted press missed and the close would test nothing.
        bool heldDrag = false;
        for (int attempt = 1; attempt <= 3 && !heldDrag; attempt++)
        {
            if (app.Pills().Length < 3)
            {
                await app.ShowDrawerAsync();
                app.Invoke("DrawerLaunch");
                await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "a third tab again");
            }

            app.BringToFront();
            await AppDriver.PauseAsync(200);
            Rect held = app.Pills()[0].Current.BoundingRectangle;
            Rect end = app.Pills()[2].Current.BoundingRectangle;
            await app.DragAsync(
                app.Pills()[0],
                (end.Right - (held.X + (held.Width / 2))) + 50,
                whileHeld: async () =>
                {
                    try
                    {
                        await AppDriver.WaitAsync(
                            () => app.Pills()[0].Current.BoundingRectangle.X != held.X,
                            TimeSpan.FromSeconds(2),
                            "the held pill to follow the pointer");
                        heldDrag = true;
                    }
                    catch (TimeoutException)
                    {
                        Note($"the mid-drag close: the posted drag did not reach the app (attempt {attempt} of 3)");
                    }

                    string draggedTitle = app.PillTitle(2);
                    await app.ClosePillAsync(2);
                    if (app.IsShown("ConfirmCancelButton"))
                    {
                        Assert.AreEqual($"close {draggedTitle}?", await app.WaitConfirmAsync());
                        app.ConfirmYes();
                    }

                    await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the third tab to close mid-drag");
                });
            Assert.IsFalse(app.HasExited, "closing a tab mid-drag ended the app");
            CollectionAssert.AreEqual(afterClosing, app.PillNames(), "after a tab closed mid-drag");
            Assert.AreEqual(held.X, app.Pills()[0].Current.BoundingRectangle.X, 2, "the held pill went back to its place");
        }

        AssertPostedMouseLanded(heldDrag, "the mid-drag close: the held drag");
    }

    /// <summary>The drawer, the launch card's ▾ and one shell from its list: a new local tab (PLAN.md 3.15).</summary>
    private static async Task LaunchFromListAsync(AppDriver app, string shell, int tabs)
    {
        await app.ShowDrawerAsync();
        app.Invoke("DrawerLaunchMore");
        AppDriver.Click(await app.WaitMenuItemAsync(shell, Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == tabs, Short, $"the {shell} tab");
    }

    /// <summary>
    /// <c>+</c> never leaves the view however many tabs are open: the pill
    /// titles shrink evenly to 40 DIP, then the strip scrolls and the active
    /// pill is kept in view (PLAN.md 7).
    /// </summary>
    [TestMethod]
    public async Task Many_tabs_keep_the_new_tab_button_reachable()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("new", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(args: [.. Enumerable.Repeat("new", 13)]);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(() => app.Pills().Length == 13, Short, "thirteen command-line tabs");
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first tab selected at start");
        await ActivePillOnScreenAsync(app, 13, 0);
        AssertPlusReachable(app, 13);

        // Selecting the last tab scrolls its pill into view beside +. A UIA
        // click on the pill also focuses it, which scrolls the strip by itself
        // and would hide the BringPillIntoView behaviour under test, so the
        // keyboard switches tabs instead (the user action Ctrl+Tab, PLAN.md 7).
        for (int step = 0; step < 12; step++)
        {
            await app.ChordAsync(0x09, ctrl: true);
        }

        Note($"after 12 Ctrl+Tab: pills={string.Join(",", app.Pills().Select(p => p.Current.ItemStatus))}; chord={app.LastChordDiagnostics}");
        await AppDriver.WaitAsync(() => app.Pills()[^1].Current.ItemStatus == "on", Short, "the last tab selected");
        await ActivePillOnScreenAsync(app, 13);
        AssertPlusReachable(app, 13);

        // A resize does not re-scroll the strip (only a selection does): only
        // + must still be reachable, at both sizes.
        app.Resize(1278, 800);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        AssertPlusReachable(app, 13);
        app.Resize(900, 520);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        AssertPlusReachable(app, 13);

        // Selecting the first tab scrolls it into view.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first tab active");
        await ActivePillOnScreenAsync(app, 13, 0);
    }

    /// <summary>
    /// A tab's question hangs in the card under that pill and names the tab;
    /// every pill stays visible, the card is below the header and inside the
    /// window, the clicked × is not inside it, and it follows the window. The
    /// window's own question hangs at the right, under the caption buttons
    /// (SCREENS.md 7.10). Needs the fixture.
    /// </summary>
    [TestCategory("Release")]
    [TestMethod]
    public async Task A_tab_question_hangs_under_its_pill_and_names_it()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("sshtest at the fixture", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(args: [.. Enumerable.Repeat("sshtest at the fixture", 6)]);
        app.Resize(1200, 520);
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 6 } pills &&
                pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output" && HasActivityMark(pill)),
            TimeSpan.FromSeconds(20),
            "six connected tabs");

        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect window = app.Window.Current.BoundingRectangle;
        double windowLeft = window.Left / scale;
        double windowRight = window.Right / scale;
        double headerBottom = app.Get("MinimizeButton").Current.BoundingRectangle.Bottom / scale;

        // The left-most pill: the card hangs under it, names it, and leaves
        // every pill visible; the × that was clicked is not in the card. Only
        // the active pill shows a × (PLAN.md 7), so the pill is selected first.
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on" && app.CloseTabButtons().Length == 1, Short, "the first tab selected, with its ×");
        string title = app.PillTitle(0);
        Rect pill = Dip(app.Pills()[0].Current.BoundingRectangle, scale);
        Rect close = Dip(app.CloseTabButtons()[0].Current.BoundingRectangle, scale);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());
        Assert.IsTrue(app.Pills().All(shown => !shown.Current.IsOffscreen), "every pill stays visible while the question is up");
        Rect card = Card(app);
        Assert.IsTrue(card.Top >= headerBottom, "the card hangs below the header");
        Assert.IsFalse(card.Contains(close.Left + (close.Width / 2), close.Top + (close.Height / 2)), "the clicked × is not inside the card");
        Assert.IsTrue(card.Left >= windowLeft && card.Right <= windowRight, "the card stays inside the window");
        Assert.IsTrue(Math.Abs(card.Left - pill.Left) <= 4, "the card starts under its pill");

        // It follows the window: moving the window moves the card with its pill.
        app.Move(window.Left + 120, window.Top + 60);
        await AppDriver.WaitAsync(() => Math.Abs(Card(app).Left - card.Left) > 1, Short, "the card to follow the window");
        window = app.Window.Current.BoundingRectangle;
        windowLeft = window.Left / scale;
        windowRight = window.Right / scale;
        Rect movedPill = Dip(app.Pills()[0].Current.BoundingRectangle, scale);
        Assert.IsTrue(Math.Abs(Card(app).Left - movedPill.Left) <= 4, "the card follows the window");

        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
        Assert.AreEqual(6, app.Pills().Length, "Cancel keeps the tab");

        // The right-most pill: its card is pushed left to stay in the window.
        int last = app.Pills().Length - 1;
        AppDriver.Click(app.Pills()[last]);
        await AppDriver.WaitAsync(() => app.Pills()[last].Current.ItemStatus == "on", Short, "the last tab selected");
        string lastTitle = app.PillTitle(last);
        Rect lastX = Dip(app.CloseTabButtons()[0].Current.BoundingRectangle, scale);
        await app.ClosePillAsync(last);
        Assert.AreEqual($"close {lastTitle}?", await app.WaitConfirmAsync());
        Assert.IsTrue(app.Pills().All(shown => !shown.Current.IsOffscreen), "every pill stays visible while the question is up");
        card = Card(app);
        Assert.IsTrue(card.Top >= headerBottom, "the card hangs below the header");
        Assert.IsFalse(card.Contains(lastX.Left + (lastX.Width / 2), lastX.Top + (lastX.Height / 2)), "the clicked × is not inside the card");
        Assert.IsTrue(card.Left >= windowLeft && card.Right <= windowRight, "the card stays inside the window");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");

        // The keyboard close (Ctrl+Shift+W) asks for the active tab's card.
        AppDriver.Click(app.Pills()[2]);
        await AppDriver.WaitAsync(() => app.Pills()[2].Current.ItemStatus == "on", Short, "the third tab selected");
        string chordTitle = app.PillTitle(2);
        Rect chordPill = Dip(app.Pills()[2].Current.BoundingRectangle, scale);
        Rect chordX = Dip(app.CloseTabButtons()[0].Current.BoundingRectangle, scale);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        Assert.AreEqual($"close {chordTitle}?", await app.WaitConfirmAsync());
        Assert.IsTrue(app.Pills().All(shown => !shown.Current.IsOffscreen), "every pill stays visible while the question is up");
        card = Card(app);
        Assert.IsTrue(card.Top >= headerBottom, "the card hangs below the header");
        Assert.IsFalse(card.Contains(chordX.Left + (chordX.Width / 2), chordX.Top + (chordX.Height / 2)), "the clicked × is not inside the card");
        Assert.IsTrue(card.Left >= windowLeft && card.Right <= windowRight, "the card stays inside the window");
        Assert.IsTrue(Math.Abs(card.Left - chordPill.Left) <= 4, "the card starts under its pill");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmCancelButton"), Short, "the question gone after Cancel");
        Assert.AreEqual(6, app.Pills().Length, "Cancel keeps the tab");

        // The window's own question hangs at the right, under the caption buttons.
        app.Close();
        Assert.AreEqual("6 sessions open · close all?", await app.WaitConfirmAsync());
        AssertQuestionHangsUnderTheCaptionButtons(app);
        app.ConfirmCancel();
    }

    /// <summary>A physical-pixel bounds rectangle as DIP.</summary>
    private static Rect Dip(Rect physical, double scale) =>
        new(physical.Left / scale, physical.Top / scale, physical.Width / scale, physical.Height / scale);

    /// <summary>The question card in DIP: the union of its controls and the card's 10 DIP padding.</summary>
    private static Rect Card(AppDriver app)
    {
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect text = Dip(app.Get("ConfirmText").Current.BoundingRectangle, scale);
        Rect yes = Dip(app.Get("ConfirmYesButton").Current.BoundingRectangle, scale);
        Rect cancel = Dip(app.Get("ConfirmCancelButton").Current.BoundingRectangle, scale);
        Rect controls = Rect.Union(Rect.Union(text, yes), cancel);
        return new Rect(controls.Left - 10, controls.Top - 10, controls.Width + 20, controls.Height + 20);
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task Real_input_clicks_a_button()
    {
        RealInput.SkipUnlessAvailable();
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Find("NewTabButton") is not null, Short, "the new tab button");
        // With no saved sessions the app opens the connection dialog at startup.
        // Closed first, so this test's real click is what opens it; one that is
        // still opening would keep the front from the main window.
        var target = new PropertyCondition(AutomationElement.AutomationIdProperty, "TargetField");
        await AppDriver.WaitAsync(() => app.FindAnywhere(target) is not null, Short, "the startup dialog");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => app.FindAnywhere(target) is null, Short, "the startup dialog closed");
        app.BringToFront();
        RealInput.BringToForeground(app.MainWindowHandle);
        await RealInput.ClickAsync(app.Find("NewTabButton")!, app.MainWindowHandle);
        await AppDriver.WaitAsync(
            () => app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "TargetField")) is not null,
            Short,
            "the connection dialog");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_real_fast_double_click_on_a_pills_close_only_asks()
    {
        RealInput.SkipUnlessAvailable();
        object Session(string name) => new
        {
            name,
            folder = "",
            host = FixtureHost.Address,
            port = 2222,
            user = "sshtest",
            auth = "key",
            keyPath = Out("client_ed25519"),
            terminal = "xterm-256color",
        };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new[] { Session("tab-one"), Session("tab-two"), Session("tab-three") },
        }));
        await using AppDriver app = await StartAsync(args: ["tab-one", "tab-two", "tab-three"]);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 3 } pills && pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output"),
            TimeSpan.FromSeconds(20),
            "three connected tabs");
        app.BringToFront();
        RealInput.BringToForeground(app.MainWindowHandle);

        // Only the active pill shows its × (PLAN.md 7): the right-most startup tab's.
        string firstTitle = app.PillTitle(Array.FindIndex(app.Pills(), pill => pill.Current.ItemStatus == "on"));
        await RealInput.DoubleClickAsync(app.CloseTabButtons()[0], app.MainWindowHandle);
        await AppDriver.WaitAsync(
            () => app.Text("ConfirmText") == $"close {firstTitle}?", Short, "the close question");
        await AppDriver.PauseAsync(500); // negative window: the second click must not confirm or close the tab
        Assert.AreEqual(3, app.Pills().Length, "the second click did not close the tab");
        Assert.IsTrue(app.IsShown("ConfirmText"), "the card is still up");
        Assert.IsFalse(IsMaximized(app), "the second click did not maximize the window");

        await AppDriver.PauseAsync((int)GetDoubleClickTime() + 100); // negative window: past the card's guard
        // The card is a popup of the app, so it, not the main window, has the foreground.
        await RealInput.ClickAsync(
            app.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "ConfirmCancelButton"))!,
            IntPtr.Zero);
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the card gone");
        Assert.AreEqual(3, app.Pills().Length, "Cancel keeps the tabs");
    }

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_real_double_click_on_the_caption_maximizes_and_restores()
    {
        RealInput.SkipUnlessAvailable();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "s", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        app.Resize(900, 520);
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer") || app.Find("NewTabButton") is not null, Short, "the launcher");
        app.BringToFront();
        RealInput.BringToForeground(app.MainWindowHandle);
        Rect plus = app.Find("NewTabButton")!.Current.BoundingRectangle;
        var point = new Point(plus.Right + 100, plus.Top + (plus.Height / 2));
        await RealInput.DoubleClickAtAsync(point, app.MainWindowHandle);
        await AppDriver.WaitAsync(() => IsMaximized(app), Short, "the window maximized");
        Rect restoredPlus = app.Find("NewTabButton")!.Current.BoundingRectangle;
        var restoredPoint = new Point(restoredPlus.Right + 100, restoredPlus.Top + (restoredPlus.Height / 2));
        await RealInput.DoubleClickAtAsync(restoredPoint, app.MainWindowHandle);
        await AppDriver.WaitAsync(() => !IsMaximized(app), Short, "the window restored");
    }

    private static bool IsMaximized(AppDriver app) =>
        ((WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == WindowVisualState.Maximized;

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [TestMethod]
    [TestCategory("RealInput")]
    public async Task The_taskbar_jump_list_lists_recent_sessions_and_opens_one()
    {
        RealInput.SkipUnlessAvailable();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        object Session(string name) => new
        {
            name,
            folder = "",
            host = FixtureHost.Address,
            port = 2222,
            user = "sshtest",
            auth = "key",
            keyPath = Out("client_ed25519"),
            terminal = "xterm-256color",
        };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new[] { Session("alpha"), Session("beta") },
        }));
        var env = new Dictionary<string, string>
        {
            ["SSH_INSTANCE_NAME"] = string.Empty,
            ["SSH_RECENT_SESSIONS"] = Path.Combine(_directory, "recent-sessions.json"),
        };
        // A window smaller than the desktop: one that covers a whole small monitor
        // counts as full screen and the taskbar drops behind it (gate 685).
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 600, false), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync(env: env);
        try
        {
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer") || app.Find("NewTabButton") is not null, Short, "the launcher");
            await app.OpenSavedAsync("alpha");
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "alpha connected");
            await app.OpenSavedAsync("beta");
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "beta connected");

            app.BringToFront();
            RealInput.BringToForeground(app.MainWindowHandle);
            AutomationElement taskbar = TaskbarButton(app)
                ?? throw new AssertFailedException("no taskbar button for the app window");
            Rect button = taskbar.Current.BoundingRectangle;
            string picked = $"button '{taskbar.Current.Name}' at {button} of process {taskbar.Current.ProcessId}";
            await RealInput.ClickAsync(taskbar, IntPtr.Zero, right: true);

            try
            {
                await AppDriver.WaitAsync(() => JumpListItem("Quick Connect") is not null, Short, "the jump list");
            }
            catch (TimeoutException ex)
            {
                // Which button was right-clicked, and what was under its middle (gate 684:
                // the click reached the app's own terminal on the build laptop).
                var middle = new NativePoint { X = (int)Math.Round(button.Left + (button.Width / 2)), Y = (int)Math.Round(button.Top + (button.Height / 2)) };
                IntPtr under = GetAncestor(WindowFromPoint(middle), GaRoot);
                var name = new char[256];
                int length = GetClassName(under, name, name.Length);
                throw new AssertFailedException($"{ex.Message}; {picked}; under its middle 0x{under:X} '{new string(name, 0, Math.Max(length, 0))}'", ex);
            }
            // The list is rebuilt once the app is idle after a connection, so
            // wait for the connection's entries rather than read once.
            foreach (string name in new[] { "beta", "alpha", "Saved Sessions" })
            {
                await AppDriver.WaitAsync(() => JumpListItem(name) is not null, Short, $"the jump list shows {name}");
            }

            // The shell fills the list anew as it opens: take an item that stays.
            AutomationElement? alphaItem = null;
            Rect before = Rect.Empty;
            await AppDriver.WaitAsync(
                () =>
                {
                    try
                    {
                        if (alphaItem is not null && !before.IsEmpty && alphaItem.Current.BoundingRectangle == before)
                        {
                            return true;
                        }
                    }
                    catch (ElementNotAvailableException)
                    {
                    }

                    alphaItem = JumpListItem("alpha");
                    before = alphaItem?.Current.BoundingRectangle ?? Rect.Empty;
                    return false;
                },
                Short,
                "alpha in the opened jump list");
            await RealInput.ClickAsync(alphaItem!, IntPtr.Zero);
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "the item opens in the running window");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                Short,
                "the opened alpha connects");
            Assert.AreEqual(1, MainWindowCount(app), "one main window");
            await RealInput.KeyAsync(0x1B); // Escape any jump list still open
        }
        finally
        {
            EndStrayApps(app);
        }
    }

    [TestMethod]
    public async Task A_renamed_session_leaves_the_jump_list()
    {
        string name = "jl" + Guid.NewGuid().ToString("N")[..8];
        string renamed = "rn" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession(name, "sshtest", "key", Out("client_ed25519")));
        File.WriteAllText(Path.Combine(_directory, "recent-sessions.json"), $$"""{"version":1,"names":["{{name}}"],"removed":[]}""");
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => JumpListHolds(name) == true, Short, $"the jump list holds {name}");

        await app.EditSavedAsync(name);
        app.SetValue("FormName", renamed);
        app.Invoke("SaveSessionButton");
        await app.WaitSavedAsync(renamed);
        await AppDriver.WaitAsync(() => JumpListHolds(name) == false, Short, $"the jump list drops {name} once it is renamed");
    }

    /// <summary>
    /// The app's taskbar button, on a taskbar only (any monitor's): named after
    /// its window, or after the exe or a pinned shortcut that says "ssh". A
    /// matching button anywhere else belongs to another window, and the click
    /// lands on whatever covers it (gate 678: the app's own terminal, with two
    /// explorer processes running).
    /// </summary>
    private static AutomationElement? TaskbarButton(AppDriver app)
    {
        string title = app.Window.Current.Name;
        var buttons = new List<AutomationElement>();
        foreach (string bar in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            for (IntPtr tray = FindWindowEx(IntPtr.Zero, IntPtr.Zero, bar, null); tray != IntPtr.Zero; tray = FindWindowEx(IntPtr.Zero, tray, bar, null))
            {
                buttons.AddRange(AutomationElement.FromHandle(tray).FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>());
            }
        }

        return buttons.FirstOrDefault(button => button.Current.Name == title || button.Current.Name.StartsWith(title + " - ", StringComparison.Ordinal))
            ?? buttons.FirstOrDefault(button => button.Current.Name.Contains("ssh", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An item of the open jump list, by its name. The list is a window of the
    /// shell's that neither UI Automation's root nor EnumWindows shows;
    /// FindWindowEx does (2026-12-03).
    /// </summary>
    private static AutomationElement? JumpListItem(string name)
    {
        // A closed list stays as a hidden ("cloaked") window with its old items.
        // Its title is "Jump List for <name>" in Windows' display language, the
        // name being the exe's description or a pinned shortcut's: take the
        // shown list, whatever its title (gate 678).
        const int cloaked = 14;
        for (IntPtr list = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
             list != IntPtr.Zero;
             list = FindWindowEx(IntPtr.Zero, list, "Windows.UI.Core.CoreWindow", null))
        {
            if (DwmGetWindowAttribute(list, cloaked, out int hidden, sizeof(int)) == 0 && hidden == 0 &&
                AutomationElement.FromHandle(list).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name)) is { } item)
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a taskbar jump list file holds <paramref name="text"/> (UTF-16, at
    /// any byte offset): Windows keeps each app's list in
    /// Recent\CustomDestinations\*.customDestinations-ms. Null when a file could
    /// not be read (it is being written): a wait takes neither answer from that.
    /// </summary>
    private static bool? JumpListHolds(string text)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Recent), "CustomDestinations");
        if (!Directory.Exists(folder))
        {
            return false;
        }

        byte[] needle = Encoding.Unicode.GetBytes(text);
        try
        {
            foreach (string file in Directory.GetFiles(folder, "*.customDestinations-ms"))
            {
                if (File.ReadAllBytes(file).AsSpan().IndexOf(needle) >= 0)
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? title);

    /// <summary>A failed handover can leave a second app from the test's exe; end it.</summary>
    private static void EndStrayApps(AppDriver app)
    {
        string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") ?? string.Empty;
        foreach (Process process in Process.GetProcessesByName("Ssh.App"))
        {
            try
            {
                if (process.Id != app.ProcessId &&
                    string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process ended or cannot be inspected; nothing to end.
            }
        }
    }

    /// <summary>
    /// Two questions wait their turn: the first stays on the card and its pill
    /// says question open; the second opens at once (the user's own action),
    /// the first goes back in line and its pill says question waiting with a
    /// `?` mark; answering the second brings the first back, and the same
    /// question asked twice does not queue. Needs the fixture.
    /// </summary>
    [TestMethod]
    public async Task Questions_wait_their_turn()
    {
        // Distinct titles: the two questions are otherwise the same text and
        // "the first question comes back" could not tell them apart.
        object Session(string name) => new
        {
            name,
            folder = "",
            host = FixtureHost.Address,
            port = 2222,
            user = "sshtest",
            auth = "key",
            keyPath = Out("client_ed25519"),
            terminal = "xterm-256color",
        };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new[] { Session("tab-one"), Session("tab-two"), Session("tab-three") },
        }));
        await using AppDriver app = await StartAsync(args: ["tab-one", "tab-two", "tab-three"]);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 3 } pills &&
                pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output" && HasActivityMark(pill)),
            TimeSpan.FromSeconds(20),
            "three connected tabs");

        string firstTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {firstTitle}?", await app.WaitConfirmAsync());
        Assert.AreEqual("question open", PillHelpText(app, 0), "the first tab's question is on the card");

        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus == "on", Short, "the second tab selected");
        string secondTitle = app.PillTitle(1);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Text("ConfirmText") == $"close {secondTitle}?", Short, "the second question on the card");

        Assert.AreEqual("question waiting", PillHelpText(app, 0), "the first tab shows its waiting question");
        Assert.IsTrue(app.IsShown("TabQuestionMark"), "the waiting mark is on a pill");
        Assert.AreEqual("question open", PillHelpText(app, 1));

        // The same question again must not queue a second copy.
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await AppDriver.PauseAsync(500); // negative window: no second copy may join the line
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => app.Text("ConfirmText") == $"close {firstTitle}?", Short, "the first question comes back");

        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the card gone");
        Assert.AreEqual(3, app.Pills().Length, "Cancel keeps the tabs");
        Assert.IsTrue(app.Pills().All(pill => pill.Current.HelpText.Length == 0), "no question state is left on a pill");
    }

    /// <summary>The pill's HelpText, which carries its question state.</summary>
    private static string PillHelpText(AppDriver app, int index) => app.Pills()[index].Current.HelpText;

    /// <summary>
    /// A modal dialog disables the window: the question card hides and comes
    /// back when the dialog closes, so no question shows behind it. Needs the
    /// fixture.
    /// </summary>
    [TestMethod]
    public async Task A_question_waits_behind_a_modal_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("new", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(args: ["new"]);
        app.Resize(900, 520);
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: 1 } pills &&
                pills.All(pill => pill.Current.ItemStatus is "on" or "off" or "off · new output" && HasActivityMark(pill)),
            TimeSpan.FromSeconds(20),
            "one connected tab");

        string title = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync());

        // Settings' modal disables the window: the card waits behind it.
        await app.OpenSettingsAsync();
        await AppDriver.PauseAsync(1000); // negative window: no question may show behind Settings
        Assert.IsFalse(app.IsShown("ConfirmText"), "no question shows behind Settings");
        app.Invoke("CancelSettingsButton");
        Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync(), "the question opens when Settings closes");

        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the question gone");
        Assert.AreEqual(1, app.Pills().Length, "the window is still open");
    }

    private static async Task ActivePillOnScreenAsync(AppDriver app, int pills, int index = -1)
    {
        AutomationElement plus = app.Get("NewTabButton");
        await AppDriver.WaitAsync(
            () =>
            {
                AutomationElement[] now = app.Pills();
                int at = index < 0 ? now.Length - 1 : index;
                return now.Length > at &&
                    !now[at].Current.IsOffscreen &&
                    now[at].Current.BoundingRectangle.Right <= plus.Current.BoundingRectangle.Left + 2;
            },
            Short,
            $"the active pill on screen beside + with {pills} tabs");
    }

    /// <summary>
    /// <c>+</c> is on screen, inside the window and left of the caption
    /// buttons; the active pill shows; no title is crushed below the 40 DIP
    /// floor (a title whose whole text is shorter, such as <c>new</c>, is not
    /// clipped by it; the floor itself is unit-tested in TabStripLayoutTests).
    /// </summary>
    private static void AssertPlusReachable(AppDriver app, int pills)
    {
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect window = app.Window.Current.BoundingRectangle;
        AutomationElement plus = app.Get("NewTabButton");
        Assert.IsFalse(plus.Current.IsOffscreen, $"{pills} tabs: + is off screen");
        Rect button = plus.Current.BoundingRectangle;
        Assert.IsTrue(
            button.Left >= window.Left - 1 && button.Right <= window.Right + 1 &&
            button.Top >= window.Top - 1 && button.Bottom <= window.Bottom + 1,
            $"{pills} tabs: + at {button} is outside the window {window}");
        double minimize = app.Get("MinimizeButton").Current.BoundingRectangle.Left;
        Assert.IsTrue(
            button.Right <= minimize + 1,
            $"{pills} tabs: + ends at {button.Right:0}, under the caption buttons from {minimize:0}");

        AutomationElement[] shown = app.Pills();
        Assert.AreEqual(pills, shown.Length);
        Assert.IsFalse(shown[^1].Current.IsOffscreen, $"{pills} tabs: the active pill is off screen");
        foreach (AutomationElement pill in shown)
        {
            AutomationElement title = pill.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                ?? throw new InvalidOperationException($"a pill has no title: {AppDriver.PillText(pill)}");
            double width = title.Current.BoundingRectangle.Width / scale;
            bool shortText = title.Current.Name.Length <= 3;

            // A short title ("new") is narrower than the 40 DIP floor; it must
            // only not be crushed. Bahnschrift Condensed draws it at 17.6 DIP, Segoe UI 12 at about 21.
            Assert.IsTrue(
                width >= (shortText ? 16 : 39),
                $"{pills} tabs: pill title '{title.Current.Name}' is {width:0.0} DIP wide");
        }
    }

    [TestMethod]
    public async Task Cursor_blink_follows_the_windows_animation_setting()
    {
        // Reads the user's setting and never changes it: it is global desktop
        // state, and a killed test run must not leave it altered. Whichever
        // way it is set, the cursor must follow it; the other state is a
        // manual check in ACCEPTANCE.md.
        bool animations = SystemParameters.ClientAreaAnimation;
        Note($"Windows animation effects are {(animations ? "on" : "off")}");
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            // An idle prompt: the only thing that can change between frames is
            // the cursor. A blinking cursor makes some of 6 frames over 1.5 s
            // differ; a steady one keeps them identical.
            await page.RunAsync("clear; echo blink-$((1+1))");
            await page.WaitForAsync("blink-2");
            // The marker row painted and still: from here only the cursor can
            // change, so a frame that differs is a blink, not a late paint.
            _ = await PaintedAsync(() => Shot(page, "blink-2"), [0, 1, 2, 3, 4, 5, 6], [8, 9], "the marker is painted");
            var frames = new HashSet<string>();
            for (int i = 0; i < 6; i++)
            {
                // Rows 0-2: the marker, then the prompt with the cursor.
                TerminalPixels shot = await page.CaptureAsync("blink-2", 0, 0);
                frames.Add(string.Concat(Enumerable.Range(0, 40).Select(c => shot.Cell(c, 0) + shot.Cell(c, 1) + shot.Cell(c, 2))));
                await AppDriver.PauseAsync(250);
            }

            Assert.AreEqual(animations, frames.Count > 1, $"{frames.Count} distinct frames");
        }
    }


    [TestMethod]
    public async Task Drawer_filter_narrows_the_tree()
    {
        string[] folders = ["home", "work", "misc"];
        string many = JsonSerializer.Serialize(new
        {
            version = 3,
            folders,
            sessions = new object[]
            {
                new { name = "pi", folder = "home", host = "pi.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "p2", folder = "home", host = "p2.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "nas", folder = "home", host = "nas.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "work1", folder = "work", host = "w1.lan", port = 22, user = "ann", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "work2", folder = "work", host = "w2.lan", port = 22, user = "ann", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "none1", folder = "", host = "n1.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "misc1", folder = "misc", host = "m1.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
            },
        });
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, many);
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is not null, Short, "the rows");

        // Words over name, folder, host and user.
        app.SetValue("DrawerFilter", "pi");
        await AppDriver.WaitAsync(
            () => app.DrawerSessionRow("work1") is null && app.DrawerSessionRow("pi") is not null,
            Short,
            "the filter to narrow to pi");
        Assert.IsNull(app.DrawerFolderRow("work"), "a folder without matches hides");
        Assert.IsNull(app.DrawerFolderRow("misc"), "a folder without matches hides");

        app.SetValue("DrawerFilter", "bmr home");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("nas") is not null, Short, "both words");
        Assert.IsNull(app.DrawerSessionRow("none1"), "the folder must match too");

        // A collapsed folder with a match opens while filtering; clearing the
        // filter brings the collapse state back.
        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is not null, Short, "all rows again");
        ToggleFolder(app, "home");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is null, Short, "home collapsed");
        app.SetValue("DrawerFilter", "nas");
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("nas") is not null, Short, "the match opens the folder");
        app.SetValue("DrawerFilter", string.Empty);
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("pi") is null, Short, "collapsed again when cleared");

        app.SetValue("DrawerFilter", "zzz");
        await AppDriver.WaitAsync(() => app.IsShown("DrawerEmpty"), Short, "the no-match state");
        StringAssert.Contains(app.Text("DrawerEmpty"), "no session matches");
        Assert.AreEqual(0, app.DrawerRows().Length);

        // A refused target says why in the drawer's own words, and Enter opens nothing.
        int pills = app.PillCount();
        app.SetValue("DrawerFilter", "u:pw@h.example");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage") == "a password cannot be typed here · type it in the tab", Short, "the drawer's own words");
        app.Get("DrawerFilter").SetFocus();
        await app.KeyAsync(0x0D);
        Assert.IsTrue(await app.PostedMessagesTakenAsync(Short), "the app took the Enter");
        await AppDriver.PauseAsync(1000); // a negative window, anchored on the Enter having been taken: nothing may open
        Assert.AreEqual(pills, app.PillCount(), "a refused target opens no tab");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "the drawer stays");
        app.SetValue("DrawerFilter", "u@[::1]:2222");
        await AppDriver.WaitAsync(() => app.Text("DrawerEmpty") == "no session matches · Enter connects to u@[::1]:2222", Short, "an IPv6 host in brackets");
        app.SetValue("DrawerFilter", string.Empty);
    }

    [TestMethod]
    public async Task Drawer_lists_version_1_and_2_files()
    {
        const string version2 = """
            { "version": 2, "sessions": [
              { "name": "nas", "folder": "home", "host": "nas.lan", "port": 22, "user": "bmr",
                "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
              { "name": "pi", "folder": "", "host": "192.0.2.4", "port": 2200, "user": "root",
                "auth": "password", "keyPath": "", "terminal": "xterm" },
              { "name": "build", "folder": "work", "host": "build.corp", "port": 22, "user": "ci",
                "auth": "key", "keyPath": "~/.ssh/ci_key", "terminal": "xterm-direct" } ] }
            """;
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), version2);
        await using (AppDriver app = await StartAsync())
        {
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("nas") is not null, Short, "the version 2 rows");
            string[] rows = ["pi", "home", "nas", "work", "build"];
            CollectionAssert.AreEqual(rows, app.DrawerRows().Select(row => row.Current.Name).ToArray());
        }

        // A version 1 file lists and is not changed by opening the drawer.
        const string version1 = """
            { "version": 1, "sessions": [
              { "name": "old", "target": "bmr@old.lan:22", "auth": "key", "keyPath": "~/.ssh/id_ed25519" } ] }
            """;
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), version1);
        await using (AppDriver app = await StartAsync())
        {
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("old") is not null, Short, "the version 1 row");
            Assert.AreEqual(version1, File.ReadAllText(app.SessionsPath));
        }

        // An unreadable file shows its sentence and turns every write off.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), "{ not json");
        await using (AppDriver app = await StartAsync())
        {
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(
                () => app.Text("DrawerMessage").StartsWith("saved sessions could not be read", StringComparison.Ordinal),
                Short,
                "the read error");
            Assert.IsFalse(app.IsShown("DrawerNewSession"), "nothing writes");
            Assert.IsFalse(app.IsShown("DrawerNewFolder"));

            // Both sheets open and say why they cannot do anything.
            app.Invoke("DrawerImport");
            await AppDriver.WaitAsync(() => app.IsShown("ImportSheet"), Short, "the import sheet");
            Assert.AreEqual("saved sessions could not be read · fix sessions.json first", app.Text("ImportMessage"));
            Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled, "nothing can be imported");
            app.Invoke("ImportCancelButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer back");

            app.Invoke("DrawerExport");
            await AppDriver.WaitAsync(() => app.IsShown("ExportSheet"), Short, "the export sheet");
            Assert.AreEqual("saved sessions could not be read · fix sessions.json first", app.Text("ExportMessage"));
            Assert.IsFalse(app.Get("ExportSessionsButton").Current.IsEnabled, "nothing can be exported");
            app.Invoke("ExportCancelButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer back again");

            // No file: the empty state says what to do. This app can show it —
            // closed and reopened, the drawer reads the folder again, as the
            // fourth start did (vetting L-20).
            app.Invoke("DrawerButton");
            await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer closed again");
            File.Delete(Path.Combine(_directory, "sessions.json"));
            await app.ShowDrawerAsync();
            await AppDriver.WaitAsync(() => app.IsShown("DrawerEmpty"), Short, "the empty state");
            StringAssert.Contains(app.Text("DrawerEmpty"), "no saved sessions yet");
        }
    }

    [TestMethod]
    public async Task Drawer_keyboard_and_names()
    {
        const string sessions = """
            { "version": 2, "sessions": [
              { "name": "n1", "folder": "home", "host": "n1", "port": 22, "user": "bmr",
                "auth": "password", "keyPath": "", "terminal": "xterm-256color" },
              { "name": "n2", "folder": "home", "host": "n2", "port": 22, "user": "bmr",
                "auth": "password", "keyPath": "", "terminal": "xterm-256color" } ] }
            """;
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), sessions);
        await using AppDriver app = await StartAsync();

        // The drawer fits at 900 × 520, its footer on screen. A resize closes
        // the drawer, so it is opened after it.
        app.Resize(900, 520);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is not null, Short, "the drawer's rows");
        Assert.IsFalse(app.Get("DrawerNewSession").Current.IsOffscreen, "the footer at 900 × 520");
        Assert.IsFalse(app.Get("DrawerNewFolder").Current.IsOffscreen);
        AssertAllControlsNamed(app.Get("SessionDrawer"));

        // The card and both sheets name every control too.
        await app.OpenImportAsync();
        AssertAllControlsNamed(app.Get("ImportSheet"));
        app.Invoke("ImportCancelButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ImportSheet"), Short, "the import sheet to close");
        await app.OpenExportAsync();
        AssertAllControlsNamed(app.Get("ExportSheet"));
        app.Invoke("ExportCancelButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ExportSheet"), Short, "the export sheet to close");
        await app.OpenSettingsAsync();
        AssertAllControlsNamed(app.Get("SettingsCard"));
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close");

        // Down from the filter moves the keyboard into the tree.
        await app.ShowDrawerAsync();
        await app.WaitFocusAsync("DrawerFilter", "the filter");
        app.BringToFront();
        await app.KeyAsync(0x28); // VK_DOWN
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1")?.Current.HasKeyboardFocus == true, Short, "Down into the tree");

        // F2 renames the folder in place; Escape cancels.
        AutomationElement folder = app.DrawerFolderRow("home")!;
        ((SelectionItemPattern)folder.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        folder.SetFocus();
        await app.KeyAsync(0x71); // VK_F2
        await AppDriver.WaitAsync(
            () => app.DrawerFolderRenameField("home") is { } field && !field.Current.IsOffscreen,
            Short,
            "F2 to rename");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(
            () => app.DrawerFolderRenameField("home") is not { } field || field.Current.IsOffscreen,
            Short,
            "Escape to cancel the rename");

        // Left/Right collapse and expand the selected folder; Enter toggles it.
        folder.SetFocus();
        await app.KeyAsync(0x25); // VK_LEFT
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is null, Short, "Left collapse");
        await app.KeyAsync(0x27); // VK_RIGHT
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is not null, Short, "Right expand");
        await app.KeyAsync(0x0D); // VK_RETURN
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is null, Short, "Enter collapse");
        await app.KeyAsync(0x27); // VK_RIGHT
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("n1") is not null, Short, "expanded again");

        // Delete asks in the message line with Cancel the default; Escape keeps it.
        AutomationElement row = app.DrawerSessionRow("n2")
            ?? throw new InvalidOperationException("n2 is not in the drawer");
        ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        row.SetFocus();
        await app.KeyAsync(0x2E); // VK_DELETE
        await AppDriver.WaitAsync(() => app.IsShown("DrawerQuestionCancel"), Short, "the delete question");
        Assert.AreEqual("delete n2?", app.Text("DrawerMessage"));
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("DrawerQuestionCancel"), Short, "Escape keeps it");
        Assert.IsTrue(app.IsShown("SessionDrawer"), "and keeps the drawer");
        Assert.IsNotNull(app.DrawerSessionRow("n2"), "and the session");
    }
    [TestMethod]
    public async Task A_new_tab_opens_the_drawer_as_a_launcher()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("pw", "sshtest", "password"));
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the app to open the drawer");
        await app.WaitFocusAsync("DrawerFilter", "the launcher's filter");
        Assert.AreEqual(0, app.PillCount(), "the launcher adds no tab");

        // Typing narrows the tree and Enter opens the first match in this tab.
        await app.TypeIntoFocusAsync("p", enter: true);
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the drawer to close on open");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the launcher's session to connect");

        // + opens the launcher again; it makes no tab before Connect.
        ((InvokePattern)app.Get("NewTabButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer as launcher again");
        await app.WaitFocusAsync("DrawerFilter", "the filter again");
        Assert.AreEqual(1, app.Pills().Length, "+ adds no tab before Connect");
        app.Invoke("DrawerButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "the launcher closed");

        // Enter on a filter with no match does nothing.
        ((InvokePattern)app.Get("NewTabButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer a third time");
        await app.WaitFocusAsync("DrawerFilter", "the filter a third time");
        await app.TypeIntoFocusAsync("zzz", enter: true);
        await AppDriver.PauseAsync(400); // negative window: Enter on no match must open nothing in this time
        Assert.IsTrue(app.IsShown("SessionDrawer"), "Enter on no match keeps the drawer");
        Assert.AreEqual(1, app.Pills().Length, "and opens nothing");
        StringAssert.Contains(app.Text("DrawerEmpty"), "no session matches");

        // A target with no match: the empty line says what Enter does, and Enter connects (UX 5).
        app.SetValue("DrawerFilter", $"sshtest@{FixtureHost.Address}:2222");
        await AppDriver.WaitAsync(
            () => app.Text("DrawerEmpty") == $"no session matches · Enter connects to sshtest@{FixtureHost.Address}:2222",
            Short,
            "the empty line names the target");
        await app.WaitFocusAsync("DrawerFilter", "the filter keeps the keyboard");
        await app.TypeIntoFocusAsync(string.Empty, enter: true);
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the quick connect's tab");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the typed target connects");
        Assert.AreEqual(FixtureHost.Address, app.PillTitle(1), "a typed tab is titled by its host");

        // The quick connect closed the drawer; New Session's launcher opens it again.
        ((InvokePattern)app.Get("NewTabButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer for New Session");
        await app.WaitFocusAsync("DrawerFilter", "the filter for New Session");

        // New Session opens the dialog with the host field focused.
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "New Session opens the dialog");
        await WaitHostFieldFocusAsync(app);
        Assert.AreEqual(2, app.Pills().Length, "New Session adds no tab (the launcher's tab and the quick connect's)");

        // With no saved sessions a new tab has no drawer and the host field focused.
        string other = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(other);
        await using AppDriver fresh = await AppDriver.StartAsync(Exe, other);
        await AppDriver.WaitAsync(() => fresh.IsShown("TargetField"), Short, "the fresh form");
        Assert.IsFalse(fresh.IsShown("SessionDrawer"), "no saved sessions: no drawer");
        await WaitHostFieldFocusAsync(fresh);

        // Cancel adds nothing; with no saved sessions a new tab opens the
        // dialog and still adds no tab.
        fresh.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => fresh.Find("ConnectDialog") is null, Short, "the dialog closed");
        Assert.AreEqual(0, fresh.PillCount(), "Cancel adds no tab");
        Assert.AreEqual("no connections", fresh.Text("EmptyState"), "the empty state after Cancel");
        File.WriteAllText(Path.Combine(other, "sessions.json"), """{"version":4,"folders":[],"sessions":[]}""");
        fresh.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => fresh.Find("ConnectDialog") is not null, Short, "the dialog from + with no saved sessions");
        Assert.AreEqual(0, fresh.PillCount(), "+ adds no tab before Connect");
        fresh.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => fresh.Find("ConnectDialog") is null, Short, "the + dialog closed");
        Assert.AreEqual(0, fresh.PillCount(), "still no tab pill");
    }


    [TestCategory("Release")]
    [TestMethod]
    public async Task Drawer_lists_folders_and_opens_with_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        string keys = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keys);
        File.Copy(Out("client_ed25519"), Path.Combine(keys, "id_ed25519"), overwrite: true);
        var env = new Dictionary<string, string> { ["SSH_KEY_DIR"] = keys };
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = new object[]
            {
                new { name = "scratch", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm" },
                new { name = "nas", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm-256color", startup = true },
                new { name = "pi", folder = "home", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm" },
                new { name = "dc", folder = "work", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = "", terminal = "xterm-direct" },
            },
        }));
        await using AppDriver app = await StartAsync(env);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the startup session");

        await app.ShowDrawerAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("scratch") is not null, Short, "the drawer's rows");
        string[] expectedRows = ["scratch", "home", "nas", "pi", "work", "dc"];
        CollectionAssert.AreEqual(
            expectedRows,
            app.DrawerRows().Select(row => row.Current.Name).ToArray(),
            "sessions without a folder first, then folders by name");
        StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("home")!), "home 2", "the folder's count");
        StringAssert.EndsWith(AppDriver.RowText(app.DrawerFolderRow("work")!), "work 1", "the folder's count");
        StringAssert.Contains(AppDriver.RowText(app.DrawerSessionRow("nas")!), "⚡", "a startup session is marked");

        // Open from the drawer connects with the session's own terminal type.
        await app.OpenSavedAsync("dc");
        Term page = await VisibleTerminalAsync(app, "the opened session");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the opened session's connection");
        await page.RunAsync("echo term-$TERM");
        await page.WaitForAsync("term-xterm-direct");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Import_from_ssh_config()
    {
        string existing = JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new[]
            {
                new { name = "saved", folder = "", host = "saved.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "two", folder = "", host = "other.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
            },
        });
        const string config = """
            Host saved
                HostName saved.lan
                User bmr
            Host jump
                HostName jump.lan
                User bmr
                ProxyJump bastion
            Host invalid
                HostName invalid.lan
                User root@bad
            Host one
                HostName one.lan
                User bmr
            Host two
                HostName two.lan
                User bmr
            Match exec "must not run"
                User ignored
            """;

        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, existing);
        File.WriteAllText(app.ConfigPath, config);
        byte[] configBytes = File.ReadAllBytes(app.ConfigPath);
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportList"), Short, "the import preview");

        // A sheet is not light-dismissed: a click outside and a window move leave it up.
        await app.ClickMainAsync(100, 100);
        await AppDriver.PauseAsync(50); // negative window: the sheet must stay open
        app.Resize(1100, 700);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        app.Resize(1280, 800);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        Assert.IsTrue(app.IsShown("ImportSheet"), "the sheet survives a click outside and a window move");
        Assert.AreEqual(5, app.Get("ImportList").FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)).Count);

        Assert.AreEqual(ToggleState.Off, app.CheckBoxState("Import saved"));
        Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import jump"));
        Assert.IsFalse(app.FindCheckBox("Import invalid")!.Current.IsEnabled);
        Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import one"));
        // A saved "two" on another host: the import is renamed, not dropped.
        Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import two (2)"));
        Assert.IsNotNull(
            app.Get("ImportList").FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "imported as 'two (2)'")),
            "the rename is noted");
        StringAssert.Contains(app.Text("ImportGlobalNotes"), "Match blocks are not imported");
        Assert.AreEqual("ssh config", app.Value("ImportFolderField"));
        Assert.IsTrue(app.FindButton("Import 3 sessions") is not null);
        CollectionAssert.AreEqual(configBytes, File.ReadAllBytes(app.ConfigPath));

        // Escape in the folder field keeps the sheet; Escape on the list closes it.
        app.Get("ImportFolderField").SetFocus();
        await app.WaitFocusAsync("ImportFolderField", "the folder field");
        await app.EscapeAsync();
        await AppDriver.PauseAsync(300);
        Assert.IsTrue(app.IsShown("ImportSheet"), "Escape in a field keeps the sheet");
        Assert.AreEqual(5, app.Get("ImportList").FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)).Count);

        app.Invoke("ImportSessionsButton");
        await app.WaitSavedAsync("one");
        await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer after the import");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("ssh config") is not null, Short, "the imported folder");
        StringAssert.Contains(app.Text("DrawerMessage"), "imported 3 session(s)");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            Assert.AreEqual(3, document.RootElement.GetProperty("sessions").EnumerateArray()
                .Count(row => row.GetProperty("folder").GetString() == "ssh config"));
            Assert.AreEqual("two.lan", document.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(row => row.GetProperty("name").GetString() == "two (2)").GetProperty("host").GetString());
        }

        // Re-import sees every row already saved (two as its copy) and cannot import.
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportList"), Short, "the second preview");
        Assert.AreEqual(ToggleState.Off, app.CheckBoxState("Import jump"));
        Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled);
        StringAssert.Contains(app.Text("ImportSessionsButton"), "Import 0 sessions");
        app.Invoke("ImportCancelButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ImportList"), Short, "cancel");

        // Missing config shows its sentence.
        File.Delete(app.ConfigPath);
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.Text("ImportGlobalNotes").Contains("no ~/.ssh/config found", StringComparison.Ordinal), Short, "no config");
        app.Invoke("ImportCancelButton");
    }

    [TestMethod]
    public async Task Export_and_import_a_file_with_its_passwords()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "web", folder = "work", host = "web.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color" },
                new { name = "nas", folder = "home", host = "nas.lan", port = 22, user = "bmr", auth = "password", keyPath = "", terminal = "xterm-256color" },
                new { name = "inner", folder = "work", host = "inner.lan", port = 22, user = "bmr", auth = "key", keyPath = "", terminal = "xterm-256color", jump = "web" },
            },
        }));
        AppDriver.SavePasswordFor(_directory, "bmr@nas.lan", "nas-secret-1");
        string file = Path.Combine(_directory, "shared.json");

        await using (AppDriver app = await StartAsync())
        {
            await app.OpenExportAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ExportList"), Short, "the export sheet");
            Assert.IsNotNull(app.FindButton("Export 3 sessions…"), "every session starts ticked");
            AssertAllControlsNamed(app.Get("ExportSheet"));

            // Unticking a jump host says what the other session loses.
            Toggle(app.FindCheckBox("Export web")!);
            await AppDriver.WaitAsync(() => HasText(app.Get("ExportList"), "jump host web not exported"), Short, "the jump note");
            Assert.IsNotNull(app.FindButton("Export 2 sessions…"));
            Toggle(app.FindCheckBox("Export web")!);

            // Passwords need a passphrase of 8 or more, typed twice.
            Toggle(app.Get("ExportPasswordsCheck"));
            await AppDriver.WaitAsync(() => app.IsShown("ExportPassphraseField"), Short, "the passphrase boxes");
            await app.WaitFocusAsync("ExportPassphraseField", "the passphrase box takes the focus");
            Assert.IsFalse(app.Get("ExportSessionsButton").Current.IsEnabled);
            app.SetValue("ExportPassphraseField", "correct horse");
            app.SetValue("ExportPassphraseAgainField", "correct hors");
            Assert.AreEqual("the two passphrases differ", app.Text("ExportMessage"));
            app.SetValue("ExportPassphraseAgainField", "correct horse");
            Assert.IsTrue(app.Get("ExportSessionsButton").Current.IsEnabled);

            await app.SaveAsAsync(file, "ExportSessionsButton");
            await AppDriver.WaitAsync(() => app.IsShown("SessionDrawer"), Short, "the drawer after the export");
            Assert.AreEqual("exported 3 session(s) with 1 saved password(s) to shared.json", app.Text("DrawerMessage"));
        }

        string text = File.ReadAllText(file);
        Assert.IsFalse(text.Contains("nas-secret-1", StringComparison.Ordinal), "the password is encrypted");

        // Another machine: a fresh profile and Credential Manager prefix.
        string other = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(other);
        await using (AppDriver app = await AppDriver.StartAsync(Exe, other))
        {
            await app.OpenImportAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ImportSourceCombo"), Short, "the import sheet");
            app.SelectCombo("ImportSourceCombo", "shh export file");
            await AppDriver.WaitAsync(() => app.IsShown("ImportBrowseButton"), Short, "Browse for the file");
            await app.PickKeyAsync(file, "ImportBrowseButton");
            await AppDriver.WaitAsync(() => app.FindButton("Import 3 sessions") is not null, Short, "three sessions");
            Assert.IsTrue(app.IsShown("ImportPassphraseField"), "the file has passwords");
            LayoutTests.AssertPasswordsLabel(app, "ImportSheet", "ImportPasswordsCheck", "import");
            Assert.AreEqual(string.Empty, app.Value("ImportFolderField"), "the sessions bring their folders");

            // A wrong passphrase writes nothing and asks again.
            app.SetValue("ImportPassphraseField", "wrong horse");
            app.Invoke("ImportSessionsButton");
            await AppDriver.WaitAsync(() => app.Text("ImportMessage").StartsWith("wrong passphrase", StringComparison.Ordinal), Short, "the wrong passphrase");
            await app.WaitFocusAsync("ImportPassphraseField", "the passphrase box asks again");
            Assert.IsFalse(File.Exists(app.SessionsPath), "nothing was imported");

            app.SetValue("ImportPassphraseField", "correct horse");
            app.Invoke("ImportSessionsButton");
            await app.WaitSavedAsync("web");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("work") is not null && app.DrawerFolderRow("home") is not null, Short, "the folders");
            StringAssert.Contains(app.Text("DrawerMessage"), "imported 3 session(s) · 1 saved password(s)");
            Assert.AreEqual("nas-secret-1", app.SavedPassword("bmr@nas.lan"));
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
            {
                Assert.AreEqual("web", document.RootElement.GetProperty("sessions").EnumerateArray()
                    .Single(row => row.GetProperty("name").GetString() == "inner").GetProperty("jump").GetString());
            }

            // The same file again: everything is already saved.
            await app.OpenImportAsync();
            await AppDriver.WaitAsync(() => app.FindButton("Import 0 sessions") is not null, Short, "nothing new");
            Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled);
            app.Invoke("ImportCancelButton");
        }
    }

    [TestMethod]
    public async Task Import_a_whole_profile()
    {
        // This PC: a coloured folder, its own settings, layout and a saved nas password.
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5, folders = new List<string> { "work" },
            folderColours = new Dictionary<string, string> { ["work"] = "red" }, sessions = Array.Empty<object>(),
        }));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{"terminalFontSize":11,"localProgram":"pwsh.exe -nologo"}""");
        string layoutsPath = Path.Combine(_directory, "layouts.json");
        File.WriteAllText(layoutsPath, """{"version":1,"layouts":[{"name":"work","tabs":[{"target":"me@there"}],"keyboard":0}]}""");
        string layoutsBefore = File.ReadAllText(layoutsPath);
        AppDriver.SavePasswordFor(_directory, "bmr@nas.lan", "kept-here");

        // The other PC's export, made with the app's own writer.
        SavedSession web = new() { Name = "web", Folder = "work", Host = "web.lan", User = "bmr", Auth = SavedSessionAuth.Key };
        SavedSession nas = new() { Name = "nas", Folder = "home", Host = "nas.lan", User = "bmr", Auth = SavedSessionAuth.Password };
        var settings = new AppSettings
        {
            TerminalFontSize = 14, ColorScheme = ColorScheme.Campbell, Keys = new KeyList { ["closeTab"] = "Ctrl+Shift+Q" },
            Commands = "up = uptime", LocalProgram = "cmd.exe /k evil", Editor = @"C:\tools\a-editor.exe",
        };
        SavedLayout layout = new("work", new LastTabsFile([LastTab.OfSession("web")], null, 0));
        string profile = Path.Combine(_directory, "profile.json");
        string subset = Path.Combine(_directory, "subset.json");
        File.WriteAllText(profile, SessionExchange.WriteProfile(
            new ProfileExport(Enum.GetValues<ProfilePart>().ToHashSet(), [web, nas],
                new Dictionary<string, string> { ["work"] = "blue", ["home"] = "green" },
                new Dictionary<string, string> { ["bmr@nas.lan"] = "nas-secret-1" }, settings, [layout]),
            "correct horse", DateTimeOffset.Now, SessionExchange.MinIterations));
        File.WriteAllText(subset, SessionExchange.WriteProfile(
            new ProfileExport(new HashSet<ProfilePart> { ProfilePart.Settings, ProfilePart.Keys }, [], new Dictionary<string, string>(), null, settings, []),
            "correct horse", DateTimeOffset.Now, SessionExchange.MinIterations));

        await using AppDriver app = await StartAsync();
        string settingsBefore = File.ReadAllText(app.SettingsPath);
        await OpenShhFileAsync(app, profile);
        await AppDriver.WaitAsync(() => app.IsShown("ImportDecryptRow"), Short, "a sealed file asks for its passphrase");
        StringAssert.Contains(app.Text("ImportGlobalNotes"), "the file is encrypted");
        Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled, "nothing to import before the passphrase");

        app.SetValue("ImportFilePassphraseField", "wrong horse");
        app.Invoke("ImportDecryptButton");
        await AppDriver.WaitAsync(() => app.Text("ImportMessage").StartsWith("wrong passphrase", StringComparison.Ordinal), Short, "the wrong passphrase");
        await app.WaitFocusAsync("ImportFilePassphraseField", "the passphrase box asks again");
        Assert.AreEqual(settingsBefore, File.ReadAllText(app.SettingsPath), "a wrong passphrase writes nothing");

        app.SetValue("ImportFilePassphraseField", "correct horse");
        app.Invoke("ImportDecryptButton");
        await AppDriver.WaitAsync(() => app.IsShown("ImportPartsRow"), Short, "the file's parts");
        Assert.AreEqual(ToggleState.On, ToggleOf(app, "ImportEverythingCheck"), "everything starts ticked");
        foreach (string part in ImportParts)
        {
            Assert.AreEqual(ToggleState.On, ToggleOf(app, part), $"{part} is held and ticked");
            Assert.IsFalse(app.Get(part).Current.IsEnabled, $"{part} is greyed under everything");
        }

        StringAssert.Contains(app.Text("ImportProfileNotes"), "settings: terminalFontSize, colorScheme change");
        StringAssert.Contains(app.Text("ImportProfileNotes"), "replaces work");
        AssertAllControlsNamed(app.Get("ImportSheet"));

        // All but commands and layouts.
        Toggle(app, "ImportEverythingCheck");
        await AppDriver.WaitAsync(() => app.Get("ImportLayoutsPart").Current.IsEnabled, Short, "the parts are free");
        Toggle(app, "ImportLayoutsPart");
        Toggle(app, "ImportCommandsPart");
        await AppDriver.WaitAsync(() => !app.Text("ImportProfileNotes").Contains("layouts", StringComparison.Ordinal), Short, "the note drops the layouts");
        Assert.IsNotNull(app.FindButton("Import Profile"));
        app.Invoke("ImportSessionsButton");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage").StartsWith("imported", StringComparison.Ordinal), Short, "the import finished");
        Assert.AreEqual("imported 2 session(s) · 0 saved password(s) · kept your saved password for bmr@nas.lan · 3 setting(s) changed", app.Text("DrawerMessage"));
        Assert.AreEqual("kept-here", app.SavedPassword("bmr@nas.lan"), "a password saved here wins");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            JsonElement root = document.RootElement;
            Assert.AreEqual(14, root.GetProperty("terminalFontSize").GetInt32(), "the profile's font size");
            Assert.AreEqual("campbell", root.GetProperty("colorScheme").GetString());
            Assert.AreEqual("Ctrl+Shift+Q", root.GetProperty("keys").GetProperty("closeTab").GetString());
            Assert.AreEqual(string.Empty, root.GetProperty("commands").GetString(), "unticked commands are not imported");
            Assert.AreEqual("pwsh.exe -nologo", root.GetProperty("localProgram").GetString(), "this PC's program stays");
            Assert.AreEqual(string.Empty, root.GetProperty("editor").GetString(), "the other PC's editor never came");
        }

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement colours = document.RootElement.GetProperty("folderColours");
            Assert.AreEqual("red", colours.GetProperty("work").GetString(), "the colour here wins");
            Assert.AreEqual("green", colours.GetProperty("home").GetString(), "a new folder's colour came");
        }

        Assert.AreEqual(layoutsBefore, File.ReadAllText(layoutsPath), "unticked layouts are not imported");
        await app.OpenSettingsAsync();
        Assert.AreEqual("14", app.Value("TerminalFontSizeField"), "the running app took the settings");
        await app.EscapeAsync();

        // The same file, layouts only: the sessions part stays out.
        string sessionsBefore = File.ReadAllText(app.SessionsPath);
        await OpenShhFileAsync(app, profile);
        await DecryptAsync(app);
        Toggle(app, "ImportEverythingCheck");
        await AppDriver.WaitAsync(() => app.Get("ImportSessionsPart").Current.IsEnabled, Short, "the parts are free");
        foreach (string part in new[] { "ImportSessionsPart", "ImportSettingsPart", "ImportKeysPart", "ImportCommandsPart" })
        {
            Toggle(app, part);
        }

        Assert.IsFalse(app.Get("ImportList").Current.IsEnabled, "no sessions, no table");
        Assert.IsFalse(app.Get("ImportPasswordsPart").Current.IsEnabled, "no sessions, no passwords");
        app.Invoke("ImportSessionsButton");
        await AppDriver.WaitAsync(() => app.Text("DrawerMessage").StartsWith("imported the profile", StringComparison.Ordinal), Short, "the layouts import");
        Assert.AreEqual("imported the profile · 0 layout(s) added, 1 replaced", app.Text("DrawerMessage"));
        Assert.AreEqual(sessionsBefore, File.ReadAllText(app.SessionsPath), "unticked sessions are not imported");
        StringAssert.Contains(File.ReadAllText(layoutsPath), "\"web\"", "the profile's work layout replaced this PC's");

        // The subset: what it does not hold is shown and cannot be ticked.
        await OpenShhFileAsync(app, subset);
        await DecryptAsync(app);
        foreach (string missing in new[] { "ImportSessionsPart", "ImportPasswordsPart", "ImportCommandsPart", "ImportLayoutsPart" })
        {
            Assert.AreEqual(ToggleState.Off, ToggleOf(app, missing), $"{missing}: not in the file, even under everything");
        }

        Toggle(app, "ImportEverythingCheck");
        await AppDriver.WaitAsync(() => app.Get("ImportSettingsPart").Current.IsEnabled, Short, "the held parts are free");
        foreach (string missing in new[] { "ImportSessionsPart", "ImportPasswordsPart", "ImportCommandsPart", "ImportLayoutsPart" })
        {
            Assert.IsFalse(app.Get(missing).Current.IsEnabled, $"{missing} cannot be ticked");
        }

        Assert.AreEqual("settings: nothing changes · keys: nothing changes", app.Text("ImportProfileNotes"), "this PC already has them");
        app.Invoke("ImportCancelButton");
    }

    private static readonly string[] ImportParts =
        ["ImportSessionsPart", "ImportPasswordsPart", "ImportSettingsPart", "ImportKeysPart", "ImportCommandsPart", "ImportLayoutsPart"];

    private static async Task OpenShhFileAsync(AppDriver app, string file)
    {
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportSourceCombo"), Short, "the import sheet");
        app.SelectCombo("ImportSourceCombo", "shh export file");
        await AppDriver.WaitAsync(() => app.IsShown("ImportBrowseButton"), Short, "Browse for the file");
        await app.PickKeyAsync(file, "ImportBrowseButton");
    }

    private static async Task DecryptAsync(AppDriver app)
    {
        await AppDriver.WaitAsync(() => app.IsShown("ImportDecryptRow"), Short, "the passphrase row");
        app.SetValue("ImportFilePassphraseField", "correct horse");
        app.Invoke("ImportDecryptButton");
        await AppDriver.WaitAsync(() => app.IsShown("ImportPartsRow"), Short, "the file's parts");
    }

    [TestMethod]
    public async Task Import_from_putty()
    {
        string key = $@"Software\fkshh-test\putty-{Guid.NewGuid():N}";
        try
        {
            using (Microsoft.Win32.RegistryKey root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key))
            {
                using (Microsoft.Win32.RegistryKey web = root.CreateSubKey("my%20web"))
                {
                    web.SetValue("Protocol", "ssh");
                    web.SetValue("HostName", "web.lan");
                    web.SetValue("UserName", "deploy");
                    web.SetValue("PortForwardings", "L8080=localhost:80");
                }

                using Microsoft.Win32.RegistryKey telnet = root.CreateSubKey("router");
                telnet.SetValue("Protocol", "telnet");
                telnet.SetValue("HostName", "192.168.0.1");
            }

            await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_PUTTY_SESSIONS"] = key });
            await AppDriver.WaitAsync(
                () => app.IsShown("ConfirmText") && app.Text("ConfirmText") == "1 session found in PuTTY · import it?",
                Short,
                "the import notice");

            Assert.IsTrue(app.FindButton("Import…") is not null, "the notice has one Import… button");
            // The noticed flag is written by the start: wait for it rather than
            // read once (vetting L-21).
            await AppDriver.WaitAsync(
                () => Ssh.App.WindowPlacement.Load(Path.Combine(_directory, "window.json"))?.ImportOffered == true,
                Short,
                "the start remembers that it offered");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.IsShown("ImportSourceCombo"), Short, "the import sheet");
            Assert.AreEqual("PuTTY", app.ComboSelection("ImportSourceCombo"), "the notice opened Import on its source");
            await AppDriver.WaitAsync(() => app.FindButton("Import 1 session") is not null, Short, "one ssh session");
            Assert.AreEqual(ToggleState.On, app.CheckBoxState("Import my web"));
            Assert.IsFalse(app.FindCheckBox("Import router")!.Current.IsEnabled, "telnet is refused");
            Assert.IsTrue(HasText(app.Get("ImportList"), "telnet session, not ssh"));
            Assert.AreEqual("putty", app.Value("ImportFolderField"));
            Assert.IsFalse(app.IsShown("ImportBrowseButton"), "PuTTY needs no file");

            app.Invoke("ImportSessionsButton");
            await app.WaitSavedAsync("my web");
            await AppDriver.WaitAsync(() => app.DrawerFolderRow("putty") is not null, Short, "the putty folder");
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
            JsonElement imported = document.RootElement.GetProperty("sessions").EnumerateArray().Single();
            Assert.AreEqual("my web", imported.GetProperty("name").GetString());
            Assert.AreEqual("deploy", imported.GetProperty("user").GetString());
            Assert.AreEqual("password", imported.GetProperty("auth").GetString());
            Assert.AreEqual("L 8080:localhost:80", imported.GetProperty("forwards").GetString());
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            using (Microsoft.Win32.RegistryKey? parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\fkshh-test"))
            {
                if (parent is { SubKeyCount: 0, ValueCount: 0 })
                {
                    parent.Dispose();
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\fkshh-test", throwOnMissingSubKey: false);
                }
            }
        }
    }

    [TestMethod]
    public async Task Import_from_securecrt()
    {
        string config = Path.Combine(_directory, "VanDyke", "Config");
        Directory.CreateDirectory(Path.Combine(config, "Sessions", "work"));
        File.WriteAllText(Path.Combine(config, "Sessions", "Default.ini"), "S:\"Hostname\"=\r\n");
        File.WriteAllText(Path.Combine(config, "Sessions", "work", "__FolderData__.ini"), "S:\"Is Expanded\"=1\r\n");
        File.WriteAllText(Path.Combine(config, "Sessions", "work", "db.ini"), "\uFEFF" + """
            S:"Username"=dba
            S:"Protocol Name"=SSH2
            S:"Hostname"=db.lan
            D:"[SSH2] Port"=00000016
            S:"SSH2 Authentications V2"=password,publickey
            S:"Firewall Name"=Session:work\bastion
            """.Replace("\n", "\r\n", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(config, "Sessions", "work", "bastion.ini"), """
            S:"Hostname"=bastion.lan
            S:"SSH2 Authentications V2"=keyboard-interactive
            """);
        File.WriteAllText(Path.Combine(config, "Sessions", "desktop.ini"), """
            S:"Protocol Name"=RDP
            S:"Hostname"=pc.lan
            """);

        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_SECURECRT_CONFIG"] = config });
        await AppDriver.WaitAsync(
            () => app.IsShown("ConfirmText") && app.Text("ConfirmText") == "3 sessions found in SecureCRT · import them?",
            Short,
            "the import notice");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the notice");
        Assert.IsFalse(app.IsShown("ImportSourceCombo"), "Escape imports nothing");

        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.IsShown("ImportSourceCombo"), Short, "the import sheet");
        app.SelectCombo("ImportSourceCombo", "SecureCRT");
        await AppDriver.WaitAsync(() => app.FindButton("Import 3 sessions") is not null, Short, "two ssh and one rdp session");
        Assert.IsTrue(app.FindCheckBox("Import desktop")!.Current.IsEnabled, "RDP imports too");
        Assert.IsNull(app.FindCheckBox("Import Default"), "SecureCRT's default session is not offered");
        Assert.IsTrue(app.IsShown("ImportBrowseButton"), "another Config folder can be picked");
        Assert.AreEqual("securecrt", app.Value("ImportFolderField"));

        app.Invoke("ImportSessionsButton");
        await app.WaitSavedAsync("db");
        await AppDriver.WaitAsync(() => app.DrawerFolderRow("work") is not null, Short, "SecureCRT's folder");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath));
        Dictionary<string, JsonElement> saved = document.RootElement.GetProperty("sessions").EnumerateArray()
            .ToDictionary(row => row.GetProperty("name").GetString()!, row => row);
        Assert.AreEqual("bastion, db, desktop", string.Join(", ", saved.Keys.Order(StringComparer.Ordinal)));
        Assert.AreEqual("work", saved["db"].GetProperty("folder").GetString());
        Assert.AreEqual("dba", saved["db"].GetProperty("user").GetString());
        Assert.AreEqual("password", saved["db"].GetProperty("auth").GetString());
        Assert.AreEqual("bastion", saved["db"].GetProperty("jump").GetString(), "a session firewall is the jump host");
        Assert.IsTrue(saved["bastion"].GetProperty("askUser").GetBoolean(), "no user: ask");
        Assert.AreEqual("rdp", saved["desktop"].GetProperty("protocol").GetString());
        Assert.AreEqual(3389, saved["desktop"].GetProperty("port").GetInt32());
        Assert.AreEqual("password", saved["desktop"].GetProperty("auth").GetString());
        Assert.IsTrue(saved["desktop"].GetProperty("askUser").GetBoolean(), "no user: ask");
    }

    private static void AssertAllControlsNamed(AutomationElement root)
    {
        AutomationElement[] controls = root.FindAll(TreeScope.Descendants, new PropertyCondition(
                AutomationElement.IsControlElementProperty, true))
            .Cast<AutomationElement>()
            .Where(control => control.Current.ControlType == ControlType.Button ||
                              control.Current.ControlType == ControlType.Edit ||
                              control.Current.ControlType == ControlType.ComboBox ||
                              control.Current.ControlType == ControlType.CheckBox)
            .ToArray();
        AutomationElement[] unnamed = controls
            .Where(control => string.IsNullOrWhiteSpace(control.Current.Name))
            .ToArray();
        Assert.AreEqual(0, unnamed.Length,
            string.Join(", ", unnamed.Select(control => $"{control.Current.ControlType.ProgrammaticName}:{control.Current.AutomationId}")));
    }
    private static void Toggle(AutomationElement element) =>
        ((TogglePattern)element.GetCurrentPattern(TogglePattern.Pattern)).Toggle();

    private static bool HasText(AutomationElement root, string text) =>
        root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, text)) is not null;

    [TestMethod]
    public async Task Import_limit_refuses_over_100()
    {
        string many = JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = Enumerable.Range(0, 1995).Select(i => new
            {
                name = $"s{i}",
                folder = "",
                host = $"h{i}",
                port = 22,
                user = "bmr",
                auth = "password",
                keyPath = "",
                terminal = "xterm-256color",
            }),
        });
        const string config = """
            Host a
                HostName a.lan
            Host b
                HostName b.lan
            Host c
                HostName c.lan
            Host d
                HostName d.lan
            Host e
                HostName e.lan
            Host f
                HostName f.lan
            Host g
                HostName g.lan
            Host h
                HostName h.lan
            Host i
                HostName i.lan
            Host j
                HostName j.lan
            """;
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, many);
        File.WriteAllText(app.ConfigPath, config);
        await app.OpenImportAsync();
        await AppDriver.WaitAsync(() => app.FindButton("Import 10 sessions") is not null, Short, "ten selected");
        Assert.IsFalse(app.Get("ImportSessionsButton").Current.IsEnabled);
        StringAssert.Contains(app.Text("ImportMessage"), "2,000 saved sessions is the limit");
    }


    [TestCategory("Release")]
    [TestMethod]
    public async Task Closing_the_window_with_an_rdp_tab_exits_promptly()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        for (int attempt = 1; attempt <= 1; attempt++) // one round: the nightly repeats it (vetting L-19/L-20)
        {
            // AppDriver's dispose removes its prefix's credentials, so each
            // iteration starts with its own saved RDP password.
            AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
            await using AppDriver app = await StartAsync();
            Assert.IsNotNull(app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "the RDP password was saved for this app");
            await OpenSavedSessionAsync(app, "xrdp");
            try
            {
                await ConnectedRdpAsync(
                    app,
                    () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                    "the RDP session to connect");
            }
            catch (TimeoutException)
            {
                throw new AssertFailedException($"RDP did not connect; status '{app.Text("StatusLine")}', message '{app.Text("MessageLine")}'");
            }
            app.Close();
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
            app.ConfirmYes();
            await AppDriver.WaitAsync(
                () => app.HasExited,
                TimeSpan.FromSeconds(3),
                $"the RDP window to close (attempt {attempt})");
        }
    }

    [TestMethod]
    public async Task An_rdp_session_says_the_clipboard_is_shared_and_warns_once()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        await using AppDriver app = await StartAsync(clipboardNoticed: false);

        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(
            app,
            () => app.Text("StatusLine").Contains("clipboard shared", StringComparison.Ordinal),
            "the clipboard is named in the status");
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the clipboard notice");
        StringAssert.Contains(app.Text("ConfirmText"), "clipboard shared with");
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a notice has one action");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Escape dismisses the notice");

        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.IsShown("EmptyNewConnection"), Short, "the empty state after the last tab");

        await OpenSavedSessionAsync(app, "xrdp");
        await ConnectedRdpAsync(
            app,
            () => app.Text("StatusLine").Contains("clipboard shared", StringComparison.Ordinal),
            "the second connection");
        await AppDriver.PauseAsync(500); // negative window, anchored on the second connection
        Assert.IsFalse(app.IsShown("ConfirmText"), "the clipboard notice is shown once");
    }

    [TestMethod]
    public async Task Rdp_reconnect_tries_once()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // The RDP control sends its connection request at once; the ended card's
        // cause check (PLAN.md 3.13) connects and sends nothing, and is not a
        // reconnect. Count the two apart.
        int rdpConnects = 0;
        int bareConnects = 0;
        using var stop = new CancellationTokenSource();
        Task acceptLoop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                    bool sent = client.Client.Poll(300_000, SelectMode.SelectRead) && client.Client.Available > 0;
                    if (sent)
                    {
                        Interlocked.Increment(ref rdpConnects);
                    }
                    else
                    {
                        Interlocked.Increment(ref bareConnects);
                    }
                    client.Client.LingerState = new LingerOption(true, 0);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }
            }
        });

        try
        {
            File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
            {
                version = 3,
                sessions = new object[]
                {
                    new { name = "fake-rdp", folder = "", host = "127.0.0.1", port, user = "sshtest", auth = "password", protocol = "rdp", rdp = new { }, startup = true },
                },
            }));
            AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:{port}", Password);

            await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RECONNECT_INTERVAL"] = "1" });
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, TimeSpan.FromSeconds(20), "the startup RDP tab");
            await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), TimeSpan.FromSeconds(20), "the failed RDP tab's links");

            // The startup connect failed, so the ended card's cause check connects once;
            // count it before taking the "before" counts, or it could land after them.
            await AppDriver.WaitAsync(() => Volatile.Read(ref bareConnects) == 1, Short, "the startup failure's cause check");

            int before = Volatile.Read(ref rdpConnects);
            int bareBefore = Volatile.Read(ref bareConnects);

            app.Invoke("StatusReconnect");
            await AppDriver.WaitAsync(() => Volatile.Read(ref rdpConnects) == before + 1, Short, "one reconnect attempt");
            bool reconnecting = false;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(4)) // negative window: no timed retry and no retry wording
            {
                reconnecting |= app.Text("StatusLine").Contains("reconnecting", StringComparison.Ordinal);
                await AppDriver.PauseAsync(50);
            }

            Assert.AreEqual(before + 1, Volatile.Read(ref rdpConnects), "one attempt, no timed retries");
            Assert.AreEqual(bareBefore + 1, Volatile.Read(ref bareConnects), "the ended card's cause check connects once, and sends nothing");
            Assert.IsFalse(reconnecting, "the RDP tab never says reconnecting");
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await acceptLoop;
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Rdp_opens_a_saved_session_and_fits_the_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });
        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);

        async Task<(int Width, int Height, string Remote)> WaitRdpAsync((int, int)? different, TimeSpan timeout, string what)
        {
            try
            {
                return await WaitForRdpSizeAsync(app, different, timeout);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"{ex.Message}; {what} trace:\n{TraceText(tracePath)}", ex);
            }
        }

        (int Width, int Height, string Remote) = await WaitRdpAsync(null, TimeSpan.FromSeconds(30), "first fit");
        Assert.AreEqual(0, Width % 2, "the width is even");
        Assert.AreEqual(0, Height % 2, "the height is even");
        Assert.IsTrue(Width >= 200 && Height >= 200, $"{Width}×{Height} is clamped to at least 200×200");
        Assert.AreEqual($"{Width}x{Height}", Remote, "the remote desktop has the tab's size");
        Assert.IsFalse(HasActivityMark(app.Pills()[0]), "an RDP tab has no activity mark");

        app.Resize(1100, 800);
        (int NewWidth, int NewHeight, string NewRemote) = await WaitRdpAsync((Width, Height), TimeSpan.FromSeconds(15), "resize fit");
        Assert.AreNotEqual((Width, Height), (NewWidth, NewHeight), "a resize changes the remote size");
        Assert.AreEqual($"{NewWidth}x{NewHeight}", NewRemote, "the remote desktop follows the resize");
        Assert.AreEqual(0, NewWidth % 2);
        Assert.AreEqual(0, NewHeight % 2);

        // The drawer opens and closes over the connected desktop: the remote
        // display keeps its size and the tab never says it is resizing.
        string rdpStatus = app.Text("StatusLine");
        Assert.IsFalse(rdpStatus.Contains("certificate not verified", StringComparison.Ordinal), "a direct RDP connection is not tunnel-warned");
        if (app.IsShown("ConfirmText") && app.Text("ConfirmText").Contains("clipboard shared", StringComparison.Ordinal))
        {
            app.ConfirmYes();
        }

        await app.ShowDrawerAsync();
        await AppDriver.PauseAsync(500); // the drawer stays open long enough to resize the desktop if it would
        await app.HideDrawerAsync();
        await AppDriver.PauseAsync(2000);
        Assert.AreEqual(rdpStatus, app.Text("StatusLine"), "the drawer did not resize the remote desktop");
        Assert.IsFalse(app.Text("StatusLine").Contains("resizing", StringComparison.Ordinal), "never resizing");

        // Closing the only, connected tab asks, then leaves a fresh tab: the
        // app stays up (PLAN.md 7).
        Assert.AreEqual(1, app.Pills().Length);
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.IsShown("EmptyNewConnection") && app.PillCount() == 0, Short, "the empty state after the last tab");
        Assert.IsFalse(app.HasExited, "the app is still up");
        Assert.IsNull(app.Dialog(), "no error dialog");
        app.Invoke("EmptyNewConnection"); await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog from the empty state"); Assert.AreEqual(string.Empty, app.Value("TargetField"), "the fresh form is empty");
    }

    /// <summary>
    /// A window resized while the tab is still connecting (here: while the
    /// certificate question is up) is fitted once the desktop is connected,
    /// instead of keeping the size the connect started with.
    /// </summary>
    [TestMethod]
    public async Task Rdp_a_resize_while_connecting_is_fitted_once_connected()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        await OpenSavedSessionAsync(app, "xrdp");
        await AppDriver.WaitAsync(() => app.Dialog() is not null, Short, "the rdp certificate dialog");
        string before = TraceText(tracePath);
        Match started = Regex.Match(before, @"connect (\d+)x(\d+)");
        Assert.IsTrue(started.Success, $"the trace records the size the connect started with:\n{before}");
        if (TraceLineCount(before, "connected") > 0)
        {
            Assert.Inconclusive($"the control connected before its certificate question, so this resize is not one made while connecting:\n{before}");
        }

        // UI Automation refuses to resize a window under a modal dialog, so
        // this resizes it the way a window manager does.
        app.ResizeWhileModal(1000, 700);
        await app.AnswerRdpCertificateAsync(Short);

        // Without the refit the status keeps the connect size, and this times out.
        (int, int) connectSize = (
            int.Parse(started.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(started.Groups[2].Value, CultureInfo.InvariantCulture));
        (int Width, int Height, string Remote) fit;
        try
        {
            fit = await WaitForRdpSizeAsync(app, connectSize, TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}; connect {connectSize} trace:\n{TraceText(tracePath)}", ex);
        }

        string trace = TraceText(tracePath);
        Note($"connect {connectSize}, fitted {fit.Width}x{fit.Height}, trace:\n{trace}");
        Assert.AreEqual($"{fit.Width}x{fit.Height}", fit.Remote, "the remote desktop has the fitted size");
        StringAssert.Contains(trace, $"resize in-place {fit.Width}x{fit.Height}", "the connected desktop was fitted in place");
        Assert.IsFalse(trace.Contains("reconnect-blocked", StringComparison.Ordinal),
            $"a resize before the logon waits for it; it is not reported blocked:\n{trace}");
    }

    /// <summary>
    /// Review Focus 5: a server that cannot resize in place either reconnects at
    /// the new size or says it blocked the resize; it never reports a size the
    /// remote desktop does not have. The hook makes xrdp take this path even
    /// though it can resize in place.
    /// </summary>
    [TestMethod]
    public async Task Rdp_a_server_that_cannot_resize_in_place_reconnects_or_says_so()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_RDP_RESIZE"] = "reconnect",
            ["SSH_RDP_TRACE"] = tracePath,
        });

        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        (int Width, int Height, string _) = await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30));

        app.Resize(1100, 800);

        // The status and rdp_size.sh must agree once the status has stopped
        // changing for 2 s: until then the reconnect may still be moving the
        // remote desktop. (5 s proved the same and cost 3 s a run.)
        string status = string.Empty;
        var watch = Stopwatch.StartNew();
        TimeSpan statusSince = TimeSpan.Zero;
        bool ended = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(45))
        {
            app.AnswerRdpCertificateIfShown();
            string now = app.Text("StatusLine");
            if (now != status)
            {
                status = now;
                statusSince = watch.Elapsed;
            }
            else if (status.StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                (status.EndsWith(" · resized by reconnecting", StringComparison.Ordinal) ||
                 status.Contains(" · resize blocked by the server", StringComparison.Ordinal)) &&
                watch.Elapsed - statusSince >= TimeSpan.FromSeconds(2))
            {
                break;
            }

            if (app.IsShown("ConnectButton"))
            {
                ended = true;
                break;
            }

            await AppDriver.PauseAsync(250);
        }

        string remote = Fixture("rdp_size.sh").Trim();
        string trace = TraceText(tracePath);
        Match size = Regex.Match(status, @"^connected · rdp · (\d+)×(\d+) @(\d+)%");
        bool reconnected = size.Success && status.EndsWith(" · resized by reconnecting", StringComparison.Ordinal);
        bool blocked = size.Success && status.Contains(" · resize blocked by the server", StringComparison.Ordinal);
        Note($"outcome: reconnected={reconnected} blocked={blocked} old={Width}x{Height} " +
            $"status='{status}' rdp_size.sh='{remote}' ended={ended} trace:\n{trace}");
        Assert.IsFalse(ended, $"the tab ended during the resize; status '{status}', trace:\n{trace}");
        Assert.IsTrue(reconnected || blocked,
            $"within 45 s the tab neither reconnected at the new size nor said the server blocked it; " +
            $"status '{status}', rdp_size.sh '{remote}', trace:\n{trace}");
        Assert.IsFalse(trace.Contains("resize in-place ", StringComparison.Ordinal),
            "the hook skips the in-place resize");

        (int NewWidth, int NewHeight) = (
            int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture));
        Assert.AreEqual($"{NewWidth}x{NewHeight}", remote, "the status never shows a size the remote desktop does not have");
        if (reconnected)
        {
            Assert.AreNotEqual((Width, Height), (NewWidth, NewHeight), "a reconnect reports the new size");
            StringAssert.Contains(trace, $"reconnect-started {NewWidth}x{NewHeight}");
        }
        else
        {
            Assert.AreEqual((Width, Height), (NewWidth, NewHeight), "a blocked resize keeps the old size");
            StringAssert.Contains(trace, "resize reconnect-blocked ");
        }

        // Closing the connected tab leaves the app up in its empty state.
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the rdp tab closed");
        Assert.IsFalse(app.HasExited, "the app is still up");
        Assert.IsNull(app.Dialog(), "no error dialog");
    }

    [TestMethod]
    public async Task Rdp_form_asks_and_an_unsaved_form_keeps_its_credential()
    {
        // A credential exists under the RDP target the form will type; an
        // unsaved form must not use it.
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        await using AppDriver app = await StartAsync();
        app.SelectCombo("ProtocolCombo", "rdp");
        Assert.AreEqual("3389", app.Value("PortField"), "the rdp port replaces ssh's default");

        // What the form shows, read once: an absent id searched the whole window
        // and its popups each time, twelve times (the 2026-12-14 slow-test findings, B).
        HashSet<string> shown = app.ShownIdsIn("ConnectDialog");
        Assert.IsFalse(shown.Contains("KeyPathField"), "rdp has no key");
        Assert.IsFalse(shown.Contains("TerminalCombo"), "rdp has no terminal type");
        Assert.IsFalse(shown.Contains("FontCombo"), "rdp has no font");
        Assert.IsFalse(shown.Contains("EnvironmentField"), "rdp has no environment");
        Assert.IsFalse(shown.Contains("EditForwardsButton"), "rdp has no forwards");
        Assert.IsFalse(shown.Contains("FormForwardsList"), "rdp has no forwards");
        Assert.IsFalse(shown.Contains("ProxyField"), "rdp has no proxy");
        Assert.IsFalse(shown.Contains("X11Field"), "rdp has no X11");
        Assert.IsFalse(shown.Contains("ForwardAgentCheck"), "rdp has no agent forwarding");
        Assert.IsFalse(shown.Contains("DelegateKerberosCheck"), "rdp has no kerberos delegation");
        Assert.IsFalse(shown.Contains("KeepAliveField"), "rdp has no keepalive");
        Assert.IsFalse(shown.Contains("CompressionCombo"), "rdp has no compression");
        Assert.IsTrue(shown.Contains("RdpClipboardCheck"), "the rdp settings are shown");
        Assert.IsTrue(shown.Contains("JumpCombo"), "an rdp session can still go through ssh");

        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "3390");
        app.SelectCombo("UserModeCombo", "ask (login as)");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "login as: enter the user name", Short, "the login as question");
        await app.WaitFocusAsync("UserField", "the user field takes the focus");

        app.SetValue("UserField", "sshtest");
        app.Invoke("ConnectButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "enter password", Short, "the password question");
        Assert.AreEqual("enter password", app.Text("MessageLine"),
            "an unsaved form asks for its password instead of using a saved credential");
        await app.WaitFocusAsync("PasswordField", "the password box takes the focus");

        // The stored credential must not reach the control: no certificate dialog.
        await AppDriver.PauseAsync((int)TimeSpan.FromSeconds(3).TotalMilliseconds);
        Assert.IsNull(app.Dialog(), "no certificate dialog for an unsaved form");

        app.SetValue("PasswordField", Password);
        Toggle(app.Get("SavePasswordCheck"));
        app.SetValue("FormName", "x-form");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "saved x-form", Short, "the saved session");

        app.Invoke("ConnectButton");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp form connection");

        Assert.AreEqual(Password, app.SavedPassword($"rdp:sshtest@{FixtureHost.Address}:3390"), "the password is under the rdp target");
        Assert.IsNull(app.SavedPassword($"sshtest@{FixtureHost.Address}:3390"), "not under the ssh target");
    }

    [TestMethod]
    public async Task Rdp_a_refused_connection_says_why()
    {
        await using AppDriver app = await StartAsync();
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
        Assert.AreNotEqual("connected", app.Text("StatusLine"));
    }

    [TestMethod]
    public async Task Rdp_settings_are_saved_from_the_form()
    {
        await using AppDriver app = await StartAsync();
        app.SelectCombo("ProtocolCombo", "rdp");
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "3390");
        app.SetValue("UserField", "sshtest");
        app.SetValue("FormName", "dc");
        if (((TogglePattern)app.Get("RdpClipboardCheck").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On)
        {
            Toggle(app.Get("RdpClipboardCheck"));
        }

        Toggle(app.Get("RdpPrintersCheck"));
        app.SelectCombo("RdpAudioCombo", "off");
        app.SelectCombo("RdpKeysCombo", "full screen only");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed after Save");

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(session => session.GetProperty("name").GetString() == "dc");
            Assert.AreEqual("rdp", row.GetProperty("protocol").GetString());
            JsonElement rdp = row.GetProperty("rdp");
            Assert.IsFalse(rdp.GetProperty("clipboard").GetBoolean());
            Assert.IsFalse(rdp.GetProperty("printers").GetBoolean());
            Assert.AreEqual("off", rdp.GetProperty("audio").GetString());
            Assert.AreEqual("fullScreen", rdp.GetProperty("keys").GetString());
        }

        await app.EditSavedAsync("dc");
        Assert.AreEqual("off", app.ComboSelection("RdpAudioCombo"), "re-selecting the session refills audio");
        Assert.AreEqual("full screen only", app.ComboSelection("RdpKeysCombo"), "and keys");
        Assert.AreEqual(ToggleState.Off,
            ((TogglePattern)app.Get("RdpClipboardCheck").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState);
    }

    [TestMethod]
    public async Task Editing_an_rdp_session_keeps_its_settings_and_moves_its_password()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "dc", "folder": "work", "host": "dc.lan", "port": 3389, "user": "bmr",
                "auth": "password", "protocol": "rdp",
                "rdp": { "clipboard": false, "drives": true, "audio": "off", "keys": "fullScreen" } },
              { "name": "pw", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", Password);
        AppDriver.SavePasswordFor(_directory, "rdp:bmr@dc.lan:3389", Password);
        await using AppDriver app = await StartAsync();

        // Edit shows the form's rdp rows with the session's own settings.
        await app.EditSavedAsync("dc");
        Assert.IsFalse(app.IsShown("KeyPathField"), "an rdp session has no key");
        Assert.IsFalse(app.IsShown("TerminalCombo"), "an rdp session has no terminal type");
        Assert.AreEqual("rdp", app.ComboSelection("ProtocolCombo"));
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "RdpClipboardCheck"));
        Assert.AreEqual(ToggleState.On, ToggleOf(app, "RdpDrivesCheck"));
        Assert.AreEqual("off", app.ComboSelection("RdpAudioCombo"));
        Assert.AreEqual("full screen only", app.ComboSelection("RdpKeysCombo"));

        // A new host keeps the rdp block and moves the saved password to the new target.
        app.SetValue("TargetField", "dc2.lan");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => File.ReadAllText(app.SessionsPath).Contains("dc2.lan", StringComparison.Ordinal), Short, "the rdp edit");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SessionsPath)))
        {
            JsonElement row = document.RootElement.GetProperty("sessions").EnumerateArray()
                .Single(session => session.GetProperty("name").GetString() == "dc");
            Assert.AreEqual("rdp", row.GetProperty("protocol").GetString());
            Assert.AreEqual("password", row.GetProperty("auth").GetString());
            Assert.AreEqual("work", row.GetProperty("folder").GetString());
            JsonElement rdp = row.GetProperty("rdp");
            Assert.IsFalse(rdp.GetProperty("clipboard").GetBoolean());
            Assert.IsTrue(rdp.GetProperty("drives").GetBoolean());
            Assert.AreEqual("off", rdp.GetProperty("audio").GetString());
            Assert.AreEqual("fullScreen", rdp.GetProperty("keys").GetString());
        }

        await AppDriver.WaitAsync(() => app.SavedPassword("rdp:bmr@dc2.lan:3389") is not null, Short, "the moved rdp password");
        // The app writes the new target, then forgets the old one: wait for both.
        try
        {
            await AppDriver.WaitAsync(() => app.SavedPassword("rdp:bmr@dc.lan:3389") is null, Short, "the old target is forgotten");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{ex.Message}; message={app.Text("MessageLine")}; credentials:\n{TraceTail(app.TracePath(".credentials.txt"), 10)}",
                ex);
        }

        // A new port takes the SSH session's saved password along; it connects without asking.
        await app.EditSavedAsync("pw");
        app.SetValue("PortField", "2223");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2223") is not null, Short, "the moved password");
        try
        {
            await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2222") is null, Short, "the old target is forgotten");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{ex.Message}; message={app.Text("MessageLine")}; credentials:\n{TraceTail(app.TracePath(".credentials.txt"), 10)}",
                ex);
        }
        await app.OpenSavedAsync("pw");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connects with the moved password");

        // Switching to key auth forgets it.
        await app.EditSavedAsync("pw");
        app.SelectAuth("key");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.SavedPassword($"sshtest@{FixtureHost.Address}:2223") is null, Short, "the forgotten password");

        // A new session takes rdp's default port only from ssh's default.
        await app.ShowDrawerAsync();
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session closes the drawer");
        Assert.AreEqual(SessionView.SshUserHint, app.Get("UserField").Current.HelpText, "an ssh user's forms in the tooltip");
        app.SelectCombo("ProtocolCombo", "rdp");
        Assert.AreEqual("3389", app.Value("PortField"));
        Assert.AreEqual(SessionView.RdpUserHint, app.Get("UserField").Current.HelpText, "an rdp user's forms in the tooltip");
        app.SetValue("PortField", "3390");
        app.SelectCombo("ProtocolCombo", "ssh");
        Assert.AreEqual("3390", app.Value("PortField"), "a typed port is not a default");
        Assert.AreEqual(SessionView.SshUserHint, app.Get("UserField").Current.HelpText, "back to the ssh tooltip");
        app.SelectAuth("key");
        Assert.IsTrue(app.IsShown("KeyPathField"), "ssh has its key row back");
        Assert.IsTrue(app.IsShown("TerminalCombo"), "and its terminal row");
    }

    [TestMethod]
    public async Task An_rdp_startup_session_connects_in_its_own_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "boot", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "startup": true, "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);

        await using AppDriver app = await StartAsync();
        // The startup tab may still be being added when the first screen is up
        // (vetting L-21: a wait, not a single read).
        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "one startup tab");
        await app.AnswerRdpCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the startup rdp tab");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("clipboard shared", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the clipboard is shared");

        // The default test profile has already noticed the clipboard.
        await AppDriver.PauseAsync(2000);
        Assert.IsFalse(app.IsShown("ConfirmText"), "the default test profile has already noticed the clipboard");
    }

    [TestMethod]
    public async Task An_rdp_domain_user_uses_its_saved_password()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp-domain", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "WORKGROUP\\sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $@"rdp:WORKGROUP\sshtest@{FixtureHost.Address}:3390", Password);

        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp-domain");

        // The control starts only after the app has a password, so its
        // certificate dialog proves the domain user's saved password was found.
        await AppDriver.WaitAsync(
            () => app.Dialog() is not null ||
            app.Text("MessageLine") == "enter password" ||
            app.Text("StatusLine") == "enter password",
            Short,
            "the rdp certificate dialog without the password question");
        Assert.IsFalse(
            app.Text("MessageLine") == "enter password" || app.Text("StatusLine") == "enter password",
            "a domain user's saved password is found");
        await app.AnswerRdpCertificateAsync(Short);

        var watch = Stopwatch.StartNew();
        bool connected = false;
        bool ended = false;
        string status = string.Empty;
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            app.AnswerRdpCertificateIfShown();
            status = app.Text("StatusLine");
            string message = app.Text("MessageLine");
            string pill = AppDriver.PillText(app.Pills()[0]);
            if (status.StartsWith("connected · rdp · ", StringComparison.Ordinal))
            {
                connected = true;
                break;
            }

            if (app.IsShown("ConnectButton") && message.Length > 0 &&
                (pill.EndsWith("failed", StringComparison.Ordinal) || pill.EndsWith("closed", StringComparison.Ordinal)))
            {
                ended = true;
                break;
            }

            await AppDriver.PauseAsync(200);
        }

        Note($"domain user: connected={connected} ended={ended} status='{status}' " +
             $"message='{app.Text("MessageLine")}'");
        Assert.IsTrue(connected || ended,
            $"within 30 s the domain session neither connected nor ended; status '{status}', " +
            $"message '{app.Text("MessageLine")}'");
    }

    [TestMethod]
    public async Task An_rdp_domain_startup_session_connects_without_asking()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp-domain", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "WORKGROUP\\sshtest",
                "auth": "password", "protocol": "rdp", "startup": true, "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $@"rdp:WORKGROUP\sshtest@{FixtureHost.Address}:3390", Password);

        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(
            () => app.Dialog() is not null ||
            app.Text("MessageLine") == "enter password" ||
            app.Text("StatusLine") == "enter password",
            TimeSpan.FromSeconds(30),
            "the startup session's certificate dialog");
        Assert.IsFalse(
            app.Text("MessageLine") == "enter password" || app.Text("StatusLine") == "enter password",
            "the startup domain session found its saved password");
        await app.AnswerRdpCertificateAsync(Short);

        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) ||
                  (app.IsShown("ConnectButton") && app.Text("MessageLine").Length > 0),
            TimeSpan.FromSeconds(30),
            "the startup session to connect or end");
        Note($"domain startup: status='{app.Text("StatusLine")}' message='{app.Text("MessageLine")}'");
    }

    [TestMethod]
    public async Task Duplicate_tab_of_an_rdp_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);

        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the original rdp tab");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Duplicate Tab", Short));
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
        // A copy asks for its RDP password in the dialog (PLAN.md 3.13);
        // Escape ends the copy's login like Cancel, and Edit Session… opens
        // the form, which holds the copied settings.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the duplicate's rdp login dialog");
        await app.WaitFocusAsync("RdpLoginPassword", "the duplicate's password box has the focus");
        StringAssert.Contains(app.Text("RdpLoginTarget"), FixtureHost.Address);
        Note(app.FocusDiagnosis());
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "Escape ends the copy's login with Reconnect");
        StringAssert.Contains(app.Text("StatusLine"), "login cancelled", "Escape ends the login as Cancel does");
        Assert.IsNull(app.Find("RdpLoginDialog"), "the dialog is gone after Escape");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("TargetField"), Short, "the form after Edit Session");
        Assert.AreEqual(FixtureHost.Address, app.Value("TargetField"));
        Assert.AreEqual("3390", app.Value("PortField"));
        Assert.AreEqual("sshtest", app.Value("UserField"));
        Assert.AreEqual("rdp", app.ComboSelection("ProtocolCombo"));
    }

    /// <summary>
    /// The user's case (2026-12-03): the jump host logs in but will not open
    /// the way on (a Synology with AllowTcpForwarding off said "administratively
    /// prohibited"). The RDP control only sees its connection close and says
    /// "can't connect to the remote computer"; the tab says what the jump host
    /// said instead. Here the jump host refuses because nothing listens on the
    /// target port it is asked for (reason "connect failed"); the path that
    /// reports it is the same.
    /// </summary>
    [TestMethod]
    public async Task An_rdp_tab_says_why_its_jump_host_refused_the_tunnel()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "nowhere", "folder": "", "host": "127.0.0.1", "port": 1, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:1", Password);

        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "nowhere");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("disconnected · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(60),
            "the rdp tab ends");
        StringAssert.StartsWith(
            app.Text("StatusLine"),
            "disconnected · jump host modern refused the tunnel to [127.0.0.1]:1: connect failed",
            "the jump host's own reason, not the control's generic message");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Rdp_through_an_ssh_session()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);

        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp-tunnel");
        string question = await app.WaitConfirmAsync("the first-use question");
        StringAssert.StartsWith(question, "xrdp-tunnel: first connection to 127.0.0.1:3390 through modern · certificate SHA256:");
        StringAssert.EndsWith(question, " · trust it?");
        await app.WaitFocusAsync("ConfirmCancelButton", "Cancel is the default");
        app.ConfirmYes();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via modern (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tunnel connection");

        Assert.IsFalse(app.Text("StatusLine").Contains("certificate not verified", StringComparison.Ordinal), "a pinned certificate is verified");
        Assert.IsNull(app.Dialog(), "no warning from Windows");
        string pinsPath = Path.Combine(_directory, "rdp_known_hosts");
        string[] pins = File.ReadAllLines(pinsPath);
        Assert.AreEqual(1, pins.Length, "one pin");
        StringAssert.StartsWith(pins[0], $"[127.0.0.1]:3390 via [{FixtureHost.Address}]:2222 SHA256:");
        Match match = Regex.Match(app.Text("StatusLine"), @" · via modern \(:(\d+)\)");
        Assert.IsTrue(match.Success, app.Text("StatusLine"));
        int tunnelPort = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(IsPortOpen(tunnelPort), "the tunnel is listening while the tab is open");

        // Closing the rdp tab closes its tunnel; the empty state keeps the app up.
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the rdp tab closed");
        for (int i = 0; i < 50 && IsPortOpen(tunnelPort); i++)
        {
            await AppDriver.PauseAsync(100);
        }

        Assert.IsFalse(IsPortOpen(tunnelPort), "closing the tab closes the tunnel");
        Assert.IsFalse(app.HasExited);

        string pinned = pins[0];
        File.WriteAllText(pinsPath, Regex.Replace(pinned, @"SHA256:\S+ ", "SHA256:" + new string('A', 43) + " ") + "\n");
        await OpenSavedSessionAsync(app, "xrdp-tunnel");
        string changed = await app.WaitConfirmAsync("the changed-certificate question");
        StringAssert.StartsWith(changed, "xrdp-tunnel: the certificate of 127.0.0.1:3390 through modern changed · stored SHA256:AAAA");
        StringAssert.EndsWith(changed, " · replace the stored certificate?");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => app.Text("StatusLine") == "disconnected · certificate changed · not connecting", Short, "Cancel does not connect");
        Assert.IsNull(app.Dialog(), "nothing was handed to the control");
        app.Invoke("StatusReconnect");
        await app.WaitConfirmAsync("the question again");
        app.ConfirmYes();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "Replace connects");
        Assert.AreEqual(pinned, File.ReadAllLines(pinsPath).Single(), "the real certificate is pinned again, in the same line");
    }

    [TestMethod]
    public async Task An_rdp_tab_asks_its_jump_hosts_passphrase_in_its_dialog()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = new object[]
            {
                new
                {
                    name = "hop", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest",
                    auth = "key", keyPath = Out("client_ed25519_enc"), terminal = "xterm-256color",
                },
                new
                {
                    name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest",
                    auth = "password", protocol = "rdp", jump = "hop", rdp = new { },
                },
            },
        }));
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), TimeSpan.FromSeconds(30), "the jump host's passphrase dialog");

        // Cancel ends the RDP tab; Reconnect asks its passphrase again.
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("disconnected · login cancelled", StringComparison.Ordinal),
            Short,
            "the cancelled login");
        Assert.IsFalse(app.IsShown("RdpLoginDialog"), "the dialog is gone");
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), TimeSpan.FromSeconds(30), "Reconnect asks the passphrase again");

        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop");
        Assert.AreEqual("the key ssh-fixture is encrypted", app.Text("RdpLoginMessage"), "the page says what it wants");
        Assert.AreEqual("passphrase", app.Get("RdpLoginPassword").Current.Name, "the box says passphrase");
        Assert.IsFalse(app.IsShown("RdpLoginSave"), "a jump passphrase is not saved from here");
        await app.WaitFocusAsync("RdpLoginPassword", "the passphrase box has the focus");
        Rect label = app.Get("RdpLoginPasswordLabel").Current.BoundingRectangle;
        Rect box = app.Get("RdpLoginPassword").Current.BoundingRectangle;
        Assert.IsTrue(label.Right <= box.Left, $"the passphrase label ends left of the box: {label} vs {box}");

        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(() => app.Text("RdpLoginMessage") == "enter the passphrase", Short, "the empty passphrase");
        app.SetValue("RdpLoginPassword", "wrong-passphrase");
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.Text("RdpLoginMessage") == "wrong passphrase for the key ssh-fixture",
            TimeSpan.FromSeconds(30),
            "the wrong passphrase");
        app.SetValue("RdpLoginPassword", "fixture-passphrase");
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via hop (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the jump");
    }

    [TestMethod]
    public async Task An_rdp_tab_asks_its_jump_host_before_itself()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = new object[]
            {
                new { name = "hop", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", terminal = "xterm-256color" },
                new { name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest", auth = "password", protocol = "rdp", jump = "hop", rdp = new { } },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the first login dialog");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop", "the jump host first");
        Assert.IsFalse(app.IsShown("RdpLoginSave"), "a jump password is not saved from here");
        await app.WaitFocusAsync("RdpLoginPassword", "the jump password box has the focus");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.IsShown("RdpLoginDialog") && !app.Text("RdpLoginTarget").Contains("jump host", StringComparison.Ordinal),
            Short,
            "then the target");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via hop (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the jump");
        Assert.AreEqual(1, app.SshConnects(2222), "one tunnel");
    }

    [TestMethod]
    public async Task An_rdp_tab_asks_every_hop_of_its_jump_chain()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = new object[]
            {
                new { name = "outer", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", terminal = "xterm-256color" },
                new { name = "mid", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", jump = "outer" },
                new { name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest", auth = "password", protocol = "rdp", jump = "mid", rdp = new { } },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the first login dialog");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host outer", "the nearest hop asks first");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.IsShown("RdpLoginDialog") && !app.Text("RdpLoginTarget").Contains("jump host", StringComparison.Ordinal),
            Short,
            "then the target");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via mid (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the chain");
        Assert.AreEqual(2, app.SshConnects(2222), "one connection per hop");
    }

    [TestMethod]
    public async Task Cancelling_the_target_login_closes_the_jump_tunnel()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine(2222));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            sessions = new object[]
            {
                new { name = "hop", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", terminal = "xterm-256color" },
                new { name = "xrdp-tunnel", folder = "", host = "127.0.0.1", port = 3390, user = "sshtest", auth = "password", protocol = "rdp", jump = "hop", rdp = new { } },
            },
        }));
        int logOffset = FixtureHost.ReadLog("modern.log").Length;

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the jump host's login");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await AppDriver.WaitAsync(
            () => app.IsShown("RdpLoginDialog") && !app.Text("RdpLoginTarget").Contains("jump host", StringComparison.Ordinal),
            Short,
            "the target's login");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("disconnected · login cancelled", StringComparison.Ordinal),
            Short,
            "the cancelled login");
        await AppDriver.WaitAsync(
            () => FixtureHost.ReadLog("modern.log")[logOffset..].Contains("Disconnected from", StringComparison.Ordinal),
            Short,
            "the jump tunnel ends");
    }
    /// <summary>
    /// The user's case (2026-12-03): an RDP session through a jump host,
    /// connected from its own connection form. The form stays open while the
    /// tab connects, so the jump host's key page and password page must not
    /// wait for it to close (they did, and the tab hung at <c>asks</c>): the
    /// form steps aside for each page and the tab connects.
    /// </summary>
    [TestMethod]
    public async Task An_rdp_tab_connected_from_its_form_asks_its_jump_host_over_it()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Empty); // the jump host is unknown
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "hop", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "hop", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);

        await using AppDriver app = await StartAsync();
        await app.EditSavedAsync("xrdp-tunnel");
        await AppDriver.WaitAsync(() => app.IsShown("ConnectButton"), Short, "the session's form");
        app.Invoke("ConnectButton");

        // The jump host's key is unknown: its page opens over the form.
        try
        {
            await AppDriver.WaitAsync(() => app.IsShown("RdpHostKeyDialog"), Short, "the jump host's key page over the form");
        }
        catch (TimeoutException ex)
        {
            // What the tab was doing instead, so a hang says where it waits.
            AutomationElement? box = app.Dialog();
            throw new TimeoutException(
                $"{ex.Message}; status '{app.Text("StatusLine")}', message '{app.Text("MessageLine")}', " +
                $"pill '{app.Pills().FirstOrDefault()?.Current.ItemStatus}', form shown {app.IsShown("ConnectButton")}, " +
                $"login page {app.IsShown("RdpLoginDialog")}, system box '{(box is null ? string.Empty : AppDriver.DialogText(box))}'",
                ex);
        }
        StringAssert.Contains(app.Text("RdpHostKeyText"), $"The authenticity of host '[{FixtureHost.Address}]:2222' can't be established.");
        app.Invoke("RdpHostKeyAccept");

        // Then the jump host's password, also over the form.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the jump host's password page over the form");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host hop");
        await app.WaitFocusAsync("RdpLoginPassword", "the jump password box has the focus");
        app.SetValue("RdpLoginPassword", Password);
        app.Invoke("RdpLoginConnect");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via hop (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tab through the jump, connected from its form");
        Assert.AreEqual(1, File.ReadAllLines(app.KnownHostsPath).Count(line => line.Contains(":2222", StringComparison.Ordinal)), "the accepted jump key is kept");
    }

    [TestMethod]
    public async Task Closing_an_rdp_tab_while_its_tunnel_opens_leaves_nothing_behind()
    {
        await using var relay = new TcpRelay(2222, holdUpstream: true);
        SeedSlowTunnelSessions(relay);

        await using AppDriver app = await StartAsync();
        await OpenSlowTunnelAsync(app);

        // The tab says what it is doing, and Connect is spent, before the jump
        // host has finished connecting.
        await AppDriver.WaitAsync(() => relay.Accepted == 1, TimeSpan.FromSeconds(5), "the jump host connection");
        string status = app.Text("StatusLine");
        bool enabled = app.Find("ConnectButton") is { Current.IsEnabled: true };
        Note($"opening: accepted={relay.Accepted} status='{status}' connectEnabled={enabled}");
        Assert.IsFalse(enabled, "Connect is disabled while the tunnel opens");
        Assert.IsNull(app.Find("ConnectDialog"), "no dialog opens while the tunnel opens");
        Assert.IsFalse(app.IsShown("StatusReconnect"), "no Reconnect while connecting");
        Assert.IsFalse(app.IsShown("StatusEditSession"), "no Edit Session while connecting");
        StringAssert.StartsWith(status, "connecting to 127.0.0.1 via slow");

        // One Connect click opens one tunnel while it is still opening.
        await AppDriver.PauseAsync((int)TimeSpan.FromSeconds(1).TotalMilliseconds);
        Assert.AreEqual(1, relay.Accepted, "the same click cannot start a second tunnel");

        // The other tab keeps the app up. The connecting tab may not ask.
        string rdpTitle = app.PillTitle(0);
        await app.ClosePillAsync(0);
        if (app.IsShown("ConfirmCancelButton"))
        {
            Assert.AreEqual($"close {rdpTitle}?", await app.WaitConfirmAsync());
            app.ConfirmYes();
        }

        await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the rdp tab to close");
        relay.Release();
        await AppDriver.WaitAsync(() => relay.Open == 0, TimeSpan.FromSeconds(10), "the app to close its jump connection");
        Assert.IsNull(app.Dialog(), "no dialog after the tab closed");
        Assert.IsFalse(app.HasExited, "the app is still up");
    }

    [TestMethod]
    public async Task Closing_the_app_while_an_rdp_tunnel_opens_exits_cleanly()
    {
        await using var relay = new TcpRelay(2222, holdUpstream: true);
        SeedSlowTunnelSessions(relay);

        await using AppDriver app = await StartAsync();
        await OpenSlowTunnelAsync(app);
        await AppDriver.WaitAsync(() => relay.Accepted == 1, TimeSpan.FromSeconds(5), "the jump host connection");

        // Closing a window with no connected tab does not ask; confirm if it does.
        app.Close();
        await AppDriver.WaitAsync(
            () => app.HasExited || app.IsShown("ConfirmCancelButton"),
            Short,
            "the window to close or ask");
        if (!app.HasExited)
        {
            _ = await app.WaitConfirmAsync();
            app.ConfirmYes();
        }

        relay.Release();
        await AppDriver.WaitAsync(() => app.HasExited, TimeSpan.FromSeconds(10), "the app to exit");
        await AppDriver.WaitAsync(() => relay.Open == 0, TimeSpan.FromSeconds(10), "the app to close its jump connection");
    }

    /// <summary>
    /// Task 5's slow jump host: the relay holds sshd's banner, so the tunnel
    /// cannot finish until <see cref="TcpRelay.Release"/>.
    /// </summary>
    private void SeedSlowTunnelSessions(TcpRelay relay)
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        string hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ')[..2] is [string type, string blob]
            ? $"[127.0.0.1]:{relay.Port} {type} {blob}\n"
            : throw new InvalidOperationException("the fixture host key is not a public key line");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), hostKey);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "slow", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-slow", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "slow", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);
    }

    /// <summary>A second tab keeps the app up; the first opens xrdp-slow through the held tunnel.</summary>
    private static async Task OpenSlowTunnelAsync(AppDriver app)
    {
        int before = app.PillCount();
        await OpenSavedSessionAsync(app, "xrdp-slow");
        await AppDriver.WaitAsync(() => app.Pills().Length == before + 1, Short, "the slow tunnel tab");
    }

    [TestMethod]
    public async Task Rdp_a_dropped_connection_never_hangs_on_reconnecting()
    {
        await using var relay = new TcpRelay(3390);
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "127.0.0.1", "port": {{relay.Port}}, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@127.0.0.1:{relay.Port}", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp connection");

        // Leg A: the control either recovers or gives up; it must never sit on
        // "reconnecting" with the tab still there.
        relay.Drop();
        var legA = Stopwatch.StartNew();
        bool cameBack = false;
        bool ended = false;
        string status = string.Empty;
        while (legA.Elapsed < TimeSpan.FromSeconds(90))
        {
            app.AnswerRdpCertificateIfShown();
            status = app.Text("StatusLine");
            string legATrace = TraceText(tracePath);
            string message = app.Text("MessageLine");
            string pill = AppDriver.PillText(app.Pills()[0]);
            if (status.StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                (TraceLineCount(legATrace, "auto-reconnected") > 0 || TraceLineCount(legATrace, "login-complete") >= 2))
            {
                cameBack = true;
                break;
            }

            if (app.IsShown("StatusReconnect") &&
                status.StartsWith("disconnected · ", StringComparison.Ordinal) &&
                pill.EndsWith("failed", StringComparison.Ordinal))
            {
                ended = true;
                break;
            }

            await AppDriver.PauseAsync(250);
        }

        string trace = TraceText(tracePath);
        Note($"leg A: cameBack={cameBack} ended={ended} status='{status}' trace:\n{trace}");
        Assert.IsFalse(status.StartsWith("reconnecting", StringComparison.Ordinal),
            $"the tab was still on 'reconnecting' after 90 s; status '{status}', trace:\n{trace}");
        Assert.IsTrue(cameBack || ended,
            $"within 90 s the tab neither came back nor ended; status '{status}', " +
            $"message '{app.Text("MessageLine")}', trace:\n{trace}");

        // Leg B only against a server that offers the control's auto-reconnect.
        if (!cameBack || !trace.Contains("can-auto-reconnect true", StringComparison.Ordinal))
        {
            Note("xrdp did not auto-reconnect; the give-up path is covered by RdpLifecycleTests and the manual Windows check");
            return;
        }

        relay.StopListening();
        relay.Drop();
        bool sawReconnecting = false;
        bool endedFailed = false;
        string legBStatus = string.Empty;
        var legB = Stopwatch.StartNew();
        while (legB.Elapsed < TimeSpan.FromMinutes(5))
        {
            app.AnswerRdpCertificateIfShown();
            legBStatus = app.Text("StatusLine");
            string message = app.Text("MessageLine");
            string pill = AppDriver.PillText(app.Pills()[0]);
            if (legBStatus.StartsWith("reconnecting · attempt ", StringComparison.Ordinal))
            {
                sawReconnecting = true;
            }

            if (app.IsShown("ConnectButton") && message.Length > 0 && pill.EndsWith("failed", StringComparison.Ordinal))
            {
                endedFailed = true;
                break;
            }

            await AppDriver.PauseAsync(250);
        }

        string legBTrace = TraceText(tracePath);
        Note($"leg B: sawReconnecting={sawReconnecting} endedFailed={endedFailed} status='{legBStatus}' trace:\n{legBTrace}");
        Assert.IsTrue(sawReconnecting,
            $"the status never passed through 'reconnecting · attempt '; trace:\n{legBTrace}");
        Assert.IsTrue(endedFailed,
            $"the tab did not end with a failed pill within 5 min; status '{legBStatus}', trace:\n{legBTrace}");
        Assert.IsFalse(legBStatus.StartsWith("reconnecting", StringComparison.Ordinal),
            $"the tab was still on 'reconnecting' at the deadline; trace:\n{legBTrace}");
        int lastReconnecting = legBTrace.LastIndexOf("auto-reconnecting ", StringComparison.Ordinal);
        int lastDisconnected = legBTrace.LastIndexOf("disconnected reason=", StringComparison.Ordinal);
        Assert.IsTrue(lastReconnecting >= 0 && lastDisconnected > lastReconnecting,
            $"the last auto-reconnecting line must come before the last disconnected one; trace:\n{legBTrace}");
        Assert.IsFalse(app.HasExited, "the app is still up");
    }

    [TestMethod]
    public async Task Rdp_a_remote_log_off_closes_the_tab_quietly()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        await OpenSavedSessionAsync(app, "xrdp");
        await app.AnswerRdpCertificateAsync(Short);
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp connection");

        // rdp_size.sh proves xrdp's X display is up, not that the .xsession's
        // xterm has launched: killing the xterm before it exists is a no-op and
        // the tab would stay connected. Retry the log-off inside the wait loop,
        // so an xterm that appears a moment later still ends the session.
        string beforeLogOff = (await WaitForRdpSizeAsync(app, null, TimeSpan.FromSeconds(30))).Remote;
        Note($"rdp_size.sh before the log-off: {beforeLogOff}");
        var watch = Stopwatch.StartNew();
        string status = string.Empty;
        string message = string.Empty;
        string pill = string.Empty;
        TimeSpan nextLogOff = TimeSpan.Zero;
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            app.AnswerRdpCertificateIfShown();
            status = app.Text("StatusLine");
            message = app.Text("MessageLine");
            pill = AppDriver.PillText(app.Pills()[0]);
            if (app.IsShown("StatusReconnect") &&
                status.StartsWith("disconnected · ", StringComparison.Ordinal) &&
                pill.EndsWith("closed", StringComparison.Ordinal))
            {
                break;
            }

            if (watch.Elapsed >= nextLogOff)
            {
                Note($"rdp_end.sh at {watch.Elapsed.TotalSeconds:0.0}s: {Fixture("rdp_end.sh").Trim()}");
                nextLogOff = watch.Elapsed + TimeSpan.FromSeconds(2);
            }

            await AppDriver.PauseAsync(200);
        }

        string trace = TraceText(tracePath);
        Note($"log-off: status='{status}' message='{message}' pill='{pill}' trace:\n{trace}");
        int reason = LastDisconnectReason(trace);
        CollectionAssert.Contains(NormalRdpEndReasons, reason,
            $"a log-off must end with reason 1, 2 or 3; trace:\n{trace}");
        Assert.IsTrue(app.IsShown("StatusReconnect"), $"the ended tab's links are back; trace:\n{trace}");
        Assert.IsTrue(pill.EndsWith("closed", StringComparison.Ordinal),
            $"a log-off is a quiet close, not a failure; pill '{pill}', trace:\n{trace}");
        Assert.IsTrue(
            status.StartsWith("disconnected · ", StringComparison.Ordinal) &&
            status.Length > "disconnected · ".Length,
            $"the status says disconnected and why; status '{status}', trace:\n{trace}");
    }

    [TestMethod]
    public async Task Rdp_a_dropped_tunnel_ends_the_tab_and_closes_its_port()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "keys"));
        File.Copy(Out("client_ed25519"), Path.Combine(_directory, "keys", "id_ed25519"));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);
        string tracePath = Path.Combine(_directory, "rdp-trace.txt");
        string LastLevel() => TraceText(tracePath)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Last(line => line.Contains("authentication level", StringComparison.Ordinal));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_RDP_TRACE"] = tracePath });

        int logOffset = FixtureHost.ReadLog("modern.log").Length;
        await OpenSavedSessionAsync(app, "xrdp-tunnel");
        await app.TrustTunnelCertificateAsync(TimeSpan.FromSeconds(30));
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected · rdp · ", StringComparison.Ordinal) &&
                  app.Text("StatusLine").Contains(" · via modern (:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "the rdp tunnel connection");
        StringAssert.EndsWith(LastLevel(), "authentication level 0", "the pinned tunnel connection skips Windows' check");
        Assert.IsFalse(app.Text("StatusLine").Contains("certificate not verified", StringComparison.Ordinal), "a pinned certificate is verified");
        Match match = Regex.Match(app.Text("StatusLine"), @" · via modern \(:(\d+)\)");
        Assert.IsTrue(match.Success, app.Text("StatusLine"));
        int tunnelPort = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(IsPortOpen(tunnelPort), "the tunnel is listening while the tab is open");

        int disconnectsBefore = Regex.Count(TraceText(tracePath), @"disconnected reason=");

        // The kill names this app's own connection: the local port of the
        // app's one connection to the jump host, from Windows' TCP table for
        // the app's process, never the log's newest login, which can be
        // another process's (vetting K-1/L-16/V12-5). The fixture must have
        // logged that same port in, or something between would make the
        // kill miss.
        int[] ownPorts = app.LocalPortsTo(2222);
        Assert.AreEqual(1, ownPorts.Length, $"the app has one connection to the jump host: [{string.Join(", ", ownPorts)}]");
        int clientPort = ownPorts[0];
        await AppDriver.WaitAsync(
            () => Regex.IsMatch(FixtureHost.ReadLog("modern.log")[logOffset..], $@"Accepted publickey for sshtest from \S+ port {clientPort} ssh2"),
            Short,
            $"the fixture's log of the app's connection from port {clientPort}");
        string killed = Fixture("ssh_kill.sh", clientPort.ToString(CultureInfo.InvariantCulture)).Trim();
        Note($"ssh_kill.sh {clientPort}: {killed}");
        StringAssert.Contains(killed, "killed ", "the kill found the app's own connection");
        var watch = Stopwatch.StartNew();
        string status = string.Empty;
        string message = string.Empty;
        string pill = string.Empty;
        bool portClosed = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            app.AnswerRdpCertificateIfShown();
            status = app.Text("StatusLine");
            message = app.Text("MessageLine");
            pill = AppDriver.PillText(app.Pills()[0]);
            portClosed = !IsPortOpen(tunnelPort);

            // The ended state the asserts below check. It used to wait for text
            // in the message line and for a Connect button, which a tab opened
            // from the drawer never has, so the loop always ran its full 20 s
            // (the 2026-12-14 slow-test findings, B).
            if (portClosed && pill.EndsWith("failed", StringComparison.Ordinal) && app.IsShown("StatusReconnect"))
            {
                // A window for a second report of the same dead tunnel, which
                // the disconnect count below must not see.
                await AppDriver.PauseAsync(2000);
                status = app.Text("StatusLine");
                message = app.Text("MessageLine");
                pill = AppDriver.PillText(app.Pills()[0]);
                break;
            }

            await AppDriver.PauseAsync(250);
        }

        string trace = TraceText(tracePath);
        int disconnects = Regex.Count(trace, @"disconnected reason=") - disconnectsBefore;
        Note($"tunnel drop after {watch.Elapsed.TotalSeconds:0.0} s: status='{status}' message='{message}' pill='{pill}' portOpen={!portClosed} disconnected={disconnects} trace:\n{trace}");
        Assert.IsFalse(status.StartsWith("reconnecting", StringComparison.Ordinal),
            $"the tab was still on 'reconnecting' at the deadline; trace:\n{trace}");
        Assert.IsTrue(portClosed, $"the tunnel port {tunnelPort} is closed after the tab ended; trace:\n{trace}");
        Assert.IsTrue(app.IsShown("StatusReconnect"), $"the ended tab links are back; trace:\n{trace}");
        Assert.IsTrue(pill.EndsWith("failed", StringComparison.Ordinal),
            $"the drop is a failure; pill '{pill}', trace:\n{trace}");
        StringAssert.Contains(status, "jump host modern: ", "the jump is named in the status");
        Assert.IsTrue(disconnects <= 1, $"the control reports the dead tunnel at most once; trace:\n{trace}");
        Assert.IsFalse(app.HasExited, "the app is still up");
        Assert.IsTrue(app.IsShown("RdpEndedCard"), "the ended rdp tab shows its card");
        StringAssert.Contains(app.Text("RdpEndedText"), "jump host modern: ", "the card says why");
        Assert.IsFalse(app.IsShown("RdpEndedCause"), "a tab through a jump host runs no port check");
        app.Invoke("RdpEndedEdit");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && !app.IsShown("RdpEndedCard"), Short, "Edit session opens the form and the card goes");

        // The same tab, now direct: the form opened on the ended session is
        // pointed at the fixture and its jump cleared, then Connect. (Open
        // would not carry the pinned field: it adds a tab and removes the
        // ended one. The form connects in place, which is the path the vet's
        // finding describes.)
        // An rdp session's form opens with its advanced options shown (the jump
        // host is there), so nothing is clicked: AdvancedButton would hide them.
        await AppDriver.WaitAsync(() => app.IsShown("JumpCombo"), Short, "an rdp session's form shows its jump host");

        app.SelectCombo("JumpCombo", "none");
        app.SetValue("TargetField", FixtureHost.Address);
        app.SetValue("PortField", "3390");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        await ConnectedRdpAsync(app);
        Assert.AreEqual(1, app.Pills().Length, "it stayed in the same tab");
        StringAssert.EndsWith(LastLevel(), "authentication level 2", "a direct connection in the same tab keeps Windows' check");
    }

    /// <summary>Opens a saved session the user's way: the drawer, the row menu, Open.</summary>
    private static Task OpenSavedSessionAsync(AppDriver app, string name) => app.OpenSavedAsync(name);

    private static int OldestNumber(string text)
    {
        foreach (string line in text.Split('\n'))
        {
            if (int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            {
                return value;
            }
        }

        return -1;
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

    /// <summary>A trace file's text; shares the file with the app, which may be appending to it.</summary>
    private static string TraceText(string path)
    {
        if (!File.Exists(path))
        {
            return "(no trace file)";
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The last <paramref name="lines"/> trace lines, optionally only those holding a fragment.</summary>
    /// <remarks>Only for failure messages: a file it cannot read becomes a note, so the real failure still shows.</remarks>
    private static string TraceTail(string path, int lines, string? fragment = null)
    {
        string text;
        try
        {
            text = TraceText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"(trace not readable: {exception.Message})";
        }

        if (text == "(no trace file)")
        {
            return text;
        }

        string[] rows = text
            .Split('\n')
            .Select(row => row.TrimEnd('\r'))
            .Where(row => row.Length > 0 && (fragment is null || row.Contains(fragment, StringComparison.Ordinal)))
            .ToArray();
        return rows.Length == 0 ? "(no matching lines)" : string.Join('\n', rows.TakeLast(lines));
    }

    private static int TraceCount(string path, string fragment) => TraceText(path)
        .Split('\n')
        .Count(line => line.Contains(fragment, StringComparison.Ordinal));

    private static string LastTraceLine(string path, string fragment) => TraceText(path)
        .Split('\n')
        .LastOrDefault(line => line.Contains(fragment, StringComparison.Ordinal)) ?? string.Empty;

    private static int TraceLineCount(string trace, string line) => trace
        .Split('\n')
        .Count(row => row.TrimEnd('\r').EndsWith(" " + line, StringComparison.Ordinal));

    /// <summary>
    /// How many lines of a trace file hold <paramref name="fragment"/>; the file
    /// shares read with its open writer (see <see cref="TraceText"/>).
    /// </summary>
    private static int CountTraceLines(string path, string fragment) => TraceText(path)
        .Split('\n')
        .Count(line => line.Contains(fragment, StringComparison.Ordinal));

    private static int LastDisconnectReason(string trace)
    {
        MatchCollection matches = Regex.Matches(trace, @"disconnected reason=(\d+)");
        return matches.Count == 0
            ? -1
            : int.Parse(matches[matches.Count - 1].Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [TestMethod]
    public async Task An_rdp_jump_must_be_an_ssh_session()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "modern", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "terminal": "xterm-256color" },
              { "name": "xrdp-tunnel", "folder": "", "host": "127.0.0.1", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "jump": "modern", "rdp": {} },
              { "name": "other", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, "rdp:sshtest@127.0.0.1:3390", Password);

        await using AppDriver app = await StartAsync();
        await OpenSavedSessionAsync(app, "xrdp-tunnel");

        // A password jump asks in the dialog; Cancel ends the login.
        await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), Short, "the jump host's dialog");
        StringAssert.Contains(app.Text("RdpLoginTarget"), "jump host modern");
        app.Invoke("RdpLoginCancel");
        await AppDriver.WaitAsync(() => app.IsShown("StatusReconnect"), Short, "the cancelled login");
        StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · login cancelled");
        await app.EditSessionAsync();

        // A jump that is not an SSH session is refused before any connect.
        app.SelectCombo("ProtocolCombo", "rdp");
        app.SetValue("TargetField", "127.0.0.1");
        app.SetValue("PortField", "3391");
        app.SetValue("UserField", "sshtest");
        app.SetValue("FormName", "bad");
        app.SelectCombo("JumpCombo", "other");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(
            () => app.Text("MessageLine") == "jump host must be an ssh session",
            Short,
            "the jump protocol refusal");
    }

    private static bool IsPortOpen(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or AggregateException)
        {
            return false;
        }
    }

    private static string RdpSize()
    {
        return Fixture("rdp_size.sh").Trim();
    }

    /// <summary>The top-level tabs' session names joined by '|', a Duplicate marked '*'.</summary>
    private static string RecordedSessions(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return Sessions(document.RootElement.GetProperty("tabs"));
    }

    private static string Sessions(JsonElement tabs) => string.Join('|', tabs.EnumerateArray().Select(entry =>
    {
        string name = entry.TryGetProperty("session", out JsonElement session) ? session.GetString()! : entry.GetProperty("target").GetString()!;
        return entry.TryGetProperty("duplicate", out JsonElement duplicate) && duplicate.GetBoolean() ? name + "*" : name;
    }));

    /// <summary>Each recorded window's tabs joined by '|', windows joined by '/'; empty while unreadable.</summary>
    private static string RecordedWindows(string path)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            return string.Join('/', document.RootElement.GetProperty("windows").EnumerateArray().Select(window => Sessions(window.GetProperty("tabs"))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>The remote X display's root pointer, from rdp_x.sh's one "X Y" line.</summary>
    private static (int X, int Y) RemotePointer()
    {
        string output = Fixture("rdp_x.sh", "pointer");
        string[] matches = [.. output
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => Regex.IsMatch(line, @"^\d+ \d+$"))];
        if (matches.Length != 1)
        {
            Assert.Fail($"rdp_x.sh pointer: expected one 'X Y' line, got:\n{output}");
        }

        string[] parts = matches[0].Split(' ');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private static void PaintRemote(string rrggbb)
    {
        string output = Fixture("rdp_x.sh", "paint", rrggbb);
        Assert.AreEqual(string.Empty, output, $"rdp_x.sh paint {rrggbb}");
    }

    /// <summary>Pixels of the RDP surface's captured element within 24 of the colour in each channel.</summary>
    private static int PixelsNear(AppDriver app, string rrggbb)
    {
        (_, _, IReadOnlyList<string> pixels) = app.ElementPixels(app.Get("RdpSurface"));
        (int red, int green, int blue) = Rgb(rrggbb);
        return pixels.Count(pixel =>
        {
            (int r, int g, int b) = Rgb(pixel);
            return Near(r, g, b, red, green, blue);
        });
    }

    /// <summary>The same count from the screen DC over the RDP surface's rectangle (the window in front).</summary>
    private static int ScreenPixelsNear(AppDriver app, string rrggbb)
    {
        Rect bounds = app.Get("RdpSurface").Current.BoundingRectangle;
        int left = (int)Math.Round(bounds.Left);
        int top = (int)Math.Round(bounds.Top);
        int width = (int)Math.Round(bounds.Width);
        int height = (int)Math.Round(bounds.Height);
        if (width < 1 || height < 1)
        {
            throw new InvalidOperationException($"RdpSurface has no pixels: {bounds}");
        }

        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr memory = CreateCompatibleDC(screen);
        IntPtr bitmap = CreateCompatibleBitmap(screen, width, height);
        IntPtr old = SelectObject(memory, bitmap);
        try
        {
            if (!BitBlt(memory, 0, 0, width, height, screen, left, top, SrcCopy))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            _ = SelectObject(memory, old);
            old = IntPtr.Zero;
            var header = new ScreenBitmapInfo
            {
                Size = Marshal.SizeOf<ScreenBitmapInfo>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
            };
            byte[] pixels = new byte[width * height * 4];
            if (GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref header, 0) == 0)
            {
                throw new InvalidOperationException("GetDIBits failed for the screen capture");
            }

            (int red, int green, int blue) = Rgb(rrggbb);
            int count = 0;
            for (int i = 0; i + 2 < pixels.Length; i += 4)
            {
                if (Near(pixels[i + 2], pixels[i + 1], pixels[i], red, green, blue))
                {
                    count++;
                }
            }

            return count;
        }
        finally
        {
            if (old != IntPtr.Zero)
            {
                _ = SelectObject(memory, old);
            }

            _ = DeleteObject(bitmap);
            _ = DeleteDC(memory);
            _ = ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static bool Near(int r, int g, int b, int red, int green, int blue) =>
        Math.Abs(r - red) <= 24 && Math.Abs(g - green) <= 24 && Math.Abs(b - blue) <= 24;

    private static (int R, int G, int B) Rgb(string colour)
    {
        string hex = colour.TrimStart('#');
        return (int.Parse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenBitmapInfo
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    private const uint SrcCopy = 0x00CC0020;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref ScreenBitmapInfo info, uint usage);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out FullScreenRect rect);

    private static async Task<(int Width, int Height, string Remote)> WaitForRdpSizeAsync(
        AppDriver app,
        (int Width, int Height)? differentFrom,
        TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        string last = string.Empty;
        var samples = new List<string>();
        var probes = new List<string>();
        string stable = string.Empty;
        long stableAt = 0;
        string tracePath = Path.Combine(app.Directory_, "rdp-trace.txt");
        while (watch.Elapsed < timeout)
        {
            app.AnswerRdpCertificateIfShown();
            last = app.Text("StatusLine");
            if (!last.StartsWith("connected · rdp · ", StringComparison.Ordinal) && app.IsShown("RdpStrip"))
            {
                // In full screen the status line is gone and the strip carries
                // its text; the size is still the app's own words, never one
                // the test worked out for itself.
                last = app.Text("RdpStripStatus");
            }

            Match match = Regex.Match(last, @"connected · rdp · (\d+)×(\d+) @(\d+)%");
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, out int width) &&
                int.TryParse(match.Groups[2].Value, out int height) &&
                differentFrom != (width, height))
            {
                long now = watch.ElapsedMilliseconds;
                if (last != stable)
                {
                    stable = last;
                    stableAt = now;
                }

                // The first probe after 300 ms of a stable status; after a
                // disagreement, the next one a second later. The remote desktop
                // can lag the status while xrdp applies a resize, so a
                // disagreement is probed again until the timeout, not failed.
                if (now - stableAt >= (probes.Count == 0 ? 300 : 1000))
                {
                    string remote = RdpSize();
                    probes.Add(remote);
                    if (probes.Count > 5)
                    {
                        probes.RemoveAt(0);
                    }

                    samples.Add($"{width}x{height} remote {remote}");
                    if (samples.Count > 3)
                    {
                        samples.RemoveAt(0);
                    }

                    if (remote == $"{width}x{height}")
                    {
                        return (width, height, remote);
                    }

                    stableAt = now;
                }
            }
            else
            {
                stable = string.Empty;
            }

            await AppDriver.PauseAsync(150);
        }

        throw new TimeoutException(
            $"no stable rdp size within {timeout.TotalSeconds:0} s; status was '{last}', " +
            $"probes: {string.Join(", ", probes)}, samples: {string.Join("; ", samples)}, " +
            $"trace '{tracePath}':\n{TraceText(tracePath)}");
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
            { "version": 2, "sessions": [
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
            await AppDriver.WaitAsync(() => app.Pills().Length == 3, Short, "Open adds a tab beside a connected one");
        }

        string passwordJson = $$"""
            { "version": 2, "sessions": [
              { "name": "pw", "folder": "", "host": "{{FixtureHost.Address}}", "port": 2222, "user": "sshtest",
                "auth": "password", "keyPath": "", "terminal": "xterm-256color" } ] }
            """;
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), passwordJson);
        await using (AppDriver app = await StartAsync(env))
        {
            await app.OpenSavedAsync("pw");
            // A saved session opened outside the form asks in its terminal.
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
    public async Task A_jump_that_is_not_saved_says_so_on_open()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new object[]
            {
                new { name = "jumpy", folder = "", host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", jump = "missing" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("jumpy");
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 1 && app.Pills()[0].Current.ItemStatus.Contains("failed", StringComparison.Ordinal),
            Short,
            "the failed tab");
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "an opened failure opens no dialog");
        StringAssert.Contains(app.Text("StatusLine"), "jump host", "the jump is named");
        StringAssert.Contains(app.Text("StatusLine"), "is not a saved session", "the reason is on the status line");
    }
    [TestMethod]
    public async Task A_refused_saved_password_on_open_asks_in_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, OneSession("pw", "sshtest", "password"));
        AppDriver.SavePasswordFor(_directory, $"sshtest@{FixtureHost.Address}:2222", "definitely-wrong");
        await app.OpenSavedAsync("pw");

        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Access denied\nPassword:", Short);
        Assert.IsFalse(app.Find("ConnectDialog") is not null, "no dialog for the opened session");
        await AppDriver.WaitAsync(
            () => app.Pills()[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal),
            Short,
            "the pill says asks");

        await term.TypeAsync("wrong-one");
        await term.EnterAsync();
        await term.WaitForAsync("Access denied\nPassword:", Short);
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Access denied") == 2,
            Short,
            "the second Access denied");
        await term.TypeAsync("wrong-two");
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine") == "disconnected · login failed",
            Short,
            "three refused passwords end the tab");
        Assert.IsTrue(app.IsShown("StatusReconnect"), "the ended tab offers Reconnect");

        int accessDenied = Occurrences(term.Text(), "Access denied");
        app.Invoke("StatusReconnect");
        await AppDriver.WaitAsync(
            () => Occurrences(term.Text(), "Access denied") > accessDenied,
            Short,
            "the reconnect asks again");
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the right password connects");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer after the typed password");
        app.Invoke("SaveOfferSave");
        await AppDriver.WaitAsync(() => !app.IsShown("SaveOfferSave"), Short, "the offer after Save");
        Assert.AreEqual(Password, app.SavedPassword($"sshtest@{FixtureHost.Address}:2222"), "Save replaces the refused saved password");
    }

    [TestMethod]
    public async Task A_refused_key_on_open_asks_the_password_in_the_terminal()
    {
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
    }
    /// <summary>
    /// New key… opens again after Settings was closed with its × over the new
    /// key box (D24 review: the box's field stayed set and New key… did nothing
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
            app.SelectCombo("AgentKeyField", "New key…");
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

        // New key… is last and makes a key in ~/.ssh, picked at once (PLAN.md 2.3).
        Assert.AreEqual("New key…", app.ComboItems("KeyPathField")[^1], "New key… is last");
        app.SelectCombo("KeyPathField", "New key…");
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
        Assert.AreEqual("New key…", app.ComboItems("KeyPathField")[^1], "New key… stays last");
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

            app.SelectCombo("InstallKeyField", "New key…");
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
            Assert.AreEqual("Use key for inst", app.Get("InstallKeyUse").Current.Name, "a saved password session may switch");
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

    [TestMethod]
    public async Task Edit_from_the_drawer_saves_through_the_form()
    {
        await using AppDriver app = await StartAsync();
        File.WriteAllText(app.SessionsPath, JsonSerializer.Serialize(new
        {
            version = 2,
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
        if (app.IsShown("ConfirmCancelButton"))
        {
            app.ConfirmYes();
        }

        await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the first coloured tab closed");
        await app.ClosePillAsync(0);
        if (app.IsShown("ConfirmCancelButton"))
        {
            app.ConfirmYes();
        }

        await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the coloured tabs closed");

        // A bad port is refused and nothing is written.
        string before = File.ReadAllText(app.SessionsPath);
        await app.ShowDrawerAsync();
        await app.EditSavedAsync("nas");
        app.SetValue("PortField", "0");
        app.Invoke("SaveSessionButton");
        await AppDriver.WaitAsync(() => app.Text("MessageLine") == "port must be 1–65535", Short, "the bad port");
        Assert.AreEqual(before, File.ReadAllText(app.SessionsPath), "invalid edits are not written");

        // New Session in the drawer's folder, saved there; a taken name is refused.
        await app.ShowDrawerAsync();
        app.Invoke("DrawerNewSession");
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "New Session closes the drawer");
        Assert.AreEqual("home", app.Value("FormFolder"), "the selected session's folder");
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

    [TestMethod]
    public async Task A_flood_stays_bounded_and_ctrl_c_is_prompt()
    {
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            double baseline = app.WorkingSetMb();

            // 50 MB of base64 through the terminal.
            var watch = Stopwatch.StartNew();
            double peak = baseline;
            long slowestUi = 0;
            await page.RunAsync("head -c 37500000 /dev/urandom | base64 -w 200; echo big-$((11+11))");
            while (!await page.ContainsAsync("big-22") && watch.Elapsed < TimeSpan.FromMinutes(3))
            {
                var ui = Stopwatch.StartNew();
                _ = app.Text("StatusLine");
                slowestUi = Math.Max(slowestUi, ui.ElapsedMilliseconds);
                peak = Math.Max(peak, app.WorkingSetMb());
                await AppDriver.PauseAsync(500);
            }

            Assert.IsTrue(await page.ContainsAsync("big-22"), "50 MB did not finish in 3 minutes");
            Note($"50 MB: {watch.Elapsed.TotalSeconds:0.0} s, working set {baseline:0} → peak {peak:0} MB, slowest UIA read {slowestUi} ms");
            Assert.IsTrue(slowestUi < 1000, $"UI stalled for {slowestUi} ms");

            // Nothing dropped: numbered lines streamed at full speed must reach
            // the terminal complete and in order (the last 9 000 still fit in
            // the 10 000-line scrollback).
            await page.RunAsync("seq 1 250000; echo seq-$((13+13))");
            await page.WaitForAsync("\nseq-26", TimeSpan.FromSeconds(60));
            // Every numbered line the scrollback still holds must be there, in
            // order, ending at 250000.
            string[] lines = page.Text().Split('\n');
            int end = Array.FindLastIndex(lines, l => l.TrimEnd() == "seq-26");
            int held = 0;
            while (end - held - 1 >= 0 && lines[end - held - 1].TrimEnd() == (250000 - held).ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                held++;
            }

            Note($"numbered lines found in order before seq-26: {held}");
            Assert.IsTrue(held >= 1000, $"only {held} of the last lines arrived complete and in order");
            Assert.IsTrue(end - held - 1 < 0 || !int.TryParse(lines[end - held - 1].TrimEnd(), out _), "a numbered line is missing or out of order");

            // An endless flood: memory must level off, and Ctrl+C must land fast.
            // Sampled at 2 s and 6 s (it was 3 s and 10 s; the working set is
            // already level at 3 s, 243 then 239 MB in nightly 565), with the
            // same growth allowed a second (the 2026-12-14 slow-test findings, D).
            await page.RunAsync("yes flood-line-with-some-width-to-it");
            await AppDriver.PauseAsync(2000);
            double early = app.WorkingSetMb();
            await AppDriver.PauseAsync(4000);
            double late = app.WorkingSetMb();
            watch.Restart();
            await page.CtrlAsync('c');
            await page.RunAsync("echo stop-$((10+10))");
            await page.WaitForAsync("stop-20", TimeSpan.FromSeconds(30));
            Note($"yes: working set {early:0} MB at 2 s, {late:0} MB at 6 s; Ctrl+C → prompt in {watch.ElapsedMilliseconds} ms");
            Assert.IsTrue(late - early < 85, $"memory grew {late - early:0} MB in 4 s of `yes`");
            Assert.IsTrue(watch.ElapsedMilliseconds < 5000, $"Ctrl+C took {watch.ElapsedMilliseconds} ms to show");
        }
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
        }

        await using (AppDriver app = await StartAsync())
        {
            await app.WaitSavedAsync("nas");
            await app.WaitSavedAsync("kbd");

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

    [TestMethod]
    public async Task The_maximized_window_stops_at_the_taskbar()
    {
        await using AppDriver app = await StartAsync();
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        Rect work = SystemParameters.WorkArea;
        double workBottom = work.Bottom * scale;
        WindowPattern window = (WindowPattern)app.Window.GetCurrentPattern(WindowPattern.Pattern);
        Rect normal = app.Window.Current.BoundingRectangle;
        double gap = normal.Right - app.Get("CloseButton").Current.BoundingRectangle.Right;
        window.SetWindowVisualState(WindowVisualState.Maximized);
        await AppDriver.WaitAsync(
            () =>
            {
                Rect rect = app.Window.Current.BoundingRectangle;
                return window.Current.WindowVisualState == WindowVisualState.Maximized &&
                    rect.Height > 100 &&
                    rect.Bottom <= workBottom + (8 * scale);
            },
            Short,
            "the maximized window stops at the taskbar");
        Rect bounds = app.Window.Current.BoundingRectangle;
        Assert.IsTrue(bounds.Bottom <= workBottom + (8 * scale), $"the window bottom is under the taskbar: {bounds} work={work}");
        Assert.IsTrue(bounds.Bottom >= workBottom - (20 * scale), $"the window still reaches the taskbar: {bounds} work={work}");
        double workRight = work.Right * scale;
        double maximizedGap = workRight - app.Get("CloseButton").Current.BoundingRectangle.Right;
        Assert.IsTrue(Math.Abs(maximizedGap - gap) <= 1, $"the close button keeps its gap: normal {gap:0.0}, maximized {maximizedGap:0.0}");

        window.SetWindowVisualState(WindowVisualState.Normal);
        await AppDriver.WaitAsync(() => window.Current.WindowVisualState == WindowVisualState.Normal, Short, "the window is normal again");
        var transform = (TransformPattern)app.Window.GetCurrentPattern(TransformPattern.Pattern);
        Rect before = app.Window.Current.BoundingRectangle;
        transform.Resize(300, 200);
        await AppDriver.WaitAsync(
            () =>
            {
                Rect now = app.Window.Current.BoundingRectangle;
                return Math.Abs(now.Width - before.Width) > 1 || Math.Abs(now.Height - before.Height) > 1;
            },
            Short,
            "the window takes the smaller size");
        Rect smallest = app.Window.Current.BoundingRectangle;
        Assert.IsTrue(smallest.Width >= (900 * scale) - 1, $"the smallest width is 900 DIP: {smallest}");
        Assert.IsTrue(smallest.Height >= (520 * scale) - 1, $"the smallest height is 520 DIP: {smallest}");
    }

    private struct FullScreenRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private struct FullScreenMonitor
    {
        public int Size;
        public FullScreenRect Monitor;
        public FullScreenRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref FullScreenMonitor info);

    private static Rect MonitorPixels(AppDriver app)
    {
        IntPtr monitor = MonitorFromWindow(new IntPtr(app.Window.Current.NativeWindowHandle), 2);
        var info = new FullScreenMonitor { Size = Marshal.SizeOf<FullScreenMonitor>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            return new Rect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top);
        }

        throw new AssertFailedException("cannot read the window's monitor");
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    /// <summary>Whether the app has a visible top-level window of that class.</summary>
    private static bool ShowsWindowOfClass(AppDriver app, string className) =>
        app.TopLevelWindows().Any(hwnd =>
            IsWindowVisible(hwnd) &&
            string.Equals(AutomationElement.FromHandle(hwnd).Current.ClassName, className, StringComparison.Ordinal));

    private static bool SameRect(Rect first, Rect second, double tolerance) =>
        Math.Abs(first.Left - second.Left) <= tolerance &&
        Math.Abs(first.Top - second.Top) <= tolerance &&
        Math.Abs(first.Width - second.Width) <= tolerance &&
        Math.Abs(first.Height - second.Height) <= tolerance;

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
        Assert.AreEqual("Copy|Paste|Select All|Find…|Log to File|Reset Screen and Scrollback|Send Command|Duplicate Tab|Edit Session…|Join All Tabs|Reconnect All|Arrange Tabs…|Save Layout…|Close Tab|New Window|Settings|About|Exit",
            string.Join('|', items), "a local tab's menu has no Forwards, Files, Send Input to All Tabs or Leave This Tab Out");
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
