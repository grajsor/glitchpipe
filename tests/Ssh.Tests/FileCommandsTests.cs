using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Renci.SshNet.Common;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The file tab's command channel: Close never waits on it (D18).</summary>
[TestClass]
public sealed class FileCommandsTests
{
    [TestMethod]
    public async Task Close_never_waits_for_the_command_channel()
    {
        // A channel being opened: Close must not wait for the open.
        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var late = new HeldChannel(holdDispose: false);
        var commands = new FileCommands(new NoDesk()) { OpenChannel = () => { opening.Set(); release.Wait(); return late; } };
        try
        {
            Task<Completion?> completing = Task.Run(() => commands.CompleteAsync("cd /x", 5));
            Assert.IsTrue(opening.Wait(TimeSpan.FromSeconds(10)), "the channel is being opened");
            Task closing = Task.Run(commands.Close);
            Assert.IsTrue(closing.Wait(TimeSpan.FromSeconds(10)), "Close does not wait for a channel being opened");
            release.Set();
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => completing);
            Assert.IsTrue(late.Disposing.Wait(TimeSpan.FromSeconds(10)), "a channel opened after Close is disposed");
        }
        finally
        {
            release.Set();
        }

        // A kept channel whose Dispose blocks (SFTP close replies): Close returns first.
        var held = new HeldChannel(holdDispose: true);
        var keeping = new FileCommands(new NoDesk()) { OpenChannel = () => held };
        try
        {
            await Assert.ThrowsExactlyAsync<SshConnectionException>(() => keeping.CompleteAsync("cd /x", 5));
            Task closing = Task.Run(keeping.Close);
            Assert.IsTrue(closing.Wait(TimeSpan.FromSeconds(10)), "Close does not wait for the channel's Dispose");
            Assert.IsTrue(held.Disposing.Wait(TimeSpan.FromSeconds(10)), "the kept channel is disposed");
        }
        finally
        {
            held.Release.Set();
        }
    }

    [TestMethod]
    public async Task Two_openers_keep_one_channel()
    {
        using var bothIn = new CountdownEvent(2);
        var opened = new ConcurrentQueue<HeldChannel>();
        bool together = true;
        var commands = new FileCommands(new NoDesk())
        {
            OpenChannel = () =>
            {
                var channel = new HeldChannel(holdDispose: false);
                opened.Enqueue(channel);
                bothIn.Signal();
                if (!bothIn.Wait(TimeSpan.FromSeconds(10)))
                {
                    together = false;
                }

                return channel;
            },
        };
        Task first = Task.Run(() => commands.CompleteAsync("cd /x", 5));
        Task second = Task.Run(() => commands.CompleteAsync("cd /y", 5));
        // Not connected, or (the replaced one) already disposed: either fails the completion.
        await Assert.ThrowsAsync<Exception>(() => first);
        await Assert.ThrowsAsync<Exception>(() => second);
        Assert.IsTrue(together, "both opened at once: neither waited on the other's open");
        Assert.AreEqual(1, opened.Count(channel => channel.Disposing.IsSet), "one channel is kept, the other disposed");

        // A connected channel installed while another open was on its way: the late one goes.
        using var inOpen = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        var live = new HeldChannel(holdDispose: false) { Connected = true };
        var late = new HeldChannel(holdDispose: false);
        int calls = 0;
        var keeping = new FileCommands(new NoDesk())
        {
            OpenChannel = () =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                {
                    return live;
                }

                inOpen.Set();
                gate.Wait(TimeSpan.FromSeconds(10));
                return late;
            },
        };
        try
        {
            Task lateOpener = Task.Run(() => keeping.CompleteAsync("cd /y", 5));
            Assert.IsTrue(inOpen.Wait(TimeSpan.FromSeconds(10)), "the late open is on its way");
            await Assert.ThrowsAsync<Exception>(() => keeping.CompleteAsync("cd /x", 5));
            gate.Set();
            await Assert.ThrowsAsync<Exception>(() => lateOpener);
            Assert.IsTrue(late.Disposing.IsSet, "a late channel is disposed when a live one is kept");
            Assert.IsFalse(live.Disposing.IsSet, "the live channel stays");
        }
        finally
        {
            gate.Set();
        }
    }

    private sealed class NoDesk : IFileDesk
    {
        public LocalFiles Here { get; } = new();

        public RemoteFiles Server => null!;

        public string HereFolder => @"C:\";

        public string ServerFolder => "/";

        public Task<string?> GoHereAsync(string folder, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> GoServerAsync(string folder, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<CopyReport> CopyAsync(IReadOnlyList<CopyItem> items) => throw new NotSupportedException();

        public Task ChangedAsync(bool server) => Task.CompletedTask;

        public void Print(string text)
        {
        }

        public void Clear()
        {
        }

        public void CloseTab()
        {
        }
    }

    private sealed class HeldChannel(bool holdDispose) : SftpClient("127.0.0.1", 1, "u", "p")
    {
        public ManualResetEventSlim Disposing { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public bool Connected { get; init; }

        public override bool IsConnected => Connected;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposing.Set();
                if (holdDispose)
                {
                    Release.Wait(TimeSpan.FromSeconds(30));
                }
            }

            base.Dispose(disposing);
        }
    }
}
