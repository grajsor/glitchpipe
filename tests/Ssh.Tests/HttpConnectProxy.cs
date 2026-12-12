using System.IO;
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

    /// <summary>
    /// <see cref="_stop"/>'s token, taken once: a connection still being served
    /// after Dispose reads it, and a disposed source's Token property throws.
    /// </summary>
    private readonly CancellationToken _stopping;

    private string? _lastTarget;

    public HttpConnectProxy(string user, string password)
    {
        _expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
        _stopping = _stop.Token;
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>
    /// The CONNECT target of the last request, as the client sent it. It is
    /// written on a pool thread and read by the test, so it goes through a
    /// barrier (vetting M-13).
    /// </summary>
    public string? LastTarget
    {
        get => Volatile.Read(ref _lastTarget);
        private set => Volatile.Write(ref _lastTarget, value);
    }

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
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stopping);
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

    /// <summary>
    /// Splits a CONNECT target into host and port: <c>host:22</c>, or a
    /// bracketed IPv6 address, <c>[::1]:22</c> (vetting M-13). Null when it is
    /// neither.
    /// </summary>
    private static (string Host, int Port)? ParseTarget(string? target)
    {
        int colon = target?.LastIndexOf(':') ?? -1;
        if (target is null || colon <= 0 ||
            !int.TryParse(target.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port))
        {
            return null;
        }

        string host = target[..colon];
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        return host.Length > 0 ? (host, port) : null;
    }

    /// <summary>
    /// Serves one client. Every wait takes the proxy's stop token, and the
    /// upstream connect has its own 10 s limit, so Dispose ends a connection
    /// that is still being served; a target that cannot be parsed or reached is
    /// answered 502 (vetting M-13). Nothing here throws: it runs unobserved.
    /// </summary>
    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                var head = new StringBuilder();
                byte[] one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) &&
                       await stream.ReadAsync(one, _stopping) == 1)
                {
                    head.Append((char)one[0]);
                }

                string[] lines = head.ToString().Split("\r\n");
                string[] request = lines[0].Split(' ');
                LastTarget = request.Length > 1 ? request[1] : null;
                bool authorised = lines.Any(line => line.Equals($"Proxy-Authorization: {_expected}", StringComparison.Ordinal));
                if (request[0] != "CONNECT" || !authorised)
                {
                    await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic\r\n\r\n"u8.ToArray(), _stopping);
                    return;
                }

                if (ParseTarget(LastTarget) is not { } target)
                {
                    await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\n\r\n"u8.ToArray(), _stopping);
                    return;
                }

                using var upstream = new TcpClient();
                try
                {
                    using var connecting = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
                    connecting.CancelAfter(TimeSpan.FromSeconds(10));
                    await upstream.ConnectAsync(target.Host, target.Port, connecting.Token);
                }
                catch (Exception ex) when ((ex is SocketException or OperationCanceledException) && !_stopping.IsCancellationRequested)
                {
                    await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\n\r\n"u8.ToArray(), _stopping);
                    return;
                }

                await stream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), _stopping);
                NetworkStream other = upstream.GetStream();
                await Task.WhenAny(stream.CopyToAsync(other, _stopping), other.CopyToAsync(stream, _stopping));
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Dispose closed the client, or a peer went away: the client sees
            // its connection end, which is all a proxy can say then.
        }
        finally
        {
            lock (_clients)
            {
                _clients.Remove(client);
            }
        }
    }
}
