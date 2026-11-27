using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class PathKindTests
{
    [TestMethod]
    [DataRow(@"C:\keys\id_ed25519", PathKind.Local)]
    [DataRow("~/keys/id_ed25519", PathKind.Local)]
    [DataRow(@"keys\id_ed25519", PathKind.Relative)]
    [DataRow(@"\\server\share\key", PathKind.Network)]
    [DataRow("//server/share/key", PathKind.Network)]
    [DataRow(@"\\?\C:\key", PathKind.Device)]
    [DataRow(@"\\.\pipe\key", PathKind.Device)]
    public void A_path_is_classified(string path, PathKind expected) =>
        Assert.AreEqual(expected, PathKinds.Of(path), path);
}
