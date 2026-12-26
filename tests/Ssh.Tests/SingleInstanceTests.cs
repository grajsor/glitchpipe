using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The one-window handoff (four-features Part D). Its pipe is per Windows
/// session, so the same user's app in another session (an Anode seat, a
/// second RDP login) never hands its arguments to this one (2026-12-03 vet).
/// </summary>
[TestClass]
public sealed class SingleInstanceTests
{
    [TestMethod]
    public void The_pipe_name_carries_the_windows_session()
    {
        int session = Process.GetCurrentProcess().SessionId;
        Assert.AreEqual($"shh-{session}-main", SingleInstance.PipeName("main"));
    }

    [TestMethod]
    public void Each_exe_file_has_its_own_instance()
    {
        string stable = SingleInstance.NameForExe(@"C:\Users\bmr\repos\shh\Ssh.App.exe");
        string build = SingleInstance.NameForExe(@"C:\Users\bmr\repos\shh\artifacts\publish\Ssh.App.exe");
        Assert.AreNotEqual(stable, build, "two builds in different folders are two instances");
        Assert.AreEqual(stable, SingleInstance.NameForExe(@"c:\users\BMR\repos\shh\ssh.app.exe"), "the same exe, whatever the case");
    }

    [TestMethod]
    public void A_second_start_hands_its_arguments_to_the_first()
    {
        string name = "test-" + Guid.NewGuid().ToString("N");
        string? previous = Environment.GetEnvironmentVariable(SingleInstance.NameVariable);
        Environment.SetEnvironmentVariable(SingleInstance.NameVariable, name);
        try
        {
            using var first = new SingleInstance(name);
            Assert.IsTrue(first.IsFirst);
            var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            int handoffs = 0;
            first.Listen(args => (Interlocked.Increment(ref handoffs) == 1 ? received : second).TrySetResult(args));

            // A handoff with a null element: the others arrive and the listener
            // keeps answering (vetting B-5).
            Assert.IsTrue(SingleInstance.TrySend(["alpha", null!, "--new"], TimeSpan.FromSeconds(5)), "the second start reaches the first");
            Assert.IsTrue(received.Task.Wait(TimeSpan.FromSeconds(5)), "the first gets the arguments");
            Assert.AreEqual("alpha|--new", string.Join('|', received.Task.Result), "a null argument is dropped, not fatal");

            Assert.IsTrue(SingleInstance.TrySend(["--drawer"], TimeSpan.FromSeconds(5)), "the listener still answers after a null element");
            Assert.IsTrue(second.Task.Wait(TimeSpan.FromSeconds(5)), "the second handoff arrives");
            Assert.AreEqual("--drawer", string.Join('|', second.Task.Result), "the second handoff's arguments");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SingleInstance.NameVariable, previous);
        }
    }

    [TestMethod]
    public void Only_a_start_that_is_not_an_update_restart_hands_over()
    {
        Assert.IsTrue(SingleInstance.HandsOver(isFirst: false, ["alpha"]), "a second start hands over");
        Assert.IsFalse(SingleInstance.HandsOver(isFirst: false, ["--after-update"]), "an update restart never hands itself to the closing copy");
        Assert.IsFalse(SingleInstance.HandsOver(isFirst: true, ["alpha"]), "the first copy keeps its arguments");
    }

    [TestMethod]
    public void A_start_that_did_not_hand_over_takes_over_when_the_first_copy_ends()
    {
        string name = "test-" + Guid.NewGuid().ToString("N");
        string? previous = Environment.GetEnvironmentVariable(SingleInstance.NameVariable);
        Environment.SetEnvironmentVariable(SingleInstance.NameVariable, name);
        var first = new SingleInstance(name);
        bool firstDisposed = false;
        try
        {
            Assert.IsTrue(first.IsFirst);
            using var second = new SingleInstance(name);
            Assert.IsFalse(second.IsFirst, "not first while the first copy runs");
            var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            second.Listen(args => received.TrySetResult(args));

            // Negative window: no copy listens while the first holds the lock and never listened.
            Assert.IsFalse(SingleInstance.TrySend(["early"], TimeSpan.FromMilliseconds(500)), "nobody answers yet");

            first.Dispose();
            firstDisposed = true;
            Assert.IsTrue(SingleInstance.TrySend(["--new"], TimeSpan.FromSeconds(5)), "the second copy listens once the first is gone");
            Assert.IsTrue(received.Task.Wait(TimeSpan.FromSeconds(5)), "and gets the arguments");
            Assert.AreEqual("--new", string.Join('|', received.Task.Result), "the handoff's arguments");
            Assert.IsTrue(second.IsFirst, "it owns the lock now");
            using var third = new SingleInstance(name);
            Assert.IsFalse(third.IsFirst, "a later start is not first: the second copy holds the lock");
            Assert.IsFalse(third.WaitToBeFirst(TimeSpan.FromMilliseconds(100)), "the lock is held: a later start cannot take it");
        }
        finally
        {
            if (!firstDisposed)
            {
                first.Dispose();
            }

            Environment.SetEnvironmentVariable(SingleInstance.NameVariable, previous);
        }
    }

    [TestMethod]
    public void A_listener_whose_pipe_is_taken_waits_instead_of_spinning()
    {
        string name = "test-" + Guid.NewGuid().ToString("N");

        // Another server already holds the one instance the listener asks for,
        // as another session's app would have under the old machine-wide name.
        using var squatter = new NamedPipeServerStream(
            SingleInstance.PipeName(name), PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var instance = new SingleInstance(name);
        instance.Listen(_ => true);
        Thread.Sleep(TimeSpan.FromSeconds(2));

        // The listener's own loop count, not the process's CPU: tiered JIT, a
        // GC and other tests' background work all count against the latter
        // (vetting M-23). A waiting listener takes a handful of iterations; a
        // spinning one thousands.
        Assert.IsTrue(instance.Iterations < 20, $"the listener ran its loop {instance.Iterations} times in 2 s");
    }
}
