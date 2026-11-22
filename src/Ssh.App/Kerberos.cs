using System.Buffers;
using System.Net.Security;
using Renci.SshNet;

namespace Ssh.App;

/// <summary>
/// Kerberos for <c>gssapi-with-mic</c> through Windows SSPI: the logged-on
/// user's ticket for <c>host/&lt;host&gt;</c>, as PuTTY does it. The ticket is
/// delegated to the server only when the session asks (PLAN.md 3.12).
/// </summary>
public sealed class SspiKerberosContext : IGssapiContext, IDisposable
{
    private readonly NegotiateAuthentication _negotiate;

    public SspiKerberosContext(string host, bool delegation = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ServicePrincipal = $"host/{host}";
        _negotiate = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
        {
            Package = "Kerberos",
            TargetName = ServicePrincipal,
            RequiredProtectionLevel = ProtectionLevel.Sign,
            RequireMutualAuthentication = true,
            // ISC_REQ_DELEGATE: a forwardable copy of the ticket goes with the token.
            AllowedImpersonationLevel = delegation
                ? System.Security.Principal.TokenImpersonationLevel.Delegation
                : System.Security.Principal.TokenImpersonationLevel.Impersonation,
        });
    }

    public string ServicePrincipal { get; }

    public byte[] Step(byte[]? inputToken, out bool isComplete)
    {
        byte[]? output = _negotiate.GetOutgoingBlob(inputToken, out NegotiateAuthenticationStatusCode status);
        if (status is not (NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded))
        {
            throw new SshConnectException(Describe(status, ServicePrincipal));
        }

        isComplete = status == NegotiateAuthenticationStatusCode.Completed;
        return output ?? [];
    }

    public byte[] GetMic(byte[] message)
    {
        var writer = new ArrayBufferWriter<byte>();
        _negotiate.ComputeIntegrityCheck(message, writer);
        return writer.WrittenSpan.ToArray();
    }

    public void Dispose() => _negotiate.Dispose();

    /// <summary>One line for a failed SSPI step, naming what the user can fix.</summary>
    public static string Describe(NegotiateAuthenticationStatusCode status, string servicePrincipal) => status switch
    {
        NegotiateAuthenticationStatusCode.TargetUnknown =>
            $"kerberos: the domain does not know {servicePrincipal} · use the host's full name",
        NegotiateAuthenticationStatusCode.UnknownCredentials or NegotiateAuthenticationStatusCode.CredentialsExpired =>
            "kerberos: this Windows logon has no Kerberos ticket · sign in with a domain account",
        _ => $"kerberos: {status} for {servicePrincipal}",
    };
}
