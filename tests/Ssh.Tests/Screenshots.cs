using System.IO;
using System.Text.Json;
using Renci.SshNet;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// The README's screenshots, taken from the real exe against the fixture with
/// made-up saved sessions (no real hosts): five connected tabs with their
/// colours, a made-up IRC client in tmux in the active one (tests/Ssh.Tests/
/// Screenshots/irc-demo.py, every name invented), input
/// sent to every tab, the drawer, the file tab, the Forwards card, the session
/// form and Settings. Runs with SSH_SCREENSHOTS=1 (writes documentation/images)
/// or with SSH_CATALOGUE_OUT set (writes there, so a focused run on the build VM
/// returns them: <c>ci\focus.ps1 -Filter TestCategory=Screenshots -Catalogue</c>).
/// </summary>
[TestClass]
[TestCategory("Screenshots")]
public sealed class Screenshots
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static readonly string[] Folders = ["prod", "ci", "home"];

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
            : Path.Combine(repo, "Ssh.App.exe");
        string fixtureOut = Path.Combine(repo, "tests", "sshd", "out");
        string key = Path.Combine(fixtureOut, "client_ed25519");
        string directory = Path.Combine(Path.GetTempPath(), "ssh-shots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        // The fixture's host key, trusted up front so no question shows.
        string[] hostKey = File.ReadAllText(Path.Combine(fixtureOut, "host_ed25519.pub")).Split(' ');
        File.WriteAllText(Path.Combine(directory, "known_hosts"), $"[{FixtureHost.Address}]:2222 {hostKey[0]} {hostKey[1]}\n");

        object Live(string name, string folder, int order, string colour, string forwards = "") => new
        {
            name, folder, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = key,
            terminal = "xterm-256color", startup = true, startupOrder = order, colour, forwards,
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
                Live("web-01", "prod", 1, "red", "L 8080:127.0.0.1:80\nD 1080"),
                Live("db-primary", "prod", 2, "red"),
                Live("build-runner", "ci", 3, "amber"),
                Live("api-logs", "ci", 4, "violet"),
                Live("irc", "home", 5, "blue"),
                Saved("bastion", "prod", "bastion.example.com", "ops", "agent"),
                Saved("pi5", "home", "pi5.lan", "pi", "key"),
                Saved("nas", "home", "nas.lan", "admin", "password"),
                Saved("router", "home", "10.0.0.1", "admin", "password", 2222),
            },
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

        // The made-up IRC client and tmux's look, in sshtest's home on the fixture.
        string demo = Path.Combine(repo, "tests", "Ssh.Tests", "Screenshots");
        using (var sftp = new SftpClient(FixtureHost.Address, 2222, "sshtest", new PrivateKeyFile(key)))
        {
            sftp.Connect();
            foreach (string file in new[] { "irc-demo.py", "tmux-demo.conf" })
            {
                using FileStream stream = File.OpenRead(Path.Combine(demo, file));
                sftp.UploadFile(stream, "/home/sshtest/" + file, canOverride: true);
            }
        }

        await using AppDriver app = await AppDriver.StartAsync(exe, directory);
        try
        {
            app.Resize(1440, 900);
            await AppDriver.WaitAsync(() => app.Pills().Length == 5, Wait, "the five startup tabs");
            await AppDriver.WaitAsync(
                () => app.Pills().All(pill => pill.Current.ItemStatus is "on" or "off"),
                Wait,
                "the five tabs connected");

            // The hero: tabs that are doing something. api-logs keeps printing
            // (its tab shows new output), db-primary rings its bell a moment
            // after it is left, and irc runs the made-up client in tmux.
            AppDriver.Click(app.Pills()[3]);
            await AppDriver.WaitAsync(() => app.Pills()[3].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "api-logs in front");
            Term logs = await app.ActiveTerminalAsync();
            await logs.WaitForAsync("sshtest@");
            await logs.RunAsync("while :; do echo \"$(date +%T) GET /api/health 200 3ms\"; sleep 1; done");
            AppDriver.Click(app.Pills()[1]);
            await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "db-primary in front");
            Term db = await app.ActiveTerminalAsync();
            await db.WaitForAsync("sshtest@");
            await db.RunAsync("sleep 4; printf '\\a'");
            AppDriver.Click(app.Pills()[4]);
            await AppDriver.WaitAsync(() => app.Pills()[4].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "irc in front");
            Term irc = await app.ActiveTerminalAsync();
            await irc.WaitForAsync("sshtest@");
            await irc.RunAsync("tmux -f ~/tmux-demo.conf new-session -s demo -n weechat \"python3 ~/irc-demo.py 1\" \\; split-window -v -p 42 \"python3 ~/irc-demo.py 2\" \\; select-pane -t 0");
            await irc.WaitForAsync("#homelab");
            await irc.WaitForAsync("#c64");
            await Task.Delay(6000); // the bell and a few log lines land in the background tabs
            Catalogue.CatalogueShot(app, Path.Combine(images, "hero.png"));
            app.Resize(1280, 760);

            // Something on every server to look at. The startup tabs connect in
            // the background: give the right-most one the keyboard with a click,
            // and wait for its prompt before typing.
            AppDriver.Click(app.Pills()[2]);
            await AppDriver.WaitAsync(() => app.Pills()[2].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Wait, "build-runner in front");
            Term term = await app.ActiveTerminalAsync();
            await term.WaitForAsync("sshtest@");
            await term.ClickAsync(5, 2);
            await term.RunAsync("mkdir -p ~/site/assets ~/site/logs ~/site/conf && cd ~/site && printf 'hello' > index.html && printf '#!/bin/sh' > deploy.sh && chmod +x deploy.sh && head -c 4200 /dev/zero > conf/nginx.conf && head -c 2300000 /dev/zero > logs/access.log && head -c 840000 /dev/zero > assets/app.js && printf '# site' > README.md && cd ~ && clear");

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
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("input to 5 tabs", StringComparison.Ordinal), Wait, "input to 5 tabs");
            await term.RunAsync("uname -srm && uptime && df -h / | tail -1");
            await term.WaitForAsync("load average");
            await Task.Delay(500);
            Catalogue.CatalogueShot(app, Path.Combine(images, "send-to-all.png"));
            await MenuAsync(app, "Send Input to All Tabs");
            await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains("input to", StringComparison.Ordinal), Wait, "sending off");

            // 4. The Settings dialog over the terminal, Appearance with the colour swatches.
            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Wait, "Settings");
            app.Invoke("SettingsPageAppearance");
            await Task.Delay(400);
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
        }
        finally
        {
            // The demo's tmux and the log loop end with the server's sessions; stop them anyway.
            try
            {
                using var ssh = new SshClient(FixtureHost.Address, 2222, "sshtest", new PrivateKeyFile(key));
                ssh.Connect();
                _ = ssh.RunCommand("tmux kill-server; rm -f ~/irc-demo.py ~/tmux-demo.conf");
            }
            catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException)
            {
            }

            Directory.Delete(directory, recursive: true);
            if (madeHome && Directory.Exists(home))
            {
                Directory.Delete(home, recursive: true);
            }
        }
    }

    /// <summary>Opens the window's tab menu for the active tab and clicks <paramref name="item"/>.</summary>
    private static async Task MenuAsync(AppDriver app, string item)
    {
        app.Invoke("TabMenuButton");
        AutomationElement element = await app.WaitMenuItemAsync(item, Wait);
        AppDriver.Click(element);
        await Task.Delay(300);
    }
}
