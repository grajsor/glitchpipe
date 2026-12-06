using System.Globalization;

namespace Ssh.App;

public enum ForwardKind
{
    Local,
    Remote,
    Dynamic,
}

/// <summary>
/// One port forward (PLAN.md 3.5), written as OpenSSH's options are:
/// <c>L [bind:]port:host:hostport</c>, <c>R [bind:]port:host:hostport</c>,
/// <c>D [bind:]port</c>. Every forward listens on 127.0.0.1 (this machine's
/// for L and D, the server's for R) unless a bind address is typed.
/// </summary>
public sealed record PortForward(ForwardKind Kind, string BindHost, int BindPort, string Host = "", int HostPort = 0)
{
    public const int MaxForwards = 32;

    /// <summary>Short form for the status line; a non-default bind is kept: <c>L 0.0.0.0:8080</c>.</summary>
    public string Display => $"{Kind.ToString()[0]} {BindPart()}{BindPort}";

    /// <summary>
    /// The line as ssh(1) writes it: a loopback bind is left out, as the form's
    /// compact lines are. <see cref="ToString"/> keeps the bind for a canonical
    /// round trip.
    /// </summary>
    public string ToLine() => Kind == ForwardKind.Dynamic
        ? $"D {BindPart()}{BindPort}"
        : $"{Kind.ToString()[0]} {BindPart()}{BindPort}:{Bracket(Host)}:{HostPort}";

    /// <summary>
    /// The forward in plain words (spec 1), naming the server the way it is
    /// typed in the session. "here" is this machine.
    /// </summary>
    public string Describe(string server)
    {
        ArgumentNullException.ThrowIfNull(server);
        bool loopbackBind = IsLoopback(BindHost);
        string bind = loopbackBind ? $"localhost:{BindPort}" : $"port {BindPort}";
        string exposure = loopbackBind
            ? string.Empty
            : Kind == ForwardKind.Remote ? ", open to its network" : ", open to your network";
        if (Kind == ForwardKind.Dynamic)
        {
            return $"SOCKS proxy at {bind} here{exposure}, out through {server}";
        }

        string target = $"{Bracket(Host)}:{HostPort}";
        bool targetHere = IsLoopback(Host);
        return Kind == ForwardKind.Local
            ? targetHere
                ? $"{bind} here{exposure} → {target} on {server}"
                : $"{bind} here{exposure} → {target}, reached from {server}"
            : targetHere
                ? $"{bind} on {server}{exposure} → {target} here"
                : $"{bind} on {server}{exposure} → {target}, reached from here";
    }

    /// <summary>True for 127.0.0.0/8, ::1 and localhost; everything else is exposed.</summary>
    /// <summary>
    /// The URL a browser opens for this forward (V22): this machine's localhost
    /// for the loopback and the wildcard binds, otherwise the bind address itself,
    /// since the forward does not listen on localhost then.
    /// </summary>
    public string OpenUrl
    {
        get
        {
            bool wildcard = BindHost.Length == 0 || BindHost is "*" or "0.0.0.0" or "::";
            string host = IsLoopback(BindHost) || wildcard
                ? "localhost"
                : BindHost.Contains(':') ? $"[{BindHost}]" : BindHost;
            return $"http://{host}:{BindPort}/";
        }
    }

    public static bool IsLoopback(string bindHost)
    {
        ArgumentNullException.ThrowIfNull(bindHost);
        if (string.Equals(bindHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return System.Net.IPAddress.TryParse(bindHost, out System.Net.IPAddress? address) &&
            System.Net.IPAddress.IsLoopback(address);
    }

    /// <summary>L and D listen on this machine, R on the server; only the same machine contends for a port.</summary>
    public static bool SameListenEndpoint(PortForward first, PortForward second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return (first.Kind == ForwardKind.Remote) == (second.Kind == ForwardKind.Remote) &&
            string.Equals(first.BindHost, second.BindHost, StringComparison.OrdinalIgnoreCase) &&
            first.BindPort == second.BindPort;
    }

    private string BindPart() => BindHost == "127.0.0.1" ? string.Empty : $"{Bracket(BindHost)}:";

    /// <summary>The line as it would be typed.</summary>
    public override string ToString() => Kind == ForwardKind.Dynamic
        ? $"D {Bracket(BindHost)}:{BindPort}"
        : $"{Kind.ToString()[0]} {Bracket(BindHost)}:{BindPort}:{Bracket(Host)}:{HostPort}";

    public static bool TryParseAll(string text, out IReadOnlyList<PortForward> forwards, out string error)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parsed = new List<PortForward>();
        forwards = parsed;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!TryParse(line, out PortForward? forward))
            {
                error = $"forward: {(line.Length > 40 ? line[..40] + "…" : line)} is not L/R [bind:]port:host:port or D [bind:]port";
                return false;
            }

            parsed.Add(forward);
        }

        if (parsed.Count > MaxForwards)
        {
            error = $"forward: at most {MaxForwards}";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryParse(string line, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PortForward? forward)
    {
        ArgumentNullException.ThrowIfNull(line);
        forward = null;
        string text = line.Trim();
        if (text.Length < 3 || !char.IsWhiteSpace(text[1]) || text.Any(char.IsControl))
        {
            return false;
        }

        ForwardKind? kind = char.ToUpperInvariant(text[0]) switch
        {
            'L' => ForwardKind.Local,
            'R' => ForwardKind.Remote,
            'D' => ForwardKind.Dynamic,
            _ => null,
        };
        if (kind is null || !TrySplit(text[2..].Trim(), out List<string> parts))
        {
            return false;
        }

        // Loopback on both sides by default. (SSH.NET resolves a remote bind
        // name on this machine, so the default is the address, not localhost.)
        const string defaultBind = "127.0.0.1";
        if (kind == ForwardKind.Dynamic)
        {
            // [bind:]port
            return parts.Count switch
            {
                1 when Port(parts[0]) is int port => Set(new(ForwardKind.Dynamic, defaultBind, port), out forward),
                2 when IsHost(parts[0]) && Port(parts[1]) is int port => Set(new(ForwardKind.Dynamic, parts[0], port), out forward),
                _ => false,
            };
        }

        // [bind:]port:host:hostport
        return parts.Count switch
        {
            3 when Port(parts[0]) is int port && IsHost(parts[1]) && Port(parts[2]) is int hostPort =>
                Set(new(kind.Value, defaultBind, port, parts[1], hostPort), out forward),
            4 when IsHost(parts[0]) && Port(parts[1]) is int port && IsHost(parts[2]) && Port(parts[3]) is int hostPort =>
                Set(new(kind.Value, parts[0], port, parts[2], hostPort), out forward),
            _ => false,
        };
    }

    private static bool Set(PortForward value, out PortForward forward)
    {
        forward = value;
        return true;
    }

    /// <summary>Splits on ':' outside brackets, so <c>[::1]:8080</c> is two parts.</summary>
    private static bool TrySplit(string text, out List<string> parts)
    {
        parts = [];
        int start = 0;
        bool bracket = false;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || (text[i] == ':' && !bracket))
            {
                string part = text[start..i];
                if (part.StartsWith('[') && part.EndsWith(']'))
                {
                    part = part[1..^1];
                }

                parts.Add(part);
                start = i + 1;
            }
            else if (text[i] == '[')
            {
                bracket = true;
            }
            else if (text[i] == ']')
            {
                bracket = false;
            }
        }

        return !bracket && parts.All(part => part.Length > 0);
    }

    private static int? Port(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535 ? port : null;

    private static bool IsHost(string text) =>
        text.Length <= 253 && !text.Any(c => char.IsWhiteSpace(c) || c is '[' or ']' or '/' or '\\' or '@');

    private static string Bracket(string host) => host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;
}
