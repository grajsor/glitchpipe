using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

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

    /// <summary>Why a wake program is not started, and why an import refuses such a session (PLAN.md 3.14, 4.3).</summary>
    public const string NoHostName = "the host has characters no host name has";

    /// <summary>
    /// Whether <paramref name="host"/> is a name or an address a wake program
    /// may be given (PLAN.md 3.14): letters, their marks and digits of any
    /// script, the joiners and the middle dot some names have, <c>. - _ :</c>
    /// and <c>%</c>, not starting with <c>-</c>. A batch
    /// program gets at most one <c>%</c> (an address's zone): two name a variable.
    /// </summary>
    public static bool IsHostName(string host, bool batch)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Length > 0 && host[0] != '-' &&
            host.EnumerateRunes().All(rune => Rune.IsLetterOrDigit(rune) ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark ||
                rune.Value is '.' or '-' or '_' or ':' or '%' or '\u200c' or '\u200d' or '\u00b7') &&
            (!batch || host.Count(c => c == '%') <= 1);
    }

    /// <summary>
    /// The arguments the wake program gets (gowake's options), or null for a
    /// host it is not given (<see cref="IsHostName"/>).
    /// </summary>
    public static string? ProgramArguments(string program, string mac, string host, int port)
    {
        if (!IsHostName(host, EditorLauncher.IsBatch(program)))
        {
            return null;
        }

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

        // Off the window's thread: a folder of the PATH can be on a server that does not answer.
        string program = await Task.Run(() => EditorLauncher.Find(AppSettings.Current.WakeProgram), cancellationToken).ConfigureAwait(false);
        if (program.Length > 0)
        {
            return ProgramArguments(program, mac, host, port) is { } arguments
                ? await RunProgramAsync(program, arguments, cancellationToken).ConfigureAwait(false)
                : $"wake program not started: {NoHostName}";
        }

        byte[] packet = MagicPacket(mac);
        string? seam = Environment.GetEnvironmentVariable("SSH_WAKE_BROADCAST");
        if (seam is { Length: > 0 })
        {
            (string seamHost, int seamPort) = ParseTarget(seam);
            return await SendToAsync(packet, seamHost, seamPort, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<(IPAddress Local, IPAddress Broadcast)> targets = BroadcastTargets(ConnectedAdapters());
        if (targets.Count == 0)
        {
            return await SendToAsync(packet, "255.255.255.255", 9, cancellationToken).ConfigureAwait(false);
        }

        string? firstFailure = null;
        int sent = 0;
        foreach ((IPAddress local, IPAddress broadcast) in targets)
        {
            string? failure = await SendToAsync(packet, local, broadcast, cancellationToken).ConfigureAwait(false);
            if (failure is null)
            {
                sent++;
            }
            else
            {
                firstFailure ??= failure;
            }
        }

        return sent > 0 ? null : firstFailure;
    }

    /// <summary>
    /// One target per connected IPv4 network: its own address and its broadcast
    /// address. Loopback, single-address and /31 networks are skipped, and an
    /// address used twice keeps its first place.
    /// </summary>
    public static IReadOnlyList<(IPAddress Local, IPAddress Broadcast)> BroadcastTargets(
        IEnumerable<(IPAddress Address, IPAddress Mask)> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        List<(IPAddress Local, IPAddress Broadcast)> targets = [];
        var seen = new HashSet<IPAddress>();
        foreach ((IPAddress address, IPAddress mask) in adapters)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork ||
                mask.AddressFamily != AddressFamily.InterNetwork ||
                IPAddress.IsLoopback(address) ||
                !seen.Add(address))
            {
                continue;
            }

            byte[] local = address.GetAddressBytes();
            byte[] bits = mask.GetAddressBytes();
            int ones = bits.Sum(value => BitOperations.PopCount(value));
            if (ones >= 31)
            {
                continue; // /31 and /32 have no broadcast address
            }

            byte[] broadcast = new byte[4];
            for (int i = 0; i < broadcast.Length; i++)
            {
                broadcast[i] = (byte)(local[i] | ~bits[i]);
            }

            targets.Add((address, new IPAddress(broadcast)));
        }

        return targets;
    }

    /// <summary>
    /// The connected, non-loopback IPv4 adapters' addresses and masks. Adapter
    /// enumeration can fail on a machine whose network stack is changing; then
    /// there are no adapters and the caller falls back to 255.255.255.255
    /// (vetting A-5/D-7).
    /// </summary>
    private static List<(IPAddress Address, IPAddress Mask)> ConnectedAdapters()
    {
        List<(IPAddress Address, IPAddress Mask)> targets = [];
        try
        {
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && unicast.IPv4Mask is { } mask)
                    {
                        targets.Add((unicast.Address, mask));
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            return [];
        }

        return targets;
    }

    private static async Task<string?> SendToAsync(byte[] packet, string host, int port, CancellationToken cancellationToken)
    {
        using var client = new UdpClient { EnableBroadcast = true };
        try
        {
            await client.SendAsync(packet, host, port, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            return $"wake packet not sent: {ex.SocketErrorCode}";
        }

        return null;
    }

    internal static async Task<string?> SendToAsync(
        byte[] packet,
        IPAddress local,
        IPAddress broadcast,
        CancellationToken cancellationToken)
    {
        // The bind can fail (an adapter address gone, a VPN down): that is a
        // refusal like a failed send, never an exception out of the connect
        // path (vetting A-5/D-7).
        try
        {
            using var client = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
            await client.SendAsync(packet, new IPEndPoint(broadcast, 9), cancellationToken).ConfigureAwait(false);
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
            string? problem = await Session.ProbeAsync(host, port, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

            // A cancelled probe answers null too (Session.ProbeAsync): without
            // this a Cancel during the wait reads as "the host answered" and
            // the connect goes on (vetting A-3).
            cancellationToken.ThrowIfCancellationRequested();
            if (problem is null)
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

    /// <summary>The test seam's target, else the fallback broadcast; parsed from <c>host:port</c>.</summary>
    private static (string Host, int Port) ParseTarget(string given)
    {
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
