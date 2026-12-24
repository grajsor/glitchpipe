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
    [DataRow(@"\??\UNC\server\share\key", PathKind.Device)]
    [DataRow("COM1", PathKind.Device)]
    [DataRow("nul.", PathKind.Device)]
    [DataRow("~/NUL", PathKind.Device)]
    [DataRow(@"C:\keys\NUL:", PathKind.Device)]
    [DataRow(@"C:\keys\null", PathKind.Local)]
    public void A_path_is_classified(string path, PathKind expected) =>
        Assert.AreEqual(expected, PathKinds.Of(path), path);

    /// <summary>
    /// Windows treats any two leading separators, in any mix, as a network
    /// share, so a crafted import could write <c>/\attacker\share\key</c> and
    /// pass as local. The device prefixes accept both separators too.
    /// </summary>
    [TestMethod]
    [DataRow(@"/\server\share\key", PathKind.Network)]
    [DataRow(@"\/server/share/key", PathKind.Network)]
    [DataRow(@"  /\server\share\key", PathKind.Network)]
    [DataRow(@"//?/C:/key", PathKind.Device)]
    [DataRow(@"\/./pipe/key", PathKind.Device)]
    [DataRow(@"/\?\C:\key", PathKind.Device)]
    [DataRow(@"/??\C:\key", PathKind.Device)]
    [DataRow(@"\keys\id_ed25519", PathKind.Local)]
    [DataRow("/keys/id_ed25519", PathKind.Local)]
    public void Mixed_separators_are_classified_as_windows_reads_them(string path, PathKind expected) =>
        Assert.AreEqual(expected, PathKinds.Of(path), path);

    [TestMethod]
    [DataRow(@"\\srv\homes\bmr\.ssh/id_ed25519", true)]
    [DataRow(@"\\SRV\homes\bmr\key", true)]
    [DataRow(@"\\srv\homes\bmr2\key", false)]
    [DataRow(@"\\srv\homes\bmr\..\eva\key", false)]
    [DataRow(@"\\other\share\key", false)]
    public void A_profile_on_a_share_is_the_users_own(string opened, bool own) =>
        Assert.AreEqual(own, Session.IsInOwnProfile(opened, @"\\srv\homes\bmr"), opened);
}
