using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// The README's screenshots, taken from the real exe against the fixture with
/// made-up saved sessions (no real hosts: the connected ones are *.localhost names
/// on this PC, passed on to the fixture): three connected tabs, htop, input
/// sent to every tab, the drawer, the file tab, the Forwards card, the session
/// form, Settings' keyword highlighting, highlighted output, a local PowerShell
/// tab, two windows and the update card (a second start that is offered the real latest
/// release, so it needs scm.safehex.se). Runs with SSH_SCREENSHOTS=1 (writes documentation/images)
/// or with SSH_CATALOGUE_OUT set (writes there, so a focused run on the build VM
/// returns them: <c>ci\focus.ps1 -Filter TestCategory=Screenshots -Catalogue</c>).
/// </summary>
[TestClass]
[TestCategory("Screenshots")]
public sealed class Screenshots
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static readonly string[] Folders = ["prod", "ci", "home"];

    /// <summary>The names the pictures show for the fixture, and the port on this PC they lead through.</summary>
    private static readonly string[] DemoHosts = ["web-01.localhost", "db-primary.localhost", "build.localhost"];

    private const int DemoPort = 22022;

    [TestMethod]
    public async Task Readme_screenshots()
    {
        string? catalogue = Environment.GetEnvironmentVariable("SSH_CATALOGUE_OUT");
        if (Environment.GetEnvironmentVariable("SSH_SCREENSHOTS") != "1" && string.IsNullOrEmpty(catalogue))
        {
            Assert.Inconclusive("set SSH_SCREENSHOTS=1 (or SSH_CATALOGUE_OUT) to retake the README screenshots");
        }

        string repo = FixtureHost.RepoRoot;
        string images = string.IsNullOrEmpty(catalogue) ? Path.Combine(repo, "documentation", "images") : catalogue;
        Directory.CreateDirectory(images);
        string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
            ? published
            : Path.Combine(repo, "GlitchPipe.exe");
        string fixtureOut = Path.Combine(repo, "tests", "sshd", "out");
        string key = Path.Combine(fixtureOut, "client_ed25519");
        string directory = Path.Combine(Path.GetTempPath(), "ssh-shots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        // The fixture's host key, trusted up front so no question shows.
        string[] hostKey = File.ReadAllText(Path.Combine(fixtureOut, "host_ed25519.pub")).Split(' ');
        File.WriteAllText(
            Path.Combine(directory, "known_hosts"),
            string.Concat(DemoHosts.Select(host => $"[{host}]:{DemoPort} {hostKey[0]} {hostKey[1]}\n")));
        using var relay = new TcpListener(IPAddress.Loopback, DemoPort);
        relay.Start();
        _ = RelayAsync(relay);

        object Live(string name, string folder, int order, string forwards = "") => new
        {
            name, folder, host = DemoHosts[order - 1], port = DemoPort, user = "sshtest", auth = "key", keyPath = key,
            terminal = "xterm-256color", startup = true, startupOrder = order, forwards,
            // The prompt names the tab, not the fixture. Wait for "sshtest@<name>:" before
            // typing: the clear at its end would wipe what was typed before it.
            loginCommands = $$"""PS1='\[\e[1;32m\]sshtest@{{name}}\[\e[0m\]:\[\e[1;34m\]\w\[\e[0m\]\$ '; clear""",
        };
        object Saved(string name, string folder, string host, string user, string auth, int port = 22) => new
        {
            name, folder, host, port, user, auth, keyPath = string.Empty, terminal = "xterm-256color",
        };
        File.WriteAllText(Path.Combine(directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Folders,
            sessions = new object[]
            {
                Live("web-01", "prod", 1, "L 8080:127.0.0.1:80\nD 1080"),
                Live("db-primary", "prod", 2),
                Live("build-runner", "ci", 3),
                Saved("bastion", "prod", "bastion.example.com", "ops", "agent"),
                Saved("pi5", "home", "pi5.lan", "pi", "key"),
                Saved("nas", "home", "nas.lan", "admin", "password"),
                Saved("router", "home", "10.0.0.1", "admin", "password", 2222),
            },
        }));

        // Keyword highlighting on, with a line in each colour.
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            highlightKeywords = true,
            highlightRed = "error failed fatal",
            highlightYellow = "warning timeout",
            highlightGreen = "ok passed connected",
            highlightCyan = @"/\b\d{1,3}(\.\d{1,3}){3}\b/",
        }));

        // A few files on this PC's side of the file tab, at a tidy path. The
        // folder is the test's own: it is made here and removed only if it was.
        string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "glitchpipe-demo-projects");
        bool madeHome = !Directory.Exists(home);
        Directory.CreateDirectory(Path.Combine(home, "releases"));
        Directory.CreateDirectory(Path.Combine(home, "configs"));
        File.WriteAllText(Path.Combine(home, "deploy.sh"), "#!/bin/sh\necho deploy\n");
        File.WriteAllText(Path.Combine(home, "nginx.conf"), new string('#', 2400));
        File.WriteAllBytes(Path.Combine(home, "backup-2026-12-08.tar.gz"), new byte[3_400_000]);
        File.WriteAllText(Path.Combine(home, "notes.md"), "# notes\n");

        try
        {
            // A release's title bar: a version set here hides a dev build's "built … ago".
            var releaseEnv = new Dictionary<string, string> { ["SSH_UPDATE_VERSION"] = "261226.1" };
            await using (AppDriver app = await AppDriver.StartAsync(exe, directory, releaseEnv))
            {
                ResizeScaled(app);
                await AppDriver.WaitAsync(() => app.Pills().Length == 3, Wait, "the three startup tabs");
                await AppDriver.WaitAsync(
                    // A background tab whose shell has printed its prompt reads "off · new output".
                    () => app.Pills().All(pill => Connected(pill.Current.ItemStatus)),
                    Wait,
                    "the three tabs connected");

                // Something on every server to look at. The startup tabs connect in
                // the background: give the right-most one the keyboard with a click,
                // and wait for its prompt before typing.
                AppDriver.Click(app.Pills()[2]);
                await AppDriver.WaitAsync(() => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "build-runner in front");
                Term term = await app.ActiveTerminalAsync();
                await term.WaitForAsync("sshtest@build-runner:");
                await term.ClickAsync(5, 2);
                await term.RunAsync("mkdir -p ~/site/assets ~/site/logs ~/site/conf && cd ~/site && printf 'hello' > index.html && printf '#!/bin/sh' > deploy.sh && chmod +x deploy.sh && head -c 4200 /dev/zero > conf/nginx.conf && head -c 2300000 /dev/zero > logs/access.log && head -c 840000 /dev/zero > assets/app.js && printf '# site' > README.md && cd ~ && clear");

                // 1. The hero: three tabs, htop in the active one.
                await term.RunAsync("htop -u sshtest");
                await term.WaitForAsync("Tasks");
                await Task.Delay(2500);
                Catalogue.CatalogueShot(app, Path.Combine(images, "hero.png"));

                await term.TypeAsync("q");
                await term.RunAsync("clear");

                // The drawer over a still screen (htop redraws under a capture).
                await term.RunAsync("ls -l --color=always ~/site ~/site/*/");
                await term.WaitForAsync("access.log");
                await app.ShowDrawerAsync();
                await Task.Delay(600);
                Catalogue.CatalogueShot(app, Path.Combine(images, "drawer.png"));
                await app.HideDrawerAsync();
                await term.RunAsync("clear");

                // 2. Input sent to every tab: the pills' marks and the status line.
                await MenuAsync(app, "Send Input to All Tabs");
                await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("input to 3 tabs", StringComparison.Ordinal), Wait, "input to 3 tabs");
                await term.RunAsync("uname -sm && uptime && df -h / | tail -1");
                await term.WaitForAsync("load average");
                await Task.Delay(500);
                Catalogue.CatalogueShot(app, Path.Combine(images, "send-to-all.png"));
                await MenuAsync(app, "Send Input to All Tabs");
                await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains("input to", StringComparison.Ordinal), Wait, "sending off");

                // 4. The Settings dialog over the terminal: Terminal, at keyword highlighting.
                await app.OpenSettingsAsync();
                await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Wait, "Settings");
                app.Invoke("SettingsPageTerminal");
                await AppDriver.WaitAsync(() => app.Find("HighlightCheck") is not null, Wait, "the highlight section");
                // The highlight card is the page's foot: scrolled to the end, its preview shows.
                ((ScrollPattern)app.Get("FormScroll").GetCurrentPattern(ScrollPattern.Pattern)).SetScrollPercent(ScrollPattern.NoScroll, 100);
                await Task.Delay(600);
                Catalogue.CatalogueShot(app, Path.Combine(images, "settings.png"));
                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Wait, "Settings closed");

                // 5. The session form for a saved session.
                await app.EditSavedAsync("nas");
                await AppDriver.WaitAsync(() => app.Value("UserField") == "admin", Wait, "the form");
                await Task.Delay(400);
                Catalogue.CatalogueShot(app, Path.Combine(images, "dialog.png"));
                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Wait, "the form closed");

                // 6. The Forwards card on web-01, the first tab.
                AppDriver.Click(app.Pills()[0]);
                await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "web-01 in front");
                await MenuAsync(app, "Forwards…");
                await AppDriver.WaitAsync(() => app.IsShown("ForwardsCard"), Wait, "the Forwards card");
                await Task.Delay(600);
                Catalogue.CatalogueShot(app, Path.Combine(images, "forwards.png"));
                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("ForwardsCard"), Wait, "the card closed");

                // 7. The file tab on build-runner, the third.
                AppDriver.Click(app.Pills()[2]);
                await AppDriver.WaitAsync(() => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "build-runner in front");
                await MenuAsync(app, "Files (SFTP)");
                await AppDriver.WaitAsync(() => app.Pills().Length == 4, Wait, "the file tab");
                await AppDriver.WaitAsync(() => app.Find("RemoteFiles") is not null && app.Find("LocalFiles") is not null, Wait, "both panes");
                app.SetValue("LocalPath", home);
                app.Get("LocalPath").SetFocus();
                await app.KeyAsync(0x0D);
                await AppDriver.WaitAsync(() => app.Value("LocalPath") == home, Wait, "the local demo folder");
                app.SetValue("RemotePath", "/home/sshtest/site");
                app.Get("RemotePath").SetFocus();
                await app.KeyAsync(0x0D);
                await AppDriver.WaitAsync(() => app.Value("RemotePath") == "/home/sshtest/site", Wait, "the server's site folder");
                app.Get("RemoteFiles").SetFocus();
                await Task.Delay(1500);
                Catalogue.CatalogueShot(app, Path.Combine(images, "files.png"));

                // 8. Highlighted output: a made-up service log on db-primary, the second tab.
                AppDriver.Click(app.Pills()[1]);
                await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "db-primary in front");
                Term db = await app.ActiveTerminalAsync();
                await db.WaitForAsync("sshtest@db-primary:");
                await db.RunAsync("clear; printf '%s\\n' "
                    + "'22:41:02 replica 10.0.4.17 connected, lag 0.2 s' "
                    + "'22:41:05 checkpoint passed in 1.8 s' "
                    + "'22:41:09 warning: /var/lib/pg at 91% full' "
                    + "'22:41:12 backup to 10.0.9.3 failed: timeout after 30 s' "
                    + "'22:41:12 retrying backup in 60 s' "
                    + "'22:42:12 backup to 10.0.9.3 ok, 4.2 GB' "
                    + "'22:43:30 error: deadlock detected on orders, rolled back' "
                    + "'22:43:31 vacuum orders ok'");
                await db.WaitForAsync("vacuum orders ok");
                await Task.Delay(700);
                Catalogue.CatalogueShot(app, Path.Combine(images, "highlight.png"));

                // 9. A local PowerShell tab from the drawer's launch card, without a
                // profile and in the demo folder, so no user name shows.
                await app.DrawerLocalMenuAsync("Edit…");
                await AppDriver.WaitAsync(() => app.IsShown("LocalProgramField"), Wait, "the local program's box");
                app.SetValue("LocalProgramField", "pwsh.exe -NoLogo -NoProfile");
                app.Invoke("LocalProgramSave");
                await AppDriver.WaitAsync(() => app.Find("LocalProgramDialog") is null, Wait, "the box closed");
                await app.ShowDrawerAsync();
                app.Invoke("DrawerLaunch");
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("running · pwsh", StringComparison.Ordinal), Wait, "pwsh runs");
                Term local = await app.ActiveTerminalAsync();
                await local.WaitForAsync("PS ");
                await local.RunAsync($"Set-Location '{home}'; Clear-Host");
                await local.RunAsync("Get-ChildItem | Format-Table Mode, LastWriteTime, Length, Name -AutoSize; $PSVersionTable.PSVersion");
                await local.WaitForAsync("Major");
                await Task.Delay(700);
                Catalogue.CatalogueShot(app, Path.Combine(images, "local.png"));

                // 9a. Two windows: a second one from the tab menu, lower right
                // over the first, with db-primary opened in it from its drawer (web-01
                // has forwards, and a second copy of it could not listen on them).
                IntPtr[] before = app.AppWindowHandles();
                await MenuAsync(app, "New Window");
                AppDriver second = await app.WaitNewAppWindowAsync(before, "New Window");
                Rect first = app.WindowRect();
                second.Place(new Rect(first.Left + (first.Width * 0.3), first.Top + (first.Height * 0.3), first.Width * 0.8, first.Height * 0.8));
                await second.OpenSavedInNewTabAsync("db-primary");
                await AppDriver.WaitAsync(() => second.Pills().Length == 1 && Connected(second.Pills()[0].Current.ItemStatus), Wait, "db-primary connected in the second window");
                Term moved = await second.ActiveTerminalAsync();
                await moved.WaitForAsync("sshtest@db-primary:");
                await moved.RunAsync("clear; ls -l --color=always ~/site");
                await moved.WaitForAsync("index.html");
                await Task.Delay(700);
                Catalogue.CatalogueShot(app, Path.Combine(images, "windows.png"), all: true);
            }

            // 10. The update card: a second start that says it is 261225.2, so
            // the release server's latest signed release is offered.
            var updateEnv = new Dictionary<string, string>
            {
                ["SSH_UPDATE_URL"] = "https://scm.safehex.se/api/v1/repos/bmr/glitchpipe",
                ["SSH_UPDATE_VERSION"] = "261225.2",
                ["SSH_UPDATE_DELAY_MS"] = "500",
            };
            await using (AppDriver again = await AppDriver.StartAsync(exe, directory, updateEnv))
            {
                ResizeScaled(again);
                await AppDriver.WaitAsync(() => again.IsShown("UpdatePill"), TimeSpan.FromSeconds(90), "the update pill (downloads the release)");
                await AppDriver.WaitAsync(
                    () => again.Pills().Length >= 3 && again.Pills().Take(3).All(pill => Connected(pill.Current.ItemStatus)),
                    Wait,
                    "the startup tabs connected again");
                // A clean screen under the card (the login banner names this machine's address).
                Term runner = await again.ActiveTerminalAsync();
                await runner.WaitForAsync("sshtest@build-runner:");
                await runner.RunAsync("clear");
                await Task.Delay(500);
                AppDriver.Click(again.Get("UpdatePill"));
                await AppDriver.WaitAsync(() => again.IsShown("UpdateCard"), Wait, "the update card");
                await Task.Delay(600);
                Catalogue.CatalogueShot(again, Path.Combine(images, "update.png"));
                await again.EscapeAsync();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
            if (madeHome && Directory.Exists(home))
            {
                Directory.Delete(home, recursive: true);
            }
        }
    }

    /// <summary>Passes what comes in on this PC's demo port on to the fixture, until the listener stops.</summary>
    private static async Task RelayAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient near;
            try
            {
                near = await listener.AcceptTcpClientAsync();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (near)
                using (var far = new TcpClient())
                {
                    await far.ConnectAsync(FixtureHost.Address, 2222);
                    await Task.WhenAny(near.GetStream().CopyToAsync(far.GetStream()), far.GetStream().CopyToAsync(near.GetStream()));
                }
            });
        }
    }

    /// <summary>
    /// 1280 by 760 at 100%, the same layout at any display scale (the build
    /// laptop runs at 150%): SetWindowPos takes physical pixels.
    /// </summary>
    private static void ResizeScaled(AppDriver app)
    {
        double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
        app.ResizeWhileModal((int)Math.Round(1280 * scale), (int)Math.Round(760 * scale));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>A connected tab's pill status: "on" or "off", maybe with "new output" or "bell" after it, but no state word such as "connecting".</summary>
    private static bool Connected(string status) =>
        status is "on" or "off" or "off · new output" or "off · bell";

    /// <summary>Opens the window's tab menu for the active tab and clicks <paramref name="item"/>.</summary>
    private static async Task MenuAsync(AppDriver app, string item)
    {
        app.Invoke("TabMenuButton");
        AutomationElement element = await app.WaitMenuItemAsync(item, Wait);
        AppDriver.Click(element);
        await Task.Delay(300);
    }
}
