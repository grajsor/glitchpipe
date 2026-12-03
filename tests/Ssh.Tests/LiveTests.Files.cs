using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;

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

    /// <summary>Runs one command on the fixture as <c>sshtest</c>, through a client of its own.</summary>
    private static string RemoteRun(string command)
    {
        using var key = new PrivateKeyFile(KeyPath("client_ed25519"));
        using var client = new SshClient(TestHost, ModernPort, PasswordUser, key);
        client.Connect();
        return client.RunCommand(command).Execute();
    }
}
