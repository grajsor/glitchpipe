using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Renci.SshNet.Common;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RemoteFilesTests
{
    [TestMethod]
    public async Task Closing_the_files_releases_the_connection_when_the_channel_close_fails()
    {
        int released = 0;
        using var client = new SshClient("127.0.0.1", "nobody", "unused");
        var shared = new SharedClient(client, () => released++);
        await using var session = new Ssh.App.Session();
        var files = new RemoteFiles(session, shared, client, new FailingClose());
        SshException? thrown = null;
        try
        {
            await files.DisposeAsync();
        }
        catch (SshException ex)
        {
            thrown = ex;
        }

        Assert.IsNull(thrown, "a channel that fails to close is already gone: no error");
        Assert.AreEqual(1, released, "the file tab's hold on the connection is released");
    }

    private sealed class FailingClose() : SftpClient("127.0.0.1", "nobody", "unused")
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1065", Justification = "the throw is the test's point: a dead channel's close fails")]
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                throw new SshConnectionException("the channel is gone");
            }
        }
    }
}
