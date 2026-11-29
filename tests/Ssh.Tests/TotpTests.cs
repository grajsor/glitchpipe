using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class TotpTests
{
    [TestMethod]
    [DataRow(59, "287082")]
    [DataRow(1_111_111_109, "081804")]
    [DataRow(1_111_111_111, "050471")]
    [DataRow(1_234_567_890, "005924")]
    [DataRow(2_000_000_000, "279037")]
    [DataRow(20_000_000_000, "353130")]
    public void Rfc6238_sha1_vectors_are_truncated_to_six_digits(long unix, string expected)
    {
        byte[] secret = Totp.Ascii("12345678901234567890");
        Assert.AreEqual(expected, Totp.Code(secret, DateTimeOffset.FromUnixTimeSeconds(unix)));
    }

    [TestMethod]
    public void The_fixture_secret_is_base32()
    {
        byte[] secret = Totp.Base32("JBSWY3DPEHPK3PXP");
        Assert.AreEqual(10, secret.Length);
    }
}
