using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpControlTests
{
    [TestMethod]
    public void The_system_control_is_accepted()
    {
        Assert.IsNull(RdpControl.RdpServerProblem(_ => @"%SystemRoot%\System32\mstscax.dll"));
        Assert.IsNull(RdpControl.RdpServerProblem(_ => @"C:\WINDOWS\system32\MSTSCAX.DLL"));
    }

    [TestMethod]
    [DataRow(@"C:\Users\x\AppData\evil.dll")]
    [DataRow(@"\\server\share\mstscax.dll")]
    [DataRow(@"%SystemRoot%\System32\..\Temp\mstscax.dll")]
    [DataRow(null)]
    public void A_foreign_or_missing_control_is_refused(string? path)
    {
        string? problem = RdpControl.RdpServerProblem(_ => path);
        Assert.IsNotNull(problem);
        StringAssert.Contains(problem, "not connecting");
    }

    [TestMethod]
    public void The_real_registry_points_at_the_system_rdp_control() =>
        Assert.IsNull(RdpControl.RdpServerProblem());
}
