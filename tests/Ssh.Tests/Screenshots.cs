using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// The README's screenshots, taken from the real exe against the WSL fixture
/// with made-up saved sessions (no real hosts). Only with SSH_SCREENSHOTS=1;
/// writes documentation/images/*.png.
/// </summary>
[TestClass]
[TestCategory("Screenshots")]
public sealed class Screenshots
{
    [TestMethod]
    public async Task Readme_screenshots()
    {
        if (Environment.GetEnvironmentVariable("SSH_SCREENSHOTS") != "1")
        {
            Assert.Inconclusive("set SSH_SCREENSHOTS=1 to retake the README screenshots");
        }

        string repo = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(repo, "tests", "sshd", "up.sh")))
        {
            repo = Path.GetDirectoryName(repo)!;
        }

        string images = Path.Combine(repo, "documentation", "images");
        Directory.CreateDirectory(images);
        string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
            ? published
            : Path.Combine(repo, "Ssh.App.exe");
        string password = File.ReadAllText(Path.Combine(repo, "tests", "sshd", "out", "password")).Trim();
        string directory = Path.Combine(Path.GetTempPath(), "ssh-shots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        object Row(string name, string folder, string host, int port, string user, string auth, string keyPath = "", string terminal = "xterm-256color") =>
            new { name, folder, host, port, user, auth, keyPath, terminal };
        File.WriteAllText(Path.Combine(directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new[]
            {
                Row("pi5", "home", "pi5.lan", 22, "pi", "key"),
                Row("nas", "home", "nas.lan", 22, "admin", "password"),
                Row("build", "work", "build01.example.com", 22, "ci", "key", "~/.ssh/id_ed25519", "xterm-direct"),
                Row("router", "work", "10.0.0.1", 2222, "admin", "password", terminal: "xterm"),
                Row("test server", "lab", "127.0.0.1", 2222, "sshtest", "password"),
            },
        }));

        await using AppDriver app = await AppDriver.StartAsync(exe, directory);
        try
        {
            app.Resize(1440, 860);
            await AppDriver.WaitAsync(() => app.FindListItem("pi5") is not null, TimeSpan.FromSeconds(10), "the saved sessions");

            // The connect screen with a session picked and marked to connect at startup.
            ((SelectionItemPattern)app.FindListItem("nas")!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            await AppDriver.WaitAsync(() => app.Value("UserField") == "admin", TimeSpan.FromSeconds(10), "the form");
            ((TogglePattern)app.Get("StartupCheck").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            app.Invoke("SaveSessionButton");
            await AppDriver.WaitAsync(() => app.Text("MessageLine").StartsWith("saved", StringComparison.Ordinal), TimeSpan.FromSeconds(10), "saved");
            await Task.Delay(500);
            Shot(app, Path.Combine(images, "connect-screen.png"));

            app.InvokeButton("Sessions");
            await AppDriver.WaitAsync(() => app.IsShown("FilterField"), TimeSpan.FromSeconds(10), "the Sessions page");
            app.SelectDataItem("pi5");
            await Task.Delay(400);
            Shot(app, Path.Combine(images, "sessions-page.png"));
            app.InvokeButton("Sessions");

            await AppDriver.WaitAsync(() => app.FindListItem("test server") is not null, TimeSpan.FromSeconds(10), "the list");
            ((SelectionItemPattern)app.FindListItem("test server")!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            await AppDriver.WaitAsync(() => app.Value("PortField") == "2222", TimeSpan.FromSeconds(10), "the test server in the form");
            app.SetValue("PasswordField", password);
            StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
            Term page = await app.ActiveTerminalAsync();
            await page.RunAsync("htop");
            await Task.Delay(2500);
            Shot(app, Path.Combine(images, "connected.png"));
            await page.TypeAsync("q");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Shot(AppDriver app, string path) =>
        TerminalPixels.Capture(new IntPtr(app.Window.Current.NativeWindowHandle), 0, 0, 1, 1).Save(path);
}
