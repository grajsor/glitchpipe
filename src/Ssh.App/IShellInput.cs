namespace Ssh.App;

/// <summary>
/// What <see cref="TerminalBridge"/> writes input to: an SSH <see cref="Session"/>
/// or a <see cref="LocalShell"/>.
/// </summary>
public interface IShellInput
{
    /// <summary>Queues input bytes; false once there is nowhere to write them.</summary>
    bool Write(byte[] data, bool takeOwnership = false);
}
