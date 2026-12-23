using System.Security.Principal;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The agent's pipe is used only when it is this user's or Windows' (PLAN.md
/// 2.3): any account can make a pipe of that name, and would be handed private
/// keys by <c>Add key</c>.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class AgentPipeTests
{
    [TestMethod]
    public async Task Only_our_own_or_windows_pipes_are_trusted()
    {
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        Assert.IsTrue(SshAgent.IsTrustedOwner(me.User), "this user");
        Assert.IsTrue(SshAgent.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)), "SYSTEM");
        Assert.IsTrue(SshAgent.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)), "the administrators");

        Assert.IsFalse(SshAgent.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.WorldSid, null)), "Everyone");
        Assert.IsFalse(SshAgent.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null)), "NETWORK SERVICE");
        Assert.IsFalse(SshAgent.IsTrustedOwner(new SecurityIdentifier("S-1-5-21-1-2-3-1001")), "another user");
        Assert.IsFalse(SshAgent.IsTrustedOwner(null), "an owner that cannot be read");

        using var agent = new TestAgent();
        string? before = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", agent.PipePath);
        try
        {
            byte[] answer = await SshAgent.ExchangeAsync([11], TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(new byte[] { 12, 0, 0, 0, 0 }, answer, "the test agent's empty list");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", before);
        }
    }
}
