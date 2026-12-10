using System.IO;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class DispatcherStallTraceTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-stall-trace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>
    /// A <see cref="DispatcherTimer"/> posts its operation at
    /// <see cref="DispatcherPriority.Inactive"/> and raises it when it comes
    /// due; its on-time ticks are not stalls, while an operation that waited
    /// behind a blocking one still is.
    /// </summary>
    [TestMethod]
    public void A_timer_tick_on_time_is_no_stall()
    {
        string path = Path.Combine(_directory, "key-trace.txt");
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            DispatcherStallTrace.Install(dispatcher, path);

            // Posted first, at Background, then blocked behind a 400 ms Normal
            // operation: that one stall is the test's one line.
            dispatcher.BeginInvoke(DispatcherPriority.Background, () => { });
            dispatcher.BeginInvoke(DispatcherPriority.Normal, () => Thread.Sleep(400));

            int ticks = 0;
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(600),
            };
            timer.Tick += (_, _) =>
            {
                if (++ticks == 3)
                {
                    timer.Stop();
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            };
            timer.Start();

            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(10_000), "the dispatcher thread ended");

        string[] stalls = [.. ReadShared(path).Where(line => line.Contains(" stall ", StringComparison.Ordinal))];
        Assert.AreEqual(
            1,
            stalls.Length,
            "only the blocked operation stalls; the timer's ticks on time do not: " + string.Join(" | ", stalls));
        StringAssert.Contains(stalls[0], "priority=Background");
    }

    /// <summary>
    /// Reads a trace file its writer still holds open: <c>KeyTraceFile</c> keeps
    /// one writer per path for the process, so a read shares write and delete.
    /// </summary>
    private static string[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    }
}
