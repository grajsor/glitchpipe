using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace Ssh.Tests;

/// <summary>
/// Where the test fixture is and how to run its scripts. With
/// <c>SSH_FIXTURE_REMOTE=user@host</c> the fixture is the container: scripts run
/// over ssh with the machine's <c>.fixture-host</c> key, and logs are read
/// there. Without it the WSL path is unchanged.
/// </summary>
internal static class FixtureHost
{
    public static string? Remote { get; } =
        Environment.GetEnvironmentVariable("SSH_FIXTURE_REMOTE") is { Length: > 0 } remote
            ? remote.Trim()
            : null;

    public static string Address { get; } =
        Environment.GetEnvironmentVariable("SSH_TEST_HOST") is { Length: > 0 } host
            ? host.Trim()
            : Remote is { } remote ? HostPart(remote) : "127.0.0.1";

    public static string RepoRoot
    {
        get
        {
            DirectoryInfo? current = new(AppContext.BaseDirectory);
            while (current is not null && !File.Exists(Path.Combine(current.FullName, "tests", "sshd", "up.sh")))
            {
                current = current.Parent;
            }

            return current?.FullName ?? throw new InvalidOperationException("repository root not found");
        }
    }

    /// <summary>Starts one fixture script; the caller owns the returned process.</summary>
    public static ProcessStartInfo Start(string script, params string[] arguments)
    {
        if (Remote is not null)
        {
            return StartRemoteScript(script, arguments);
        }

        var info = new ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("/c");
        string command = $"wsl.exe -e bash tests/sshd/{script}";
        foreach (string argument in arguments)
        {
            command += " " + Quote(argument);
        }

        info.ArgumentList.Add(command);
        return info;
    }

    /// <summary>Starts one fixture script on the container over ssh.</summary>
    public static ProcessStartInfo StartRemoteScript(string script, params string[] arguments)
    {
        if (Remote is null)
        {
            throw new InvalidOperationException("SSH_FIXTURE_REMOTE is not set");
        }

        return StartRemote(RemoteScript(script, arguments));
    }

    /// <summary>
    /// Runs a bash script on the container, given on stdin; returns its stdout.
    /// It is killed after <paramref name="limit"/>, 60 s unless given: the
    /// benchmarks' one-time seeding takes longer (round 4's vet, V12-14).
    /// </summary>
    public static Task<string> RunRemoteBashAsync(string script, TimeSpan? limit = null) =>
        RunBashWithAsync(StartRemote("bash -s"), script, limit ?? DefaultLimit);

    /// <summary>
    /// Runs a bash script where the fixture is: on the container with
    /// <c>SSH_FIXTURE_REMOTE</c>, else in WSL; returns its stdout.
    /// </summary>
    public static Task<string> RunBashAsync(string script)
    {
        if (Remote is not null)
        {
            return RunRemoteBashAsync(script);
        }

        var info = new ProcessStartInfo("wsl.exe")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add("bash");
        info.ArgumentList.Add("-s");
        return RunBashWithAsync(info, script, DefaultLimit);
    }

    /// <summary>How long a fixture command may take before it is killed (vetting K-9).</summary>
    private static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(60);

    private static async Task<string> RunBashWithAsync(ProcessStartInfo info, string script, TimeSpan limit)
    {
        ArgumentNullException.ThrowIfNull(script);
        using Process process = Process.Start(info) ?? throw new InvalidOperationException($"{info.FileName} did not start");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(script.Replace("\r\n", "\n", StringComparison.Ordinal)).ConfigureAwait(false);
        process.StandardInput.Close();
        await WaitOrKillAsync(process, info.FileName + " bash", limit).ConfigureAwait(false);
        _ = await stderr.ConfigureAwait(false);
        return (await stdout.ConfigureAwait(false)).Trim();
    }

    /// <summary>A fixture command that does not end in its limit is killed and named, never waited for for ever (vetting K-9).</summary>
    private static async Task WaitOrKillAsync(Process process, string what, TimeSpan limit)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            TryKill(process);
            throw new TimeoutException($"{what} did not finish within {limit.TotalSeconds:0} s");
        }
    }

    /// <summary>The same limit for a synchronous waiter.</summary>
    private static void WaitOrKill(Process process, string what)
    {
        if (process.WaitForExit(60_000))
        {
            return;
        }

        TryKill(process);
        throw new TimeoutException($"{what} did not finish within 60 s");
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>Runs a fixture script and returns its stdout and stderr together, as before.</summary>
    public static string Run(string script, params string[] arguments)
    {
        using Process process = Process.Start(Start(script, arguments)) ?? throw new InvalidOperationException($"{script} did not start");
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        WaitOrKill(process, $"{script} {string.Join(' ', arguments)}".Trim());
        return stdout.Result + stderr.Result;
    }

    /// <summary>
    /// The end of the fixture log <paramref name="name"/> now, for <see cref="ReadLog"/> to read from: a server that
    /// stays up keeps one log for all its runs, and a test wants what came after its own mark.
    /// </summary>
    public static long LogLength(string name)
    {
        if (Remote is null)
        {
            using FileStream stream = OpenLog(name);
            return stream.Length;
        }

        return long.Parse(ReadRemote($"stat -c %s /srv/shh/tests/sshd/out/{name}", name), CultureInfo.InvariantCulture);
    }

    /// <summary>The fixture log <paramref name="name"/> from byte <paramref name="from"/> on, from the container or from tests/sshd/out.</summary>
    public static string ReadLog(string name, long from = 0)
    {
        if (Remote is null)
        {
            using FileStream stream = OpenLog(name);
            stream.Position = from;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        return ReadRemote($"tail -c +{from + 1} /srv/shh/tests/sshd/out/{name}", name);
    }

    private static FileStream OpenLog(string name) => new(
        Path.Combine(RepoRoot, "tests", "sshd", "out", name),
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);

    private static string ReadRemote(string command, string name)
    {
        ProcessStartInfo info = StartRemote(command);
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("ssh did not start");
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        WaitOrKill(process, $"reading {name}");
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"reading {name} over ssh failed ({process.ExitCode}): {stderr.Result.Trim()}");
        }

        return stdout.Result;
    }

    internal static ProcessStartInfo StartRemote(string command)
    {
        var info = new ProcessStartInfo("ssh.exe")
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in SshArguments())
        {
            info.ArgumentList.Add(argument);
        }

        info.ArgumentList.Add(Remote ?? throw new InvalidOperationException("SSH_FIXTURE_REMOTE is not set"));
        info.ArgumentList.Add(command);
        return info;
    }

    private static IEnumerable<string> SshArguments()
    {
        string key = Path.Combine(RepoRoot, ".fixture-host", "id_ed25519");
        string knownHosts = Path.Combine(RepoRoot, ".fixture-host", "known_hosts");
        if (!File.Exists(key))
        {
            throw new InvalidOperationException($"no fixture key at {key}");
        }

        return
        [
            "-i", key,
            "-o", "IdentitiesOnly=yes",
            "-o", $"UserKnownHostsFile={knownHosts}",
            "-o", "StrictHostKeyChecking=accept-new",
            "-o", "BatchMode=yes",
            // A dead network must cost a bounded wait, not the ssh default:
            // connect in 10 s, and notice a silent peer within 15 s (vetting K-9).
            "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=5",
            "-o", "ServerAliveCountMax=3",
        ];
    }

    private static string RemoteScript(string script, string[] arguments)
    {
        var command = new StringBuilder("bash /srv/shh/tests/sshd/").Append(script);
        foreach (string argument in arguments)
        {
            command.Append(' ').Append(Quote(argument));
        }

        return command.ToString();
    }

    private static string Quote(string value) =>
        value.Any(char.IsWhiteSpace) || value.Contains('\'')
            ? "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'"
            : value;

    private static string HostPart(string remote)
    {
        int at = remote.LastIndexOf('@');
        return at >= 0 && at + 1 < remote.Length ? remote[(at + 1)..] : remote;
    }
}
