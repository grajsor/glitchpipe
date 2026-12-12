using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Ssh.Tests;

/// <summary>
/// A minimal HTTP CONNECT proxy on 127.0.0.1 for LiveTests: it requires Basic
/// authentication, answers 407 otherwise, and pipes bytes once connected.
/// </summary>
internal sealed class HttpConnectProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _expected;
    private readonly CancellationTokenSource _stop = new();

    public HttpConnectProxy(string user, string password)
    {
        _expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The CONNECT target of the last request, as the client sent it.</summary>
    public string? LastTarget { get; private set; }

    /// <summary>The clients being served: Dispose closes them so no copy task lingers (vetting M-13).</summary>
    private readonly List<TcpClient> _clients = [];

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_clients)
        {
            foreach (TcpClient client in _clients)
            {
                client.Dispose();
            }

            _clients.Clear();
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            lock (_clients)
            {
                _clients.Add(client);
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            NetworkStream stream = client.GetStream();
            var head = new StringBuilder();
            byte[] one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) &&
                   await stream.ReadAsync(one, _stop.Token) == 1)
            {
                head.Append((char)one[0]);
            }

            string[] lines = head.ToString().Split("\r\n");
            string[] request = lines[0].Split(' ');
            LastTarget = request.Length > 1 ? request[1] : null;
            bool authorised = lines.Any(line => line.Equals($"Proxy-Authorization: {_expected}", StringComparison.Ordinal));
            if (request[0] != "CONNECT" || !authorised)
            {
                await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic\r\n\r\n"u8.ToArray());
                return;
            }

            string[] target = LastTarget!.Split(':');
            using var upstream = new TcpClient();
            await upstream.ConnectAsync(target[0], int.Parse(target[1], System.Globalization.CultureInfo.InvariantCulture));
            await stream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
            NetworkStream other = upstream.GetStream();
            await Task.WhenAny(stream.CopyToAsync(other, _stop.Token), other.CopyToAsync(stream, _stop.Token));
        }
    }
}
