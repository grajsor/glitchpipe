using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ssh.App;

/// <summary>How far the probe came with an RDP server.</summary>
public enum RdpProbeAnswer
{
    /// <summary>Nothing came back: no connection, a closed one, or silence for ten seconds.</summary>
    None,

    /// <summary>It answered, and has no TLS.</summary>
    NoTls,

    /// <summary>It answered, but its certificate could not be read.</summary>
    Unreadable,

    /// <summary>Its certificate was read.</summary>
    Certificate,
}

/// <summary>What the probe saw; <paramref name="CredSsp"/>: the server chose it, for a client that offers TLS as well.</summary>
public sealed record RdpProbeResult(RdpProbeAnswer Answer, bool CredSsp = false, RdpServerCertificate? Certificate = null);

/// <summary>
/// Reads the RDP server's certificate through the tab's local tunnel port:
/// TPKT and an X.224 connection request asking for TLS, then the TLS handshake
/// the negotiation response selects (PLAN.md 3.13). It never throws for a server's
/// or the network's doing: the answer says how far it came.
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
    /// What the target answers, with its certificate when it presents one.
    /// The probe's connection is closed before this returns.
    /// </summary>
    public static async Task<RdpProbeResult> ReadAsync(int localPort, string host, CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        var soFar = new RdpProbeResult(RdpProbeAnswer.None);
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
            soFar = new RdpProbeResult(RdpProbeAnswer.Unreadable);
            int length = (header[2] << 8) | header[3];
            if (header[0] != 0x03 || length < 8 || length > 4096)
            {
                return soFar;
            }

            byte[] body = new byte[length - 4];
            await stream.ReadExactlyAsync(body, deadline.Token);

            // X.224 Connection Confirm; a server that knows no negotiation ends it here.
            if (body[1] != 0xD0)
            {
                return soFar;
            }

            if (body.Length < 15)
            {
                return body.Length == 7 ? new RdpProbeResult(RdpProbeAnswer.NoTls) : soFar;
            }

            // An RDP_NEG_RSP selecting a protocol that starts a TLS handshake: 1 TLS, 2 CredSSP,
            // 8 hybrid; 0 is none. Or an RDP_NEG_FAILURE: 2 TLS is not allowed there, 3 it has no certificate.
            uint value = (uint)(body[11] | (body[12] << 8) | (body[13] << 16) | (body[14] << 24));
            if ((body[7], value) is (0x02, 0) or (0x03, 2 or 3))
            {
                return new RdpProbeResult(RdpProbeAnswer.NoTls);
            }

            if ((body[7], value) is not (0x02, 1 or 2 or 8))
            {
                return soFar;
            }

            soFar = soFar with { CredSsp = value != 1 };
            X509Certificate? seen = null;
#pragma warning disable CA5359 // The probe reads whatever certificate the target presents; the pin is what decides.
            using var ssl = new SslStream(stream, leaveInnerStreamOpen: true, (_, certificate, _, _) =>
            {
                seen = certificate;
                return true;
            });
#pragma warning restore CA5359
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,

                    // The chain is built before the callback, and is not used: without this Windows asks an
                    // address in the certificate for the CA's, and neither the deadline nor a cancel ends that wait.
                    CertificateChainPolicy = new X509ChainPolicy
                    {
                        DisableCertificateDownloads = true,
                        RevocationMode = X509RevocationMode.NoCheck,
                    },
                },
                deadline.Token);
            if (seen is null)
            {
                return soFar;
            }

            using var certificate2 = new X509Certificate2(seen);
            return new RdpProbeResult(
                RdpProbeAnswer.Certificate,
                soFar.CredSsp,
                new RdpServerCertificate(
                    Fingerprint("SHA256:", certificate2.GetRawCertData()),
                    Fingerprint("key-SHA256:", WholeKey(certificate2)),
                    soFar.CredSsp));
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException
            or OperationCanceledException or ObjectDisposedException or CryptographicException
            or InvalidOperationException)
        {
            return soFar;
        }
    }

    /// <summary>
    /// The bytes that stand for the certificate's key, and for no other: a renewed certificate is known by them. An RSA
    /// key's own bytes are all of it; another kind's leave out the curve, which its whole record has.
    /// </summary>
    private static byte[] WholeKey(X509Certificate2 certificate) =>
        certificate.GetKeyAlgorithm() == "1.2.840.113549.1.1.1" ? certificate.GetPublicKey() : certificate.PublicKey.ExportSubjectPublicKeyInfo();

    private static string Fingerprint(string prefix, byte[] data) =>
        prefix + Convert.ToBase64String(SHA256.HashData(data)).TrimEnd('=');
}
