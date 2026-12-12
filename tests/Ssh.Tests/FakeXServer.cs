using System.IO;
using System.Net.Sockets;

namespace Ssh.Tests;

/// <summary>
/// An X server for tests on 127.0.0.1:6050+ (display 50+): it records each
/// setup packet it gets and refuses the client (byte 0, "Failed").
/// </summary>
internal sealed class FakeXServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();

    public FakeXServer()
    {
        for (Number = 50; ; Number++)
        {
            try
            {
                _listener = new TcpListener(System.Net.IPAddress.Loopback, 6000 + Number);
                _listener.Start();
                break;
            }
            catch (SocketException) when (Number < 99)
            {
            }
        }

        _ = Task.Run(AcceptAsync);
    }

    public int Number { get; }

    /// <summary>(auth name length, auth data length) of every setup received.</summary>
    public List<(int Name, int Data)> Setups { get; } = [];

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                // One task per client: a client that connects and never writes
                // must not hold the next one (vetting M-14).
                _ = Task.Run(() => ServeAsync(client));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // Stopping, or a client that went away.
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                byte[] header = new byte[12];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await stream.ReadExactlyAsync(header, timeout.Token);
                bool little = header[0] == (byte)'l';
                int name = little ? header[6] | header[7] << 8 : header[6] << 8 | header[7];
                int data = little ? header[8] | header[9] << 8 : header[8] << 8 | header[9];
                lock (Setups)
                {
                    Setups.Add((name, data));
                }

                byte[] reason = "fake X server: no"u8.ToArray();
                int padded = (reason.Length + 3) & ~3;
                byte[] reply = new byte[8 + padded];
                reply[0] = 0;
                reply[1] = (byte)reason.Length;
                reply[little ? 2 : 3] = 11;
                reply[little ? 6 : 7] = (byte)(padded / 4);
                reason.CopyTo(reply, 8);
                await stream.WriteAsync(reply, _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // Stopping, or a client that went away.
            }
        }
    }
}
