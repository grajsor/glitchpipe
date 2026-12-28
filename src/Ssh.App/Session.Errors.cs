using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Ssh.App;

// The texts of connection errors: why a connect, a request or a connection failed,
// in words for the tab, and whether another try is worth it.
public sealed partial class Session
{
    /// <summary>The server sent something else than an answer. A file tab then opens its channel again (PLAN.md 7.1).</summary>
    internal const string FilesUnreadable = "the server's file transfer (SFTP) sent something else · does a login script print text?";

    /// <summary>SSH.NET's words for an answer it could not read, used by the app too.</summary>
    internal const string UnreadableMessage = "the server sent a message that cannot be read";

    /// <summary>The file transfer worked, then the server closed it. The connection stays.</summary>
    internal const string FilesClosed = "the server closed the file transfer";

    internal const string NoFiles = "the server does not offer file transfer (SFTP)";

    private static string DescribeFilesRefusal(Exception ex, bool connected) => ex switch
    {
        SshConnectionException => "the connection is gone",
        _ when !connected => "the connection is gone",
        SshOperationTimeoutException => "the server's file transfer (SFTP) did not answer · does a login script print text?",
        NotSupportedException => "the server's file transfer (SFTP) is a version this app does not speak",
        // SSH.NET has no exception types for these.
        SshException when ex.Message.Contains("Subsystem", StringComparison.Ordinal) ||
            ex.Message.Contains("Channel was closed", StringComparison.Ordinal) => NoFiles,
        SshException when ex.Message.StartsWith("Failed to open a channel", StringComparison.Ordinal) =>
            "the server allows no more channels on this connection",
        SftpException => NoFiles,
        SshException => FilesUnreadable,
        _ => "the connection is gone",
    };

    /// <summary>
    /// An answer that cannot be read, or a closed channel. SSH.NET reports both as a plain <see cref="SshException"/>,
    /// and nothing more can be asked on that channel.
    /// </summary>
    internal static bool EndsChannel(Exception ex) => ex.GetType() == typeof(SshException);

    private static string DescribeLoss(Exception ex) =>
        EndsChannel(ex) ? UnreadableMessage : ServerClosed(ex) ?? OneLine(ex.Message);

    /// <summary>
    /// An end that came from the server, in the app's words, with the server's goodbye text but without SSH.NET's name
    /// for the reason code. Null for any other exception.
    /// </summary>
    private static string? ServerClosed(Exception ex)
    {
        if (ex is not SshConnectionException { Message: { } message })
        {
            return null;
        }

        if (message is "An established connection was aborted by the server." or "Client not connected." ||
            ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
        {
            return ClosedByServer;
        }

        return GoodbyePattern().Match(message) is not { Success: true } goodbye ? null
            : SaysNothing(goodbye.Groups["text"].Value) ? ClosedByServer
            : $"{ClosedByServer}: {Cut(OneLine(goodbye.Groups["text"].Value))}";
    }

    /// <summary>Leaves room for Windows' longer sentences. The server's part can be any length.</summary>
    private const int MostRefusal = 300;

    private const string ClosedByServer = "the server closed the connection";

    [GeneratedRegex(@"^The connection was closed by the server: (?<text>.*) \(\w+\)\.$", RegexOptions.Singleline)]
    private static partial Regex GoodbyePattern();

    private static bool SaysNothing(string text) => text.All(c => c == '.' || char.IsWhiteSpace(c));

    /// <summary>Cuts a server's or proxy's words to fit a status line, never in the middle of a character.</summary>
    private static string Cut(string text, int most = 120) =>
        text.Length <= most ? text : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)] + "…";

    /// <summary>A server's line made harmless and short enough for a message.</summary>
    internal static string ServerWords(string line) => Cut(OneLine(line));

    /// <summary>
    /// Why a request failed: the server's refusal, or how the connection ended. Whoever waits for the answer hears of
    /// the end a moment before the client reports it.
    /// </summary>
    private static string DescribeRefusal(SshClient client, Exception ex) =>
        EndsChannel(ex) && SpinWait.SpinUntil(() => !IsLive(client), TimeSpan.FromMilliseconds(200)) ? DescribeLoss(ex) : ServerClosed(ex) ?? Cut(OneLine(ex.Message), MostRefusal);

    /// <summary>Unreachable, timed out or cut off: worth another try. Never a host-key or auth refusal.</summary>
    private bool IsRetryable(Exception ex) => _hostKeyReject is null && ex switch
    {
        SocketException or SshOperationTimeoutException => true,

        // None is what SSH.NET gives a request on a connection that is already gone. The last two mean that the server
        // is full or going down.
        SshConnectionException connection => connection.InnerException is SocketException or IOException ||
            connection.DisconnectReason is DisconnectReason.ConnectionLost or DisconnectReason.None or
                DisconnectReason.TooManyConnections or DisconnectReason.ServiceNotAvailable,
        ProxyException proxy => !ProxyRefusals.Any(refusal => proxy.Message.StartsWith(refusal, StringComparison.Ordinal)),
        _ => false,
    };

    /// <param name="through">The proxy of this connection; none behind a jump host.</param>
    /// <param name="failure">The kind of failure, for the code.</param>
    private string DescribeConnectError(Exception ex, AuthRequest auth, string host, int port, ProxySetting? through, out ConnectFailure failure)
    {
        failure = ConnectFailure.Other;
        if (_hostKeyReject is { Length: > 0 } hostKeyReject)
        {
            return hostKeyReject;
        }

        // Through a proxy, a socket error is about the proxy, and the proxy
        // reports its own refusals (unreachable target, authentication).
        if (through is { } proxy)
        {
            switch (ex)
            {
                case ProxyException refused:
                    return $"proxy {proxy.Display}: {Cut(OneLine(refused.Message))}";
                case SocketException socket:
                    return $"proxy: {DescribeSocket(socket, proxy.Host, proxy.Port)}";
                case SshConnectionException { InnerException: SocketException socket }:
                    return $"proxy: {DescribeSocket(socket, proxy.Host, proxy.Port)}";
            }
        }

        switch (ex)
        {
            case SshConnectException connect:
                failure = connect.Failure;
                return connect.Message;

            case SshPassPhraseNullOrEmptyException:
                return "key is encrypted — enter passphrase";

            // Other logins' refusals are worded in ConnectClientAsync, which knows their steps.
            case SshAuthenticationException when MethodsTaken(ex) is not null:
                failure = ConnectFailure.NotOffered;
                return "the server does not offer kerberos (gssapi-with-mic)";

            case SshAuthenticationException:
                failure = ConnectFailure.Refused;
                return "authentication failed: the server refused kerberos";

            case SshOperationTimeoutException login when login.Message.StartsWith("the server did not answer the login", StringComparison.Ordinal):
                return login.Message;

            // The server answered, but not as an SSH server does.
            case SshOperationTimeoutException { InnerException.InnerException: SshConnectionException { ReceivedText: { } said } }:
                return NoSshServer("did not say it is an SSH server", said, host, port);

            case SshOperationTimeoutException:
                failure = ConnectFailure.TimedOut;
                return string.Create(CultureInfo.InvariantCulture, $"timed out connecting to {DisplayHost(host, port)} after {_options.Timeout.TotalSeconds:0.#} s");

            case SocketException socket:
                failure = FailureOf(socket);
                return DescribeSocket(socket, host, port);

            case SshConnectionException connection when connection.InnerException is SocketException socket:
                failure = FailureOf(socket);
                return DescribeSocket(socket, host, port);

            case SshConnectionException { ReceivedText: { } said } connection:
                return NoSshServer(
                    connection.DisconnectReason == DisconnectReason.ConnectionLost
                        ? "closed the connection before it said it is an SSH server"
                        : "did not say it is an SSH server",
                    said,
                    host,
                    port);

            case SshConnectionException connection:
                // Only the server's words tell this; OpenSSH says "Too many authentication failures".
                if (ServerClosed(connection)?.Contains("authentication", StringComparison.OrdinalIgnoreCase) == true)
                {
                    failure = ConnectFailure.ClosedOverLogin;
                }

                return DescribeConnection(connection, host, port, _options.Compression);

            case OperationCanceledException:
                return "connect cancelled";

            case CryptographicException:
                return "wrong passphrase for the key";

            case FileNotFoundException:
                return $"key file not found: {auth.KeyPath}";

            case DirectoryNotFoundException:
                return $"key file not found: {auth.KeyPath}";

            case UnauthorizedAccessException:
                return $"cannot read key file: {auth.KeyPath}";

            case IOException io:
                return OneLine(io.Message);

            case SshException ssh:
                return OneLine(ssh.Message);

            default:
                return OneLine(ex.Message);
        }
    }

    /// <summary>The port has no SSH server, or one too busy to act as one; the message quotes what it said (PLAN.md 3.16).</summary>
    private static string NoSshServer(string did, string said, string host, int port)
    {
        string text = $"{DisplayHost(host, port)} {did} · is the port right?";
        return SaysNothing(said) ? text : $"{text} · it said: {Cut(OneLine(said))}";
    }

    /// <summary>What to do when older algorithms would fix a refusal. A jump host's message names its own session.</summary>
    private const string AllowThem = "allow them in the session";

    private static string DescribeConnection(SshConnectionException ex, string host, int port, bool compression)
    {
        if (ServerClosed(ex) is { } closed)
        {
            // A server that said nothing is named, as there may be several in between.
            return closed == ClosedByServer ? $"{DisplayHost(host, port)} closed the connection" : closed;
        }

        string message = OneLine(ex.Message);
        Match match = NegotiationPattern().Match(message);
        if (match.Success)
        {
            string kind = match.Groups["kind"].Value switch
            {
                "client encryption" or "server encryption" => "cipher",
                "client MAC" or "server MAC" => "MAC",
                "client compression" or "server compression" => "compression",
                var other => other,
            };
            // ext-info-* and kex-strict-* are protocol markers in the list, not algorithms.
            static string[] Named(IEnumerable<string> offers) => [.. offers
                .Where(name => !name.StartsWith("ext-info-", StringComparison.Ordinal) &&
                               !name.StartsWith("kex-strict-", StringComparison.Ordinal))];
            string[] offers = Named(match.Groups["offers"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (ex.ServerOffer is { } all)
            {
                if (AllowList.MissingWithOlder(all, compression) is not var (missing, others))
                {
                    return $"the server needs older algorithms · {AllowThem} · it offers only {string.Join(',', offers)}";
                }

                // Report what is still missing with the older ones allowed, not just the first mismatch.
                (kind, offers) = (missing, Named(others.Select(FileWords.Visible)));
            }

            return $"no common {kind}: server offers only {string.Join(',', offers)}{(offers.Any(IsOld) ? " · too old for this app" : string.Empty)}";
        }

        if (message.Contains("Host key validation failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Host key received", StringComparison.OrdinalIgnoreCase))
        {
            return "host key was not trusted";
        }

        return message;
    }

    /// <summary>
    /// Whether the app leaves it out for its age (PLAN.md 2.2). Others may be newer than the app, or just not in its
    /// list.
    /// </summary>
    private static bool IsOld(string algorithm) =>
        algorithm.StartsWith("ssh-rsa", StringComparison.Ordinal) || algorithm.StartsWith("ssh-dss", StringComparison.Ordinal) ||
        OldAlgorithms.Any(old => algorithm.Contains(old, StringComparison.Ordinal));

    private static ConnectFailure FailureOf(SocketException ex) =>
        ex.SocketErrorCode == SocketError.TimedOut ? ConnectFailure.TimedOut : ConnectFailure.Other;

    private static string DescribeSocket(SocketException ex, string host, int port) => ex.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData => $"cannot resolve {host}",
        SocketError.TryAgain or SocketError.NoRecovery => $"cannot resolve {host}: the name server did not answer",
        SocketError.ConnectionRefused => $"connection refused by {DisplayHost(host, port)}",
        SocketError.TimedOut => TimedOutConnecting + DisplayHost(host, port),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.HostDown => $"network unreachable for {DisplayHost(host, port)}",
        SocketError.NetworkDown => "no network",
        SocketError.AccessDenied => $"this PC did not let the app out to {DisplayHost(host, port)} · a firewall?",
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NetworkReset or SocketError.NotConnected or SocketError.Shutdown =>
            $"{DisplayHost(host, port)} closed the connection",

        // Windows' own words for the rest.
        _ => $"network error for {DisplayHost(host, port)}: {OneLine(ex.Message)}",
    };

    private static string OneLine(string message)
    {
        string text = message.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim()
            .TrimEnd('.');
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }

        // This may hold the server's disconnect text, so no escape may get through.
        return text.Length == 0 ? "connection failed" : FileWords.Visible(text);
    }

    [GeneratedRegex(@"^No matching (?<kind>[a-zA-Z ]+?) algorithm \(server offers (?<offers>[^)]*)\)$")]
    private static partial Regex NegotiationPattern();
}
