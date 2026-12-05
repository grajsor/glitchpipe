using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>
/// Waking a sleeping host (PLAN.md 3.14): the MAC's canonical form, the magic
/// packet, the wake program's arguments, and the effects (the program or the
/// local broadcast, waiting for the port, the ARP lookup).
/// </summary>
public static class Wake
{
    /// <summary>Seconds to wait for the port when the session does not say.</summary>
    public const int DefaultWaitSeconds = 60;

    /// <summary>The smallest and largest wait a session may ask for.</summary>
    public const int MinWaitSeconds = 5;
    public const int MaxWaitSeconds = 600;

    private const int ProgramSeconds = 15;

    /// <summary>
    /// Six hex pairs separated by <c>:</c> or <c>-</c>, or twelve hex digits;
    /// <paramref name="canonical"/> is lower-case with colons.
    /// </summary>
    public static bool TryParseMac(string text, out string canonical)
    {
        ArgumentNullException.ThrowIfNull(text);
        canonical = string.Empty;
        string digits = text.Trim().Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);
        if (digits.Length != 12 || !digits.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        canonical = string.Join(':', Enumerable.Range(0, 6)
            .Select(i => digits.Substring(i * 2, 2).ToLowerInvariant()));
        return true;
    }

    /// <summary>The magic packet: six <c>0xFF</c> bytes, then the MAC sixteen times (102 bytes).</summary>
    public static byte[] MagicPacket(string mac)
    {
        if (!TryParseMac(mac, out string canonical))
        {
            throw new FormatException($"not a MAC address: {mac}");
        }

        byte[] address = Convert.FromHexString(canonical.Replace(":", string.Empty, StringComparison.Ordinal));
        var packet = new byte[102];
        for (int i = 0; i < 6; i++)
        {
            packet[i] = 0xFF;
        }

        for (int i = 0; i < 16; i++)
        {
            address.CopyTo(packet, 6 + (i * 6));
        }

        return packet;
    }

    /// <summary>The arguments the wake program gets (gowake's options).</summary>
    public static string ProgramArguments(string mac, string host, int port)
    {
        if (!TryParseMac(mac, out string canonical))
        {
            throw new FormatException($"not a MAC address: {mac}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"-mac {canonical} -check-host {host} -check-port {port} -skip-check");
    }

    /// <summary>
    /// Wakes the host: the wake program when one is set, else the magic packet
    /// on this network. Null when it was sent; otherwise the reason it was not.
    /// </summary>
    public static async Task<string?> SendAsync(string mac, string host, int port, CancellationToken cancellationToken)
    {
        if (!TryParseMac(mac, out _))
        {
            return "wake MAC is not a MAC address (aa:bb:cc:dd:ee:ff)";
        }

        string program = AppSettings.Current.WakeProgram;
        if (program.Length > 0)
        {
            return await RunProgramAsync(program, ProgramArguments(mac, host, port), cancellationToken).ConfigureAwait(false);
        }

        byte[] packet = MagicPacket(mac);
        (string broadcastHost, int broadcastPort) = BroadcastTarget();
        using var client = new UdpClient { EnableBroadcast = true };
        try
        {
            await client.SendAsync(packet, broadcastHost, broadcastPort, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            return $"wake packet not sent: {ex.SocketErrorCode}";
        }

        return null;
    }

    /// <summary>Waits for the port to answer, one try at least every 2 s, up to <paramref name="seconds"/>.</summary>
    public static async Task<string?> WaitForPortAsync(string host, int port, int seconds, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            long tryStarted = Stopwatch.GetTimestamp();
            if (await Session.ProbeAsync(host, port, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false) is null)
            {
                return null;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return $"no answer from {Session.DisplayHost(host, port)} after waking ({seconds} s)";
            }

            TimeSpan sinceStart = Stopwatch.GetElapsedTime(tryStarted);
            if (sinceStart < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(TimeSpan.FromSeconds(2) - sinceStart, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The host's MAC from Windows' ARP table, or null when it has no IPv4 entry.</summary>
    public static string? MacFromArp(string host)
    {
        IPAddress? address = null;
        try
        {
            address = IPAddress.TryParse(host, out IPAddress? parsed)
                ? parsed
                : Dns.GetHostAddresses(host).FirstOrDefault(found => found.AddressFamily == AddressFamily.InterNetwork);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return null;
        }

        if (address is not { AddressFamily: AddressFamily.InterNetwork })
        {
            return null;
        }

        var mac = new byte[6];
        int length = mac.Length;
        if (SendARP(BitConverter.ToUInt32(address.GetAddressBytes(), 0), 0, mac, ref length) != 0 || length != mac.Length)
        {
            return null;
        }

        return string.Join(':', mac.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
    }

    /// <summary>The broadcast address to send to: <c>SSH_WAKE_BROADCAST</c> for tests, else 255.255.255.255:9.</summary>
    private static (string Host, int Port) BroadcastTarget()
    {
        string given = Environment.GetEnvironmentVariable("SSH_WAKE_BROADCAST") is { Length: > 0 } value
            ? value
            : "255.255.255.255:9";
        int colon = given.LastIndexOf(':');
        return colon > 0 && int.TryParse(given[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            ? (given[..colon], port)
            : (given, 9);
    }

    private static async Task<string?> RunProgramAsync(string program, string arguments, CancellationToken cancellationToken)
    {
        if (!File.Exists(program))
        {
            return $"wake program not found: {program}";
        }

        var info = new ProcessStartInfo(program)
        {
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        Process? started;
        try
        {
            started = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"wake program did not start: {ex.Message}";
        }

        using Process? process = started;
        if (process is null)
        {
            return "wake program did not start";
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(ProgramSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return "wake program did not finish";
        }

        return process.ExitCode == 0 ? null : $"wake program failed (exit {process.ExitCode})";
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It exited between the timeout and the kill.
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destinationIp, uint sourceIp, byte[] macAddress, ref int physicalAddressLength);
}
