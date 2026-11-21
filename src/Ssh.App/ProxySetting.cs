using System.Globalization;
using Renci.SshNet;

namespace Ssh.App;

/// <summary>
/// A connection's proxy (PLAN.md 3.8): <c>socks5://[user@]host:port</c>,
/// <c>socks4://[user@]host:port</c> or <c>http://[user@]host:port</c>. A proxy
/// password is never part of it: it is typed, or saved in Credential Manager
/// under <see cref="CredentialTarget"/>.
/// </summary>
public sealed record ProxySetting(ProxyTypes Kind, string Host, int Port, string User = "")
{
    /// <summary>What the status line and messages call it: <c>socks5 host:1080</c>.</summary>
    public string Display => $"{Scheme} {Bracket(Host)}:{Port}";

    /// <summary>The saved password's name after the <c>ssh:</c> prefix.</summary>
    public string CredentialTarget => $"proxy:{User}@{Bracket(Host)}:{Port}";

    private string Scheme => Kind switch
    {
        ProxyTypes.Socks4 => "socks4",
        ProxyTypes.Socks5 => "socks5",
        _ => "http",
    };

    public override string ToString() =>
        $"{Scheme}://{(User.Length > 0 ? User + "@" : string.Empty)}{Bracket(Host)}:{Port}";

    /// <summary>Empty text is no proxy (<paramref name="proxy"/> null) and valid.</summary>
    public static bool TryParse(string text, out ProxySetting? proxy, out string error)
    {
        ArgumentNullException.ThrowIfNull(text);
        proxy = null;
        error = string.Empty;
        string value = text.Trim();
        if (value.Length == 0)
        {
            return true;
        }

        error = $"proxy: {(value.Length > 40 ? value[..40] + "…" : value)} is not socks5://, socks4:// or http:// [user@]host:port";
        int scheme = value.IndexOf("://", StringComparison.Ordinal);
        ProxyTypes? kind = scheme < 0 ? null : value[..scheme].ToLowerInvariant() switch
        {
            "socks5" => ProxyTypes.Socks5,
            "socks4" => ProxyTypes.Socks4,
            "http" => ProxyTypes.Http,
            _ => null,
        };
        if (kind is null || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return false;
        }

        string rest = value[(scheme + 3)..].TrimEnd('/');
        int at = rest.LastIndexOf('@');
        string user = at >= 0 ? rest[..at] : string.Empty;
        string hostPort = rest[(at + 1)..];
        if (at == 0 || user.Length > 64 || user.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        string host;
        string portText;
        if (hostPort.StartsWith('['))
        {
            int close = hostPort.IndexOf("]:", StringComparison.Ordinal);
            if (close < 0)
            {
                return false;
            }

            host = hostPort[1..close];
            portText = hostPort[(close + 2)..];
        }
        else
        {
            int colon = hostPort.LastIndexOf(':');
            if (colon <= 0 || hostPort.IndexOf(':') != colon)
            {
                return false;
            }

            host = hostPort[..colon];
            portText = hostPort[(colon + 1)..];
        }

        if (host.Length is 0 or > 253 || host.IndexOfAny(['/', '\\', '@', '[', ']']) >= 0 ||
            !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        {
            return false;
        }

        proxy = new ProxySetting(kind.Value, host, port, user);
        error = string.Empty;
        return true;
    }

    private static string Bracket(string host) => host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;
}
