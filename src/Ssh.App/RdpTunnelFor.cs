namespace Ssh.App;

/// <summary>What a kept RDP tunnel leads to: one computer, through one jump host login (PLAN.md 3.13).</summary>
public sealed record RdpTunnelFor(string Jump, string JumpTarget, string Host, int Port)
{
    public static RdpTunnelFor Of(SavedSession session, JumpHost jump)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(jump);
        return new RdpTunnelFor(session.Jump, jump.Target, session.Host, session.Port);
    }
}
