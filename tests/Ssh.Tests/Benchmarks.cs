using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Session = Ssh.App.Session;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// Where does the time go: SSH transport or terminal rendering? The same files
/// are streamed through native OpenSSH (ssh.exe), SSH.NET, Windows Terminal +
/// ssh.exe, and fkshh. Each run is timed on the server
/// (<c>time cat file</c> in <c>run.sh</c>); every client applies backpressure, so
/// <c>cat</c> can only finish once the client has taken nearly all of it.
/// Opens windows; only with <c>SSH_BENCH=1</c>:
/// <c>$env:SSH_BENCH=1; dotnet test --filter TestCategory=Benchmark --logger "console;verbosity=detailed"</c>.
/// </summary>
[TestClass]
[TestCategory("Benchmark")]
public sealed class Benchmarks
{
    private const int Runs = 3;
    private const int Columns = 169;
    private const int Rows = 33;
    private const string Cipher = "chacha20-poly1305@openssh.com";
    private static readonly string SshExe = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
    private static readonly string[] Files = ["plain", "color"];
    private static readonly string[] TerminalProcesses = ["OpenConsole", "ssh"];

    // Every label carries this, so a marker from an earlier run is never read.
    private static readonly string RunId = DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
    private static string benchUnc = string.Empty;
    private static string work = string.Empty;
    private static string key = string.Empty;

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

    private static string Wsl(string script)
    {
        var info = new ProcessStartInfo("wsl.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in new[] { "-e", "bash", "-c", script })
        {
            info.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return output.Trim();
    }

    [ClassInitialize]
    public static void ClassInitialize(TestContext context)
    {
        if (Environment.GetEnvironmentVariable("SSH_BENCH") != "1")
        {
            return;
        }

        if (FixtureHost.Remote is null)
        {
            string distro = Wsl("echo $WSL_DISTRO_NAME");
            benchUnc = $@"\\wsl.localhost\{distro}\tmp\bench";
        }

        // Files are made once; run.sh marks the start and writes the server-side
        // time of `cat` when it is done, then waits so client CPU can be sampled.
        // On the fixture container the script runs as root, which has no sudo.
        // Making the files on a fresh container takes longer than a fixture
        // command's 60 s, so the seeding has its own limit (round 4's vet, V12-14).
        Sh((FixtureHost.Remote is null ? "sudo=sudo\n" : "sudo=\n") + """
            set -e
            mkdir -p /tmp/bench && chmod 1777 /tmp/bench
            $sudo rm -f /tmp/bench/*.start /tmp/bench/*.time /tmp/bench/*.tmp /tmp/bench/*.size
            [ -s /tmp/bench/plain.txt ] || head -c 75000000 /dev/urandom | base64 -w 100 > /tmp/bench/plain.txt
            [ -s /tmp/bench/plain5.txt ] || head -c 5000000 /tmp/bench/plain.txt > /tmp/bench/plain5.txt
            [ -s /tmp/bench/color.txt ] || awk 'BEGIN{srand(1); for(i=0;i<60000;i++){l=""; for(j=0;j<10;j++) l=l sprintf("\033[38;5;%dmx\033[48;2;%d;%d;%dm word%02d", int(rand()*256), int(rand()*256), int(rand()*256), int(rand()*256), j); print l "\033[0m"}}' > /tmp/bench/color.txt
            cat > /tmp/bench/run.sh <<'EOF'
            #!/bin/bash
            label=$1; file=$2
            umask 022
            # Same terminal modes for every client. IUTF8 slows the server's pty
            # output (~12 % here); the app sends it, Windows' ssh.exe does not.
            stty iutf8
            sleep "${3:-0}"
            rm -f /tmp/bench/$label.time
            touch /tmp/bench/$label.start
            sleep 1.5
            stty size > /tmp/bench/$label.size
            TIMEFORMAT=%R
            { time cat "$file"; } 2> /tmp/bench/$label.tmp
            mv /tmp/bench/$label.tmp /tmp/bench/$label.time
            sleep 2
            EOF
            chmod 755 /tmp/bench/run.sh
            chmod 644 /tmp/bench/*.txt
            """, SeedLimit);

        // Windows OpenSSH refuses keys other users can read: use a private copy.
        work = Path.Combine(Path.GetTempPath(), "ssh-bench");
        Directory.CreateDirectory(work);
        key = Path.Combine(work, "client_ed25519");
        string fixtureKey = Path.Combine(RepoRoot, "tests", "sshd", "out", "client_ed25519");
        if (File.Exists(key))
        {
            if (File.ReadAllBytes(key).AsSpan().SequenceEqual(File.ReadAllBytes(fixtureKey)))
            {
                return; // made read-only by an earlier run
            }

            File.Delete(key); // another fixture's
        }

        File.Copy(fixtureKey, key);
        using Process icacls = Process.Start(new ProcessStartInfo(
            "icacls", $"\"{key}\" /inheritance:r /grant:r \"{Environment.UserName}:R\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        icacls.StandardOutput.ReadToEnd();
        icacls.WaitForExit();
    }

    [TestInitialize]
    public void Initialize()
    {
        if (Environment.GetEnvironmentVariable("SSH_BENCH") != "1")
        {
            Assert.Inconclusive("set SSH_BENCH=1 to run the benchmarks (they open windows and take minutes)");
        }

        if (FixtureHost.Remote is not null && TestContext.TestName != nameof(Terminal_this_app) &&
            TestContext.TestName != nameof(Files_this_app_against_sftp))
        {
            Assert.Inconclusive("only Terminal_this_app runs against the fixture container; SSH_FIXTURE_REMOTE is set");
        }
    }

    // ------------------------------------------------------------- plumbing

    private sealed record Run(double Seconds, double CpuSeconds, double PeakMb, IReadOnlyDictionary<string, (double Cpu, double PeakMb)> ByKind);

    private static string Remote(string label, string file, int wait = 0) =>
        $"bash /tmp/bench/run.sh {label}-{RunId} /tmp/bench/{file}.txt" + (wait == 0 ? string.Empty : $" {wait.ToString(CultureInfo.InvariantCulture)}");

    private static long FileMb(string file) => FixtureHost.Remote is null
        ? new FileInfo(Path.Combine(benchUnc, file + ".txt")).Length / (1024 * 1024)
        : long.Parse(Sh($"stat -c %s /tmp/bench/{file}.txt"), CultureInfo.InvariantCulture) / (1024 * 1024);

    /// <summary>
    /// A setup script on the fixture: WSL here, or the container over ssh, where
    /// it is killed after <paramref name="limit"/> (60 s unless given).
    /// </summary>
    private static string Sh(string script, TimeSpan? limit = null) => FixtureHost.Remote is null
        ? Wsl(script)
        : FixtureHost.RunRemoteBashAsync(script, limit).GetAwaiter().GetResult();

    /// <summary>The one-time seeding's limit on the container: 75 MB of text, 1 GiB and 10 000 files.</summary>
    private static readonly TimeSpan SeedLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The content of one of run.sh's marker files once it is there. On the
    /// container one ssh command waits for it on the server, so the client is
    /// not busy polling while it is being measured.
    /// </summary>
    private static async Task<string> WhenThereAsync(string name, CancellationToken cancellation)
    {
        if (FixtureHost.Remote is not null)
        {
            // Its own ssh, so a cancelled waiter can be stopped (vetting K-19).
            // Killing the local ssh alone does not end the loop on the fixture:
            // it has no pty and writes nothing, so it gets neither SIGHUP nor
            // SIGPIPE. The script prints its own pid first, and a cancel kills
            // that pid there too (round 4's vet, V12-11).
            using Process waiter = Process.Start(FixtureHost.StartRemote("bash -s"))
                ?? throw new InvalidOperationException("ssh did not start");
            _ = waiter.StandardError.ReadToEndAsync(CancellationToken.None);
            await waiter.StandardInput.WriteAsync($"echo $$; while [ ! -e /tmp/bench/{name} ]; do sleep 0.05; done; cat /tmp/bench/{name}\n").ConfigureAwait(false);
            waiter.StandardInput.Close();
            Task<string?> pidLine = waiter.StandardOutput.ReadLineAsync(CancellationToken.None).AsTask();
            try
            {
                await waiter.WaitForExitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The pid comes as soon as the remote bash runs; a waiter
                // cancelled before its ssh connected has none to kill there.
                string? pid = null;
                try
                {
                    pid = await pidLine.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // The ssh never got the script running.
                }

                if (int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int remotePid))
                {
                    _ = await FixtureHost.RunRemoteBashAsync($"kill {remotePid} 2>/dev/null; true").ConfigureAwait(false);
                }

                try
                {
                    waiter.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Already gone.
                }

                throw;
            }

            _ = await pidLine.ConfigureAwait(false);
            return (await waiter.StandardOutput.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false)).Trim();
        }

        string path = Path.Combine(benchUnc, name);
        while (!File.Exists(path))
        {
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }

        return File.ReadAllText(path);
    }

    /// <summary>
    /// Waits for run.sh's start marker, samples the client processes until the
    /// server-side time appears, and returns the time, client CPU and peak memory.
    /// </summary>
    private static async Task<Run> MeasureAsync(string label, Func<IReadOnlyList<Process>> clients, Func<Process, string>? kind = null)
    {
        // A waiter that is still running when a measurement fails is
        // cancelled (and its ssh killed), not left on the fixture (vetting K-19).
        using var waiters = new CancellationTokenSource();
        Task<string>? start = null;
        Task<string>? time = null;
        try
        {
            kind ??= p => p.ProcessName;
            start = WhenThereAsync($"{label}-{RunId}.start", waiters.Token);
            time = WhenThereAsync($"{label}-{RunId}.time", waiters.Token);
            var watch = Stopwatch.StartNew();
            while (!start.IsCompleted)
            {
                Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(60), $"{label}: run.sh never started");
                await Task.Delay(50);
            }

            // Per process: CPU at the start, and the kind it is reported under.
            var before = new Dictionary<int, (string Kind, double Cpu)>();
            foreach (Process p in clients())
            {
                before[p.Id] = (kind(p), Cpu([p]));
            }

            double peak = 0;
            var peakByKind = new Dictionary<string, double>();
            watch.Restart();
            while (!time.IsCompleted)
            {
                Assert.IsTrue(watch.Elapsed < TimeSpan.FromMinutes(10), $"{label}: did not finish in 10 minutes");
                IReadOnlyList<Process> now = clients();
                peak = Math.Max(peak, WorkingSetMb(now));
                foreach (IGrouping<string, Process> group in now.GroupBy(p => before.TryGetValue(p.Id, out var b) ? b.Kind : kind(p)))
                {
                    peakByKind[group.Key] = Math.Max(peakByKind.GetValueOrDefault(group.Key), WorkingSetMb(group));
                }

                await Task.Delay(200);
            }

            var cpuByKind = new Dictionary<string, double>();
            foreach (Process p in clients())
            {
                (string k, double atStart) = before.TryGetValue(p.Id, out var b) ? b : (kind(p), 0);
                cpuByKind[k] = cpuByKind.GetValueOrDefault(k) + Cpu([p]) - atStart;
            }

            double seconds = double.Parse((await time).Trim(), CultureInfo.InvariantCulture);
            var byKind = cpuByKind.Keys.Union(peakByKind.Keys)
                .ToDictionary(k => k, k => (cpuByKind.GetValueOrDefault(k), peakByKind.GetValueOrDefault(k)));
            return new Run(seconds, cpuByKind.Values.Sum(), peak, byKind);
        }
        finally
        {
            waiters.Cancel();

            // A cancelled waiter has stopped its loop on the fixture before the
            // measurement's own failure goes on (round 4's vet, V12-11).
            await StoppedAsync(start).ConfigureAwait(false);
            await StoppedAsync(time).ConfigureAwait(false);
        }
    }

    /// <summary>Waits for a cancelled <see cref="WhenThereAsync"/>, which kills its fixture loop; its own failure is not the test's.</summary>
    private static async Task StoppedAsync(Task? waiter)
    {
        if (waiter is null)
        {
            return;
        }

        try
        {
            await waiter.WaitAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or InvalidOperationException)
        {
            // Cancelled, or the kill could not be sent: the measurement's own
            // result or failure is what the test reports.
        }
    }

    private static double Cpu(IEnumerable<Process> processes) => processes.Sum(p =>
    {
        try
        {
            p.Refresh();
            return p.TotalProcessorTime.TotalSeconds;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    });

    private static double WorkingSetMb(IEnumerable<Process> processes) => processes.Sum(p =>
    {
        try
        {
            p.Refresh();
            return p.WorkingSet64 / (1024.0 * 1024.0);
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    });

    private void Report(string scenario, string file, IReadOnlyList<Run> runs)
    {
        Run median = runs.OrderBy(r => r.Seconds).ElementAt(runs.Count / 2);
        double mb = FileMb(file);
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH | {scenario,-28} | {file,-5} {mb,4:0} MB | {median.Seconds,6:0.00} s | {mb / median.Seconds,6:0.0} MB/s | client CPU {median.CpuSeconds,6:0.00} s | peak {median.PeakMb,5:0} MB | runs {string.Join(" / ", runs.Select(r => r.Seconds.ToString("0.00", CultureInfo.InvariantCulture)))}"));
        if (median.ByKind.Count > 1)
        {
            TestContext.WriteLine("BENCH |   by process: " + string.Join(" · ", median.ByKind
                .OrderByDescending(pair => pair.Value.Cpu)
                .Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key} {pair.Value.Cpu:0.00} s CPU, {pair.Value.PeakMb:0} MB"))));
        }
    }

    private static string[] SshArgs(string label, string file, string knownHosts, int wait = 0) =>
    [
        "-tt", "-p", "2222", "-i", key, "-c", Cipher,
        "-o", "BatchMode=yes", "-o", "LogLevel=ERROR",
        "-o", $"UserKnownHostsFile={knownHosts}", "-o", "GlobalKnownHostsFile=NUL",
        "-o", "StrictHostKeyChecking=accept-new",
        "sshtest@127.0.0.1", Remote(label, file, wait),
    ];

    // ------------------------------------------------------------ transport

    [TestMethod]
    public async Task Transport_native_openssh_to_nul()
    {
        string knownHosts = Path.Combine(work, "known_hosts");
        foreach (string file in Files)
        {
            var runs = new List<Run>();
            for (int i = 0; i < Runs; i++)
            {
                string label = $"ssh-nul-{file}-{i}";
                var info = new ProcessStartInfo(SshExe)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                };
                foreach (string arg in SshArgs(label, file, knownHosts))
                {
                    info.ArgumentList.Add(arg);
                }

                using Process ssh = Process.Start(info)!;
                Task drain = ssh.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                runs.Add(await MeasureAsync(label, () => [ssh]));
                await ssh.WaitForExitAsync();
                await drain;
            }

            Report("ssh.exe → NUL", file, runs);
        }
    }

    [TestMethod]
    public async Task Transport_app_session_discarding()
    {
        foreach (string file in Files)
        {
            var runs = new List<Run>();
            for (int i = 0; i < Runs; i++)
            {
                string label = $"session-{file}-{i}";
                var session = new Session();
                session.DataReceived += _ => { };
                await session.ConnectAsync(
                    "sshtest@127.0.0.1:2222",
                    new AuthRequest { Kind = AuthKind.Key, KeyPath = key },
                    Columns,
                    Rows,
                    Path.Combine(work, "known_hosts-session"),
                    _ => true);
                await using (session)
                {
                    TestContext.WriteLine($"session cipher {session.CipherAlgorithm}");
                    session.Write(Encoding.UTF8.GetBytes(Remote(label, file) + "\r"));
                    using var self = Process.GetCurrentProcess();
                    runs.Add(await MeasureAsync(label, () => [self]));
                }
            }

            Report("app Session (SSH.NET) → discard", file, runs);
        }
    }

    [TestMethod]
    [DataRow("chacha20-poly1305@openssh.com")]
    [DataRow("aes256-gcm@openssh.com")]
    public async Task Transport_sshnet_by_cipher(string cipher)
    {
        // Raw SSH.NET with one cipher, to see whether the cipher is the limit.
        var info = new ConnectionInfo("127.0.0.1", 2222, "sshtest", new PrivateKeyAuthenticationMethod("sshtest", new PrivateKeyFile(key)));
        AllowList.Apply(info);
        foreach (string other in info.Encryptions.Keys.Where(k => k != cipher).ToArray())
        {
            _ = info.Encryptions.Remove(other);
        }

        using var client = new SshClient(info);
        client.HostKeyReceived += (_, e) => e.CanTrust = true;
        client.Connect();
        var runs = new List<Run>();
        for (int i = 0; i < Runs; i++)
        {
            string label = $"sshnet-{cipher[..6]}-{i}";
            using ShellStream shell = client.CreateShellStream("xterm-256color", Columns, Rows, 0, 0, 65536);
            var reader = new Thread(() =>
            {
                byte[] buffer = new byte[65536];
                try
                {
                    while (shell.Read(buffer, 0, buffer.Length) > 0)
                    {
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            }) { IsBackground = true };
            reader.Start();
            shell.WriteLine(Remote(label, "plain"));
            using var self = Process.GetCurrentProcess();
            runs.Add(await MeasureAsync(label, () => [self]));
        }

        Report($"SSH.NET {cipher[..cipher.IndexOf('@', StringComparison.Ordinal)]}", "plain", runs);
    }

    // ------------------------------------------------------------- terminal

    [TestMethod]
    public async Task Terminal_windows_terminal_with_openssh()
    {
        (int columns, int rows) = ComparisonGrid();

        // Windows Terminal hosts every window in one process, so an already
        // running instance is reused: its CPU is counted as a delta over the
        // run (other idle tabs add little), its memory includes those windows.
        Process[] alreadyRunning = Process.GetProcessesByName("WindowsTerminal");
        double idleCpu;
        try
        {
            double before = Cpu(alreadyRunning);
            await Task.Delay(5000);
            idleCpu = Math.Max(0, Cpu(alreadyRunning) - before);
        }
        finally
        {
            foreach (Process process in alreadyRunning)
            {
                process.Dispose();
            }
        }

        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH | Windows Terminal idle CPU in 5 s (processes already running): {idleCpu:0.000} s"));

        string knownHosts = Path.Combine(work, "known_hosts");
        string wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");

        string directory = Path.Combine(work, "app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using AppDriver app = await AppDriver.StartAsync(AppExe, directory);
        Term page = await ConnectAppAsync(app);
        string[] helpParts = app.Get("StatusLine").Current.HelpText.Split(" · ");
        string appCipher = helpParts[3];
        TestContext.WriteLine($"app cipher {appCipher}");
        TestContext.WriteLine($"app grid {helpParts[^1]}");

        const int CountedRuns = 5;
        var appRuns = new Dictionary<string, List<Run>> { ["plain"] = [], ["color"] = [] };
        var terminalRuns = new Dictionary<string, List<Run>> { ["plain"] = [], ["color"] = [] };

        // One process: SSH, the bridge and the native terminal.
        IReadOnlyList<Process> AppClients() => [Process.GetProcessById(app.ProcessId)];

        async Task<Run> RunAppAsync(string label, string file)
        {
            app.BringToFront();
            await page.RunAsync(Remote(label, file, wait: 3));
            Run run = await MeasureAsync(label, AppClients, _ => "Ssh.App (SSH + native terminal)");
            await Task.Delay(2500);
            await page.RunAsync("clear");
            return run;
        }

        async Task<Run> RunWindowsTerminalAsync(string label, string file)
        {
            DateTime launched = DateTime.Now.AddSeconds(-1);
            var info = new ProcessStartInfo(wt) { UseShellExecute = false };
            foreach (string arg in new[] { "-w", "new", "--size", $"{columns},{rows}", "new-tab", "--title", TerminalTitle, SshExe })
            {
                info.ArgumentList.Add(arg);
            }

            foreach (string arg in SshArgs(label, file, knownHosts, wait: 3))
            {
                info.ArgumentList.Add(arg);
            }

            using Process launcher = Process.Start(info)!;
            // The terminal, its console host and ssh.exe, all started by this run.
            IReadOnlyList<Process> Clients() =>
            [
                .. Process.GetProcessesByName("WindowsTerminal"),
                .. TerminalProcesses
                    .SelectMany(Process.GetProcessesByName)
                    .Where(p =>
                    {
                        try
                        {
                            return p.StartTime >= launched;
                        }
                        catch (InvalidOperationException)
                        {
                            return false;
                        }
                    }),
            ];

            await PutTerminalOnTopAsync(label);
            Run run = await MeasureAsync(label, Clients, p => p.ProcessName switch
            {
                "WindowsTerminal" => "WindowsTerminal (UI + renderer + VT parser)",
                "OpenConsole" => "OpenConsole (ConPTY)",
                _ => "ssh.exe (SSH)",
            });
            await Task.Delay(3000); // the tab closes when ssh exits
            return run;
        }

        void ReportClient(string scenario, string file, List<Run> runs, string cipher, bool appFont)
        {
            Report(scenario, file, runs);
            string cpu = string.Join(" / ", runs.Select(r => r.CpuSeconds.ToString("0.00", CultureInfo.InvariantCulture)));
            string peak = string.Join(" / ", runs.Select(r => r.PeakMb.ToString("0", CultureInfo.InvariantCulture)));
            string font = appFont ? " | font " + AppSettings.DefaultFontSize.ToString(CultureInfo.InvariantCulture) : string.Empty;
            TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"BENCH |   {scenario} {file}: CPU per run {cpu} s | peak per run {peak} MB | cipher {cipher}{font}"));
        }

        // The Windows Terminal warm run sets the comparison's grid; stty size prints rows first.
        _ = await RunWindowsTerminalAsync("side-wt-plain-warm", "plain");
        (int gridColumns, int gridRows) = await SttySizeAsync("side-wt-plain-warm");
        if (gridColumns != columns || gridRows != rows)
        {
            TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"BENCH | Windows Terminal reported {gridColumns}x{gridRows}, not the asked {columns}x{rows}"));
        }

        await SizeToGridAsync(app, page, gridColumns, gridRows);

        _ = await RunAppAsync("side-app-plain-warm", "plain");
        await AssertSttySizeAsync("side-app-plain-warm", gridColumns, gridRows);
        for (int round = 0; round < CountedRuns; round++)
        {
            string appLabel = $"side-app-plain-{round}";
            string wtLabel = $"side-wt-plain-{round}";
            if (round % 2 == 0)
            {
                appRuns["plain"].Add(await RunAppAsync(appLabel, "plain"));
                await AssertSttySizeAsync(appLabel, gridColumns, gridRows);
                terminalRuns["plain"].Add(await RunWindowsTerminalAsync(wtLabel, "plain"));
                await AssertSttySizeAsync(wtLabel, gridColumns, gridRows);
            }
            else
            {
                terminalRuns["plain"].Add(await RunWindowsTerminalAsync(wtLabel, "plain"));
                await AssertSttySizeAsync(wtLabel, gridColumns, gridRows);
                appRuns["plain"].Add(await RunAppAsync(appLabel, "plain"));
                await AssertSttySizeAsync(appLabel, gridColumns, gridRows);
            }
        }

        ReportClient("fkshh (native terminal)", "plain", appRuns["plain"], appCipher, appFont: true);
        ReportClient("Windows Terminal + ssh.exe", "plain", terminalRuns["plain"], Cipher, appFont: false);

        _ = await RunWindowsTerminalAsync("side-wt-color-warm", "color");
        await AssertSttySizeAsync("side-wt-color-warm", gridColumns, gridRows);
        _ = await RunAppAsync("side-app-color-warm", "color");
        await AssertSttySizeAsync("side-app-color-warm", gridColumns, gridRows);
        for (int round = 0; round < CountedRuns; round++)
        {
            string appLabel = $"side-app-color-{round}";
            string wtLabel = $"side-wt-color-{round}";
            if (round % 2 == 0)
            {
                appRuns["color"].Add(await RunAppAsync(appLabel, "color"));
                await AssertSttySizeAsync(appLabel, gridColumns, gridRows);
                terminalRuns["color"].Add(await RunWindowsTerminalAsync(wtLabel, "color"));
                await AssertSttySizeAsync(wtLabel, gridColumns, gridRows);
            }
            else
            {
                terminalRuns["color"].Add(await RunWindowsTerminalAsync(wtLabel, "color"));
                await AssertSttySizeAsync(wtLabel, gridColumns, gridRows);
                appRuns["color"].Add(await RunAppAsync(appLabel, "color"));
                await AssertSttySizeAsync(appLabel, gridColumns, gridRows);
            }
        }

        ReportClient("fkshh (native terminal)", "color", appRuns["color"], appCipher, appFont: true);
        ReportClient("Windows Terminal + ssh.exe", "color", terminalRuns["color"], Cipher, appFont: false);
    }

    private const string TerminalTitle = "ssh-bench";
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>The comparison's grid: 169x33, or SSH_BENCH_GRID=&lt;columns&gt;x&lt;rows&gt;.</summary>
    private static (int Columns, int Rows) ComparisonGrid()
    {
        string? grid = Environment.GetEnvironmentVariable("SSH_BENCH_GRID");
        if (grid is null)
        {
            return (Columns, Rows);
        }

        string[] parts = grid.Split('x');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int columns) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int rows) &&
            columns > 0 && rows > 0)
        {
            return (columns, rows);
        }

        throw new AssertFailedException($"SSH_BENCH_GRID must be <columns>x<rows> (for example 169x33); got '{grid}'");
    }

    /// <summary>run.sh's stty size file: rows first, then columns.</summary>
    private static async Task<(int Columns, int Rows)> SttySizeAsync(string label)
    {
        string text = (await WhenThereAsync($"{label}-{RunId}.size", CancellationToken.None).ConfigureAwait(false)).Trim();
        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int rows) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int columns) ||
            rows <= 0 || columns <= 0)
        {
            throw new AssertFailedException($"{label}: stty size wrote '{text}'");
        }

        return (columns, rows);
    }

    private static async Task AssertSttySizeAsync(string label, int columns, int rows)
    {
        (int reportedColumns, int reportedRows) = await SttySizeAsync(label).ConfigureAwait(false);
        Assert.AreEqual((columns, rows), (reportedColumns, reportedRows), $"{label}: run.sh's .size file");
    }

    /// <summary>Finds the new Windows Terminal window by its title and puts it on top before run.sh starts.</summary>
    private static async Task PutTerminalOnTopAsync(string label)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            IntPtr window = FindWindow(null, TerminalTitle);
            if (window != IntPtr.Zero)
            {
                _ = SetWindowPos(window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                return;
            }

            if (File.Exists(Path.Combine(benchUnc, $"{label}-{RunId}.start")))
            {
                Assert.Fail($"the Windows Terminal window titled '{TerminalTitle}' was not there when .start appeared for {label}");
            }

            Assert.IsTrue(waited.Elapsed < TimeSpan.FromSeconds(60), $"{label}: run.sh never started and no '{TerminalTitle}' window appeared");
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// Resizes the app's window until its terminal is <paramref name="columns"/>×<paramref name="rows"/>,
    /// at the top-left so the whole window is on screen. Ten tries, then it says which size it reached.
    /// </summary>
    private static async Task SizeToGridAsync(AppDriver app, Term page, int columns, int rows)
    {
        app.Move(0, 0);
        for (int resizes = 0; ; resizes++)
        {
            (int presentColumns, int presentRows) = PresentGrid(app);
            if (presentColumns == columns && presentRows == rows)
            {
                return;
            }

            if (resizes == 10)
            {
                Assert.Fail($"the terminal reached {presentColumns}×{presentRows}, not {columns}×{rows}: set SSH_BENCH_GRID to a size that fits");
            }

            Rect window = app.Window.Current.BoundingRectangle;
            Rect terminal = page.Element.Current.BoundingRectangle;
            double width = window.Width + ((columns - presentColumns) * terminal.Width / presentColumns);
            double height = window.Height + ((rows - presentRows) * terminal.Height / presentRows);
            app.Resize(width, height);

            // The status line catches up with the resize; no change yet is not an error.
            var waiting = Stopwatch.StartNew();
            while (waiting.Elapsed < TimeSpan.FromSeconds(2) && PresentGrid(app) == (presentColumns, presentRows))
            {
                await Task.Delay(50);
            }
        }
    }

    /// <summary>The grid in the last part of StatusLine's help text, columns×rows.</summary>
    private static (int Columns, int Rows) PresentGrid(AppDriver app)
    {
        string help = app.Get("StatusLine").Current.HelpText;
        string[] parts = help.Split(" · ")[^1].Split('×');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int columns) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int rows) ||
            columns <= 0 || rows <= 0)
        {
            throw new AssertFailedException($"the grid is not the last part of StatusLine's help text: '{help}'");
        }

        return (columns, rows);
    }

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowTitle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    private static string FixturePassword => File.ReadAllText(Path.Combine(RepoRoot, "tests", "sshd", "out", "password")).Trim();

    /// <summary>The client that was launched, while it runs: another one of its name is the user's.</summary>
    private static Func<IReadOnlyList<Process>> Only(Process launcher) => () => launcher.HasExited ? [] : [Process.GetProcessById(launcher.Id)];

    /// <summary>
    /// MobaXterm's processes of <paramref name="name"/> started since then: its programs run from its own
    /// folder or the one it unpacks to (<c>Mxt…</c>), and any other ssh or bash is the user's.
    /// </summary>
    private static Func<IReadOnlyList<Process>> MobaSince(string name, DateTime launched) => () =>
        [.. Process.GetProcessesByName(name).Where(p =>
        {
            try
            {
                return p.StartTime >= launched && p.MainModule?.FileName is { } path &&
                    (path.Contains(@"\MobaXterm\", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\Mxt", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        })];

    [TestMethod]
    public async Task Terminal_putty()
    {
        // Portable putty.exe (official build, not installed): SSH_BENCH_PUTTY.
        string putty = Environment.GetEnvironmentVariable("SSH_BENCH_PUTTY") ?? string.Empty;
        if (!File.Exists(putty))
        {
            Assert.Inconclusive("set SSH_BENCH_PUTTY to a putty.exe");
        }

        // The window size and cipher come from a saved session; PuTTY keeps
        // those in the registry. Everything it adds is removed afterwards.
        const string root = @"Software\SimonTatham";
        bool hadRoot = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root) is not null;
        string seed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "putty.rnd");
        bool hadSeed = File.Exists(seed);
        string passwordFile = Path.Combine(work, "putty-password");
        File.WriteAllText(passwordFile, FixturePassword);
        string hostKey = KnownHosts.Fingerprint(Convert.FromBase64String(
            File.ReadAllText(Path.Combine(RepoRoot, "tests", "sshd", "out", "host_ed25519.pub")).Split(' ')[1]));
        try
        {
            using (Microsoft.Win32.RegistryKey session = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(root + @"\PuTTY\Sessions\ssh-bench"))
            {
                session.SetValue("TermWidth", Columns, Microsoft.Win32.RegistryValueKind.DWord);
                session.SetValue("TermHeight", Rows, Microsoft.Win32.RegistryValueKind.DWord);
                session.SetValue("Cipher", "chacha20,aes,3des,WARN,des,blowfish,arcfour");
                session.SetValue("CloseOnExit", 1, Microsoft.Win32.RegistryValueKind.DWord);
                session.SetValue("ScrollbackLines", 10000, Microsoft.Win32.RegistryValueKind.DWord);
            }

            foreach (string file in Files)
            {
                var runs = new List<Run>();
                for (int i = 0; i < Runs; i++)
                {
                    string label = $"putty-{file}-{i}";
                    string command = Path.Combine(work, $"putty-{label}.cmd");
                    File.WriteAllText(command, Remote(label, file));
                    var info = new ProcessStartInfo(putty) { UseShellExecute = false };
                    foreach (string arg in new[]
                    {
                        "-load", "ssh-bench", "-ssh", "-P", "2222", "-l", "sshtest", "-pwfile", passwordFile,
                        "-hostkey", hostKey, "-m", command, "127.0.0.1",
                    })
                    {
                        info.ArgumentList.Add(arg);
                    }

                    using Process launcher = Process.Start(info)!;
                    runs.Add(await MeasureAsync(label, Only(launcher), _ => "putty.exe (SSH + terminal)"));
                    await Task.Delay(3000); // closes on a clean exit
                    foreach (Process left in Only(launcher)())
                    {
                        left.Kill();
                    }
                }

                Report("PuTTY 0.85", file, runs);
            }
        }
        finally
        {
            File.Delete(passwordFile);
            if (hadRoot)
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root + @"\PuTTY\Sessions\ssh-bench", throwOnMissingSubKey: false);
            }
            else
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            }

            if (!hadSeed && File.Exists(seed))
            {
                File.Delete(seed);
            }
        }
    }

    [TestMethod]
    public async Task Terminal_securecrt()
    {
        string crt = @"C:\Program Files\VanDyke Software\Clients\SecureCRT.exe";
        if (!File.Exists(crt))
        {
            Assert.Inconclusive("SecureCRT is not installed");
        }

        // A configuration folder of its own (/F): the user's sessions, host
        // keys and settings are never read or written.
        string config = Path.Combine(work, "securecrt-config");
        string defaults = Path.Combine(config, "Sessions", "Default.ini");
        if (!File.Exists(defaults))
        {
            // The first start writes the default session; then it is adjusted.
            using Process created = Process.Start(new ProcessStartInfo(crt) { UseShellExecute = false, ArgumentList = { "/F", config } })!;
            await Task.Delay(5000);
            foreach (Process p in Only(created)())
            {
                p.Kill();
                p.WaitForExit(5000);
            }
        }

        // Same grid, scrollback and cipher order as PuTTY and Windows Terminal + ssh.exe.
        string ini = File.ReadAllText(defaults);
        ini = System.Text.RegularExpressions.Regex.Replace(ini, "D:\"Rows\"=[0-9a-f]{8}", $"D:\"Rows\"={Rows:x8}");
        ini = System.Text.RegularExpressions.Regex.Replace(ini, "D:\"Cols\"=[0-9a-f]{8}", $"D:\"Cols\"={Columns:x8}");
        ini = System.Text.RegularExpressions.Regex.Replace(ini, "D:\"Scrollback\"=[0-9a-f]{8}", $"D:\"Scrollback\"={10000:x8}");
        ini = System.Text.RegularExpressions.Regex.Replace(ini, "S:\"Cipher List\"=[^\r\n]*", "S:\"Cipher List\"=chacha20-poly1305@openssh.com,aes256-gcm@openssh.com,aes128-gcm@openssh.com,aes256-ctr");
        File.WriteAllText(defaults, ini);
        foreach (string file in Files)
        {
            var runs = new List<Run>();
            for (int i = 0; i < Runs; i++)
            {
                string label = $"crt-{file}-{i}";
                string script = Path.Combine(work, $"crt-{label}.vbs");
                File.WriteAllText(script, $$"""
                    #$language = "VBScript"
                    #$interface = "1.0"
                    Sub Main
                      crt.Screen.Synchronous = True
                      crt.Screen.WaitForString "$ ", 30
                      crt.Screen.Synchronous = False
                      crt.Screen.Send "{{Remote(label, file)}}; exit" & vbCr
                    End Sub
                    """);
                var info = new ProcessStartInfo(crt) { UseShellExecute = false };
                foreach (string arg in new[]
                {
                    "/F", config, "/SCRIPT", script, "/SSH2", "/ACCEPTHOSTKEYS", "/L", "sshtest",
                    "/PASSWORD", FixturePassword, "/P", "2222", "127.0.0.1",
                })
                {
                    info.ArgumentList.Add(arg);
                }

                using Process launcher = Process.Start(info)!;
                Func<IReadOnlyList<Process>> mine = Only(launcher);
                var waiting = Stopwatch.StartNew();
                while (mine().Count == 0)
                {
                    Assert.IsTrue(waiting.Elapsed < TimeSpan.FromSeconds(20), "no new SecureCRT process: the launch may have gone to an already running one");
                    await Task.Delay(100);
                }

                runs.Add(await MeasureAsync(label, mine, _ => "SecureCRT (SSH + terminal)"));
                await Task.Delay(2500);
                foreach (Process left in mine())
                {
                    left.Kill();
                    left.WaitForExit(5000);
                }
            }

            Report("SecureCRT 9.7", file, runs);
        }
    }

    [TestMethod]
    public async Task Terminal_mobaxterm()
    {
        string moba = @"C:\Program Files (x86)\Mobatek\MobaXterm\MobaXterm.exe";
        if (!File.Exists(moba))
        {
            Assert.Inconclusive("MobaXterm is not installed");
        }

        if (Process.GetProcessesByName("MobaXterm").Length > 0)
        {
            Assert.Inconclusive("close MobaXterm first: the test starts its own and ends it");
        }

        // MobaXterm runs the command in its own terminal (-newtab) with its
        // bundled OpenSSH. The script waits while the window is sized to the
        // grid the other clients use, then connects with a private copy of the
        // test key (removed again) and no X11 forwarding.
        static string Cygwin(string path) => "/drives/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');
        string script = Path.Combine(work, "moba-run.sh");
        File.WriteAllText(script, $"""
            #!/bin/bash
            sleep 4
            cp {Cygwin(key)} ~/.bench_key
            chmod 600 ~/.bench_key
            ssh -tt -p 2222 -i ~/.bench_key -c {Cipher} -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR -o ForwardX11=no sshtest@127.0.0.1 "$1"
            rm -f ~/.bench_key

            """.Replace("\r\n", "\n", StringComparison.Ordinal));
        string[] kinds = ["MobaXterm", "XWin_MobaX", "ssh", "bash"];
        // MobaXterm is slow enough that 96 MB takes many minutes a run:
        // SSH_BENCH_MOBA_FILES picks the files (e.g. "plain5,color").
        string[] files = Environment.GetEnvironmentVariable("SSH_BENCH_MOBA_FILES") is { Length: > 0 } chosen
            ? chosen.Split(',')
            : Files;
        foreach (string file in files)
        {
            var runs = new List<Run>();
            for (int i = 0; i < Runs; i++)
            {
                string label = $"moba-{file}-{i}";
                DateTime launched = DateTime.Now.AddSeconds(-1);
                var info = new ProcessStartInfo(moba) { UseShellExecute = false };
                info.ArgumentList.Add("-newtab");
                info.ArgumentList.Add($"bash {Cygwin(script)} '{Remote(label, file)}'");
                using Process launcher = Process.Start(info)!;
                IReadOnlyList<Process> Clients() => [.. kinds.SelectMany(kind => MobaSince(kind, launched)())];
                try
                {
                    // 2050×860 px is 169×33 cells with MobaXterm's default font at
                    // 125 % (calibrated with stty size on this machine). The window
                    // refuses a resize until it has finished starting: retry.
                    var waiting = Stopwatch.StartNew();
                    while (true)
                    {
                        Assert.IsTrue(waiting.Elapsed < TimeSpan.FromSeconds(20), "MobaXterm's window could not be sized");
                        try
                        {
                            // Its visible form, not MainWindowHandle (a hidden Delphi owner window).
                            if (MobaSince("MobaXterm", launched)() is [var mobaProcess, ..] &&
                                AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, mobaProcess.Id)) is { } form)
                            {
                                ((TransformPattern)form.GetCurrentPattern(TransformPattern.Pattern)).Resize(2050, 860);
                                break;
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            // not ready yet
                        }

                        await Task.Delay(200);
                    }

                    runs.Add(await MeasureAsync(label, Clients, p => p.ProcessName switch
                    {
                        "MobaXterm" => "MobaXterm (terminal)",
                        "XWin_MobaX" => "XWin_MobaX (its X server)",
                        "ssh" => "ssh (its OpenSSH)",
                        _ => "bash (its shell)",
                    }));
                    await Task.Delay(2500);
                }
                finally
                {
                    // Only what this run started; a killed session can't remove its key copy.
                    foreach (Process left in Clients())
                    {
                        left.Kill();
                        left.WaitForExit(5000);
                    }

                    File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MobaXterm", "home", ".bench_key"));
                }
            }

            Report("MobaXterm 26.6", file, runs);
        }

        File.Delete(script);
    }

    /// <summary>
    /// MobaXterm's own SSH session type (its built-in SSH engine). Needs a saved
    /// session named <c>bench</c> (127.0.0.1:2222, sshtest, the test key, X11
    /// off), made by the user: MobaXterm's config is theirs. The test only
    /// starts it (-bookmark), types the command with posted messages, and ends
    /// the process, which never rewrites the config.
    /// </summary>
    [TestMethod]
    public async Task Terminal_mobaxterm_session()
    {
        string moba = @"C:\Program Files (x86)\Mobatek\MobaXterm\MobaXterm.exe";
        if (!File.Exists(moba))
        {
            Assert.Inconclusive("MobaXterm is not installed");
        }

        if (Process.GetProcessesByName("MobaXterm").Length > 0)
        {
            Assert.Inconclusive("close MobaXterm first: the test starts its own and ends it");
        }

        string[] files = Environment.GetEnvironmentVariable("SSH_BENCH_MOBA_FILES") is { Length: > 0 } chosen
            ? chosen.Split(',')
            : Files;
        string[] kinds = ["MobaXterm", "XWin_MobaX"];
        // The newest login shell of the test user: a new one means the session is in
        // (a count is not enough: shells of earlier, killed sessions are still closing).
        static string NewestShell() => Wsl("pgrep -n -u sshtest -x bash || true");
        foreach (string file in files)
        {
            var runs = new List<Run>();
            for (int i = 0; i < Runs; i++)
            {
                string label = $"mobassh-{file}-{i}";
                DateTime launched = DateTime.Now.AddSeconds(-1);
                string shellBefore = NewestShell();
                var info = new ProcessStartInfo(moba) { UseShellExecute = false, ArgumentList = { "-bookmark", "bench" } };
                using Process launcher = Process.Start(info)!;
                IReadOnlyList<Process> Clients() => [.. kinds.SelectMany(kind => MobaSince(kind, launched)())];
                try
                {
                    // 2050×900 px is 169×33 cells in a MobaXterm SSH tab at 125 %
                    // (checked with stty size); it refuses a resize while starting.
                    AutomationElement? form = null;
                    var waiting = Stopwatch.StartNew();
                    while (form is null)
                    {
                        Assert.IsTrue(waiting.Elapsed < TimeSpan.FromSeconds(20), "MobaXterm's window could not be sized");
                        try
                        {
                            if (MobaSince("MobaXterm", launched)() is [var mobaProcess, ..] &&
                                AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, mobaProcess.Id)) is { } found)
                            {
                                ((TransformPattern)found.GetCurrentPattern(TransformPattern.Pattern)).Resize(2050, 900);
                                form = found;
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            // not ready yet
                        }

                        await Task.Delay(200);
                    }

                    while (NewestShell() is var newest && (newest.Length == 0 || newest == shellBefore))
                    {
                        Assert.IsTrue(waiting.Elapsed < TimeSpan.FromSeconds(30), "the bench session did not log in");
                        await Task.Delay(200);
                    }

                    await Task.Delay(1000);
                    IntPtr terminal = FocusedWindow(new IntPtr(form.Current.NativeWindowHandle));
                    foreach (char c in Remote(label, file))
                    {
                        _ = PostMessage(terminal, 0x102, c, 1); // WM_CHAR
                    }

                    _ = PostMessage(terminal, 0x100, 0x0D, 0x001C0001);
                    _ = PostMessage(terminal, 0x102, '\r', 0x001C0001);
                    _ = PostMessage(terminal, 0x101, 0x0D, unchecked((nint)0xC01C0001));
                    runs.Add(await MeasureAsync(label, Clients, p => p.ProcessName == "MobaXterm" ? "MobaXterm (SSH + terminal)" : "XWin_MobaX (its X server)"));
                    await Task.Delay(2500);
                }
                finally
                {
                    foreach (Process left in Clients())
                    {
                        left.Kill();
                        left.WaitForExit(5000);
                    }
                }
            }

            Report("MobaXterm 26.6 SSH session", file, runs);
        }
    }

    /// <summary>The window with keyboard focus on <paramref name="hwnd"/>'s UI thread.</summary>
    private static IntPtr FocusedWindow(IntPtr hwnd)
    {
        uint thread = GetWindowThreadProcessId(hwnd, out _);
        var gui = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref gui) && gui.Focus != IntPtr.Zero ? gui.Focus : hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Active;
        public IntPtr Focus;
        public IntPtr Capture;
        public IntPtr MenuOwner;
        public IntPtr MoveSize;
        public IntPtr Caret;
        public int CaretLeft;
        public int CaretTop;
        public int CaretRight;
        public int CaretBottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);

    private static string AppExe => Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
        ? published
        : Path.Combine(RepoRoot, "src", "Ssh.App", "bin", "Release", "net11.0-windows", "win-x64", "GlitchPipe.exe");

    /// <summary>
    /// Connects to the fixture and answers the host-key question where the app
    /// now asks it: in the tab's terminal. The question moved there from the
    /// connect dialog in the UI redo after 29 Nov; the 29 Nov benchmark answered
    /// that dialog's Yes, so this is the same user action through the control the
    /// app now uses. Only the lookup/wait changed — what is measured and how it
    /// is timed are untouched.
    /// </summary>
    private static async Task<Term> ConnectAppAsync(AppDriver app)
    {
        app.SetValue("TargetField", $"sshtest@{FixtureHost.Address}:2222");
        app.SelectAuth("key");
        await app.PickKeyAsync(key);
        app.Invoke("ConnectButton");
        Term page = await app.ActiveTerminalAsync();
        await AppDriver.WaitAsync(
            () => app.Pills() is { Length: > 0 } pills &&
                  pills[0].Current.ItemStatus.Contains("asks", StringComparison.Ordinal) &&
                  page.Text().Contains("Accept and save? (y/n):", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            "the host-key question in the terminal");
        await page.TypeAsync("yes");
        await page.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            "the session to connect");
        return page;
    }

    [TestMethod]
    public async Task Terminal_keystroke_echo_latency()
    {
        // A character is posted to the terminal window (as a key would arrive),
        // goes through the control, SSH and bash, and the echo comes back. Two
        // clocks: inside the app (SSH_ECHO_TRACE: key sent to the control → its
        // echo parsed into the control's buffer), and here, stopped by the
        // terminal's UI Automation text-changed event, which adds cross-process
        // event delivery: an upper bound.
        string directory = Path.Combine(work, "app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string trace = Path.Combine(directory, "echo.txt");
        await using AppDriver app = await AppDriver.StartAsync(AppExe, directory, new Dictionary<string, string> { ["SSH_ECHO_TRACE"] = trace });
        app.BringToFront();
        await Task.Delay(250);
        Term page = await ConnectAppAsync(app);
        await page.RunAsync("PS1='$ '; echo lat-$((1+1))");
        await page.WaitForAsync("lat-2");
        await Task.Delay(500);
        File.Delete(trace); // only the measured keys below

        var changed = new SemaphoreSlim(0);
        var clock = Stopwatch.StartNew();
        long stamp = 0;
        System.Windows.Automation.AutomationEventHandler handler = (_, _) =>
        {
            Interlocked.Exchange(ref stamp, clock.ElapsedTicks);
            changed.Release();
        };
        System.Windows.Automation.Automation.AddAutomationEventHandler(
            System.Windows.Automation.TextPattern.TextChangedEvent, page.Element, System.Windows.Automation.TreeScope.Element, handler);
        var times = new List<double>();
        try
        {
            for (int i = 0; i < 60; i++)
            {
                while (changed.CurrentCount > 0)
                {
                    await changed.WaitAsync();
                }

                long start = clock.ElapsedTicks;
                await page.TypeAsync(((char)('a' + (i % 26))).ToString());
                if (await changed.WaitAsync(TimeSpan.FromSeconds(2)))
                {
                    times.Add((Interlocked.Read(ref stamp) - start) * 1000.0 / Stopwatch.Frequency);
                }

                await Task.Delay(40);
            }
        }
        finally
        {
            System.Windows.Automation.Automation.RemoveAutomationEventHandler(
                System.Windows.Automation.TextPattern.TextChangedEvent, page.Element, handler);
        }

        List<double> inside = [.. File.ReadAllLines(trace).Select(line => double.Parse(line, CultureInfo.InvariantCulture)).Order()];
        await page.TypeAsync("\u0015");
        times.Sort();
        Assert.IsTrue(times.Count >= 50, $"only {times.Count} echoes seen");
        Assert.IsTrue(inside.Count >= 50, $"only {inside.Count} echoes traced in the app");
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH | keystroke echo round trip (fkshh) | median {inside[inside.Count / 2]:0.00} ms | p90 {inside[(int)(inside.Count * 0.9)]:0.00} ms | best {inside[0]:0.00} ms (in the app: key to echo parsed by the control)"));
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH | keystroke echo round trip (fkshh) | median {times[times.Count / 2]:0.0} ms | p90 {times[(int)(times.Count * 0.9)]:0.0} ms | best {times[0]:0.0} ms (to the UIA text event)"));
    }

    [TestMethod]
    public async Task Terminal_this_app()
    {
        if (Environment.GetEnvironmentVariable("SSH_BENCH_READ_AB") == "1")
        {
            await ReadSizeAsync();
            return;
        }

        string directory = Path.Combine(work, "app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using AppDriver app = await AppDriver.StartAsync(AppExe, directory);
        Term page = await ConnectAppAsync(app);
        string[] helpParts = app.Get("StatusLine").Current.HelpText.Split(" · ");
        TestContext.WriteLine($"app cipher {helpParts[3]}");
        string grid = helpParts[^1];
        TestContext.WriteLine($"app grid {grid}");

        // One process: SSH, the bridge and the native terminal.
        IReadOnlyList<Process> Clients() => [Process.GetProcessById(app.ProcessId)];

        foreach (string file in Files)
        {
            var runs = new List<Run>();
            for (int i = 0; i < Runs; i++)
            {
                string label = $"app-{file}-{i}";
                await page.RunAsync(Remote(label, file));
                runs.Add(await MeasureAsync(label, Clients, _ => "Ssh.App (SSH + native terminal)"));
                await Task.Delay(2500);
                await page.RunAsync("clear");
            }

            Report("fkshh (native terminal)", file, runs);
        }
    }

    /// <summary>
    /// SSH_BENCH_READ_AB=1: the same exe twice, one reading 64 KiB at a time
    /// (SSH_READ_KIB=64) and one 32, side by side, their runs alternating so
    /// drift on the machine or the network hits both. Four runs of each file
    /// for each; gen 2 collections come from the app's own ui-load trace line.
    /// </summary>
    private async Task ReadSizeAsync()
    {
        const int Rounds = 4;
        int[] sizes = [64, 32];
        var apps = new List<(int Kib, AppDriver App, Term Page)>();
        try
        {
            foreach (int kib in sizes)
            {
                string directory = Path.Combine(work, $"ab{kib}-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                AppDriver app = await AppDriver.StartAsync(AppExe, directory, new Dictionary<string, string>
                {
                    ["SSH_READ_KIB"] = kib.ToString(CultureInfo.InvariantCulture),
                });
                app.Resize(900, 700);
                app.Move(apps.Count * 920, 0);
                apps.Add((kib, app, await ConnectAppAsync(app)));
            }

            foreach (string file in Files)
            {
                var runs = sizes.ToDictionary(kib => kib, _ => new List<Run>());
                var gen2Before = new Dictionary<int, int>();
                foreach ((int kib, AppDriver app, _) in apps)
                {
                    gen2Before[kib] = await Gen2Async(app);
                }

                for (int round = 0; round < Rounds; round++)
                {
                    foreach ((int kib, AppDriver app, Term page) in apps)
                    {
                        string label = $"ab{kib}-{file}-{round}";
                        await page.RunAsync(Remote(label, file));
                        runs[kib].Add(await MeasureAsync(label, () => [Process.GetProcessById(app.ProcessId)], _ => "Ssh.App"));
                        await Task.Delay(2500);
                        await page.RunAsync("clear");
                    }
                }

                foreach ((int kib, AppDriver app, _) in apps)
                {
                    Report($"read {kib} KiB", file, runs[kib]);
                    int gen2 = await Gen2Async(app) - gen2Before[kib];
                    TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"BENCH |   read {kib} KiB {file}: gen2 {gen2} over {Rounds} runs | CPU per run {string.Join(" / ", runs[kib].Select(r => r.CpuSeconds.ToString("0.00", CultureInfo.InvariantCulture)))} s | peak per run {string.Join(" / ", runs[kib].Select(r => r.PeakMb.ToString("0", CultureInfo.InvariantCulture)))} MB"));
                }
            }
        }
        finally
        {
            foreach ((_, AppDriver app, _) in apps)
            {
                await app.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// File copies: this app's CopyQueue against Windows' sftp.exe — one 1 GiB
    /// file and 10,000 files of 4 KiB, each way, direct and through a jump host,
    /// three runs each, medians (PLAN.md 7.1; documentation/BENCHMARKS.md).
    /// SSH_BENCH=1 only, against the fixture container.
    /// </summary>
    [TestMethod]
    public async Task Files_this_app_against_sftp()
    {
        const string user = "sshtest";
        const int port = 2222;
        string host = FixtureHost.Address;
        string outDir = Path.Combine(RepoRoot, "tests", "sshd", "out");
        string privateKey = Path.Combine(work, "copy_ed25519");
        File.Copy(Path.Combine(outDir, "client_ed25519"), privateKey, overwrite: true);

        string knownHosts = Path.Combine(work, "copy_known_hosts");

        // The fixture's own host key, for the address and port sftp.exe dials:
        // ssh-keyscan alone left the container's line out, and sftp.exe refused
        // its key (the two new items, Task 2).
        string fixtureKey = Path.Combine(outDir, "host_ed25519.pub");
        File.WriteAllText(knownHosts, File.Exists(fixtureKey)
            ? $"[{host}]:2222 {string.Join(' ', File.ReadAllText(fixtureKey).Trim().Split(' ')[..2])}\n"
            : Keyscan(host));

        static string Keyscan(string name)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keyscan.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string argument in new[] { "-p", "2222", "-t", "ed25519", name })
            {
                info.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(info)!;
            string output = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return output;
        }

        const string remoteRoot = "/tmp/bench/copy";
        string localRoot = Path.Combine(work, "copy");
        string localBig = Path.Combine(localRoot, "one.bin");
        string localMany = Path.Combine(localRoot, "many");
        Directory.CreateDirectory(localRoot);
        Sh($"mkdir -p {remoteRoot}/many {remoteRoot}/into && chmod 777 {remoteRoot}/into && ([ -s {remoteRoot}/one.bin ] || head -c 1073741824 /dev/urandom > {remoteRoot}/one.bin)", SeedLimit);
        Sh($"if [ ! -d {remoteRoot}/many/seed ]; then mkdir -p {remoteRoot}/many/seed; for i in $(seq -w 1 10000); do head -c 4096 /dev/urandom > {remoteRoot}/many/f$i.bin; done; touch {remoteRoot}/many/seed; fi", SeedLimit);

        if (!File.Exists(localBig))
        {
            RunSftp(upload: false, jump: false, remotePath: $"{remoteRoot}/one.bin", localPath: localBig, folder: false);
        }

        if (!Directory.Exists(localMany) || Directory.GetFiles(localMany).Length != 10000)
        {
            if (Directory.Exists(localMany))
            {
                Directory.Delete(localMany, recursive: true);
            }

            Directory.CreateDirectory(localMany);
            for (int i = 1; i <= 10000; i++)
            {
                File.WriteAllBytes(Path.Combine(localMany, $"f{i:00000}.bin"), new byte[4096]);
            }
        }

        var appRuns = new List<double>();
        var sftpRuns = new List<double>();
        var rows = new List<(string Case, string Way, string Link, double App, double Sftp)>();
        foreach (string which in new[] { "1 GiB file", "10,000 4 KiB files" })
        {
            bool folder = which != "1 GiB file";
            foreach (bool upload in new[] { false, true })
            {
                foreach (bool jump in new[] { false, true })
                {
                    appRuns.Clear();
                    sftpRuns.Clear();
                    for (int run = 0; run < Runs; run++)
                    {
                        Clean(folder);
                        appRuns.Add(await AppCopyAsync(upload, jump, folder));
                        if (!jump)
                        {
                            // sftp.exe's -J hangs on this box (no bytes, no CPU, > 40 min):
                            // its jump rows are left out, and the app's are the jump measure.
                            Clean(folder);
                            sftpRuns.Add(RunSftp(upload, jump: false, folder ? $"{remoteRoot}/many" : $"{remoteRoot}/one.bin", folder ? Path.Combine(localRoot, "back") : Path.Combine(localRoot, "back", "one.bin"), folder));
                        }
                    }

                    rows.Add((which, upload ? "up" : "down", jump ? "jump host" : "direct", Median(appRuns), jump ? double.NaN : Median(sftpRuns)));
                }
            }
        }

        var text = new StringBuilder();
        _ = text.AppendLine("case | way | link | this app | sftp.exe");
        foreach ((string which, string way, string link, double app, double sftp) in rows)
        {
            string Format(double seconds) => which.StartsWith("1 GiB", StringComparison.Ordinal)
                ? string.Create(CultureInfo.InvariantCulture, $"{1024 / seconds:0.0} MB/s")
                : string.Create(CultureInfo.InvariantCulture, $"{10000 / seconds:0.0} files/s");
            string sftpCell = double.IsNaN(sftp) ? "— (its -J hangs here)" : Format(sftp);
            _ = text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{which} | {way} | {link} | {Format(app)} | {sftpCell}"));
        }

        TestContext.WriteLine(text.ToString());
        // The table goes to the test output only: documentation/BENCHMARKS.md keeps
        // the current figures and is updated by hand (2026-12-11: appended runs
        // had piled up there).

        void Clean(bool folder)
        {
            string localBack = Path.Combine(localRoot, "back");
            Directory.CreateDirectory(localBack);
            string localTarget = folder ? Path.Combine(localBack, "many") : Path.Combine(localBack, "one.bin");
            if (Directory.Exists(localTarget))
            {
                Directory.Delete(localTarget, recursive: true);
            }
            else if (File.Exists(localTarget))
            {
                File.Delete(localTarget);
            }

            Sh(folder ? $"rm -rf {remoteRoot}/into/many" : $"rm -f {remoteRoot}/into/one.bin");
        }

        async Task<double> AppCopyAsync(bool upload, bool jump, bool folder)
        {
            var options = jump
                ? new ConnectOptions { Jump = new JumpHost("jump", $"{user}@{host}:{port}", new AuthRequest { Kind = AuthKind.Key, KeyPath = privateKey }) }
                : new ConnectOptions();
            var session = new Session();
            var watch = Stopwatch.StartNew(); // with the login, which sftp.exe's time has in it, too
            await session.ConnectAsync(
                $"{user}@{host}:{port}",
                new AuthRequest { Kind = AuthKind.Key, KeyPath = privateKey },
                Columns,
                Rows,
                knownHosts,
                _ => true,
                options: options);
            await using (session)
            {
                RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "no files");
                await using (files)
                {
                    var queue = new CopyQueue(new LocalFiles(), files);
                    CopyItem item = folder
                        ? upload
                            ? new CopyItem(CopyDirection.ToServer, localRoot, new FileEntry("many", FileKind.Folder, 0, DateTime.UtcNow, false), $"{remoteRoot}/into")
                            : new CopyItem(CopyDirection.ToHere, remoteRoot, new FileEntry("many", FileKind.Folder, 0, DateTime.UtcNow, false), Path.Combine(localRoot, "back"))
                        : upload
                            ? new CopyItem(CopyDirection.ToServer, localRoot, new FileEntry("one.bin", FileKind.File, 1073741824, DateTime.UtcNow, false), $"{remoteRoot}/into")
                            : new CopyItem(CopyDirection.ToHere, remoteRoot, new FileEntry("one.bin", FileKind.File, 1073741824, DateTime.UtcNow, false), Path.Combine(localRoot, "back"));
                    CopyReport report = await queue.Add([item]).WaitAsync(TimeSpan.FromMinutes(20));
                    watch.Stop();
                    Assert.AreEqual(folder ? 10000 : 1, report.Copied, report.Summary);
                    return watch.Elapsed.TotalSeconds;
                }
            }
        }

        double RunSftp(bool upload, bool jump, string remotePath, string localPath, bool folder)
        {
            string batch = Path.Combine(work, $"copy-{Guid.NewGuid():N}.txt");
            File.WriteAllText(batch, upload
                ? (folder ? $"put -r \"{localMany}\" {remoteRoot}/into" : $"put \"{localBig}\" {remoteRoot}/into/one.bin")
                : (folder ? $"get -r \"{remotePath}\" \"{localPath}\"" : $"get \"{remotePath}\" \"{localPath}\"") + "\n");
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "OpenSSH", "sftp.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string argument in new[]
            {
                "-b", batch, "-i", privateKey, "-P", port.ToString(CultureInfo.InvariantCulture),
                "-c", AllowList.Cipher[0], // what the app gets from this server
                "-o", "BatchMode=yes", "-o", $"UserKnownHostsFile={knownHosts}", "-o", "StrictHostKeyChecking=yes",
            })
            {
                info.ArgumentList.Add(argument);
            }

            if (jump)
            {
                info.ArgumentList.Add("-J");
                info.ArgumentList.Add($"{user}@127.0.0.1:{port}");
            }

            info.ArgumentList.Add($"{user}@{host}");
            for (int attempt = 1; ; attempt++)
            {
                var watch = Stopwatch.StartNew();
                using Process process = Process.Start(info)!;
                string error = process.StandardError.ReadToEnd();
                _ = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                watch.Stop();
                if (process.ExitCode == 0)
                {
                    return watch.Elapsed.TotalSeconds;
                }

                if (attempt >= 2)
                {
                    Assert.Fail(error);
                }

                // A broken pipe under load is not a measurement (2026-12-10: one
                // run of the re-run hit it): the run is made once more.
                Thread.Sleep(1000);
            }
        }

        static double Median(List<double> values)
        {
            double[] sorted = [.. values.Order()];
            return sorted[sorted.Length / 2];
        }
    }

    /// <summary>The app's gen 2 collections so far, from the newest ui-load line of its key trace.</summary>
    private static async Task<int> Gen2Async(AppDriver app)
    {
        // The line is written for a second in which UI Automation was used.
        _ = app.Text("StatusLine");
        await Task.Delay(1300);
        _ = app.Text("StatusLine");
        await Task.Delay(1300);
        using var stream = new FileStream(app.KeyTracePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        string text = await reader.ReadToEndAsync();
        System.Text.RegularExpressions.Match last = System.Text.RegularExpressions.Regex.Matches(text, @"ui-load .* gen2=(\d+)").LastOrDefault()
            ?? throw new InvalidOperationException("no ui-load line with gen2 in the key trace");
        return int.Parse(last.Groups[1].Value, CultureInfo.InvariantCulture);
    }
}
