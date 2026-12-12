using System.Diagnostics;
using Renci.SshNet;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// A Kerberos context from the fixture's realm (tests/sshd/gss_client.sh):
/// MIT GSS-API makes the tokens and the MIC, as Windows SSPI would for a
/// domain. Windows cannot reach the fixture KDC without changing system
/// settings, so this is how LiveTests prove the protocol end to end. The
/// script runs in WSL, or on the container over ssh in remote mode.
/// </summary>
internal sealed class FixtureKerberosContext : IGssapiContext, IDisposable
{
    private readonly Process _process;

    public FixtureKerberosContext(string repoRoot, string service, bool delegation = false)
    {
        ProcessStartInfo info;
        if (FixtureHost.Remote is null)
        {
            info = new ProcessStartInfo("wsl.exe")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string argument in new[] { "-e", "bash", "tests/sshd/gss_client.sh", service })
            {
                info.ArgumentList.Add(argument);
            }

            if (delegation)
            {
                info.ArgumentList.Add("delegate");
            }
        }
        else
        {
            info = FixtureHost.StartRemoteScript(
                "gss_client.sh",
                delegation ? [service, "delegate"] : [service]);
        }

        _process = Process.Start(info) ?? throw new InvalidOperationException("the Kerberos client did not start");
    }

    public byte[] Step(byte[]? inputToken, out bool isComplete)
    {
        string[] answer = Ask($"step {(inputToken is null ? "-" : Convert.ToBase64String(inputToken))}").Split(' ');
        isComplete = answer[1] == "1";
        return answer[0] == "-" ? [] : Convert.FromBase64String(answer[0]);
    }

    public byte[] GetMic(byte[] message) => Convert.FromBase64String(Ask($"mic {Convert.ToBase64String(message)}"));

    public void Dispose()
    {
        _process.StandardInput.Close();
        if (!_process.WaitForExit(5000))
        {
            _process.Kill();
        }

        _process.Dispose();
    }

    private string Ask(string request)
    {
        _process.StandardInput.Write(request + "\n");
        _process.StandardInput.Flush();
        // A helper that never answers must not hang the test (vetting M-18).
        string answer = _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult()
            ?? "error gss_client.sh ended";
        return answer.StartsWith("error ", StringComparison.Ordinal)
            ? throw new SshConnectException($"kerberos: {answer[6..]}")
            : answer;
    }
}
