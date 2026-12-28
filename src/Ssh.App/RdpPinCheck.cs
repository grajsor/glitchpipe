using System.IO;

namespace Ssh.App;

internal enum RdpPinAnswer
{
    /// <summary>The server is the one of the stored pin: the app has done the check that Windows' control cannot do through a tunnel.</summary>
    Pinned,

    /// <summary>Nobody has verified the server: Windows' own check stays on. Never to be taken for <see cref="Pinned"/>.</summary>
    NotVerified,

    /// <summary>The connect ends, for the reason in <see cref="RdpPinResult.Reason"/>.</summary>
    Ended,

    /// <summary>The connect was cancelled, or is not wanted any more, while this ran: nothing is to be said here.</summary>
    Stopped,
}

internal readonly record struct RdpPinResult(RdpPinAnswer Answer, string Reason = "");

/// <summary>
/// Is this the server we know? The certificate that a computer behind a jump host showed, against its pin in rdp_known_hosts
/// (PLAN.md 3.13). Runs before a password goes to that computer; it asks through its caller, and shows nothing itself.
/// </summary>
internal static class RdpPinCheck
{
    /// <param name="read">What the computer showed through the tunnel.</param>
    /// <param name="ask">The question, and the word on its button; true for yes.</param>
    /// <param name="wanted">False once the tab was closed or this connect's tunnel is gone.</param>
    public static async Task<RdpPinResult> RunAsync(
        RdpProbeResult read,
        SavedSession session,
        JumpHost jump,
        RdpPins pins,
        Func<string, string, Task<bool>> ask,
        Func<bool> wanted,
        CancellationToken cancel)
    {
        (_, string jumpAddress, int jumpPort) = Session.ParseTarget(jump.Target);
        string unreadable = string.Empty;
        bool TryPin(out RdpServerCertificate? pin)
        {
            try
            {
                pin = pins.Find(session.Host, session.Port, jumpAddress, jumpPort);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pin = null;
                unreadable = $"rdp_known_hosts could not be read: {ex.Message}";
                return false;
            }
        }

        if (!TryPin(out RdpServerCertificate? stored))
        {
            return Ended(unreadable);
        }

        if (read.Certificate is not { } certificate)
        {
            if (stored is null)
            {
                return new RdpPinResult(RdpPinAnswer.NotVerified);
            }

            // A pinned server whose certificate could not be read is not
            // treated as never pinned: breaking the probe must not skip the
            // pin (PLAN.md 3.13, review F015).
            string pinned = $"{session.Host}:{session.Port}";
            return Ended(read.Answer switch
            {
                RdpProbeAnswer.None => $"{pinned} did not answer through {jump.Name}",
                RdpProbeAnswer.NoTls => $"{pinned} offers no TLS any more · the password could be read on the way · not connecting · {SessionView.ForgetCertificate} in Edit Session… lets it connect all the same",
                _ => $"the certificate of {pinned} could not be read · it is pinned · not connecting",
            });
        }

        string server = $"{session.Host}:{session.Port} through {jump.Name}";

        // The handshake has shown that the server holds its certificate's key: with
        // the pinned one it is the same server, with a renewed certificate.
        bool IsSame() => stored?.Fingerprint == certificate.Fingerprint;
        bool IsKnown() => IsSame() || stored?.KeyFingerprint == certificate.KeyFingerprint;

        // The choice is made before the handshake, so nothing vouches for it: less
        // than the pin remembers is for the user to take.
        bool IsLess() => stored is { CredSsp: true } && !certificate.CredSsp;
        bool lost = IsLess();
        while (!IsKnown() || lost)
        {
            (string question, string action, string declined) =
                stored is null
                    ? ($"first connection to {server} · certificate {certificate.Fingerprint} · trust it?",
                        "Trust",
                        "certificate not trusted")
                : IsKnown()
                    ? ($"{server} offers no protected login (CredSSP) any more · the password could be read on the way · connect without it?",
                        "Connect",
                        "the login is not protected any more · not connecting")
                    : ($"the certificate of {server} changed · stored {stored.Fingerprint}, now {certificate.Fingerprint}"
                        + (lost ? " · it offers no protected login (CredSSP) any more, the password could be read on the way" : string.Empty)
                        + " · replace the stored certificate?",
                        "Replace",
                        "certificate changed · not connecting");
            bool accepted = await ask(question, action);
            if (!wanted() || cancel.IsCancellationRequested)
            {
                return new RdpPinResult(RdpPinAnswer.Stopped); // before the answer: its end took the question away
            }

            if (!accepted)
            {
                return Ended(declined);
            }

            // Another tab may have pinned it while this question was up: then the answer was
            // to another pin than the one there is now.
            RdpServerCertificate? asked = stored;
            if (!TryPin(out stored))
            {
                return Ended(unreadable);
            }

            if (stored == asked)
            {
                break;
            }

            lost = IsLess();
        }

        if (certificate != stored)
        {
            string? unsaved = null;
            try
            {
                await Task.Run(() => pins.Save(session.Host, session.Port, jumpAddress, jumpPort, certificate), CancellationToken.None); // it may wait for the file
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                unsaved = ex.Message;
            }

            if (!wanted() || cancel.IsCancellationRequested)
            {
                return new RdpPinResult(RdpPinAnswer.Stopped);
            }

            // The pinned certificate itself, only its CredSSP not noted: the pin holds as it did.
            if (unsaved is not null && (!IsSame() || lost))
            {
                return Ended($"the certificate pin could not be saved: {unsaved}");
            }
        }

        return new RdpPinResult(RdpPinAnswer.Pinned);
    }

    private static RdpPinResult Ended(string reason) => new(RdpPinAnswer.Ended, reason);
}
