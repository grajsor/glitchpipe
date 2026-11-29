using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class ThemeTests
{
    [TestMethod]
    public void Theme_defines_implicit_menu_styles()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string path = Path.Combine(FixtureHost.RepoRoot, "src", "Ssh.App", "Theme.xaml");
                var theme = (ResourceDictionary)XamlReader.Parse(File.ReadAllText(path));
                Assert.IsTrue(theme.Contains(typeof(ContextMenu)), "ContextMenu style");
                Assert.IsTrue(theme.Contains(typeof(MenuItem)), "MenuItem style");
                Assert.IsTrue(theme.Contains(typeof(Separator)), "Separator style");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the theme test did not finish");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
