using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ssh.App;

/// <summary>
/// Reads the RDP server's certificate through the tab's local tunnel port:
/// TPKT and an X.224 connection request asking for TLS, then the TLS handshake
/// the negotiation response selects (PLAN.md 3.13). Every failure — no answer
/// in ten seconds, a closed connection, a refusal, a TLS failure — is null.
/// </summary>
public static class RdpProbe
{
    private static readonly byte[] ConnectionRequest =
    [
        0x03, 0x00, 0x00, 0x13,             // TPKT: version 3, length 19
        0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, // X.224 Connection Request
        0x00, 0x01,                         // RDP_NEG_REQ
        0x00, 0x08,                         // its length
        0x00, 0x03, 0x00, 0x00, 0x00,       // requested protocols: TLS and CredSSP
    ];

    /// <summary>
    /// The certificate the target presents, or null when it presented none.
    /// The probe's connection is closed before this returns.
    /// </summary>
    public static async Task<RdpServerCertificate?> ReadAsync(int localPort, string host, CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, localPort, deadline.Token);
            using NetworkStream stream = client.GetStream();
            await stream.WriteAsync(ConnectionRequest, deadline.Token);

            byte[] header = new byte[4];
            await stream.ReadExactlyAsync(header, deadline.Token);
            if (header[0] != 0x03)
            {
                return null;
            }

            int length = (header[2] << 8) | header[3];
            if (length < 8 || length > 4096)
            {
                return null;
            }

            byte[] body = new byte[length - 4];
            await stream.ReadExactlyAsync(body, deadline.Token);

            // X.224 Connection Confirm, then an RDP_NEG_RSP selecting a protocol
            // that starts a TLS handshake: 1 TLS, 2 CredSSP, 8 hybrid.
            if (body.Length < 8 || body[1] != 0xD0 || body[7] != 0x02 || body.Length < 15)
            {
                return null;
            }

            uint selected = (uint)(body[11] | (body[12] << 8) | (body[13] << 16) | (body[14] << 24));
            if (selected is not (1 or 2 or 8))
            {
                return null;
            }

            X509Certificate? seen = null;
#pragma warning disable CA5359 // The probe reads whatever certificate the target presents; the pin is what decides.
            using var ssl = new SslStream(stream, leaveInnerStreamOpen: true, (_, certificate, _, _) =>
            {
                seen = certificate;
                return true;
            });
#pragma warning restore CA5359
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = host },
                deadline.Token);
            if (seen is null)
            {
                return null;
            }

            using var certificate2 = new X509Certificate2(seen);
            return new RdpServerCertificate(
                Fingerprint("SHA256:", certificate2.GetRawCertData()),
                Fingerprint("key-SHA256:", certificate2.GetPublicKey()));
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException
            or OperationCanceledException or ObjectDisposedException or CryptographicException
            or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Fingerprint(string prefix, byte[] data) =>
        prefix + Convert.ToBase64String(SHA256.HashData(data)).TrimEnd('=');
}
