using System.IO;
using System.Windows.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class JumpListTests
{
    private static readonly string[] Names = ["a", "b", "c", "d", "e", "f"];
    private static readonly string[] ConnectOrder = ["b", "a", "c", "d", "e", "f"];
    [TestMethod]
    public void The_two_tasks_and_the_five_recent_sessions()
    {
        string path = Path.Combine(Path.GetTempPath(), "shh-jump-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var recent = new RecentSessions(path);
            foreach (string name in ConnectOrder)
            {
                recent.Connected(name);
            }

            SavedSession[] all = [.. Names.Select(name => new SavedSession { Name = name, Host = "h", User = "u" })];
            JumpList list = JumpListBuilder.Build(recent, all, @"C:\app\Ssh.App.exe");

            JumpTask[] tasks = [.. list.JumpItems.OfType<JumpTask>().Where(task => task.CustomCategory is null)];
            Assert.AreEqual(2, tasks.Length, "the two tasks");
            Assert.AreEqual(("Saved Sessions", "--drawer"), (tasks[0].Title, tasks[0].Arguments));
            Assert.AreEqual(("Quick Connect", "--new"), (tasks[1].Title, tasks[1].Arguments));

            JumpTask[] recentTasks =
                [.. list.JumpItems.OfType<JumpTask>().Where(task => task.CustomCategory == JumpListBuilder.RecentCategory)];
            Assert.AreEqual(5, recentTasks.Length, "at most five");
            Assert.AreEqual("f,e,d,c,a", string.Join(',', recentTasks.Select(task => task.Title)), "newest first, at most five");
            Assert.AreEqual("\"f\"", recentTasks[0].Arguments, "the session name is quoted");
            Assert.AreEqual(@"C:\app\Ssh.App.exe", recentTasks[0].ApplicationPath, "the same exe");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void A_quoted_name_round_trips()
    {
        Assert.AreEqual(@"""nas""", JumpListBuilder.Quote("nas"));
        Assert.AreEqual("nas", JumpListBuilder.Unquote(JumpListBuilder.Quote("nas")));
        Assert.AreEqual("a \"b\"", JumpListBuilder.Unquote(JumpListBuilder.Quote("a \"b\"")));
    }
}
