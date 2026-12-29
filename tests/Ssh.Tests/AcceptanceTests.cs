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
    /// it at the published single-file exe), else the newest GlitchPipe.exe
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
            return new DirectoryInfo(bin).EnumerateFiles("GlitchPipe.exe", SearchOption.AllDirectories)
                .Where(file => !file.FullName.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName
                ?? throw new InvalidOperationException($"no GlitchPipe.exe under {bin}; build first");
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

    /// <summary>No saved sessions for a test's next part. With the backup left behind the app would take the file for lost (PLAN.md 4.1).</summary>
    private void DeleteSessions()
    {
        File.Delete(Path.Combine(_directory, "sessions.json"));
        File.Delete(Path.Combine(_directory, "sessions.json.bak"));
    }

    /// <summary>Closes a connected tab, which asks first.</summary>
    private static async Task CloseAskedAsync(AppDriver app, int pill)
    {
        string closing = app.PillTitle(pill);
        await app.ClosePillAsync(pill);
        Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync());
        app.ConfirmYes();
    }

    /// <summary>For the next part of a joined test: no saved sessions, the fixture's host keys known, and no logins kept.</summary>
    private void CleanForNextPart(AppDriver app)
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
        DeleteSessions();
        ForgetLogins(app);
    }

    /// <summary>Deletes what a login leaves behind: saved passwords, keys, and the remote desktops' trusted certificates.</summary>
    private void ForgetLogins(AppDriver app)
    {
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
    }

    /// <summary>Waits until the tab in front says it is connected; with <paramref name="pills"/>, among that many tabs.</summary>
    private static Task WaitConnectedAsync(AppDriver app, string what, int? pills = null) =>
        AppDriver.WaitAsync(
            () => (pills is null || app.Pills().Length == pills) && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            what);

    /// <summary>A saved session on the fixture that logs in with its key, for sessions.json.</summary>
    private static object KeySession(string name, string folder = "", bool startup = false) => startup
        ? new { name, folder, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", startup }
        : new { name, folder, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" };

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
            _clipboardNumber = GetClipboardSequenceNumber();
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

    /// <summary>Windows' count of the clipboard's changes at that time.</summary>
    private uint _clipboardNumber;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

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
            if (GetClipboardSequenceNumber() != _clipboardNumber) // else nothing to put back: most tests leave it alone
            {
                TryRestoreClipboard(clipboard);
            }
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
    /// question has its own tests (The_form_and_host_keys,
    /// A_new_key_type_for_a_known_host_asks_in_the_card,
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

    private async Task<(AppDriver App, Term Page)> ConnectedAsync(IDictionary<string, string>? env = null)
    {
        AppDriver app = await StartAsync(env);
        _ = await app.ConnectAsync(Modern, password: Password);
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
        await page.WaitForAsync("ready-42");
        return (app, page);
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

    private static int Occurrences(string text, string needle)
    {
        int count = 0;
        for (int at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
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

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    private static string OneSession(string name, string user, string auth, string keyPath = "", string terminal = "xterm-256color", string folder = "") =>
        JsonSerializer.Serialize(new
        {
            version = 4,
            folders = folder.Length == 0 ? Array.Empty<string>() : [folder],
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

        return JsonSerializer.Serialize(new { version = 4, sessions = new[] { Session(first), Session(second) } });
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

    /// <summary>The host-key question is the open one, not an earlier login's line.</summary>
    private static Task WaitHostKeyAsync(AppDriver app, Term term) => AppDriver.WaitAsync(
        () => app.Pills() is { Length: > 0 } pills &&
              pills[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
              term.Text().Contains("Accept and save? (y/n):", StringComparison.Ordinal),
        Short,
        "the host-key question in the terminal");

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>A form forward row's sentence: the first of its two text lines.</summary>
    private static string FormRowSentence(AutomationElement row) =>
        row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            ?.Current.Name ?? string.Empty;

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

    /// <summary>
    /// A posted mouse gesture that never started (no ghost, no moved pill
    /// after three tries): Inconclusive only when the desktop is locked
    /// (Windows then drops posted mouse input). On an unlocked one it fails:
    /// an app that starts no drag any more looks the same (2026-12-11 to
    /// 2026-12-14 the skip hid one).
    /// </summary>
    private static void AssertPostedMouseLanded(bool landed, string what)
    {
        if (landed)
        {
            return;
        }

        if (AppDriver.DesktopIsLocked())
        {
            Assert.Inconclusive($"{what} never started: the desktop is locked; drag by hand (ACCEPTANCE.md)");
        }

        Assert.Fail($"{what} never started: posted mouse input did not reach the app, on an unlocked desktop, or the app starts no drag");
    }

    private static bool Selected(AutomationElement element) =>
        ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;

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

    /// <summary>Opens a saved session the user's way: the drawer, the row menu, Open.</summary>
    private static Task OpenSavedSessionAsync(AppDriver app, string name) => app.OpenSavedAsync(name);

    /// <summary>A trace file's text; shares the file with the app, which may be appending to it.</summary>
    private static string TraceText(string path) => File.Exists(path) ? AppDriver.ReadShared(path) : "(no trace file)";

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

    private static string Sessions(JsonElement tabs) => string.Join('|', tabs.EnumerateArray().Select(entry =>
    {
        string name = entry.TryGetProperty("session", out JsonElement session) ? session.GetString()! : entry.GetProperty("target").GetString()!;
        return entry.TryGetProperty("duplicate", out JsonElement duplicate) && duplicate.GetBoolean() ? name + "*" : name;
    }));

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

    private struct FullScreenRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);
}
