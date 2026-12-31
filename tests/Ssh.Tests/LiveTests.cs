using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using Ssh.App;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// Exercises Session against the WSL sshd fixture. When the fixture is not up
/// every test is Inconclusive, so `dotnet test` stays green on a machine
/// without WSL.
/// </summary>
[TestClass]
public sealed partial class LiveTests
{
    private const string PasswordUser = "sshtest";
    private const string Passphrase = "fixture-passphrase";
    private const int ModernPort = 2222;
    private const int KeyboardPort = 2223;
    private const int LegacyPort = 2224;
    private const int KerberosPort = 2225;
    private const int RdpPort = 3390;

    private static readonly Lazy<bool> FixtureUp = new(() => Probe(ModernPort));

    /// <summary>
    /// Whether the fixture answers. Three probes, 2 s apart: one miss used to
    /// turn every live test Inconclusive, and the gate stayed green (vetting
    /// K-3).
    /// </summary>
    private static bool Probe(int port)
    {
        for (int attempt = 1; ; attempt++)
        {
            if (PortIsOpen(TestHost, port))
            {
                return true;
            }

            if (attempt == 3)
            {
                return false;
            }

            Thread.Sleep(2000);
        }
    }

    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        RequireFixture();
        _directory = Path.Combine(Path.GetTempPath(), "ssh-live-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // ------------------------------------------------------------- fixture

    [TestMethod]
    public void The_xrdp_fixture_listens()
    {
        RequireFixture();
        Assert.IsTrue(PortIsOpen(TestHost, RdpPort), DownMessage(RdpPort));
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? current = new(AppContext.BaseDirectory);
            while (current is not null)
            {
                if (File.Exists(Path.Combine(current.FullName, "tests", "sshd", "up.sh")))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }

            throw new InvalidOperationException("repository root not found");
        }
    }

    private static string OutDirectory => Path.Combine(RepoRoot, "tests", "sshd", "out");

    private static string TestHost => FixtureHost.Address;

    private static string DownMessage(int port) => FixtureHost.Remote is null
        ? $"sshd fixture is down at {TestHost}:{port}. Run: wsl.exe -e bash tests/sshd/up.sh"
        : $"the fixture container at {TestHost} is down: port {port} does not answer";

    private static void RequireFixture()
    {
        if (!FixtureUp.Value)
        {
            // The run promised the fixture (build.ps1 set SSH_FIXTURE_UP=1): a
            // fixture that does not answer is a failed test, not a skipped one
            // (vetting K-3).
            if (Environment.GetEnvironmentVariable("SSH_FIXTURE_UP") == "1")
            {
                Assert.Fail(DownMessage(ModernPort));
            }

            Assert.Inconclusive(DownMessage(ModernPort));
        }
    }

    private static bool PortIsOpen(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            Task connect = client.ConnectAsync(host, port);
            return connect.Wait(TimeSpan.FromSeconds(2)) && client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or AggregateException)
        {
            return false;
        }
    }

    private static string Password => File.ReadAllText(Path.Combine(OutDirectory, "password")).Trim();

    private static string KeyPath(string name) => Path.Combine(OutDirectory, name);

    private static AuthRequest PasswordAuth(string? password = null) => new()
    {
        Kind = AuthKind.Password,
        Password = password ?? Password,
    };

    private static AuthRequest KeyAuth(string keyName, string? passphrase = null) => new()
    {
        Kind = AuthKind.Key,
        KeyPath = KeyPath(keyName),
        Passphrase = passphrase,
    };

    private string NewKnownHostsPath(string? content = null)
    {
        string path = Path.Combine(_directory, $"known_hosts-{Guid.NewGuid():N}");
        if (content is not null)
        {
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        return path;
    }

    // ------------------------------------------------------------- helpers

    [TestMethod]
    public async Task A_shared_shell_runs_on_the_same_connection()
    {
        RequireFixture();
        (Session first, ShellCapture firstOut) = await OpenShellAsync(ModernPort, PasswordAuth());
        try
        {
            await WriteAsync(first, SharedProbe);
            string firstPid = await EchoedNumberAsync(firstOut, "pid");
            string firstPort = await EchoedNumberAsync(firstOut, "port");
            Assert.IsTrue(firstOut.Text.Contains("sshtest@", StringComparison.Ordinal), "the fixture's prompt is sshtest@");
            Session? second = first.OpenSharedShell(120, 40, out string? refusal);
            Assert.IsNotNull(second, refusal);
            await using (second)
            {
                // The copy's terminal getting ready, as PrepareTerminalAsync takes in the app.
                await Task.Delay(TimeSpan.FromSeconds(1));
                var secondOut = new ShellCapture();
                second.DataReceived += data => secondOut.Append(data.ToArray());
                second.StartSharedShell();
                Assert.IsTrue(
                    await secondOut.WaitForAsync("sshtest@", TimeSpan.FromSeconds(10)),
                    $"the shared shell's first prompt was lost:\n{secondOut.Text}");
                await WriteAsync(second, SharedProbe);
                string secondPid = await EchoedNumberAsync(secondOut, "pid");
                string secondPort = await EchoedNumberAsync(secondOut, "port");
                Assert.AreNotEqual(firstPid, secondPid, "two shells");
                Assert.AreEqual(firstPort, secondPort, "the shared shell runs on the first shell's connection");
                await AnsweredRoundTripAsync(first);
                Assert.AreEqual(string.Empty, first.RoundTripTo);
                Assert.IsTrue(first.LowestRoundTrip <= first.RoundTrip, $"the lowest is not above the last: {first.LowestRoundTrip} and {first.RoundTrip}");
                Assert.IsTrue(second.IsShared);
                Assert.AreEqual(2, second.SharedCount);
            }
        }
        finally
        {
            await first.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Closing_the_first_keeps_the_shared_shell()
    {
        RequireFixture();
        (Session first, _) = await OpenShellAsync(ModernPort, PasswordAuth());
        int forwardPort = FreePort();
        Assert.IsTrue(PortForward.TryParse($"L {forwardPort}:127.0.0.1:{ModernPort}", out PortForward? local), "the forward parses");
        Assert.IsNull(first.AddForward(local), "the forward starts");
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, forwardPort);
            StringAssert.StartsWith(await ReadLineAsync(client.GetStream()), "SSH-2.0-OpenSSH", "the forward listens before the close");
        }

        Session? second = first.OpenSharedShell(120, 40, out string? refusal);
        Assert.IsNotNull(second, refusal);
        try
        {
            var secondOut = new ShellCapture();
            second.DataReceived += data => secondOut.Append(data.ToArray());
            second.StartSharedShell();
            await first.DisposeAsync();

            // The forward belonged to the closed tab, not to the shared connection (D-3).
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            bool refused = false;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var probe = new TcpClient();
                    await probe.ConnectAsync(System.Net.IPAddress.Loopback, forwardPort);
                }
                catch (SocketException)
                {
                    refused = true;
                    break;
                }

                await Task.Delay(50);
            }

            Assert.IsTrue(refused, "the closed tab's forward still listens");

            await WriteAsync(second, "echo still-ok\n");
            Assert.IsTrue(await secondOut.WaitForAsync("still-ok", TimeSpan.FromSeconds(10)), secondOut.Text);
            Assert.IsFalse(second.IsShared, "the only session left");
            Assert.AreEqual(1, second.SharedCount);
        }
        finally
        {
            await second.DisposeAsync();
        }

        // The race (Task 1): the last user has released, so the count is 0,
        // but the connection is not disposed yet and still answers as
        // connected. A new shell must be refused, never opened on a
        // connection that is about to go.
        (Session fresh, _) = await OpenShellAsync(ModernPort, PasswordAuth());
        try
        {
            // The window is bracketed on this connection only: two global
            // requests with names no other connection sends, one before the
            // refusal and one after it. Its sshd child logs what it handles in
            // order, so a channel the refusal opened is logged between the two,
            // and the end mark in the log means the lines before it are there
            // (vetting K-15; round 4's vet, V34-6). Another connection's lines
            // on this shared log can only fall in the milliseconds between them.
            string startMark = $"shh-k15-start-{Guid.NewGuid():N}";
            string endMark = $"shh-k15-end-{Guid.NewGuid():N}";
            long logOffset = FixtureHost.LogLength("modern.log");
            SendLogMarker(fresh, startMark);
            SetSharedUsers(fresh, 0);
            Session? refused = fresh.OpenSharedShell(120, 40, out string? gone);
            Assert.IsNull(refused, $"a shell opens after the last user left: {gone}");
            Assert.AreEqual("the connection is gone", gone, "the refusal");
            SendLogMarker(fresh, endMark);

            string window = FixtureHost.ReadLog("modern.log", logOffset);
            var wait = Stopwatch.StartNew();
            while (!window.Contains(endMark, StringComparison.Ordinal) && wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(50);
                window = FixtureHost.ReadLog("modern.log", logOffset);
            }

            int start = window.IndexOf(startMark, StringComparison.Ordinal);
            int end = window.IndexOf(endMark, StringComparison.Ordinal);
            Assert.IsTrue(end >= 0, "the connection's end mark reached the log:\n" + window);
            Assert.IsTrue(start >= 0 && start < end, "the connection's start mark is logged before its end mark:\n" + window);
            string between = window[start..end];

            // Any session channel, a shell or not, logs these two lines.
            Assert.IsFalse(
                between.Contains("server_input_channel_open: ctype session", StringComparison.Ordinal) ||
                between.Contains("session_new: session", StringComparison.Ordinal),
                "the server opened a session channel on the refused connection:\n" + between);
        }
        finally
        {
            SetSharedUsers(fresh, 1);
            await fresh.DisposeAsync();
        }
    }

    /// <summary>
    /// Sends an SSH global request named <paramref name="name"/>, wanting no
    /// reply, on the session's own connection. sshd logs it at DEBUG1 as
    /// "server_input_global_request: rtype NAME want_reply 0" in the order that
    /// connection's messages came, so a unique name marks a place in the shared
    /// log that belongs to this connection alone (round 4's vet, V34-6).
    /// SSH.NET has no public call for it; its own message type is used.
    /// </summary>
    private static void SendLogMarker(Session session, string name)
    {
        object client = typeof(Session)
            .GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(session) ?? throw new AssertFailedException("the session has no connection");
        object transport = typeof(Renci.SshNet.BaseClient)
            .GetProperty("Session", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(client) ?? throw new AssertFailedException("the connection has no transport");
        object request = Activator.CreateInstance(
            typeof(Renci.SshNet.Messages.Connection.GlobalRequestMessage),
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            args: [Encoding.ASCII.GetBytes(name), false],
            culture: CultureInfo.InvariantCulture)!;
        typeof(Renci.SshNet.BaseClient).Assembly
            .GetType("Renci.SshNet.ISession", throwOnError: true)!
            .GetMethod("SendMessage")!
            .Invoke(transport, [request]);
    }

    /// <summary>
    /// Puts a connection in the window a test cannot otherwise stand in: its
    /// last user has released (0) but it is not disposed yet. <see cref="SharedClient.Release"/>
    /// would dispose it, so the count is set directly; restore 1 before disposing the session.
    /// </summary>
    private static void SetSharedUsers(Session session, int count)
    {
        object owner = typeof(Session)
            .GetField("_shared", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(session)!;
        owner.GetType()
            .GetField("_count", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(owner, count);
    }

    [TestMethod]
    public async Task A_dropped_connection_closes_every_shell_on_it()
    {
        RequireFixture();
        (Session first, ShellCapture firstOutput) = await OpenShellAsync(ModernPort, PasswordAuth());
        Session? second = first.OpenSharedShell(120, 40, out string? refusal);
        Assert.IsNotNull(second, refusal);
        second.StartSharedShell();

        // A connection of this test's own, beside the one the kill is for
        // (vetting K-1): the kill names its port, so this one must survive it.
        (Session bystander, ShellCapture bystanderOutput) = await OpenShellAsync(ModernPort, PasswordAuth());
        await using (bystander)
        {
            try
            {
                var firstClosed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondClosed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                first.Closed += reason => firstClosed.TrySetResult(reason);
                second.Closed += reason => secondClosed.TrySetResult(reason);

                // The connection's own client port, from the shell that runs on it.
                await WriteAsync(first, SharedProbe);
                string clientPort = await EchoedNumberAsync(firstOutput, "port");
                _ = FixtureHost.Run("ssh_kill.sh", clientPort);

                Task both = Task.WhenAll(firstClosed.Task, secondClosed.Task);
                try
                {
                    await both.WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch (TimeoutException)
                {
                    Assert.Fail("both shells closed");
                }
                StringAssert.Contains(firstClosed.Task.Result, "connection", "the first's reason");
                StringAssert.Contains(secondClosed.Task.Result, "connection", "the second's reason");
            }
            finally
            {
                await second.DisposeAsync();
                await first.DisposeAsync();
            }

            // After the kill and its checks: the other connection is untouched.
            await WriteAsync(bystander, "echo bystander-$((3+3))\r");
            Assert.IsTrue(
                await bystanderOutput.WaitForAsync("bystander-6", TimeSpan.FromSeconds(10)),
                "the kill is scoped to this test's connection:\n" + bystanderOutput.Text);
        }
    }

    /// <summary>
    /// The line both shells run: their pid, and the client port of the
    /// connection the shell runs on (<c>$SSH_CLIENT</c> is
    /// <c>&lt;client ip&gt; &lt;client port&gt; &lt;server port&gt;</c>). A shared
    /// shell runs on the first connection, so it reports the same client port.
    /// </summary>
    private const string SharedProbe =
        "echo pid-$$-end port-$(echo $SSH_CLIENT | cut -d' ' -f2)-end\n";

    private static async Task<string> EchoedNumberAsync(ShellCapture output, string tag)
    {
        string pattern = System.Text.RegularExpressions.Regex.Escape(tag) + @"-(\d+)-end";
        for (int attempt = 0; attempt < 100; attempt++)
        {
            System.Text.RegularExpressions.Match match =
                System.Text.RegularExpressions.Regex.Match(output.Text, pattern);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }

            await Task.Delay(100);
        }

        throw new AssertFailedException($"no {tag} in:\n{output.Text}");
    }

    private sealed class ShellCapture
    {
        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
        private readonly StringBuilder _text = new();
        private readonly Lock _gate = new();
        private bool _stopped;

        /// <summary>Stop keeping text, for tests that measure memory.</summary>
        public void Stop() => _stopped = true;

        public void Append(byte[] data)
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                char[] buffer = new char[data.Length + 4];
                int count = _decoder.GetChars(data, 0, data.Length, buffer, 0);
                _text.Append(buffer, 0, count);
            }
        }

        public string Text
        {
            get
            {
                lock (_gate)
                {
                    return _text.ToString();
                }
            }
        }

        public async Task<bool> WaitForAsync(string marker, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (Text.Contains(marker, StringComparison.Ordinal))
                {
                    return true;
                }

                await Task.Delay(25);
            }

            return false;
        }
    }

    private async Task<(Session Session, ShellCapture Output)> OpenShellAsync(
        int port,
        AuthRequest auth,
        string? knownHosts = null,
        Func<HostKeyQuestion, bool>? ask = null,
        string terminal = TerminalTypes.Default,
        ConnectOptions? options = null,
        string? host = null,
        string? user = null)
    {
        var session = new Session();
        var output = new ShellCapture();
        session.DataReceived += data => output.Append(data.ToArray());
        try
        {
            await session.ConnectAsync(
                $"{user ?? PasswordUser}@{host ?? TestHost}:{port}",
                auth,
                120,
                40,
                knownHosts ?? NewKnownHostsPath(),
                ask ?? (_ => true),
                terminal: terminal,
                options: options);
            return (session, output);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private async Task<SshConnectException?> ConnectFailureAsync(
        int port,
        AuthRequest auth,
        string? knownHosts = null,
        Func<HostKeyQuestion, bool>? ask = null,
        string user = PasswordUser,
        string terminal = TerminalTypes.Default)
    {
        Session? session = null;
        try
        {
            session = new Session();
            await session.ConnectAsync(
                $"{user}@{TestHost}:{port}",
                auth,
                120,
                40,
                knownHosts ?? NewKnownHostsPath(),
                ask ?? (_ => true),
                terminal: terminal);
            return null;
        }
        catch (SshConnectException ex)
        {
            return ex;
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
        }
    }

    private static Task WriteAsync(Session session, string text)
    {
        session.Write(Encoding.UTF8.GetBytes(text));
        return Task.CompletedTask;
    }

    /// <summary>Queue <paramref name="count"/> 'x' bytes in 64 KiB writes.</summary>
    private static void WriteBytes(Session session, int count)
    {
        int written = 0;
        for (int i = 0; written < count; i++)
        {
            int take = Math.Min(64 * 1024, count - written);
            byte[] chunk = new byte[take];
            Array.Fill(chunk, (byte)'x');
            Assert.IsTrue(session.Write(chunk, takeOwnership: true), $"chunk {i} queued");
            written += take;
        }
    }

    // --------------------------------------------------------------- tests

    [TestMethod]
    [DataRow("client_ed25519")]
    [DataRow("client_ecdsa384")]
    [DataRow("client_rsa3072")]
    public async Task Each_client_key_logs_in_and_echoes(string keyName)
    {
        bool rsa = keyName == "client_rsa3072";
        long logOffset = rsa ? FixtureHost.LogLength("modern.log") : 0;
        (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, KeyAuth(keyName));
        await using (session)
        {
            string marker = $"echo marker-{keyName}";
            await WriteAsync(session, marker + "\r");
            Assert.IsTrue(await output.WaitForAsync(marker, TimeSpan.FromSeconds(10)), output.Text);
        }

        if (rsa)
        {
            // modern.conf takes rsa-sha2-512 alone from an RSA key, so the login
            // signed with that. What was offered before it and refused is in the
            // log by name, above the login's own line: never ssh-rsa (SHA-1).
            string log = FixtureHost.ReadLog("modern.log", logOffset);
            StringAssert.Contains(log, "Accepted publickey for sshtest", "the login is in the log");
            Assert.AreEqual(
                string.Empty,
                string.Join("\n", log.Split('\n').Where(line => line.Contains("signature algorithm ssh-rsa", StringComparison.Ordinal))),
                "the RSA key was offered with a SHA-1 signature");
        }
    }

    [TestMethod]
    public async Task Encrypted_key_works_with_the_right_passphrase()
    {
        (Session session, ShellCapture output) = await OpenShellAsync(
            ModernPort,
            KeyAuth("client_ed25519_enc", Passphrase));
        await using (session)
        {
            await WriteAsync(session, "echo encrypted-ok\r");
            Assert.IsTrue(await output.WaitForAsync("encrypted-ok", TimeSpan.FromSeconds(10)), output.Text);
        }
    }

    [TestMethod]
    public async Task Encrypted_key_without_passphrase_asks_for_one()
    {
        SshConnectException? error = await ConnectFailureAsync(ModernPort, KeyAuth("client_ed25519_enc"));

        Assert.IsNotNull(error);
        StringAssert.StartsWith(error.Message, "key is encrypted — enter passphrase");
        StringAssert.Contains(error.Message, "client_ed25519_enc");
        StringAssert.Contains(error.KeyPath!, "client_ed25519_enc");
    }

    [TestMethod]
    public async Task Encrypted_key_with_wrong_passphrase_says_so()
    {
        SshConnectException? error = await ConnectFailureAsync(
            ModernPort,
            KeyAuth("client_ed25519_enc", "not-the-passphrase"));

        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "wrong passphrase");
    }

    [TestMethod]
    public async Task Every_terminal_type_reaches_the_server()
    {
        foreach (string terminal in TerminalTypes.All)
        {
            (Session session, ShellCapture output) = await OpenShellAsync(
                ModernPort,
                KeyAuth("client_ed25519"),
                terminal: terminal);
            await using (session)
            {
                await WriteAsync(session, $"echo term-{terminal}-$TERM-$COLORTERM\r");
                Assert.IsTrue(
                    await output.WaitForAsync($"term-{terminal}-{terminal}-truecolor", TimeSpan.FromSeconds(10)),
                    output.Text);
            }
        }
    }

    [TestMethod]
    public async Task Default_key_connects_when_id_ed25519_is_present()
    {
        string directory = NewKeyDirectory();
        string? previous = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
        try
        {
            File.Copy(KeyPath("client_ed25519"), Path.Combine(directory, "id_ed25519"));
            (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, DefaultKeyAuth());
            await using (session)
            {
                await WriteAsync(session, "echo default-key-ok\r");
                Assert.IsTrue(await output.WaitForAsync("default-key-ok", TimeSpan.FromSeconds(10)), output.Text);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_KEY_DIR", previous);
        }
    }

    [TestMethod]
    public async Task Default_key_offers_the_unencrypted_keys_and_ignores_the_encrypted_one()
    {
        string directory = NewKeyDirectory();
        string? previous = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
        try
        {
            File.Copy(KeyPath("host_rsa3072"), Path.Combine(directory, "id_rsa"));
            File.Copy(KeyPath("client_ed25519_enc"), Path.Combine(directory, "id_ecdsa"));
            File.Copy(KeyPath("client_ed25519"), Path.Combine(directory, "id_ed25519"));
            (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, DefaultKeyAuth());
            await using (session)
            {
                await WriteAsync(session, "echo default-mixed-ok\r");
                Assert.IsTrue(await output.WaitForAsync("default-mixed-ok", TimeSpan.FromSeconds(10)), output.Text);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_KEY_DIR", previous);
        }
    }

    [TestMethod]
    public async Task Default_key_prompts_for_the_first_encrypted_key()
    {
        string directory = NewKeyDirectory();
        string? previous = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
        try
        {
            File.Copy(KeyPath("client_ed25519_enc"), Path.Combine(directory, "id_ed25519"));
            SshConnectException? error = await ConnectFailureAsync(ModernPort, DefaultKeyAuth());

            Assert.IsNotNull(error);
            StringAssert.StartsWith(error.Message, "key is encrypted — enter passphrase for ~/.ssh/id_ed25519");
            StringAssert.EndsWith(error.KeyPath!, "id_ed25519");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_KEY_DIR", previous);
        }
    }

    [TestMethod]
    public async Task Empty_default_key_folder_fails_inline()
    {
        string directory = NewKeyDirectory();
        string? previous = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
        try
        {
            _ = NewKeyDirectory();
            SshConnectException? error = await ConnectFailureAsync(
                ModernPort,
                new AuthRequest { Kind = AuthKind.Key, AskPassword = _ => null, PasswordAfterKeyOnly = true });

            Assert.IsNotNull(error);
            Assert.AreEqual(
                "no default key in ~/.ssh (id_rsa, id_ecdsa, id_ed25519)",
                error.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_KEY_DIR", previous);
        }
    }

    [TestMethod]
    public async Task Refused_default_keys_are_all_named()
    {
        string directory = NewKeyDirectory();
        string? previous = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
        try
        {
            File.Copy(KeyPath("host_rsa3072"), Path.Combine(directory, "id_rsa"));
            File.Copy(KeyPath("host_ed25519"), Path.Combine(directory, "id_ed25519"));
            SshConnectException? error = await ConnectFailureAsync(ModernPort, DefaultKeyAuth());

            Assert.IsNotNull(error);
            StringAssert.StartsWith(error.Message, "authentication failed: the server refused the keys ");
            Assert.IsTrue(error.PasswordAllowed, "the server still offers password auth: the UI may ask for it");
            StringAssert.Contains(error.Message, "~/.ssh/id_rsa");
            StringAssert.Contains(error.Message, "~/.ssh/id_ed25519");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_KEY_DIR", previous);
        }
    }

    private string NewKeyDirectory()
    {
        string directory = Path.Combine(_directory, "keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("SSH_KEY_DIR", directory);
        return directory;
    }

    private static AuthRequest DefaultKeyAuth() => new()
    {
        Kind = AuthKind.Key,
        KeyPath = string.Empty,
    };

    [TestMethod]
    public async Task Key_refusal_names_the_key_file()
    {
        // The fixture only authorizes sshtest; an unknown user gets the same
        // permission-denied path as an unauthorized key and the message names
        // the key that was offered.
        SshConnectException? error = await ConnectFailureAsync(
            ModernPort,
            KeyAuth("client_ed25519"),
            user: "ssh-fixture-unknown-user");

        Assert.IsNotNull(error);
        StringAssert.StartsWith(error.Message, "authentication failed");
        StringAssert.Contains(error.Message, "client_ed25519");
    }

    // Per-connection options (PLAN.md 3.4).

    private async Task<(Session Session, ShellCapture Output)> OpenWithOptionsAsync(ConnectOptions options)
    {
        var session = new Session();
        var output = new ShellCapture();
        session.DataReceived += data => output.Append(data.ToArray());
        try
        {
            await session.ConnectAsync(
                $"{PasswordUser}@{TestHost}:{ModernPort}", KeyAuth("client_ed25519"), 120, 40, NewKnownHostsPath(), _ => true, options: options);
            return (session, output);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    [TestMethod]
    public async Task Compression_negotiates_zlib_and_output_survives()
    {
        (Session session, ShellCapture output) = await OpenWithOptionsAsync(new ConnectOptions { Compression = true });
        await using (session)
        {
            Assert.AreEqual("zlib@openssh.com", session.CompressionAlgorithm);
            await WriteAsync(session, "seq 1 200000 | md5sum | cut -c1-8; echo done-$((6*7))\r");
            Assert.IsTrue(await output.WaitForAsync("done-42", TimeSpan.FromSeconds(20)), output.Text);
            // md5 of `seq 1 200000`: the bytes came through zlib intact.
            StringAssert.Contains(output.Text, "0e10426a", output.Text);
        }

        (Session plain, _) = await OpenWithOptionsAsync(new ConnectOptions());
        await using (plain)
        {
            Assert.AreEqual("none", plain.CompressionAlgorithm, "off unless asked for");
        }
    }

    [TestMethod]
    public async Task Environment_is_sent_and_refusals_are_named()
    {
        // The fixture accepts LANG, LC_* and COLORTERM (modern.conf AcceptEnv).
        var options = new ConnectOptions
        {
            Environment = [new("LC_FKSHH", "hello world"), new("FKSHH_REFUSED", "x")],
            KeepAlive = TimeSpan.Zero,
        };
        (Session session, ShellCapture output) = await OpenWithOptionsAsync(options);
        await using (session)
        {
            Assert.AreEqual("FKSHH_REFUSED", string.Join(",", session.RefusedEnvironment));
            Assert.IsTrue(session.ColorTermAdvertised, "COLORTERM is still sent first");
            await WriteAsync(session, "echo \"env-$LC_FKSHH-${FKSHH_REFUSED:-unset}\"\r");
            Assert.IsTrue(await output.WaitForAsync("env-hello world-unset", TimeSpan.FromSeconds(10)), output.Text);
        }
    }

    // Port forwards (PLAN.md 3.5). The server end of a local or dynamic
    // forward is the fixture's own sshd: its banner proves the bytes went
    // through the tunnel.

    private static int FreePort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream)
    {
        var line = new StringBuilder();
        byte[] one = new byte[1];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await stream.ReadAsync(one, timeout.Token) == 1 && one[0] != '\n')
        {
            line.Append((char)one[0]);
        }

        return line.ToString().TrimEnd('\r');
    }

    [TestMethod]
    public async Task Local_and_dynamic_forwards_reach_the_server_side()
    {
        int local = FreePort();
        int socks = FreePort();
        Assert.IsTrue(PortForward.TryParseAll($"L {local}:127.0.0.1:{ModernPort}\nD {socks}", out IReadOnlyList<PortForward> forwards, out _));
        (Session session, _) = await OpenWithOptionsAsync(new ConnectOptions { Forwards = forwards });
        await using (session)
        {
            Assert.AreEqual($"L {local},D {socks}", string.Join(",", session.ActiveForwards));
            Assert.AreEqual(0, session.FailedForwards.Count);

            using (var client = new TcpClient())
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, local);
                StringAssert.StartsWith(await ReadLineAsync(client.GetStream()), "SSH-2.0-OpenSSH", "through L");
            }

            // SOCKS5, no authentication, CONNECT 127.0.0.1:2222 as the server sees it.
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, socks);
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync(new byte[] { 5, 1, 0 });
                byte[] choice = new byte[2];
                await stream.ReadExactlyAsync(choice);
                Assert.AreEqual(0, choice[1], "no authentication");
                await stream.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, ModernPort >> 8, ModernPort & 0xFF });
                byte[] reply = new byte[10];
                await stream.ReadExactlyAsync(reply);
                Assert.AreEqual(0, reply[1], "the SOCKS connect succeeded");
                StringAssert.StartsWith(await ReadLineAsync(stream), "SSH-2.0-OpenSSH", "through D");
            }

            // A burst held open (fkshh.19): every connection is served at once, even one
            // whose accept completed inside another's, and none holds a pool thread for
            // its life. 8 through L and 2 through D: 10 unauthenticated connections, far
            // below the 100 from which the fixture server refuses some (MaxStartups).
            int busyBefore = BusyPoolThreads();
            var held = new List<TcpClient>();
            try
            {
                TcpClient[] burst = [.. Enumerable.Range(0, 8).Select(_ => new TcpClient())];
                held.AddRange(burst);
                await Task.WhenAll(burst.Select(client => client.ConnectAsync(System.Net.IPAddress.Loopback, local)));
                string[] banners = await Task.WhenAll(burst.Select(client => ReadLineAsync(client.GetStream()).WaitAsync(TimeSpan.FromSeconds(10))));
                Assert.IsTrue(banners.All(line => line.StartsWith("SSH-2.0-OpenSSH", StringComparison.Ordinal)), "every connection of an L burst is served while the others stay open");

                TcpClient[] socksBurst = [.. Enumerable.Range(0, 2).Select(_ => new TcpClient())];
                held.AddRange(socksBurst);
                await Task.WhenAll(socksBurst.Select(client => client.ConnectAsync(System.Net.IPAddress.Loopback, socks)));
                string[] socksBanners = await Task.WhenAll(socksBurst.Select(async client =>
                {
                    NetworkStream stream = client.GetStream();
                    await stream.WriteAsync(new byte[] { 5, 1, 0, 5, 1, 0, 1, 127, 0, 0, 1, ModernPort >> 8, ModernPort & 0xFF });
                    byte[] answer = new byte[12];
                    await stream.ReadExactlyAsync(answer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                    return await ReadLineAsync(stream).WaitAsync(TimeSpan.FromSeconds(10));
                }));
                Assert.IsTrue(socksBanners.All(line => line.StartsWith("SSH-2.0-OpenSSH", StringComparison.Ordinal)), "every connection of a D burst is served while the others stay open");

                Assert.IsTrue(BusyPoolThreads() - busyBefore < 4, $"no held forwarded connection holds a pool thread (busy before {busyBefore}, now {BusyPoolThreads()})");
            }
            finally
            {
                held.ForEach(client => client.Dispose());
            }
        }
    }

    /// <summary>
    /// The pool's busy worker threads, the least of five looks 50 ms apart: the test's
    /// own continuations borrow a thread for a moment, a blocked one stays busy.
    /// </summary>
    private static int BusyPoolThreads()
    {
        int least = int.MaxValue;
        for (int look = 0; look < 5; look++)
        {
            ThreadPool.GetMaxThreads(out int most, out _);
            ThreadPool.GetAvailableThreads(out int available, out _);
            least = Math.Min(least, most - available);
            Thread.Sleep(50); // a sampling window, not a wait for a state
        }

        return least;
    }

    [TestMethod]
    public async Task A_remote_forward_brings_a_server_connection_back_here()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int here = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int there = Random.Shared.Next(30000, 40000);
        Task answer = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await accepted.GetStream().WriteAsync("hello-remote\n"u8.ToArray());
            await Task.Delay(500);
        });

        Assert.IsTrue(PortForward.TryParseAll($"R {there}:127.0.0.1:{here}", out IReadOnlyList<PortForward> forwards, out _));
        (Session session, ShellCapture output) = await OpenWithOptionsAsync(new ConnectOptions { Forwards = forwards });
        await using (session)
        {
            Assert.AreEqual($"R {there}", string.Join(",", session.ActiveForwards), string.Join(",", session.FailedForwards));
            await WriteAsync(session, $"exec 3<>/dev/tcp/127.0.0.1/{there} && head -c 12 <&3; echo; echo r-$((20+1))\r");
            Assert.IsTrue(await output.WaitForAsync("r-21", TimeSpan.FromSeconds(10)), output.Text);
            StringAssert.Contains(output.Text, "hello-remote");
            await answer.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestMethod]
    public async Task A_forward_that_cannot_listen_is_named_and_the_session_stays()
    {
        using var taken = new TcpListener(System.Net.IPAddress.Loopback, 0);
        taken.Start();
        int busy = ((System.Net.IPEndPoint)taken.LocalEndpoint).Port;
        int free = FreePort();
        Assert.IsTrue(PortForward.TryParseAll($"L {busy}:127.0.0.1:22\nL {free}:127.0.0.1:22", out IReadOnlyList<PortForward> forwards, out _));
        (Session session, ShellCapture output) = await OpenWithOptionsAsync(new ConnectOptions { Forwards = forwards });
        await using (session)
        {
            Assert.AreEqual($"L {free}", string.Join(",", session.ActiveForwards));
            Assert.AreEqual(1, session.FailedForwards.Count);
            StringAssert.StartsWith(session.FailedForwards[0], $"L {busy} (");
            await WriteAsync(session, "echo still-$((1+2))\r");
            Assert.IsTrue(await output.WaitForAsync("still-3", TimeSpan.FromSeconds(10)), output.Text);
        }
    }

    [TestMethod]
    public async Task A_refused_target_is_named_and_cleared_by_a_good_connection()
    {
        int refusedPort = FreePort();
        Assert.IsTrue(PortForward.TryParse($"L {refusedPort}:127.0.0.1:1", out PortForward? refused), "the forward parses");
        (Session session, _) = await OpenWithOptionsAsync(new ConnectOptions { Forwards = [refused] });
        await using (session)
        {
            Assert.AreEqual(1, session.Forwards.Count);
            Assert.AreEqual(ForwardStatus.Listening, session.Forwards[0].Status);

            using (var client = new TcpClient())
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, refusedPort);
                await AppDriver.WaitAsync(
                    () => session.Forwards is [{ Status: ForwardStatus.Refused, Reason.Length: > 0 }],
                    TimeSpan.FromSeconds(10),
                    "the refused target");
            }

            Assert.IsTrue(session.RemoveForward(refused), "the refused forward is removed");
            int goodPort = FreePort();
            Assert.IsTrue(PortForward.TryParse($"L {goodPort}:127.0.0.1:{ModernPort}", out PortForward? good), "the good forward parses");
            Assert.IsNull(session.AddForward(good), "adding the good forward succeeds");
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, goodPort);
                StringAssert.StartsWith(await ReadLineAsync(client.GetStream()), "SSH-2.0-OpenSSH", "through the added forward");
            }

            await AppDriver.WaitAsync(
                () => session.Forwards is [{ Status: ForwardStatus.Listening }],
                TimeSpan.FromSeconds(10),
                "the good connection to clear the refusal");
        }
    }

    [TestMethod]
    public async Task Many_refused_connections_name_the_forward_once()
    {
        int refusedPort = FreePort();
        Assert.IsTrue(PortForward.TryParse($"L {refusedPort}:127.0.0.1:1", out PortForward? refused), "the forward parses");
        (Session session, _) = await OpenWithOptionsAsync(new ConnectOptions { Forwards = [refused] });
        await using (session)
        {
            Assert.AreEqual(1, session.Forwards.Count);
            var clients = new List<TcpClient>();
            try
            {
                for (int i = 0; i < 20; i++)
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

                // SSH.NET closes the client socket before it raises the forward's
                // Exception; the last RequestReceived can clear it again first.
                await AppDriver.WaitAsync(
                    () => session.Forwards.Any(forward => forward.Status == ForwardStatus.Refused),
                    TimeSpan.FromSeconds(5),
                    "the forward reads Refused");
                Assert.AreEqual(1, session.Forwards.Count, "one entry for the forward");
            }
            finally
            {
                foreach (TcpClient client in clients)
                {
                    client.Dispose();
                }
            }
        }
    }

    [TestMethod]
    public async Task A_local_forward_added_while_connected_carries_traffic_and_removing_closes_it()
    {
        int port = FreePort();
        Assert.IsTrue(PortForward.TryParse($"L {port}:127.0.0.1:{ModernPort}", out PortForward? local), "the forward parses");
        (Session session, _) = await OpenWithOptionsAsync(new ConnectOptions());
        await using (session)
        {
            Assert.IsNull(session.AddForward(local), "adding it succeeds");
            Assert.AreEqual(ForwardStatus.Listening, session.Forwards.Single().Status);
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
                StringAssert.StartsWith(await ReadLineAsync(client.GetStream()), "SSH-2.0-OpenSSH", "through the added forward");
            }

            Assert.IsTrue(session.RemoveForward(local), "removing it succeeds");
            Assert.AreEqual(0, session.Forwards.Count);
            using var refused = new TcpClient();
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
    }

    [TestMethod]
    public async Task Adding_a_taken_port_is_refused_and_changes_nothing()
    {
        using var held = new TcpListener(System.Net.IPAddress.Loopback, 0);
        held.Start();
        int taken = ((System.Net.IPEndPoint)held.LocalEndpoint).Port;
        Assert.IsTrue(PortForward.TryParse($"L {taken}:127.0.0.1:{ModernPort}", out PortForward? takenForward), "the taken forward parses");

        (Session session, _) = await OpenWithOptionsAsync(new ConnectOptions());
        await using (session)
        {
            string? reason = session.AddForward(takenForward);
            Assert.IsFalse(string.IsNullOrEmpty(reason), "a port already taken here is refused");
            Assert.AreEqual(0, session.Forwards.Count, "nothing was added");

            int free = FreePort();
            Assert.IsTrue(PortForward.TryParse($"L {free}:127.0.0.1:{ModernPort}", out PortForward? freeForward), "the free forward parses");
            Assert.IsNull(session.AddForward(freeForward), "the first add succeeds");
            Assert.AreEqual($"already forwarded: L {free}", session.AddForward(freeForward), "the same forward twice is refused");
            Assert.AreEqual(1, session.Forwards.Count, "still one forward");
            Assert.IsTrue(session.RemoveForward(freeForward));
        }
    }

    [TestMethod]
    public async Task A_local_and_a_remote_forward_may_use_the_same_port_number()
    {
        int port = FreePort();
        int here = FreePort();
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, here);
        listener.Start();
        Task answer = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await accepted.GetStream().WriteAsync("hello-remote\n"u8.ToArray());
            await Task.Delay(200);
        });

        Assert.IsTrue(PortForward.TryParse($"L {port}:127.0.0.1:{ModernPort}", out PortForward? local), "the local forward parses");
        Assert.IsTrue(PortForward.TryParse($"R {port}:127.0.0.1:{here}", out PortForward? remote), "the remote forward parses");
        (Session session, ShellCapture output) = await OpenWithOptionsAsync(new ConnectOptions());
        await using (session)
        {
            Assert.IsNull(session.AddForward(local), "the local forward starts");
            Assert.IsNull(session.AddForward(remote), "the remote forward listens on the server, not on this machine");
            Assert.AreEqual(2, session.Forwards.Count);

            using (var client = new TcpClient())
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
                StringAssert.StartsWith(await ReadLineAsync(client.GetStream()), "SSH-2.0-OpenSSH", "through L");
            }

            await WriteAsync(session, $"exec 3<>/dev/tcp/127.0.0.1/{port} && head -c 12 <&3; echo; echo r-$((20+1))\r");
            Assert.IsTrue(await output.WaitForAsync("r-21", TimeSpan.FromSeconds(10)), output.Text);
            StringAssert.Contains(output.Text, "hello-remote", "through R");
            await answer.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // Proxies (PLAN.md 3.8). SOCKS goes through this app's own dynamic forward
    // from a first session; HTTP through HttpConnectProxy. Both end at the
    // fixture's sshd, whose host key is still checked under the target's name.

    private async Task<(Session Session, ShellCapture Output)> OpenThroughProxyAsync(string proxy, string? proxyPassword = null, string? knownHosts = null)
    {
        Assert.IsTrue(ProxySetting.TryParse(proxy, out ProxySetting? setting, out string error), error);
        var session = new Session();
        var output = new ShellCapture();
        session.DataReceived += data => output.Append(data.ToArray());
        AuthRequest auth = KeyAuth("client_ed25519");
        auth.ProxyPassword = proxyPassword;
        try
        {
            await session.ConnectAsync(
                $"{PasswordUser}@{TestHost}:{ModernPort}", auth, 120, 40, knownHosts ?? NewKnownHostsPath(), _ => true,
                options: new ConnectOptions { Proxy = setting });
            return (session, output);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    [TestMethod]
    [DataRow("socks5")]
    [DataRow("socks4")]
    public async Task A_socks_proxy_carries_the_connection(string scheme)
    {
        int socks = FreePort();
        Assert.IsTrue(PortForward.TryParseAll($"D {socks}", out IReadOnlyList<PortForward> forwards, out _));
        (Session first, _) = await OpenWithOptionsAsync(new ConnectOptions { Forwards = forwards });
        await using (first)
        {
            // FreePort's port can be taken by another process before the forward
            // binds it (the acceptance suite runs alongside). Then the proxy below
            // would talk to whatever holds the port; say so instead.
            Assert.AreEqual(0, first.FailedForwards.Count, $"the dynamic forward did not bind: {string.Join("; ", first.FailedForwards)}");
            string knownHosts = NewKnownHostsPath();
            (Session session, ShellCapture output) = await OpenThroughProxyAsync($"{scheme}://127.0.0.1:{socks}", knownHosts: knownHosts);
            await using (session)
            {
                await WriteAsync(session, "echo via-$((3*3))\r");
                Assert.IsTrue(await output.WaitForAsync("via-9", TimeSpan.FromSeconds(10)), output.Text);
            }

            StringAssert.StartsWith(File.ReadAllText(knownHosts), $"[{TestHost}]:{ModernPort} ", "the target's name, not the proxy's");
        }
    }

    [TestMethod]
    public async Task An_http_proxy_with_a_password_carries_the_connection_and_a_wrong_one_is_named()
    {
        using var proxy = new HttpConnectProxy("proxyuser", "proxy-secret");
        (Session session, ShellCapture output) = await OpenThroughProxyAsync($"http://proxyuser@127.0.0.1:{proxy.Port}", "proxy-secret");
        await using (session)
        {
            Assert.AreEqual($"{TestHost}:{ModernPort}", proxy.LastTarget);
            await WriteAsync(session, "echo http-$((4*4))\r");
            Assert.IsTrue(await output.WaitForAsync("http-16", TimeSpan.FromSeconds(10)), output.Text);
        }

        SshConnectException? refused = await Assert.ThrowsExactlyAsync<SshConnectException>(
            () => OpenThroughProxyAsync($"http://proxyuser@127.0.0.1:{proxy.Port}", "wrong"));
        StringAssert.StartsWith(refused.Message, $"proxy http 127.0.0.1:{proxy.Port}: ");
        StringAssert.Contains(refused.Message, "407");
        Assert.IsFalse(refused.Retryable, "a refused proxy password is not retried");
    }

    [TestMethod]
    public async Task An_unreachable_proxy_is_named_and_retryable()
    {
        int nobody = FreePort();
        SshConnectException? down = await Assert.ThrowsExactlyAsync<SshConnectException>(
            () => OpenThroughProxyAsync($"socks5://127.0.0.1:{nobody}"));
        Assert.AreEqual($"proxy: connection refused by [127.0.0.1]:{nobody}", down.Message);
        Assert.IsTrue(down.Retryable);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task A_proxy_with_a_password_carries_the_nearest_jump_host(int hops)
    {
        using var proxy = new HttpConnectProxy("proxyuser", "proxy-secret");
        Assert.IsTrue(ProxySetting.TryParse($"http://proxyuser@127.0.0.1:{proxy.Port}", out ProxySetting? setting, out string error), error);
        JumpHost Chain() => hops == 1
            ? new JumpHost("near", $"{PasswordUser}@{TestHost}:{ModernPort}", KeyAuth("client_ed25519"))
            : new JumpHost("mid", $"{PasswordUser}@{TestHost}:{ModernPort}", KeyAuth("client_ed25519"),
                new JumpHost("near", $"{PasswordUser}@{TestHost}:{ModernPort}", KeyAuth("client_ed25519")));

        AuthRequest auth = PasswordAuth();
        auth.ProxyPassword = "proxy-secret";
        var session = new Session();
        var output = new ShellCapture();
        session.DataReceived += data => output.Append(data.ToArray());
        await using (session)
        {
            await session.ConnectAsync(
                $"{PasswordUser}@{TestHost}:{KeyboardPort}", auth, 120, 40, NewKnownHostsPath(), _ => true,
                options: new ConnectOptions { Proxy = setting, Jump = Chain() });
            Assert.AreEqual($"{TestHost}:{ModernPort}", proxy.LastTarget, "the nearest hop is dialled through the proxy");
            await WriteAsync(session, "echo chained-$((6*7))\r");
            Assert.IsTrue(await output.WaitForAsync("chained-42", TimeSpan.FromSeconds(10)), output.Text);
        }

        AuthRequest refusedAuth = PasswordAuth();
        refusedAuth.ProxyPassword = "wrong";
        var refusing = new Session();
        await using (refusing)
        {
            SshConnectException refused = await Assert.ThrowsExactlyAsync<SshConnectException>(
                () => refusing.ConnectAsync(
                    $"{PasswordUser}@{TestHost}:{KeyboardPort}", refusedAuth, 120, 40, NewKnownHostsPath(), _ => true,
                    options: new ConnectOptions { Proxy = setting, Jump = Chain() }));
            StringAssert.StartsWith(refused.Message, $"jump host near: proxy http 127.0.0.1:{proxy.Port}: ");
            StringAssert.Contains(refused.Message, "407");
            Assert.IsFalse(refused.Retryable, "a refused proxy password is not retried");
        }
    }

    /// <summary>
    /// The plain password the target's login closure still holds: the password
    /// method's delegate keeps the closure for the connection's life.
    /// </summary>
    private static string? LastPasswordHeldBy(Session session)
    {
        const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var client = (Renci.SshNet.SshClient)typeof(Session).GetField("_client", Instance)!.GetValue(session)!;
        foreach (Renci.SshNet.AuthenticationMethod method in client.ConnectionInfo.AuthenticationMethods)
        {
            if (method.GetType().GetField("_askPassword", Instance)?.GetValue(method) is Delegate { Target: { } closure } &&
                closure.GetType().GetField("lastPassword") is { } field)
            {
                return (string?)field.GetValue(closure);
            }
        }

        Assert.Fail("no password method holds the login's closure");
        return null;
    }

    [TestMethod]
    public async Task Login_secrets_leave_the_requests_once_the_login_has_finished()
    {
        using var proxy = new HttpConnectProxy("proxyuser", "proxy-secret");
        Assert.IsTrue(ProxySetting.TryParse($"http://proxyuser@127.0.0.1:{proxy.Port}", out ProxySetting? setting, out string error), error);
        AuthRequest jumpAuth = KeyAuth("client_ed25519_enc", Passphrase);
        AuthRequest auth = PasswordAuth();
        auth.ProxyPassword = "proxy-secret";
        var session = new Session();
        await using (session)
        {
            await session.ConnectAsync(
                $"{PasswordUser}@{TestHost}:{ModernPort}", auth, 120, 40, NewKnownHostsPath(), _ => true,
                options: new ConnectOptions { Proxy = setting, Jump = new JumpHost("jump", $"{PasswordUser}@{TestHost}:{ModernPort}", jumpAuth) });

            Assert.IsNull(auth.Password, "the target's password");
            Assert.IsNull(auth.ProxyPassword, "the proxy password");
            Assert.IsNull(jumpAuth.Passphrase, "the jump key's passphrase");
            Assert.IsNull(LastPasswordHeldBy(session), "the login's own last plain copy of the password");
            Assert.AreEqual(Password, session.PasswordUsed?.Reveal(), "Duplicate and reconnect still have the password, encrypted");
            Assert.AreEqual(Passphrase, session.JumpPassphraseUsed?.Reveal(), "and the jump key's passphrase");
        }

        // Asserted before DisposeAsync, which forgets every request's secrets anyway.
        AuthRequest refused = PasswordAuth("not-the-password");
        var refusing = new Session();
        await using (refusing)
        {
            _ = await Assert.ThrowsExactlyAsync<SshConnectException>(
                () => refusing.ConnectAsync($"{PasswordUser}@{TestHost}:{ModernPort}", refused, 120, 40, NewKnownHostsPath(), _ => true));
            Assert.IsNull(refused.Password, "a refused login keeps no plain password either");
        }
    }

    // Jump hosts (PLAN.md 3.9): 2222 (key) carries the way to 2223
    // (keyboard-interactive password), each with its own host-key check.

    private async Task<SshConnectException?> JumpFailureAsync(int targetPort, AuthRequest jumpAuth)
    {
        Session? session = null;
        try
        {
            session = new Session();
            await session.ConnectAsync(
                $"{PasswordUser}@{TestHost}:{targetPort}", PasswordAuth(), 120, 40, NewKnownHostsPath(), _ => true,
                options: new ConnectOptions { Jump = new JumpHost("jump", $"{PasswordUser}@{TestHost}:{ModernPort}", jumpAuth) });
            return null;
        }
        catch (SshConnectException ex)
        {
            return ex;
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
        }
    }

    /// <summary>Asks the server for a reply and waits for it.</summary>
    private static async Task AnsweredRoundTripAsync(Session session)
    {
        session.MeasureRoundTrip();
        for (int i = 0; i < 100 && session.RoundTrip is null; i++)
        {
            await Task.Delay(50);
        }

        Assert.IsNotNull(session.RoundTrip, "the server answers the round-trip request");
    }

    [TestMethod]
    public async Task A_jump_host_carries_the_connection_and_both_host_keys_are_checked()
    {
        string knownHosts = NewKnownHostsPath();
        var asked = new List<string>();
        var session = new Session();
        var output = new ShellCapture();
        session.DataReceived += data => output.Append(data.ToArray());
        await using (session)
        {
            await session.ConnectAsync(
                $"{PasswordUser}@{TestHost}:{KeyboardPort}", PasswordAuth(), 120, 40, knownHosts,
                question => { asked.Add(Session.DisplayHost(question.Host, question.Port)); return true; },
                options: new ConnectOptions { Jump = new JumpHost("jump", $"{PasswordUser}@{TestHost}:{ModernPort}", KeyAuth("client_ed25519")) });

            Assert.AreEqual("jump", session.JumpDisplay);
            await AnsweredRoundTripAsync(session);
            Assert.AreEqual(string.Empty, session.RoundTripTo, "measured the whole way, not to the jump host");
            CollectionAssert.AreEqual(
                new[] { $"[{TestHost}]:{ModernPort}", $"[{TestHost}]:{KeyboardPort}" }, asked,
                "the jump host's key first, then the target's under its own name");
            await WriteAsync(session, "echo jumped-$((5+5))\r");
            Assert.IsTrue(await output.WaitForAsync("jumped-10", TimeSpan.FromSeconds(10)), output.Text);
        }

        string[] lines = File.ReadAllLines(knownHosts);
        Assert.AreEqual(2, lines.Length, string.Join("\n", lines));
        StringAssert.StartsWith(lines[1], $"[{TestHost}]:{KeyboardPort} ", "not the tunnel's 127.0.0.1 port");
    }

    [TestMethod]
    public async Task A_tunnel_forwards_a_local_port_through_a_jump_host()
    {
        var jump = new JumpHost(
            "modern",
            $"{PasswordUser}@{TestHost}:{ModernPort}",
            new AuthRequest { Kind = AuthKind.Key, KeyPath = KeyPath("client_ed25519") });
        var tunnel = new Session();
        bool tunnelLost = false;
        tunnel.TunnelLost += _ => tunnelLost = true;
        int port;
        try
        {
            port = await tunnel.OpenTunnelAsync(
                jump,
                "127.0.0.1",
                KeyboardPort,
                Path.Combine(_directory, "known_hosts"),
                _ => true);

            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", port);
            using var reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
            string? banner = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsNotNull(banner, "the tunnel forwarded the kbd sshd's banner");
            StringAssert.StartsWith(banner, "SSH-2.0-");

            // Another program on this PC: Windows PowerShell connects to the tunnel and
            // reads. It must get nothing through (V4); this test's own client above did.
            string script =
                $"$c = [Net.Sockets.TcpClient]::new('127.0.0.1', {port}); $s = $c.GetStream(); $s.ReadTimeout = 10000; " +
                "$b = [byte[]]::new(64); try { $n = $s.Read($b, 0, 64) } catch { $n = -1 }; \"read=$n\"";
            var start = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script])
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process other = Process.Start(start) ?? throw new AssertFailedException("powershell did not start");
            string printed = (await other.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30))).Trim();
            Match read = Regex.Match(printed, @"read=(-?\d+)");
            Assert.IsTrue(read.Success, $"the other process said: {printed}");
            Assert.IsTrue(int.Parse(read.Groups[1].Value, CultureInfo.InvariantCulture) <= 0, $"another process gets nothing through the tunnel: {printed}");
        }
        finally
        {
            await tunnel.DisposeAsync();
        }

        for (int i = 0; i < 20 && PortIsOpen("127.0.0.1", port); i++)
        {
            await Task.Delay(100);
        }

        Assert.IsFalse(PortIsOpen("127.0.0.1", port), "disposing the session closes the tunnel");
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.IsFalse(tunnelLost, "disposing a healthy tunnel is not a lost jump connection");
    }

    [TestMethod]
    public async Task A_dropped_jump_connection_reports_the_tunnel_lost()
    {
        await using var relay = new TcpRelay(TestHost, ModernPort);
        string[] hostKey = File.ReadAllText(Path.Combine(OutDirectory, "host_ed25519.pub"))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.IsTrue(hostKey.Length >= 2, "the fixture's ed25519 public key has a type and a blob");
        string knownHosts = NewKnownHostsPath($"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        var jump = new JumpHost(
            "modern",
            $"{PasswordUser}@127.0.0.1:{relay.Port}",
            new AuthRequest { Kind = AuthKind.Key, KeyPath = KeyPath("client_ed25519") });
        var tunnel = new Session();
        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int raised = 0;
        tunnel.TunnelLost += reason =>
        {
            Interlocked.Increment(ref raised);
            lost.TrySetResult(reason);
        };
        int port;
        try
        {
            port = await tunnel.OpenTunnelAsync(
                jump,
                "127.0.0.1",
                KeyboardPort,
                knownHosts,
                _ => true);

            relay.StopListening();
            relay.Drop();
            string reason = string.Empty;
            bool reported = true;
            try
            {
                reason = await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                reported = false;
            }

            Assert.IsTrue(reported, "TunnelLost is raised within 5 s of the jump connection dropping");
            Assert.IsFalse(string.IsNullOrWhiteSpace(reason), "the lost tunnel names a reason");
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.AreEqual(1, Volatile.Read(ref raised), "TunnelLost is raised exactly once");
        }
        finally
        {
            await tunnel.DisposeAsync();
        }

        for (int i = 0; i < 20 && PortIsOpen("127.0.0.1", port); i++)
        {
            await Task.Delay(100);
        }

        Assert.IsFalse(PortIsOpen("127.0.0.1", port), "the tunnel port closes within 2 s of disposing the session");
    }

    [TestMethod]
    public async Task A_target_the_jump_host_cannot_reach_is_named_and_retryable()
    {
        SshConnectException? error = await JumpFailureAsync(2299, KeyAuth("client_ed25519"));
        Assert.IsNotNull(error);
        StringAssert.StartsWith(error.Message, $"jump host jump could not reach [{TestHost}]:2299: connect failed");
        Assert.IsTrue(error.Retryable);
    }

    [TestMethod]
    public async Task An_encrypted_jump_key_says_a_jump_host_cannot_ask()
    {
        SshConnectException? error = await JumpFailureAsync(KeyboardPort, KeyAuth("client_ed25519_enc"));
        Assert.IsNotNull(error);
        StringAssert.StartsWith(error.Message, "jump host jump: its key ");
        StringAssert.EndsWith(error.Message, " is encrypted, and a jump host cannot ask for the passphrase");
    }

    [TestMethod]
    public async Task A_refused_jump_host_login_is_named_and_not_retried()
    {
        SshConnectException? error = await JumpFailureAsync(KeyboardPort, PasswordAuth("definitely-wrong"));
        Assert.IsNotNull(error);
        Assert.AreEqual("jump host jump: authentication failed: the server refused the password", error.Message);
        Assert.IsFalse(error.Retryable);
    }

    // Certificates (PLAN.md 2.3): keys certified by the fixture's user CA and
    // not in authorized_keys, so only the certificate can log them in.

    /// <summary>
    /// The SHA256 fingerprint sshd logs for an OpenSSH certificate's key: the
    /// plain public key blob, which the certificate carries type-specifically.
    /// </summary>
    private static string CertificateKeyFingerprint(string certificatePath)
    {
        string[] parts = File.ReadAllText(certificatePath).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        byte[] certificate = Convert.FromBase64String(parts[1]);
        int offset = 0;
        string certificateType = Encoding.ASCII.GetString(ReadSshField(certificate, ref offset));
        _ = ReadSshField(certificate, ref offset); // nonce
        string keyType = certificateType[..certificateType.IndexOf("-cert-v01@openssh.com", StringComparison.Ordinal)];
        List<byte> key = [.. SshField(Encoding.ASCII.GetBytes(keyType))];
        key.AddRange(SshField(ReadSshField(certificate, ref offset)));
        if (certificateType.StartsWith("ssh-rsa-cert-", StringComparison.Ordinal))
        {
            // An RSA certificate carries the exponent and modulus as two mpints.
            key.AddRange(SshField(ReadSshField(certificate, ref offset)));
        }

        return KnownHosts.Fingerprint([.. key]);
    }

    private static byte[] ReadSshField(byte[] data, ref int offset)
    {
        int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset, 4));
        offset += 4;
        byte[] value = data[offset..(offset + length)];
        offset += length;
        return value;
    }

    private static byte[] SshField(byte[] value)
    {
        byte[] field = new byte[4 + value.Length];
        BinaryPrimitives.WriteInt32BigEndian(field, value.Length);
        value.CopyTo(field, 4);
        return field;
    }

    [TestMethod]
    [DataRow("client_cert_ed25519", "ED25519-CERT")]
    [DataRow("client_cert_rsa", "RSA-CERT")]
    public async Task A_certificate_next_to_the_key_logs_in(string keyName, string logType)
    {
        long logOffset = FixtureHost.LogLength("modern.log");
        string fingerprint = CertificateKeyFingerprint(KeyPath(keyName + "-cert.pub"));
        (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, KeyAuth(keyName));
        await using (session)
        {
            await WriteAsync(session, "echo cert-$((8+1))\r");
            Assert.IsTrue(await output.WaitForAsync("cert-9", TimeSpan.FromSeconds(10)), output.Text);
        }

        // modern.conf accepts rsa-sha2-512-cert-v01 and not ssh-rsa-cert-v01:
        // the RSA certificate signed with SHA-512.
        string log = FixtureHost.ReadLog("modern.log", logOffset);
        string accepted = log.Split('\n').Last(line =>
            line.Contains("Accepted publickey for sshtest", StringComparison.Ordinal)
            && line.Contains(fingerprint, StringComparison.Ordinal));
        StringAssert.Contains(accepted, $" {logType} ");
        StringAssert.Contains(accepted, "ID fkshh-fixture");
    }

    [TestMethod]
    public async Task A_certificate_for_another_principal_is_refused()
    {
        SshConnectException? error = await ConnectFailureAsync(ModernPort, KeyAuth("client_cert_other"));
        Assert.IsNotNull(error);
        StringAssert.StartsWith(error.Message, "authentication failed: the server refused the key ");

        // A refused RSA certificate goes through all that its key offers, in SSH.NET's order, the plain rsa-sha2-256
        // last; modern.conf takes neither rsa-sha2-256 form, so sshd names both, and would name an SHA-1 one between them.
        long logOffset = FixtureHost.LogLength("modern.log");
        Assert.IsNotNull(await ConnectFailureAsync(ModernPort, KeyAuth("client_cert_rsa"), user: "sshtest2fa"));

        // So does an RSA key whose passphrase is asked for.
        string encrypted = Path.Combine(_directory, "id_rsa_encrypted");
        using (var rsa = System.Security.Cryptography.RSA.Create(3072))
        {
            File.WriteAllText(encrypted, rsa.ExportEncryptedPkcs8PrivateKeyPem(
                Passphrase,
                new System.Security.Cryptography.PbeParameters(System.Security.Cryptography.PbeEncryptionAlgorithm.Aes256Cbc, System.Security.Cryptography.HashAlgorithmName.SHA256, 1000)));
        }

        int asked = 0;
        var askedFor = new AuthRequest { Kind = AuthKind.Key, KeyPath = encrypted, AskPassphrase = (_, _) => ++asked == 1 ? Passphrase : null };
        SshConnectException? refused = await ConnectFailureAsync(ModernPort, askedFor);
        Assert.IsNotNull(refused);
        StringAssert.StartsWith(refused.Message, "authentication failed: the server refused the key ");
        Assert.AreEqual(1, asked, "the passphrase was asked for");

        string log = string.Empty;
        var wait = Stopwatch.StartNew();
        while (log.Split("signature algorithm rsa-sha2-256 not in").Length < 3 && wait.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
            log = FixtureHost.ReadLog("modern.log", logOffset);
        }

        Assert.IsTrue(log.Split("signature algorithm rsa-sha2-256 not in").Length >= 3, "both keys' last offers are in the log:\n" + log);
        StringAssert.Contains(log, "signature algorithm rsa-sha2-256-cert-v01@openssh.com not in", "and the certificate's");
        Assert.IsFalse(log.Contains("signature algorithm ssh-rsa", StringComparison.Ordinal), "offered with a SHA-1 signature:\n" + log);
    }

    [TestMethod]
    public async Task A_certificate_for_another_key_is_named()
    {
        File.Copy(KeyPath("client_cert_other"), Path.Combine(_directory, "id_mixed"));
        File.Copy(KeyPath("client_cert_ed25519-cert.pub"), Path.Combine(_directory, "id_mixed-cert.pub"));
        SshConnectException? error = await ConnectFailureAsync(ModernPort, new AuthRequest { Kind = AuthKind.Key, KeyPath = Path.Combine(_directory, "id_mixed") });
        Assert.IsNotNull(error);
        StringAssert.EndsWith(error.Message, "id_mixed-cert.pub does not certify " + Path.Combine(_directory, "id_mixed"));
    }

    // The agent (PLAN.md 2.3): TestAgent on its own pipe, named in SSH_AUTH_SOCK
    // for the test's duration; never the user's agent.

    private static async Task<T> WithAgentPipeAsync<T>(string pipe, Func<Task<T>> body)
    {
        string? before = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", pipe);
        try
        {
            return await body();
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", before);
        }
    }

    private static AuthRequest AgentAuth() => new() { Kind = AuthKind.Agent };

    [TestMethod]
    [DataRow("client_ed25519", null, "ssh-ed25519")]
    [DataRow("client_rsa3072", null, "rsa-sha2-512")]
    [DataRow("client_cert_ed25519", "client_cert_ed25519-cert.pub", "ssh-ed25519-cert-v01@openssh.com")]
    public async Task Agent_keys_log_in_and_sign_with_sha2(string keyName, string? certificate, string signedWith)
    {
        using var agent = new TestAgent(certificate is null
            ? new Renci.SshNet.PrivateKeyFile(KeyPath(keyName))
            : new Renci.SshNet.PrivateKeyFile(KeyPath(keyName), null, KeyPath(certificate)));
        bool echoed = await WithAgentPipeAsync(agent.PipePath, async () =>
        {
            (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, AgentAuth());
            await using (session)
            {
                await WriteAsync(session, "echo agent-$((2+5))\r");
                return await output.WaitForAsync("agent-7", TimeSpan.FromSeconds(10));
            }
        });

        Assert.IsTrue(echoed);
        Assert.AreEqual(signedWith, agent.Signed.Last(), "modern accepts only SHA-2 RSA signatures");
    }

    [TestMethod]
    public async Task No_agent_an_empty_one_and_refused_keys_say_so()
    {
        SshConnectException? none = await WithAgentPipeAsync($@"\\.\pipe\fkshh-no-agent-{Guid.NewGuid():N}",
            () => ConnectFailureAsync(ModernPort, AgentAuth()));
        StringAssert.StartsWith(none!.Message, @"no SSH agent at \\.\pipe\fkshh-no-agent-");

        using (var empty = new TestAgent())
        {
            SshConnectException? error = await WithAgentPipeAsync(empty.PipePath, () => ConnectFailureAsync(ModernPort, AgentAuth()));
            Assert.AreEqual("the SSH agent has no keys · add one with ssh-add", error!.Message);
        }

        // client_cert_other's plain key is in no authorized_keys.
        using (var stranger = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_cert_other"))))
        {
            SshConnectException? error = await WithAgentPipeAsync(stranger.PipePath, () => ConnectFailureAsync(ModernPort, AgentAuth()));
            Assert.AreEqual(
                "authentication failed: the server refused every key in the agent · add your public key to ~/.ssh/authorized_keys there, or set the session to password",
                error!.Message);
        }
    }

    // Agent forwarding (PLAN.md 3.10): the server reaches TestAgent through the session.

    [TestMethod]
    public async Task A_scoped_agent_offers_only_the_sessions_key()
    {
        using var agent = new TestAgent(
            new Renci.SshNet.PrivateKeyFile(KeyPath("client_ed25519")),
            new Renci.SshNet.PrivateKeyFile(KeyPath("client_rsa3072")));
        await WithAgentPipeAsync(agent.PipePath, async () =>
        {
            (Session session, ShellCapture output) = await OpenShellAsync(
                ModernPort,
                AgentAuth(),
                options: new ConnectOptions { ForwardAgent = true });
            // The original's question says yes and counts: a sign question that
            // goes to it by mistake still signs, so the count assertions below
            // fail on their own and not at a refused hop (F12-1).
            int originalAsked = 0;
            Func<SignQuestion, bool> originalAsker = _ =>
            {
                originalAsked++;
                return true;
            };
            session.AgentSignQuestion = originalAsker;
            await using (session)
            {
                Assert.IsTrue(session.AgentForwarded);
                Assert.IsNotNull(session.AuthenticatedKeyBlob);
                await WriteAsync(session, "ssh-add -L; echo listed-$((1+1)); ssh-add -D; echo removed-$((2+2))\r");
                Assert.IsTrue(await output.WaitForAsync("removed-4", TimeSpan.FromSeconds(15)), output.Text);
                string listed = output.Text;
                Assert.AreEqual(1, listed.Split('\n').Count(line => line.Contains("ssh-ed25519", StringComparison.Ordinal) || line.Contains("ssh-rsa", StringComparison.Ordinal)), "one forwarded identity");
                StringAssert.Contains(listed, "Failed to remove all identities");

                Session? shared = session.OpenSharedShell(120, 40, out string? refusal);
                Assert.IsNotNull(shared, refusal);
                await using (shared)
                {
                    var sharedOut = new ShellCapture();
                    shared.DataReceived += data => sharedOut.Append(data.ToArray());
                    shared.StartSharedShell();
                    await WriteAsync(shared, "ssh-add -L; echo shared-$((4+5))\r");
                    Assert.IsTrue(await sharedOut.WaitForAsync("shared-9", TimeSpan.FromSeconds(15)), sharedOut.Text);
                    Assert.AreEqual(
                        1,
                        sharedOut.Text.Split('\n').Count(line => line.Contains("ssh-ed25519", StringComparison.Ordinal) || line.Contains("ssh-rsa", StringComparison.Ordinal)),
                        "the shared shell's agent offers the session's key");

                    await WriteAsync(session, "ssh-add -L >/dev/null; echo still-$((5+6))\r");
                    Assert.IsTrue(await output.WaitForAsync("still-11", TimeSpan.FromSeconds(15)), "the connection survives both shells' agent channels");
                    Assert.IsTrue(session.IsConnected);

                    // Closing a copy leaves the original's connection working
                    // (the check T-8 says had moved away from this place).
                    Session? closedCopy = session.OpenSharedShell(120, 40, out string? closedRefusal);
                    Assert.IsNotNull(closedCopy, closedRefusal);
                    await using (closedCopy)
                    {
                        closedCopy.StartSharedShell();
                    }

                    await WriteAsync(session, "echo after-copy-$((11+12))\r");
                    Assert.IsTrue(
                        await output.WaitForAsync("after-copy-23", TimeSpan.FromSeconds(15)),
                        "the original still works after its copy closed");
                    Assert.IsTrue(session.IsConnected, "the original stays connected after its copy closed");

                    // The connection's sign question goes to the newest tab
                    // that is still alive (vetting A-9/D-4, F12-1). While both
                    // live, the copy registered last and is asked; the
                    // original, registered first, is not.
                    int asked = 0;
                    shared.AgentSignQuestion = question =>
                    {
                        asked++;
                        return true;
                    };
                    string hop =
                        "ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                        $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 ";
                    await WriteAsync(shared, hop + "'echo both-$((6+7))'\r");
                    Assert.IsTrue(
                        await sharedOut.WaitForAsync("both-13", TimeSpan.FromSeconds(20)),
                        $"the copy's shell signs while both tabs live: {sharedOut.Text}");
                    Assert.AreEqual(1, asked, "while both tabs live the newest question, the copy's, is asked");
                    Assert.AreEqual(0, originalAsked, "while both tabs live the first registered, the original, is not asked");

                    // The original asks again, so it is the newest and the
                    // copy the first registered; then it closes, and only the
                    // copy is left to ask.
                    session.AgentSignQuestion = originalAsker;
                    await session.DisposeAsync();
                    await WriteAsync(shared, hop + "'echo copy-$((7+8))'\r");
                    Assert.IsTrue(
                        await sharedOut.WaitForAsync("copy-15", TimeSpan.FromSeconds(20)),
                        $"the copy's shell signs after the original closed: {sharedOut.Text}");
                    Assert.AreEqual(2, asked, "the copy's own question was asked after the original closed");
                    Assert.AreEqual(0, originalAsked, "the closed original was never asked");
                }

                return true;
            }
        });
    }

    [TestMethod]
    public async Task A_key_file_login_scoped_offers_nothing_the_agent_lacks()
    {
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_rsa3072")));
        await WithAgentPipeAsync(agent.PipePath, async () =>
        {
            (Session session, ShellCapture output) = await OpenShellAsync(
                ModernPort,
                KeyAuth("client_ed25519"),
                options: new ConnectOptions { ForwardAgent = true });
            await using (session)
            {
                Assert.IsTrue(session.AgentForwarded);
                await WriteAsync(session, "ssh-add -L; echo none-$((3+3))\r");
                Assert.IsTrue(await output.WaitForAsync("none-6", TimeSpan.FromSeconds(10)), output.Text);
                StringAssert.Contains(output.Text, "The agent has no identities");
                return true;
            }
        });
    }

    [TestMethod]
    public async Task A_forwarded_agent_signs_for_the_server()
    {
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_rsa3072")));
        string text = await WithAgentPipeAsync(agent.PipePath, async () =>
        {
            // Full forwarding on purpose: the session logs in with a key file
            // and the hop uses a different key the agent holds.
            (Session session, ShellCapture output) = await OpenWithOptionsAsync(
                new ConnectOptions { ForwardAgent = true, ForwardAllAgentKeys = true });
            await using (session)
            {
                Assert.IsTrue(session.AgentForwarded);
                Assert.AreEqual(0, session.AgentSignatures, "nothing has signed yet");
                // -n: or ssh could take the next line typed here as its own input.
                // ssh on the server logs in to the server again with the forwarded key
                // (client_rsa3072 is authorised; the session itself used client_ed25519).
                await WriteAsync(session,
                    "ssh-add -l; ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo hop-$((6*7))'\r");
                Assert.IsTrue(await output.WaitForAsync("hop-42", TimeSpan.FromSeconds(20)), output.Text);
                Assert.AreEqual(1, session.AgentSignatures, "one signature was asked for through the forwarded agent");
                await WriteAsync(session,
                    "ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo twice-$((3*9))'\r");
                Assert.IsTrue(await output.WaitForAsync("twice-27", TimeSpan.FromSeconds(20)), output.Text);
                Assert.AreEqual(2, session.AgentSignatures, "the second signature counts too");

                // Asked before each signature (PLAN.md 3.10): a refusal reaches the
                // server's ssh, which fails instead of waiting for an answer, and an
                // allowed one signs. Read as each agent channel opens.
                int asked = 0;
                bool allow = false;

                // A program that is connected already when the setting goes on gets no
                // signature without a question: it takes the key list, waits, then asks.
                await WriteAsync(session,
                    """perl -MSocket -e '$|=1; $SIG{PIPE}="IGNORE"; socket(S,PF_UNIX,SOCK_STREAM,0); connect(S,sockaddr_un($ENV{SSH_AUTH_SOCK})) or die; """ +
                    """sub ask{syswrite S,pack("N/a*",$_[0]); $b=""; read(S,$n,4)==4 and read(S,$b,unpack("N",$n)); $b} """ +
                    """($k)=unpack("x5 N/a*",ask(chr 11)); print "held-",length($k)>99?6*8:0,"\n"; <STDIN>; """ +
                    """$r=ask(chr(13).pack("N/a* N/a* N",$k,"data",4)); print "got-",length($r)," end-",7*7,"\n"'""" + "\r");
                Assert.IsTrue(await output.WaitForAsync("held-48", TimeSpan.FromSeconds(20)), output.Text);
                int before = agent.Signed.Count;
                session.AsksBeforeAgentSigns = () => true;
                session.AgentSignQuestion = _ =>
                {
                    asked++;
                    return allow;
                };
                await WriteAsync(session, "\r");
                Assert.IsTrue(await output.WaitForAsync("end-49", TimeSpan.FromSeconds(20)), output.Text);
                Assert.AreEqual(before, agent.Signed.Count, "a program connected before the setting went on got a signature without a question:\n" + output.Text);
                Assert.AreEqual(1, asked, "it is asked about on the channel that was open already");
                Assert.AreEqual(3, session.AgentSignatures, "and counts");
                await WriteAsync(session,
                    "ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo denied-$((5*5))'; echo after-$((4*4))\r");
                Assert.IsTrue(await output.WaitForAsync("after-16", TimeSpan.FromSeconds(20)), "a refused signature ends the hop:\n" + output.Text);
                Assert.IsFalse(output.Text.Contains("denied-25", StringComparison.Ordinal), "the refused hop never ran");
                Assert.AreEqual(2, asked, "the refusal was asked once");
                Assert.AreEqual(4, session.AgentSignatures, "a refused signature counts");
                allow = true;
                await WriteAsync(session,
                    "ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo allowed-$((6*7))'\r");
                Assert.IsTrue(await output.WaitForAsync("allowed-42", TimeSpan.FromSeconds(20)), output.Text);
                Assert.AreEqual(3, asked, "the allowed signature was asked too");
                Assert.AreEqual(5, session.AgentSignatures);

                // Switched off in Settings while connected (PLAN.md 3.10): the server
                // gets neither the key list nor a signature; switched on again, it does.
                bool on = false;
                session.MayForwardAgent = () => on;
                int from = output.Text.Length;
                int signed = agent.Signed.Count;
                await WriteAsync(session,
                    "ssh-add -l; ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo off-$((3*3))'; echo still-$((5*4))\r");
                Assert.IsTrue(await output.WaitForAsync("still-20", TimeSpan.FromSeconds(20)), output.Text);
                string off = output.Text[from..];
                Assert.IsFalse(off.Contains("fixture (RSA)", StringComparison.Ordinal), "switched off, the server got the key list:\n" + off);
                Assert.IsFalse(off.Contains("off-9", StringComparison.Ordinal), "switched off, the server logged in with the agent's key:\n" + off);
                Assert.AreEqual(signed, agent.Signed.Count, "switched off, the agent signs nothing");
                on = true;
                await WriteAsync(session,
                    "ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo again-$((7*3))'\r");
                Assert.IsTrue(await output.WaitForAsync("again-21", TimeSpan.FromSeconds(20)), "switched on again, it signs:\n" + output.Text);
                return output.Text;
            }
        });

        StringAssert.Contains(text, "fixture (RSA)", "ssh-add -l lists the test agent's key");
        Assert.AreEqual("rsa-sha2-512", agent.Signed.Last(), "the server's ssh signed through the forwarded agent");

        // The scoped mode counts the same: this agent holds the session's own key,
        // so the forwarded channel offers exactly it.
        using var scoped = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_ed25519")));
        await WithAgentPipeAsync(scoped.PipePath, async () =>
        {
            (Session session, ShellCapture output) = await OpenWithOptionsAsync(
                new ConnectOptions { ForwardAgent = true });
            await using (session)
            {
                Assert.IsTrue(session.AgentForwarded);
                Assert.IsTrue(session.AgentForwardedHasKey, "the agent holds the session's key");
                Assert.AreEqual(0, session.AgentSignatures);
                await WriteAsync(session,
                    "ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo hop-$((6*7))'\r");
                Assert.IsTrue(await output.WaitForAsync("hop-42", TimeSpan.FromSeconds(20)), output.Text);
                Assert.AreEqual(1, session.AgentSignatures, "the scoped agent counts its one signature");
                await WriteAsync(session,
                    "ssh -n -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null " +
                    $"-o PreferredAuthentications=publickey -p {ModernPort} sshtest@127.0.0.1 'echo twice-$((3*9))'\r");
                Assert.IsTrue(await output.WaitForAsync("twice-27", TimeSpan.FromSeconds(20)), output.Text);
                Assert.AreEqual(2, session.AgentSignatures, "the second scoped signature counts too");
                Session? copy = session.OpenSharedShell(80, 24, out string? refusal);
                Assert.IsNotNull(copy, refusal);
                copy.StartSharedShell();
                await using (copy)
                {
                    Assert.AreEqual(2, copy.AgentSignatures, "a Duplicate shows its connection's count");
                }

                return true;
            }
        });
    }

    [TestMethod]
    public async Task Forwarded_agent_channels_are_bounded_and_off_the_pool()
    {
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_rsa3072")));
        await WithAgentPipeAsync(agent.PipePath, async () =>
        {
            (Session session, ShellCapture output) = await OpenWithOptionsAsync(
                new ConnectOptions { ForwardAgent = true, ForwardAllAgentKeys = true });
            await using (session)
            {
                Assert.IsTrue(session.AgentForwarded);
                await WriteAsync(session,
                    "for i in 1 2 3 4 5 6 7 8; do python3 -c 'import os,socket,time; s=socket.socket(socket.AF_UNIX); " +
                    "s.connect(os.environ[\"SSH_AUTH_SOCK\"]); time.sleep(60)' fkshh-hold >/dev/null 2>&1 & done; " +
                    "echo holders-$((3+5))\r");
                Assert.IsTrue(await output.WaitForAsync("holders-8", TimeSpan.FromSeconds(10)), output.Text);

                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (session.AgentChannels.Open < 8 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50);
                }

                Assert.AreEqual(8, session.AgentChannels.Open, output.Text);

                // The ninth channel ends at once: the key is not listed and ssh-add fails.
                // The marker is computed so the command's own echo can never match it.
                await WriteAsync(session, "ssh-add -l; echo agentrc=$? busy-$((1+1))\r");
                Assert.IsTrue(await output.WaitForAsync("busy-2", TimeSpan.FromSeconds(10)), output.Text);
                string busy = output.Text;
                Assert.IsFalse(
                    busy.Split('\n').Any(line => line.Contains("fixture (RSA)", StringComparison.Ordinal)),
                    "a ninth channel must not reach the agent");
                Match rc = Regex.Match(busy, @"agentrc=(\d+) busy-2");
                Assert.IsTrue(rc.Success, busy);
                int code = int.Parse(rc.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                Assert.AreNotEqual(0, code, $"ssh-add must fail while all 8 channels are held: {busy}");

                // Free the holders; the slots come back and a channel reaches the agent again.
                await WriteAsync(session, "pkill -f fkshh-hold; echo killed-$((2+2))\r");
                Assert.IsTrue(await output.WaitForAsync("killed-4", TimeSpan.FromSeconds(10)), output.Text);
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (session.AgentChannels.Open > 0 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50);
                }

                Assert.AreEqual(0, session.AgentChannels.Open, $"every disposed channel frees its slot; {output.Text}");
                await WriteAsync(session, "ssh-add -l; echo again-$((5+5))\r");
                Assert.IsTrue(await output.WaitForAsync("again-10", TimeSpan.FromSeconds(10)), output.Text);
                StringAssert.Contains(output.Text, "fixture (RSA)");

                Assert.AreEqual(0, session.AgentChannels.OpenedOnPoolThreads, "no forwarded channel holds a pool thread");
                return true;
            }
        });
    }

    [TestMethod]
    public async Task Without_forwarding_the_server_has_no_agent_and_a_refusal_is_reported()
    {
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_ed25519")));
        await WithAgentPipeAsync(agent.PipePath, async () =>
        {
            (Session session, ShellCapture output) = await OpenWithOptionsAsync(new ConnectOptions());
            await using (session)
            {
                Assert.IsFalse(session.AgentForwarded);
                await WriteAsync(session, "ssh-add -l; echo done-$((1+1))\r");
                Assert.IsTrue(await output.WaitForAsync("done-2", TimeSpan.FromSeconds(10)), output.Text);
                StringAssert.Contains(output.Text, "Could not open a connection to your authentication agent");
            }

            // kbd.conf has AllowAgentForwarding no.
            var refused = new Session();
            await using (refused)
            {
                await refused.ConnectAsync(
                    $"{PasswordUser}@{TestHost}:{KeyboardPort}", PasswordAuth(), 120, 40, NewKnownHostsPath(), _ => true,
                    options: new ConnectOptions { ForwardAgent = true });
                Assert.IsFalse(refused.AgentForwarded, "the server said no");
            }

            Assert.AreEqual(0, agent.Signed.Count, "nothing reached the agent");
            return true;
        });
    }

    // X11 forwarding (PLAN.md 3.11): a fake X server here records each setup
    // packet it gets and refuses the client (byte 0, "Failed").

    [TestMethod]
    public async Task X11_reaches_the_local_x_server_only_with_the_sessions_cookie()
    {
        using var x = new FakeXServer();
        Assert.IsTrue(X11Display.TryParse($"127.0.0.1:{x.Number}", out X11Display? display, out _));
        (Session session, ShellCapture output) = await OpenWithOptionsAsync(new ConnectOptions { X11 = display });
        await using (session)
        {
            Assert.IsTrue(session.X11Forwarded);

            // A real X client with the cookie sshd gave it (xauth): through, cookie stripped.
            await WriteAsync(session, "xdpyinfo >/dev/null 2>&1; echo xdone-$((3+4))\r");
            Assert.IsTrue(await output.WaitForAsync("xdone-7", TimeSpan.FromSeconds(20)), output.Text);
            lock (x.Setups)
            {
                CollectionAssert.AreEqual(new[] { (0, 0) }, x.Setups.ToArray(), "one setup, with no auth name or data");
            }

            // Another X11 client on the server with a wrong cookie never reaches the X server.
            await WriteAsync(session,
                "d=${DISPLAY#*:}; d=${d%.*}; exec 3<>/dev/tcp/127.0.0.1/$((6000+d)); " +
                "printf 'l\\0\\13\\0\\0\\0\\22\\0\\20\\0\\0\\0MIT-MAGIC-COOKIE-1\\0\\0AAAAAAAAAAAAAAAA' >&3; " +
                "timeout 3 cat <&3 | wc -c | sed 's/^/xbad-/'; exec 3>&-\r");
            Assert.IsTrue(await output.WaitForAsync("xbad-0", TimeSpan.FromSeconds(20)), output.Text);
            await Task.Delay(500);
            lock (x.Setups)
            {
                Assert.AreEqual(1, x.Setups.Count, "the wrong cookie was not passed on");
            }

            Session? shared = session.OpenSharedShell(120, 40, out string? refusal);
            Assert.IsNotNull(shared, refusal);
            await using (shared)
            {
                var sharedOut = new ShellCapture();
                shared.DataReceived += data => sharedOut.Append(data.ToArray());
                shared.StartSharedShell();
                await WriteAsync(shared, "xdpyinfo >/dev/null 2>&1; echo xshared-$((4+4))\r");
                Assert.IsTrue(await sharedOut.WaitForAsync("xshared-8", TimeSpan.FromSeconds(20)), sharedOut.Text);
                lock (x.Setups)
                {
                    CollectionAssert.AreEqual(new[] { (0, 0), (0, 0) }, x.Setups.ToArray(), "the shared shell's X client got through with the connection's cookie");
                }
            }

            await WriteAsync(session, "echo xstill-$((5+5))\r");
            Assert.IsTrue(await output.WaitForAsync("xstill-10", TimeSpan.FromSeconds(15)), "the connection survives both shells' X11 channels");
        }

        // kbd.conf keeps X11Forwarding at its default, no.
        var refused = new Session();
        await using (refused)
        {
            await refused.ConnectAsync(
                $"{PasswordUser}@{TestHost}:{KeyboardPort}", PasswordAuth(), 120, 40, NewKnownHostsPath(), _ => true,
                options: new ConnectOptions { X11 = display });
            Assert.IsFalse(refused.X11Forwarded);
        }
    }

    [TestMethod]
    public async Task An_agent_is_held_to_what_was_asked()
    {
        // A SHA-1 signature for an rsa-sha2-512 request is never passed on.
        using (var downgrading = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_rsa3072"))) { SignWithSha1 = true })
        {
            SshConnectException? error = await WithAgentPipeAsync(downgrading.PipePath, () => ConnectFailureAsync(ModernPort, AgentAuth()));
            Assert.AreEqual("the SSH agent signed with ssh-rsa, not rsa-sha2-512", error!.Message);
        }

        // An impossible length is a message, not a crash.
        using (var broken = new TestAgent { Malformed = true })
        {
            SshConnectException? error = await WithAgentPipeAsync(broken.PipePath, () => ConnectFailureAsync(ModernPort, AgentAuth()));
            Assert.AreEqual("the SSH agent's answer is malformed", error!.Message);
        }

        // SSH_AUTH_SOCK is a pipe name, nothing more.
        SshConnectException? path = await WithAgentPipeAsync(@"\\.\pipe\agent\..\other", () => ConnectFailureAsync(ModernPort, AgentAuth()));
        StringAssert.Contains(path!.Message, "is not a pipe name");
    }

    // A lost connection (PLAN.md 3.7) is told apart from the shell ending.

    [TestMethod]
    [DataRow("exit", false, DisplayName = "exit is not a loss")]
    [DataRow("kill -9 $PPID", true, DisplayName = "a killed connection is a loss")]
    public async Task Closed_says_whether_the_connection_was_lost(string command, bool lost)
    {
        (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
        await using (session)
        {
            var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Closed += reason => closed.TrySetResult(reason);
            await WriteAsync(session, "echo ready-$((40+2))\r");
            Assert.IsTrue(await output.WaitForAsync("ready-42", TimeSpan.FromSeconds(10)), output.Text);
            await WriteAsync(session, command + "\r");

            string reason = await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(lost, session.ConnectionLost, reason);
        }
    }

    [TestMethod]
    public async Task A_terminal_handler_failure_ends_the_session()
    {
        (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
        await using (session)
        {
            var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Closed += reason => closed.TrySetResult(reason);
            session.DataReceived += _ => throw new ArgumentException("boom");
            await WriteAsync(session, "echo handler-$((50+2))\r");

            string reason = await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            StringAssert.StartsWith(reason, "terminal handler failed: boom");
            Assert.IsFalse(session.ConnectionLost, "a handler failure is not a network loss");
        }
    }

    [TestMethod]
    public async Task A_connect_to_a_black_hole_can_be_cancelled()
    {
        await using var relay = new TcpRelay(ModernPort, holdUpstream: true);
        await using var session = new Session();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var watch = Stopwatch.StartNew();

        try
        {
            await session.ConnectAsync(
                $"{PasswordUser}@127.0.0.1:{relay.Port}",
                KeyAuth("client_ed25519"),
                120,
                40,
                NewKnownHostsPath(),
                _ => true,
                cancellationToken: cancel.Token);
            Assert.Fail("the connect completed instead of being cancelled");
        }
        catch (OperationCanceledException)
        {
            // The awaited connect is cancelled; the worker's own cancellation
            // surfaces as TaskCanceledException, which is one.
        }

        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(2), $"cancel took {watch.Elapsed}");
        Assert.IsFalse(session.IsConnected);
    }

    [TestMethod]
    public async Task A_server_that_stops_reading_bounds_the_input()
    {
        await using var relay = new TcpRelay(ModernPort);
        (Session session, _) = await OpenShellAsync(relay.Port, KeyAuth("client_ed25519"), NewKnownHostsPath(), _ => true, host: "127.0.0.1");
        await using (session)
        {
            relay.Freeze();
            int raised = 0;
            session.Backlog.Full += () => Interlocked.Increment(ref raised);
            long before = Process.GetCurrentProcess().PrivateMemorySize64;
            byte[] chunk = new byte[64 * 1024];
            var watch = Stopwatch.StartNew();
            int refused = 0;
            for (int i = 0; i < 1024; i++)
            {
                if (!session.Write(chunk, takeOwnership: true))
                {
                    refused++;
                }
            }

            watch.Stop();

            // The writer is now stuck on the frozen socket; a resize must not wait for it (V12).
            // Run on the pool so that today's blocking Resize fails the test instead of hanging it;
            // the blocked call returns when the session is disposed.
            // The writer needs this moment to fill the frozen socket's buffers: only then does a
            // window-change wait for the network, which is the state V12 describes.
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            var resize = Stopwatch.StartNew();
            bool returned = Task.Run(() => session.Resize(100, 30)).Wait(TimeSpan.FromSeconds(2));
            resize.Stop();
            long growth = Process.GetCurrentProcess().PrivateMemorySize64 - before;

            Assert.IsTrue(refused > 0, "the queue refuses once it is full");
            Assert.AreEqual(1, raised, "the full message is raised once");
            Assert.IsTrue(growth < 32 * 1024 * 1024, $"private bytes grew by {growth / (1024 * 1024)} MiB");
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(2), $"writing took {watch.Elapsed}");
            Assert.IsTrue(returned, "a resize returned while the connection is stalled");
            Assert.IsTrue(resize.Elapsed < TimeSpan.FromMilliseconds(300), $"a resize waited {resize.Elapsed} for the stalled connection");
            Assert.AreEqual(100u, session.Columns, "the new size is the session's at once");
        }
    }

    [TestMethod]
    public async Task A_program_that_stops_reading_keeps_its_tab()
    {
        RequireFixture();
        // The connection's timeout at 3 s (the app's is 10 s): the program
        // stops reading for longer than it either way (the 2026-12-14 slow-test findings, D).
        (Session session, ShellCapture output) = await OpenShellAsync(
            ModernPort,
            KeyAuth("client_ed25519"),
            options: new ConnectOptions { Timeout = TimeSpan.FromSeconds(3) });
        await using (session)
        {
            string? closed = null;
            session.Closed += reason => closed = reason;
            // The user's case: a paste into something busy. Raw mode first, so the
            // tty keeps every byte; then 5 s of not reading; then exactly what was sent.
            await WriteAsync(session, "stty raw -echo; echo raw-$((1+1)); sleep 5; head -c 4000000 >/dev/null; stty sane; echo drained-$((40+2))\r");
            Assert.IsTrue(await output.WaitForAsync("raw-2", TimeSpan.FromSeconds(10)), output.Text);
            WriteBytes(session, 4_000_000);
            // A negative window: the program does not read for longer than the
            // connection timeout (3 s), so the tab must still be up afterwards.
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
            while (DateTime.UtcNow < deadline && closed is null)
            {
                await Task.Delay(50);
            }

            Assert.IsNull(closed, $"the tab ended while the program was not reading: {closed}");
            Assert.IsTrue(await output.WaitForAsync("drained-42", TimeSpan.FromSeconds(60)), output.Text);
            Assert.IsTrue(session.IsConnected, "the connection is still up");
        }

        // A program on this PC that does not read what a forward brings it holds
        // up its own channel only, and closing it ends nothing else (fkshh.24).
        int source = Random.Shared.Next(20000, 30000);
        int here = FreePort();
        Assert.IsTrue(PortForward.TryParse($"L {here}:127.0.0.1:{source}", out PortForward? forward));
        (Session tab, ShellCapture shown) = await OpenWithOptionsAsync(new ConnectOptions { Forwards = [forward] });
        await using (tab)
        {
            await WriteAsync(tab, $"python3 -c 'import socket; socket.create_server((\"127.0.0.1\", {source})).accept()[0].sendall(bytes(64000000))' 2>/dev/null & sleep 1; echo up-$((1+2))\r");
            Assert.IsTrue(await shown.WaitForAsync("up-3", TimeSpan.FromSeconds(10)), shown.Text);
            using (var stuck = new TcpClient())
            {
                await stuck.ConnectAsync(System.Net.IPAddress.Loopback, here);
                await WriteAsync(tab, "sleep 2; echo stuck-$((3+4))\r");
                Assert.IsTrue(await shown.WaitForAsync("stuck-7", TimeSpan.FromSeconds(10)), "the tab answers while the program does not read");
            }

            await WriteAsync(tab, "sleep 1; echo closed-$((4+4))\r");
            Assert.IsTrue(await shown.WaitForAsync("closed-8", TimeSpan.FromSeconds(10)), "and after the program has gone");
        }

        // Closing a Duplicate whose send waits for the window: its connection
        // stays up for the first tab, so only the channel's close can end the
        // wait, and the writer must end, not wait for ever (fkshh.17/18).
        (Session first, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
        try
        {
            Session? copy = first.OpenSharedShell(120, 40, out string? refusal);
            Assert.IsNotNull(copy, refusal);
            var copyOut = new ShellCapture();
            copy.DataReceived += data => copyOut.Append(data.ToArray());
            copy.StartSharedShell();
            try
            {
                await WriteAsync(copy, "stty raw -echo; echo raw-$((1+1)); sleep 600\r");
                Assert.IsTrue(await copyOut.WaitForAsync("raw-2", TimeSpan.FromSeconds(10)), copyOut.Text);
                WriteBytes(copy, 4_000_000);
                // The writer has sent past the 2 MB window and waits for it.
                await AppDriver.WaitAsync(() => copy.Backlog.Bytes < 2_100_000, TimeSpan.FromSeconds(20), "the writer reached the window");
                Assert.IsTrue(copy.Backlog.Bytes > 0, "input is still queued behind the window");
                Assert.IsFalse(copy.WriteLoop!.IsCompleted, "the writer waits for the window");
            }
            finally
            {
                await copy.DisposeAsync();
            }

            try
            {
                await copy.WriteLoop!.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                Assert.Fail("the closed Duplicate's writer still waits for the window");
            }

            Assert.IsTrue(first.IsConnected, "the first tab's connection stays up");
        }
        finally
        {
            await first.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Disposing_a_session_on_a_dead_socket_returns_at_once()
    {
        await using var relay = new TcpRelay(ModernPort);
        (Session session, _) = await OpenShellAsync(relay.Port, KeyAuth("client_ed25519"), NewKnownHostsPath(), _ => true, host: "127.0.0.1");
        relay.Freeze();

        var watch = Stopwatch.StartNew();
        ValueTask disposing = session.DisposeAsync();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed < TimeSpan.FromMilliseconds(200), $"dispose blocked the caller for {watch.Elapsed}");
        Assert.IsFalse(disposing.IsCompleted, "disposal must yield before the network teardown");
        await disposing.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestMethod]
    public async Task A_refused_port_is_retryable_and_a_wrong_password_is_not()
    {
        SshConnectException? down = await ConnectFailureAsync(2299, PasswordAuth());
        SshConnectException? refused = await ConnectFailureAsync(ModernPort, PasswordAuth("definitely-wrong"));

        Assert.IsNotNull(down);
        Assert.IsTrue(down.Retryable, down.Message);
        Assert.IsNotNull(refused);
        Assert.IsFalse(refused.Retryable, refused.Message);
        StringAssert.Contains(refused.Message, "authentication failed");
        StringAssert.Contains(refused.Message, "password");
    }

    [TestMethod]
    public void A_prompted_password_retries_on_the_same_connection()
    {
        long logOffset = FixtureHost.LogLength("modern.log");
        var method = new Renci.SshNet.PromptedPasswordAuthenticationMethod(
            PasswordUser,
            attempt => attempt == 0 ? "definitely-wrong" : Password);
        var connectionInfo = new Renci.SshNet.ConnectionInfo(TestHost, ModernPort, PasswordUser, method);

        using (var client = new Renci.SshNet.SshClient(connectionInfo))
        {
            client.Connect();
            Assert.IsTrue(client.IsConnected);
        }

        Assert.AreEqual(2, method.Attempts);
        Assert.IsFalse(method.Cancelled);
        // Other tests share the fixture's log (the gate runs them alongside), so
        // the lines are grouped by the client's port: one connection must have
        // exactly one refused and one accepted password.
        string log = FixtureHost.ReadLog("modern.log", logOffset);
        static bool OneRefusedOneAccepted(string log) => log.Split('\n')
            .Select(line => System.Text.RegularExpressions.Regex.Match(
                line, @"(Failed|Accepted) password for sshtest from \S+ port (\d+)"))
            .Where(match => match.Success)
            .GroupBy(match => match.Groups[2].Value)
            .Select(group => (
                Failed: group.Count(match => match.Groups[1].Value == "Failed"),
                Accepted: group.Count(match => match.Groups[1].Value == "Accepted")))
            .Any(connection => connection is { Failed: 1, Accepted: 1 });

        // sshd can log the accepted password a moment after the client is in.
        var wait = Stopwatch.StartNew();
        while (!OneRefusedOneAccepted(log) && wait.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(50);
            log = FixtureHost.ReadLog("modern.log", logOffset);
        }

        Assert.IsTrue(
            OneRefusedOneAccepted(log),
            $"one connection with one refused and one accepted password:\n{log}");
    }

    [TestMethod]
    public void A_prompted_password_can_be_cancelled()
    {
        var method = new Renci.SshNet.PromptedPasswordAuthenticationMethod(PasswordUser, _ => null);
        var connectionInfo = new Renci.SshNet.ConnectionInfo(TestHost, ModernPort, PasswordUser, method);

        using var client = new Renci.SshNet.SshClient(connectionInfo);
        Assert.ThrowsExactly<Renci.SshNet.Common.SshAuthenticationException>(() => client.Connect());

        Assert.IsTrue(method.Cancelled);
        Assert.AreEqual(0, method.Attempts);
    }

    [TestMethod]
    public async Task An_encrypted_key_asks_its_passphrase_through_the_callback()
    {
        var seen = new List<(string Name, int Attempt)>();
        AuthRequest auth = KeyAuth("client_ed25519_enc");
        auth.AskPassphrase = (name, attempt) =>
        {
            seen.Add((name, attempt));
            return attempt == 0 ? "wrong" : Passphrase;
        };

        (Session session, _) = await OpenShellAsync(ModernPort, auth);
        await using (session)
        {
            Assert.AreEqual(2, seen.Count);
            Assert.AreEqual(("ssh-fixture", 0), seen[0]);
            Assert.AreEqual(("ssh-fixture", 1), seen[1]);
            Assert.AreEqual(Passphrase, session.PassphraseUsed?.Reveal());
        }
    }

    [TestMethod]
    public async Task A_password_is_asked_after_the_host_key()
    {
        bool hostKeySeen = false;
        bool askedAfterHostKey = false;
        int asked = 0;
        var auth = new AuthRequest { Kind = AuthKind.Password };
        auth.AskPassword = _ =>
        {
            asked++;
            askedAfterHostKey = hostKeySeen;
            return Password;
        };

        (Session session, _) = await OpenShellAsync(
            ModernPort,
            auth,
            ask: _ =>
            {
                hostKeySeen = true;
                return true;
            });
        await using (session)
        {
            Assert.AreEqual(1, asked);
            Assert.IsTrue(askedAfterHostKey, "the password is asked after the host key");
            Assert.AreEqual(Password, session.PasswordUsed?.Reveal());
        }
    }

    /// <summary>
    /// Install Public Key… (PLAN.md 2.3) over a live connection, on the fixture user
    /// kept for it (sshtestkeys): the .pub line is cleaned, added once (a second
    /// install finds it), a file without a final line break keeps its last
    /// line whole, a missing ~/.ssh is made 700 with the file 600, and the key
    /// then logs in.
    /// </summary>
    [TestMethod]
    public async Task An_installed_public_key_logs_in()
    {
        RequireFixture();
        Assert.AreEqual("ssh-ed25519 AAAAC3Nz me@pc", PublicKeyInstall.Clean("ssh-ed25519 AAAAC3Nz me@pc\n"));
        Assert.AreEqual("ssh-ed25519 AAAAC3Nz mepcrm-rf", PublicKeyInstall.Clean("ssh-ed25519 AAAAC3Nz me'pc;$(rm -rf)"), "a comment keeps no shell character");
        Assert.AreEqual("ssh-rsa AAAAB3Nz", PublicKeyInstall.Clean("ssh-rsa AAAAB3Nz"));
        Assert.IsNull(PublicKeyInstall.Clean("not a key"));
        Assert.IsNull(PublicKeyInstall.Clean("ssh-ed25519 AAAA;rm"));

        string folder = Path.Combine(Path.GetTempPath(), "ssh-installkey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string key = Path.Combine(folder, "id_ed25519");
        string line = PublicKeyInstall.Clean(KeyMaker.Write(key, null, "install@test"))!;
        const string Home = "/home/sshtestkeys";
        try
        {
            // A file whose last line has no line break.
            await FixtureHost.RunBashAsync(
                $"sudo -n rm -rf {Home}/.ssh && sudo -n -u sshtestkeys sh -c 'mkdir -m 700 {Home}/.ssh && printf %s \"ssh-ed25519 AAAAexisting old\" > {Home}/.ssh/authorized_keys && chmod 600 {Home}/.ssh/authorized_keys'");
            (Session session, _) = await OpenShellAsync(ModernPort, PasswordAuth(), user: "sshtestkeys");
            await using (session)
            {
                Assert.IsTrue(session.InstallPublicKey(line, out string? refusal), refusal);
                Assert.IsFalse(session.InstallPublicKey(line, out refusal), $"a second install finds it: {refusal}");
            }

            // "end" after the file: the helper's output loses a final line break, the file's must show.
            string file = await FixtureHost.RunBashAsync($"sudo -n cat {Home}/.ssh/authorized_keys; echo end");
            Assert.AreEqual($"ssh-ed25519 AAAAexisting old\n{line}\nend", file.Replace("\r", string.Empty, StringComparison.Ordinal).TrimEnd('\n'), "the old last line stays whole and the key is added once, ending its line");

            (Session byKey, _) = await OpenShellAsync(ModernPort, new AuthRequest { Kind = AuthKind.Key, KeyPath = key }, user: "sshtestkeys");
            await using (byKey)
            {
                Assert.IsTrue(byKey.IsConnected, "the installed key logs in");
            }

            // No ~/.ssh at all: made 700, the file 600.
            await FixtureHost.RunBashAsync($"sudo -n rm -rf {Home}/.ssh");
            (Session fresh, _) = await OpenShellAsync(ModernPort, PasswordAuth(), user: "sshtestkeys");
            await using (fresh)
            {
                Assert.IsTrue(fresh.InstallPublicKey(line, out string? refusal), refusal);
            }

            Assert.AreEqual("700 600", (await FixtureHost.RunBashAsync($"sudo -n stat -c %a {Home}/.ssh {Home}/.ssh/authorized_keys | tr '\\n' ' '")).Trim(), "OpenSSH's own modes");
        }
        finally
        {
            await FixtureHost.RunBashAsync($"sudo -n rm -rf {Home}/.ssh");
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A person answering the host-key question takes longer than the
    /// connection's timeout (the app's 10 s, here 3 s): the answer must still
    /// count (the user, 2026-12-02: the question "timed out almost instantly").
    /// </summary>
    [TestMethod]
    public async Task A_slow_host_key_answer_still_connects()
    {
        var auth = new AuthRequest { Kind = AuthKind.Password, Password = Password };
        (Session session, _) = await OpenShellAsync(
            ModernPort,
            auth,
            ask: _ =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(4));
                return true;
            },
            options: new ConnectOptions { Timeout = TimeSpan.FromSeconds(3) });
        await using (session)
        {
            Assert.IsTrue(session.IsConnected, "a host key accepted after 4 s, past the 3 s timeout, still connects");
        }
    }

    [TestMethod]
    public async Task A_refused_saved_password_asks_again()
    {
        var attempts = new List<int>();
        AuthRequest auth = PasswordAuth("definitely-wrong");
        auth.AskPassword = attempt =>
        {
            attempts.Add(attempt);
            return Password;
        };

        (Session session, _) = await OpenShellAsync(ModernPort, auth);
        await using (session)
        {
            Assert.AreEqual(1, attempts.Count);
            Assert.AreEqual(1, attempts[0]);
            Assert.AreEqual(Password, session.PasswordUsed?.Reveal());
        }
    }

    [TestMethod]
    public async Task A_cancelled_question_ends_the_connect()
    {
        var auth = new AuthRequest { Kind = AuthKind.Password };
        auth.AskPassword = _ => null;

        SshConnectException? error = await ConnectFailureAsync(ModernPort, auth);

        Assert.IsNotNull(error);
        Assert.IsTrue(error.Cancelled);
        Assert.AreEqual("login cancelled", error.Message);
    }

    // Kerberos (gssapi-with-mic) against the fixture realm on 2225; the
    // context is MIT GSS-API in WSL (WslKerberosContext).

    private static AuthRequest KerberosAuth(string? service = null) => new()
    {
        Kind = AuthKind.Kerberos,
        KerberosContext = _ => new FixtureKerberosContext(RepoRoot, service ?? $"host@{FixtureHost.Address}"),
    };

    private static void RequireKerberosFixture()
    {
        if (!Probe(KerberosPort))
        {
            // As RequireFixture: a promised fixture that is not there fails
            // (vetting K-3).
            if (Environment.GetEnvironmentVariable("SSH_FIXTURE_UP") == "1")
            {
                Assert.Fail(DownMessage(KerberosPort));
            }

            Assert.Inconclusive(DownMessage(KerberosPort));
        }
    }

    [TestMethod]
    [DataRow(true, DisplayName = "delegated: the server holds the ticket")]
    [DataRow(false, DisplayName = "not delegated: the server has none")]
    public async Task Kerberos_delegation_gives_the_server_a_ticket_only_when_asked(bool delegation)
    {
        RequireKerberosFixture();
        var auth = new AuthRequest
        {
            Kind = AuthKind.Kerberos,
            KerberosContext = _ => new FixtureKerberosContext(RepoRoot, $"host@{FixtureHost.Address}", delegation),
        };
        (Session session, ShellCapture output) = await OpenShellAsync(KerberosPort, auth);
        await using (session)
        {
            await WriteAsync(session, "klist 2>&1 | grep -c 'krbtgt/SSHTEST.TEST@SSHTEST.TEST' | sed 's/^/tickets-/'\r");
            Assert.IsTrue(await output.WaitForAsync(delegation ? "tickets-1" : "tickets-0", TimeSpan.FromSeconds(10)), output.Text);
        }
    }

    [TestMethod]
    public async Task Kerberos_for_another_user_is_refused()
    {
        RequireKerberosFixture();
        SshConnectException? error = await ConnectFailureAsync(KerberosPort, KerberosAuth(), user: "nobody");

        Assert.IsNotNull(error);
        Assert.AreEqual("authentication failed: the server refused kerberos", error.Message);
    }

    [TestMethod]
    public async Task Kerberos_context_errors_reach_the_message()
    {
        RequireKerberosFixture();
        SshConnectException? error = await ConnectFailureAsync(KerberosPort, KerberosAuth("host@no-such-host.test"));

        Assert.IsNotNull(error);
        StringAssert.StartsWith(error.Message, "kerberos: ");
        StringAssert.Contains(error.Message, "not found in Kerberos database");
    }

    [TestMethod]
    public async Task Kerberos_against_a_server_without_it_says_so()
    {
        RequireKerberosFixture();
        SshConnectException? error = await ConnectFailureAsync(ModernPort, KerberosAuth());

        Assert.IsNotNull(error);
        Assert.AreEqual("the server does not offer kerberos (gssapi-with-mic)", error.Message);
    }

    [TestMethod]
    public async Task Two_hidden_prompts_send_the_password_once_and_ask_the_code()
    {
        long offset = FixtureHost.LogLength("kbd.log");
        byte[] secret = Totp.Base32(File.ReadAllText(Path.Combine(RepoRoot, "tests", "sshd", "totp_secret")).Trim());
        var prompts = new List<string>();
        AuthRequest auth = PasswordAuth();
        auth.AskKeyboardPrompt = prompt =>
        {
            prompts.Add(prompt);
            return Totp.Code(secret, DateTimeOffset.UtcNow);
        };
        var session = new Session();
        try
        {
            await session.ConnectAsync(
                $"sshtest2fa@{TestHost}:{KeyboardPort}", auth, 120, 40, NewKnownHostsPath(), _ => true);
            Assert.IsTrue(session.IsConnected);
            Assert.AreEqual(1, prompts.Count, string.Join(" | ", prompts));
            StringAssert.Contains(prompts[0], "Verification code");
            Assert.IsTrue(session.PasswordUsed?.Reveal() == Password, "the password is kept for reuse, never the code");
            string log = FixtureHost.ReadLog("kbd.log", offset);
            Assert.IsFalse(log.Contains("Failed keyboard-interactive for sshtest2fa", StringComparison.Ordinal), log);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task A_key_then_a_code_logs_in_and_a_refused_key_asks_nothing()
    {
        long offset = FixtureHost.LogLength("modern.log");
        byte[] secret = Totp.Base32(File.ReadAllText(Path.Combine(RepoRoot, "tests", "sshd", "totp_secret")).Trim());
        var prompts = new List<string>();
        var unexpected = new List<string>();
        bool askPasswordCalled = false;
        AuthRequest auth = KeyAuth("client_ed25519");
        auth.AskKeyboardPrompt = prompt =>
        {
            prompts.Add(prompt);
            if (prompt.Contains("Password", StringComparison.Ordinal))
            {
                return Password;
            }

            if (prompt.Contains("Verification code", StringComparison.Ordinal))
            {
                return Totp.Code(secret, DateTimeOffset.UtcNow);
            }

            unexpected.Add(prompt);
            return null;
        };
        auth.AskPassword = _ =>
        {
            askPasswordCalled = true;
            return null;
        };
        var session = new Session();
        try
        {
            SshConnectException? error = null;
            try
            {
                await session.ConnectAsync(
                    $"sshtest2fa@{TestHost}:{ModernPort}", auth, 120, 40, NewKnownHostsPath(), _ => true);
            }
            catch (SshConnectException ex)
            {
                error = ex;
            }

            Assert.IsFalse(askPasswordCalled, "the password fallback is not asked after the key was accepted");
            Assert.IsNull(error, error?.Message);
            Assert.AreEqual(0, unexpected.Count, string.Join(" | ", unexpected));
            Assert.IsTrue(
                prompts.Any(prompt => prompt.Contains("Verification code", StringComparison.Ordinal)),
                string.Join(" | ", prompts));
            Assert.IsNotNull(session.AuthenticatedKeyBlob, "the accepted key stays the login's key");
            string log = FixtureHost.ReadLog("modern.log", offset);
            StringAssert.Contains(log, "Partial publickey for sshtest2fa");
            StringAssert.Contains(log, "Accepted keyboard-interactive/pam for sshtest2fa");
        }
        finally
        {
            await session.DisposeAsync();
        }

        // A lone-algorithm key the server refuses signed its first request
        // before the answer, so "signed" is not "accepted": the listed
        // keyboard-interactive method must not ask (2223 never offers the fallback).
        var refusedPrompts = new List<string>();
        bool refusedAskPasswordCalled = false;
        AuthRequest refusedAuth = KeyAuth("host_ed25519");
        refusedAuth.AskKeyboardPrompt = prompt =>
        {
            refusedPrompts.Add(prompt);
            return null;
        };
        refusedAuth.AskPassword = _ =>
        {
            refusedAskPasswordCalled = true;
            return null;
        };
        var refusedSession = new Session();
        try
        {
            SshConnectException? refusedError = null;
            try
            {
                await refusedSession.ConnectAsync(
                    $"sshtest@{TestHost}:{KeyboardPort}", refusedAuth, 120, 40, NewKnownHostsPath(), _ => true);
            }
            catch (SshConnectException ex)
            {
                refusedError = ex;
            }

            Assert.IsFalse(
                refusedAskPasswordCalled || refusedPrompts.Count > 0,
                "a refused key asks nothing");
            Assert.IsNotNull(refusedError);
            StringAssert.StartsWith(refusedError.Message, "authentication failed: the server refused the key");
            Assert.IsTrue(refusedError.PasswordAllowed, "the server still offers password auth: the UI may ask for it");
        }
        finally
        {
            await refusedSession.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task A_password_then_a_code_asks_the_code_in_the_terminal()
    {
        long offset = FixtureHost.LogLength("modern.log");
        var prompts = new List<string>();
        var unexpected = new List<string>();
        AuthRequest auth = PasswordAuth();
        auth.AskKeyboardPrompt = prompt =>
        {
            prompts.Add(prompt);
            if (prompt.Contains("Password", StringComparison.Ordinal))
            {
                return Password;
            }

            unexpected.Add(prompt);
            return null;
        };
        var session = new Session();
        try
        {
            await session.ConnectAsync(
                $"sshtest2step@{TestHost}:{ModernPort}", auth, 120, 40, NewKnownHostsPath(), _ => true);
            Assert.AreEqual(0, unexpected.Count, string.Join(" | ", unexpected));
            Assert.AreEqual(1, prompts.Count, "the second step is asked, not answered with the stored password: " + string.Join(" | ", prompts));
            StringAssert.Contains(prompts[0], "Password");
            Assert.IsTrue(session.PasswordUsed?.Reveal() == Password, "the password is kept for reuse, never the code");
            string log = FixtureHost.ReadLog("modern.log", offset);
            StringAssert.Contains(log, "Partial password for sshtest2step");
            StringAssert.Contains(log, "Accepted keyboard-interactive/pam for sshtest2step");
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task A_cancelled_second_prompt_fails_the_login()
    {
        AuthRequest auth = PasswordAuth();
        auth.AskKeyboardPrompt = _ => null;
        var session = new Session();
        try
        {
            await session.ConnectAsync(
                $"sshtest2fa@{TestHost}:{KeyboardPort}", auth, 120, 40, NewKnownHostsPath(), _ => true);
            Assert.Fail("the login completed after the second prompt was cancelled");
        }
        catch (SshConnectException ex)
        {
            Assert.AreEqual("authentication failed: keyboard-interactive was cancelled", ex.Message);
            Assert.IsFalse(session.IsConnected);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    /// <summary>
    /// A password sent through keyboard-interactive (2223 offers no "password"
    /// method) is kept like one the password method sent, so Duplicate and
    /// reconnect reuse it instead of asking again: a form or saved password,
    /// and one typed in the terminal.
    /// </summary>
    [TestMethod]
    public async Task Keyboard_interactive_password_is_kept_for_reuse_on_kbd()
    {
        AuthRequest typed = new() { Kind = AuthKind.Password, AskPassword = _ => Password };
        foreach (AuthRequest auth in new[] { PasswordAuth(), typed })
        {
            (Session session, _) = await OpenShellAsync(KeyboardPort, auth);
            await using (session)
            {
                Assert.IsTrue(session.PasswordUsed?.Reveal() == Password, auth.AskPassword is null ? "form password" : "typed password");
            }
        }
    }

    [TestMethod]
    public async Task Wrong_password_fails_through_keyboard_interactive_on_kbd()
    {
        SshConnectException? error = await ConnectFailureAsync(KeyboardPort, PasswordAuth("definitely-wrong"));

        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "authentication failed");
        StringAssert.Contains(error.Message, "password");
    }

    [TestMethod]
    public async Task Modern_negotiates_mlkem_and_the_modern_cipher()
    {
        (Session session, _) = await OpenShellAsync(ModernPort, PasswordAuth());
        await using (session)
        {
            Assert.AreEqual("mlkem768x25519-sha256", session.KeyExchangeAlgorithm);
            Assert.AreEqual(AllowList.Cipher[0], session.CipherAlgorithm);
            Assert.AreEqual("ssh-ed25519", session.HostKeyAlgorithm);
            StringAssert.StartsWith(session.HostKeyFingerprint, "SHA256:");
        }
    }

    [TestMethod]
    public async Task Shell_advertises_xterm_256color_and_truecolor()
    {
        (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, PasswordAuth());
        await using (session)
        {
            // iutf8 without a minus: the server's line editing deletes whole characters (Session.OpenShell asks for it).
            await WriteAsync(session, "echo \"$TERM $COLORTERM[$(stty -a | grep -o '.iutf8')]\"\r");
            Assert.IsTrue(
                await output.WaitForAsync("xterm-256color truecolor[ iutf8]", TimeSpan.FromSeconds(10)),
                output.Text);
            Assert.IsTrue(session.ColorTermAdvertised, "the server accepted COLORTERM");
        }
    }

    [TestMethod]
    public async Task Legacy_instance_fails_before_any_authentication()
    {
        SshConnectException? error = await ConnectFailureAsync(LegacyPort, PasswordAuth());

        // Without a key exchange there is no login to begin: the message is the whole proof.
        Assert.IsNotNull(error);
        Assert.AreEqual("no common key exchange: server offers only diffie-hellman-group14-sha1 · too old for this app", error.Message);
    }

    [TestMethod]
    public async Task Empty_known_hosts_asks_and_declining_aborts()
    {
        string path = NewKnownHostsPath();
        var questions = new List<HostKeyQuestion>();

        SshConnectException? error = await ConnectFailureAsync(
            ModernPort,
            PasswordAuth(),
            path,
            question =>
            {
                questions.Add(question);
                return false;
            });

        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "was not trusted");
        Assert.AreEqual(1, questions.Count);
        Assert.AreEqual("ED25519", questions[0].KeyType);
        StringAssert.StartsWith(questions[0].Fingerprint, "SHA256:");
        Assert.IsFalse(File.Exists(path), "declining must not append to known_hosts");
        await NothingIsOfferedAsync(path, _ => false, "was not trusted");
    }

    /// <summary>A server whose host key is not accepted gets no login: the agent signs nothing and no saved password is read.</summary>
    private async Task NothingIsOfferedAsync(string knownHosts, Func<HostKeyQuestion, bool> answer, string refusal)
    {
        using var agent = new TestAgent(new Renci.SshNet.PrivateKeyFile(KeyPath("client_ed25519")));
        SshConnectException? refused = await WithAgentPipeAsync(agent.PipePath, () => ConnectFailureAsync(ModernPort, AgentAuth(), knownHosts, answer));
        StringAssert.Contains(refused?.Message, refusal);
        Assert.AreEqual(0, agent.Signed.Count, "the agent signed before the host key was accepted");

        bool read = false;
        var saved = new AuthRequest
        {
            Kind = AuthKind.Password,
            AskPassword = _ => null,
            SavedPassword = () =>
            {
                read = true;
                return Password;
            },
        };
        refused = await ConnectFailureAsync(ModernPort, saved, knownHosts, answer);
        StringAssert.Contains(refused?.Message, refusal);
        Assert.IsFalse(read, "the saved password was read before the host key was accepted");
    }

    [TestMethod]
    public async Task Accepted_unknown_host_is_appended_and_next_connection_does_not_ask()
    {
        string path = NewKnownHostsPath();
        var questions = new List<HostKeyQuestion>();

        (Session first, _) = await OpenShellAsync(
            ModernPort,
            PasswordAuth(),
            path,
            question =>
            {
                questions.Add(question);
                return true;
            });
        await first.DisposeAsync();

        Assert.AreEqual(1, questions.Count);
        string stored = File.ReadAllText(path);
        StringAssert.Contains(stored, $"[{TestHost}]:{ModernPort} ssh-ed25519 ");

        bool askedAgain = false;
        (Session second, _) = await OpenShellAsync(
            ModernPort,
            PasswordAuth(),
            path,
            _ =>
            {
                askedAgain = true;
                return false;
            });
        await second.DisposeAsync();

        Assert.IsFalse(askedAgain, "a stored key must not ask again");
    }

    [TestMethod]
    public async Task A_tab_separated_revoked_key_fails_hard()
    {
        string path = NewKnownHostsPath();
        (Session first, _) = await OpenShellAsync(ModernPort, PasswordAuth(), path, _ => true);
        await first.DisposeAsync();

        string line = File.ReadAllLines(path)
            .First(candidate => candidate.StartsWith($"[{TestHost}]:{ModernPort} ", StringComparison.Ordinal));
        File.AppendAllText(path, $"@revoked\t{line}\n");

        bool asked = false;
        SshConnectException? error = await ConnectFailureAsync(
            ModernPort,
            PasswordAuth(),
            path,
            _ =>
            {
                asked = true;
                return true;
            });

        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "host key for");
        StringAssert.Contains(error.Message, "is revoked");
        Assert.IsFalse(asked, "a revoked key is a hard failure, never a prompt");
    }

    [TestMethod]
    public async Task Changed_host_key_fails_without_a_prompt()
    {
        byte[] other = new byte[32];
        Random.Shared.NextBytes(other);
        string path = NewKnownHostsPath(
            $"[{TestHost}]:{ModernPort} ssh-ed25519 {Convert.ToBase64String(other)}\n");
        bool asked = false;

        SshConnectException? error = await ConnectFailureAsync(
            ModernPort,
            PasswordAuth(),
            path,
            _ =>
            {
                asked = true;
                return true;
            });

        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "host key changed");
        StringAssert.Contains(error.Message, "SHA256:");
        Assert.IsFalse(asked, "a changed key is a hard failure, never a prompt");
        await NothingIsOfferedAsync(path, _ => true, "host key changed");

        // Nor is a file that cannot be read one without the host in it.
        string held = NewKnownHostsPath(File.ReadAllText(path));
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            error = await ConnectFailureAsync(ModernPort, PasswordAuth(), held, _ => asked = true);
        }

        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "cannot read known_hosts");
        Assert.IsFalse(asked, "an unreadable known_hosts is a hard failure, never a prompt");

        // Nor does an open connection go on when its server renews the keys with another host key, or with one revoked by now.
        int questions = 0;
        string open = NewKnownHostsPath();
        (Session session, _) = await OpenShellAsync(ModernPort, PasswordAuth(), open, _ => ++questions > 0);
        await using (session)
        {
            string line = File.ReadAllLines(open).Single();
            byte[] own = Convert.FromBase64String(line.Split(' ')[2]);
            byte[] swapped = [.. own[..^32], .. other];
            Assert.IsTrue(TrustsRenewal(session, own), "the key the connection began with goes on");
            Assert.IsFalse(TrustsRenewal(session, swapped), "another host key ends the open connection");
            File.AppendAllText(open, $"@revoked {line}\n");
            Assert.IsFalse(TrustsRenewal(session, own), "a key revoked meanwhile ends it too");
        }

        Assert.AreEqual(1, questions, "only the first connect asks");
    }

    /// <summary>
    /// What an open connection answers to the ed25519 host key of a key renewal. No sshd changes its key in the middle of
    /// a connection, so SSH.NET's own handler is called with one.
    /// </summary>
    private static bool TrustsRenewal(Session session, byte[] hostKey)
    {
        object client = typeof(Session)
            .GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(session) ?? throw new AssertFailedException("the session has no connection");
        using var key = new Renci.SshNet.Security.ED25519Key(new Renci.SshNet.Security.SshKeyData(hostKey));
        var e = new Renci.SshNet.Common.HostKeyEventArgs(new Renci.SshNet.Security.KeyHostAlgorithm("ssh-ed25519", key));
        CollectionAssert.AreEqual(hostKey, e.HostKey, "the key as the server sends it");
        typeof(Renci.SshNet.BaseClient)
            .GetMethod("Session_HostKeyReceived", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(client, [null, e]);
        return e.CanTrust;
    }

    [TestMethod]
    public async Task A_known_key_type_is_negotiated_before_a_preferred_unknown_one()
    {
        // Only the fixture's ECDSA host key is stored. Without preferring it the
        // client would negotiate ed25519 and ask as if the host were new.
        string ecdsa = File.ReadAllText(Path.Combine(OutDirectory, "host_ecdsa256.pub")).Split(' ')[1];
        string path = NewKnownHostsPath($"[{TestHost}]:{ModernPort} ecdsa-sha2-nistp256 {ecdsa}\n");
        bool asked = false;

        (Session session, _) = await OpenShellAsync(ModernPort, PasswordAuth(), path, _ =>
        {
            asked = true;
            return false;
        });
        await using (session)
        {
            Assert.IsFalse(asked, "the stored ECDSA key must be used without a prompt");
            Assert.AreEqual("ecdsa-sha2-nistp256", session.HostKeyAlgorithm);
        }
    }

    [TestMethod]
    public async Task A_new_key_type_for_a_known_host_fails_without_a_prompt()
    {
        // The fixture has no P-521 host key, so it presents ed25519 for a host
        // that known_hosts only knows by an ECDSA key.
        byte[] other = new byte[40];
        Random.Shared.NextBytes(other);
        string line = $"[{TestHost}]:{ModernPort} ecdsa-sha2-nistp521 {Convert.ToBase64String(other)}\n";
        string path = NewKnownHostsPath(line);
        var questions = new List<HostKeyQuestion>();
        bool Answer(HostKeyQuestion question)
        {
            questions.Add(question);
            return false;
        }

        SshConnectException? error = await ConnectFailureAsync(ModernPort, PasswordAuth(), path, Answer);

        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "new type of host key");
        Assert.AreEqual(0, questions.Count, "a new type is a failure like a changed key, never a prompt");
        Assert.AreEqual("ssh-ed25519", error.ChangedHostKey?.KeyType);
        Assert.AreEqual("ECDSA", string.Join(',', error.ChangedHostKey!.OtherKnownTypes));
        await NothingIsOfferedAsync(path, _ => true, "new type of host key");

        // An RDP tab has no card for it, so its jump host asks.
        await using var tunnel = new Session();
        error = await Assert.ThrowsAsync<SshConnectException>(
            () => tunnel.OpenTunnelAsync(new JumpHost("jump", $"{PasswordUser}@{TestHost}:{ModernPort}", PasswordAuth()), "127.0.0.1", 3390, path, Answer));
        StringAssert.Contains(error.Message, "was not trusted");
        Assert.AreEqual("ECDSA", string.Join(',', questions.Single().OtherKnownTypes));
        Assert.AreEqual(line, File.ReadAllText(path), "nobody said yes, so nothing is written");
    }

    [TestMethod]
    public async Task Delivered_output_is_not_retained_by_the_session()
    {
        // SSH.NET's ShellStream keeps every received byte in its read buffer
        // until someone calls Read. 32 MB of output must not stay on the heap
        // once it has been delivered.
        (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, PasswordAuth());
        await using (session)
        {
            long delivered = 0;
            session.DataReceived += data => Interlocked.Add(ref delivered, data.Length);
            output.Stop();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long before = GC.GetTotalMemory(forceFullCollection: true);

            await WriteAsync(session, "head -c 33554432 /dev/zero | tr '\\0' x; echo; echo flood-done\r");
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (Interlocked.Read(ref delivered) < 33_554_432 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.IsTrue(Interlocked.Read(ref delivered) >= 33_554_432, $"only {delivered} bytes arrived");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long retained = GC.GetTotalMemory(forceFullCollection: true) - before;
            // The leak this guards against held 64 MB here; 16 MB leaves room
            // for unrelated allocations without hiding it.
            Assert.IsTrue(retained < 16 * 1024 * 1024, $"{retained / (1024 * 1024)} MB still held after delivery");
        }
    }

    [TestMethod]
    public async Task A_slow_terminal_leaves_the_connection_free()
    {
        RequireFixture();
        (Session session, ShellCapture output) = await OpenShellAsync(ModernPort, PasswordAuth());
        await using (session)
        {
            using var release = new ManualResetEventSlim(false);
            int held = 0;
            // A terminal that stops reading: the session's reader waits here.
            session.DataReceived += _ =>
            {
                Interlocked.Exchange(ref held, 1);
                release.Wait();
            };

            try
            {
                await WriteAsync(session, "head -c 8000000 /dev/zero | tr '\\0' x; echo; echo flood-$((7*8))\r");
                await AppDriver.WaitAsync(() => Volatile.Read(ref held) == 1, TimeSpan.FromSeconds(10), "the reader is held");

                // The reader is held, so the shell's unread output grows until the
                // server stops: that is the state V5 describes, and it takes the
                // flood a moment to reach it. This is a fixed setup window, not a
                // wait for the assertion below, which gets its own timeouts.
                await Task.Delay(TimeSpan.FromSeconds(1));

                // The window caps what waits unread: 1 MiB, plus at most one packet in flight.
                long unread = session.UnreadOutput;
                Assert.IsTrue(unread > 512 * 1024, $"the server filled the window while the reader was held ({unread} bytes)");
                Assert.IsTrue(unread <= (1024 * 1024) + (64 * 1024), $"unread output stays within the window ({unread} bytes)");

                // The file tab's way in, on the same connection, while the shell's reader is held.
                string? refusal = null;
                RemoteFiles? files = await Task.Run(() => session.OpenFiles(out refusal)).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.IsNotNull(files, refusal);
                await using (files)
                {
                    IReadOnlyList<FileEntry> listed = await files.ListAsync("/").WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.IsTrue(listed.Count > 0, "the files list while the shell's reader is held");
                }
            }
            finally
            {
                // A failed run must not leave the session's reader held for the rest of the run.
                release.Set();
            }

            Assert.IsTrue(await output.WaitForAsync("flood-56", TimeSpan.FromSeconds(60)), "the flood arrives whole once the reader goes on");
            Assert.IsTrue(session.IsConnected);
        }
    }
}
