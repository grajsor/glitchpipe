using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
[DoNotParallelize]
public sealed class AgentTimeoutTests
{
    [TestMethod]
    public async Task A_pipe_that_never_answers_times_out()
    {
        string name = $"fkshh-timeout-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(
            name,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        string? before = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", $@"\\.\pipe\{name}");
        try
        {
            Task accept = server.WaitForConnectionAsync();
            Task<SshConnectException> keys = Task.Run(() =>
                Assert.ThrowsExactly<SshConnectException>(() => SshAgent.Keys(TimeSpan.FromSeconds(1))));
            await accept.WaitAsync(TimeSpan.FromSeconds(2));

            try
            {
                await keys.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                Assert.Fail("the agent call is still blocked after 2 s");
                throw;
            }

            SshConnectException error = await keys;
            StringAssert.Contains(error.Message, "did not answer");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", before);
        }
    }
}
