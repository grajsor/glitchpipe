using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpDisplayTests
{
    [TestMethod]
    public void A_surface_fits_the_remote_desktop_rounded_to_even_and_clamped()
    {
        Assert.AreEqual(new RdpFit(1000, 700, 100, 100), RdpDisplay.For(1000, 700, 1.0));
        Assert.AreEqual(new RdpFit(1250, 874, 125, 100), RdpDisplay.For(1000.9, 700.4, 1.25));
        Assert.AreEqual(new RdpFit(1200, 900, 150, 140), RdpDisplay.For(800, 600, 1.5));
        Assert.AreEqual(new RdpFit(1600, 1200, 200, 180), RdpDisplay.For(800, 600, 2.0));
        Assert.AreEqual(new RdpFit(200, 200, 100, 100), RdpDisplay.For(50, 50, 1.0));
        Assert.AreEqual(new RdpFit(8192, 8192, 100, 100), RdpDisplay.For(9000, 9000, 1.0));
        Assert.AreEqual(new RdpFit(4800, 3600, 500, 180), RdpDisplay.For(800, 600, 6.0));
    }

    [TestMethod]
    public void A_typed_user_splits_into_domain_and_user()
    {
        Assert.AreEqual(("bmr", "CORP"), RdpDisplay.SplitUser(@"CORP\bmr"));
        Assert.AreEqual(("bmr@corp.lan", string.Empty), RdpDisplay.SplitUser("bmr@corp.lan"));
        Assert.AreEqual(("bmr", string.Empty), RdpDisplay.SplitUser("bmr"));
    }
}
