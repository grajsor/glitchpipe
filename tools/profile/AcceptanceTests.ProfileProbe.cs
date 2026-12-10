using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// Never part of the test project: copied into tests/Ssh.Tests on a throwaway
/// branch to profile the app on the build VM (TOOLING.md "Profiling the app").
/// One dotnet-trace session per action, attached to the running app, 20 rounds
/// each; the traces land in artifacts\focus\traces and come back in the run's zip.
/// </summary>
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task Probe_profile_actions()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "modern", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
                new { name = "other", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        // The repository: up from the test assembly to the folder with build.ps1;
        // the VM's focus run zips artifacts\focus and brings it back.
        DirectoryInfo? repo = new(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "build.ps1")))
        {
            repo = repo.Parent;
        }

        string folder = Path.Combine(repo!.FullName, "artifacts", "focus", "traces");
        Directory.CreateDirectory(folder);
        string tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools", "dotnet-trace.exe");
        Assert.IsTrue(File.Exists(tool), $"no {tool}");

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("other"); // a baseline tab that stays
        await AppDriver.WaitAsync(() => app.Pills().Length == 1 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the baseline tab");
        await AppDriver.PauseAsync(1000);

        await TracedAsync("settings", 45, async () =>
        {
            await app.ShowDrawerAsync();
            app.Invoke("DrawerSettings");
            await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card closed");
        });

        await TracedAsync("drawer", 25, async () =>
        {
            await app.ShowDrawerAsync();
            await app.HideDrawerAsync();
        });

        await TracedAsync("session", 50, async () =>
        {
            await app.OpenSavedAsync("modern");
            await AppDriver.WaitAsync(() => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "connected");
            AppDriver.Click(app.CloseTabButtons()[^1]);
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the tab closed");
        });

        async Task TracedAsync(string name, int seconds, Func<Task> action)
        {
            string trace = Path.Combine(folder, $"{name}.nettrace");
            using Process tracer = Process.Start(new ProcessStartInfo(tool, $"collect -p {app.ProcessId} -o \"{trace}\" --duration 00:00:00:{seconds:00}")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            })!;
            await AppDriver.PauseAsync(2500); // the session is attached
            var times = new List<double>();
            var watch = new Stopwatch();
            var all = Stopwatch.StartNew();
            for (int round = 0; round < 20; round++)
            {
                watch.Restart();
                await action();
                times.Add(watch.Elapsed.TotalMilliseconds);
            }

            all.Stop();
            await tracer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(seconds + 60));
            double[] sorted = [.. times.Order()];
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"PROBE | {name}: first {times[0]:0} ms, median {(sorted[9] + sorted[10]) / 2:0} ms, max {sorted[^1]:0}; 20 rounds in {all.Elapsed.TotalSeconds:0.0} s of a {seconds} s trace; {(File.Exists(trace) ? new FileInfo(trace).Length : -1)} bytes"));
            Assert.IsTrue(all.Elapsed.TotalSeconds + 2.5 < seconds, $"{name}: the rounds outran the trace");
        }
    }
}
