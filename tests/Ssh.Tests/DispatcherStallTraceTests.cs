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

            // Posted first, at Input, then blocked behind a 400 ms Normal
            // operation: that one stall is the test's positive line. Its
            // priority is not the timer's, so the two cannot be mistaken.
            dispatcher.BeginInvoke(DispatcherPriority.Input, () => { });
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
        // The blocked operation's line must be there, and the timer's three
        // on-time ticks must give no lines. A VM that deschedules the dispatcher
        // thread for 200 ms can log one more line, so one other line is
        // tolerated; three ticks logged as stalls give three (vetting M-23).
        string[] blocked = [.. stalls.Where(line => line.Contains("priority=Input", StringComparison.Ordinal))];
        Assert.AreEqual(1, blocked.Length, "the blocked operation's stall line: " + string.Join(" | ", stalls));
        Assert.IsTrue(
            stalls.Length - blocked.Length <= 1,
            "the timer's on-time ticks are no stalls (one descheduled tick is tolerated): " + string.Join(" | ", stalls));
        KeyTraceFile.Close(path); // the writer cache never evicts (vetting M-24)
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
