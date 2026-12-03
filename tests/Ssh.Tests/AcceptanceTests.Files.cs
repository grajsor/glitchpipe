using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>The file tab's acceptance tests (PLAN.md 7.1).</summary>
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task Files_opens_beside_the_terminal()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string folder = $"/tmp/acc-files-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{folder}/sub' && printf a > '{folder}/one.txt' && printf b > '{folder}/two.txt' && printf c > '{folder}/sub/back.txt'");
        try
        {
            int before = Connections();
            await OpenFilesTabAsync(app);
            Assert.AreEqual(before, Connections(), "the file tab made no second connection");

            app.SetValue("RemotePath", folder);
            app.Get("RemotePath").SetFocus();
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == folder, Short, "the typed folder");
            await AppDriver.WaitAsync(
                () => app.AllText().Contains("one.txt", StringComparison.Ordinal) && app.AllText().Contains("two.txt", StringComparison.Ordinal),
                Short,
                "the folder's names");

            AutomationElement sub = Row(app, "RemoteFiles", "sub/");
            ((SelectionItemPattern)sub.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            sub.SetFocus();
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == folder + "/sub", Short, "Enter opens the folder");
            await app.KeyAsync(0x08);
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == folder, Short, "Backspace goes up");
            Assert.IsTrue(
                ((SelectionItemPattern)Row(app, "RemoteFiles", "sub/").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
                "the folder it came from is selected");

            IntPtr[] windowsBefore = app.TopLevelWindows();
            await app.OpenContextMenuAsync(app.Pills()[0]);
            await NewWindowAsync(app, windowsBefore, "the first pill's menu");
            AppDriver.Click(await app.WaitMenuItemAsync("Files", Short));
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "Files again keeps the one file tab");
            Assert.AreEqual("on", app.Pills()[1].Current.ItemStatus, "the file tab is active");

            string title = app.PillTitle(0);
            AppDriver.Click(app.CloseTabButtons()[0]);
            Assert.AreEqual($"close {title}?", await app.WaitConfirmAsync(), "the terminal tab asks");
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the terminal tab closes");

            app.SetValue("RemotePath", folder + "/sub");
            app.Get("RemotePath").SetFocus();
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("RemotePath") == folder + "/sub", Short, "the server's pane still opens a folder");

            AppDriver.Click(app.CloseTabButtons()[0]);
            await AppDriver.WaitAsync(() => app.Pills().Length == 0, Short, "the file tab closes");
            Assert.IsFalse(app.IsShown("ConfirmText"), "the file tab closes without a question");
        }
        finally
        {
            await page.RunAsync($"rm -rf '{folder}'");
        }
    }

    [TestMethod]
    public async Task A_server_without_sftp_gets_a_notice()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "kbd",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2223,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("kbd");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Files", Short));
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the refusal notice");
        Assert.AreEqual("kbd: the server does not offer file transfer (SFTP)", app.Text("ConfirmText"));
        Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "a notice has one action");
        Assert.AreEqual(1, app.Pills().Length, "a refusal opens no tab");
    }

    [TestMethod]
    public async Task The_file_panes_line_up()
    {
        string filesHome = Path.Combine(_directory, "files");
        Directory.CreateDirectory(filesHome);
        File.WriteAllText(Path.Combine(filesHome, new string('n', 60) + ".txt"), "x");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "modern",
                    folder = string.Empty,
                    host = FixtureHost.Address,
                    port = 2222,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenFilesTabAsync(app);
        app.Resize(900, 520);
        await Task.Delay(ResizeDebounceMs + 100);

        Rect window = app.Window.Current.BoundingRectangle;
        Rect local = app.Get("LocalPane").Current.BoundingRectangle;
        Rect remote = app.Get("RemotePane").Current.BoundingRectangle;
        Assert.AreEqual(local.Width, remote.Width, 1, "the panes are equally wide");
        Assert.AreEqual(8, remote.Left - local.Right, 1, "the panes are 8 apart");

        void Inside(string id)
        {
            Rect rect = app.Get(id).Current.BoundingRectangle;
            Assert.IsTrue(
                rect.Left >= window.Left - 1 && rect.Right <= window.Right + 1 &&
                rect.Top >= window.Top - 1 && rect.Bottom <= window.Bottom + 1,
                $"{id} is inside the window: {rect} in {window}");
        }

        foreach (string id in new[] { "LocalPane", "RemotePane", "LocalPath", "RemotePath", "LocalFiles", "RemoteFiles", "FilesCopy" })
        {
            Inside(id);
        }

        foreach (string id in new[] { "LocalFiles", "RemoteFiles" })
        {
            var scroll = (ScrollPattern)app.Get(id).GetCurrentPattern(ScrollPattern.Pattern);
            Assert.IsFalse(scroll.Current.HorizontallyScrollable, $"{id} does not scroll sideways");
        }

        Assert.IsTrue(app.AllText().Contains(new string('n', 60), StringComparison.Ordinal), "the long name is shown");
        AutomationElement nameHeading = app.Get("LocalFiles").FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, "name"))
            ?? throw new AssertFailedException("the name heading");
        Assert.IsTrue(
            nameHeading.Current.BoundingRectangle.Right <= app.Get("LocalFiles").Current.BoundingRectangle.Right + 1,
            $"the name column fits its pane: {nameHeading.Current.BoundingRectangle} in {app.Get("LocalFiles").Current.BoundingRectangle}");
        Assert.IsTrue(
            app.Get("LocalFiles").Current.BoundingRectangle.Right <= local.Right + 1,
            "the long name does not push the columns out of the pane");
    }

    [TestMethod]
    public async Task A_file_tab_waits_for_its_terminal()
    {
        await using var relay = new TcpRelay(2222);
        string[] hostKey = File.ReadAllText(Out("host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), $"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new
                {
                    name = "relay",
                    folder = string.Empty,
                    host = "127.0.0.1",
                    port = relay.Port,
                    user = "sshtest",
                    auth = "key",
                    keyPath = Out("client_ed25519"),
                    terminal = "xterm-256color",
                },
            },
        }));
        await using AppDriver app = await StartAsync(env: new Dictionary<string, string> { ["SSH_RECONNECT_INTERVAL"] = "1" });
        await app.OpenSavedAsync("relay");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        await OpenFilesTabAsync(app);
        string folder = "/tmp";
        app.SetValue("RemotePath", folder);
        app.Get("RemotePath").SetFocus();
        await app.KeyAsync(0x0D);
        await AppDriver.WaitAsync(() => app.Value("RemotePath") == folder, Short, "the server's folder");

        relay.Drop();
        await AppDriver.WaitAsync(
            () => VisibleStatus(app).StartsWith("connection lost · waiting for", StringComparison.Ordinal),
            Short,
            "the file tab waits");
        await AppDriver.WaitAsync(
            () => VisibleStatus(app).StartsWith("connected", StringComparison.Ordinal) && app.Value("RemotePath") == folder,
            TimeSpan.FromSeconds(30),
            "the file tab comes back in the same folder");
    }

    private static async Task OpenFilesTabAsync(AppDriver app)
    {
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        AppDriver.Click(await app.WaitMenuItemAsync("Files", Short));
        try
        {
            await AppDriver.WaitAsync(
                () =>
                {
                    try
                    {
                        return app.Pills().Length == 2 && app.PillTitle(1).StartsWith("files ·", StringComparison.Ordinal);
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        // The strip's UI Automation is briefly busy while the tab is added.
                        return false;
                    }
                },
                Short,
                "the file tab");
        }
        catch (TimeoutException)
        {
            throw new AssertFailedException($"the file tab: exited={app.HasExited} notice='{app.Text("ConfirmText")}'");
        }
        await AppDriver.WaitAsync(() => app.IsShown("RemoteFiles"), Short, "the server's pane");
    }

    /// <summary>The active tab's status line (the other tab's is collapsed).</summary>
    private static string VisibleStatus(AppDriver app) => app.Window
        .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusLine"))
        .Cast<AutomationElement>()
        .First(status => !status.Current.IsOffscreen)
        .Current.Name;

    private static AutomationElement Row(AppDriver app, string listId, string name) =>
        app.Get(listId).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name))
        ?? throw new InvalidOperationException($"{listId} has no row {name}");

    /// <summary>The fixture's modern.log counts every connection this fixture has served; sshd keeps it open.</summary>
    private static int Connections()
    {
        using var stream = new FileStream(Out("modern.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n').Count(line => line.Contains("Connection from", StringComparison.Ordinal));
    }
}
