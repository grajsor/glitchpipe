using System.Buffers.Binary;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class X11Tests
{
    /// <summary>An X11 connection setup as a client writes it (X Window System protocol, section 8).</summary>
    public static byte[] Setup(bool little, string name, byte[] data)
    {
        var packet = new List<byte> { (byte)(little ? 'l' : 'B'), 0 };
        void Add16(int value)
        {
            byte[] two = new byte[2];
            if (little)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(two, (ushort)value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(two, (ushort)value);
            }

            packet.AddRange(two);
        }

        Add16(11);
        Add16(0);
        Add16(name.Length);
        Add16(data.Length);
        Add16(0);
        packet.AddRange(Encoding.ASCII.GetBytes(name));
        packet.AddRange(new byte[((name.Length + 3) & ~3) - name.Length]);
        packet.AddRange(data);
        packet.AddRange(new byte[((data.Length + 3) & ~3) - data.Length]);
        return [.. packet];
    }

    [TestMethod]
    [DataRow("localhost:0", "localhost", 0, 0, 6000)]
    [DataRow("127.0.0.1:10.1", "127.0.0.1", 10, 1, 6010)]
    [DataRow("  localhost:42 ", "localhost", 42, 0, 6042)]
    public void Displays_parse(string text, string host, int number, int screen, int port)
    {
        Assert.IsTrue(X11Display.TryParse(text, out X11Display? display, out string error), error);
        Assert.AreEqual(new X11Display(host, number, screen), display);
        Assert.AreEqual(port, display!.Port);
    }

    [TestMethod]
    [DataRow(":0")]
    [DataRow("localhost")]
    [DataRow("localhost:x")]
    [DataRow("localhost:0.1.2")]
    [DataRow("::1:0")]
    [DataRow("local host:0")]
    [DataRow("localhost:70000")]
    public void Bad_displays_are_refused(string text)
    {
        Assert.IsFalse(X11Display.TryParse(text, out _, out string error), text);
        StringAssert.StartsWith(error, "X11 display: ");
    }

    [TestMethod]
    public void Empty_is_no_forwarding()
    {
        Assert.IsTrue(X11Display.TryParse(" ", out X11Display? display, out _));
        Assert.IsNull(display);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Only_the_sessions_cookie_passes_and_it_is_stripped(bool little)
    {
        byte[] cookie = X11GateStream.NewCookie();
        using var gate = new X11GateStream(new X11Display("localhost", 0, 0), cookie);
        byte[] good = [.. Setup(little, "MIT-MAGIC-COOKIE-1", cookie), 1, 2, 3];

        Assert.IsTrue(gate.TryCheck(good, out byte[]? setup, out byte[]? rest));
        Assert.AreEqual(12, setup!.Length, "the header alone");
        Assert.AreEqual(0, setup[6] | setup[7] | setup[8] | setup[9], "no auth name or data for the X server");
        Assert.AreEqual(good[0], setup[0], "byte order kept");
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, rest, "what followed the setup goes on");

        byte[] wrong = (byte[])cookie.Clone();
        wrong[0] ^= 1;
        Assert.IsTrue(gate.TryCheck(Setup(little, "MIT-MAGIC-COOKIE-1", wrong), out setup, out _));
        Assert.IsNull(setup, "another cookie");
        Assert.IsTrue(gate.TryCheck(Setup(little, "XDM-AUTHORIZATION-1", cookie), out setup, out _));
        Assert.IsNull(setup, "another scheme");
        Assert.IsTrue(gate.TryCheck(Setup(little, "", []), out setup, out _));
        Assert.IsNull(setup, "no cookie at all");

        Assert.IsFalse(gate.TryCheck(good[..20], out _, out _), "half a packet waits for the rest");
        Assert.IsTrue(gate.TryCheck("GET / HTTP/1.1\r\n"u8.ToArray(), out setup, out _));
        Assert.IsNull(setup, "not X11");
    }

    [TestMethod]
    public async Task Read_async_returns_before_data_and_honours_cancellation()
    {
        using var gate = new X11GateStream(new X11Display("localhost", 0, 0), X11GateStream.NewCookie());
        using var stop = new CancellationTokenSource();
        Task<int> read = await Task.Factory.StartNew(
            () => gate.ReadAsync(new byte[1], 0, 1, stop.Token),
            CancellationToken.None,
            TaskCreationOptions.None,
            TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsFalse(read.IsCompleted, "a quiet X server leaves the read pending");
        stop.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(
            async () => await read.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public void Seventeen_x11_channels_and_the_last_is_refused()
    {
        var budget = new ForwardedChannelBudget(16);
        var opened = new List<Stream>();
        for (int i = 0; i < 16; i++)
        {
            Assert.IsTrue(budget.TryOpen(() => new X11GateStream(new X11Display("localhost", 0, 0), X11GateStream.NewCookie()), out Stream stream), $"channel {i + 1}");
            opened.Add(stream);
        }

        Assert.IsFalse(budget.TryOpen(() => throw new InvalidOperationException("must not dial"), out Stream refused));
        Assert.AreEqual(0, refused.Read(new byte[8], 0, 8), "the 17th ends at once, without a display");
        opened[0].Dispose();
        Assert.IsTrue(budget.TryOpen(() => new X11GateStream(new X11Display("localhost", 0, 0), X11GateStream.NewCookie()), out Stream again));
        again.Dispose();
        foreach (Stream stream in opened)
        {
            stream.Dispose();
        }
    }

    [TestMethod]
    public void The_request_carries_the_cookie_as_hex()
    {
        byte[] cookie = [0x00, 0xAB, 0x10, 0xFF];
        Assert.AreEqual("00ab10ff", Encoding.ASCII.GetString(X11GateStream.Hex(cookie)));
        Assert.AreEqual(16, X11GateStream.NewCookie().Length);
        Assert.AreNotEqual(Convert.ToHexString(X11GateStream.NewCookie()), Convert.ToHexString(X11GateStream.NewCookie()), "fresh each time");
    }

    [TestMethod]
    public async Task A_dead_x_server_never_holds_the_writer()
    {
        // A port nothing listens on: Windows takes about two seconds to refuse it.
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Assert.IsTrue(port > 6000, "an ephemeral port maps to a display number");

        byte[] cookie = X11GateStream.NewCookie();
        using var gate = new X11GateStream(new X11Display("127.0.0.1", port - 6000, 0), cookie);
        byte[] packet = Setup(little: true, "MIT-MAGIC-COOKIE-1", cookie);
        // A dedicated thread and a 1 s budget: the write hands work to the
        // pool, and a starved pool is not the regression this guards (vetting
        // M-12).
        long waited = 0;
        var writer = new Thread(() =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            gate.Write(packet, 0, packet.Length);
            watch.Stop();
            waited = watch.ElapsedMilliseconds;
        });
        writer.Start();
        Assert.IsTrue(writer.Join(TimeSpan.FromSeconds(1)), "the write waited for the X server");
        Assert.IsTrue(waited < 1000, $"the write waited {waited} ms for the X server");

        int read = await gate.ReadAsync(new byte[1], 0, 1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(0, read, "a refused X server ends the channel");
    }
}
