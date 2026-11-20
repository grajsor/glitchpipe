using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Session = Ssh.App.Session;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// Where does the time go: SSH transport or terminal rendering? The same files
/// are streamed through native OpenSSH (ssh.exe), SSH.NET, Windows Terminal +
/// ssh.exe, and this app. Each run is timed on the server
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

        string distro = Wsl("echo $WSL_DISTRO_NAME");
        benchUnc = $@"\\wsl.localhost\{distro}\tmp\bench";

        // Files are made once; run.sh marks the start and writes the server-side
        // time of `cat` when it is done, then waits so client CPU can be sampled.
        Wsl("""
            set -e
            mkdir -p /tmp/bench && chmod 1777 /tmp/bench
            sudo rm -f /tmp/bench/*.start /tmp/bench/*.time /tmp/bench/*.tmp
            [ -s /tmp/bench/plain.txt ] || head -c 75000000 /dev/urandom | base64 -w 100 > /tmp/bench/plain.txt
            [ -s /tmp/bench/color.txt ] || awk 'BEGIN{srand(1); for(i=0;i<60000;i++){l=""; for(j=0;j<10;j++) l=l sprintf("\033[38;5;%dmx\033[48;2;%d;%d;%dm word%02d", int(rand()*256), int(rand()*256), int(rand()*256), int(rand()*256), j); print l "\033[0m"}}' > /tmp/bench/color.txt
            cat > /tmp/bench/run.sh <<'EOF'
            #!/bin/bash
            label=$1; file=$2
            umask 022
            # Same terminal modes for every client. IUTF8 slows the server's pty
            # output (~12 % here); the app sends it, Windows' ssh.exe does not.
            stty iutf8
            rm -f /tmp/bench/$label.time
            touch /tmp/bench/$label.start
            sleep 1.5
            TIMEFORMAT=%R
            { time cat "$file"; } 2> /tmp/bench/$label.tmp
            mv /tmp/bench/$label.tmp /tmp/bench/$label.time
            sleep 2
            EOF
            chmod 755 /tmp/bench/run.sh
            chmod 644 /tmp/bench/*.txt
            """);

        // Windows OpenSSH refuses keys other users can read: use a private copy.
        work = Path.Combine(Path.GetTempPath(), "ssh-bench");
        Directory.CreateDirectory(work);
        key = Path.Combine(work, "client_ed25519");
        if (File.Exists(key))
        {
            return; // made read-only by an earlier run
        }

        File.Copy(Path.Combine(RepoRoot, "tests", "sshd", "out", "client_ed25519"), key, overwrite: true);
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
    }

    // ------------------------------------------------------------- plumbing

    private sealed record Run(double Seconds, double CpuSeconds, double PeakMb, IReadOnlyDictionary<string, (double Cpu, double PeakMb)> ByKind);

    private static string Remote(string label, string file) => $"bash /tmp/bench/run.sh {label}-{RunId} /tmp/bench/{file}.txt";

    private static long FileMb(string file) => new FileInfo(Path.Combine(benchUnc, file + ".txt")).Length / (1024 * 1024);

    /// <summary>
    /// Waits for run.sh's start marker, samples the client processes until the
    /// server-side time appears, and returns the time, client CPU and peak memory.
    /// </summary>
    private static async Task<Run> MeasureAsync(string label, Func<IReadOnlyList<Process>> clients, Func<Process, string>? kind = null)
    {
        kind ??= p => p.ProcessName;
        string start = Path.Combine(benchUnc, $"{label}-{RunId}.start");
        string time = Path.Combine(benchUnc, $"{label}-{RunId}.time");
        var watch = Stopwatch.StartNew();
        while (!File.Exists(start))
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
        while (!File.Exists(time))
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

        double seconds = double.Parse(File.ReadAllText(time).Trim(), CultureInfo.InvariantCulture);
        var byKind = cpuByKind.Keys.Union(peakByKind.Keys)
            .ToDictionary(k => k, k => (cpuByKind.GetValueOrDefault(k), peakByKind.GetValueOrDefault(k)));
        return new Run(seconds, cpuByKind.Values.Sum(), peak, byKind);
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

    private static string[] SshArgs(string label, string file, string knownHosts) =>
    [
        "-tt", "-p", "2222", "-i", key, "-c", Cipher,
        "-o", "BatchMode=yes", "-o", "LogLevel=ERROR",
        "-o", $"UserKnownHostsFile={knownHosts}", "-o", "GlobalKnownHostsFile=NUL",
        "-o", "StrictHostKeyChecking=accept-new",
        "sshtest@127.0.0.1", Remote(label, file),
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
        // Windows Terminal hosts every window in one process, so an already
        // running instance is reused: its CPU is counted as a delta over the
        // run (other idle tabs add little), its memory includes those windows.
        TestContext.WriteLine($"Windows Terminal already running: {Process.GetProcessesByName("WindowsTerminal").Length > 0}");
        string knownHosts = Path.Combine(work, "known_hosts");
        string wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        foreach (string file in Files)
        {
            var runs = new List<Run>();
            for (int i = 0; i < Runs; i++)
            {
                string label = $"wt-{file}-{i}";
                DateTime launched = DateTime.Now.AddSeconds(-1);
                var info = new ProcessStartInfo(wt) { UseShellExecute = false };
                foreach (string arg in new[] { "-w", "new", "--size", $"{Columns},{Rows}", "new-tab", "--title", "ssh-bench", SshExe })
                {
                    info.ArgumentList.Add(arg);
                }

                foreach (string arg in SshArgs(label, file, knownHosts))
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

                runs.Add(await MeasureAsync(label, Clients, p => p.ProcessName switch
                {
                    "WindowsTerminal" => "WindowsTerminal (UI + renderer + VT parser)",
                    "OpenConsole" => "OpenConsole (ConPTY)",
                    _ => "ssh.exe (SSH)",
                }));
                await Task.Delay(3000); // the tab closes when ssh exits
            }

            Report("Windows Terminal + ssh.exe", file, runs);
        }
    }

    private static string AppExe => Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
        ? published
        : Path.Combine(RepoRoot, "src", "Ssh.App", "bin", "Release", "net11.0-windows", "win-x64", "Ssh.App.exe");

    [TestMethod]
    public async Task Terminal_keystroke_echo_latency()
    {
        // A character is posted to the terminal window (as a key would arrive),
        // goes through the control, SSH and bash, and the echo is drawn. The
        // clock stops at the terminal's UI Automation text-changed event, so
        // the cross-process event delivery is included: an upper bound.
        string directory = Path.Combine(work, "app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using AppDriver app = await AppDriver.StartAsync(AppExe, directory);
        _ = await app.ConnectAsync("sshtest@127.0.0.1:2222", keyPath: key);
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("PS1='$ '; echo lat-$((1+1))");
        await page.WaitForAsync("lat-2");
        await Task.Delay(500);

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

        await page.TypeAsync("\u0015");
        times.Sort();
        Assert.IsTrue(times.Count >= 50, $"only {times.Count} echoes seen");
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH | keystroke echo round trip (this app) | median {times[times.Count / 2]:0.0} ms | p90 {times[(int)(times.Count * 0.9)]:0.0} ms | best {times[0]:0.0} ms (to the UIA text event)"));
    }

    [TestMethod]
    public async Task Terminal_this_app()
    {
        string directory = Path.Combine(work, "app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using AppDriver app = await AppDriver.StartAsync(AppExe, directory);
        _ = await app.ConnectAsync("sshtest@127.0.0.1:2222", keyPath: key);
        TestContext.WriteLine($"app cipher {app.Text("StatusLine").Split(" · ")[2]}");
        Term page = await app.ActiveTerminalAsync();
        string grid = app.Text("StatusLine").Split(" · ")[^1];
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

            Report("this app (native terminal)", file, runs);
        }
    }
}
