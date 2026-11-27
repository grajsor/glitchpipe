using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;

namespace Ssh.Tests;

[TestClass]
public sealed class ForwardingGateTests
{
    // The patch has no test project of its own; this is the isolated gate class
    // (internal, hence reflection), which is the lowest level the package exposes.
    [TestMethod]
    public void A_forwarding_gate_starts_closed_and_opens()
    {
        Type gateType = typeof(SshClient).Assembly.GetType("Renci.SshNet.ForwardingGate")!;
        object gate = Activator.CreateInstance(gateType, nonPublic: true)!;
        PropertyInfo isOpen = gateType.GetProperty("IsOpen")!;
        MethodInfo open = gateType.GetMethod("Open")!;

        Assert.IsFalse((bool)isOpen.GetValue(gate)!, "a fresh gate is closed");
        _ = open.Invoke(gate, null);
        Assert.IsTrue((bool)isOpen.GetValue(gate)!, "the success reply opens it");
    }
}
