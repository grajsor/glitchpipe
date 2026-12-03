using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Ssh.App;
using Session = Ssh.App.Session;

namespace Ssh.Tests;

/// <summary>The file browser's live tests (PLAN.md 7.1): SFTP on an open connection.</summary>
public sealed partial class LiveTests
{
    [TestMethod]
    public async Task An_sftp_client_borrows_the_connection()
    {
        RequireFixture();
        using var key = new PrivateKeyFile(KeyPath("client_ed25519"));
        using var ssh = new SshClient(TestHost, ModernPort, PasswordUser, key);
        ssh.Connect();
        SftpClient files = ssh.OpenSftpClient();
        Assert.AreEqual("/home/sshtest", await files.ResolvePathAsync(".", CancellationToken.None));
        files.Dispose();
        Assert.IsTrue(ssh.IsConnected, "disposing the sftp client leaves the connection open");
        using SftpClient again = ssh.OpenSftpClient();
        Assert.AreEqual("/home/sshtest", await again.ResolvePathAsync(".", CancellationToken.None));
    }

    [TestMethod]
    public async Task The_server_side_lists_a_folder()
    {
        RequireFixture();
        string folder = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{folder}/sub' && printf hello > '{folder}/five.txt' && printf x > '{folder}/.hidden' && ln -s five.txt '{folder}/link' && mkfifo '{folder}/pipe'");
        try
        {
            (Session session, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
            await using (session)
            {
                RemoteFiles? files = session.OpenFiles(out string? refusal);
                Assert.IsNotNull(files, refusal);
                await using (files)
                {
                    IReadOnlyList<FileEntry> entries = await files.ListAsync(folder);
                    Assert.AreEqual(5, entries.Count, string.Join(", ", entries.Select(entry => $"{entry.Name}:{entry.Kind}")));
                    Assert.AreEqual(FileKind.Folder, entries.Single(entry => entry.Name == "sub").Kind);
                    FileEntry five = entries.Single(entry => entry.Name == "five.txt");
                    Assert.AreEqual(FileKind.File, five.Kind);
                    Assert.AreEqual(5, five.Size);
                    FileEntry hidden = entries.Single(entry => entry.Name == ".hidden");
                    Assert.AreEqual(FileKind.File, hidden.Kind);
                    Assert.IsTrue(hidden.Hidden, "a leading dot is hidden");
                    Assert.AreEqual(FileKind.Link, entries.Single(entry => entry.Name == "link").Kind);
                    Assert.AreEqual(FileKind.Other, entries.Single(entry => entry.Name == "pipe").Kind);
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{folder}'");
        }
    }

    [TestMethod]
    public async Task Files_outlive_the_terminal()
    {
        RequireFixture();
        string folder = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{folder}' && printf hi > '{folder}/a.txt'");
        try
        {
            (Session session, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
            RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "the files did not open");
            Assert.AreEqual(2, session.SharedCount, "the file tab counts on the connection");
            await session.DisposeAsync();
            IReadOnlyList<FileEntry> entries = await files.ListAsync(folder);
            Assert.AreEqual("a.txt", entries.Single().Name, "the files outlive the terminal");
            await files.DisposeAsync();
            Assert.IsFalse(files.IsConnected, "the files are closed");
        }
        finally
        {
            RemoteRun($"rm -rf '{folder}'");
        }
    }

    [TestMethod]
    public async Task A_server_without_sftp_says_so()
    {
        RequireFixture();
        (Session session, ShellCapture output) = await OpenShellAsync(KeyboardPort, KeyAuth("client_ed25519"));
        await using (session)
        {
            Assert.IsNull(session.OpenFiles(out string? refusal));
            Assert.AreEqual("the server does not offer file transfer (SFTP)", refusal);
            await WriteAsync(session, "echo still-$((2+2))\r");
            Assert.IsTrue(await output.WaitForAsync("still-4", TimeSpan.FromSeconds(10)), output.Text);
        }
    }

    [TestMethod]
    public async Task A_full_connection_refuses_files()
    {
        RequireFixture();
        (Session first, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
        var shells = new List<Session>();
        try
        {
            for (int i = 0; i < 9; i++)
            {
                Session? extra = first.OpenSharedShell(120, 40, out string? refusal);
                Assert.IsNotNull(extra, refusal);
                shells.Add(extra);
            }

            Task<(RemoteFiles? Files, string? Refusal)> open = Task.Run(() =>
            {
                RemoteFiles? files = first.OpenFiles(out string? refusal);
                return (files, refusal);
            });
            (RemoteFiles? opened, string? filesRefusal) = await open.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.IsNull(opened);
            Assert.AreEqual("the server allows no more channels on this connection", filesRefusal);
        }
        finally
        {
            foreach (Session shell in shells)
            {
                await shell.DisposeAsync();
            }

            await first.DisposeAsync();
        }
    }

    /// <summary>Runs one command on the fixture as <c>sshtest</c>, through a client of its own.</summary>
    private static string RemoteRun(string command)
    {
        using var key = new PrivateKeyFile(KeyPath("client_ed25519"));
        using var client = new SshClient(TestHost, ModernPort, PasswordUser, key);
        client.Connect();
        return client.RunCommand(command).Execute();
    }
}
